#pragma warning disable CS0618
using System.Runtime.InteropServices;
using SkiaSharp;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

// System.Drawing (o que o Mirra usa) desenhado com Skia. Os pixels ficam sempre em BGRA pré-multiplicado.
namespace System.Drawing.Imaging
{
    public enum PixelFormat { Format24bppRgb, Format32bppArgb, Format32bppPArgb, Format32bppRgb }
    public enum ImageLockMode { ReadOnly, WriteOnly, ReadWrite }
    public sealed class ImageFormat(Guid g) { public Guid Guid => g; public static readonly ImageFormat Png = new(new("b96b3caf-0728-11d3-9d7b-0000f81ef32e")), Jpeg = new(new("b96b3cae-0728-11d3-9d7b-0000f81ef32e")); }
    public sealed class ImageCodecInfo { public Guid FormatID; public static ImageCodecInfo[] GetImageEncoders() => [new() { FormatID = ImageFormat.Png.Guid }, new() { FormatID = ImageFormat.Jpeg.Guid }]; }
    public sealed class Encoder { public static readonly Encoder Quality = new(); }
    public sealed class EncoderParameter(Encoder e, long v) { public long Valor => v; public Encoder Encoder => e; }
    public sealed class EncoderParameters(int n) : IDisposable { public EncoderParameter[] Param = new EncoderParameter[n]; public void Dispose() { } }
    public sealed class BitmapData { public IntPtr Scan0; public int Stride, Width, Height; internal PixelFormat F; internal ImageLockMode M; internal Rectangle R; }
    public sealed class ColorMatrix { internal readonly float[,] M = new float[5, 5]; public ColorMatrix() { for (int i = 0; i < 5; i++) M[i, i] = 1; } public float this[int l, int c] { get => M[l, c]; set => M[l, c] = value; } }
    public sealed class ImageAttributes : IDisposable { internal ColorMatrix? Cor; public void SetColorMatrix(ColorMatrix m) => Cor = m; public void SetWrapMode(WrapMode w) { } public void Dispose() { } }
}
namespace System.Drawing.Text { public enum TextRenderingHint { SystemDefault, AntiAliasGridFit, AntiAlias } }
namespace System.Drawing.Drawing2D
{
    public enum SmoothingMode { None, AntiAlias, HighQuality }
    public enum InterpolationMode { Default, NearestNeighbor, HighQualityBilinear, HighQualityBicubic }
    public enum PixelOffsetMode { Default, Half, HighQuality }
    public enum CompositingMode { SourceOver, SourceCopy }
    public enum CompositingQuality { Default, HighQuality }
    public enum WrapMode { Tile, TileFlipXY, Clamp }
    public sealed class Matrix : IDisposable { internal SKMatrix M = SKMatrix.Identity; public void Translate(float x, float y) => M = SKMatrix.Concat(M, SKMatrix.CreateTranslation(x, y)); public void Dispose() { } }
    public sealed class LinearGradientBrush(Rectangle r, Color a, Color b, float ang) : Brush
    {
        internal override SKPaint Tinta()
        {
            double g = ang * Math.PI / 180, dx = Math.Cos(g), dy = Math.Sin(g), t = (Math.Abs(r.Width * dx) + Math.Abs(r.Height * dy)) / 2; float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f;
            return new() { IsAntialias = true, Shader = SKShader.CreateLinearGradient(new(cx - (float)(dx * t), cy - (float)(dy * t)), new(cx + (float)(dx * t), cy + (float)(dy * t)), [Sk.C(a), Sk.C(b)], SKShaderTileMode.Clamp) };
        }
    }
    public sealed class GraphicsPath : IDisposable
    {
        internal readonly SKPath P = new() { FillType = SKPathFillType.EvenOdd };
        public void AddArc(float x, float y, float w, float h, float ini, float var) => P.ArcTo(new(x, y, x + w, y + h), ini, var, false);
        public void CloseFigure() => P.Close();
        public void AddPolygon(PointF[] p) => P.AddPoly([.. p.Select(q => new SKPoint(q.X, q.Y))], true);
        public void AddString(string s, FontFamily f, int estilo, float px, PointF o, StringFormat sf) { using var fo = new SKFont(Fontes.De(f.Name), px); using var c = fo.GetTextPath(s, new SKPoint(o.X, o.Y + Fontes.Sobe(f.Name) * px)); P.FillType = c.FillType; P.AddPath(c); }
        public RectangleF GetBounds() { var b = P.TightBounds; return new(b.Left, b.Top, b.Width, b.Height); }
        public void Transform(Matrix m) => P.Transform(m.M);
        public void Dispose() => P.Dispose();
    }
}
namespace System.Drawing
{
    static class Sk { internal static SKColor C(Color c) => new(c.R, c.G, c.B, c.A); internal static SKRect R(RectangleF r) => new(r.Left, r.Top, r.Right, r.Bottom); }
    public enum GraphicsUnit { Pixel, Point }
    [Flags] public enum FontStyle { Regular = 0, Bold = 1 }
    public enum StringAlignment { Near, Center, Far }
    public sealed class StringFormat : IDisposable { public StringAlignment Alignment, LineAlignment; public static StringFormat GenericTypographic => new(); public void Dispose() { } }
    public sealed class FontFamily(string n) : IDisposable { public string Name => n; public void Dispose() { } }

    /// <summary>Fontes do Windows pelo nome: usa a de verdade se estiver instalada, senão a de medidas iguais que vem com o Mirra.</summary>
    static class Fontes
    {
        static readonly Dictionary<string, SKTypeface> cache = []; static readonly object trava = new();
        internal static bool Icone(string n) => n.Contains("Icons") || n.Contains("MDL2");
        internal static float Sobe(string n) => Icone(n) ? 1f : 1.079f;    // ascendente da Segoe UI
        internal static float Altura(string n) => Icone(n) ? 1f : 1.33f;   // altura da linha da Segoe UI
        internal static SKTypeface De(string n, bool negrito = false)
        {
            string k = n + (negrito ? "|b" : "");
            lock (trava)
            {
                if (cache.TryGetValue(k, out var t)) return t;
                string arq = Icone(n) ? "icones.ttf" : negrito && !n.Contains("Semibold") ? "selawkb.ttf" : n.Contains("Semibold") ? "selawksb.ttf" : n.Contains("Light") ? "selawkl.ttf" : "selawk.ttf";
                foreach (var nome in Icone(n) ? new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" } : [n, "Segoe UI Variable", "Segoe UI"])
                {   // o Skia devolve outra fonte quando não acha: só vale se o nome bater
                    var peso = n.Contains("Semibold") ? SKFontStyleWeight.SemiBold : n.Contains("Light") ? SKFontStyleWeight.Light : negrito ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal;
                    var s = SKFontManager.Default.MatchFamily(nome, new SKFontStyle(peso, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright));
                    if (s != null && s.FamilyName.Equals(nome, StringComparison.OrdinalIgnoreCase)) return cache[k] = s;
                }
                return cache[k] = SKTypeface.FromFile(IO.Path.Combine(Mirra.Base.Ui, "fontes", arq)) ?? SKTypeface.Default;
            }
        }
    }
    public sealed class Font(string nome, float px, FontStyle e, GraphicsUnit u) : IDisposable
    {
        internal readonly SKFont F = new(Fontes.De(nome, (e & FontStyle.Bold) != 0), px) { Subpixel = true, Edging = SKFontEdging.Antialias, Hinting = SKFontHinting.Slight };
        public string Name => nome; public GraphicsUnit Unit => u; public float Size => px; public float GetHeight() => px * Fontes.Altura(nome); internal float Base => px * Fontes.Sobe(nome);
        public void Dispose() => F.Dispose();
    }
    public abstract class Brush : IDisposable { internal abstract SKPaint Tinta(); public virtual void Dispose() { } }
    public sealed class SolidBrush(Color c) : Brush { internal override SKPaint Tinta() => new() { Color = Sk.C(c), IsAntialias = true }; }
    public static class Brushes { public static readonly Brush White = new SolidBrush(Color.White); }
    public sealed class TextureBrush : Brush
    {
        readonly SKBitmap b; SKMatrix m = SKMatrix.Identity;
        public TextureBrush(Image i, Rectangle r) { b = new SKBitmap(r.Width, r.Height, SKColorType.Bgra8888, SKAlphaType.Premul); using var c = new SKCanvas(b); c.DrawBitmap(i.B, -r.X, -r.Y); }
        public void ScaleTransform(float x, float y) => m = SKMatrix.Concat(m, SKMatrix.CreateScale(x, y));
        internal override SKPaint Tinta() { using var i = SKImage.FromBitmap(b); return new() { IsAntialias = true, Shader = i.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), m) }; }
        public override void Dispose() => b.Dispose();
    }
    public sealed class Pen(Color c, float e) : IDisposable { internal SKPaint Tinta() => new() { Color = Sk.C(c), StrokeWidth = e, IsStroke = true, IsAntialias = true }; public void Dispose() { } }

    public abstract class Image : IDisposable
    {
        internal SKBitmap B = null!;
        public int Width => B.Width; public int Height => B.Height; public Size Size => new(B.Width, B.Height);
        internal static SKBitmap Ler(Stream s)
        {
            using var m = new MemoryStream(); s.CopyTo(m); using var d = SKData.CreateCopy(m.GetBuffer().AsSpan(0, (int)m.Length)); using var c = SKCodec.Create(d) ?? throw new ArgumentException("imagem inválida");
            var b = new SKBitmap(c.Info.Width, c.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul); if (c.GetPixels(b.Info, b.GetPixels()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) throw new ArgumentException("imagem inválida"); return b;
        }
        public static Image FromStream(Stream s) => new Bitmap(s);
        public static Image FromFile(string f) => new Bitmap(f);
        public void Save(Stream s, ImageFormat f) { using var d = B.Encode(f.Guid == ImageFormat.Jpeg.Guid ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png, 90); d.SaveTo(s); }
        public void Save(Stream s, ImageCodecInfo c, EncoderParameters p) { using var d = B.Encode(c.FormatID == ImageFormat.Jpeg.Guid ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png, (int)p.Param[0].Valor); d.SaveTo(s); }
        public void Save(string f, ImageFormat t) { using var s = File.Create(f); Save(s, t); }
        public void Save(string f, ImageCodecInfo c, EncoderParameters p) { using var s = File.Create(f); Save(s, c, p); }
        public virtual void Dispose() => B.Dispose();
    }
    public sealed unsafe class Bitmap : Image
    {
        bool opaco;
        public Bitmap(int w, int h, PixelFormat f = PixelFormat.Format32bppArgb) { B = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul); opaco = f is PixelFormat.Format24bppRgb or PixelFormat.Format32bppRgb; B.Erase(opaco ? SKColors.Black : SKColors.Transparent); }
        internal Bitmap(SKBitmap b) => B = b;
        public Bitmap(Stream s) => B = Ler(s);
        public Bitmap(string f) { using var s = File.OpenRead(f); B = Ler(s); }
        public Bitmap(Image i) => B = i.B.Copy();
        public Bitmap Clone(Rectangle r, PixelFormat f) { var n = new Bitmap(r.Width, r.Height, f); using var c = new SKCanvas(n.B); c.DrawBitmap(B, -r.X, -r.Y); return n; }
        static int Bytes(PixelFormat f) => f == PixelFormat.Format24bppRgb ? 3 : 4;
        static SKImageInfo Info(int w, int h, PixelFormat f) => new(w, h, SKColorType.Bgra8888, f == PixelFormat.Format32bppArgb ? SKAlphaType.Unpremul : SKAlphaType.Premul);
        public BitmapData LockBits(Rectangle r, ImageLockMode m, PixelFormat f)
        {
            var d = new BitmapData { Width = r.Width, Height = r.Height, F = f, M = m, R = r };
            if (f is PixelFormat.Format32bppPArgb or PixelFormat.Format32bppRgb) { d.Stride = B.RowBytes; d.Scan0 = B.GetPixels() + r.Y * B.RowBytes + r.X * 4; return d; } // direto
            d.Stride = (r.Width * Bytes(f) + 3) & ~3; d.Scan0 = (IntPtr)NativeMemory.AllocZeroed((nuint)(d.Stride * r.Height));
            if (m == ImageLockMode.WriteOnly) return d;
            if (f == PixelFormat.Format32bppArgb) { using var p = B.PeekPixels(); p.ReadPixels(Info(r.Width, r.Height, f), d.Scan0, d.Stride, r.X, r.Y); }
            else for (int y = 0; y < r.Height; y++) { byte* o = (byte*)d.Scan0 + y * d.Stride, s = (byte*)B.GetPixels() + (y + r.Y) * B.RowBytes + r.X * 4; for (int x = 0; x < r.Width; x++) { o[x * 3] = s[x * 4]; o[x * 3 + 1] = s[x * 4 + 1]; o[x * 3 + 2] = s[x * 4 + 2]; } }
            return d;
        }
        public void UnlockBits(BitmapData d)
        {
            if (d.F == PixelFormat.Format32bppRgb) { if (d.M != ImageLockMode.ReadOnly) for (int y = 0; y < d.Height; y++) { byte* o = (byte*)d.Scan0 + y * d.Stride; for (int x = 0; x < d.Width; x++) o[x * 4 + 3] = 255; } B.NotifyPixelsChanged(); return; }
            if (d.F == PixelFormat.Format32bppPArgb) { B.NotifyPixelsChanged(); return; }
            if (d.M != ImageLockMode.ReadOnly)
            {
                if (d.F == PixelFormat.Format32bppArgb) { using var p = new SKPixmap(Info(d.Width, d.Height, d.F), d.Scan0, d.Stride); p.ReadPixels(new SKImageInfo(d.Width, d.Height, SKColorType.Bgra8888, SKAlphaType.Premul), B.GetPixels() + d.R.Y * B.RowBytes + d.R.X * 4, B.RowBytes, 0, 0); }
                else for (int y = 0; y < d.Height; y++) { byte* s = (byte*)d.Scan0 + y * d.Stride, o = (byte*)B.GetPixels() + (y + d.R.Y) * B.RowBytes + d.R.X * 4; for (int x = 0; x < d.Width; x++) { o[x * 4] = s[x * 3]; o[x * 4 + 1] = s[x * 3 + 1]; o[x * 4 + 2] = s[x * 3 + 2]; o[x * 4 + 3] = 255; } }
                B.NotifyPixelsChanged();
            }
            NativeMemory.Free((void*)d.Scan0);
        }
        public IntPtr GetHicon() => Icon.Guardar(B.Copy());
    }
    public sealed class Icon : IDisposable
    {
        static readonly Dictionary<IntPtr, SKBitmap> vivos = []; static long prox = 1;
        internal static IntPtr Guardar(SKBitmap b) { lock (vivos) { vivos[(IntPtr)prox] = b; return (IntPtr)prox++; } }
        internal static void Soltar(IntPtr h) { lock (vivos) vivos.Remove(h); } // o coletor leva os pixels: outro desenho ainda pode estar usando
        readonly SKBitmap b; byte[]? png; public IntPtr Handle { get; }
        Icon(SKBitmap b, IntPtr h) { this.b = b; Handle = h; }
        public static Icon FromHandle(IntPtr h) { lock (vivos) return new(vivos[h], h); }
        /// <summary>.ico: a imagem do tamanho pedido ou a maior.</summary>
        public Icon(string f, int w = 256, int h = 256)
        {
            var d = File.ReadAllBytes(f); int n = BitConverter.ToUInt16(d, 4), bi = -1, bt = 0;
            for (int i = 0; i < n; i++) { int t = d[6 + i * 16] == 0 ? 256 : d[6 + i * 16]; if (bi < 0 || (t > bt && t <= w) || (bt > w && t < bt)) { bi = i; bt = t; } }
            int tam = BitConverter.ToInt32(d, 6 + bi * 16 + 8), pos = BitConverter.ToInt32(d, 6 + bi * 16 + 12);
            try { b = Image.Ler(new MemoryStream(d, pos, tam)); } catch { b = Image.Ler(new MemoryStream(d)); }
        }
        public int Width => b.Width; public int Height => b.Height;
        public Bitmap ToBitmap() => new(b.Copy());
        internal SKBitmap Pixels => b;
        internal byte[] Png() { if (png != null) return png; using var d = b.Encode(SKEncodedImageFormat.Png, 100); return png = d.ToArray(); }
        public void Dispose() { }
    }
    public sealed class Graphics : IDisposable
    {
        readonly SKCanvas c; Graphics(SKCanvas c) => this.c = c;
        public static Graphics FromImage(Image i) => new(new SKCanvas(i.B));
        public SmoothingMode SmoothingMode { get; set; } public InterpolationMode InterpolationMode { get; set; } public PixelOffsetMode PixelOffsetMode { get; set; } public CompositingMode CompositingMode { get; set; } public CompositingQuality CompositingQuality { get; set; } public Text.TextRenderingHint TextRenderingHint { get; set; }
        SKPaint Usa(SKPaint p) { p.IsAntialias = SmoothingMode != SmoothingMode.None; if (CompositingMode == CompositingMode.SourceCopy) p.BlendMode = SKBlendMode.Src; return p; }
        SKSamplingOptions Amostra(float esc) => InterpolationMode == InterpolationMode.NearestNeighbor ? new(SKFilterMode.Nearest) : esc < 1 ? new(SKFilterMode.Linear, SKMipmapMode.Linear) : InterpolationMode == InterpolationMode.HighQualityBicubic ? new(SKCubicResampler.Mitchell) : new(SKFilterMode.Linear);
        public void Clear(Color x) => c.Clear(Sk.C(x));
        public void FillRectangle(Brush b, float x, float y, float w, float h) { using var p = Usa(b.Tinta()); c.DrawRect(x, y, w, h, p); }
        public void FillEllipse(Brush b, float x, float y, float w, float h) { using var p = Usa(b.Tinta()); c.DrawOval(new SKRect(x, y, x + w, y + h), p); }
        public void DrawEllipse(Pen b, float x, float y, float w, float h) { using var p = Usa(b.Tinta()); c.DrawOval(new SKRect(x, y, x + w, y + h), p); }
        public void FillPath(Brush b, GraphicsPath g) { using var p = Usa(b.Tinta()); c.DrawPath(g.P, p); }
        void Img(SKBitmap b, SKRect o, SKRect d, ImageAttributes? ia = null)
        {
            using var p = new SKPaint { IsAntialias = false }; if (CompositingMode == CompositingMode.SourceCopy) p.BlendMode = SKBlendMode.Src;
            if (ia?.Cor is { } m) { var f = new float[20]; for (int s = 0; s < 4; s++) { for (int e = 0; e < 4; e++) f[s * 5 + e] = m[e, s]; f[s * 5 + 4] = m[4, s]; } p.ColorFilter = SKColorFilter.CreateColorMatrix(f); }
            using var i = SKImage.FromBitmap(b); c.DrawImage(i, o, d, Amostra(Math.Min(d.Width / o.Width, d.Height / o.Height)), p);
        }
        public void DrawImage(Image i, Rectangle d) => Img(i.B, new(0, 0, i.Width, i.Height), Sk.R(d));
        public void DrawImage(Image i, float x, float y, float w, float h) => Img(i.B, new(0, 0, i.Width, i.Height), new(x, y, x + w, y + h));
        public void DrawImage(Image i, Rectangle d, Rectangle o, GraphicsUnit u) => Img(i.B, Sk.R(o), Sk.R(d));
        public void DrawImage(Image i, Rectangle d, int x, int y, int w, int h, GraphicsUnit u, ImageAttributes ia) => Img(i.B, new(x, y, x + w, y + h), Sk.R(d), ia);
        public void DrawIcon(Icon i, Rectangle d) => Img(i.Pixels, new(0, 0, i.Width, i.Height), Sk.R(d));
        public SizeF MeasureString(string s, Font f, int larg, StringFormat sf) => new(f.F.MeasureText(s), f.GetHeight());
        public void DrawString(string s, Font f, Brush b, float x, float y, StringFormat sf) { using var p = b.Tinta(); p.IsAntialias = true; c.DrawText(s, x, y + f.Base, f.F, p); }
        public void DrawString(string s, Font f, Brush b, RectangleF r, StringFormat sf)
        { float w = f.F.MeasureText(s), h = f.GetHeight(); DrawString(s, f, b, sf.Alignment == StringAlignment.Center ? r.X + (r.Width - w) / 2 : r.X, sf.LineAlignment == StringAlignment.Center ? r.Y + (r.Height - h) / 2 : r.Y, sf); }
        public void Dispose() { c.Flush(); c.Dispose(); }
    }
}
