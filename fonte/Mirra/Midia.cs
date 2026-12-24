using System.Drawing.Imaging;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Mirra.Linux;

namespace Mirra;

sealed record AcaoCel(string A, string N, string? I);

/// <summary>Player ativo no celular (linha t=cel do APK).</summary>
sealed class PlayerCel
{
    public string Id = "", Pkg = "", App = "", Ti = "";
    public string? Ar, Al, Art;
    public long Dur, Pos, Acoes, Recebido;
    public double Vel = 1;
    public int St; // 1 pausado, 2 tocando, 3 carregando
    public List<AcaoCel> C = [];

    public long PosAgora => St == 2 ? Math.Min(Dur > 0 ? Dur : long.MaxValue, Pos + (long)((Environment.TickCount64 - Recebido) * Vel)) : Pos;
    public bool Tem(long acao) => (Acoes & acao) != 0;
    // PlaybackState.ACTION_*
    public const long Parar = 1, Rebobinar = 8, Anterior = 16, Proxima = 32, Avancar = 64, Posicionar = 256;
}

/// <summary>
/// Players nos dois lados (canal MIDIA do motor, que liga ao APK).
/// Celular → PC: cada player do celular vira um player do Linux (MPRIS), com nome e ícone do app, e entra no mini player do
/// Mirra (evento Mudou). PC → celular: o player principal do PC (menos os do próprio Mirra) vira um card de mídia no Android.
/// Tudo numa thread própria (FilaPropria).
/// </summary>
sealed class Midia : IDisposable
{
    readonly PonteAndroid ponte;
    readonly Func<bool> motorPronto, ligado;
    readonly string? aumidTeste;
    readonly CancellationTokenSource cts = new();
    readonly SemaphoreSlim travaEnvio = new(1, 1);
    volatile Stream? canal;
    volatile CancellationTokenSource? ctsConexao;

    readonly FilaPropria fila = new("Mirra-Midia");

    // celular -> PC (só na thread própria)
    readonly Dictionary<string, PlayerCel> players = [];
    readonly Dictionary<string, SessaoSmtc> smtcs = [];
    readonly Dictionary<string, byte[]> artes = [];

    // PC -> celular (só na thread própria)
    sealed record Sessao(string Nome, int Pid, string App, string Desktop, string Ti, string Ar, string Al, string Arte, long Dur, long Pos, long Quando, double Vel, string St, bool Prev, bool Next, bool Seek, string Faixa, bool? Aleat);
    List<Sessao> sessoes = [];
    readonly Dictionary<string, long> tocouEm = []; // a que começou a tocar por último é a principal
    Sessao? principal;
    string? fechadaPc;
    readonly HashSet<string> artesPcEnviadas = [];
    readonly Dictionary<string, string?> artePorFaixa = [];
    string ultimoPc = "";
    long ultimoPosPc, ultimoPosT;
    bool pcMostrado, agendadoPc;

    /// <summary>Lista dos players do celular mudou (thread da Midia).</summary>
    public event Action<List<PlayerCel>>? Mudou;
    /// <summary>Cada mensagem do celular depois de tratada (thread da Midia; usado pelo --testar-midia).</summary>
    public event Action<JsonObject>? Evento;
    /// <summary>Linha mandada ao celular (para o teste).</summary>
    public event Action<string>? Enviado;

    // as duas chaves da Central: players do celular no PC / player do PC no celular (o canal fica aberto se uma estiver ligada)
    readonly Func<bool> celNoPc, pcNoCel;
    List<PlayerCel> ultimaLista = [];

    public Midia(PonteAndroid ponte, Func<bool> motorPronto, Func<bool> ligado, string? aumidTeste = null, Func<bool>? celNoPc = null, Func<bool>? pcNoCel = null)
    {
        this.ponte = ponte;
        this.motorPronto = motorPronto;
        this.ligado = ligado;
        this.celNoPc = celNoPc ?? (() => true);
        this.pcNoCel = pcNoCel ?? (() => true);
        this.aumidTeste = aumidTeste;
        Ui.PlayersPc += AoMudarPc;
        Ui.MprisCmd += AoComandar;
        N.mq_players_iniciar();
        _ = Task.Run(LaçoAsync);
    }

    public void Na(Action a) => fila.Na(a);

    public Task<T> NaAsync<T>(Func<Task<T>> f)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Na(async () => { try { tcs.TrySetResult(await f()); } catch (Exception e) { tcs.TrySetException(e); } });
        return tcs.Task;
    }

    // ---------------- canal com o celular ----------------

    async Task LaçoAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            int espera = 3000;
            try
            {
                if (!motorPronto() || !ligado()) { await Task.Delay(2000, cts.Token); continue; }
                using var cli = await ponte.ConectarMotorAsync(3000);
                if (cli == null) { await Task.Delay(3000, cts.Token); continue; }
                using var c = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                ctsConexao = c;
                var st = cli.GetStream();
                await st.WriteAsync(Encoding.ASCII.GetBytes("MIDIA\n"), c.Token);
                canal = st;
                Base.Log("midia: canal aberto");
                Na(() => { artesPcEnviadas.Clear(); ultimoPc = ""; pcMostrado = false; AgendarPc(); });
                _ = Task.Run(async () =>
                {
                    try { while (!c.IsCancellationRequested) { await Task.Delay(30000, c.Token); await EnviarAsync("PING"); } }
                    catch { }
                });
                using var leitor = new StreamReader(st, new UTF8Encoding(false), false, 1 << 16);
                while (true)
                {
                    string? l = await leitor.ReadLineAsync(c.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(75), c.Token);
                    if (l == null) break;
                    if (l.Length == 0) continue;
                    if (l.StartsWith("{\"t\":\"erro\"")) { Base.Log("midia: celular: " + l); if (l.Contains("sem acesso")) espera = 30000; }
                    Na(() => Processar(l));
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { break; }
            catch (Exception e) { Base.Log("midia: " + e.Message); }
            finally
            {
                if (canal != null) Base.Log("midia: canal fechado");
                canal = null;
                ctsConexao = null;
                Na(() => { AtualizarCelular([]); pcMostrado = false; });
            }
            try { await Task.Delay(espera, cts.Token); } catch { break; }
        }
    }

    public async Task<bool> EnviarAsync(string linha)
    {
        var st = canal;
        if (st == null) return false;
        byte[] b = Encoding.UTF8.GetBytes(linha + "\n");
        await travaEnvio.WaitAsync();
        try
        {
            using var t = new CancellationTokenSource(10000);
            await st.WriteAsync(b, t.Token);
            Enviado?.Invoke(linha.Length > 200 ? linha[..200] : linha);
            return true;
        }
        catch (Exception e) { Base.Log("midia: envio falhou: " + e.Message); return false; }
        finally { travaEnvio.Release(); }
    }

    /// <summary>Ligou/desligou o módulo na interface.</summary>
    public void Reavaliar()
    {
        if (!ligado()) { try { ctsConexao?.Cancel(); } catch { } return; }
        Na(() => { AtualizarCelular(ultimaLista); _ = AtualizarPcAsync(); });
    }

    /// <summary>Pessoa desconectou pelo ícone: derruba o canal aberto.</summary>
    public void Cortar() { try { ctsConexao?.Cancel(); } catch { } }

    void Processar(string l)
    {
        if (JsonNode.Parse(l) is not JsonObject o) return;
        switch (o["t"]?.ToString())
        {
            case "art":
                {
                    string h = o["h"]?.ToString() ?? "";
                    if (artes.Count > 300) artes.Clear();
                    try { artes[h] = Convert.FromBase64String(o["b"]?.ToString() ?? ""); } catch { }
                    o.Remove("b");
                    break;
                }
            case "cel":
                {
                    var lista = new List<PlayerCel>();
                    if (o["l"] is JsonArray arr)
                        foreach (var j in arr.OfType<JsonObject>()) lista.Add(LerPlayer(j));
                    AtualizarCelular(lista);
                    break;
                }
            case "cmdpc":
                _ = ComandoPcAsync(o["a"]?.ToString() ?? "", o["p"] is JsonValue v && v.TryGetValue(out long p) ? p : 0);
                break;
        }
        Evento?.Invoke(o);
    }

    static PlayerCel LerPlayer(JsonObject j)
    {
        static string? S(JsonObject o, string c) => o[c] is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrEmpty(s) ? s : null;
        static long L(JsonObject o, string c) => o[c] is JsonValue v && v.TryGetValue(out long l) ? l : 0;
        var p = new PlayerCel
        {
            Id = S(j, "id") ?? "",
            Pkg = S(j, "pkg") ?? "",
            App = S(j, "app") ?? "",
            Ti = S(j, "ti") ?? "",
            Ar = S(j, "ar"),
            Al = S(j, "al"),
            Art = S(j, "art"),
            Dur = L(j, "dur"),
            Pos = L(j, "pos"),
            Acoes = L(j, "a"),
            St = (int)L(j, "st"),
            Vel = j["vel"] is JsonValue vv && vv.TryGetValue(out double d) && d > 0 ? d : 1,
            Recebido = Environment.TickCount64,
        };
        if (j["c"] is JsonArray ca)
            foreach (var x in ca.OfType<JsonObject>())
                if (S(x, "a") is string a) p.C.Add(new AcaoCel(a, S(x, "n") ?? "", S(x, "i")));
        return p;
    }

    // ---------------- celular -> PC ----------------

    void AtualizarCelular(List<PlayerCel> lista)
    {
        ultimaLista = lista;
        if (!celNoPc()) lista = [];
        var agora = new HashSet<string>();
        foreach (var p in lista)
        {
            agora.Add(p.Id);
            players[p.Id] = p;
            try
            {
                if (!smtcs.TryGetValue(p.Id, out var s))
                {
                    s = new SessaoSmtc(this, p);
                    smtcs[p.Id] = s;
                    Base.Log($"midia: player do celular {p.Pkg} no Windows");
                }
                s.Atualizar(p, p.Art != null && artes.TryGetValue(p.Art, out var b) ? b : null);
            }
            catch (Exception e) { Base.Log($"midia: smtc {p.Pkg}: {e.Message}"); }
        }
        foreach (var id in players.Keys.Where(k => !agora.Contains(k)).ToList())
        {
            players.Remove(id);
            if (smtcs.Remove(id, out var s)) s.Dispose();
        }
        Mudou?.Invoke(lista);
    }

    public byte[]? Arte(string? h) => h != null && artes.TryGetValue(h, out var b) ? b : null;

    /// <summary>Botão apertado no PC (Windows ou mini player) num player do celular.</summary>
    public void Comando(string id, string acao, string? arg = null)
    {
        if (acao == "fechar")
            Na(() =>
            {
                // some na hora no PC; o celular confirma tirando da lista
                if (players.Remove(id)) { if (smtcs.Remove(id, out var s)) s.Dispose(); Mudou?.Invoke([.. players.Values]); }
            });
        _ = EnviarAsync($"CMD {id} {acao}" + (arg != null ? " " + arg : ""));
    }

    public static string B64Url(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    void AoComandar(string id, string cmd) => Na(() =>
    {
        var p = cmd.Split(' ', 2);
        if (p[0] == "abrir") { if (players.TryGetValue(id, out var pl)) AtivadorToast.Entregar(new("app", pl.Pkg, "", -1, null)); return; }
        Comando(id, p[0], p.Length > 1 ? p[1] : null);
    });

    /// <summary>Um player do celular como player do Linux (aparece no widget de mídia, nas teclas de mídia e na tela de bloqueio).</summary>
    sealed class SessaoSmtc : IDisposable
    {
        readonly string id; string? arq;
        public SessaoSmtc(Midia m, PlayerCel p) => id = p.Id;

        public void Atualizar(PlayerCel p, byte[]? arte)
        {
            if (arte != null)
            {   // o nome muda com a capa: o Plasma guarda a imagem pelo caminho
                string a = Path.Combine(Base.Pasta("capas"), Convert.ToHexString(SHA1.HashData(arte))[..16] + ".img");
                if (a != arq) { if (!File.Exists(a)) File.WriteAllBytes(a, arte); Apagar(); arq = a; }
            }
            N.mq_mpris_por(new JsonObject
            {
                ["id"] = id, ["app"] = AtalhosMenu.NomeDoAtalho(p.Pkg) ?? p.App, ["desktop"] = AtalhosMenu.IdDoApp(p.Pkg), ["ti"] = p.Ti, ["ar"] = p.Ar ?? "", ["al"] = p.Al ?? "", ["arte"] = arte != null ? arq : "",
                ["dur"] = p.Dur, ["pos"] = p.Dur > 0 ? Math.Clamp(p.PosAgora, 0, p.Dur) : p.PosAgora, ["vel"] = p.Vel, ["st"] = p.St, ["prox"] = p.Tem(PlayerCel.Proxima), ["ant"] = p.Tem(PlayerCel.Anterior), ["seek"] = p.Dur > 0 && p.Tem(PlayerCel.Posicionar), ["fechar"] = true,
            }.ToJsonString());
        }
        void Apagar() { try { if (arq != null) File.Delete(arq); } catch { } }
        public void Dispose() { N.mq_mpris_tirar(id); Apagar(); }
    }

    // ---------------- PC -> celular ----------------

    void AoMudarPc(string json) => Na(() =>
    {
        var l = new List<Sessao>();
        foreach (var o in JsonNode.Parse(json)!.AsArray().OfType<JsonObject>())
        {
            string S(string k) => o[k]?.ToString() ?? ""; double D(string k) => o[k] is JsonValue v && v.TryGetValue(out double d) ? d : 0; bool B(string k) => o[k] is JsonValue v && v.TryGetValue(out bool b) && b;
            var s = new Sessao(S("nome"), (int)D("pid"), S("app"), S("desktop"), S("ti"), S("ar"), S("al"), S("arte"), (long)D("dur"), (long)D("pos"), (long)D("quando"), D("vel"), S("st"), B("prev"), B("next"), B("seek"), S("faixa"), o.ContainsKey("aleat") ? B("aleat") : null);
            l.Add(s);
            if (s.St == "Playing" && sessoes.Find(x => x.Nome == s.Nome)?.St != "Playing") tocouEm[s.Nome] = Environment.TickCount64;
        }
        sessoes = l; AgendarPc();
    });

    void AgendarPc()
    {
        if (agendadoPc) return;
        agendadoPc = true;
        _ = Task.Delay(150).ContinueWith(_ => Na(() => { agendadoPc = false; _ = AtualizarPcAsync(); }));
    }

    Sessao? EscolherPrincipal()
    {
        if (aumidTeste != null) return sessoes.Find(x => x.Nome == aumidTeste);
        if (sessoes.Exists(s => s.Nome == fechadaPc && s.St == "Playing")) fechadaPc = null;
        return sessoes.Where(s => s.Nome != fechadaPc && s.St != "Stopped").OrderByDescending(s => s.St == "Playing").ThenByDescending(s => tocouEm.GetValueOrDefault(s.Nome)).FirstOrDefault();
    }
    static long PosAgora(Sessao s) { long p = s.Pos; if (s.St == "Playing") p += (long)(Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - s.Quando) * (s.Vel > 0 ? s.Vel : 1)); return s.Dur > 0 ? Math.Min(p, s.Dur) : p; }

    async Task AtualizarPcAsync()
    {
        if (canal == null) return;
        Sessao? s;
        s = pcNoCel() ? EscolherPrincipal() : null;
        principal = s;
        if (s == null)
        {
            if (pcMostrado) { pcMostrado = false; ultimoPc = ""; await EnviarAsync("PCFIM"); }
            return;
        }
        try
        {
            int st = s.St == "Playing" ? 2 : 1;
            long dur = s.Dur, pos = PosAgora(s);
            double vel = s.Vel > 0 ? s.Vel : 1;
            string app = s.App != "" ? s.App : NomeApp(s.Nome);
            string ti = string.IsNullOrWhiteSpace(s.Ti) ? app : s.Ti;
            var j = new JsonObject
            {
                ["ti"] = ti,
                ["ar"] = s.Ar,
                ["al"] = s.Al,
                ["app"] = app,
                ["dur"] = dur,
                ["vel"] = vel,
                ["st"] = st,
                ["prev"] = s.Prev,
                ["next"] = s.Next,
                ["seek"] = s.Seek && dur > 0,
            };
            if (s.Aleat is bool al) j["aleat"] = al;
            // volume do app no mixer do Windows: no celular vira a barra de volume deste player (sessão remota)
            if (await Task.Run(() => SomLinux.Ler(s.Pid)) is int vol) j["vol"] = vol;
            if (principal != s) return; // mudou enquanto esperava
            string faixa = $"{s.Nome}\n{ti}\n{s.Ar}\n{s.Al}\n{s.Arte}";
            if (!artePorFaixa.TryGetValue(faixa, out var art) && s.Arte != "")
            {
                art = await LerArtePcAsync(s.Arte);
                if (artePorFaixa.Count > 50) artePorFaixa.Clear();
                artePorFaixa[faixa] = art;
                if (principal != s) return;
            }
            if (art != null) j["art"] = art;
            string chave = j.ToJsonString();
            long agora = Environment.TickCount64;
            long esperado = ultimoPosPc + (st == 2 ? (long)((agora - ultimoPosT) * vel) : 0);
            if (chave == ultimoPc && pcMostrado && Math.Abs(pos - esperado) < 2000) return;
            j["pos"] = pos;
            ultimoPc = chave;
            ultimoPosPc = pos;
            ultimoPosT = agora;
            if (await EnviarAsync("PC " + j.ToJsonString())) pcMostrado = true;
        }
        catch (Exception e) { Base.Log("midia: player do PC: " + e.Message); }
    }

    async Task<string?> LerArtePcAsync(string url)
    {
        try
        {
            byte[] dados;
            if (url.StartsWith("file://")) dados = await File.ReadAllBytesAsync(new Uri(url).LocalPath);
            else if (url.StartsWith("data:")) dados = Convert.FromBase64String(url[(url.IndexOf(',') + 1)..]);
            else if (url.StartsWith("https://") || url.StartsWith("http://")) dados = await rede.GetByteArrayAsync(url);
            else return null;
            using var img = Image.FromStream(new MemoryStream(dados));
            float esc = Math.Min(1f, 512f / Math.Max(img.Width, img.Height));
            using var bmp = new Bitmap(Math.Max(1, (int)(img.Width * esc)), Math.Max(1, (int)(img.Height * esc)));
            using (var g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(img, 0, 0, bmp.Width, bmp.Height);
            }
            using var saida = new MemoryStream();
            var enc = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var ps = new EncoderParameters(1);
            ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 88L);
            bmp.Save(saida, enc, ps);
            byte[] b = saida.ToArray();
            string h = Convert.ToHexString(SHA1.HashData(b))[..16].ToLowerInvariant();
            if (artesPcEnviadas.Add(h) && !await EnviarAsync($"ART {h} {Convert.ToBase64String(b)}")) artesPcEnviadas.Remove(h);
            return h;
        }
        catch (Exception e) { Base.Log("midia: capa do PC: " + e.Message); return null; }
    }

    static readonly HttpClient rede = new() { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 12 * 1024 * 1024 };

    /// <summary>Player sem nome: usa o do serviço (org.mpris.MediaPlayer2.vlc -> Vlc).</summary>
    static string NomeApp(string serv) { var p = serv.Split('.'); string n = p.Length > 3 ? p[3] : serv; return n.Length > 0 ? char.ToUpperInvariant(n[0]) + n[1..] : serv; }

    async Task ComandoPcAsync(string a, long p)
    {
        var s = principal;
        if (s == null) return;
        try
        {
            bool ok = true;
            void Cmd(string c, double arg = 0) => N.mq_players_cmd(s.Nome, c, arg, s.Faixa);
            void Ir(long ms) { if (s.Faixa.StartsWith('/')) Cmd("SetPosition", ms); else Cmd("Seek", ms - PosAgora(s)); }
            switch (a)
            {
                case "play": Cmd("Play"); break;
                case "pause": Cmd("Pause"); break;
                case "prox": Cmd("Next"); break;
                case "ant": Cmd("Previous"); break;
                case "seek": Ir(Math.Max(0, p)); break;
                case "mais10": Cmd("Seek", 10000); break;
                case "menos10": Cmd("Seek", -Math.Min(10000, PosAgora(s))); break;
                case "vol": ok = await Task.Run(() => SomLinux.Mudar(s.Pid, (int)Math.Clamp(p, 0, 100))); break;
                case "aleat": Cmd("Shuffle", s.Aleat == true ? 0 : 1); break;
                case "fechar":
                    fechadaPc = s.Nome;
                    Cmd("Pause");
                    pcMostrado = true; // força PCFIM/troca na próxima atualização
                    break;
            }
            if (a != "vol" || !ok) Base.Log($"midia: comando do celular {a} → {(ok ? "ok" : "recusado pelo app")}"); // vol vem a cada passo da barra
        }
        catch (Exception e) { Base.Log($"midia: comando {a}: {e.Message}"); }
        AgendarPc();
    }

    public void Dispose()
    {
        cts.Cancel();
        try { ctsConexao?.Cancel(); } catch { }
        Ui.PlayersPc -= AoMudarPc; Ui.MprisCmd -= AoComandar;
        using var fim = new ManualResetEventSlim();
        Na(() => { foreach (var s in smtcs.Values) s.Dispose(); smtcs.Clear(); fim.Set(); });
        fim.Wait(1000); fila.Fim();
    }
}
