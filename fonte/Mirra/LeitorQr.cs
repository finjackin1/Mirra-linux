using ZXing;
using ZXing.Common;

namespace Mirra;

/// <summary>
/// Webcam (pedido dele 20/12): lê QR code no vídeo da câmera (ZXing.Net, só o plano Y do NV12).
/// Pega um quadro a cada ~250 ms, decodifica fora da thread do vídeo, um por vez.
/// A imagem pode vir espelhada (espelho é feito no celular): alterna leitura normal e invertida.
/// O mesmo conteúdo só é avisado de novo depois de sumir da imagem por 3 s.
/// </summary>
sealed unsafe class LeitorQr
{
    /// <summary>Texto lido e os cantos aproximados do código (0..1 da imagem mostrada).</summary>
    public event Action<string, RectangleF, bool>? Leu; // texto, caixa, novo (false = o mesmo código visto de novo: só a caixa anda)

    readonly BarcodeReaderGeneric leitor = new()
    {
        AutoRotate = false,
        Options = new DecodingOptions { PossibleFormats = [BarcodeFormat.QR_CODE], TryHarder = true },
    };
    byte[] y = [];
    int larg, alt;
    volatile bool ocupado;
    long proximo, vezes;
    string ultimo = "";
    long ultimoVisto;

    /// <summary>Quer um quadro agora? (evita copiar da GPU à toa)</summary>
    public bool QuerQuadro => !ocupado && Environment.TickCount64 >= Interlocked.Read(ref proximo);

    /// <summary>Thread do vídeo: copia o plano Y (NV12) e decodifica em segundo plano.</summary>
    public void Alimentar(byte* dados, int pitch, int w, int h, bool espelhada)
    {
        if (!QuerQuadro || w < 16 || h < 16) return;
        ocupado = true;
        Interlocked.Exchange(ref proximo, Environment.TickCount64 + (Environment.TickCount64 - ultimoVisto < 1500 ? 60 : 250)); // QR à vista: lê mais vezes (a caixa segue o código)
        try
        {
            if (y.Length != w * h) y = new byte[w * h];
            fixed (byte* d = y)
                for (int i = 0; i < h; i++) Buffer.MemoryCopy(dados + (long)pitch * i, d + (long)w * i, w, w);
            larg = w; alt = h;
        }
        catch { ocupado = false; return; }
        bool inverter = espelhada ^ ((vezes++ & 1) == 1);
        Task.Run(() => Decodificar(inverter));
    }

    void Decodificar(bool inverter)
    {
        try
        {
            var fonte = new PlanarYUVLuminanceSource(y, larg, alt, 0, 0, larg, alt, inverter);
            var r = leitor.Decode(fonte);
            long agora = Environment.TickCount64;
            if (r == null || string.IsNullOrEmpty(r.Text)) return;
            bool novo = r.Text != ultimo || agora - ultimoVisto > 3000;
            ultimo = r.Text;
            ultimoVisto = agora;
            // pontos de localização -> caixa em volta do código (eles ficam ~3,5 módulos para dentro dos cantos)
            float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
            foreach (var p in r.ResultPoints ?? [])
            {
                if (p == null) continue;
                float px = inverter ? larg - 1 - p.X : p.X;
                x0 = Math.Min(x0, px); x1 = Math.Max(x1, px); y0 = Math.Min(y0, p.Y); y1 = Math.Max(y1, p.Y);
            }
            var caixa = RectangleF.Empty;
            if (x1 > x0 && y1 > y0)
            {
                float m = Math.Max(x1 - x0, y1 - y0) * 0.22f;
                caixa = RectangleF.FromLTRB((x0 - m) / larg, (y0 - m) / alt, (x1 + m) / larg, (y1 + m) / alt);
            }
            Leu?.Invoke(r.Text, caixa, novo);
        }
        catch (Exception e) { Base.Log("qr: " + e.Message); }
        finally { ocupado = false; }
    }

    /// <summary>Teste sem celular: QR gerado num quadro 1920x1080 cinza (normal e espelhado), lido pelo mesmo caminho.</summary>
    internal static int Testar()
    {
        const string texto = "https://exemplo.com.br/convite?id=123&nome=João";
        using var g = new QRCoder.QRCodeGenerator();
        using var q = g.CreateQrCode(texto, QRCoder.QRCodeGenerator.ECCLevel.M, forceUtf8: true);
        int falhas = 0;
        foreach (bool espelho in new[] { false, true })
            foreach (bool avisoEspelho in new[] { false, true })
            {
                const int W = 1920, H = 1080, mod = 7, x0 = 1200, y0 = 300;
                var quadro = new byte[W * H * 3 / 2];
                Array.Fill(quadro, (byte)150);
                var m = q.ModuleMatrix;
                for (int yy = 0; yy < m.Count; yy++)
                    for (int xx = 0; xx < m[yy].Count; xx++)
                        for (int dy = 0; dy < mod; dy++)
                            for (int dx = 0; dx < mod; dx++)
                            {
                                int px = x0 + xx * mod + dx;
                                if (espelho) px = W - 1 - px;
                                quadro[(y0 + yy * mod + dy) * W + px] = m[yy][xx] ? (byte)20 : (byte)235;
                            }
                var l = new LeitorQr();
                string? lido = null; RectangleF cx = default;
                using var fim = new ManualResetEventSlim();
                l.Leu += (t, c, _) => { lido = t; cx = c; fim.Set(); };
                var t0 = Environment.TickCount64;
                for (int tent = 0; tent < 4 && lido == null; tent++)
                {
                    while (!l.QuerQuadro) Thread.Sleep(10);
                    fixed (byte* d = quadro) l.Alimentar(d, W, W, H, avisoEspelho);
                    fim.Wait(1500);
                }
                bool ok = lido == texto;
                if (!ok) falhas++;
                Console.WriteLine($"espelhado={espelho} aviso={avisoEspelho}: {(ok ? "OK" : "FALHOU (" + lido + ")")} {Environment.TickCount64 - t0} ms caixa x={cx.X:0.000} y={cx.Y:0.000} w={cx.Width:0.000}");
            }
        Console.WriteLine(falhas == 0 ? "PASSOU" : "FALHOU");
        return falhas == 0 ? 0 : 1;
    }
}
