using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Mirra;

/// <summary>Modo internet (4G/5G): quando o celular não está no cabo nem no mesmo Wi-Fi, o PC abre um <see cref="Tunel"/>
/// até ele. Sinalização (troca de endereços) por um Worker da Cloudflare (sala = hash do segredo; conteúdo cifrado com o
/// segredo, o Worker não lê nada). No PC o túnel aparece como 127.0.0.3 nas portas de sempre (47910 app, 47911 motor):
/// cada ligação TCP nelas vira um fluxo do túnel, e o celular liga o fluxo no 127.0.0.1 dele.
/// Configuração em usuario\config\internet.json: segredo (32 bytes, criado aqui e mandado ao motor pelo Wi-Fi/cabo com
/// INTERNET), url do Worker e chave de acesso a ele.</summary>
static class Internet
{
    public const string HostLocal = "127.0.0.3";
    static readonly int[] Portas = [PonteAndroid.PortaApk, PonteAndroid.PortaMotor];
    static readonly object trava = new();
    static Tunel? tunel;
    static Task<bool>? tentativa;
    static readonly ConcurrentDictionary<ushort, Socket> fluxos = new();
    static int proxFluxo = 1;
    static bool escutando;
    static long tFalhou;
    public static byte[] Segredo = [];
    public static string Url = "", Chave = "";
    /// <summary>Troca oferta→resposta (blobs cifrados). Padrão: Worker; teste: comando TUNEL no motor pela rede local.</summary>
    public static Func<string, Task<string?>>? Sinalizar;

    static string Arquivo => Path.Combine(Base.Config, "internet.json");
    public static bool TemWorker => Url.Length > 0 && Chave.Length > 0;
    public static bool Pronto => tunel is { Pronto: true };
    public static string Sala => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("mirra-sala:" + Convert.ToHexString(Segredo)))).ToLowerInvariant()[..32];

    public static void Carregar()
    {
        try
        {
            if (File.Exists(Arquivo))
            {
                var o = JsonNode.Parse(File.ReadAllText(Arquivo))!.AsObject();
                Segredo = Convert.FromHexString(o["segredo"]?.ToString() ?? "");
                Url = o["url"]?.ToString() ?? "";
                Chave = o["chave"]?.ToString() ?? "";
                relayDia = o["relayDia"]?.ToString() ?? "";
                relayMsgs = relaySalvo = (long?)o["relayMsgs"] ?? 0;
            }
        }
        catch (Exception e) { Base.Log("internet: config ilegível: " + e.Message); }
        if (Segredo.Length != 32) { Segredo = RandomNumberGenerator.GetBytes(32); Salvar(); }
        Sinalizar ??= SinalizarWorkerAsync;
        RelayWs.Contar = ContarRelay;
    }

    public static void Salvar()
    {
        lock (travaArq)
        {
            try
            {
                var o = new JsonObject
                {
                    ["segredo"] = Convert.ToHexString(Segredo).ToLowerInvariant(), ["url"] = Url, ["chave"] = Chave,
                    ["relayDia"] = relayDia, ["relayMsgs"] = relayMsgs,
                };
                File.WriteAllText(Arquivo, o.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                File.SetUnixFileMode(Arquivo, UnixFileMode.UserRead | UnixFileMode.UserWrite); // segredo: só o dono lê
            }
            catch (Exception e) { Base.Log("internet: salvar: " + e.Message); }
        }
    }

    /// <summary>Linha que o PC manda ao motor (Wi-Fi/cabo) para ele poder ser achado pela internet depois.</summary>
    public static string ComandoParear() =>
        $"INTERNET {Convert.ToHexString(Segredo).ToLowerInvariant()} {(Url.Length > 0 ? Url : "-")} {(Chave.Length > 0 ? Chave : "-")}";

    /// <summary>Manda o segredo/Worker ao motor (pelo Wi-Fi ou cabo) para ele poder ser achado pela internet depois.</summary>
    public static async Task<bool> ParearAsync(string host)
    {
        if (Segredo.Length != 32) return false;
        try
        {
            using var cts = new CancellationTokenSource(6000);
            using var cli = await PonteAndroid.ConectarOuFalharAsync(host, PonteAndroid.PortaMotor, cts.Token);
            var st = cli.GetStream();
            await st.WriteAsync(Encoding.UTF8.GetBytes(ComandoParear() + "\n"), cts.Token);
            using var sr = new StreamReader(st);
            var r = await sr.ReadLineAsync(cts.Token);
            Base.Log($"internet: pareamento pelo {host}: {r}");
            return r == "OK";
        }
        catch (Exception e) { Base.Log("internet: pareamento: " + e.Message); return false; }
    }

    // ---------- cifra da sinalização ----------
    static byte[] ChaveSinal => HMACSHA256.HashData(Segredo, Encoding.UTF8.GetBytes("mirra-sinal"));

    public static string Cifrar(JsonObject o)
    {
        var plano = Encoding.UTF8.GetBytes(o.ToJsonString());
        var b = new byte[12 + plano.Length + 16];
        RandomNumberGenerator.Fill(b.AsSpan(0, 12));
        using var aes = new AesGcm(ChaveSinal, 16);
        aes.Encrypt(b.AsSpan(0, 12), plano, b.AsSpan(12, plano.Length), b.AsSpan(12 + plano.Length));
        return Convert.ToBase64String(b);
    }

    public static JsonObject? Decifrar(string s)
    {
        try
        {
            var b = Convert.FromBase64String(s.Trim());
            var plano = new byte[b.Length - 28];
            using var aes = new AesGcm(ChaveSinal, 16);
            aes.Decrypt(b.AsSpan(0, 12), b.AsSpan(12, plano.Length), b.AsSpan(12 + plano.Length), plano);
            return JsonNode.Parse(plano)?.AsObject();
        }
        catch { return null; }
    }

    // ---------- portas locais 127.0.0.3 ----------
    public static void Iniciar()
    {
        lock (trava)
        {
            if (escutando) return;
            escutando = true;
        }
        Carregar();
        if (TemWorker) PortaRoteador.Descobrir();
        foreach (int porta in Portas)
        {
            try
            {
                var l = new TcpListener(IPAddress.Parse(HostLocal), porta);
                l.Start();
                _ = Task.Run(async () =>
                {
                    while (true)
                    {
                        var s = await l.AcceptSocketAsync();
                        _ = Task.Run(() => NovoFluxoAsync(s, porta));
                    }
                });
            }
            catch (Exception e) { Base.Log($"internet: porta {HostLocal}:{porta}: {e.Message}"); }
        }
    }

    static async Task NovoFluxoAsync(Socket s, int porta)
    {
        s.NoDelay = true;
        if (!await GarantirAsync(10_000) || tunel is not { } t) { try { s.Close(); } catch { } return; }
        ushort id = (ushort)Interlocked.Add(ref proxFluxo, 2);
        fluxos[id] = s;
        var p = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(p, (ushort)porta);
        if (!t.Enviar(id, Tunel.ABRE, p)) { Fechar(id); return; }
        new Thread(() =>
        {
            var buf = new byte[Tunel.MAX_DADOS];
            try
            {
                while (true)
                {
                    int n = s.Receive(buf);
                    if (n <= 0 || !t.Enviar(id, Tunel.BYTES, buf.AsSpan(0, n))) break;
                }
            }
            catch { }
            if (fluxos.ContainsKey(id)) t.Enviar(id, Tunel.FECHA, []);
            Fechar(id);
        }) { IsBackground = true, Name = "Mirra-TunelFluxo" }.Start();
    }

    static void Fechar(ushort id)
    {
        if (!fluxos.TryRemove(id, out var s)) return;
        try { s.Shutdown(SocketShutdown.Both); } catch { }
        try { s.Close(); } catch { }
    }

    static void AoReceber(ushort id, byte op, ReadOnlyMemory<byte> dados)
    {
        if (!fluxos.TryGetValue(id, out var s)) return;
        if (op == Tunel.BYTES)
        {
            try { s.Send(dados.Span); }
            catch { tunel?.Enviar(id, Tunel.FECHA, []); Fechar(id); }
        }
        else if (op == Tunel.FECHA) Fechar(id);
    }

    // ---------- abrir o túnel ----------
    /// <summary>Túnel pronto (abre um se preciso; uma tentativa por vez; depois de falhar espera 5 s para tentar de novo).</summary>
    public static async Task<bool> GarantirAsync(int ms)
    {
        if (Pronto) return true;
        if (Segredo.Length != 32 || Sinalizar == null) return false;
        Task<bool> t;
        lock (trava)
        {
            if (tentativa == null && Environment.TickCount64 - tFalhou < 5000) return false;
            t = tentativa ??= Task.Run(ConectarAsync);
        }
        return await Task.WhenAny(t, Task.Delay(ms)) == t && t.Result;
    }

    static async Task<bool> ConectarAsync()
    {
        Tunel? t = null;
        PortaRoteador.Mapeamento? mapa = null;
        try
        {
            var relogio = System.Diagnostics.Stopwatch.StartNew();
            uint id = BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
            var nO = RandomNumberGenerator.GetBytes(16);
            var ipVarrer = VarrerIp;
            t = new Tunel(id, souPc: true) { RelayForcado = RelayForcado };
            // relay do Worker (reserva grátis) e porta no roteador (NAT-PMP/UPnP) em paralelo com o STUN
            bool comRelay = TemWorker && ipVarrer == null;
            if (RelayForcado && !comRelay) { Base.Log("internet: teste do relay sem Worker"); return Falhou(t); }
            var tRelay = comRelay ? RelayWs.AbrirAsync(Url, Chave, Sala, "pcr", 4000) : null;
            var tMapa = !RelayForcado && ipVarrer == null ? PortaRoteador.MapearAsync(t.Porta, 2000) : null;
            var (publico, variavel) = await t.NatAsync();
            if (tMapa != null) mapa = await tMapa;
            List<string> cands = RelayForcado ? [] : t.Candidatos(publico, mapa?.Publico);
            var oferta = new JsonObject
            {
                ["t"] = "oferta", ["id"] = id, ["n"] = Convert.ToHexString(nO),
                ["c"] = new JsonArray(cands.Select(c => (JsonNode)c).ToArray()), ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["nat"] = variavel ? "variavel" : "fixo", ["r"] = comRelay ? 1 : 0,
            };
            if (ipVarrer != null) oferta["tv"] = 1;
            Base.Log($"internet: oferta ({cands.Count} endereços, público {publico?.ToString() ?? "?"}, NAT {(variavel ? "variável" : "fixo")}, roteador {mapa?.Publico.ToString() ?? "sem mapa"}, relay {(comRelay ? "sim" : "não")})");
            var blob = await Sinalizar!(Cifrar(oferta));
            var r = blob != null ? Decifrar(blob) : null;
            if (r == null || r["t"]?.ToString() != "resposta" || (uint?)r["id"] != id) { Base.Log("internet: celular não respondeu à oferta"); tRelay?.ContinueWith(x => x.Result?.Dispose()); return Falhou(t); }
            var nR = Convert.FromHexString(r["n"]!.ToString());
            var chave = HMACSHA256.HashData(Segredo, Encoding.UTF8.GetBytes("mirra-tunel").Concat(nO).Concat(nR).ToArray());
            t.DefinirChave(chave);
            var candsCel = r["c"]!.AsArray().Select(x => x!.ToString()).ToList();
            bool celVariavel = r["nat"]?.ToString() == "variavel";
            Base.Log($"internet: resposta em {relogio.ElapsedMilliseconds} ms (NAT do celular {(celVariavel ? "variável" : "fixo")}; {string.Join(", ", candsCel)})");
            var tt = t;
            if (tRelay != null)
                _ = tRelay.ContinueWith(x =>
                {
                    if (x.Result is { } rw) { tt.UsarRelay(rw); Base.Log($"internet: relay do Worker ligado em {relogio.ElapsedMilliseconds} ms"); }
                    else Base.Log("internet: relay do Worker indisponível");
                });
            int ms = 8000;
            if (ipVarrer != null)
            {
                // teste: o celular está no mesmo Wi-Fi; finge NAT que troca a porta (só aceita as portas varridas do IP dele, fora a base)
                var baseEp = candsCel.Select(c => IPEndPoint.TryParse(c, out var e) ? e : null).FirstOrDefault(e => e != null && e.Address.Equals(ipVarrer));
                if (baseEp == null) { Base.Log($"internet: varredura: celular sem endereço {ipVarrer}"); return Falhou(t); }
                int bp = baseEp.Port;
                t.Filtro = e => e.Address.Equals(ipVarrer) && e.Port != bp && tt.Varrida(e.Port);
                t.Varrer(ipVarrer, bp, pularBase: true, 20000);
                ms = 22000;
            }
            else if (celVariavel && !RelayForcado)
            {
                // NAT do celular troca a porta a cada destino: varre perto da porta pública dele (os 64 sockets extras dele mandam OLA para nós)
                var pub = candsCel.Select(c => IPEndPoint.TryParse(c, out var e) ? e : null)
                    .FirstOrDefault(e => e != null && e.AddressFamily == AddressFamily.InterNetwork && !PortaRoteador.Privado(e.Address));
                if (pub != null) { t.Varrer(pub.Address, pub.Port, pularBase: false, 20000); ms = 22000; }
            }
            if (!await t.FurarAsync(candsCel, ms)) { mapa?.Dispose(); return Falhou(t); }
            Base.Log($"internet: túnel pronto em {relogio.ElapsedMilliseconds} ms por {t.Par} (rtt {t.RttMs:0} ms)");
            t.Recebeu += AoReceber;
            var mp = mapa;
            t.Caiu += () => { foreach (var k in fluxos.Keys) Fechar(k); mp?.Dispose(); lock (trava) if (tunel == tt) tunel = null; Salvar(); };
            mapa = null;
            Tunel? velho;
            lock (trava) { velho = tunel; tunel = t; }
            velho?.Dispose();
            return true;
        }
        catch (Exception e) { Base.Log("internet: " + e.Message); mapa?.Dispose(); return Falhou(t); }
        finally { lock (trava) tentativa = null; }
    }

    static bool Falhou(Tunel? t)
    {
        t?.Dispose();
        tFalhou = Environment.TickCount64;
        return false;
    }

    // ---------- testes e cota do relay ----------
    /// <summary>Teste: só pelo relay do Worker (oferta sem endereços, sem furo direto).</summary>
    public static bool RelayForcado;
    /// <summary>Teste: celular no mesmo Wi-Fi fingindo NAT que troca a porta (oferta "tv"; o PC só aceita as portas varridas).</summary>
    public static IPAddress? VarrerIp;
    const long COTA_RELAY = 1_600_000; // mensagens por dia UTC (plano grátis: 100 mil pedidos = 2 milhões de mensagens recebidas)
    static readonly object travaArq = new();
    static string relayDia = "";
    static long relayMsgs, relaySalvo;

    static bool ContarRelay(int n)
    {
        bool salvar;
        lock (travaArq)
        {
            var hoje = DateTime.UtcNow.ToString("yyyy-MM-dd");
            if (relayDia != hoje) { relayDia = hoje; relayMsgs = 0; relaySalvo = 0; }
            relayMsgs += n;
            if (relayMsgs > COTA_RELAY) return false;
            salvar = relayMsgs - relaySalvo >= 2000;
            if (salvar) relaySalvo = relayMsgs;
        }
        if (salvar) Salvar();
        return true;
    }

    public static void Encerrar() { Tunel? t; lock (trava) { t = tunel; tunel = null; } t?.Dispose(); Salvar(); }

    // ---------- sinalização pelo Worker ----------
    /// <summary>WebSocket no Worker (sala do segredo, lado "pc"): manda a oferta e espera a resposta do celular (8 s).</summary>
    static async Task<string?> SinalizarWorkerAsync(string oferta)
    {
        if (!TemWorker) return null;
        try
        {
            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Authorization", "Bearer " + Chave);
            using var cts = new CancellationTokenSource(8000);
            var uri = new Uri(Url.TrimEnd('/').Replace("https://", "wss://").Replace("http://", "ws://") + $"/ws/{Sala}/pc");
            await ws.ConnectAsync(uri, cts.Token);
            await ws.SendAsync(Encoding.UTF8.GetBytes(oferta), WebSocketMessageType.Text, true, cts.Token);
            var buf = new byte[16 * 1024];
            while (true)
            {
                var sb = new StringBuilder();
                WebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(buf, cts.Token);
                    if (res.MessageType == WebSocketMessageType.Close) return null;
                    sb.Append(Encoding.UTF8.GetString(buf, 0, res.Count));
                } while (!res.EndOfMessage);
                var msg = sb.ToString();
                if (Decifrar(msg)?["t"]?.ToString() == "resposta") { try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { } return msg; }
            }
        }
        catch (Exception e) { Base.Log("internet: sinalização: " + e.Message); return null; }
    }

    /// <summary>Teste sem Worker: a oferta vai pelo Wi-Fi direto ao motor (comando TUNEL) e a resposta volta na mesma linha.</summary>
    public static Func<string, Task<string?>> SinalizarPelaRede(string ip) => async oferta =>
    {
        try
        {
            using var cts = new CancellationTokenSource(6000);
            using var cli = await PonteAndroid.ConectarOuFalharAsync(ip, PonteAndroid.PortaMotor, cts.Token);
            var st = cli.GetStream();
            await st.WriteAsync(Encoding.UTF8.GetBytes("TUNEL " + oferta + "\n"), cts.Token);
            using var sr = new StreamReader(st);
            return await sr.ReadLineAsync(cts.Token);
        }
        catch (Exception e) { Base.Log("internet: sinal pela rede: " + e.Message); return null; }
    };
}
