using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Mirra;

/// <summary>
/// Arquivos que chegam do celular ("Compartilhar > Mirra") para a pasta Downloads. Uma ligação fica aberta com o app
/// (linha "ENVIOS"); o celular manda cada arquivo por ela (conversa descrita em Envios.java). Caiu no meio: o pedaço
/// fica num ".part" e continua de onde parou. Nunca sobrescreve: "foto.jpg" vira "foto (1).jpg".
/// </summary>
sealed class Recebidos : IDisposable
{
    public const string Pkg = "mirra.recebidos";
    readonly PonteAndroid ponte;
    readonly Func<bool> ligado;
    readonly string pasta;
    readonly CancellationTokenSource cts = new();
    volatile CancellationTokenSource? ctsConexao;
    readonly Dictionary<string, List<string>> lotes = []; // id do envio -> arquivos já guardados (para o aviso)
    /// <summary>Cada arquivo guardado (teste).</summary>
    public event Action<string>? Guardou;

    public Recebidos(PonteAndroid ponte, Func<bool> ligado, string? pasta = null)
    {
        this.ponte = ponte; this.ligado = ligado; this.pasta = pasta ?? PastaDownloads();
        _ = Task.Run(LimparRestos);
        _ = Task.Run(LaçoAsync);
    }

    /// <summary>Pessoa desconectou pelo ícone.</summary>
    public void Cortar() { try { ctsConexao?.Cancel(); } catch { } }
    public void Dispose() => cts.Cancel();

    static string PastaDownloads()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("xdg-user-dir", "DOWNLOAD") { RedirectStandardOutput = true })!;
            string s = p.StandardOutput.ReadToEnd().Trim();
            if (s.StartsWith('/') && s != Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) return s;
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    /// <summary>Pedaços de envios que nunca terminaram (mais de 3 dias).</summary>
    void LimparRestos()
    {
        try { foreach (var f in Directory.EnumerateFiles(pasta, ".mirra-*.part")) if (DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromDays(3)) File.Delete(f); }
        catch { }
    }

    async Task LaçoAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            int espera = 3000;
            try
            {
                if (!ligado()) { await Task.Delay(2000, cts.Token); continue; }
                using var c = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                ctsConexao = c;
                using var cli = await ponte.ConectarAppAsync(4000);
                if (cli == null) { await Task.Delay(3000, cts.Token); continue; }
                var st = cli.GetStream();
                await st.WriteAsync("ENVIOS\n"u8.ToArray(), c.Token);
                long abriu = Environment.TickCount64;
                var trava = new SemaphoreSlim(1, 1);
                bool ocupado = false;
                async Task Diz(string l) { await trava.WaitAsync(c.Token); try { await st.WriteAsync(Encoding.UTF8.GetBytes(l + "\n"), c.Token); } finally { trava.Release(); } }
                _ = Task.Run(async () => { try { while (true) { await Task.Delay(30000, c.Token); if (!Volatile.Read(ref ocupado)) await Diz("PING"); } } catch { } });
                var e = new BufferedStream(st, 1 << 16);
                try
                {
                    bool respondeu = false;
                    while (await LinhaAsync(e, TimeSpan.FromSeconds(75), c.Token) is { } l)
                    {
                        if (!respondeu) { respondeu = true; Base.Log("recebidos: canal vivo"); }
                        if (l == ".") continue;
                        Volatile.Write(ref ocupado, true);
                        try { await ReceberAsync(JsonNode.Parse(l)!.AsObject(), e, Diz, c.Token); }
                        finally { Volatile.Write(ref ocupado, false); }
                    }
                    // app antigo não conhece "ENVIOS" e fecha na hora: tenta de novo sem pressa
                    if (Environment.TickCount64 - abriu < 3000) espera = 60000;
                }
                finally { c.Cancel(); }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { break; }
            catch (Exception x) { Base.Log("recebidos: " + x.Message); }
            finally { ctsConexao = null; }
            try { await Task.Delay(espera, cts.Token); } catch { break; }
        }
    }

    static async Task<string?> LinhaAsync(Stream e, TimeSpan limite, CancellationToken ct)
    {
        var b = new List<byte>(); var um = new byte[1];
        while (true)
        {
            if (await e.ReadAsync(um, ct).AsTask().WaitAsync(limite, ct) == 0) return null;
            if (um[0] == '\n') return Encoding.UTF8.GetString([.. b]);
            if (b.Count > 16384) throw new IOException("linha longa");
            b.Add(um[0]);
        }
    }

    async Task ReceberAsync(JsonObject o, Stream e, Func<string, Task> diz, CancellationToken ct)
    {
        string id = (string?)o["id"] ?? "", nome = NomeSeguro((string?)o["nome"] ?? "");
        int i = (int?)o["i"] ?? 1, n = (int?)o["n"] ?? 1; long tam = (long?)o["tam"] ?? -1;
        if (id.Length != 16 || !id.All(char.IsAsciiHexDigit)) throw new IOException("envio inválido");
        string part = Path.Combine(pasta, $".mirra-{id}-{i}.part");
        FileStream f;
        try
        {
            Directory.CreateDirectory(pasta);
            f = new FileStream(part, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 1 << 20);
            if (tam >= 0 && f.Length > tam) f.SetLength(0);
            if (new DriveInfo(pasta).AvailableFreeSpace < tam - f.Length + (200L << 20))
            {
                f.Dispose(); File.Delete(part);
                await diz("NAO sem espaço no PC"); Base.Log($"recebidos: sem espaço para {tam >> 20} MB"); return;
            }
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        { Base.Log("recebidos: " + x.Message); await diz("NAO o PC não conseguiu gravar"); return; }

        long pos = f.Length, inicio = pos, t0 = Environment.TickCount64;
        f.Position = pos;
        await diz("DE " + pos);
        string? erro = null; bool cancelado = false;
        var cab = new byte[4]; var buf = new byte[1 << 16];
        var minuto = TimeSpan.FromSeconds(60);
        try
        {
            while (true)
            {
                await e.ReadExactlyAsync(cab, ct).AsTask().WaitAsync(minuto, ct);
                int t = BinaryPrimitives.ReadInt32BigEndian(cab);
                if (t == 0) break;
                if (t < 0) { cancelado = true; break; }
                if (t > buf.Length) throw new IOException("pedaço inválido");
                await e.ReadExactlyAsync(buf.AsMemory(0, t), ct).AsTask().WaitAsync(minuto, ct);
                pos += t;
                if (erro == null) try { f.Write(buf, 0, t); } catch (IOException x) { erro = "o PC não conseguiu gravar"; Base.Log("recebidos: " + x.Message); }
            }
        }
        finally { try { f.Dispose(); } catch (IOException x) { erro ??= "o PC não conseguiu gravar"; Base.Log("recebidos: " + x.Message); } }

        if (cancelado) { File.Delete(part); await diz("OK"); Base.Log("recebidos: cancelado no celular"); Avisar(id); return; }
        if (erro == null && tam >= 0 && pos != tam) erro = "chegou incompleto";
        string destino = "";
        if (erro == null) try { destino = Guardar(part, nome); } catch (Exception x) { erro = "o PC não conseguiu gravar"; Base.Log("recebidos: " + x.Message); }
        if (erro != null) { try { File.Delete(part); } catch { } await diz("NAO " + erro); if (i >= n) Avisar(id); return; }
        double s = Math.Max(1, Environment.TickCount64 - t0) / 1000.0;
        Base.Log($"recebidos: {i}/{n}, {pos >> 10} KB em {s:0.0} s ({(pos - inicio) / 1048576.0 / s:0.0} MB/s){(inicio > 0 ? $", continuou de {inicio >> 10} KB" : "")}");
        lock (lotes) { if (!lotes.TryGetValue(id, out var l)) lotes[id] = l = []; l.Add(destino); }
        await diz("OK");
        Guardou?.Invoke(destino);
        if (i >= n) Avisar(id);
    }

    /// <summary>O nome vem de fora: só o nome mesmo (sem pasta), visível e curto (o disco aceita 255 bytes).</summary>
    internal static string NomeSeguro(string s)
    {
        s = new string([.. s.Replace('\\', '/').Split('/')[^1].Where(c => !char.IsControl(c) && c is not ('\u202A' or '\u202B' or '\u202D' or '\u202E' or '\u2066' or '\u2067' or '\u2068'))]).Trim().TrimStart('.');
        if (s.Length == 0) return "arquivo";
        string ext = Path.GetExtension(s); if (ext.Length > 16) ext = "";
        string raiz = s[..^ext.Length];
        while (Encoding.UTF8.GetByteCount(raiz + ext) > 230) raiz = raiz[..^(char.IsLowSurrogate(raiz[^1]) ? 2 : 1)];
        return raiz + ext;
    }

    string Guardar(string part, string nome)
    {
        string ext = Path.GetExtension(nome), raiz = nome[..^ext.Length];
        for (int k = 0; ; k++)
        {
            string d = Path.Combine(pasta, k == 0 ? nome : $"{raiz} ({k}){ext}");
            if (File.Exists(d) || Directory.Exists(d)) continue;
            try { File.Move(part, d, false); return d; } catch (IOException) when (File.Exists(d)) { }
        }
    }

    void Avisar(string id)
    {
        List<string> l;
        lock (lotes) { if (!lotes.TryGetValue(id, out var x)) return; l = [.. x]; }
        if (!Toasts.Ativo) return;
        static string M(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        var j = new JsonObject
        {
            ["app"] = "Mirra", ["desktop"] = "io.github.finjackin1.Mirra", ["icone"] = "io.github.finjackin1.Mirra",
            ["titulo"] = l.Count == 1 ? "Arquivo recebido do celular" : $"{l.Count} arquivos recebidos do celular",
            ["corpo"] = M(l.Count == 1 ? Path.GetFileName(l[0]) : string.Join(", ", l.Take(3).Select(Path.GetFileName)) + (l.Count > 3 ? "…" : "")),
            ["foto"] = l[^1], // prévia, e dá para arrastar da notificação
            ["acoes"] = l.Count == 1 ? new JsonArray { new JsonArray("default", "Abrir"), new JsonArray("arqabrir|0", "Abrir"), new JsonArray("arqpasta|0", "Mostrar na pasta") }
                : new JsonArray { new JsonArray("default", "Mostrar na pasta"), new JsonArray("arqpasta|0", "Mostrar na pasta") },
        };
        string tag = "recebidos-" + id;
        Toasts.Na(() => Toasts.Mostrar("mirra", j, tag, Pkg, id, false));
    }

    /// <summary>Clique no aviso.</summary>
    public void Clicado(Ativacao a)
    {
        List<string> l;
        lock (lotes) { if (!lotes.TryGetValue(a.Chave, out var x)) return; l = [.. x.Where(File.Exists)]; }
        if (l.Count == 0) { Mirra.Linux.N.mq_abrir_url(pasta); return; }
        if (a.Acao != "arqpasta" && l.Count == 1) { Mirra.Linux.N.mq_abrir_url(l[0]); return; }
        try
        {
            var p = new ProcessStartInfo("busctl");
            foreach (var s in (string[])["--user", "call", "org.freedesktop.FileManager1", "/org/freedesktop/FileManager1", "org.freedesktop.FileManager1", "ShowItems", "ass", l.Count.ToString(), .. l.Select(x => "file://" + string.Join("/", x.Split((char)47).Select(Uri.EscapeDataString))), ""]) p.ArgumentList.Add(s);
            Process.Start(p)?.Dispose();
        }
        catch (Exception e) { Base.Log("recebidos: mostrar na pasta: " + e.Message); Mirra.Linux.N.mq_abrir_url(pasta); }
    }
}
