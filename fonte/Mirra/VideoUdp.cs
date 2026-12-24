using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Mirra;

/// <summary>Recepção do vídeo por UDP com FEC (par do VideoUdp.java do motor; formato descrito lá).
/// Remonta cada quadro com qualquer k dos k+m pedaços de cada bloco (Reed-Solomon de Cauchy em GF(256)); se faltar
/// mais que a paridade, pede os pedaços que faltam (NACK, repetido a cada ~12 ms); se nem assim chegar em 200 ms,
/// desiste do quadro, pede quadro-chave e não decodifica nada até ele chegar (H.264 sem referência borra).
/// Entrega os quadros em ordem, com a hora em que ficaram completos.
/// Resgate: o celular anuncia cada quadro por um 2º socket na fila de voz do Wi-Fi (tipo 6). Quando o Wi-Fi do celular
/// segura a fila do vídeo (~250 ms, medido), o anúncio chega e os pedaços não: depois de 6 ms sem nenhum pedaço o PC
/// pede o quadro (NACK tipo 7) e o celular reenvia pela fila de voz.</summary>
sealed class VideoUdp : IDisposable
{
    const int PEDACO = 1372, CAB = 28;
    const long DESISTIR_US = 200_000, REPETIR_NACK_US = 12_000, SILENCIO_US = 6_000,
        TRAVADO_US = 20_000, POR_PEDACO_US = 80, RESGATE_QUADROS = 3;

    static readonly byte[,] Mul = new byte[256, 256];
    static readonly byte[] Inv = new byte[256];
    static VideoUdp()
    {
        int[] exp = new int[512], log = new int[256];
        int x = 1;
        for (int i = 0; i < 255; i++) { exp[i] = x; log[x] = i; x <<= 1; if ((x & 0x100) != 0) x ^= 0x11D; }
        for (int i = 255; i < 512; i++) exp[i] = exp[i - 255];
        for (int a = 1; a < 256; a++)
        {
            Inv[a] = (byte)exp[255 - log[a]];
            for (int b = 1; b < 256; b++) Mul[a, b] = (byte)exp[log[a] + log[b]];
        }
    }

    sealed class Bloco { public int K, M, Recebidos; public byte[]?[] Pedacos = []; public bool Pronto; }
    sealed class Quadro
    {
        public uint Num; public int Tam, NBlocos, Prontos; public long Pts; public byte Flags;
        public Bloco?[] Blocos = []; public byte[] Dados = [];
        public long UltimoUs, FaltaDesdeUs, PrimeiroUs, CompletoUs; public int Pacotes, Nacks, Total;
        public int HiBloco = -1, HiIdx = -1; // posição mais adiantada que chegou (o celular manda em ordem: bloco, idx)
        public long[] ProxNack = []; public int[] PedidoN = [];
        public bool Completo => Prontos == NBlocos;
    }

    readonly Socket sock;
    readonly IPEndPoint celular;
    readonly IPEndPoint? celularR; // socket de resgate do celular (fila de voz do Wi-Fi)
    readonly byte[] token = new byte[4];
    readonly Action<byte[], long, bool> entregar; // dados, pts, chave/config
    readonly string pkg;
    readonly Dictionary<uint, Quadro> quadros = new();
    volatile bool fim;
    bool iniciado, esperandoChave = true;
    uint proximo, maiorVisto;
    long ultimoPedidoChaveUs, ultimoOlaUs;
    public int Entregues, PorFec, PorNack, Perdidos, NacksEnviados, Resgates;
    readonly Dictionary<uint, long> anuncios = new(); // quadro anunciado pela fila de resgate → hora da chegada
    uint maiorAnunciado; bool temAnuncio;
    long ultimoAnuncioUs = long.MinValue / 2, ultimoPedacoUs;
    public bool Recebendo => Entregues > 0;

    static int U16(byte[] b, int i) => BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(i));
    static uint U32(byte[] b, int i) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(i));
    static long U64(byte[] b, int i) => BinaryPrimitives.ReadInt64BigEndian(b.AsSpan(i));

    readonly UdpSeguro cripto; // tudo cifrado: chaves tiradas da ligação TCP que ofereceu este UDP

    public VideoUdp(IPAddress ip, int porta, int portaR, uint tok, string pkg, Action<byte[], long, bool> entregar, CanalSeguro canal)
    {
        cripto = new UdpSeguro(canal.ChaveUdp("pc", tok), canal.ChaveUdp("cel", tok));
        celular = new IPEndPoint(ip, porta);
        if (portaR > 0) celularR = new IPEndPoint(ip, portaR);
        BinaryPrimitives.WriteUInt32BigEndian(token, tok);
        this.entregar = entregar;
        this.pkg = pkg;
        sock = new Socket(ip.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        sock.ReceiveBufferSize = 8 << 20; // um quadro-chave inteiro (~400 pedaços) sem perder nada no PC
        sock.Bind(new IPEndPoint(ip.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        // Sem isso, um ICMP "porta inalcançável" derruba o Receive com WSAECONNRESET
        try { sock.IOControl(unchecked((int)0x9800000C), new byte[4], null); } catch { }
        new Thread(Laco) { IsBackground = true, Name = "Mirra-Udp-" + pkg, Priority = ThreadPriority.Highest }.Start();
    }

    void Mandar(byte tipo, byte[]? resto = null, IPEndPoint? para = null)
    {
        var p = new byte[5 + (resto?.Length ?? 0)];
        p[0] = tipo; Buffer.BlockCopy(token, 0, p, 1, 4);
        if (resto != null) Buffer.BlockCopy(resto, 0, p, 5, resto.Length);
        try { sock.SendTo(cripto.Selar(p), para ?? celular); } catch { }
    }

    void Laco()
    {
        var buf = new byte[2048];
        var cru = new byte[2048];
        EndPoint de = new IPEndPoint(celular.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        try
        {
            while (!fim)
            {
                long agora = RitmoVideo.AgoraUs();
                // Olá a cada 15 ms: abre o caminho no firewall do Windows, avisa o celular onde mandar e mantém o Wi-Fi do
                // celular acordado (em economia de energia ele só ouve a cada ~100 ms: o pedido de reenvio chegava tarde)
                if (agora - ultimoOlaUs > 15_000)
                {
                    ultimoOlaUs = agora;
                    if (eco == null) Mandar(2);
                    else { var h = new byte[8]; BinaryPrimitives.WriteInt64BigEndian(h, agora); Mandar(2, h); }
                    if (celularR != null) Mandar(2, null, celularR); // abre o firewall do Windows para o socket de resgate
                }
                if (sock.Poll(3_000, SelectMode.SelectRead))
                {
                    int n;
                    try { n = sock.ReceiveFrom(cru, ref de); }
                    catch (SocketException) { continue; }
                    var origem = (IPEndPoint)de;
                    if (!origem.Address.Equals(celular.Address) || (n = cripto.Abrir(cru.AsSpan(0, n), buf)) < 0) continue; // de fora do par ou adulterado
                    long tp = RitmoVideo.AgoraUs();
                    if (n == CAB + PEDACO && buf[0] == 1 && origem.Address.Equals(celular.Address))
                    {
                        if (origem.Port == celular.Port) ultimoPedacoUs = tp; // só a fila do vídeo (não o resgate) diz se ela anda
                        Pedaco(buf, tp);
                    }
                    else if (n == 7 && buf[0] == 6 && origem.Address.Equals(celular.Address)) Anuncio(U32(buf, 1), tp);
                    else if (eco != null && n >= 22 && buf[0] == 5) Eco(buf, n, tp);
                }
                long t = RitmoVideo.AgoraUs();
                Avancar(t);
                PedirReenvios(t);
            }
        }
        catch (Exception e) { if (!fim) Base.Log($"udp {pkg}: {e.Message}"); }
    }

    void Anuncio(uint num, long agora)
    {
        ultimoAnuncioUs = agora;
        if (iniciado && (int)(num - proximo) < 0) return;
        anuncios.TryAdd(num, agora);
        if (!temAnuncio || (int)(num - maiorAnunciado) > 0) { maiorAnunciado = num; temAnuncio = true; }
        if (anuncios.Count > 256) anuncios.Clear();
    }

    /// <summary>Quadro anunciado pela fila de resgate e nenhum pedaço de vídeo chegou há 20 ms: a fila do vídeo travou
    /// (as travadas reais duram ~200-250 ms). Com 6 ms disparava à toa enquanto um quadro grande ainda escoava e,
    /// no TikTok, reenviou ~17 mil pedaços em 40 s, congestionando o Wi-Fi. Só os próximos 3 quadros vão pelo resgate.</summary>
    bool Travado(uint num, long agora) =>
        (int)(num - proximo) < RESGATE_QUADROS &&
        anuncios.TryGetValue(num, out long t) && agora - t > TRAVADO_US && agora - ultimoPedacoUs > TRAVADO_US;

    /// <summary>Teste: eco do olá (ida e volta com hora do celular) e hora em que cada quadro saiu do celular.</summary>
    void Eco(byte[] b, int n, long agora)
    {
        long pcUs = U64(b, 5), celUs = U64(b, 13);
        eco!.Append(FormattableString.Invariant($"e;{pcUs};{celUs};{agora}\n"));
        int c = b[21];
        for (int a = 0; a < c && 22 + 12 * a + 12 <= n; a++)
        {
            int o = 22 + 12 * a;
            eco.Append(FormattableString.Invariant($"q;{U32(b, o)};{U64(b, o + 4)};{agora}\n"));
        }
    }

    void Pedaco(byte[] b, long agora)
    {
        byte flags = b[1];
        int bl = U16(b, 2), nb = U16(b, 4), k = U16(b, 10), m = U16(b, 12), idx = U16(b, 14), tam = (int)U32(b, 16);
        uint num = U32(b, 6);
        long pts = U64(b, 20);
        if (nb <= 0 || bl >= nb || k <= 0 || idx >= k + m || tam <= 0 || tam > 16_000_000) return;
        if (iniciado && (int)(num - proximo) < 0) return; // já entregue ou abandonado (reenvio atrasado)
        if ((int)(num - maiorVisto) > 0 || (!iniciado && quadros.Count == 0)) maiorVisto = num;

        if (!quadros.TryGetValue(num, out var q))
        {
            int d = Math.Max(1, (tam + PEDACO - 1) / PEDACO);
            q = new Quadro { Num = num, Tam = tam, NBlocos = nb, Pts = pts, Flags = flags, Blocos = new Bloco?[nb], Dados = new byte[d * PEDACO], ProxNack = new long[nb], PedidoN = new int[nb] };
            quadros[num] = q;
            q.PrimeiroUs = agora;
        }
        q.UltimoUs = agora;
        q.Pacotes++;
        if (bl > q.HiBloco || (bl == q.HiBloco && idx > q.HiIdx)) { q.HiBloco = bl; q.HiIdx = idx; }
        if (q.Blocos[bl] == null) q.Total += k + m;
        var blo = q.Blocos[bl] ??= new Bloco { K = k, M = m, Pedacos = new byte[]?[k + m] };
        if (blo.Pronto || blo.Pedacos[idx] != null || blo.K != k) return;
        var p = new byte[PEDACO];
        Buffer.BlockCopy(b, CAB, p, 0, PEDACO);
        blo.Pedacos[idx] = p;
        if (++blo.Recebidos < k) return;

        // Bloco completo: recupera os dados que faltam com a paridade
        if (!Recuperar(blo)) return;
        int kBase = (q.Dados.Length / PEDACO + nb - 1) / nb;
        for (int j = 0; j < k; j++)
            Buffer.BlockCopy(blo.Pedacos[j]!, 0, q.Dados, (bl * kBase + j) * PEDACO, PEDACO);
        blo.Pronto = true;
        blo.Pedacos = [];
        q.Prontos++;
        if (q.Completo) q.CompletoUs = agora;
    }

    /// <summary>Resolve os dados faltantes: para e faltantes usa e paridades recebidas (submatriz de Cauchy, sempre inversível).</summary>
    bool Recuperar(Bloco b)
    {
        int k = b.K;
        var falta = new List<int>();
        for (int j = 0; j < k; j++) if (b.Pedacos[j] == null) falta.Add(j);
        int e = falta.Count;
        if (e == 0) return true;
        var pars = new List<int>();
        for (int i = 0; i < b.M && pars.Count < e; i++) if (b.Pedacos[k + i] != null) pars.Add(i);
        if (pars.Count < e) return false;

        // Síndrome: paridade menos a contribuição dos dados que chegaram
        var s = new byte[e][];
        for (int r = 0; r < e; r++)
        {
            int i = pars[r];
            var acc = (byte[])b.Pedacos[k + i]!.Clone();
            for (int j = 0; j < k; j++)
            {
                var dj = b.Pedacos[j];
                if (dj == null) continue;
                byte c = Inv[(k + i) ^ j];
                for (int x = 0; x < PEDACO; x++) acc[x] ^= Mul[c, dj[x]];
            }
            s[r] = acc;
        }
        // A (e×e) = C[pars][falta]; inverte por Gauss-Jordan
        var a = new byte[e, 2 * e];
        for (int r = 0; r < e; r++)
        {
            for (int c = 0; c < e; c++) a[r, c] = Inv[(k + pars[r]) ^ falta[c]];
            a[r, e + r] = 1;
        }
        for (int c = 0; c < e; c++)
        {
            int piv = c;
            while (piv < e && a[piv, c] == 0) piv++;
            if (piv == e) return false;
            if (piv != c) for (int x = 0; x < 2 * e; x++) (a[c, x], a[piv, x]) = (a[piv, x], a[c, x]);
            byte iv = Inv[a[c, c]];
            for (int x = 0; x < 2 * e; x++) a[c, x] = Mul[iv, a[c, x]];
            for (int r = 0; r < e; r++)
            {
                if (r == c || a[r, c] == 0) continue;
                byte f = a[r, c];
                for (int x = 0; x < 2 * e; x++) a[r, x] ^= Mul[f, a[c, x]];
            }
        }
        for (int l = 0; l < e; l++)
        {
            var d = new byte[PEDACO];
            for (int r = 0; r < e; r++)
            {
                byte c = a[l, e + r];
                if (c == 0) continue;
                var sr = s[r];
                for (int x = 0; x < PEDACO; x++) d[x] ^= Mul[c, sr[x]];
            }
            b.Pedacos[falta[l]] = d;
        }
        PorFec++;
        return true;
    }

    /// <summary>Entrega em ordem; quadro incompleto com sinal de perda (quadro mais novo chegou ou 6 ms de silêncio):
    /// NACK; passou de 200 ms: desiste e pede quadro-chave.</summary>
    void Avancar(long agora)
    {
        if (!iniciado)
        {
            // Começa pelo quadro completo mais antigo que seja config/chave
            Quadro? ini = null;
            foreach (var q in quadros.Values)
                if (q.Completo && (q.Flags & 3) != 0 && (ini == null || (int)(q.Num - ini.Num) < 0)) ini = q;
            if (ini == null)
            {
                if (quadros.Count > 0 && agora - ultimoPedidoChaveUs > 300_000) { ultimoPedidoChaveUs = agora; Mandar(4); }
                if (quadros.Count > 300) quadros.Clear();
                return;
            }
            iniciado = true; proximo = ini.Num;
            foreach (var n in quadros.Keys.ToList()) if ((int)(n - proximo) < 0) quadros.Remove(n);
        }
        while (true)
        {
            quadros.TryGetValue(proximo, out var q);
            if (q != null && q.Completo)
            {
                quadros.Remove(proximo); proximo++;
                bool chave = (q.Flags & 3) != 0;
                if (esperandoChave && (q.Flags & 1) != 0) esperandoChave = false;
                if (!esperandoChave || chave)
                {
                    var nal = q.Dados.Length == q.Tam ? q.Dados : q.Dados.AsSpan(0, q.Tam).ToArray();
                    if (q.FaltaDesdeUs > 0) PorNack++;
                    Entregues++;
                    csv?.Append(FormattableString.Invariant($"{q.Num};{q.Pts};{q.Flags};{q.Total};{q.Pacotes};{q.PrimeiroUs};{q.UltimoUs};{q.CompletoUs};{q.FaltaDesdeUs};{q.Nacks};{agora}\n"));
                    entregar(nal, q.Pts, chave);
                }
                continue;
            }
            bool maisNovo = (int)(maiorVisto - proximo) > 0;
            bool sinalPerda = maisNovo || Travado(proximo, agora) || (q != null && agora - q.UltimoUs > SILENCIO_US);
            if (!sinalPerda) return;
            // Esperando quadro-chave: quadro comum incompleto não serve para nada, pula sem pedir reenvio
            bool inutil = esperandoChave && q != null && (q.Flags & 3) == 0;
            if (faltaNum != proximo) { faltaNum = proximo; faltaDesdeUs = agora; }
            if (q != null && q.FaltaDesdeUs == 0) q.FaltaDesdeUs = agora;
            if (inutil || agora - faltaDesdeUs > DESISTIR_US)
            {
                quadros.Remove(proximo); proximo++;
                if (inutil) continue;
                Perdidos++;
                esperandoChave = true;
                if (agora - ultimoPedidoChaveUs > 100_000) { ultimoPedidoChaveUs = agora; Mandar(4); }
                continue;
            }
            return;
        }
    }

    /// <summary>NACK enxuto: só pede o que a paridade não cobre, e o quanto antes.
    /// Bloco que já passou (chegou pedaço de bloco seguinte, quadro mais novo ou silêncio): pede K-Recebidos dados.
    /// Bloco em andamento: pede só se os perdidos já passam do que o resto do bloco (dados+paridade) ainda pode cobrir.
    /// Antes pedia TODOS os dados que faltavam, mesmo com paridade sobrando, e dobrava o tráfego das rajadas.</summary>
    void PedirReenvios(long agora)
    {
        if (!iniciado) return;
        uint topo = temAnuncio && (int)(maiorAnunciado - maiorVisto) > 0 ? maiorAnunciado : maiorVisto;
        int janela = (int)(topo - proximo);
        if (janela < 0 || janela > 64) return;
        foreach (var n in nackVazio.Keys.ToList()) if ((int)(n - proximo) < 0) nackVazio.Remove(n);
        foreach (var n in anuncios.Keys.ToList()) if ((int)(n - proximo) < 0) anuncios.Remove(n);
        for (uint num = proximo; (int)(num - topo) <= 0; num++)
        {
            quadros.TryGetValue(num, out var q);
            bool maisNovo = (int)(maiorVisto - num) > 0;
            bool travado = Travado(num, agora);
            if (q == null)
            {
                // Quadro inteiro sumiu (todos os pedaços) ou está preso na fila do vídeo: pede tudo
                if (!maisNovo && !travado) continue;
                if (!nackVazio.TryGetValue(num, out long prox) || agora >= prox)
                {
                    nackVazio[num] = agora + REPETIR_NACK_US + 200 * POR_PEDACO_US; // quadro inteiro: dá tempo de chegar
                    Nack(num, 0xFFFF, null);
                }
                continue;
            }
            if (q.Completo || (esperandoChave && (q.Flags & 3) == 0)) continue;
            bool passou = maisNovo || travado || agora - q.UltimoUs > SILENCIO_US;
            for (int bl = 0; bl < q.NBlocos && bl <= Math.Max(q.HiBloco, passou ? q.NBlocos : -1); bl++)
            {
                var b = q.Blocos[bl];
                bool blocoPassou = passou || bl < q.HiBloco;
                if (b == null)
                {
                    if (!blocoPassou || agora < q.ProxNack[bl]) continue;
                    q.ProxNack[bl] = agora + REPETIR_NACK_US + q.Total / Math.Max(1, q.NBlocos) * POR_PEDACO_US;
                    Nack(q.Num, bl, null); // bloco inteiro: todos os dados
                    q.Nacks++;
                    continue;
                }
                if (b.Pronto) continue;
                int precisa = b.K - b.Recebidos;
                if (!blocoPassou) precisa -= b.K + b.M - 1 - q.HiIdx; // o que ainda vem pode cobrir
                if (precisa <= 0) continue;
                if (agora < q.ProxNack[bl] && precisa <= q.PedidoN[bl]) continue;
                var faltam = new List<int>(precisa);
                for (int j = 0; j < b.K && faltam.Count < precisa; j++) if (b.Pedacos[j] == null) faltam.Add(j);
                // Repetir só depois do tempo de o reenvio chegar (antes 12 ms fixos: pedia de novo o que já vinha)
                q.ProxNack[bl] = agora + REPETIR_NACK_US + faltam.Count * POR_PEDACO_US;
                q.PedidoN[bl] = precisa;
                Nack(q.Num, bl, faltam);
                q.Nacks++;
            }
        }
    }

    readonly Dictionary<uint, long> nackVazio = new();
    uint faltaNum = uint.MaxValue;
    long faltaDesdeUs;

    void Nack(uint num, int bloco, List<int>? idx)
    {
        int n = Math.Min(idx?.Count ?? 0, 600);
        var r = new byte[8 + 2 * n];
        BinaryPrimitives.WriteUInt32BigEndian(r, num);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(4), (ushort)bloco);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(6), (ushort)n);
        for (int i = 0; i < n; i++) BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(8 + 2 * i), (ushort)idx![i]);
        NacksEnviados++;
        // Fila de resgate viva (anúncio no último 1 s): reenvio por ela, que não trava junto com a do vídeo
        bool resgate = celularR != null && RitmoVideo.AgoraUs() - ultimoAnuncioUs < 1_000_000;
        if (resgate) Resgates++;
        Mandar(resgate ? (byte)7 : (byte)3, r);
    }

    public string Resumo() =>
        $"udp: {Entregues} quadros, {PorFec} blocos salvos pela paridade, {PorNack} quadros salvos por reenvio ({NacksEnviados} pedidos, {Resgates} pela fila de resgate), {Perdidos} perdidos";

    /// <summary>Só nos testes: por quadro, pacotes esperados/recebidos e horários (primeiro, último, completo, falta, entrega).</summary>
    public static string? CsvUdp;
    readonly System.Text.StringBuilder? csv = CsvUdp != null ? new("num;pts;flags;total;pacotes;primeiro;ultimo;completo;falta;nacks;entregue\n") : null;

    readonly System.Text.StringBuilder? eco = CsvUdp != null ? new() : null;

    public void Dispose()
    {
        fim = true;
        try { sock.Close(); } catch { }
        Thread.Sleep(20);
        if (csv != null && CsvUdp != null) try { File.WriteAllText(CsvUdp, csv.ToString()); } catch { }
        if (eco != null && CsvUdp != null) try { File.WriteAllText(Path.ChangeExtension(CsvUdp, ".eco.csv"), eco.ToString()); } catch { }
    }
}
