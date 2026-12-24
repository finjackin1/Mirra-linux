using System.Collections.Concurrent;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using Mirra.Linux;
using SkiaSharp;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using D2DAlpha = Vortice.DCommon.AlphaMode;
using D2DPixelFormat = Vortice.DCommon.PixelFormat;
using Format = Vortice.DXGI.Format;

namespace Mirra;

/// <summary>
/// Vídeo do celular na janela: H.264 pela placa (VAAPI; sem ela, processador) e desenho em OpenGL + Skia, sem esperar o
/// V-Sync. Mesmo contrato da versão do Windows (Media Foundation + Direct3D 11 + Direct2D).
/// Cada janela tem uma thread de desenho, dona do OpenGL: quem decodifica só pede o quadro.
/// </summary>
sealed unsafe class VideoGpu : IDisposable
{
    readonly object trava = new();
    readonly int jan;
    public int LargVideo = 1080, AltVideo = 2340;
    public volatile bool SemCantos;
    /// <summary>Moldura de aparelho em volta do vídeo, em pixels (lados e embaixo; em cima); Alca/Borda = mouse nela.</summary>
    public volatile int MolduraLado, MolduraTopo;
    public volatile bool SobreAlca, SobreBorda;
    float brilhoAlca, brilhoBorda; long tBrilho;
    public Action<int, int>? TamanhoMudou;
    public volatile int Rotacao;
    /// <summary>Vídeo espelhado só no desenho da janela; a cópia para a webcam, foto e gravação sai sem espelho.</summary>
    public volatile bool Espelhar;
    public volatile float OpacidadeCortina = 1f;
    public readonly record struct Caixa(float X, float Y, float W, float H, bool Alvo);
    public volatile Caixa[]? Caixas;
    public Action<ID2D1RenderTarget, ID2D1Factory, float, float>? Sobreposicao;
    public delegate void QuadroCpu(byte* dados, int pitch, int altTex, int larg, int alt);
    public QuadroCpu? CopiaCpu;
    public Func<bool>? CopiaCpuAtiva;
    public Action<Bitmap>? RecorteFeito;
    Rectangle recortePedido; int querRecorte;
    public void PedirRecorte(Rectangle r) { recortePedido = r; Volatile.Write(ref querRecorte, 1); Redesenhar(); }

    int largJanela, altJanela;
    readonly float raioRel; readonly Color4 corCantos;
    IntPtr dec, gl; GRContext? gr; GRGlInterface? glIface;
    SKSurface? sup; GRBackendRenderTarget? alvoGl; int supW, supH;
    ID2D1RenderTarget? alvo2d; readonly ID2D1Factory d2d = new();
    ID2D1SolidColorBrush? pincel, pincelCaixa; Bitmap? iconeCortina; ID2D1Bitmap? bmpCortina;
    byte[] juntos = [];
    readonly Thread thread; readonly AutoResetEvent sinal = new(false); volatile bool vivo = true;
    readonly ConcurrentQueue<Action> naThread = new();
    bool temQuadro;

    public bool Ativo { get; private set; }
    public int Quadros { get; private set; }
    public int QuadrosPerdidos { get; private set; }

    public VideoGpu(IntPtr hwndPainel, int largPainel, int altPainel, float raioRelativo, Color corDosCantos, Bitmap? icone)
    {
        jan = (int)hwndPainel; raioRel = raioRelativo;
        corCantos = new Color4(corDosCantos.R / 255f, corDosCantos.G / 255f, corDosCantos.B / 255f, 1f);
        iconeCortina = icone; largJanela = Math.Max(1, largPainel); altJanela = Math.Max(1, altPainel);
        dec = N.mq_dec_novo(Environment.GetEnvironmentVariable("MIRRA_SEM_PLACA") == null ? 1 : 0);
        Ativo = dec != IntPtr.Zero;
        Base.Log(Ativo ? $"video gpu: ativo ({(N.mq_dec_placa(dec) != 0 ? "VAAPI" : "processador")})" : "video gpu: decodificador H.264 indisponível");
        thread = new Thread(Laco) { IsBackground = true, Name = "Mirra-Desenho" };
        thread.Start();
    }

    void Laco()
    {
        gl = N.mq_gl_novo(jan);
        while (vivo)
        {
            sinal.WaitOne();
            if (!vivo) break;
            while (naThread.TryDequeue(out var a)) try { a(); } catch (Exception e) { Base.Log("video gpu: " + e.Message); }
            try { Desenhar(); } catch (Exception e) { Base.Log("video gpu desenhar: " + e.Message); }
        }
        if (gl != IntPtr.Zero)
        {
            bool c = N.mq_gl_comecar(gl) != 0;
            lock (trava) LimparD2d();
            if (!c) gr?.AbandonContext(true);
            gr?.Dispose(); glIface?.Dispose();
            if (c) N.mq_gl_soltar(gl);
            N.mq_gl_fim(gl); gl = IntPtr.Zero;
        }
        lock (trava) { iconeCortina?.Dispose(); iconeCortina = null; }
    }

    public bool Decodificar(byte[] nal, long ptsUs, bool apresentar)
    {
        if (!Ativo || nal.Length == 0) return false;
        bool novo;
        lock (trava)
        {
            if (!Ativo) return false;
            N.mq_dec_pressa(dec, apresentar ? 0 : 1); PorEstudio();
            int r; fixed (byte* p = nal) r = N.mq_dec_envia(dec, p, nal.Length, ptsUs);
            if (r < 0 && ++QuadrosPerdidos <= 5) Base.Log("video gpu: decodificador recusou quadro");
            novo = r > 0;
            if (novo)
            {
                Quadros++; temQuadro = true;
                int w, h; N.mq_dec_medida(dec, &w, &h);
                if (w != LargVideo || h != AltVideo) { Base.Log($"video gpu: vídeo {w}x{h}"); LargVideo = w; AltVideo = h; TamanhoMudou?.Invoke(w, h); }
                if (CopiaCpu is { } cc && CopiaCpuAtiva?.Invoke() != false)
                {
                    try
                    {   byte* y, uv; int py, puv; if (N.mq_dec_quadro(dec, &y, &uv, &py, &puv, &w, &h) == 0) return novo; // só aqui o quadro desce da placa para a memória
                        // o resto do programa espera Y e UV no mesmo bloco, com a mesma largura de linha
                        long altTex = (uv - y) / py;
                        if (py == puv && uv > y && (uv - y) % py == 0 && altTex >= h && altTex < h + 256) cc(y, py, (int)altTex, w, h);
                        else
                        {
                            int passo = (w + 1) & ~1; if (juntos.Length < passo * (h + (h + 1) / 2)) juntos = new byte[passo * (h + (h + 1) / 2)];
                            fixed (byte* d = juntos)
                            {
                                for (int i = 0; i < h; i++) Buffer.MemoryCopy(y + (long)i * py, d + (long)i * passo, passo, w);
                                for (int i = 0; i < (h + 1) / 2; i++) Buffer.MemoryCopy(uv + (long)i * puv, d + (long)(h + i) * passo, passo, passo);
                                cc(d, passo, h, w, h);
                            }
                        }
                    }
                    catch (Exception e) { Base.Log("video gpu copia cpu: " + e.Message); CopiaCpu = null; }
                }
            }
        }
        if (novo && apresentar) sinal.Set();
        return novo;
    }

    public void Redimensionar(int larg, int alt) { largJanela = Math.Max(1, larg); altJanela = Math.Max(1, alt); sinal.Set(); }
    public void Redesenhar() { if (Ativo) sinal.Set(); }

    /// <summary>Câmera: tira o granulado de cada quadro (na placa de vídeo).</summary>
    public void LimparImagem(bool liga) { lock (trava) if (Ativo) N.mq_dec_limpar(dec, liga ? 1 : 0); }

    /// <summary>Câmera: efeito Realce (0 = desligado, até 100) e o rosto que recebe a luz (0..1 da imagem). Valem no próximo quadro:
    /// quem muda não espera a placa.</summary>
    public volatile int Estudio;
    public Action? EstudioParou; // a placa não dá conta: o efeito não aparece
    object? rostoLuz; bool estudioDito;
    public void RostoLuz(RectangleF? r) => Volatile.Write(ref rostoLuz, r);
    void PorEstudio()
    {
        int f = Estudio; bool ok = N.mq_dec_estudio(dec, f) != 0;
        if (f == 0) estudioDito = false;
        else if (!ok) { if (!estudioDito) { estudioDito = true; EstudioParou?.Invoke(); } }
        else if (Volatile.Read(ref rostoLuz) is RectangleF r) N.mq_dec_rosto(dec, 1, r.X, r.Y, r.Width, r.Height);
        else N.mq_dec_rosto(dec, 0, 0, 0, 0, 0);
    }

    int quadroPedido;
    public void PedirQuadro()
    {
        if (Interlocked.Exchange(ref quadroPedido, 1) == 1) return;
        _ = Task.Delay(16).ContinueWith(_ => { Volatile.Write(ref quadroPedido, 0); Redesenhar(); });
    }

    bool Preparar(out int w, out int h)
    {
        w = h = 0;
        if (gl == IntPtr.Zero || N.mq_gl_comecar(gl) == 0) return false;
        int a, b; N.mq_gl_tamanho(gl, &a, &b); w = a; h = b;
        if (gr == null)
        {
            glIface = N.mq_gl_es(gl) != 0 ? GRGlInterface.CreateGles(N.mq_gl_proc) : GRGlInterface.CreateOpenGl(N.mq_gl_proc);
            gr = GRContext.CreateGl(glIface) ?? throw new InvalidOperationException("Skia sem OpenGL");
        }
        if (sup == null || supW != w || supH != h)
        {
            alvo2d?.Dispose(); sup?.Dispose(); alvoGl?.Dispose();
            alvoGl = new GRBackendRenderTarget(w, h, 0, 8, new GRGlFramebufferInfo(N.mq_gl_fbo(gl), 0x8058 /* RGBA8 */));
            sup = SKSurface.Create(gr, alvoGl, GRSurfaceOrigin.BottomLeft, SKColorType.Rgba8888) ?? throw new InvalidOperationException("superfície");
            alvo2d = new ID2D1RenderTarget(sup); supW = w; supH = h;
        }
        return true;
    }

    void Desenhar(bool apresentar = true)
    {
        if (!Preparar(out int w, out int h)) return;
        lock (trava)
        {
            if (!Ativo) { N.mq_gl_soltar(gl); return; }
            Pintar(w, h);
        }
        if (apresentar) N.mq_gl_mostrar(gl);
        N.mq_gl_soltar(gl);
    }

    void Pintar(int larg, int alt)
    {
        bool soCortina = !temQuadro || OpacidadeCortina >= 1f;
        // w x h = o conteúdo, dentro da moldura; tudo que é desenhado por cima usa essa área como se fosse a janela
        int ml = MolduraLado, mt = MolduraTopo, w = Math.Max(1, larg - 2 * ml), h = Math.Max(1, alt - mt - ml);
        N.mq_gl_limpa(gl, larg, alt);
        // o vídeo já vem girado no horário dentro do quadro: desvira no anti-horário
        if (!soCortina) N.mq_gl_video(gl, dec, (Rotacao & 3) + (Espelhar ? 4 : 0), ml, mt, w, h, alt);
        gr!.ResetContext();
        var alvo = alvo2d!; alvo.Origem = SKMatrix.CreateTranslation(ml, mt); float op = Math.Clamp(OpacidadeCortina, 0f, 1f);
        pincel ??= alvo.CreateSolidColorBrush(corCantos);
        if (bmpCortina == null && iconeCortina is { } ic && op > 0f)
        {
            var bd = ic.LockBits(new Rectangle(0, 0, ic.Width, ic.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try { bmpCortina = alvo.CreateBitmap(new SizeI(ic.Width, ic.Height), bd.Scan0, (uint)bd.Stride, new BitmapProperties(new D2DPixelFormat(Format.B8G8R8A8_UNorm, D2DAlpha.Premultiplied))); }
            finally { ic.UnlockBits(bd); }
        }
        alvo.BeginDraw();
        if (soCortina) alvo.Clear(corCantos);
        else if (op > 0f) { pincel.Opacity = op; alvo.FillRectangle(new Rect(0, 0, w, h), pincel); }
        if (bmpCortina != null && op > 0f)
        {
            float lado = 0.30f * Math.Min(w, h);
            alvo.DrawBitmap(bmpCortina, new Rect((w - lado) / 2f, (h - lado) / 2f, lado, lado), op, BitmapInterpolationMode.Linear, null);
        }
        pincel.Opacity = 1f;
        if (!soCortina && Caixas is { Length: > 0 } cx)
        {
            pincelCaixa ??= alvo.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 1f));
            float esp = Math.Max(2f, Math.Min(w, h) / 300f);
            foreach (var c in cx)
            {
                pincelCaixa.Color = c.Alvo ? new Color4(0x60 / 255f, 0xCD / 255f, 1f, 1f) : new Color4(1f, 1f, 1f, 0.6f);
                var r = new RectangleF(c.X * w, c.Y * h, c.W * w, c.H * h);
                float raio = Math.Min(r.Width, r.Height) * 0.12f;
                alvo.DrawRoundedRectangle(new RoundedRectangle(r, raio, raio), pincelCaixa, c.Alvo ? esp * 1.5f : esp);
            }
        }
        if (!soCortina && Sobreposicao is { } sob)
            try { sob(alvo, d2d, w, h); } catch (Exception e) { Base.Log("video gpu sobreposicao: " + e.Message); }
        FazerRecorte(ml, mt, w, h);
        alvo.Origem = SKMatrix.Identity; alvo.BeginDraw();
        float curva = raioRel * Math.Min(w, h);
        if (mt > 0) Moldurar(alvo.Tela, larg, alt, ml, mt, curva);
        if (raioRel > 0 && !SemCantos) RecortarCantos(alvo.Tela, larg, alt, curva + ml);
        gr.Flush(); gr.Submit(false);
    }

    /// <summary>Corpo do aparelho em volta do vídeo, com a alça de mover em cima. O mouse só clareia a borda e a alça.</summary>
    void Moldurar(SKCanvas c, int w, int h, int ml, int mt, float raio)
    {
        long agora = Environment.TickCount64; float passo = Math.Min(50, agora - tBrilho) / 150f; tBrilho = agora;
        static float Ir(float de, bool liga, float p) => liga ? Math.Min(1, de + p) : Math.Max(0, de - p);
        brilhoAlca = Ir(brilhoAlca, SobreAlca, passo); brilhoBorda = Ir(brilhoBorda, SobreBorda, passo);
        if (brilhoAlca != (SobreAlca ? 1 : 0) || brilhoBorda != (SobreBorda ? 1 : 0)) PedirQuadro();
        float e = ml / 6f, rf = raio + ml;
        using var fora = new SKRoundRect(new SKRect(0, 0, w, h), rf, rf); using var dentro = new SKRoundRect(new SKRect(ml, mt, w - ml, h - ml), raio, raio);
        using var t = new SKPaint { IsAntialias = true, Color = new SKColor(0x26, 0x27, 0x2A) };
        c.DrawRoundRectDifference(fora, dentro, t);
        t.IsStroke = true; t.StrokeWidth = Math.Max(1, e); t.Color = SKColors.White.WithAlpha((byte)(46 + 70 * brilhoBorda));
        using var linha = new SKRoundRect(new SKRect(e / 2, e / 2, w - e / 2, h - e / 2), rf - e / 2, rf - e / 2); c.DrawRoundRect(linha, t);
        t.IsStroke = false; t.Color = SKColors.White.WithAlpha((byte)(80 + 130 * brilhoAlca));
        float la = Math.Min(48 * e, w * .3f), aa = 4 * e; c.DrawRoundRect(new SKRect((w - la) / 2, (mt - aa) / 2, (w + la) / 2, (mt + aa) / 2), aa / 2, aa / 2, t);
    }

    /// <summary>Cantos curvos: apaga o que passa da curva (a janela é transparente ali), com a borda lisa.</summary>
    static void RecortarCantos(SKCanvas c, int w, int h, float r)
    {
        using var p = new SKPath { FillType = SKPathFillType.InverseWinding }; p.AddRoundRect(new SKRect(0, 0, w, h), r, r);
        using var t = new SKPaint { IsAntialias = true, BlendMode = SKBlendMode.DstOut, Color = SKColors.Black };
        c.DrawPath(p, t);
    }

    static Bitmap Copiar(SKSurface s, Rectangle r)
    {
        var b = new SKBitmap(r.Width, r.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        s.ReadPixels(b.Info, b.GetPixels(), b.RowBytes, r.X, r.Y);
        return new Bitmap(b);
    }

    void FazerRecorte(int x, int y, int w, int h)
    {
        if (Interlocked.Exchange(ref querRecorte, 0) == 0 || RecorteFeito is not { } cb) return;
        var r = Rectangle.Intersect(recortePedido, new Rectangle(0, 0, w, h));
        if (r.Width < 4 || r.Height < 4) return;
        r.Offset(x, y);
        try { gr!.Flush(); cb(Copiar(sup!, r)); } catch (Exception e) { Base.Log("video gpu recorte: " + e.Message); }
    }

    /// <summary>Teste: desenha e copia para um Bitmap.</summary>
    public Bitmap? CapturarTela()
    {
        if (!Ativo) return null;
        Bitmap? b = null; using var pronto = new ManualResetEventSlim();
        naThread.Enqueue(() => { try { if (!Preparar(out int w, out int h)) return; lock (trava) { if (!Ativo) return; Pintar(w, h); b = Copiar(sup!, new Rectangle(0, 0, w, h)); } N.mq_gl_soltar(gl); } finally { pronto.Set(); } });
        sinal.Set(); pronto.Wait(3000);
        return b;
    }

    void LimparD2d()
    {
        pincel = null; pincelCaixa = null; bmpCortina?.Dispose(); bmpCortina = null;
        alvo2d?.Dispose(); alvo2d = null; sup?.Dispose(); sup = null; alvoGl?.Dispose(); alvoGl = null;
    }

    public void Dispose()
    {
        lock (trava) { if (!Ativo && dec == IntPtr.Zero) return; Ativo = false; N.mq_dec_fim(dec); dec = IntPtr.Zero; }
        vivo = false; sinal.Set();
        // a janela só some depois que a thread soltar o OpenGL dela
        thread.Join(2000);
    }
}
