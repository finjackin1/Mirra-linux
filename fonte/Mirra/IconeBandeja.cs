using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

using static Mirra.Linux.Win32;

namespace Mirra;

/// <summary>
/// Ícone da bandeja com o celular conectado: bateria com o número recortado (mesmo desenho de iconeBandeja em
/// docs/prototipos/central/ESCOLHIDA/comum.js). Desconectado usa o ícone normal do Mirra.
/// </summary>
enum EstiloBateria { Padrao, Samsung, Motorola, Xiaomi }

static class IconeBandeja
{


    /// <summary>Lado do ícone da bandeja no DPI da barra de tarefas (o da janela escondida do Mirra pode ficar em 96).</summary>
    public static int Tamanho(int dpi) => Math.Max(16, GetSystemMetricsForDpi(49 /* SM_CXSMICON */, (uint)DpiBarra(dpi)));

    /// <summary>A bandeja pode estar em qualquer monitor: usa a maior escala (o Plasma reduz sem perder nitidez).</summary>
    public static int DpiBarra(int dpi) => (int)Math.Round(96 * Screen.AllScreens.Max(s => s.Escala));

    /// <summary>Icon.FromHandle não é dono do handle: quem usa libera com Liberar depois de trocar o ícone.</summary>
    public static Icon Bateria(int nivel, bool carregando, int tam, EstiloBateria estilo = EstiloBateria.Padrao, bool escuro = true)
    {
        using var bmp = Desenhar(nivel, carregando, tam, estilo, escuro);
        return Icon.FromHandle(bmp.GetHicon());
    }

    /// <summary>Bateria que o celular desenhou (PNG) no meio do ícone quadrado, pixel a pixel (sem reescalar).</summary>
    public static Icon DoPng(byte[] png, int tam)
    {
        using var ms = new MemoryStream(png);
        using var src = new Bitmap(ms);
        using var bmp = new Bitmap(tam, tam, PixelFormat.Format32bppArgb);
        if (src.Width > tam && src.Width == src.Height && src.Width % tam == 0)
        {
            // média exata de cada bloco (caixa): o bicúbico espalhava a borda fina pelos vizinhos e o preto ficava cinza
            int f = src.Width / tam;
            using var s32 = src.Clone(new Rectangle(0, 0, src.Width, src.Height), PixelFormat.Format32bppArgb);
            var ds = s32.LockBits(new Rectangle(0, 0, s32.Width, s32.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var dd = bmp.LockBits(new Rectangle(0, 0, tam, tam), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            var a = new byte[ds.Stride * s32.Height]; Marshal.Copy(ds.Scan0, a, 0, a.Length);
            var o = new byte[dd.Stride * tam];
            for (int y = 0; y < tam; y++)
                for (int x = 0; x < tam; x++)
                {
                    long sb = 0, sg = 0, sr = 0, sa = 0;
                    for (int yy = y * f; yy < y * f + f; yy++)
                        for (int xx = x * f; xx < x * f + f; xx++)
                        {
                            int i = yy * ds.Stride + xx * 4, al = a[i + 3];
                            sb += a[i] * al; sg += a[i + 1] * al; sr += a[i + 2] * al; sa += al; // pré-multiplicado
                        }
                    int j = y * dd.Stride + x * 4;
                    if (sa > 0) { o[j] = (byte)(sb / sa); o[j + 1] = (byte)(sg / sa); o[j + 2] = (byte)(sr / sa); }
                    o[j + 3] = (byte)((sa + f * f / 2) / (f * f));
                }
            Marshal.Copy(o, 0, dd.Scan0, o.Length);
            s32.UnlockBits(ds); bmp.UnlockBits(dd);
            return Icon.FromHandle(bmp.GetHicon());
        }
        if (src.Width > tam && src.Width == src.Height)
        {
            // desenho em alta resolução (8x) reduzido para o tamanho da bandeja: cada pixel final = média dos 64 de baixo
            using var g2 = Graphics.FromImage(bmp);
            g2.CompositingMode = CompositingMode.SourceCopy;
            g2.CompositingQuality = CompositingQuality.HighQuality;
            g2.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g2.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using var ia = new ImageAttributes(); ia.SetWrapMode(WrapMode.TileFlipXY); // sem borda escura nas pontas
            g2.DrawImage(src, new Rectangle(0, 0, tam, tam), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
            return Icon.FromHandle(bmp.GetHicon());
        }
        using (var g = Graphics.FromImage(bmp))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            int w = Math.Min(src.Width, tam), h = Math.Min(src.Height, tam);
            g.DrawImage(src, new Rectangle((tam - w) / 2, (tam - h) / 2, w, h), new Rectangle(0, 0, w, h), GraphicsUnit.Pixel);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    /// <summary>Faixa horizontal de quadros t x t (animação da bandeja) -> ícones; null se não for faixa (motor antigo).</summary>
    public static Icon[]? Quadros(byte[] png, int tam)
    {
        using var ms = new MemoryStream(png);
        using var src = new Bitmap(ms);
        if (src.Height != tam || src.Width < tam * 2 || src.Width % tam != 0) return null;
        var r = new Icon[src.Width / tam];
        for (int i = 0; i < r.Length; i++)
        {
            using var q = src.Clone(new Rectangle(i * tam, 0, tam, tam), PixelFormat.Format32bppArgb);
            r[i] = Icon.FromHandle(q.GetHicon());
        }
        return r;
    }

    public static void Liberar(Icon? icone)
    {
        if (icone == null) return;
        IntPtr h = icone.Handle;
        icone.Dispose();
        DestroyIcon(h);
    }

    /// <summary>Marca do celular (Build.MANUFACTURER, ou o modelo se o app for antigo) -> desenho da bateria dela.</summary>
    public static EstiloBateria EstiloDe(string? marca, string? modelo)
    {
        string m = (marca ?? "").ToLowerInvariant(), mod = (modelo ?? "").ToLowerInvariant();
        if (m.Contains("samsung") || mod.StartsWith("sm-") || mod.StartsWith("galaxy")) return EstiloBateria.Samsung;
        if (m.Contains("motorola") || m.Contains("lenovo") || mod.StartsWith("moto") || mod.StartsWith("xt2")) return EstiloBateria.Motorola;
        if (m.Contains("xiaomi") || m.Contains("redmi") || m.Contains("poco") || mod.StartsWith("redmi") || mod.StartsWith("poco")) return EstiloBateria.Xiaomi;
        return EstiloBateria.Padrao;
    }

    /// <summary>Painel do Plasma escuro?</summary>
    public static bool BarraEscura() => Mirra.Linux.N.mq_escuro() != 0;

    /// <summary>
    /// Estilo Windows 11: contorno do glifo CellPhone (U+E8EA) da fonte Segoe Fluent Icons (a mesma dos ícones do sistema)
    /// e o nível da bateria enchendo o celular de baixo para cima. Cores = SystemFillColor do WinUI conforme o tema da barra:
    /// normal = TextFillColorPrimary, carregando = Success, abaixo de 15% = Critical (mesma ideia das baterias coloridas do
    /// Windows 11, build 26120.3000). O número fica na dica do ícone, como o Windows faz com a porcentagem.
    /// </summary>
    public static Bitmap Desenhar(int nivel, bool carregando, int tam, EstiloBateria estilo = EstiloBateria.Padrao, bool escuro = true)
    {
        nivel = Math.Clamp(nivel, 0, 100);
        var tinta = escuro ? Color.White : Color.FromArgb(0xE4, 0, 0, 0);
        var cor = carregando ? (escuro ? Color.FromArgb(0x6C, 0xCB, 0x5F) : Color.FromArgb(0x0F, 0x7B, 0x0F))
            : nivel < 15 ? (escuro ? Color.FromArgb(0xFF, 0x99, 0xA4) : Color.FromArgb(0xC4, 0x2B, 0x1C)) : tinta;
        int S = tam * 4;
        using var grande = new Bitmap(S, S, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(grande))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var fonte = new FontFamily("Segoe Fluent Icons");
            using var glifo = new GraphicsPath();
            glifo.AddString("", fonte, 0, S, PointF.Empty, StringFormat.GenericTypographic);
            var b = glifo.GetBounds();
            using (var m = new Matrix())
            {
                m.Translate(MathF.Round((S - b.Width) / 2 - b.X), MathF.Round((S - b.Height) / 2 - b.Y));
                glifo.Transform(m);
            }
            b = glifo.GetBounds();
            using (var pincel = new SolidBrush(cor)) g.FillPath(pincel, glifo);
            // miolo: traço do glifo = 1/16 do corpo; folga de mais 1/16 até o nível
            float t = S / 16f, x = b.X + 2 * t, y = b.Y + 2 * t, w = b.Width - 4 * t, h = b.Height - 4 * t;
            float alt = MathF.Max(nivel > 0 ? t : 0, h * nivel / 100f);
            using var nivelPath = Arredondado(x, y + h - alt, w, alt, t * .75f);
            using (var pincel = new SolidBrush(cor)) g.FillPath(pincel, nivelPath);
        }
        var saida = new Bitmap(tam, tam, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(saida))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(grande, new Rectangle(0, 0, tam, tam));
        }
        return saida;
    }

    static GraphicsPath Arredondado(float x, float y, float w, float h, float r)
    {
        var p = new GraphicsPath();
        float d = Math.Min(r * 2, Math.Min(w, h));
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    /// <summary>Teste fora da tela: grava uma folha com os estados nos tamanhos de bandeja, em fundo escuro.</summary>
    public static int Testar(string pasta)
    {
        Directory.CreateDirectory(pasta);
        (int n, bool c)[] estados = [(1, false), (14, false), (50, false), (72, true), (88, false), (100, false), (100, true)];
        int[] tams = [16, 20, 24, 32];
        var estilos = Enum.GetValues<EstiloBateria>();
        using var folha = new Bitmap(48 * (estados.Length + 1) * 2, 48 * tams.Length * estilos.Length);
        using (var g = Graphics.FromImage(folha))
        {
            int meia = 48 * (estados.Length + 1);
            using (var claro = new SolidBrush(Color.FromArgb(243, 243, 243))) g.FillRectangle(claro, meia, 0, meia, folha.Height);
            using (var escuroPincel = new SolidBrush(Color.FromArgb(32, 32, 32))) g.FillRectangle(escuroPincel, 0, 0, meia, folha.Height);
            for (int l = 0; l < tams.Length * estilos.Length; l++)
            {
                var estilo = estilos[l / tams.Length];
                int tamL = tams[l % tams.Length];
                using (var marca = Base.CriarIconeMarca(32))
                using (var m = marca.ToBitmap())
                    g.DrawImage(m, new Rectangle(8, 48 * l + 8, tamL, tamL));
                for (int lado = 0; lado < 2; lado++)
                    for (int i = 0; i < estados.Length; i++)
                    {
                        var icone = Bateria(estados[i].n, estados[i].c, tamL, estilo, lado == 0);
                        g.DrawIcon(icone, new Rectangle(lado * meia + 48 * (i + 1) + 8, 48 * l + 8, tamL, tamL));
                        Liberar(icone);
                    }
            }
        }
        folha.Save(Path.Combine(pasta, "icones.png"), ImageFormat.Png);
        using var zoom = new Bitmap(folha.Width * 4, folha.Height * 4);
        using (var g = Graphics.FromImage(zoom))
        {
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(folha, new Rectangle(0, 0, zoom.Width, zoom.Height));
        }
        zoom.Save(Path.Combine(pasta, "icones-zoom.png"), ImageFormat.Png);
        return 0;
    }
}
