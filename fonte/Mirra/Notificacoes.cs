using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mirra.Linux;

namespace Mirra;

/// <summary>Clique numa notificação do Windows: acao = abrir (corpo ou botão que abre tela), resp (resposta digitada) ou acao (botão sem tela).</summary>
sealed record Ativacao(string Acao, string Pkg, string Chave, int Indice, string? Texto);

/// <summary>
/// Notificações do celular como notificações do Plasma (canal NOTIF do motor, que liga ao ouvinte do APK).
/// Cada app do celular aparece com nome e ícone próprios, foto do contato, imagem, resposta e botões.
/// Clicar abre o item exato na janela do app (ABRIR ... chave índice); dispensar no PC dispensa no celular (DISP).
/// Tudo numa thread própria (Toasts).
/// </summary>
sealed class Notificacoes : IDisposable
{
    public const string Grupo = "n";
    const long ValidadeMs = (long)(2.9 * 24 * 3600 * 1000); // o Windows apaga sozinho com 3 dias

    readonly PonteAndroid ponte;
    readonly Func<bool> motorPronto, ligado, avisosLigados;
    readonly bool teste;
    readonly CancellationTokenSource cts = new();
    readonly SemaphoreSlim travaEnvio = new(1, 1);
    volatile Stream? canal;
    volatile CancellationTokenSource? ctsConexao;

    // Estado abaixo: só na thread Toasts
    readonly Dictionary<string, Registro> guardadas;
    readonly HashSet<string> sincronizadas = [];
    readonly List<string> conferirNoFim = [];
    readonly HashSet<string> ativadas = [];
    readonly HashSet<string> appsRegistrados = [];
    bool conectado, sincronizado, sujo;

    // Lista da interface (lida também pela thread da interface)

    /// <summary>Avisos recentes para a interface (já na ordem, mais novo primeiro).</summary>
    /// <summary>Cada mensagem do celular depois de tratada (thread Toasts; usado pelo --testar-notif).</summary>
    public event Action<JsonObject>? Evento;

    public sealed class Registro
    {
        public string a { get; set; } = ""; // AUMID
        public string k { get; set; } = ""; // chave b64 do celular
        public string p { get; set; } = ""; // pacote
        public string h { get; set; } = ""; // hash do conteúdo
        public bool v { get; set; }         // já visto no histórico do Windows
        public long t { get; set; }         // quando foi mostrada (ms)
    }

    static string PastaImagens => Base.Pasta("notif");

    public Notificacoes(PonteAndroid ponte, Func<bool> motorPronto, Func<bool> ligado, Func<bool> avisosLigados, bool teste = false)
    {
        this.ponte = ponte;
        this.motorPronto = motorPronto;
        this.ligado = ligado;
        this.avisosLigados = avisosLigados;
        this.teste = teste;
        guardadas = []; // ao fechar, as nossas saem do Plasma: ao abrir, todas voltam do celular direto para o histórico
        Toasts.Iniciar(false);
        Toasts.Tique += Conferir;
        Toasts.Clicou += Clicou;
        Toasts.Na(LimparImagensSoltas);
        _ = Task.Run(LaçoAsync);
    }

    void Salvar() => sujo = false;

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
                await st.WriteAsync(Encoding.ASCII.GetBytes("NOTIF\n"), c.Token);
                canal = st;
                Toasts.Na(InicioSync);
                Base.Log("notif: canal aberto");
                _ = Task.Run(async () =>
                {
                    try { while (!c.IsCancellationRequested) { await Task.Delay(30000, c.Token); await EnviarAsync("PING"); } }
                    catch { }
                });
                using var leitor = new StreamReader(st, new UTF8Encoding(false), false, 1 << 16);
                while (true)
                {
                    // Sem nada por 75 s (PING a cada 30 s) = conexão morta
                    string? l = await leitor.ReadLineAsync(c.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(75), c.Token);
                    if (l == null) break;
                    if (l.Length == 0) continue;
                    if (l.StartsWith("{\"t\":\"erro\"")) { Base.Log("notif: celular: " + l); if (l.Contains("sem acesso")) espera = 30000; }
                    Toasts.Na(() => Processar(l));
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { break; }
            catch (Exception e) { Base.Log("notif: " + e.Message); }
            finally
            {
                if (canal != null) Base.Log("notif: canal fechado");
                canal = null;
                ctsConexao = null;
                Toasts.Na(() => { conectado = false; sincronizado = false; });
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
            return true;
        }
        catch (Exception e) { Base.Log("notif: envio falhou: " + e.Message); return false; }
        finally { travaEnvio.Release(); }
    }

    /// <summary>Ligou/desligou o módulo na interface: cai a conexão se desligou.</summary>
    public void Reavaliar()
    {
        if (!ligado()) try { ctsConexao?.Cancel(); } catch { }
    }

    /// <summary>Pessoa desconectou pelo ícone: derruba o canal aberto.</summary>
    public void Cortar() { try { ctsConexao?.Cancel(); } catch { } }

    // ---------------- comandos vindos do Windows ----------------

    public void Responder(string k, int i, string texto)
    {
        Toasts.Na(() => ativadas.Add(Tag(k)));
        _ = EnviarAsync($"RESP {k} {i} {B64Url(texto)}");
        Base.Log($"notif: resposta enviada ({texto.Length} car.)");
    }

    public void Acao(string k, int i)
    {
        Toasts.Na(() => ativadas.Add(Tag(k)));
        _ = EnviarAsync($"ACAO {k} {i}");
    }

    /// <summary>Notificação aberta (corpo/botão que abre tela): quando sumir do Windows não é "dispensada".</summary>
    public void MarcarAtivada(string k) => Toasts.Na(() => ativadas.Add(Tag(k)));

    // ---------------- mensagens do celular (thread Toasts) ----------------

    void InicioSync()
    {
        conectado = true;
        sincronizado = false;
        sincronizadas.Clear();
        conferirNoFim.Clear();
    }

    void Processar(string linha)
    {
        JsonObject? o;
        try { o = JsonNode.Parse(linha) as JsonObject; } catch { return; }
        if (o == null) return;
        string t = Str(o, "t") ?? "";
        try
        {
            switch (t)
            {
                case "sync": Postada(o, linha, true); break;
                case "posted": Postada(o, linha, false); break;
                case "removed": Removida(Str(o, "key") ?? ""); break;
                case "pronto": FimSync(); break;
                case "ok": break;
            }
        }
        catch (Exception e) { Base.Log($"notif: {t}: {e.Message}"); }
        try { Evento?.Invoke(o); } catch { }
    }

    void Postada(JsonObject o, string linha, bool sync)
    {
        string k = Str(o, "key") ?? "", pkg = Str(o, "pkg") ?? "";
        if (k.Length == 0 || pkg.Length == 0) return;
        if (teste != DeB64Url(k).Contains("|mirra-teste|")) return; // teste: só a notificação de teste; normal: nunca ela
        string tag = Tag(k);
        if (sync) sincronizadas.Add(tag);

        string hash = HashConteudo(linha);
        bool existe = guardadas.TryGetValue(tag, out var r);
        if (existe && r!.h == hash)
        {
            if (sync && r.v) conferirNoFim.Add(tag); // dispensada no PC com o Mirra desligado? (confere no "pronto")
            return;
        }
        int imp = Int(o, "imp", 3);
        bool semPopup = sync || teste || imp <= 2 || Bool(o, "dnd") || (Bool(o, "upd") && Bool(o, "oao"));
        Mostrar(o, k, pkg, tag, hash, semPopup);
    }

    void Mostrar(JsonObject o, string k, string pkg, string tag, string hash, bool semPopup)
    {
        if (!Toasts.Ativo || (!avisosLigados() && !teste)) return;
        string aumid = AtalhosMenu.IdDoApp(pkg);
        RegistrarApp(pkg, Str(o, "app"), Str(o, "icon"));
        int ajuste = Toasts.Ajuste(aumid);
        if (ajuste != 0)
        {
            if (guardadas.Remove(tag)) sujo = true;
            Base.Log($"notif: {pkg} desligado nas configurações do Windows ({ajuste})");
            return;
        }
        Toasts.Mostrar(aumid, Montar(o, k, pkg, tag, hash), tag, pkg, k, semPopup);
        guardadas[tag] = new Registro { a = aumid, k = k, p = pkg, h = hash, t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        ativadas.Remove(tag);
        sujo = true;
        ApagarImagens(tag, hash);
    }

    void Removida(string k)
    {
        if (k.Length == 0) return;
        string tag = Tag(k);
        if (guardadas.Remove(tag, out var r))
        {
            try { Toasts.Remover(r.a, tag); } catch (Exception e) { Base.Log("notif: remover: " + e.Message); }
            sujo = true;
            ApagarImagens(tag, null);
        }
        ativadas.Remove(tag);
    }

    void FimSync()
    {
        sincronizado = true;
        // No celular não existem mais: saem do Windows
        foreach (var (tag, r) in guardadas.Where(x => !sincronizadas.Contains(x.Key)).ToList())
        {
            try { Toasts.Remover(r.a, tag); } catch { }
            guardadas.Remove(tag);
            ApagarImagens(tag, null);
            sujo = true;
        }
        // Dispensadas no PC enquanto o Mirra estava fechado
        foreach (var grupo in conferirNoFim.Where(guardadas.ContainsKey).GroupBy(t => guardadas[t].a))
        {
            var noWindows = Toasts.Tags(grupo.Key);
            if (noWindows == null) continue;
            int qtd = guardadas.Values.Count(x => x.a == grupo.Key);
            int ajuste = Toasts.Ajuste(grupo.Key);
            foreach (var tag in grupo) if (!noWindows.Contains(tag)) Sumiu(tag, qtd, ajuste);
        }
        conferirNoFim.Clear();
        Salvar();
        Base.Log($"notif: sincronizado ({sincronizadas.Count} no celular, {guardadas.Count} no Windows)");
    }

    /// <summary>A cada 0,5 s: notificação que sumiu do Windows foi dispensada lá -> dispensa no celular.</summary>
    void Clicou(string tag) => ativadas.Add(tag);

    void Conferir()
    {
        try
        {
            if (!conectado || !sincronizado || guardadas.Count == 0) return;
            foreach (var grupo in guardadas.GroupBy(x => x.Value.a).ToList())
            {
                var noWindows = Toasts.Tags(grupo.Key);
                if (noWindows == null) continue;
                int qtd = grupo.Count();
                int ajuste = -1;
                foreach (var (tag, r) in grupo)
                {
                    if (noWindows.Contains(tag)) { if (!r.v) { r.v = true; sujo = true; } continue; }
                    if (!r.v)
                    {
                        // Nunca apareceu (Windows recusou): esquece depois de 1 min
                        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - r.t > 60000) { guardadas.Remove(tag); sujo = true; }
                        continue;
                    }
                    if (ajuste < 0) ajuste = Toasts.Ajuste(grupo.Key);
                    Sumiu(tag, qtd, ajuste);
                }
            }
        }
        catch (Exception e) { Base.Log("notif: conferir: " + e.Message); }
        finally { Salvar(); }
    }

    void Sumiu(string tag, int qtdDoApp, int ajuste)
    {
        if (!guardadas.Remove(tag, out var r)) return;
        sujo = true;
        ApagarImagens(tag, null);
        long idade = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - r.t;
        string? porque = ativadas.Remove(tag) ? "aberta no PC"
            : qtdDoApp >= 19 ? "limite de 20 do Windows"
            : idade > ValidadeMs ? "expirou"
            : ajuste != 0 ? "app desligado no Windows"
            : teste ? "teste"
            : null;
        if (porque != null) { Base.Log($"notif: {r.p} saiu do Windows ({porque})"); return; }
        _ = EnviarAsync("DISP " + r.k);
        Base.Log($"notif: {r.p} dispensada no PC -> dispensada no celular");
    }

    // ---------------- conteúdo da notificação do Windows ----------------

    static string? Corpo(JsonObject o)
    {
        if (o["msgs"] is JsonArray msgs && msgs.Count > 0)
        {
            string? tit = Str(o, "title");
            var ms = msgs.OfType<JsonObject>().Select(m => (s: Str(m, "s") ?? "", t: Str(m, "t") ?? "")).Where(m => m.t.Length > 0).ToList();
            bool soUm = ms.All(m => m.s == tit) && Str(o, "conv") == null;
            return string.Join("\n", ms.TakeLast(5).Select(m => soUm || m.s.Length == 0 ? m.t : $"{m.s}: {m.t}"));
        }
        string? big = Str(o, "big"), text = Str(o, "text");
        if (big != null) return big;
        if (o["lines"] is JsonArray ls && ls.Count > 0) return string.Join("\n", ls.Select(x => x?.ToString()).Where(x => !string.IsNullOrEmpty(x)).Take(5));
        return text;
    }

    JsonObject Montar(JsonObject o, string k, string pkg, string tag, string hash)
    {
        string app = Str(o, "app") ?? pkg;
        string tit = Corta(Str(o, "title") ?? Str(o, "conv") ?? app, 200);
        string? corpo = Corpo(o);
        string? conv = Str(o, "conv");
        string? rodape = Str(o, "sub") ?? (conv != null && conv != tit ? conv : null);
        bool silencio = Int(o, "imp", 3) <= 2 || Bool(o, "dnd") || (Bool(o, "upd") && Bool(o, "oao"));
        var acts = (o["acts"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        bool chamada = Str(o, "cat") == "call" && Int(o, "imp", 3) >= 4 && acts.Count > 0 && !teste;
        string png = IconePng(pkg), menu = AtalhosMenu.PngDoApp(pkg);
        var j = new JsonObject
        {
            ["app"] = app, ["desktop"] = AtalhosMenu.IdDoApp(pkg), ["titulo"] = Limpa(tit), ["corpo"] = corpo == null ? "" : Marca(Corta(corpo, 1000)),
            ["icone"] = File.Exists(png) ? png : File.Exists(menu) ? menu : "smartphone", ["silencio"] = silencio, ["chamada"] = chamada,
        };
        if (!string.IsNullOrEmpty(rodape)) j["origem"] = Limpa(Corta(rodape, 100));
        if (SalvarImagem(Str(o, "large"), tag, hash, "l.png") is { } grande) j["imagem"] = grande;
        if (SalvarImagem(Str(o, "pic"), tag, hash, "p.jpg") is { } foto) j["foto"] = foto;
        var botoes = new JsonArray { new JsonArray("default", "Abrir") };
        int n = 0;
        foreach (var a in acts)
        {
            if (n == 5) break;
            int i = Int(a, "i", -1);
            string t = Limpa(Corta(Str(a, "t") ?? "", 40));
            if (i < 0 || t.Length == 0) continue;
            if (Bool(a, "input"))
            {
                if (j["resposta"] != null) continue;
                j["resposta"] = t; j["respI"] = i; j["dica"] = Limpa(Corta(Str(a, "label") ?? "Responder", 60));
            }
            else botoes.Add(new JsonArray($"{(Bool(a, "act") ? "abrir" : "acao")}|{i}", t));
            n++;
        }
        j["acoes"] = botoes;
        return j;
    }

    static string Limpa(string s) => new([.. s.Where(c => c >= 0x20 || c is '\n' or '\t')]);
    /// <summary>O corpo aceita marcação: o texto do celular vai sempre como texto puro.</summary>
    static string Marca(string s) => Limpa(s).Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\n", "<br/>");

    static string Corta(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    static string? SalvarImagem(string? b64, string tag, string hash, string fim)
    {
        if (string.IsNullOrEmpty(b64)) return null;
        try
        {
            // Nome muda com o conteúdo: o Windows guarda a imagem pelo caminho
            string arq = Path.Combine(PastaImagens, $"{tag}-{hash[..8]}-{fim}");
            if (!File.Exists(arq)) File.WriteAllBytes(arq, Convert.FromBase64String(b64));
            return arq;
        }
        catch { return null; }
    }

    static void ApagarImagens(string tag, string? manterHash)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(PastaImagens, tag + "-*"))
                if (manterHash == null || !Path.GetFileName(f).StartsWith($"{tag}-{manterHash[..8]}-")) try { File.Delete(f); } catch { }
        }
        catch { }
    }

    void LimparImagensSoltas()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(PastaImagens))
            {
                string n = Path.GetFileName(f);
                int h = n.IndexOf('-');
                if (h <= 0 || !guardadas.ContainsKey(n[..h])) try { File.Delete(f); } catch { }
            }
        }
        catch { }
    }

    static string IconePng(string pkg) => Path.Combine(Base.Pasta("icones"), pkg + ".png");

    /// <summary>App do celular como "app" do Windows: nome, ícone e quem atende o clique (sem atalho também funciona).</summary>
    void RegistrarApp(string pkg, string? nome, string? iconeB64)
    {
        if (!appsRegistrados.Add(pkg)) return;
        try
        {
            string png = IconePng(pkg);
            if (iconeB64 != null) try { File.WriteAllBytes(png, Convert.FromBase64String(iconeB64)); } catch { }
        }
        catch (Exception e) { Base.Log($"notif: registrar {pkg}: {e.Message}"); }
    }

    // ---------------- utilidades ----------------

    public static string Tag(string k) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(k)))[..16];

    static string HashConteudo(string linha)
    {
        try
        {
            if (JsonNode.Parse(linha) is JsonObject o)
            {
                foreach (var c in new[] { "t", "upd", "dnd", "imp", "oao" }) o.Remove(c);
                linha = o.ToJsonString();
            }
        }
        catch { }
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(linha)));
    }

    static string B64Url(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string DeB64Url(string s)
    {
        try
        {
            s = s.Replace('-', '+').Replace('_', '/');
            s += new string('=', (4 - s.Length % 4) % 4);
            return Encoding.UTF8.GetString(Convert.FromBase64String(s));
        }
        catch { return ""; }
    }

    static string? Str(JsonObject o, string c) => o[c] is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrEmpty(s) ? s : null;
    static bool Bool(JsonObject o, string c) => o[c] is JsonValue v && v.TryGetValue(out bool b) && b;
    static int Int(JsonObject o, string c, int padrao) => o[c] is JsonValue v && v.TryGetValue(out int i) ? i : padrao;
    static long Long(JsonObject o, string c) => o[c] is JsonValue v && v.TryGetValue(out long l) ? l : 0;

    /// <summary>Etiquetas no histórico do Windows (para o teste).</summary>
    public Task<HashSet<string>?> TagsNoWindowsAsync(string pkg) => Toasts.NaAsync(() => Toasts.Tags(AtalhosMenu.IdDoApp(pkg)));

    public void Dispose()
    {
        cts.Cancel();
        Toasts.Tique -= Conferir;
        Toasts.Clicou -= Clicou;
        Toasts.TirarTodas();
    }
}

/// <summary>Notificações do Plasma (org.freedesktop.Notifications), com uma fila numa thread própria.</summary>
static class Toasts
{
    static readonly BlockingCollection<Action> fila = new();
    static Thread? thread;
    sealed class Viva { public string App = "", Pkg = "", K = ""; public int RespI = -1; public long T; public JsonObject? Depois; }
    static readonly ConcurrentDictionary<string, Viva> vivas = [];
    public static bool Ativo { get; private set; }
    const int IntervaloTique = 500, EntreSilenciosas = 10_000;
    /// <summary>A cada IntervaloTique ms, na thread dos toasts.</summary>
    public static event Action? Tique;
    /// <summary>Clicada no PC (a notificação some em seguida: não é "dispensada").</summary>
    public static event Action<string>? Clicou;

    public static void Iniciar(bool registrarAtivador)
    {
        lock (fila)
        {
            if (thread != null) return;
            Ui.Notif += Chegou; Ativo = true;
            thread = new Thread(Laço) { IsBackground = true, Name = "Mirra-Toasts" };
            thread.Start();
        }
    }

    public static void Na(Action a) { try { fila.Add(a); } catch { } }

    static void Laço()
    {
        long prox = Environment.TickCount64 + IntervaloTique;
        while (true)
        {
            int espera = (int)Math.Max(0, prox - Environment.TickCount64);
            if (fila.TryTake(out var a, espera)) try { a(); } catch (Exception e) { Base.Log("toasts: " + e.Message); }
            if (Environment.TickCount64 < prox) continue;
            prox = Environment.TickCount64 + IntervaloTique;
            foreach (var v in vivas.Values) if (v.Depois is { } d && Environment.TickCount64 - v.T >= EntreSilenciosas) { v.Depois = null; v.T = Environment.TickCount64; N.mq_notif(d.ToJsonString()); }
            try { Tique?.Invoke(); } catch (Exception e) { Base.Log("toasts: tique: " + e.Message); }
        }
    }

    // o = 1 mostrada, 2 fechou (motivo 1 tempo acabou, 2 dispensada, 3 tirada por nós), 3 botão, 4 resposta
    static void Chegou(int o, int motivo, string s) => Na(() =>
    {
        var p = s.Split('\n', 2); string tag = p[0], x = p.Length > 1 ? p[1] : "";
        if (!vivas.TryGetValue(tag, out var v)) return;
        if (o == 2) { if (motivo != 1) vivas.TryRemove(tag, out _); return; } // tempo acabou: continua no histórico
        if (o == 1) return;
        Clicou?.Invoke(tag);
        if (o == 4) { AtivadorToast.Entregar(new("resp", v.Pkg, v.K, v.RespI, x)); return; }
        var q = x.Split('|');
        if (x == "default") AtivadorToast.Entregar(new("abrir", v.Pkg, v.K, -1, null));
        else if (q.Length == 2 && int.TryParse(q[1], out int i)) AtivadorToast.Entregar(new(q[0], v.Pkg, v.K, i, null));
    });

    /// <summary>0 = ligado (quem desliga por app é o próprio Plasma).</summary>
    public static int Ajuste(string aumid) => 0;

    public static void Mostrar(string aumid, JsonObject j, string tag, string pkg, string k, bool semPopup)
    {
        bool nova = !vivas.TryGetValue(tag, out var v); v ??= new Viva();
        v.App = aumid; v.Pkg = pkg; v.K = k; v.RespI = (int?)j["respI"] ?? -1; vivas[tag] = v;
        j["tag"] = tag; j["semPopup"] = semPopup;
        // progresso de download e afins: muda toda hora; uma vez a cada 10 s basta (sem balão, cala as outras por um instante)
        if (semPopup && !nova && Environment.TickCount64 - v.T < EntreSilenciosas) { v.Depois = j; return; }
        v.Depois = null; v.T = Environment.TickCount64; N.mq_notif(j.ToJsonString());
    }

    public static void Remover(string aumid, string tag) { if (vivas.TryRemove(tag, out _)) N.mq_notif_tirar(tag); }
    public static void TirarTodas() { foreach (var t in vivas.Keys.ToList()) Remover("", t); }

    /// <summary>Etiquetas das notificações deste app ainda no Plasma.</summary>
    public static HashSet<string>? Tags(string aumid) => [.. vivas.Where(x => x.Value.App == aumid).Select(x => x.Key)];
    public static Task<T> NaAsync<T>(Func<T> f) { var t = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously); Na(() => { try { t.TrySetResult(f()); } catch (Exception e) { t.TrySetException(e); } }); return t.Task; }
}

/// <summary>Entrega o clique na notificação à janela principal.</summary>
static class AtivadorToast
{
    static readonly object trava = new();
    static Action<Ativacao>? aoAtivar;
    static readonly List<Ativacao> pendentes = [];
    public static void DefinirAoAtivar(Action<Ativacao> a)
    {
        Ativacao[] fila;
        lock (trava) { aoAtivar = a; fila = [.. pendentes]; pendentes.Clear(); }
        foreach (var p in fila) a(p);
    }
    public static void Entregar(Ativacao a)
    {
        Action<Ativacao>? f;
        lock (trava) { f = aoAtivar; if (f == null) pendentes.Add(a); }
        Base.Log($"toasts: clique {a.Acao} {a.Pkg} ação {a.Indice}"); f?.Invoke(a);
    }
}
