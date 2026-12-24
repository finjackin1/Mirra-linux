using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Mirra;

/// <summary>Túnel UDP criptografado PC↔celular (internet 4G/5G, par do Tunel.java do motor). 100% grátis, sem TURN.
/// Um socket UDP só: STUN (endereço público e tipo de NAT), furo de NAT (os dois lados mandam OLA para todos os
/// endereços do outro ao mesmo tempo; o primeiro que responde vira o caminho), varredura de portas quando o NAT do
/// celular troca a porta a cada destino (o celular abre 64 sockets extras e o PC manda OLA para muitas portas dele) e,
/// se nada direto funcionar, retransmissão pelo próprio Worker da Cloudflare (<see cref="RelayWs"/>, liberada depois
/// de 1,5 s sem caminho direto; o direto volta na hora). Por cima, entrega confiável e em ordem (números de sequência,
/// ACK com faixas recebidas, reenvio por tempo e por buraco) de mensagens de vários fluxos: cada fluxo é uma ligação
/// TCP local (127.0.0.3 no PC, 127.0.0.1 no celular), então o protocolo de sempre passa sem mudar nada.
/// Pacote: [0x9E][id u32][contador u64] + AES-256-GCM(plano) + etiqueta 16; nonce = [direção, 0,0,0][contador];
/// cabeçalho de 13 bytes autenticado junto. Plano: 1 OLA [hora u64] | 2 OLA_R [hora u64] |
/// 3 DADOS [seq u32][fluxo u16][op u8][bytes] | 4 ACK [próximo u32][n u8][n × (início u32, fim u32)] | 5 FIM.
/// op: 1 ABRE [porta u16], 2 BYTES, 3 FECHA.</summary>
sealed class Tunel : IDisposable
{
    public const byte MAGICO = 0x9E;
    const int JANELA = 4096, CAB = 13, TAG = 16;
    public const int MAX_DADOS = 1150;
    const byte OLA = 1, OLA_R = 2, DADOS = 3, ACK = 4, FIM = 5;
    public const byte ABRE = 1, BYTES = 2, FECHA = 3;
    const double MBPS = 80;

    static readonly Stopwatch relogio = Stopwatch.StartNew();
    static long Agora => relogio.Elapsed.Ticks / 10; // µs

    readonly Socket sock;
    readonly uint id;
    readonly byte dirEnvio, dirRecebe;
    AesGcm? aesTx, aesRx;
    long cont;
    volatile IPEndPoint? par;
    long tDoPar, tUltimoRecebido, tUltimoOla, tOlaRelay, tOlaAlvos;
    volatile bool fechado;
    public volatile bool Morto;
    public string Motivo = "";
    readonly TaskCompletionSource<bool> pronto = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Pronto => par != null && !Morto;
    public IPEndPoint? Par => par;
    public int Porta => ((IPEndPoint)sock.LocalEndPoint!).Port;
    public double RttMs => srtt;
    /// <summary>Mensagem de um fluxo, já em ordem (thread de recepção do túnel).</summary>
    public event Action<ushort, byte, ReadOnlyMemory<byte>>? Recebeu;
    public event Action? Caiu;
    /// <summary>Teste: só aceita pacotes de endereços que passarem aqui (simula o NAT do celular).</summary>
    public Func<IPEndPoint, bool>? Filtro;

    // envio confiável
    readonly object trava = new();
    readonly byte[]?[] segs = new byte[JANELA][];
    readonly long[] enviadoEm = new long[JANELA];
    readonly int[] vezes = new int[JANELA];
    uint sndUna, sndNxt;
    double srtt = 150, rttvar = 75; // ms
    long reenviados;
    // recepção (duas threads: socket e relay; uma por vez decifra e trata, para entregar em ordem)
    readonly object travaRx = new();
    readonly object travaProc = new();
    readonly byte[]?[] rcv = new byte[JANELA][];
    uint rcvNxt, rcvMaior;
    // ritmo de saída
    readonly object travaRitmo = new();
    long proximoLivre;
    // STUN
    byte[]? stunTx;
    TaskCompletionSource<IPEndPoint?>? stunTcs;
    // furo / varredura / relay
    List<IPEndPoint> alvos = [];
    readonly HashSet<int> varridas = [];
    RelayWs? relay;
    readonly byte[] planoRelay = new byte[2048];
    volatile bool relayLiberado;
    /// <summary>Teste: só pelo relay do Worker (ignora o caminho direto).</summary>
    public bool RelayForcado;
    public bool PeloRelay => par is EpRelay;

    /// <summary>"Endereço" do outro lado pelo relay do Worker (mandar para ele = pôr no lote do <see cref="RelayWs"/>).</summary>
    sealed class EpRelay() : IPEndPoint(IPAddress.None, 1)
    {
        public static readonly EpRelay I = new();
        public override string ToString() => "relay";
        public override bool Equals(object? o) => o is EpRelay;
        public override int GetHashCode() => 1;
    }

    public Tunel(uint id, bool souPc)
    {
        this.id = id;
        dirEnvio = (byte)(souPc ? 0 : 1);
        dirRecebe = (byte)(souPc ? 1 : 0);
        sock = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true };
        try { sock.IOControl(unchecked((int)0x9800000C), BitConverter.GetBytes(0), null); } catch { } // sem SIO_UDP_CONNRESET
        sock.ReceiveBufferSize = 4 << 20;
        sock.SendBufferSize = 1 << 20;
        sock.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
        tUltimoRecebido = Agora;
        new Thread(LacoRecepcao) { IsBackground = true, Name = "Mirra-TunelRx" }.Start();
    }

    public void DefinirChave(byte[] chave)
    {
        aesTx = new AesGcm(chave, TAG);
        aesRx = new AesGcm(chave, TAG);
    }

    static IPEndPoint Normal(IPEndPoint e) => e.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(e.Address.MapToIPv4(), e.Port) : e;

    /// <summary>IPv6 que serve para ligação direta: global de verdade (fora Teredo 2001:0::/32, 6to4 2002::/16, ULA fc00::/7,
    /// link-local e site-local).</summary>
    public static bool V6Util(IPAddress a)
    {
        if (a.AddressFamily != AddressFamily.InterNetworkV6 || a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || IPAddress.IsLoopback(a) || a.IsIPv4MappedToIPv6) return false;
        var b = a.GetAddressBytes();
        if ((b[0] & 0xFE) == 0xFC) return false;                                   // ULA (inclui fdfd:: do Radmin)
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0) return false;  // Teredo
        if (b[0] == 0x20 && b[1] == 0x02) return false;                            // 6to4
        return (b[0] & 0xE0) == 0x20;                                              // 2000::/3
    }

    /// <summary>Endereços locais deste socket (IPv4 da rede e IPv6 globais) + o mapeado no roteador + o público visto pelo STUN.</summary>
    public List<string> Candidatos(IPEndPoint? publico, IPEndPoint? mapeado)
    {
        var l = new List<string>();
        int porta = Porta;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var u in ni.GetIPProperties().UnicastAddresses)
                {
                    var a = u.Address;
                    if (a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254.")) l.Add(new IPEndPoint(a, porta).ToString());
                    else if (V6Util(a)) l.Add(new IPEndPoint(new IPAddress(a.GetAddressBytes()), porta).ToString()); // sem %escopo
                }
            }
        }
        catch (Exception e) { Base.Log("tunel candidatos: " + e.Message); }
        if (publico != null) { l.Remove(publico.ToString()); l.Insert(0, publico.ToString()); }
        if (mapeado != null) { l.Remove(mapeado.ToString()); l.Insert(0, mapeado.ToString()); }
        return l.Take(16).ToList();
    }

    /// <summary>Endereço público IPv4 deste socket visto por um servidor STUN.</summary>
    public async Task<IPEndPoint?> StunAsync(string host = "stun.cloudflare.com", int porta = 3478)
    {
        try
        {
            var ip = (await Dns.GetHostAddressesAsync(host)).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (ip == null) return null;
            var tx = new byte[20];
            tx[1] = 1; // Binding Request
            BinaryPrimitives.WriteUInt32BigEndian(tx.AsSpan(4), 0x2112A442);
            RandomNumberGenerator.Fill(tx.AsSpan(8, 12));
            stunTx = tx;
            stunTcs = new TaskCompletionSource<IPEndPoint?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dest = new IPEndPoint(ip, porta);
            for (int i = 0; i < 4; i++)
            {
                try { sock.SendTo(tx, dest); } catch { }
                if (await Task.WhenAny(stunTcs.Task, Task.Delay(400)) == stunTcs.Task) return stunTcs.Task.Result;
            }
        }
        catch (Exception e) { Base.Log("tunel stun: " + e.Message); }
        return null;
    }

    /// <summary>Público visto por dois servidores STUN; portas diferentes = NAT que troca a porta a cada destino ("variavel").</summary>
    public async Task<(IPEndPoint? publico, bool variavel)> NatAsync()
    {
        var a = await StunAsync();
        var b = await StunAsync("stun.l.google.com", 19302);
        bool variavel = a != null && b != null && !a.Equals(b);
        return (b ?? a, variavel);
    }

    void RespostaStun(byte[] b, int n)
    {
        var tx = stunTx;
        if (tx == null || n < 20 || b[0] != 1 || b[1] != 1 || !b.AsSpan(8, 12).SequenceEqual(tx.AsSpan(8, 12))) return;
        int p = 20, fim = Math.Min(n, 20 + BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(2)));
        while (p + 4 <= fim)
        {
            int tipo = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(p)), tam = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(p + 2));
            if (p + 4 + tam > fim) break;
            if ((tipo == 0x0020 || tipo == 0x8020) && tam >= 8 && b[p + 5] == 1) // XOR-MAPPED-ADDRESS IPv4
            {
                int porta = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(p + 6)) ^ 0x2112;
                var a = new byte[4];
                for (int i = 0; i < 4; i++) a[i] = (byte)(b[p + 8 + i] ^ b[4 + i]);
                stunTcs?.TrySetResult(new IPEndPoint(new IPAddress(a), porta));
                return;
            }
            p += 4 + ((tam + 3) & ~3);
        }
    }

    /// <summary>Relay pelo Worker (pode chegar depois do furo começar).</summary>
    public void UsarRelay(RelayWs r)
    {
        if (fechado) { r.Dispose(); return; }
        relay = r;
        r.Recebeu = (b, o, n) => Processar(b.AsSpan(o, n), EpRelay.I, planoRelay);
    }

    /// <summary>Furo de NAT: OLA para todos os endereços do outro lado a cada 50 ms até alguém responder. Depois de 1,5 s
    /// sem caminho direto o relay do Worker é liberado (OLA por ele a cada 250 ms).</summary>
    public async Task<bool> FurarAsync(IEnumerable<string> cands, int ms)
    {
        var l = new List<IPEndPoint>();
        foreach (var c in cands) if (IPEndPoint.TryParse(c, out var e)) l.Add(e);
        alvos = l;
        var inicio = Agora;
        var fim = inicio + ms * 1000L;
        if (RelayForcado) relayLiberado = true;
        new Thread(LacoTempo) { IsBackground = true, Name = "Mirra-TunelTempo" }.Start();
        long tRelay = 0;
        while (!pronto.Task.IsCompleted && !Morto && Agora < fim)
        {
            if (!relayLiberado && Agora - inicio > 1_500_000 && relay != null)
            {
                relayLiberado = true;
                Base.Log("tunel: sem caminho direto em 1,5 s, liberando o relay do Worker");
            }
            if (relayLiberado && relay is { Ligado: true } && Agora - tRelay > 250_000) { tRelay = Agora; Ola(EpRelay.I); }
            if (!RelayForcado) foreach (var a in alvos) Ola(a);
            await Task.WhenAny(pronto.Task, Task.Delay(50));
        }
        if (!Pronto) { Matar("furo de NAT sem resposta"); return false; }
        relayLiberado = true; // daqui em diante o relay é reserva (só assume com o direto calado)
        return true;
    }

    /// <summary>NAT do celular que troca a porta a cada destino: OLA para as portas perto da base (±1..±2048) e depois
    /// aleatórias, ~6 a cada 15 ms, até achar um dos 64 sockets extras dele ou acabar o tempo.</summary>
    public void Varrer(IPAddress ip, int basePorta, bool pularBase, int ms)
    {
        new Thread(() =>
        {
            var fim = Agora + ms * 1000L;
            int k = 1, n = 0;
            while (!fechado && !Morto && Agora < fim && par is null or EpRelay)
            {
                for (int j = 0; j < 6; j++)
                {
                    int porta;
                    if (k <= 4096) { int d = (k + 1) / 2; porta = basePorta + ((k & 1) == 1 ? d : -d); k++; }
                    else porta = Random.Shared.Next(1024, 65536);
                    if (porta < 1 || porta > 65535 || (pularBase && porta == basePorta)) continue;
                    lock (varridas) varridas.Add(porta);
                    Ola(new IPEndPoint(ip, porta));
                    n++;
                }
                Thread.Sleep(15);
            }
            Base.Log($"tunel: varredura de {ip} terminou ({n} portas, caminho {par?.ToString() ?? "nenhum"})");
        }) { IsBackground = true, Name = "Mirra-TunelVarre" }.Start();
    }

    public bool Varrida(int porta) { lock (varridas) return varridas.Contains(porta); }

    void Ola(IPEndPoint? para = null)
    {
        var p = new byte[9];
        p[0] = OLA;
        BinaryPrimitives.WriteInt64BigEndian(p.AsSpan(1), Agora);
        EnviarPlano(p, para);
    }

    void EnviarPlano(ReadOnlySpan<byte> plano, IPEndPoint? para = null)
    {
        var dest = para ?? par;
        var aes = aesTx;
        if (dest == null || aes == null || fechado) return;
        var p = new byte[CAB + plano.Length + TAG];
        p[0] = MAGICO;
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(1), id);
        ulong c = (ulong)Interlocked.Increment(ref cont);
        BinaryPrimitives.WriteUInt64BigEndian(p.AsSpan(5), c);
        Span<byte> nonce = stackalloc byte[12];
        nonce[0] = dirEnvio;
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], c);
        lock (aes) aes.Encrypt(nonce, plano, p.AsSpan(CAB, plano.Length), p.AsSpan(CAB + plano.Length, TAG), p.AsSpan(0, CAB));
        if (dest is EpRelay) { relay?.Enviar(p); return; }
        try { sock.SendTo(p, dest); } catch { }
    }

    void LacoRecepcao()
    {
        var buf = new byte[2048];
        var plano = new byte[2048];
        EndPoint de = new IPEndPoint(IPAddress.IPv6Any, 0);
        while (!fechado)
        {
            int n;
            try { n = sock.ReceiveFrom(buf, ref de); }
            catch (SocketException) { if (fechado) return; continue; }
            catch (ObjectDisposedException) { return; }
            if (n >= 20 && buf[0] < 2 && BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(4)) == 0x2112A442) { RespostaStun(buf, n); continue; }
            var origem = Normal((IPEndPoint)de);
            if (RelayForcado || (Filtro != null && !Filtro(origem))) continue;
            Processar(buf.AsSpan(0, n), origem, plano);
        }
    }

    void Processar(ReadOnlySpan<byte> b, IPEndPoint ep, byte[] plano)
    {
        var aes = aesRx;
        int n = b.Length;
        if (aes == null || n < CAB + TAG + 1 || b[0] != MAGICO || BinaryPrimitives.ReadUInt32BigEndian(b[1..]) != id) return;
        Span<byte> nonce = stackalloc byte[12];
        nonce[0] = dirRecebe;
        b.Slice(5, 8).CopyTo(nonce[4..]);
        int m = n - CAB - TAG;
        lock (travaProc)
        {
            try { aes.Decrypt(nonce, b.Slice(CAB, m), b.Slice(CAB + m, TAG), plano.AsSpan(0, m), b[..CAB]); }
            catch (CryptographicException) { return; }
            if (ep is EpRelay && !relayLiberado) return; // relay só depois de 1,5 s sem caminho direto
            Interlocked.Exchange(ref tUltimoRecebido, Agora);
            try { Tratar(plano.AsSpan(0, m), ep); }
            catch (Exception e) { Base.Log("tunel: " + e.Message); }
        }
    }

    void Tratar(ReadOnlySpan<byte> pl, IPEndPoint ep)
    {
        switch (pl[0])
        {
            case OLA when pl.Length >= 9:
                {
                    var r = new byte[9];
                    r[0] = OLA_R;
                    pl.Slice(1, 8).CopyTo(r.AsSpan(1));
                    EnviarPlano(r, ep);
                    Adotar(ep);
                    break;
                }
            case OLA_R when pl.Length >= 9:
                AmostraRtt((Agora - BinaryPrimitives.ReadInt64BigEndian(pl[1..])) / 1000.0);
                Adotar(ep);
                break;
            case DADOS when pl.Length >= 8:
                Adotar(ep);
                ReceberDados(pl);
                break;
            case ACK when pl.Length >= 6:
                Adotar(ep);
                ReceberAck(pl);
                break;
            case FIM:
                Matar("o outro lado fechou");
                break;
        }
    }

    /// <summary>Primeiro endereço que respondeu vira o caminho. Direto aparecendo com o relay em uso troca na hora; relay só
    /// substitui o direto calado há 1,5 s; direto por outro direto só depois de 2 s calado (celular mudou de rede).</summary>
    void Adotar(IPEndPoint ep)
    {
        long agora = Agora;
        var p = par;
        bool viaRelay = ep is EpRelay;
        if (p == null || p.Equals(ep))
        {
            if (p == null) { par = ep; Base.Log($"tunel: caminho {ep}"); pronto.TrySetResult(true); }
            tDoPar = agora;
            return;
        }
        long calado = agora - tDoPar;
        if ((p is EpRelay && !viaRelay) || (viaRelay && calado > 1_500_000) || (!viaRelay && calado > 2_000_000))
        {
            par = ep; tDoPar = agora; Base.Log($"tunel: caminho mudou para {ep}");
        }
    }

    void AmostraRtt(double ms)
    {
        if (ms <= 0 || ms > 5000) return;
        lock (trava)
        {
            rttvar = 0.75 * rttvar + 0.25 * Math.Abs(srtt - ms);
            srtt = 0.875 * srtt + 0.125 * ms;
        }
    }

    /// <summary>Manda uma mensagem de um fluxo (espera se a janela de 4096 pacotes sem confirmação encher).</summary>
    public bool Enviar(ushort fluxo, byte op, ReadOnlySpan<byte> dados)
    {
        var pl = new byte[8 + dados.Length];
        pl[0] = DADOS;
        BinaryPrimitives.WriteUInt16BigEndian(pl.AsSpan(5), fluxo);
        pl[7] = op;
        dados.CopyTo(pl.AsSpan(8));
        lock (trava)
        {
            while (sndNxt - sndUna >= JANELA - 1 && !Morto) Monitor.Wait(trava, 100);
            if (Morto) return false;
            uint seq = sndNxt++;
            BinaryPrimitives.WriteUInt32BigEndian(pl.AsSpan(1), seq);
            int i = (int)(seq % JANELA);
            segs[i] = pl;
            enviadoEm[i] = Agora;
            vezes[i] = 1;
        }
        Ritmo(pl.Length);
        EnviarPlano(pl);
        return true;
    }

    void Ritmo(int bytes)
    {
        long agora = Agora, livre;
        lock (travaRitmo) { proximoLivre = Math.Max(proximoLivre, agora) + (long)(bytes * 8 / MBPS); livre = proximoLivre; }
        long espera = livre - agora - 3000;
        if (espera > 0) Thread.Sleep((int)(espera / 1000) + 1);
    }

    void ReceberDados(ReadOnlySpan<byte> pl)
    {
        uint seq = BinaryPrimitives.ReadUInt32BigEndian(pl[1..]);
        List<byte[]>? entregar = null;
        byte[] ack;
        lock (travaRx)
        {
            if ((int)(seq - rcvNxt) >= 0 && seq - rcvNxt < JANELA)
            {
                int i = (int)(seq % JANELA);
                rcv[i] ??= pl[5..].ToArray();
                if ((int)(seq + 1 - rcvMaior) > 0) rcvMaior = seq + 1;
                while (rcv[rcvNxt % JANELA] is { } d)
                {
                    rcv[rcvNxt % JANELA] = null;
                    (entregar ??= []).Add(d);
                    rcvNxt++;
                }
                if ((int)(rcvMaior - rcvNxt) < 0) rcvMaior = rcvNxt;
            }
            ack = MontarAck();
        }
        EnviarPlano(ack);
        if (entregar != null)
            foreach (var d in entregar)
                Recebeu?.Invoke(BinaryPrimitives.ReadUInt16BigEndian(d), d[2], d.AsMemory(3));
    }

    byte[] MontarAck()
    {
        var faixas = new List<(uint, uint)>();
        uint s = rcvNxt + 1;
        while ((int)(rcvMaior - s) > 0 && faixas.Count < 16)
        {
            while ((int)(rcvMaior - s) > 0 && rcv[s % JANELA] == null) s++;
            if ((int)(rcvMaior - s) <= 0) break;
            uint ini = s;
            while ((int)(rcvMaior - s) > 0 && rcv[s % JANELA] != null) s++;
            faixas.Add((ini, s));
        }
        var a = new byte[6 + 8 * faixas.Count];
        a[0] = ACK;
        BinaryPrimitives.WriteUInt32BigEndian(a.AsSpan(1), rcvNxt);
        a[5] = (byte)faixas.Count;
        for (int k = 0; k < faixas.Count; k++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(a.AsSpan(6 + 8 * k), faixas[k].Item1);
            BinaryPrimitives.WriteUInt32BigEndian(a.AsSpan(10 + 8 * k), faixas[k].Item2);
        }
        return a;
    }

    void Liberar(uint s, long agora)
    {
        int i = (int)(s % JANELA);
        if (segs[i] == null) return;
        if (vezes[i] == 1)
        {
            double ms = (agora - enviadoEm[i]) / 1000.0;
            rttvar = 0.75 * rttvar + 0.25 * Math.Abs(srtt - ms);
            srtt = 0.875 * srtt + 0.125 * ms;
        }
        segs[i] = null;
    }

    void ReceberAck(ReadOnlySpan<byte> pl)
    {
        uint prox = BinaryPrimitives.ReadUInt32BigEndian(pl[1..]);
        int nf = pl[5];
        long agora = Agora;
        List<byte[]>? reenviar = null;
        lock (trava)
        {
            if ((int)(prox - sndNxt) > 0) return; // ACK de algo nunca enviado
            for (uint s = sndUna; (int)(prox - s) > 0; s++) Liberar(s, agora);
            uint maior = prox;
            for (int k = 0; k < nf && 6 + 8 * k + 8 <= pl.Length; k++)
            {
                uint ini = BinaryPrimitives.ReadUInt32BigEndian(pl[(6 + 8 * k)..]), fim = BinaryPrimitives.ReadUInt32BigEndian(pl[(10 + 8 * k)..]);
                if ((int)(ini - sndUna) < 0) ini = sndUna;
                if ((int)(fim - sndNxt) > 0) fim = sndNxt;
                for (uint s = ini; (int)(fim - s) > 0; s++) Liberar(s, agora);
                if ((int)(fim - maior) > 0) maior = fim;
            }
            while (sndUna != sndNxt && segs[sndUna % JANELA] == null) sndUna++;
            // Buraco: o outro lado já recebeu pacotes depois deste e ele está fora há mais que ~1 RTT = perdido
            long limite = (long)((srtt * 1.25 + 3) * 1000);
            for (uint s = sndUna; (int)(maior - s) > 0; s++)
            {
                int i = (int)(s % JANELA);
                if (segs[i] is { } sg && agora - enviadoEm[i] > limite)
                {
                    enviadoEm[i] = agora;
                    vezes[i]++;
                    (reenviar ??= []).Add(sg);
                }
            }
            Monitor.PulseAll(trava);
        }
        if (reenviar != null) { reenviados += reenviar.Count; foreach (var r in reenviar) EnviarPlano(r); }
    }

    /// <summary>A cada 3 ms: reenvio por tempo, OLA a cada 1 s no caminho (mantém o NAT aberto e mede o RTT), morto após
    /// 8 s calado. No relay: OLA para os endereços diretos a cada 2 s (volta ao direto quando abrir). Direto calado há
    /// 1,2 s com relay ligado: OLA pelo relay a cada 0,5 s (troca para ele se o direto morreu).</summary>
    void LacoTempo()
    {
        while (!fechado && !Morto)
        {
            Thread.Sleep(3);
            long agora = Agora;
            var p = par;
            if (p == null) continue;
            List<byte[]>? reenviar = null;
            lock (trava)
            {
                long rto = (long)(Math.Clamp(srtt + 4 * rttvar, 20, 1000) * 1000);
                for (uint s = sndUna; s != sndNxt; s++)
                {
                    int i = (int)(s % JANELA);
                    if (segs[i] is { } sg && agora - enviadoEm[i] > rto << Math.Min(vezes[i] - 1, 4))
                    {
                        enviadoEm[i] = agora;
                        vezes[i]++;
                        (reenviar ??= []).Add(sg);
                    }
                }
            }
            if (reenviar != null) { reenviados += reenviar.Count; foreach (var r in reenviar) EnviarPlano(r); }
            if (agora - tUltimoOla > 1_000_000) { tUltimoOla = agora; Ola(); }
            if (p is EpRelay && !RelayForcado && agora - tOlaAlvos > 2_000_000) { tOlaAlvos = agora; foreach (var a in alvos) Ola(a); }
            if (p is not EpRelay && relayLiberado && relay is { Ligado: true } && agora - tDoPar > 1_200_000 && agora - tOlaRelay > 500_000)
            { tOlaRelay = agora; Ola(EpRelay.I); }
            if (agora - Interlocked.Read(ref tUltimoRecebido) > 8_000_000) Matar("8 s sem nada do outro lado");
        }
    }

    public string Resumo() => $"rtt {srtt:0} ms, {reenviados} pacotes reenviados, {sndNxt} enviados, {rcvNxt} recebidos{(PeloRelay ? ", pelo relay" : "")}";

    void Matar(string motivo)
    {
        if (Morto) return;
        Motivo = motivo;
        Morto = true;
        pronto.TrySetResult(false);
        lock (trava) Monitor.PulseAll(trava);
        Base.Log($"tunel: caiu ({motivo}; {Resumo()})");
        try { relay?.Dispose(); } catch { }
        try { Caiu?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        if (fechado) return;
        if (Pronto) { EnviarPlano([FIM]); EnviarPlano([FIM]); if (relay != null) Thread.Sleep(30); } // FIM pelo relay sai no próximo lote
        Matar("fechado aqui");
        fechado = true;
        try { relay?.Dispose(); } catch { }
        try { sock.Close(); } catch { }
        aesTx?.Dispose();
        aesRx?.Dispose();
    }
}
