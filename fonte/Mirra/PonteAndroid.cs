using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mirra;

sealed class AppCelular
{
    public string id { get; set; } = "";
    public string nome { get; set; } = "";
    public string? icone { get; set; }
    public string cor { get; set; } = "#38BDF8";
    public string sig { get; set; } = "A";
    public bool aberto { get; set; }
}

sealed class InfoCelular
{
    public bool Conectado { get; set; }
    public bool MotorAtivo { get; set; }
    public bool SemApk { get; set; }
    public string Modelo { get; set; } = "Android";
    /// <summary>Nome que a pessoa deu ao celular (device_name, ex.: "S22"); app antigo: o modelo.</summary>
    public string Nome { get => string.IsNullOrWhiteSpace(nome) ? Modelo : nome; set => nome = value; }
    string? nome;
    public string Marca { get; set; } = "";
    public int Bateria { get; set; }
    public bool Carregando { get; set; }
    /// <summary>Estado da bateria como o SystemUI vê (nível, ligado, carregando, economia, proteção, status); muda = pedir o desenho de novo.</summary>
    public string BatChave { get; set; } = "";
    public int Temp { get; set; }
    public string Via { get; set; } = "Wi-Fi";
    public string Host { get; set; } = "127.0.0.1";
    public int Porta { get; set; } = PonteAndroid.PortaApk;
    /// <summary>Identidade do celular (do aperto de mão cifrado).</summary>
    public string CelId { get; set; } = "";
    /// <summary>Porta da Depuração sem fio que o app achou no próprio celular (0 = não sabe).</summary>
    public int PortaAdbTls { get; set; }
}

/// <summary>Ligação TCP com o celular já cifrada (aperto de mão feito): use <see cref="Fluxo"/>, nunca GetStream().</summary>
sealed class TcpSeguro : TcpClient
{
    public CanalSeguro Fluxo { get; set; } = null!;
    /// <summary>Sempre o fluxo cifrado (o NetworkStream cru só serve ao aperto de mão).</summary>
    public new CanalSeguro GetStream() => Fluxo;
}

sealed class PonteAndroid
{
    public const int PortaApk = 47910, PortaMotor = 47911, PortaDescoberta = 47912;
    public string HostAtual { get; private set; } = "127.0.0.1";
    public int PortaAtual { get; private set; } = PortaApk;
    /// <summary>Último IP do celular achado no Wi-Fi (salvo entre aberturas).</summary>
    public string? IpCelular { get; set; }
    public List<AppCelular> Apps { get; private set; } = [];
    bool appsCarregados;
    string? modeloAtual;
    DateTime proximaVarredura = DateTime.MinValue;

    public static string? AcharAdb()
    {
        string[] candidatos =
        [
            Path.Combine(Base.Raiz, "adb", "adb"),
            Path.Combine(Base.Raiz, "..", "..", "..", "..", "..", "..", "ferramentas", "adb", "adb"),
        ];
        foreach (var c in candidatos)
        {
            try { var p = Path.GetFullPath(c); if (File.Exists(p)) return p; } catch { }
        }
        return null;
    }

    InfoCelular Aceitar(InfoCelular info, string via)
    {
        info.Via = via;
        if (Pareamento.Escolhido == null) Pareamento.Escolher(info.CelId);
        Pareamento.Anotar(info.CelId, info.Nome, via == "Wi-Fi" ? info.Host : null);
        // Recarrega a lista só se trocou de celular: o mesmo celular alternando entre Wi-Fi direto e adb
        // (uma consulta Wi-Fi que falhou) recarregava os 104 ícones duas vezes seguidas.
        if (info.Modelo != modeloAtual) { appsCarregados = false; modeloAtual = info.Modelo; celApps = info.CelId; }
        bool mudou = HostAtual != info.Host;
        if (mudou || PortaAtual != info.Porta) Base.Log($"celular via {via} ({info.Host}:{info.Porta})");
        HostAtual = info.Host;
        PortaAtual = info.Porta;
        if (mudou) try { ViaMudou?.Invoke(info.Host, via); } catch (Exception e) { Base.Log("ViaMudou: " + e.Message); }
        if (!appsCarregados && !LerCacheApps()) _ = CarregarAppsAsync();
        if (via != "Internet" && !internetPareado && info.MotorAtivo && Interlocked.Exchange(ref pareando, 1) == 0)
            _ = Task.Run(async () =>
            {
                try { if (await EncaminharMotorAsync() && await Internet.ParearAsync(HostAtual)) internetPareado = true; }
                finally { Volatile.Write(ref pareando, 0); }
            });
        return info;
    }

    /// <summary>Segredo do modo internet já entregue ao motor nesta execução (pelo Wi-Fi/cabo).</summary>
    bool internetPareado;
    int pareando;

    /// <summary>Serial do ADB usado na porta encaminhada (127.0.0.1); com cabo e Wi-Fi juntos o "primeiro" podia ser o outro.</summary>
    string? serialEncaminhado;

    async Task<InfoCelular?> ViaAdbAsync(string adb, string serial, bool tentarSubirMotor)
    {
        serialEncaminhado = serial;
        await PrepararPeloAdbAsync(adb, serial);
        await RodarAdbAsync(adb, $"-s {serial} forward tcp:{PortaApk} tcp:{PortaApk}");
        var info = await ConsultarPortaAsync("127.0.0.1", PortaApk);
        // Só sobe (e mata) o motor se ele não estiver rodando: reiniciar derruba as janelas de app abertas
        if (tentarSubirMotor && (info == null || !info.MotorAtivo))
        {
            await SubirMotorNoCelularAsync(adb, serial);
            await RodarAdbAsync(adb, $"-s {serial} forward tcp:{PortaApk} tcp:{PortaApk}");
            info = await ConsultarPortaAsync("127.0.0.1", PortaApk) ?? info;
        }
        else if (info?.MotorAtivo == true && !motorConferido)
        {
            // pelo cabo também: motor antigo continua rodando depois de atualizar o Mirra
            var velho = await MotorDesatualizadoAsync();
            if (velho != null) motorConferido = true;
            if (velho == true)
            {
                await SubirMotorNoCelularAsync(adb, serial);
                await RodarAdbAsync(adb, $"-s {serial} forward tcp:{PortaApk} tcp:{PortaApk}");
                info = await ConsultarPortaAsync("127.0.0.1", PortaApk) ?? info;
            }
        }
        return info != null && EhOEscolhido(info) ? Aceitar(info, SemFio(serial) ? "Wi-Fi" : "Cabo USB") : null;
    }

    DateTime proximaSubidaCabo = DateTime.MinValue, proximaSubidaRede = DateTime.MinValue;
    int portaAdbTls;

    public async Task<InfoCelular> VerificarAsync(bool tentarSubirMotor = false)
    {
        // 0. Cabo USB ligado: sempre na frente do Wi-Fi (atraso quase zero e nunca corta)
        var adb = AcharAdb();
        string? usb = adb != null ? await PrimeiroSerialAsync(adb, soUsb: true) : null;
        if (usb != null)
        {
            // cabo plugado com o motor parado (celular reiniciou): sobe sozinho, no máximo a cada 30 s, sem esperar o clique
            bool subir = tentarSubirMotor || DateTime.Now >= proximaSubidaCabo;
            if (!tentarSubirMotor && subir) proximaSubidaCabo = DateTime.Now.AddSeconds(30);
            var viaCabo = await ViaAdbAsync(adb!, usb, subir);
            if (viaCabo != null && EhOEscolhido(viaCabo)) return viaCabo;
        }

        // 1. Wi-Fi direto: último IP conhecido do celular (app Mirra na porta 47910)
        if (!string.IsNullOrEmpty(IpCelular))
        {
            var info = await ConsultarPortaAsync(IpCelular, PortaApk);
            if (info != null && !EhOEscolhido(info)) info = null;
            if (info != null)
            {
                if (info.PortaAdbTls > 0) portaAdbTls = info.PortaAdbTls;
                // Motor parado (celular reiniciou): sobe sozinho pela Depuração sem fio, no máximo a cada 30 s
                bool subirRede = tentarSubirMotor || DateTime.Now >= proximaSubidaRede;
                if (!info.MotorAtivo && !tentarSubirMotor && subirRede) proximaSubidaRede = DateTime.Now.AddSeconds(30);
                if (!info.MotorAtivo && subirRede && await SubirMotorAsync())
                    info = await ConsultarPortaAsync(IpCelular, PortaApk) ?? info;
                else if (info.MotorAtivo && !motorConferido)
                {
                    // Motor antigo continua rodando depois de atualizar o Mirra: troca se o jar do celular for outro
                    // Só dá por conferido quando conseguiu comparar (sem ADB conectado tenta de novo no próximo ciclo)
                    var velho = await MotorDesatualizadoAsync();
                    if (velho != null) motorConferido = true;
                    if (velho == true && await SubirMotorAsync())
                        info = await ConsultarPortaAsync(IpCelular, PortaApk) ?? info;
                    // sem ADB: motor novo se atualiza pela própria ligação (o antigo não sabe e fica até ligar o cabo)
                    else if (velho == null && await AtualizarMotorPelaRedeAsync(IpCelular))
                        info = await ConsultarPortaAsync(IpCelular, PortaApk) ?? info;
                }
                if (info.MotorAtivo && motorConferido && !appConferido) { appConferido = true; _ = AtualizarAppPelaRedeAsync(IpCelular); }
                return Aceitar(info, "Wi-Fi");
            }
        }

        // 2. Cabo USB ou depuração já conectada: porta encaminhada pelo ADB
        string? serial = adb != null ? await PrimeiroSerialAsync(adb) : null;
        if (serial != null && serial != usb)
        {
            var info = await ViaAdbAsync(adb!, serial, tentarSubirMotor);
            if (info != null && EhOEscolhido(info)) return info;
        }

        // 3. Procura o celular na rede (broadcast UDP; no máximo a cada 4 s)
        if (DateTime.UtcNow >= proximaVarredura)
        {
            proximaVarredura = DateTime.UtcNow.AddSeconds(4);
            // vários celulares na rede: o escolhido; sem escolhido, o primeiro pareado que aceitar
            foreach (var (ip, id) in await ProcurarTodosNaRedeAsync())
            {
                if (Pareamento.Escolhido is { } e && id != null && id != e) continue;
                var info = await ConsultarPortaAsync(ip, PortaApk);
                if (info == null || !EhOEscolhido(info)) continue;
                IpCelular = ip;
                Base.Log("celular achado na rede: " + ip);
                return Aceitar(info, "Wi-Fi");
            }
        }

        // 4. Internet (4G/5G): túnel pelo Worker da Cloudflare; aparece como 127.0.0.3 (abre em segundo plano)
        if (Internet.TemWorker)
        {
            var abrindo = Internet.GarantirAsync(15_000);
            if (Internet.Pronto || await Task.WhenAny(abrindo, Task.Delay(serial != null ? 0 : 1500)) == abrindo && abrindo.Result)
            {
                var info = await ConsultarPortaAsync(Internet.HostLocal, PortaMotor);
                if (info != null && EhOEscolhido(info)) return Aceitar(info, "Internet");
            }
        }

        if (serial != null)
        {
            string mod =(await RodarAdbAsync(adb!,$"-s {serial} shell getprop ro.product.model")).Trim();
            return new InfoCelular { Conectado = true, MotorAtivo = false, SemApk = true, Modelo = string.IsNullOrEmpty(mod) ? "Android" : mod, Via = "Cabo USB" };
        }
        return new InfoCelular { Conectado = false };
    }

    /// <summary>Testes: fala direto com o motor neste IP.</summary>
    internal void DefinirAlvo(string host) { HostAtual = host; PortaAtual = PortaMotor; }

    /// <summary>Endereço digitado pela pessoa (ex.: 192.168.0.15). Devolve true se o app Mirra respondeu.</summary>
    public async Task<bool> UsarEnderecoAsync(string texto)
    {
        string ip = texto.Trim();
        int i = ip.IndexOf(':');
        if (i > 0) ip = ip[..i];
        if (!IPAddress.TryParse(ip, out _)) return false;
        var info = await ConsultarPortaAsync(ip, PortaApk);
        if (info == null) return false;
        IpCelular = ip;
        return true;
    }

    /// <summary>Um por vez: com um celular escolhido, os outros pareados não servem (o cabo escolhe o dele antes).</summary>
    static bool EhOEscolhido(InfoCelular i) => Pareamento.Escolhido is not { } e || i.CelId == e;

    /// <summary>Manda "MIRRA?" por broadcast em cada placa de rede ativa; cada celular responde direto (não precisa
    /// liberar o firewall) com o INFO e a identidade dele.</summary>
    public static async Task<List<(string ip, string? id)>> ProcurarTodosNaRedeAsync(int msEspera = 1200)
    {
        var alvos = new List<(IPAddress local, IPAddress bc)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                    var ip = ua.Address.GetAddressBytes();
                    var mk = ua.IPv4Mask.GetAddressBytes();
                    if (ip[0] == 169 && ip[1] == 254) continue;
                    var bc = new byte[4];
                    for (int k = 0; k < 4; k++) bc[k] = (byte)(ip[k] | ~mk[k]);
                    alvos.Add((ua.Address, new IPAddress(bc)));
                }
            }
        }
        catch { }

        bool varrer = Environment.TickCount64 - ultimaVarredura > 20_000;
        if (varrer) ultimaVarredura = Environment.TickCount64;
        var tarefas = alvos.Select(async a =>
        {
            var achados = new List<(string, string?)>();
            try
            {
                using var udp = new UdpClient(new IPEndPoint(a.local, 0)) { EnableBroadcast = true };
                byte[] q = Encoding.UTF8.GetBytes("MIRRA?");
                await udp.SendAsync(q, q.Length, new IPEndPoint(a.bc, PortaDescoberta));
                await udp.SendAsync(q, q.Length, new IPEndPoint(IPAddress.Broadcast, PortaDescoberta));
                // Firewall do Linux (ufw) barra a resposta de um broadcast; pergunta direta a cada endereço passa.
                // Só em rede de casa (até 256 endereços), no máximo a cada 20 s.
                var bl = a.local.GetAddressBytes(); var bb = a.bc.GetAddressBytes();
                if (bl[0] == bb[0] && bl[1] == bb[1] && bl[2] == bb[2] && varrer)
                    for (int h = bb[3] - 1; h > 0 && h > bb[3] - 255; h--)
                    {
                        if (h == bl[3]) continue;
                        try { await udp.SendAsync(q, q.Length, new IPEndPoint(new IPAddress([bl[0], bl[1], bl[2], (byte)h]), PortaDescoberta)); } catch (SocketException) { }
                    }
                using var cts = new CancellationTokenSource(msEspera);
                while (true)
                {
                    var r = await udp.ReceiveAsync(cts.Token);
                    string txt = Encoding.UTF8.GetString(r.Buffer);
                    if (!txt.StartsWith("MIRRA ")) continue;
                    string? id = null;
                    try { id = JsonDocument.Parse(txt[6..]).RootElement.TryGetProperty("id", out var v) ? v.GetString() : null; } catch { }
                    string ip = r.RemoteEndPoint.Address.ToString();
                    if (achados.All(x => x.Item1 != ip)) achados.Add((ip, id));
                    if (achados.Count == 1) cts.CancelAfter(Math.Min(msEspera, 300)); // os outros respondem junto
                }
            }
            catch { }
            return achados;
        }).ToList();
        var todos = new List<(string ip, string? id)>();
        foreach (var l in await Task.WhenAll(tarefas))
            foreach (var x in l) if (todos.All(y => y.ip != x.Item1)) todos.Add(x);
        return todos;
    }

    static long ultimaVarredura = -60_000;

    static bool SemFio(string serial) => serial.Contains(':') || serial.Contains("_adb-tls-connect");

    /// <summary>Primeiro aparelho do "adb devices" (soUsb: só os de cabo).</summary>
    static async Task<string?> PrimeiroSerialAsync(string adb, bool soUsb = false) =>
        (await RodarAdbAsync(adb, "devices")).Split('\n').Select(x => x.Trim()).Where(x => x.EndsWith("\tdevice"))
            .Select(x => x.Split('\t')[0]).FirstOrDefault(s => !soUsb || !SemFio(s));

    bool motorConferido;

    string? JarMotorLocal()
    {
        string jar = Path.Combine(Base.Android, "mirra-motor.jar");
        if (!File.Exists(jar))
            jar = Path.GetFullPath(Path.Combine(Base.Raiz, "..", "..", "..", "..", "..", "..", "android", "bin", "mirra-motor.jar"));
        return File.Exists(jar) ? jar : null;
    }

    /// <summary>true = jar do celular é outro; false = igual; null = não deu para conferir (sem ADB conectado).</summary>
    async Task<bool?> MotorDesatualizadoAsync()
    {
        try
        {
            var adb = AcharAdb();
            string? jar = JarMotorLocal();
            if (jar == null) return false;
            if (adb == null) return null; // sem ADB: confere pela rede (AtualizarMotorPelaRedeAsync)
            string? serial = await SerialOuReconectarAsync(adb, 1);
            if (serial == null) return null;
            string local = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(jar))).ToLowerInvariant();
            string remoto = (await RodarAdbAsync(adb, $"-s {serial} shell md5sum /data/local/tmp/mirra-motor.jar")).Trim().ToLowerInvariant();
            if (remoto.Length < 32) return null;
            bool velho = !remoto.StartsWith(local);
            if (velho) Base.Log("motor desatualizado no celular: trocando");
            return velho;
        }
        catch (Exception e) { Base.Log("conferir motor: " + e.Message); return null; }
    }

    bool redeSemMd5;

    /// <summary>Sem ADB: pergunta o MD5 ao motor; se for outro, manda o jar novo ("ATUALIZAR md5" + base64 até FIM)
    /// e espera ele reiniciar. true = trocou. Motor antigo não conhece MD5: desiste até a próxima abertura.</summary>
    async Task<bool> AtualizarMotorPelaRedeAsync(string host)
    {
        if (redeSemMd5) return false;
        try
        {
            string? jar = JarMotorLocal();
            if (jar == null) return false;
            byte[] bytes = File.ReadAllBytes(jar);
            string local = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(bytes)).ToLowerInvariant();
            string? remoto = null;
            try { remoto = (await PerguntarAsync(host, PortaMotor, "MD5", 4000, (sr, ct) => sr.ReadLineAsync(ct).AsTask()))?.Trim().ToLowerInvariant(); }
            catch { }
            if (remoto == null || remoto.Length != 32 || !remoto.All(Uri.IsHexDigit))
            {
                redeSemMd5 = true;
                Base.Log("motor: versão antiga não se atualiza pela rede (precisa do cabo ou da depuração sem fio uma vez)");
                return false;
            }
            motorConferido = true;
            if (remoto == local) return false;
            Base.Log("motor desatualizado no celular: trocando pela rede");
            using (var cts = new CancellationTokenSource(60000))
            {
                using var cli = await ConectarOuFalharAsync(host, PortaMotor, cts.Token);
                var st = cli.Fluxo;
                async Task Linha(string l) => await st.WriteAsync(Encoding.ASCII.GetBytes(l + "\n"), cts.Token);
                await Linha("ATUALIZAR " + local);
                for (int i = 0; i < bytes.Length; i += 48 * 1024)
                    await Linha(Convert.ToBase64String(bytes, i, Math.Min(48 * 1024, bytes.Length - i)));
                await Linha("FIM");
                using var sr = new StreamReader(st, Encoding.UTF8);
                string? r = await sr.ReadLineAsync(cts.Token);
                if (r != "OK") { Base.Log("atualizar motor pela rede: " + (r ?? "sem resposta")); return false; }
            }
            for (int i = 0; i < 24; i++)
            {
                await Task.Delay(500);
                if (i < 4) continue; // o antigo ainda está saindo
                try
                {
                    string? m = (await PerguntarAsync(host, PortaMotor, "MD5", 2000, (sr, ct) => sr.ReadLineAsync(ct).AsTask()))?.Trim();
                    if (m == local) { Base.Log("motor atualizado pela rede"); return true; }
                }
                catch { }
            }
            Base.Log("motor não voltou depois de atualizar pela rede");
            return false;
        }
        catch (Exception e) { Base.Log("atualizar motor pela rede: " + e.Message); return false; }
    }

    bool appConferido;

    static string? ApkLocal()
    {
        string apk = Path.Combine(Base.Android, "Mirra.apk");
        if (!File.Exists(apk)) apk = Path.GetFullPath(Path.Combine(Base.Raiz, "..", "..", "..", "..", "..", "..", "android", "bin", "Mirra.apk"));
        return File.Exists(apk) ? apk : null;
    }

    /// <summary>App do celular igual ao do PC, sem ADB (uma vez por abertura): "MD5APK" e, se for outro, "APK md5" + base64 até FIM;
    /// o motor instala por cima (o Android só aceita com a mesma assinatura).</summary>
    async Task AtualizarAppPelaRedeAsync(string host)
    {
        try
        {
            if (ApkLocal() is not { } apk) return;
            byte[] bytes = File.ReadAllBytes(apk);
            string local = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(bytes)).ToLowerInvariant();
            string? remoto = (await PerguntarAsync(host, PortaMotor, "MD5APK", 6000, (sr, ct) => sr.ReadLineAsync(ct).AsTask()))?.Trim();
            if (remoto == null || remoto.Length != 32 || remoto == local) return;
            Base.Log("app do celular desatualizado: trocando pela rede");
            using var cts = new CancellationTokenSource(120000);
            using var cli = await ConectarOuFalharAsync(host, PortaMotor, cts.Token);
            var st = cli.Fluxo;
            async Task Linha(string l) => await st.WriteAsync(Encoding.ASCII.GetBytes(l + "\n"), cts.Token);
            await Linha("APK " + local);
            for (int i = 0; i < bytes.Length; i += 48 * 1024) await Linha(Convert.ToBase64String(bytes, i, Math.Min(48 * 1024, bytes.Length - i)));
            await Linha("FIM");
            using var sr = new StreamReader(st, Encoding.UTF8);
            Base.Log("app do celular pela rede: " + (await sr.ReadLineAsync(cts.Token) ?? "sem resposta"));
        }
        catch (Exception e) { Base.Log("atualizar app pela rede: " + e.Message); }
    }

    readonly HashSet<string> preparados = [];

    /// <summary>Pelo cabo/depuração (uma vez por aparelho em cada abertura): app do celular igual ao do PC e
    /// pareamento sem QR code (o adb já prova que o celular é da pessoa).</summary>
    async Task PrepararPeloAdbAsync(string adb, string serial)
    {
        if (!preparados.Add(serial)) return;
        try
        {
            if (ApkLocal() is { } apk)
            {
                string caminho = (await RodarAdbAsync(adb, $"-s {serial} shell pm path com.finjackin.mirra")).Split('\n').Select(x => x.Trim())
                    .FirstOrDefault(x => x.StartsWith("package:") && x.EndsWith("base.apk"))?[8..] ?? "";
                string local = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(apk))).ToLowerInvariant();
                string remoto = caminho.Length > 0 ? (await RodarAdbAsync(adb, $"-s {serial} shell md5sum \"{caminho}\"")).Trim().ToLowerInvariant() : "";
                if (!remoto.StartsWith(local))
                    Base.Log($"app do celular {(caminho.Length > 0 ? "desatualizado" : "ausente")}: " + (await RodarAdbAsync(adb, $"-s {serial} install -r \"{apk}\"", true)).Trim().Replace("\n", " "));
            }

            const string uri = "content://com.finjackin.mirra.pareamento";
            static string? Campo(string saida, string nome) => Regex.Match(saida, nome + @"=([0-9a-zA-Z]+)") is { Success: true } m ? m.Groups[1].Value : null;
            string? id = Campo(await RodarAdbAsync(adb, $"-s {serial} shell \"content call --uri {uri} --method id\""), "id");
            if (id == null || id.Length != 32) { preparados.Remove(serial); Base.Log("pareamento pelo cabo: o app do celular não respondeu"); return; }
            if (Pareamento.De(id) is { } c)
            {
                string prova = Convert.ToHexString(Seguro.Hmac(c.Chave, "mirra-confere")).ToLowerInvariant();
                string r = await RodarAdbAsync(adb, $"-s {serial} shell \"content call --uri {uri} --method confere --arg '{Pareamento.PcId}|{prova}'\"");
                if (Campo(r, "ok") == "true") return;
            }
            var k = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            string nome = Convert.ToHexString(Encoding.UTF8.GetBytes(Pareamento.NomePc)).ToLowerInvariant();
            string res = await RodarAdbAsync(adb, $"-s {serial} shell \"content call --uri {uri} --method parear --arg '{Pareamento.PcId}|{Convert.ToHexString(k).ToLowerInvariant()}|{nome}'\"");
            if (Campo(res, "id") == id) Pareamento.SalvarDoCabo(id, k, null);
            else { preparados.Remove(serial); Base.Log("pareamento pelo cabo falhou: " + res.Trim()); }
        }
        catch (Exception e) { preparados.Remove(serial); Base.Log("preparar pelo cabo: " + e.Message); }
    }

    /// <summary>Sobe o motor pelo ADB. Devolve false se não há ADB conectado (aí a tela pede o pareamento).</summary>
    public async Task<bool> SubirMotorAsync()
    {
        var adb = AcharAdb();
        if (adb == null) return false;
        string? serial = await SerialOuReconectarAsync(adb, 3);
        if (serial == null) return false;
        await SubirMotorNoCelularAsync(adb, serial);
        string host = string.IsNullOrEmpty(IpCelular) ? "127.0.0.1" : IpCelular;
        if (host == "127.0.0.1") await RodarAdbAsync(adb, $"-s {serial} forward tcp:{PortaApk} tcp:{PortaApk}");
        for (int i = 0; i < 8; i++)
        {
            var info = await ConsultarPortaAsync(host, PortaApk);
            if (info?.MotorAtivo == true) return true;
            await Task.Delay(500);
        }
        return false;
    }

    /// <summary>Pareamento da Depuração sem fio (Android 11+): "adb pair ip:porta código", depois conecta e sobe o motor.</summary>
    public async Task<(bool ok, string msg)> ParearAsync(string endereco, string codigo)
    {
        var adb = AcharAdb();
        if (adb == null) return (false, "Falta o ADB na pasta do Mirra. Baixe o Mirra de novo.");
        endereco = endereco.Trim();
        codigo = codigo.Trim().Replace(" ", "");
        if (!endereco.Contains(':') && !string.IsNullOrEmpty(IpCelular) && int.TryParse(endereco, out _))
            endereco = IpCelular + ":" + endereco;
        if (!endereco.Contains(':')) return (false, "Digite o endereço inteiro, com dois-pontos e porta (ex.: 192.168.0.15:37123).");
        if (codigo.Length != 6 || !codigo.All(char.IsDigit)) return (false, "O código tem 6 números.");
        string saida = await RodarAdbAsync(adb, $"pair {endereco} {codigo}", true);
        Base.Log("adb pair: " + saida.Trim().Replace("\r", "").Replace("\n", " | "));
        if (!saida.Contains("Successfully paired", StringComparison.OrdinalIgnoreCase))
            return (false, "Pareamento recusado. Confira endereço e código (o código muda cada vez que a janela de pareamento abre).");
        string ip = endereco[..endereco.IndexOf(':')];
        IpCelular ??= ip;
        await ConectarSemFioAsync(adb, ip, 10);
        if (await PrimeiroSerialAsync(adb) == null)
            return (false, "Pareado, mas a conexão não abriu. Deixe a tela Depuração sem fio aberta no celular e toque em Ativar de novo.");
        return await SubirMotorAsync()
            ? (true, "Motor ativo. Já pode abrir os apps.")
            : (false, "Conectado, mas o motor não subiu. Detalhes em usuario\\relatorios\\mirra.log.");
    }

    /// <summary>Aparelho do ADB; sem nenhum e já pareado antes, reconecta sozinho pela Depuração sem fio.</summary>
    async Task<string?> SerialOuReconectarAsync(string adb, int tentativas)
    {
        string? serial = await PrimeiroSerialAsync(adb);
        if (serial != null || string.IsNullOrEmpty(IpCelular)) return serial;
        await ConectarSemFioAsync(adb, IpCelular, tentativas, portaAdbTls);
        return await PrimeiroSerialAsync(adb);
    }

    /// <summary>Acha a porta da Depuração sem fio pelo mDNS do adb (_adb-tls-connect) e conecta.</summary>
    static async Task ConectarSemFioAsync(string adb, string ip, int tentativas, int portaApp = 0)
    {
        for (int t = 0; t < tentativas; t++)
        {
            if (await PrimeiroSerialAsync(adb) != null) return;
            // Porta contada pelo próprio app (o mDNS do PC muitas vezes não vê o anúncio)
            if (portaApp > 0)
            {
                string ra = await RodarAdbAsync(adb, $"connect {ip}:{portaApp}");
                Base.Log($"adb connect {ip}:{portaApp} (porta do app): " + ra.Trim());
                if (await PrimeiroSerialAsync(adb) != null) return;
            }
            string lista = await RodarAdbAsync(adb, "mdns services");
            foreach (var linha in lista.Split('\n'))
            {
                if (!linha.Contains("_adb-tls-connect")) continue;
                var m = Regex.Match(linha, @"(\d+\.\d+\.\d+\.\d+):(\d+)");
                if (m.Success && m.Groups[1].Value == ip)
                {
                    string r = await RodarAdbAsync(adb, $"connect {m.Value}");
                    Base.Log("adb connect " + m.Value + ": " + r.Trim());
                    if (await PrimeiroSerialAsync(adb) != null) return;
                }
            }
            // Celular com "adb tcpip 5555" (porta fixa, sem anúncio mDNS)
            string r5555 = await RodarAdbAsync(adb, $"connect {ip}:5555");
            if (r5555.Contains("connected to", StringComparison.OrdinalIgnoreCase)) Base.Log($"adb connect {ip}:5555: {r5555.Trim()}");
            if (t < tentativas - 1) await Task.Delay(700);
        }
    }

    async Task SubirMotorNoCelularAsync(string adb, string serial)
    {
        try
        {
            string apk = Path.Combine(Base.Android, "Mirra.apk");
            string pm = await RodarAdbAsync(adb, $"-s {serial} shell pm path com.finjackin.mirra");
            if (!pm.Contains("package:") && File.Exists(apk))
                Base.Log("instalar apk: " + (await RodarAdbAsync(adb, $"-s {serial} install \"{apk}\"", true)).Trim());

            string? jar = JarMotorLocal();
            if (jar == null) { Base.Log("motor: mirra-motor.jar não encontrado"); return; }
            // Encerra motor antigo (senão a porta 47911 fica com a versão velha)
            await RodarAdbAsync(adb, $"-s {serial} shell pkill -f com.finjackin.mirra.motor.MotorMain");
            await RodarAdbAsync(adb, $"-s {serial} push \"{jar}\" /data/local/tmp/mirra-motor.jar");
            Process.Start(new ProcessStartInfo(adb, $"-s {serial} shell \"CLASSPATH=/data/local/tmp/mirra-motor.jar nohup app_process /system/bin com.finjackin.mirra.motor.MotorMain >/dev/null 2>&1 &\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });
            await Task.Delay(900);
            Base.Log($"motor enviado para {serial}");
        }
        catch (Exception e) { Base.Log("subir motor: " + e.Message); }
    }

    /// <summary>INFO só do app (leve, sem ADB): a cor da bateria troca em até 1 s quando o tipo de carga muda.</summary>
    public Task<InfoCelular?> InfoRapidaAsync(InfoCelular u) =>
        u.Conectado && u.Porta == PortaApk && !string.IsNullOrEmpty(u.Host) ? ConsultarPortaAsync(u.Host, u.Porta) : Task.FromResult<InfoCelular?>(null);

    async Task<InfoCelular?> ConsultarPortaAsync(string host, int porta)
    {
        try
        {
            string celId = "";
            string? linha = await PerguntarAsync(host, porta, "INFO", host == "127.0.0.1" ? 1500 : 2500, (sr, ct) => sr.ReadLineAsync(ct).AsTask(), c => celId = c);
            if (string.IsNullOrWhiteSpace(linha)) return null;
            using var doc = JsonDocument.Parse(linha);
            var r = doc.RootElement;
            return new InfoCelular
            {
                Conectado = true,
                MotorAtivo = porta == PortaMotor || (r.TryGetProperty("motor", out var m) && m.GetBoolean()),
                Modelo = r.TryGetProperty("modelo", out var md) ? md.GetString() ?? "Android" : "Android",
                Nome = r.TryGetProperty("nome", out var nm) ? nm.GetString() ?? "" : "",
                Marca = r.TryGetProperty("marca", out var mc) ? mc.GetString() ?? "" : "",
                Bateria = r.TryGetProperty("bateria", out var bt) ? bt.GetInt32() : 0,
                Carregando = r.TryGetProperty("carregando", out var cg) && cg.ValueKind == JsonValueKind.True, // app antigo não manda
                BatChave = r.TryGetProperty("batk", out var bk) ? bk.GetString() ?? "" : "",
                Temp = r.TryGetProperty("temp", out var tp) ? tp.GetInt32() : 0,
                Host = host,
                Porta = porta,
                CelId = celId,
                PortaAdbTls = r.TryGetProperty("adbtls", out var at) && at.ValueKind == JsonValueKind.Number ? at.GetInt32() : 0,
            };
        }
        catch (NaoPareadoException e)
        {
            NaoPareado = DateTime.UtcNow;
            if (DateTime.UtcNow - ultimoAvisoNaoPareado > TimeSpan.FromMinutes(1)) { ultimoAvisoNaoPareado = DateTime.UtcNow; Base.Log($"celular em {host}: {e.Message}"); }
            return null;
        }
        catch { return null; }
    }

    /// <summary>Última vez que um celular respondeu mas recusou este PC (não pareado): a interface pede o QR code.</summary>
    public DateTime NaoPareado { get; private set; } = DateTime.MinValue;
    DateTime ultimoAvisoNaoPareado = DateTime.MinValue;

    /// <summary>Lista de apps mudou (carregada pela primeira vez ou app instalado/removido no celular).</summary>
    public event Action? AppsMudaram;
    int carregando;
    bool appsDoMotor;
    DateTime proximaConferencia = DateTime.MinValue;

    /// <summary>Lê os apps do celular: primeiro pelo motor (ícones 128 px, servem para o Menu Iniciar), senão pelo app Mirra (48 px).</summary>
    public async Task<List<AppCelular>> CarregarAppsAsync()
    {
        if (Interlocked.Exchange(ref carregando, 1) == 1) return Apps;
        try
        {
            var (seq, boot) = await SeqAppsAsync(-1); // antes da lista: mudança durante a leitura aparece na próxima conferência
            var lista = await PedirListaMotorAsync("APPS 128", 20000);
            bool doMotor = lista != null;
            lista ??= await PedirListaAsync(HostAtual, PortaAtual, "APPS", 20000);
            if (lista != null && lista.Count > 0)
            {
                Apps = lista;
                appsDoMotor = doMotor;
                appsCarregados = true;
                proximaConferencia = DateTime.UtcNow.AddSeconds(30);
                seqApps = seq; bootApps = boot;
                if (doMotor) SalvarCacheApps();
                Base.Log($"apps do celular: {lista.Count} (ícones {(lista.Any(a => a.icone != null) ? "ok" : "sem")})");
                AppsMudaram?.Invoke();
            }
        }
        catch (Exception e) { Base.Log("carregar apps: " + e.Message); }
        finally { Volatile.Write(ref carregando, 0); }
        return Apps;
    }

    /// <summary>A cada 30 s pede ao motor só pacote+nome; se algo mudou, recarrega com ícones.</summary>
    public async Task ConferirMudancasAsync()
    {
        if (!appsCarregados || Volatile.Read(ref carregando) == 1 || DateTime.UtcNow < proximaConferencia) return;
        proximaConferencia = DateTime.UtcNow.AddSeconds(30);
        // motor novo: pergunta ao Android só se algum pacote mudou desde a última vez (getChangedPackages), sem montar a lista
        if (seqApps >= 0)
        {
            var (seq, boot) = await SeqAppsAsync(seqApps);
            if (seq >= 0 && boot == bootApps)
            {
                if (seq == seqApps) return;
                Base.Log("apps do celular mudaram: recarregando");
                await CarregarAppsAsync();
                return;
            }
        }
        var novo = await SeqAppsAsync(-1); // celular reiniciou (sequência zerou): confere a lista uma vez e guarda a nova
        var leve = await PedirListaMotorAsync("LISTA", 8000);
        if (leve == null || leve.Count == 0) return;
        static string Chave(IEnumerable<AppCelular> l) => string.Join("\n", l.Select(a => a.id + "\t" + a.nome).OrderBy(x => x, StringComparer.Ordinal));
        if (appsDoMotor && Chave(leve) == Chave(Apps)) // sem motor antes = ícones pequenos: recarrega pelo motor
        {
            if (novo.seq >= 0) { (seqApps, bootApps) = novo; SalvarCacheApps(); }
            return;
        }
        Base.Log("apps do celular mudaram: recarregando");
        await CarregarAppsAsync();
    }

    // Cache dos apps (com ícones) por celular: reconectar não pede os 78 ícones de novo; só "MUDOU seq" ao motor
    string celApps = "";
    long seqApps = -1, bootApps = -1;
    string ArquivoApps => Path.Combine(Base.Usuario, $"apps-{(celApps.Length > 0 ? celApps : "x")}.json");

    sealed class CacheApps { public long seq { get; set; } public long boot { get; set; } public List<AppCelular> apps { get; set; } = []; }

    bool LerCacheApps()
    {
        try
        {
            if (!File.Exists(ArquivoApps)) return false;
            var c = JsonSerializer.Deserialize<CacheApps>(File.ReadAllText(ArquivoApps));
            if (c == null || c.apps.Count == 0) return false;
            Apps = c.apps; appsDoMotor = true; appsCarregados = true; seqApps = c.seq; bootApps = c.boot;
            proximaConferencia = DateTime.MinValue; // confere já na próxima volta
            Base.Log($"apps do celular: {c.apps.Count} (do cache)");
            AppsMudaram?.Invoke();
            return true;
        }
        catch (Exception e) { Base.Log("cache de apps: " + e.Message); return false; }
    }

    void SalvarCacheApps()
    {
        try { File.WriteAllText(ArquivoApps, JsonSerializer.Serialize(new CacheApps { seq = seqApps, boot = bootApps, apps = Apps })); }
        catch (Exception e) { Base.Log("cache de apps: " + e.Message); }
    }

    /// <summary>Motor "MUDOU seq" -> (sequência atual, minuto do boot); (-1, -1) = motor antigo ou falhou.</summary>
    async Task<(long seq, long boot)> SeqAppsAsync(long desde)
    {
        string? r = await ControleAsync("MUDOU " + desde, 4000);
        var p = (r ?? "").Split(' ');
        return p.Length >= 4 && p[0] == "OK" && long.TryParse(p[1], out var sq) && long.TryParse(p[3], out var bt) ? (sq, bt) : (-1, -1);
    }

    async Task<List<AppCelular>?> PedirListaMotorAsync(string cmd, int ms) =>
        await EncaminharMotorAsync() ? await PedirListaAsync(HostAtual, PortaMotor, cmd, ms) : null;

    /// <summary>Cabo USB (127.0.0.1): o motor também precisa de porta encaminhada pelo ADB. false = sem ADB/aparelho.</summary>
    async Task<bool> EncaminharMotorAsync()
    {
        if (HostAtual != "127.0.0.1") return true;
        var adb = AcharAdb();
        string? serial = serialEncaminhado ?? (adb != null ? await PrimeiroSerialAsync(adb) : null);
        if (adb == null || serial == null) return false;
        await RodarAdbAsync(adb, $"-s {serial} forward tcp:{PortaMotor} tcp:{PortaMotor}");
        return true;
    }

    /// <summary>Controles da Central (motor): manda uma linha e devolve a linha de resposta; null = não deu.</summary>
    public async Task<string?> ControleAsync(string cmd, int ms = 8000)
    {
        try { return await EncaminharMotorAsync() ? await PerguntarAsync(HostAtual, PortaMotor, cmd, ms, (sr, ct) => sr.ReadLineAsync(ct).AsTask()) : null; }
        catch (Exception e) { Base.Log($"controle {cmd.Split(' ')[0]}: {e.Message}"); return null; }
    }

    /// <summary>
    /// Bateria da barra de status desenhada pelo próprio celular (motor "BATERIA": cópia do SamsungBatteryMeterDrawable, com a
    /// fonte e o Skia dele), cabendo em maxW x maxH px. PNG transparente onde o número é recortado; null = não deu.
    /// </summary>
    public async Task<(string chave, byte[] png)?> BateriaAsync(int maxW, int maxH, bool claro, string modo = "")
    {
        string? r = await ControleAsync($"BATERIA {maxW} {maxH} {(claro ? 1 : 0)}{(modo != "" ? " " + modo : "")}", 4000);
        if (r == null || r.StartsWith("ERRO")) { if (r != null) Base.Log("bateria: " + r); return null; }
        int i = r.IndexOf(' ');
        if (i <= 0) return null;
        try { var b = Convert.FromBase64String(r[(i + 1)..].Trim()); return b.Length > 8 ? (r[..i], b) : null; }
        catch { return null; }
    }

    /// <summary>Selo de carregando do One UI: raio + número (PNG do contêiner 78x22 na unidade u px).</summary>
    public async Task<(string chave, byte[] png)?> ChipAsync(float u, bool claro)
    {
        string? r = await ControleAsync(FormattableString.Invariant($"CHIP {u:0.###} {(claro ? 1 : 0)}"), 4000);
        if (r == null || r.StartsWith("ERRO")) { if (r != null) Base.Log("chip: " + r); return null; }
        int i = r.IndexOf(' ');
        if (i <= 0) return null;
        try { return (r[..i], Convert.FromBase64String(r[(i + 1)..].Trim())); } catch { return null; }
    }

    /// <summary>Onda verde do selo (Lottie do SystemUI) em grade de 8 colunas, WebP; null = não deu.</summary>
    public async Task<byte[]?> OndaAsync(float u, int quadros)
    {
        string? r = await ControleAsync(FormattableString.Invariant($"ONDA {u:0.###} {quadros}"), 20000);
        if (r == null || r.StartsWith("ERRO")) { if (r != null) Base.Log("onda: " + r); return null; }
        try { return Convert.FromBase64String(r.Trim()); } catch { return null; }
    }

    /// <summary>Print da tela do celular (PNG); null = não deu.</summary>
    public async Task<byte[]?> PrintAsync()
    {
        try
        {
            if (!await EncaminharMotorAsync()) return null;
            using var cts = new CancellationTokenSource(20000);
            using var cli = await ConectarOuFalharAsync(HostAtual, PortaMotor, cts.Token);
            var st = cli.Fluxo;
            await st.WriteAsync("PRINT\n"u8.ToArray(), cts.Token);
            var m = new MemoryStream();
            await st.CopyToAsync(m, cts.Token);
            return m.Length > 8 ? m.ToArray() : null;
        }
        catch (Exception e) { Base.Log("print: " + e.Message); return null; }
    }

    /// <summary>Manda um arquivo para a pasta Download do celular (linhas base64 até FIM).</summary>
    public async Task<bool> EnviarArquivoAsync(string caminho)
    {
        try
        {
            if (!await EncaminharMotorAsync()) return false;
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            using var cli = await ConectarOuFalharAsync(HostAtual, PortaMotor, cts.Token);
            var st = cli.Fluxo;
            async Task Linha(string l) => await st.WriteAsync(Encoding.ASCII.GetBytes(l + "\n"), cts.Token);
            using var f = File.OpenRead(caminho);
            await Linha("ARQUIVO " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Path.GetFileName(caminho))));
            var buf = new byte[48 * 1024];
            for (int n; (n = await f.ReadAtLeastAsync(buf, buf.Length, false, cts.Token)) > 0;)
                await Linha(Convert.ToBase64String(buf, 0, n));
            await Linha("FIM");
            using var sr = new StreamReader(st, Encoding.UTF8);
            return await sr.ReadLineAsync(cts.Token) == "OK";
        }
        catch (Exception e) { Base.Log("enviar arquivo: " + e.Message); return false; }
    }

    /// <summary>Conecta, manda uma linha e lê a resposta com <paramref name="ler"/> (exceções ficam com quem chama).</summary>
    static async Task<T> PerguntarAsync<T>(string host, int porta, string cmd, int ms, Func<StreamReader, CancellationToken, Task<T>> ler, Action<string>? celular = null)
    {
        using var cts = new CancellationTokenSource(ms);
        using var cli = await ConectarOuFalharAsync(host, porta, cts.Token);
        celular?.Invoke(cli.Fluxo.CelId);
        var st = cli.Fluxo;
        await st.WriteAsync(Encoding.UTF8.GetBytes(cmd + "\n"), cts.Token);
        using var sr = new StreamReader(st, Encoding.UTF8);
        return await ler(sr, cts.Token);
    }

    static async Task<List<AppCelular>?> PedirListaAsync(string host, int porta, string cmd, int ms)
    {
        try
        {
            return await PerguntarAsync(host, porta, cmd, ms, async (sr, ct) =>
            {
                var lista = new List<AppCelular>();
                string[] cores = ["#10B981", "#38BDF8", "#EC4899", "#8B5CF6", "#F59E0B", "#EF4444"];
                while (await sr.ReadLineAsync(ct) is string l)
                {
                    // Lista cortada no meio (sem FIM) não serve: apagaria atalhos de apps que existem
                    if (l == "FIM") return lista;
                    var p = l.Split('\t');
                    if (p.Length < 2) continue;
                    lista.Add(new AppCelular
                    {
                        id = p[0],
                        nome = p[1],
                        icone = p.Length >= 3 && p[2] != "-" ? p[2] : null,
                        cor = cores[lista.Count % cores.Length],
                        sig = p[1].Length > 0 ? p[1][..1].ToUpperInvariant() : "A"
                    });
                }
                return null;
            });
        }
        catch (Exception e) { Base.Log($"lista de apps {host}:{porta} {cmd}: {e.Message}"); return null; }
    }

    /// <summary>Caminho até o celular mudou (host, "Cabo USB"/"Wi-Fi"): janelas abertas podem trocar de ligação sem fechar.</summary>
    public event Action<string, string>? ViaMudou;

    /// <summary>Lugares onde tentar retomar uma sessão: caminho atual, IP do Wi-Fi e porta encaminhada pelo ADB.</summary>
    public List<string> CandidatosRetomar()
    {
        var l = new List<string> { HostAtual };
        if (!string.IsNullOrEmpty(IpCelular) && !l.Contains(IpCelular)) l.Add(IpCelular);
        if (!l.Contains("127.0.0.1") && AcharAdb() != null) l.Add("127.0.0.1");
        if (!l.Contains(Internet.HostLocal) && (Internet.TemWorker || Internet.Pronto)) l.Add(Internet.HostLocal);
        return l;
    }

    /// <summary>RETOMAR &lt;token&gt; no motor por este host. Devolve (ligação, false) se o motor confirmou (1º pacote
    /// tipo 8 com o mesmo token), (null, true) se a sessão não existe mais (tipo 3) e (null, false) se não deu.</summary>
    public async Task<(TcpSeguro? cli, bool acabou)> RetomarSessaoAsync(ulong token, string host, int ms = 2000)
    {
        TcpSeguro? cli = null;
        try
        {
            if (host == "127.0.0.1")
            {
                var adb = AcharAdb();
                string? serial = adb != null ? serialEncaminhado ?? await PrimeiroSerialAsync(adb) : null;
                if (adb == null || serial == null) return (null, false);
                await RodarAdbAsync(adb, $"-s {serial} forward tcp:{PortaMotor} tcp:{PortaMotor}");
            }
            else if (host == Internet.HostLocal && !await Internet.GarantirAsync(8000)) return (null, false);
            cli = await ConectarAsync(host, PortaMotor, ms);
            if (cli == null) return (null, false);
            var st = cli.Fluxo;
            using var cts = new CancellationTokenSource(ms);
            await st.WriteAsync(Encoding.UTF8.GetBytes($"RETOMAR {token:x}\n"), cts.Token);
            byte[] cab = new byte[13];
            int lido = 0;
            while (lido < 5) { int n = await st.ReadAsync(cab.AsMemory(lido, 5 - lido), cts.Token); if (n <= 0) throw new IOException("fechou"); lido += n; }
            byte tipo = cab[0];
            int tam = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(cab.AsSpan(1));
            if (tipo == 3) { cli.Dispose(); return (null, true); }
            if (tipo != 8 || tam != 8) throw new IOException($"resposta {tipo}/{tam}");
            lido = 0;
            while (lido < 8) { int n = await st.ReadAsync(cab.AsMemory(lido, 8 - lido), cts.Token); if (n <= 0) throw new IOException("fechou"); lido += n; }
            if (System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(cab) != token) throw new IOException("token errado");
            return (cli, false);
        }
        catch (Exception e)
        {
            Base.Log($"retomar por {host}: {e.Message}");
            cli?.Dispose();
            return (null, false);
        }
    }

    public async Task<TcpSeguro?> AbrirSessaoAppAsync(string pkg, int w, int h, int dpi, int bitrate, int fps, int modoSom, string? notifK = null, int notifI = -1)
    {
        try
        {
            // Direto no motor (47911): o app Mirra não repassa mais sessões (era um salto a mais de atraso)
            var cli = await ConectarMotorAsync(3000);
            if (cli == null) return null;
            using var cts = new CancellationTokenSource(3000);
            // Com notificação: o motor abre o item exato dela (PendingIntent) na tela do app
            string extra = notifK != null ? $" {notifK} {notifI}" : "";
            await cli.Fluxo.WriteAsync(Encoding.UTF8.GetBytes($"ABRIR {pkg} {w} {h} {dpi} {bitrate} {fps} {modoSom}{extra}\n"), cts.Token);
            return cli;
        }
        catch (Exception e)
        {
            Base.Log($"abrir sessao {pkg}: {e.Message}");
            return null;
        }
    }

    /// <summary>Tela do celular agora (motor "TELA"): resolução, taxa de quadros escolhida nele e densidade.</summary>
    public async Task<(int w, int h, int fps, int dpi)?> TelaCelularAsync()
    {
        try
        {
            if (!await EncaminharMotorAsync()) return null;
            var p = ((await PerguntarAsync(HostAtual, PortaMotor, "TELA", 3000, (sr, ct) => sr.ReadLineAsync(ct).AsTask())) ?? "").Split(' ');
            if (p.Length >= 4 && int.TryParse(p[0], out int w) && int.TryParse(p[1], out int h) &&
                int.TryParse(p[2], out int f) && int.TryParse(p[3], out int d) && w > 0 && h > 0 && f > 0)
                return (w, h, f, d);
        }
        catch (Exception e) { Base.Log("tela do celular: " + e.Message); }
        return null;
    }

    /// <summary>Conexão TCP direta com o motor (no cabo USB, pela porta encaminhada do ADB).</summary>
    public async Task<TcpSeguro?> ConectarMotorAsync(int ms) =>
        await EncaminharMotorAsync() ? await ConectarAsync(HostAtual, PortaMotor, ms) : null;

    /// <summary>Conexão direta com o app do celular (no cabo, a porta já foi encaminhada em ViaAdbAsync).</summary>
    public Task<TcpSeguro?> ConectarAppAsync(int ms) => ConectarAsync(HostAtual, PortaApk, ms);

    /// <summary>Conecta e faz o aperto de mão cifrado (só celulares pareados). null = não deu.</summary>
    internal static async Task<TcpSeguro?> ConectarAsync(string host, int porta, int ms)
    {
        try
        {
            using var cts = new CancellationTokenSource(ms);
            return await ConectarOuFalharAsync(host, porta, cts.Token);
        }
        catch (Exception e) { if (e is NaoPareadoException) Base.Log($"{host}:{porta}: {e.Message}"); return null; }
    }

    /// <summary>Como <see cref="ConectarAsync"/>, mas com exceção (NaoPareadoException = celular recusou este PC).</summary>
    internal static async Task<TcpSeguro> ConectarOuFalharAsync(string host, int porta, CancellationToken ct)
    {
        var cli = new TcpSeguro { NoDelay = true, ReceiveBufferSize = 1 << 20 };
        try
        {
            await cli.ConnectAsync(host, porta, ct);
            cli.Fluxo = await Seguro.ApertoAsync(((TcpClient)cli).GetStream(), ct);
            return cli;
        }
        catch { cli.Dispose(); throw; }
    }

    static async Task<string> RodarAdbAsync(string adb, string args, bool comErro = false)
    {
        try
        {
            using var p = new Process
            {
                StartInfo = new ProcessStartInfo(adb, args)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8
                }
            };
            p.Start();
            var tOut = p.StandardOutput.ReadToEndAsync();
            var tErr = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { await p.WaitForExitAsync(cts.Token); } catch { try { p.Kill(); } catch { } }
            string s = await tOut;
            return comErro ? s + "\n" + await tErr : s;
        }
        catch { return ""; }
    }
}
