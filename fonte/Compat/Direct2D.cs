using System.Numerics;
using SkiaSharp;
using Vortice.Mathematics;

// Direct2D (o que os controles da câmera e a cortina usam) desenhado com Skia na mesma placa do vídeo.
namespace Vortice.Mathematics
{
    public record struct Color4(float R, float G, float B, float A = 1) { internal readonly SKColorF Sk => new(R, G, B, A); }
    public record struct Rect(float X, float Y, float Width, float Height) { internal readonly SKRect Sk => new(X, Y, X + Width, Y + Height); public static implicit operator Rect(RectangleF r) => new(r.X, r.Y, r.Width, r.Height); }
    public record struct SizeI(int Width, int Height);
}
namespace Vortice.DXGI { public enum Format { B8G8R8A8_UNorm } }
namespace Vortice.DCommon { public enum AlphaMode { Ignore, Premultiplied } public record struct PixelFormat(DXGI.Format F, AlphaMode A); }
namespace Vortice.Direct2D1
{
    public enum AntialiasMode { PerPrimitive, Aliased } public enum ExtendMode { Clamp } public enum BitmapInterpolationMode { NearestNeighbor, Linear } public enum InterpolationMode { NearestNeighbor, Linear } public enum CompositeMode { SourceCopy }
    public enum FigureBegin { Filled } public enum FigureEnd { Closed } public enum SweepDirection { Clockwise, CounterClockwise } public enum ArcSize { Small, Large }
    public enum PropertyType { Matrix5x4, Bool } public enum ColorMatrixProperties { ColorMatrix, AlphaMode, ClampOutput } public static class EffectGuids { public static readonly Guid ColorMatrix = new("921f03d6-641c-47df-852d-b4bb6153ae11"); }
    public record struct RoundedRectangle(RectangleF Rect, float RadiusX, float RadiusY); public record struct Ellipse(Vector2 Point, float RadiusX, float RadiusY);
    public record struct BitmapProperties(DCommon.PixelFormat F); public struct BitmapBrushProperties { public ExtendMode ExtendModeX, ExtendModeY; public BitmapInterpolationMode InterpolationMode; }
    public struct LinearGradientBrushProperties { public Vector2 StartPoint, EndPoint; } public struct GradientStop { public float Position; public Color4 Color; public GradientStop(float p, Color4 c) { Position = p; Color = c; } }
    public struct ArcSegment { public Vector2 Point; public SizeF Size; public SweepDirection SweepDirection; public ArcSize ArcSize; }
    public struct LayerParameters { public Rect ContentBounds; public ID2D1Brush OpacityBrush; public float Opacity; public Matrix3x2 MaskTransform; public AntialiasMode MaskAntialiasMode; }
    public abstract class D2DObjeto : IDisposable { public virtual void Dispose() { } }
    public abstract class ID2D1Brush : D2DObjeto { public float Opacity = 1; public Matrix3x2 Transform = Matrix3x2.Identity; internal abstract void Por(SKPaint p); }
    public sealed class ID2D1SolidColorBrush : ID2D1Brush { public Color4 Color; internal override void Por(SKPaint p) => p.ColorF = new(Color.R, Color.G, Color.B, Color.A * Opacity); }
    public sealed class ID2D1GradientStopCollection : D2DObjeto { internal GradientStop[] S = []; }
    public sealed class ID2D1LinearGradientBrush : ID2D1Brush
    {
        internal GradientStop[] S = []; public Vector2 StartPoint, EndPoint;
        internal override void Por(SKPaint p)
        {   // o Direct2D mistura as cores sem pré-multiplicar, como o Skia faz por padrão
            p.ColorF = new(0, 0, 0, Opacity); using var cs = SKColorSpace.CreateSrgb();
            p.Shader = SKShader.CreateLinearGradient(new(StartPoint.X, StartPoint.Y), new(EndPoint.X, EndPoint.Y), [.. S.Select(s => s.Color.Sk)], cs, [.. S.Select(s => s.Position)], SKShaderTileMode.Clamp, D2D.M(Transform));
        }
    }
    public sealed class ID2D1Bitmap : D2DObjeto { internal SKImage? I; internal SizeI T; public SizeI PixelSize => T; public void CopyFromMemory(IntPtr d, uint passo) { I?.Dispose(); I = SKImage.FromPixelCopy(new SKImageInfo(T.Width, T.Height, SKColorType.Bgra8888, SKAlphaType.Premul), d, (int)passo); } public void CopyFromRenderTarget(ID2D1RenderTarget a) { I?.Dispose(); I = a.S.Snapshot(); } public override void Dispose() { I?.Dispose(); I = null; } }
    public sealed class ID2D1BitmapBrush : ID2D1Brush { internal ID2D1Bitmap B = null!; internal override void Por(SKPaint p) { p.ColorF = new(0, 0, 0, Opacity); p.Shader = B.I!.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), D2D.M(Transform)); } }
    public sealed class ID2D1Layer : D2DObjeto { }
    public sealed class ID2D1GeometrySink : D2DObjeto
    {
        internal SKPath P = null!;
        public void BeginFigure(Vector2 p, FigureBegin b) => P.MoveTo(p.X, p.Y); public void AddLine(Vector2 p) => P.LineTo(p.X, p.Y);
        public void AddArc(ArcSegment a) => P.ArcTo(new SKPoint(a.Size.Width, a.Size.Height), 0, a.ArcSize == ArcSize.Large ? SKPathArcSize.Large : SKPathArcSize.Small, a.SweepDirection == SweepDirection.Clockwise ? SKPathDirection.Clockwise : SKPathDirection.CounterClockwise, new SKPoint(a.Point.X, a.Point.Y));
        public void EndFigure(FigureEnd e) => P.Close(); public void Close() { }
    }
    public sealed class ID2D1PathGeometry : D2DObjeto { internal readonly SKPath P = new() { FillType = SKPathFillType.EvenOdd }; public ID2D1GeometrySink Open() => new() { P = P }; public override void Dispose() => P.Dispose(); }
    public sealed class ID2D1Factory : D2DObjeto { public ID2D1PathGeometry CreatePathGeometry() => new(); }
    static class D2D { internal static SKMatrix M(Matrix3x2 m) => new(m.M11, m.M21, m.M31, m.M12, m.M22, m.M32, 0, 0, 1); }

    public class ID2D1RenderTarget(SKSurface s) : D2DObjeto
    {
        internal readonly SKSurface S = s; readonly SKCanvas c = s.Canvas; Matrix3x2 t = Matrix3x2.Identity; readonly Stack<(ID2D1Brush? M, float Op, bool Camada)> pilha = new();
        public AntialiasMode AntialiasMode; public SKMatrix Origem = SKMatrix.Identity;
        public Matrix3x2 Transform { get => t; set { t = value; c.SetMatrix(SKMatrix.Concat(Origem, D2D.M(t))); } }
        SKPaint P(ID2D1Brush b, float e = 0) { var p = new SKPaint { IsAntialias = true }; b.Por(p); if (e > 0) { p.IsStroke = true; p.StrokeWidth = e; p.StrokeMiter = 10; } return p; }
        public void BeginDraw() { Transform = Matrix3x2.Identity; } public SharpGen.Runtime.Result EndDraw() => default;
        public void Clear(Color4 x) => c.Clear(x.Sk);
        public void FillRectangle(Rect r, ID2D1Brush b) { using var p = P(b); c.DrawRect(r.Sk, p); }
        public void DrawRectangle(Rect r, ID2D1Brush b, float e = 1) { using var p = P(b, e); c.DrawRect(r.Sk, p); }
        static SKRoundRect RR(RoundedRectangle r) => new(new SKRect(r.Rect.Left, r.Rect.Top, r.Rect.Right, r.Rect.Bottom), r.RadiusX, r.RadiusY);
        public void FillRoundedRectangle(RoundedRectangle r, ID2D1Brush b) { using var p = P(b); using var q = RR(r); c.DrawRoundRect(q, p); }
        public void DrawRoundedRectangle(RoundedRectangle r, ID2D1Brush b, float e = 1) { using var p = P(b, e); using var q = RR(r); c.DrawRoundRect(q, p); }
        public void FillEllipse(Ellipse e, ID2D1Brush b) { using var p = P(b); c.DrawOval(e.Point.X, e.Point.Y, e.RadiusX, e.RadiusY, p); }
        public void DrawEllipse(Ellipse e, ID2D1Brush b, float g = 1) { using var p = P(b, g); c.DrawOval(e.Point.X, e.Point.Y, e.RadiusX, e.RadiusY, p); }
        public void DrawLine(Vector2 a, Vector2 f, ID2D1Brush b, float g = 1) { using var p = P(b, g); c.DrawLine(a.X, a.Y, f.X, f.Y, p); }
        public void FillGeometry(ID2D1PathGeometry g, ID2D1Brush b) { using var p = P(b); c.DrawPath(g.P, p); }
        public void DrawBitmap(ID2D1Bitmap m, Rect d, float op, BitmapInterpolationMode i, Rect? o)
        { if (m.I == null) return; using var p = new SKPaint { IsAntialias = true, ColorF = new(0, 0, 0, op) }; var q = o?.Sk ?? new SKRect(0, 0, m.I.Width, m.I.Height); c.DrawImage(m.I, q, d.Sk, i == BitmapInterpolationMode.NearestNeighbor ? new(SKFilterMode.Nearest) : d.Width < q.Width ? new(SKFilterMode.Linear, SKMipmapMode.Linear) : new(SKFilterMode.Linear), p); }
        public ID2D1SolidColorBrush CreateSolidColorBrush(Color4 x) => new() { Color = x };
        public ID2D1GradientStopCollection CreateGradientStopCollection(GradientStop[] s) => new() { S = s };
        public ID2D1LinearGradientBrush CreateLinearGradientBrush(LinearGradientBrushProperties p, ID2D1GradientStopCollection s) => new() { S = s.S, StartPoint = p.StartPoint, EndPoint = p.EndPoint };
        public ID2D1BitmapBrush CreateBitmapBrush(ID2D1Bitmap b, BitmapBrushProperties p) => new() { B = b };
        public ID2D1Bitmap CreateBitmap(SizeI t, BitmapProperties p) => new() { T = t };
        public ID2D1Bitmap CreateBitmap(SizeI t, IntPtr d, uint passo, BitmapProperties p) => new() { T = t, I = SKImage.FromPixelCopy(new SKImageInfo(t.Width, t.Height, SKColorType.Bgra8888, p.F.A == DCommon.AlphaMode.Ignore ? SKAlphaType.Opaque : SKAlphaType.Premul), d, (int)passo) };
        public void PushAxisAlignedClip(Rect r, AntialiasMode a) { c.Save(); c.ClipRect(r.Sk, SKClipOperation.Intersect, true); }
        public void PopAxisAlignedClip() { c.Restore(); Transform = t; }
        public ID2D1Layer CreateLayer(SizeF? s) => new();
        public void PushLayer(LayerParameters p, ID2D1Layer l) { c.Save(); c.ClipRect(p.ContentBounds.Sk, SKClipOperation.Intersect, true); using var q = new SKPaint { ColorF = new(0, 0, 0, p.Opacity) }; c.SaveLayer(p.ContentBounds.Sk, q); pilha.Push((p.OpacityBrush, p.Opacity, true)); }
        public void PopLayer() { var (m, _, _) = pilha.Pop(); if (m != null) { using var p = P(m); p.BlendMode = SKBlendMode.DstIn; c.DrawPaint(p); } c.Restore(); c.Restore(); Transform = t; }
        public T? QueryInterfaceOrNull<T>() where T : class => new ID2D1DeviceContext(this) as T;
        public void Flush() => c.Flush();
        internal SKCanvas Tela => c;
    }
    public sealed class ID2D1Image : D2DObjeto { internal ID2D1Effect E = null!; }
    public sealed class ID2D1DeviceContext(ID2D1RenderTarget a) : D2DObjeto
    {
        public IntPtr CreateEffect(Guid g) => 1;
        public void DrawImage(ID2D1Image i, Vector2? d, Rect? o, InterpolationMode m, CompositeMode k) { if (i.E.B?.I == null) return; using var f = SKColorFilter.CreateColorMatrix(i.E.M); using var p = new SKPaint { ColorFilter = f, BlendMode = SKBlendMode.Src }; a.Tela.DrawImage(i.E.B.I, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest), p); }
    }
    public sealed unsafe class ID2D1Effect(IntPtr _) : D2DObjeto
    {
        internal ID2D1Bitmap? B; internal readonly float[] M = new float[20];
        public void SetInput(uint i, ID2D1Bitmap b, bool x) => B = b;
        public void SetValue(uint q, PropertyType t, void* v, uint n) { if (t != PropertyType.Matrix5x4) return; var m = (float*)v; for (int s = 0; s < 4; s++) { for (int e = 0; e < 4; e++) M[s * 5 + e] = m[e * 4 + s]; M[s * 5 + 4] = m[16 + s]; } }
        public ID2D1Image Output => new() { E = this };
    }
}
namespace SharpGen.Runtime { public struct Result { public bool Failure => false; } }
