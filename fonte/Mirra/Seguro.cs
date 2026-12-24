using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Mirra;

/// <summary>Celular recusou: este PC não está pareado com ele (precisa do QR code ou do cabo).</summary>
sealed class NaoPareadoException(string m) : IOException(m);

/// <summary>
/// Toda ligação com o celular (motor 47911 e app 47910) passa por aqui (par do Seguro.java). Cada celular pareado
/// tem uma chave de 32 bytes só dele (QR code ou cabo). Aperto de mão: PC "MIRRA-OLA 1 pcId nC" -> celular
/// "OK celId nS provaS" -> PC "provaC"; as provas são HMAC-SHA256 com os dois sorteios (ninguém manda a chave).
/// Depois tudo vai cifrado com AES-256-GCM (chave por sentido, contador como nonce) em registros
/// [u32 tamanho][cifrado + etiqueta de 16].
/// </summary>
static class Seguro
{
    public const string Versao = "1";
    public const int MaxReg = 65536, Etiq = 16;

    public static byte[] Hmac(byte[] k, string msg) => HMACSHA256.HashData(k, Encoding.UTF8.GetBytes(msg));

    public static byte[] Nonce(long n)
    {
        var b = new byte[12];
        BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(4), n);
        return b;
    }

    /// <summary>Aperto de mão do lado do PC. Devolve o canal cifrado; o celular que respondeu fica em CelId.</summary>
    public static async Task<CanalSeguro> ApertoAsync(Stream raw, CancellationToken ct)
    {
        string nC = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        string pcId = Pareamento.PcId;
        await raw.WriteAsync(Encoding.ASCII.GetBytes($"MIRRA-OLA {Versao} {pcId} {nC}\n"), ct);
        string resp = await LerLinhaAsync(raw, ct);
        var p = resp.Split(' ');
        if (p.Length >= 2 && p[0] == "ERRO") throw new NaoPareadoException("celular não pareado com este PC");
        if (p.Length < 4 || p[0] != "OK") throw new IOException("celular respondeu fora do protocolo (app antigo?)");
        string celId = p[1], b = nC + "|" + p[2];
        byte[] provaS = Convert.FromHexString(p[3]);
        byte[]? k = null;
        bool novo = false;
        foreach (var (cand, pendente) in Pareamento.Candidatas(celId))
            if (CryptographicOperations.FixedTimeEquals(provaS, Hmac(cand, $"mirra-prova-s|{pcId}|{celId}|{b}"))) { k = cand; novo = pendente; break; }
        if (k == null) throw new NaoPareadoException("chave do celular não confere");
        await raw.WriteAsync(Encoding.ASCII.GetBytes(Convert.ToHexString(Hmac(k, $"mirra-prova-c|{pcId}|{celId}|{b}")).ToLowerInvariant() + "\n"), ct);
        if (novo) Pareamento.Confirmar(celId, k);
        return new CanalSeguro(raw, Hmac(k, "mirra-cs|" + b), Hmac(k, "mirra-sc|" + b), Hmac(k, "mirra-udp|" + b), celId);
    }

    static async Task<string> LerLinhaAsync(Stream s, CancellationToken ct)
    {
        var l = new List<byte>(160);
        var um = new byte[1];
        while (true)
        {
            if (await s.ReadAsync(um, ct) <= 0) throw new IOException("celular fechou a ligação");
            if (um[0] == '\n') break;
            if (l.Count > 600) throw new IOException("linha longa");
            l.Add(um[0]);
        }
        return Encoding.UTF8.GetString(l.ToArray()).Trim();
    }
}

/// <summary>Ligação cifrada com o celular (registros AES-256-GCM).</summary>
sealed class CanalSeguro : Stream
{
    readonly Stream raw;
    readonly AesGcm tx, rx;
    readonly byte[] chaveUdp;
    long nTx, nRx;
    readonly SemaphoreSlim travaTx = new(1, 1);
    byte[] buf = [];
    int pos, fim;
    public string CelId { get; }

    public CanalSeguro(Stream raw, byte[] kTx, byte[] kRx, byte[] kUdp, string celId)
    {
        this.raw = raw;
        tx = new AesGcm(kTx, Seguro.Etiq);
        rx = new AesGcm(kRx, Seguro.Etiq);
        chaveUdp = kUdp;
        CelId = celId;
    }

    /// <summary>Chave do vídeo UDP desta ligação: lado "cel" (celular manda) ou "pc"; token da oferta.</summary>
    public byte[] ChaveUdp(string lado, uint token) => Seguro.Hmac(chaveUdp, $"mirra-udp-{lado}|{token:x8}");

    byte[] Registro(ReadOnlySpan<byte> d)
    {
        var r = new byte[4 + d.Length + Seguro.Etiq];
        BinaryPrimitives.WriteInt32BigEndian(r, d.Length + Seguro.Etiq);
        tx.Encrypt(Seguro.Nonce(nTx++), d, r.AsSpan(4, d.Length), r.AsSpan(4 + d.Length, Seguro.Etiq));
        return r;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> d)
    {
        travaTx.Wait();
        try
        {
            while (d.Length > 0)
            {
                int m = Math.Min(d.Length, Seguro.MaxReg);
                raw.Write(Registro(d[..m]));
                d = d[m..];
            }
        }
        finally { travaTx.Release(); }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> d, CancellationToken ct = default)
    {
        await travaTx.WaitAsync(ct);
        try
        {
            while (d.Length > 0)
            {
                int m = Math.Min(d.Length, Seguro.MaxReg);
                await raw.WriteAsync(Registro(d.Span[..m]), ct);
                d = d[m..];
            }
        }
        finally { travaTx.Release(); }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    /// <summary>false = fim limpo da ligação (entre registros).</summary>
    async ValueTask<bool> ProximoAsync(bool assincrono, CancellationToken ct)
    {
        var cab = new byte[4];
        int lido = assincrono ? await raw.ReadAtLeastAsync(cab, 4, false, ct) : raw.ReadAtLeast(cab, 4, false);
        if (lido == 0) return false;
        if (lido < 4) throw new EndOfStreamException();
        int t = BinaryPrimitives.ReadInt32BigEndian(cab);
        if (t < Seguro.Etiq || t > Seguro.MaxReg + Seguro.Etiq) throw new IOException("registro inválido");
        var c = new byte[t];
        if (assincrono) await raw.ReadExactlyAsync(c, ct); else raw.ReadExactly(c);
        var p = new byte[t - Seguro.Etiq];
        try { rx.Decrypt(Seguro.Nonce(nRx++), c.AsSpan(0, p.Length), c.AsSpan(p.Length), p); }
        catch (CryptographicException) { throw new IOException("registro adulterado"); }
        buf = p; pos = 0; fim = p.Length;
        return true;
    }

    public override int Read(Span<byte> d)
    {
        if (d.Length == 0) return 0;
        while (pos >= fim) if (!ProximoAsync(false, default).GetAwaiter().GetResult()) return 0;
        int m = Math.Min(d.Length, fim - pos);
        buf.AsSpan(pos, m).CopyTo(d);
        pos += m;
        return m;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override async ValueTask<int> ReadAsync(Memory<byte> d, CancellationToken ct = default)
    {
        if (d.Length == 0) return 0;
        while (pos >= fim) if (!await ProximoAsync(true, ct)) return 0;
        int m = Math.Min(d.Length, fim - pos);
        buf.AsMemory(pos, m).CopyTo(d);
        pos += m;
        return m;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override void Flush() => raw.Flush();
    public override Task FlushAsync(CancellationToken ct) => raw.FlushAsync(ct);
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) { raw.Dispose(); tx.Dispose(); rx.Dispose(); }
        base.Dispose(disposing);
    }
}

/// <summary>Vídeo UDP cifrado: [u64 contador][cifrado + etiqueta] (par do Seguro.Udp do celular).</summary>
sealed class UdpSeguro : IDisposable
{
    readonly AesGcm tx, rx;
    readonly object travaTx = new(), travaRx = new();
    long n = 1;

    public UdpSeguro(byte[] kTx, byte[] kRx) { tx = new AesGcm(kTx, Seguro.Etiq); rx = new AesGcm(kRx, Seguro.Etiq); }

    public byte[] Selar(ReadOnlySpan<byte> p)
    {
        var r = new byte[8 + p.Length + Seguro.Etiq];
        lock (travaTx)
        {
            long k = n++;
            BinaryPrimitives.WriteInt64BigEndian(r, k);
            tx.Encrypt(Seguro.Nonce(k), p, r.AsSpan(8, p.Length), r.AsSpan(8 + p.Length, Seguro.Etiq));
        }
        return r;
    }

    /// <summary>Tamanho do conteúdo aberto em <paramref name="dst"/>, ou -1 se não for do par (ou adulterado).</summary>
    public int Abrir(ReadOnlySpan<byte> pacote, Span<byte> dst)
    {
        if (pacote.Length < 8 + Seguro.Etiq) return -1;
        int m = pacote.Length - 8 - Seguro.Etiq;
        if (dst.Length < m) return -1;
        try
        {
            lock (travaRx) rx.Decrypt(Seguro.Nonce(BinaryPrimitives.ReadInt64BigEndian(pacote)), pacote.Slice(8, m), pacote.Slice(8 + m, Seguro.Etiq), dst[..m]);
            return m;
        }
        catch (CryptographicException) { return -1; }
    }

    public void Dispose() { tx.Dispose(); rx.Dispose(); }
}
