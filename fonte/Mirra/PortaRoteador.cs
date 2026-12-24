using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Mirra;

/// <summary>Abre uma porta UDP no roteador de casa para o túnel (NAT-PMP, porta 5351 do gateway, ou UPnP IGD:
/// SSDP → descrição XML → serviço WANIPConnection/WANPPPConnection → AddPortMapping com prazo de 1 h, renovado a cada
/// 30 min e apagado ao fechar). Com isso o celular entra direto mesmo se o NAT do 4G for difícil. A descoberta roda uma
/// vez em segundo plano (Internet.Iniciar) e fica guardada; roteador sem nenhum dos dois ou com IP externo privado
/// (CGNAT) = nada a fazer.</summary>
static class PortaRoteador
{
    internal sealed record Roteador(bool Pmp, IPAddress Gw, IPAddress Local, IPAddress Externo, string? Controle, string? Servico);
    static Task<Roteador?>? descoberta;

    public static void Descobrir() => descoberta ??= Task.Run(DescobrirAsync);

    /// <summary>Mapeia a porta UDP local; null se não há roteador com NAT-PMP/UPnP (ou ainda descobrindo depois de <paramref name="ms"/>).</summary>
    public static async Task<Mapeamento?> MapearAsync(int porta, int ms)
    {
        Descobrir();
        var d = descoberta!;
        if (await Task.WhenAny(d, Task.Delay(ms)) != d || d.Result is not { } r) return null;
        try
        {
            int ext = r.Pmp ? await PmpAsync(r, porta, porta, 3600) : await UpnpAddAsync(r, porta, porta) ? porta : 0;
            if (!r.Pmp && ext == 0)
                for (int i = 0; i < 3 && ext == 0; i++) { int e = Random.Shared.Next(20000, 60000); if (await UpnpAddAsync(r, porta, e)) ext = e; }
            if (ext <= 0) { Base.Log($"roteador: não abriu a porta {porta}"); return null; }
            Base.Log($"roteador: porta UDP {porta} aberta como {r.Externo}:{ext} ({(r.Pmp ? "NAT-PMP" : "UPnP")})");
            return new Mapeamento(r, porta, ext);
        }
        catch (Exception e) { Base.Log("roteador: " + e.Message); return null; }
    }

    public sealed class Mapeamento : IDisposable
    {
        readonly Roteador r;
        readonly int interna, externa;
        readonly System.Threading.Timer renovar;
        public IPEndPoint Publico { get; }
        internal Mapeamento(Roteador r, int interna, int externa)
        {
            this.r = r; this.interna = interna; this.externa = externa;
            Publico = new IPEndPoint(r.Externo, externa);
            renovar = new System.Threading.Timer(_ => _ = r.Pmp ? PmpAsync(r, interna, externa, 3600) : UpnpAddAsync(r, interna, externa), null, 1_800_000, 1_800_000);
        }
        public void Dispose()
        {
            renovar.Dispose();
            _ = Task.Run(async () =>
            {
                try { if (r.Pmp) await PmpAsync(r, interna, 0, 0); else await SoapAsync(r, "DeletePortMapping", $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{externa}</NewExternalPort><NewProtocol>UDP</NewProtocol>"); }
                catch { }
            });
        }
    }

    internal static bool Privado(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b.Length != 4 || b[0] == 10 || b[0] == 127 || b[0] == 0 || b[0] >= 224 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && (b[1] & 0xC0) == 64);
    }

    static async Task<Roteador?> DescobrirAsync()
    {
        try
        {
            IPAddress local;
            using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                s.Connect("1.1.1.1", 53); // não manda nada: só escolhe a interface da rota padrão
                local = ((IPEndPoint)s.LocalEndPoint!).Address;
            }
            IPAddress? gw = null;
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                var ip = ni.GetIPProperties();
                if (!ip.UnicastAddresses.Any(u => u.Address.Equals(local))) continue;
                gw = ip.GatewayAddresses.Select(g => g.Address).FirstOrDefault(g => g.AddressFamily == AddressFamily.InterNetwork && !g.Equals(IPAddress.Any));
            }
            if (gw == null) { Base.Log("roteador: sem gateway IPv4"); return null; }
            // NAT-PMP: pedido de endereço externo [versão 0][op 0] → [0][128][resultado u16][época u32][ip 4]
            using (var u = new UdpClient(new IPEndPoint(local, 0)))
            {
                for (int i = 0; i < 3; i++)
                {
                    await u.SendAsync(new byte[2], new IPEndPoint(gw, 5351));
                    var rx = u.ReceiveAsync();
                    if (await Task.WhenAny(rx, Task.Delay(250 << i)) != rx) continue;
                    var b = rx.Result.Buffer;
                    if (b.Length >= 12 && b[1] == 128 && BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(2)) == 0)
                    {
                        var ext = new IPAddress(b.AsSpan(8, 4));
                        Base.Log($"roteador: NAT-PMP em {gw}, IP externo {ext}");
                        return Privado(ext) ? null : new Roteador(true, gw, local, ext, null, null);
                    }
                    break;
                }
            }
            // UPnP IGD: SSDP
            var locais = new HashSet<string>();
            using (var u = new UdpClient(new IPEndPoint(local, 0)))
            {
                foreach (var st in new[] { "urn:schemas-upnp-org:device:InternetGatewayDevice:1", "urn:schemas-upnp-org:device:InternetGatewayDevice:2", "urn:schemas-upnp-org:service:WANIPConnection:1" })
                {
                    var m = Encoding.ASCII.GetBytes($"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {st}\r\n\r\n");
                    await u.SendAsync(m, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900));
                }
                var fim = Environment.TickCount64 + 2500;
                while (Environment.TickCount64 < fim)
                {
                    var rx = u.ReceiveAsync();
                    if (await Task.WhenAny(rx, Task.Delay((int)Math.Max(1, fim - Environment.TickCount64))) != rx) break;
                    var t = Encoding.ASCII.GetString(rx.Result.Buffer);
                    if (!t.Contains("InternetGatewayDevice", StringComparison.OrdinalIgnoreCase) && !t.Contains("WANIPConnection", StringComparison.OrdinalIgnoreCase)) continue;
                    var l = Regex.Match(t, @"^LOCATION:\s*(\S+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                    if (l.Success) locais.Add(l.Groups[1].Value.Trim());
                }
            }
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            foreach (var loc in locais)
            {
                try
                {
                    var xml = await http.GetStringAsync(loc);
                    var sv = Regex.Match(xml, @"<serviceType>\s*(urn:schemas-upnp-org:service:WAN(?:IP|PPP)Connection:\d)\s*</serviceType>.*?<controlURL>\s*([^<]+?)\s*</controlURL>", RegexOptions.Singleline);
                    if (!sv.Success) continue;
                    var baseUrl = Regex.Match(xml, @"<URLBase>\s*([^<]+?)\s*</URLBase>") is { Success: true } ub ? ub.Groups[1].Value : loc;
                    var r = new Roteador(false, gw, local, IPAddress.None, new Uri(new Uri(baseUrl), sv.Groups[2].Value).ToString(), sv.Groups[1].Value);
                    var resp = await SoapAsync(r, "GetExternalIPAddress", "");
                    var ip = Regex.Match(resp ?? "", @"<NewExternalIPAddress>\s*([0-9.]+)\s*<").Groups[1].Value;
                    if (!IPAddress.TryParse(ip, out var ext)) continue;
                    Base.Log($"roteador: UPnP em {loc}, IP externo {ext}");
                    return Privado(ext) ? null : r with { Externo = ext };
                }
                catch (Exception e) { Base.Log($"roteador: {loc}: {e.Message}"); }
            }
            Base.Log($"roteador: {gw} sem NAT-PMP nem UPnP");
        }
        catch (Exception e) { Base.Log("roteador: " + e.Message); }
        return null;
    }

    /// <summary>NAT-PMP mapear UDP: [0][1][0 0][interna u16][externa sugerida u16][prazo u32] → externa concedida (0 = falhou).</summary>
    static async Task<int> PmpAsync(Roteador r, int interna, int externa, int prazo)
    {
        using var u = new UdpClient(new IPEndPoint(r.Local, 0));
        var m = new byte[12];
        m[1] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(4), (ushort)interna);
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(6), (ushort)externa);
        BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(8), (uint)prazo);
        for (int i = 0; i < 3; i++)
        {
            await u.SendAsync(m, new IPEndPoint(r.Gw, 5351));
            var rx = u.ReceiveAsync();
            if (await Task.WhenAny(rx, Task.Delay(250 << i)) != rx) continue;
            var b = rx.Result.Buffer;
            if (b.Length >= 16 && b[1] == 129 && BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(2)) == 0) return BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(10));
            return 0;
        }
        return 0;
    }

    static async Task<bool> UpnpAddAsync(Roteador r, int interna, int externa) =>
        await SoapAsync(r, "AddPortMapping",
            $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{externa}</NewExternalPort><NewProtocol>UDP</NewProtocol><NewInternalPort>{interna}</NewInternalPort>" +
            $"<NewInternalClient>{r.Local}</NewInternalClient><NewEnabled>1</NewEnabled><NewPortMappingDescription>Mirra</NewPortMappingDescription><NewLeaseDuration>3600</NewLeaseDuration>") != null;

    /// <summary>Chamada SOAP ao serviço WAN*Connection; null se o roteador recusar.</summary>
    static async Task<string?> SoapAsync(Roteador r, string acao, string args)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        var corpo = "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                    $"<s:Body><u:{acao} xmlns:u=\"{r.Servico}\">{args}</u:{acao}></s:Body></s:Envelope>";
        using var req = new HttpRequestMessage(HttpMethod.Post, r.Controle) { Content = new StringContent(corpo, Encoding.UTF8, "text/xml") };
        req.Headers.TryAddWithoutValidation("SOAPAction", $"\"{r.Servico}#{acao}\"");
        using var resp = await http.SendAsync(req);
        var t = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) { Base.Log($"roteador: {acao} recusado ({(int)resp.StatusCode}) {Regex.Match(t, @"<errorDescription>([^<]*)").Groups[1].Value}"); return null; }
        return t;
    }
}
