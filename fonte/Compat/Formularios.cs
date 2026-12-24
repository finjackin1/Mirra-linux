#pragma warning disable CS0108, CS0114
using System.ComponentModel;
using System.Runtime.InteropServices;
using Mirra;
using Mirra.Linux;

// As mesmas classes do Windows Forms que o Mirra usa, feitas sobre as janelas do Qt. Só o que ele usa.
namespace Microsoft.Win32
{
    public delegate void UserPreferenceChangedEventHandler(object s, EventArgs e);
    public static class SystemEvents
    {
        public static event UserPreferenceChangedEventHandler? UserPreferenceChanged;
        internal static void Mudou() => UserPreferenceChanged?.Invoke(null!, EventArgs.Empty);
    }
}

namespace System.Windows.Forms
{
    [Flags] public enum MouseButtons { None = 0, Left = 0x100000, Right = 0x200000, Middle = 0x400000, XButton1 = 0x800000, XButton2 = 0x1000000 }
    [Flags] public enum Keys { None = 0, Shift = 0x10000, Control = 0x20000, Alt = 0x40000 }
    public enum DockStyle { None, Fill }
    public enum FormBorderStyle { None, FixedSingle, Sizable }
    public enum FormStartPosition { Manual, CenterScreen }
    public enum FormWindowState { Normal, Minimized, Maximized }
    public enum AutoScaleMode { None, Font, Dpi }
    public enum CloseReason { None, UserClosing, ApplicationExitCall }
    public enum DialogResult { None, OK, Cancel }
    public enum ToolTipIcon { None, Info, Warning, Error }
    [Flags] public enum ControlStyles { UserPaint = 2, Opaque = 4, AllPaintingInWmPaint = 0x2000 }

    public class MouseEventArgs(MouseButtons b, int cliques, int x, int y, int delta) : EventArgs
    { public MouseButtons Button => b; public int Clicks => cliques; public int X => x; public int Y => y; public int Delta => delta; public Point Location => new(x, y); }
    public delegate void MouseEventHandler(object? s, MouseEventArgs e);
    public class PaintEventArgs : EventArgs { }
    public class FormClosingEventArgs(CloseReason r) : CancelEventArgs { public CloseReason CloseReason => r; }
    public class FormClosedEventArgs(CloseReason r) : EventArgs { public CloseReason CloseReason => r; }
    public delegate void FormClosingEventHandler(object? s, FormClosingEventArgs e);
    public delegate void FormClosedEventHandler(object? s, FormClosedEventArgs e);
    public class DpiChangedEventArgs(int velho, int novo) : CancelEventArgs { public int DeviceDpiOld => velho; public int DeviceDpiNew => novo; }
    public delegate void DpiChangedEventHandler(object? s, DpiChangedEventArgs e);
    public struct Message { public IntPtr HWnd, WParam, LParam, Result; public int Msg; }
    public interface IMessageFilter { bool PreFilterMessage(ref Message m); }
    public class CreateParams { public int ExStyle; public IntPtr Parent; public string? Caption; }

    public sealed class Timer : IDisposable
    {
        static int prox = 1; static readonly Dictionary<int, Timer> vivos = []; static readonly N.Tique tique = Bateu;
        int id; int ms = 100; public event EventHandler? Tick; public bool Enabled => id != 0;
        public int Interval { get => ms; set { if (ms == value) return; ms = value; if (id != 0) N.mq_relogio(id, ms, tique); } }
        public void Start() { if (id != 0) return; id = prox++; vivos[id] = this; N.mq_relogio(id, ms, tique); }
        public void Stop() { if (id == 0) return; N.mq_relogio(id, -1, tique); vivos.Remove(id); id = 0; }
        public void Dispose() => Stop();
        static void Bateu(int i) { try { if (vivos.TryGetValue(i, out var t)) t.Tick?.Invoke(t, EventArgs.Empty); } catch (Exception e) { Application.Erro(e); } }
    }

    public static class Application
    {
        internal static readonly List<IMessageFilter> Filtros = [];
        public static event Threading.ThreadExceptionEventHandler? ThreadException;
        internal static void Erro(Exception e) { if (ThreadException != null) ThreadException(null!, new(e)); else Base.Log("erro: " + e); }
        public static void AddMessageFilter(IMessageFilter f) => Filtros.Add(f);
        public static void RemoveMessageFilter(IMessageFilter f) => Filtros.Remove(f);
        public static void EnableVisualStyles() => Ui.Iniciar();
        public static void Run(Form f)
        {
            Ui.Iniciar();
            f.FormClosed += (_, _) => { Ui.Acabou = true; N.mq_sair(); };
            Ui.Post(f.Show);
            N.mq_rodar();
        }
        public static void Run() { Ui.Iniciar(); N.mq_rodar(); }
        public static void ExitThread() { Ui.Acabou = true; N.mq_sair(); }
    }

    public sealed class Screen
    {
        static List<Screen> todas = []; static readonly Dictionary<string, RectangleF> uteis = [];
        /// <summary>Folga entre monitores no espaço em pixels: cada monitor tem a sua escala e eles não podem se sobrepor.</summary>
        const int K = 4;
        public RectangleF Logica; public double Escala = 1; public string DeviceName = ""; public bool Primary;
        public Rectangle Bounds, WorkingArea;
        internal static unsafe void Reler()
        {
            var o = stackalloc double[16 * 6]; int n = N.mq_telas(o, 16); var l = new List<Screen>(); var nome = stackalloc byte[128];
            for (int i = 0; i < n; i++)
            {
                var p = o + i * 6; N.mq_tela_nome(i, nome, 128);
                var s = new Screen { Logica = new((float)p[0], (float)p[1], (float)p[2], (float)p[3]), Escala = p[4], Primary = p[5] != 0, DeviceName = Marshal.PtrToStringUTF8((IntPtr)nome) ?? "" };
                s.Bounds = s.Fisico(s.Logica); s.WorkingArea = uteis.TryGetValue(s.DeviceName, out var u) && s.Logica.IntersectsWith(u) ? s.Fisico(u) : s.Bounds; l.Add(s);
            }
            if (l.Count == 0) l.Add(new Screen { Logica = new(0, 0, 1920, 1080), Bounds = new(0, 0, 1920, 1080), WorkingArea = new(0, 0, 1920, 1080), Primary = true });
            todas = l;
        }
        internal static void AreaUtil(string tela, double x, double y, double w, double h) { uteis[tela] = new((float)Math.Round(x), (float)Math.Round(y), (float)Math.Round(w), (float)Math.Round(h)); Reler(); }
        Rectangle Fisico(RectangleF r) => new((int)Math.Round(Logica.X * K + (r.X - Logica.X) * Escala), (int)Math.Round(Logica.Y * K + (r.Y - Logica.Y) * Escala), (int)Math.Round(r.Width * Escala), (int)Math.Round(r.Height * Escala));
        public static Screen[] AllScreens { get { if (todas.Count == 0) Reler(); return [.. todas]; } }
        public static Screen PrimaryScreen => AllScreens.FirstOrDefault(s => s.Primary) ?? AllScreens[0];
        static double Dist(Rectangle r, Point p) { double dx = Math.Max(Math.Max(r.Left - p.X, p.X - r.Right + 1), 0), dy = Math.Max(Math.Max(r.Top - p.Y, p.Y - r.Bottom + 1), 0); return dx * dx + dy * dy; }
        public static Screen FromPoint(Point p) => p.X < -30000 ? PrimaryScreen : AllScreens.MinBy(s => Dist(s.Bounds, p))!;
        public static Screen FromRectangle(Rectangle r) => FromPoint(new(r.X + r.Width / 2, r.Y + r.Height / 2));
        public static Screen FromHandle(IntPtr h) => Ui.Janelas.TryGetValue((int)h, out var f) ? FromRectangle(f.Bounds) : PrimaryScreen;
        public override bool Equals(object? o) => o is Screen s && s.DeviceName == DeviceName && s.Bounds == Bounds;
        public override int GetHashCode() => DeviceName.GetHashCode();
        internal (double X, double Y) ParaLogico(double x, double y) => (Logica.X + (x - Bounds.X) / Escala, Logica.Y + (y - Bounds.Y) / Escala);
        internal static Screen DaLogica(double x, double y) => AllScreens.FirstOrDefault(s => s.Logica.Contains((float)x, (float)y)) ?? AllScreens.MinBy(s => Math.Abs(s.Logica.X + s.Logica.Width / 2 - x) + Math.Abs(s.Logica.Y + s.Logica.Height / 2 - y))!;
        internal static Point ParaFisico(double x, double y) { var s = DaLogica(x, y); return new((int)Math.Round(s.Bounds.X + (x - s.Logica.X) * s.Escala), (int)Math.Round(s.Bounds.Y + (y - s.Logica.Y) * s.Escala)); }
    }

    public sealed class Cursor
    {
        internal int Forma; internal Cursor(int f) => Forma = f;
        public Cursor(IntPtr _) => Forma = 7; // o único cursor próprio do Mirra é o invisível
        static Point pos; static bool tem;
        public static Point Position { get => tem ? pos : new(Screen.PrimaryScreen.Bounds.X + Screen.PrimaryScreen.Bounds.Width / 2, Screen.PrimaryScreen.Bounds.Y + Screen.PrimaryScreen.Bounds.Height / 2); }
        internal static void Marcar(Point p) { pos = p; tem = true; }
    }
    public static class Cursors { public static readonly Cursor Default = new(0), Hand = new(1), SizeAll = new(2), SizeNS = new(3), SizeWE = new(4), SizeNWSE = new(5), SizeNESW = new(6); }

    public static class SystemInformation
    {
        public static Size DragSize { get { int n = N.mq_arrasto_px() / 2; return new(Math.Max(4, n), Math.Max(4, n)); } }
        public static Size DoubleClickSize => new(4, 4);
        public static int DoubleClickTime => N.mq_duplo_ms();
    }

    public static unsafe class Clipboard
    {
        static byte[] Ler(int q) { int n; byte* p = N.mq_clip_ler(q, &n); return n > 0 ? new ReadOnlySpan<byte>(p, n).ToArray() : []; }
        public static bool ContainsText() => (N.mq_clip_tem() & 1) != 0;
        public static bool ContainsImage() => (N.mq_clip_tem() & 2) != 0;
        public static bool ContainsFileDropList() => (N.mq_clip_tem() & 4) != 0;
        public static string GetText() => Text.Encoding.UTF8.GetString(Ler(1));
        public static List<string> GetFileDropList() => [.. Text.Encoding.UTF8.GetString(Ler(4)).Split('\n', StringSplitOptions.RemoveEmptyEntries)];
        public static byte[]? Png() { var b = Ler(2); return b.Length > 8 ? b : null; }
        public static Image? GetImage() { var b = Png(); return b == null ? null : Image.FromStream(new MemoryStream(b)); }
        public static void SetText(string t) => N.mq_clip_texto(t);
        public static void Por(byte[] b, string mime) { fixed (byte* p = b) N.mq_clip_imagem(p, b.Length, mime); }
        public static void SetImage(Image i) { using var m = new MemoryStream(); i.Save(m, Drawing.Imaging.ImageFormat.Png); Por(m.ToArray(), "image/png"); }
    }

    public sealed class ControlCollection(Control dono) : List<Control> { public new void Add(Control c) { base.Add(c); c.Pai = dono; dono.Ajustar(); } }

    public class Control : IDisposable
    {
        internal Control? Pai; protected Rectangle b; internal Cursor cursor = Cursors.Default; Color fundo = Color.Black;
        public ControlCollection Controls { get; }
        public Control() => Controls = new(this);
        internal Form? Dona => this as Form ?? Pai?.Dona;
        public DockStyle Dock { get; set; }
        public virtual string Text { get; set; } = "";
        public virtual Color BackColor { get => fundo; set { fundo = value; if (this is Form { Id: not 0 } f) N.mq_jan_fundo(f.Id, f.Vidro ? 0 : unchecked((uint)value.ToArgb())); } }
        public virtual IntPtr Handle => Dona?.Handle ?? IntPtr.Zero;
        public virtual bool IsHandleCreated => Dona?.IsHandleCreated ?? false;
        public bool IsDisposed { get; protected set; }
        public virtual int DeviceDpi => Dona?.DeviceDpi ?? 96;
        public virtual Rectangle Bounds { get => b; set { bool t = b.Size != value.Size; b = value; if (t) { OnResize(EventArgs.Empty); } } }
        public int Width => Bounds.Width; public int Height => Bounds.Height; public int Left => Bounds.Left; public int Top => Bounds.Top; public int Right => Bounds.Right; public int Bottom => Bounds.Bottom;
        public virtual Size Size { get => Bounds.Size; set => Bounds = new(Bounds.Location, value); }
        public virtual Size ClientSize { get => Bounds.Size; set => Bounds = new(Bounds.Location, value); }
        public virtual Point Location { get => Bounds.Location; set => Bounds = new(value, Bounds.Size); }
        public virtual bool Visible { get; protected set; }
        public virtual bool ContainsFocus => Form.ActiveForm is { } a && a == Dona;
        public Cursor Cursor { get => cursor; set { cursor = value; Dona?.CursorMudou(); } }
        public event MouseEventHandler? MouseDown, MouseMove, MouseUp, MouseWheel;
        public event EventHandler? MouseEnter, MouseLeave, SizeChanged, Resize;
        internal void Rato(int t, MouseEventArgs e) { (t == 0 ? MouseDown : t == 1 ? MouseUp : t == 2 ? MouseMove : MouseWheel)?.Invoke(this, e); }
        internal void RatoDentro(bool d) { if (d) MouseEnter?.Invoke(this, EventArgs.Empty); else MouseLeave?.Invoke(this, EventArgs.Empty); }
        /// <summary>Onde o conteúdo fica dentro da janela (a moldura das janelas do celular fica em volta).</summary>
        protected virtual Rectangle AreaConteudo => new(Point.Empty, ClientSize);
        internal void Ajustar() { foreach (var c in Controls) if (c.Dock == DockStyle.Fill) c.Bounds = AreaConteudo; }
        Point Canto => this is Form ? Point.Empty : new(b.X + (Pai?.Canto.X ?? 0), b.Y + (Pai?.Canto.Y ?? 0));
        protected virtual void OnResize(EventArgs e) { Ajustar(); Resize?.Invoke(this, e); SizeChanged?.Invoke(this, e); }
        protected virtual void OnPaint(PaintEventArgs e) { }
        internal void Pintar() => OnPaint(new());
        protected void SetStyle(ControlStyles s, bool v) { }
        protected virtual void WndProc(ref Message m) { if (m.Msg == 0x84) m.Result = 1; }
        internal void Mensagem(ref Message m) => WndProc(ref m);
        public Point PointToScreen(Point p) { var f = Dona; return f == null ? p : new(f.Left + Canto.X + p.X, f.Top + Canto.Y + p.Y); }
        public Rectangle ClientRectangle => new(Point.Empty, ClientSize);
        public Rectangle RectangleToScreen(Rectangle r) => new(PointToScreen(r.Location), r.Size);
        public Rectangle RectangleToClient(Rectangle r) => new(PointToClient(r.Location), r.Size);
        public bool Capture { get; set; } // o Wayland já segura o mouse enquanto o botão está apertado
        public Point PointToClient(Point p) { var f = Dona; return f == null ? p : new(p.X - f.Left - Canto.X, p.Y - f.Top - Canto.Y); }
        public IAsyncResult BeginInvoke(Action a) { if (IsDisposed) throw new ObjectDisposedException("janela"); Ui.Post(() => { if (!IsDisposed) a(); }); return Task.CompletedTask; }
        public IAsyncResult BeginInvoke(Delegate d) => BeginInvoke((Action)(() => d.DynamicInvoke()));
        public void Invoke(Action a) => Ui.Invoke(a);
        public virtual bool Focus() => true;
        protected virtual void Dispose(bool d) { IsDisposed = true; foreach (var c in Controls) c.Dispose(); }
        public void Dispose() { if (!IsDisposed) Dispose(true); GC.SuppressFinalize(this); }
    }
    public class Panel : Control { }

    public class Form : Control
    {
        public static Form? ActiveForm { get; private set; }
        internal int Id; internal int Especie = -1; bool criada, carregada, mostrada, cheia, movendo; int dpi = 96;
        internal double Escala = 1; internal static readonly HashSet<int> Baixas = []; internal static bool Caps; internal static string TextoTecla = "";
        /// <summary>Nome da janela para o sistema (ícone e agrupamento na barra de tarefas = o arquivo .desktop dela).</summary>
        public virtual string AppId => "io.github.finjackin1.Mirra";
        public FormBorderStyle FormBorderStyle { get; set; } = FormBorderStyle.Sizable;
        public bool ShowInTaskbar { get; set; } = true; public bool MaximizeBox { get; set; } = true; public double Opacity { get; set; } = 1;
        public FormStartPosition StartPosition { get; set; } public AutoScaleMode AutoScaleMode { get; set; }
        Icon? ic; public Icon? Icon { get => ic; set { ic = value; IconeNativo(); } }
        unsafe void IconeNativo() { if (Id != 0 && ic != null) { var p = ic.Png(); fixed (byte* q = p) N.mq_jan_icone(Id, q, p.Length); } }
        string titulo = ""; public override string Text { get => titulo; set { titulo = value; if (Id != 0) N.mq_jan_titulo(Id, value); } }
        bool topo; public bool TopMost { get => topo; set { topo = value; if (Id != 0) N.mq_jan_topo(Id, value ? 1 : 0); } }
        FormWindowState estado; public FormWindowState WindowState { get => estado; set { if (estado == value) return; estado = value; if (Id != 0) N.mq_jan_minimizar(Id, value == FormWindowState.Minimized ? 1 : 0); } }
        protected virtual CreateParams CreateParams => new();
        protected virtual bool ShowWithoutActivation => false;
        /// <summary>Folha presa dentro da janela dona (opções da câmera).</summary>
        protected virtual bool EhFilha => false;
        public event EventHandler? Shown, Load, Deactivate, Activated, ResizeEnd, LocationChanged; public event DpiChangedEventHandler? DpiChanged; public event FormClosingEventHandler? FormClosing; public event FormClosedEventHandler? FormClosed;
        public override bool IsHandleCreated => criada && !IsDisposed;
        public override int DeviceDpi => criada && Visible ? dpi : (int)Math.Round(96 * Screen.FromRectangle(b).Escala);
        public override IntPtr Handle { get { if (!criada && !IsDisposed) Criar(); return Id; } }
        bool Fora => b.X < -30000;

        void Criar()
        {
            criada = true;
            bool web = Controls.Any(c => c is Microsoft.Web.WebView2.WinForms.WebView2), video = Controls.Any(c => c is Panel);
            if (!web && !video) return; // a janela principal do Mirra nunca aparece: não existe para o sistema
            Especie = video ? 2 : FormBorderStyle != FormBorderStyle.None ? 0 : EhFilha ? 3 : 1;
            Id = N.mq_jan_nova(Especie, AppId); Ui.Janelas[Id] = this; Escala = Screen.FromRectangle(b).Escala; dpi = (int)Math.Round(96 * Escala);
            N.mq_jan_titulo(Id, titulo); IconeNativo(); N.mq_jan_fundo(Id, unchecked((uint)BackColor.ToArgb())); if (topo) N.mq_jan_topo(Id, 1);
            Por();
            OnHandleCreated(EventArgs.Empty);
        }
        protected virtual void OnHandleCreated(EventArgs e) { }
        protected virtual void OnClientSizeChanged(EventArgs e) { }
        protected override void OnResize(EventArgs e) { OnClientSizeChanged(e); base.OnResize(e); }

        /// <summary>Painel preso na barra de cima: o deslizar sai de baixo dela, de cima para baixo.</summary>
        public bool DeCima;
        internal void Por()
        {
            if (Id == 0 || b.Width <= 0) return;
            var s = Screen.FromRectangle(b);
            if (Especie == 3) { var d = Owner; if (d != null) { double e = d.Escala; N.mq_jan_por(Id, (b.X - d.Left) / e, (b.Y - d.Top) / e, b.Width / e, b.Height / e); } return; }
            if (Especie == 2 && !Fora)
            {
                bool quer = FormBorderStyle == FormBorderStyle.None && b == s.Bounds;
                if (quer != cheia) { cheia = quer; if (!quer) Mandar(s); N.mq_jan_cheia(Id, quer ? 1 : 0); return; }
            }
            Mandar(s);
        }
        void Mandar(Screen s)
        {
            if (Fora) { if (Especie == 1) { var u = s.WorkingArea; var (ux, uy) = s.ParaLogico(u.X, u.Y); N.mq_jan_por(Id, ux, uy, b.Width / s.Escala, b.Height / s.Escala); } else N.mq_jan_tamanho(Id, b.Width / s.Escala, b.Height / s.Escala); return; }
            var (x, y) = s.ParaLogico(b.X, b.Y); N.mq_jan_por(Id, x, y, b.Width / s.Escala, b.Height / s.Escala);
        }
        public override Rectangle Bounds
        {
            get => b;
            set
            {
                if (value == b) return; bool t = value.Size != b.Size, l = value.Location != b.Location; b = value; Por();
                if (l) LocationChanged?.Invoke(this, EventArgs.Empty); if (t) OnResize(EventArgs.Empty);
            }
        }
        internal Form? Owner;
        public void Show(Form dono) { Owner = dono; _ = Handle; N.mq_jan_dono(Id, dono.Id); dono.filha = this; Por(); Show(); }
        Form? filha;
        public void Show()
        {
            if (IsDisposed || Visible) return;
            _ = Handle;
            if (!carregada) { carregada = true; Load?.Invoke(this, EventArgs.Empty); if (IsDisposed) return; }
            Visible = true;
            if (Id != 0) { Por(); N.mq_jan_mostrar(Id, ShowWithoutActivation || Fora ? 1 : 0); }
            if (Especie == 3) Ativa(true);
            if (!mostrada) { mostrada = true; BeginInvoke(() => Shown?.Invoke(this, EventArgs.Empty)); }
        }
        public void Hide() { if (!Visible) return; Visible = false; if (Id != 0) N.mq_jan_esconder(Id); if (Especie == 3 && Owner != null) Owner.filha = null; if (ActiveForm == this) Ativa(false); }
        public void Activate() { if (Id != 0 && Visible && !Fora) N.mq_jan_ativar(Id); }
        public void Close() => Fechar(CloseReason.UserClosing);
        bool fechando;
        internal void Fechar(CloseReason r)
        {
            if (IsDisposed || fechando) return; fechando = true;
            try { var e = new FormClosingEventArgs(r); OnFormClosing(e); if (e.Cancel) return; Visible = false; if (Id != 0) N.mq_jan_esconder(Id); FormClosed?.Invoke(this, new(r)); Dispose(); }
            finally { fechando = false; }
        }
        protected virtual void OnFormClosing(FormClosingEventArgs e) => FormClosing?.Invoke(this, e);
        protected override void Dispose(bool d) { base.Dispose(d); if (ActiveForm == this) ActiveForm = null; if (Id != 0) { Ui.Janelas.Remove(Id); N.mq_jan_fechar(Id); } }

        // ---------------- avisos do sistema ----------------
        /// <summary>A dona perdeu o foco: se foi para a própria filha (clique dentro do menu), a filha continua aberta.</summary>
        void FocoSaiu(Form f)
        {
            var t = new Timer { Interval = 60 };
            t.Tick += (_, _) => { t.Dispose(); if (!f.IsDisposed && f.Visible && (N.mq_focado() == 0 || ActiveForm != f && ActiveForm != this)) f.Ativa(false); };
            t.Start();
        }
        void Ativa(bool sim)
        {
            if (sim) { if (ActiveForm == this) return; var a = ActiveForm; ActiveForm = this; if (a != null && a != Owner) a.Deactivate?.Invoke(a, EventArgs.Empty); Activated?.Invoke(this, EventArgs.Empty); }
            else { if (ActiveForm == this) { ActiveForm = null; Baixas.Clear(); } Deactivate?.Invoke(this, EventArgs.Empty); if (filha is { Visible: true } f) FocoSaiu(f); }
        }
        internal void PosicaoNativa(double x, double y, double w, double h)
        {
            if (cheia || Especie is not (0 or 2) || !Visible || Fora) return;
            var s = Screen.DaLogica(x + w / 2, y + h / 2); // a janela é do monitor onde está o meio dela
            var p = new Point((int)Math.Round(s.Bounds.X + (x - s.Logica.X) * s.Escala), (int)Math.Round(s.Bounds.Y + (y - s.Logica.Y) * s.Escala));
            if (p == b.Location) return; b.Location = p; LocationChanged?.Invoke(this, EventArgs.Empty);
        }
        internal void FimMover() { if (redim == 0 && !movendo) return; redim = 0; movendo = false; ResizeEnd?.Invoke(this, EventArgs.Empty); }
        int redim; // WMSZ_* enquanto a borda está sendo puxada
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }

        void Tamanho(double w, double h, double e)
        {
            if (Especie != 2) return;
            if (Math.Abs(e - Escala) > .001) MudouEscala(e);
            var n = new Size((int)Math.Round(w * e), (int)Math.Round(h * e));
            if (redim != 0)
            {   // mesma conta do Windows (WM_SIZING): a janela decide a proporção, presa pelo lado oposto
                var rc = new RECT { L = b.X, T = b.Y, R = b.X + n.Width, B = b.Y + n.Height };
                if (redim is 1 or 4 or 7) { rc.R = b.Right; rc.L = rc.R - n.Width; } if (redim is 3 or 4 or 5) { rc.B = b.Bottom; rc.T = rc.B - n.Height; }
                IntPtr p = Marshal.AllocHGlobal(16);
                try { Marshal.StructureToPtr(rc, p, false); var m = new Message { HWnd = Id, Msg = 0x214, WParam = redim, LParam = p }; WndProc(ref m); rc = Marshal.PtrToStructure<RECT>(p); } finally { Marshal.FreeHGlobal(p); }
                var c = new Size(rc.R - rc.L, rc.B - rc.T);
                if (Math.Abs(c.Width - n.Width) > 1 || Math.Abs(c.Height - n.Height) > 1) N.mq_jan_tamanho(Id, c.Width / e, c.Height / e);
                n = c;
            }
            if (n == b.Size) return; b.Size = n; OnResize(EventArgs.Empty);
        }
        void MudouEscala(double e) { int v = dpi; Escala = e; dpi = (int)Math.Round(96 * e); if (v != dpi) DpiChanged?.Invoke(this, new(v, dpi)); }

        internal void CursorMudou() { if (Id != 0 && foraDoCliente == 0 && Controls.FirstOrDefault(c => c is Panel) is { } p) N.mq_jan_cursor(Id, p.Cursor.Forma); }
        internal bool Vidro; long ultClique; int ultBotao, nClique; Point ultPonto;
        int Cliques(int q, Point p) { long t = Environment.TickCount64; nClique = q == ultBotao && t - ultClique <= N.mq_duplo_ms() && Math.Abs(p.X - ultPonto.X) <= 4 * Escala && Math.Abs(p.Y - ultPonto.Y) <= 4 * Escala && nClique == 1 ? 2 : 1; ultClique = t; ultBotao = q; ultPonto = p; return nClique; }
        internal int Desce; internal double EscalaTela => Screen.FromRectangle(b).Escala;
        internal void Arrastar() { movendo = true; botoes = 0; foreach (int k in (int[])[1, 2, 4]) Baixas.Remove(k); N.mq_jan_mover(Id); }
        int foraDoCliente, botoes, naMoldura; bool dentro;
        /// <summary>O mouse entrou (HT*) ou saiu (0) da moldura.</summary>
        protected virtual void MouseNaMoldura(int ht) { }
        void Moldura(int ht) { if (ht == naMoldura) return; naMoldura = ht; MouseNaMoldura(ht); }
        static int CursorDe(int ht) => ht is 10 or 11 ? 4 : ht is 12 or 15 ? 3 : ht is 13 or 17 ? 5 : ht is 14 or 16 ? 6 : 0;
        int Onde(Control p, Point pt)
        {
            var t = PointToScreen(pt); IntPtr lp = (IntPtr)(((t.Y & 0xFFFF) << 16) | (t.X & 0xFFFF));
            var m = new Message { HWnd = Id, Msg = 0x84, LParam = lp }; p.Mensagem(ref m); if ((long)m.Result != -1) return 0;
            m = new Message { HWnd = Id, Msg = 0x84, LParam = lp }; WndProc(ref m); return (int)m.Result <= 1 ? 0 : (int)m.Result;
        }
        internal static MouseButtons Botao(int q) => q switch { 1 => MouseButtons.Left, 2 => MouseButtons.Right, 4 => MouseButtons.Middle, 8 => MouseButtons.XButton1, 16 => MouseButtons.XButton2, _ => MouseButtons.None };

        internal void Nativo(int tipo, double x, double y, double c, double d, string s)
        {
            if (IsDisposed) return;
            var web = Controls.OfType<Microsoft.Web.WebView2.WinForms.WebView2>().FirstOrDefault(); var pa = Controls.FirstOrDefault(q => q is Panel);
            switch (tipo)
            {
                case >= 10 and <= 15 when pa != null:
                {
                    var p = new Point((int)Math.Round(x * Escala), (int)Math.Round(y * Escala));
                    if (tipo != 15) Cursor.Marcar(PointToScreen(p));
                    var o = new Point(p.X - pa.Left, p.Y - pa.Top); // no conteúdo, sem a moldura
                    if ((redim != 0 || movendo) && (tipo == 14 || (tipo == 12 && c == 0))) FimMover(); // o sistema devolveu o mouse: acabou de puxar
                    if (tipo == 10)
                    {
                        if (filha is { Visible: true } fl) fl.Ativa(false); // clicar fora da folha fecha
                        int ht = Onde(pa, p); int q = (int)c;
                        if (ht != 0) { if (q == 1) { if (ht == 2) { movendo = true; N.mq_jan_mover(Id); } else if (ht is >= 10 and <= 17) { redim = ht - 9; N.mq_jan_redim(Id, ht switch { 10 => 2, 11 => 4, 12 => 1, 13 => 3, 14 => 5, 15 => 8, 16 => 10, _ => 12 }); } } return; }
                        botoes |= q; Baixas.Add(BotVk(q)); pa.Rato(0, new(Botao(q), Cliques(q, p), o.X, o.Y, 0));
                    }
                    else if (tipo == 11) { int q = (int)c; botoes &= ~q; Baixas.Remove(BotVk(q)); pa.Rato(1, new(Botao(q), 1, o.X, o.Y, 0)); }
                    else if (tipo == 13) pa.Rato(3, new(MouseButtons.None, 0, o.X, o.Y, (int)c));
                    else if (tipo == 15) { Moldura(0); if (dentro) { dentro = false; pa.RatoDentro(false); } }
                    else
                    {
                        int ht = botoes != 0 ? 0 : Onde(pa, p); Moldura(ht);
                        if (ht != foraDoCliente) { foraDoCliente = ht; N.mq_jan_cursor(Id, ht != 0 ? CursorDe(ht) : pa.Cursor.Forma); }
                        if (ht != 0) { if (dentro) { dentro = false; pa.RatoDentro(false); } return; }
                        if (!dentro) { dentro = true; pa.RatoDentro(true); }
                        if (tipo == 12) { var bt = MouseButtons.None; foreach (int q in (int[])[1, 2, 4]) if (((int)c & q) != 0) bt |= Botao(q); pa.Rato(2, new(bt, 0, o.X, o.Y, 0)); }
                    }
                    break;
                }
                case 20 or 21: Tecla(tipo == 20, (int)x - 8, (int)y, (int)c, s); break;
                case 22: TextoDireto(s); break;
                case 30: Tamanho(x, y, c); break;
                case 32: Ativa(x != 0); break;
                case 33: Fechar(CloseReason.UserClosing); break;
                case 34: if (Especie == 2) MudouEscala(x); break;
                case 36: estado = x == 1 ? FormWindowState.Minimized : FormWindowState.Normal; break;
                case 37: if (x != 0) pa?.Pintar(); break;
                case >= 40 and <= 44: web?.Nativo(tipo, x, s); break;
            }
        }
        static int BotVk(int q) => q switch { 1 => 1, 2 => 2, 4 => 4, 8 => 5, _ => 6 };
        /// <summary>Texto pronto que não veio de uma tecla (acento composto, seletor de emoji, método de entrada).</summary>
        protected virtual void TextoDireto(string s) { }

        void Tecla(bool desce, int ev, int qt, int mods, string texto)
        {
            int vk = Teclas.Vk(ev, qt); if (vk == 0 && texto.Length == 0) return;
            bool alt = (mods & 0x08000000) != 0 || vk is 0xA4;
            // os lados dos modificadores: o Windows guarda o geral (0x10..0x12) e o de cada lado
            void Marca(int k) { if (desce) Baixas.Add(k); else Baixas.Remove(k); }
            Marca(vk); if (vk == 0xA5 && qt == 0x01001103) Marca(0xA2); // AltGr = Alt direito + Ctrl esquerdo falso
            if (vk == 0x14 && desce) Caps = !Caps;
            int msg = desce ? alt && !Baixas.Contains(0x11) ? 0x104 : 0x100 : alt ? 0x105 : 0x101;
            int geral = vk switch { 0xA0 or 0xA1 => 0x10, 0xA2 or 0xA3 => 0x11, 0xA4 or 0xA5 => 0x12, _ => vk };
            if (geral != vk) { if (desce) Baixas.Add(geral); else if (!Baixas.Contains(geral switch { 0x10 => vk ^ 1, 0x11 => vk ^ 1, _ => vk ^ 1 })) Baixas.Remove(geral); }
            TextoTecla = texto;
            var m = new Message { HWnd = Id, Msg = msg, WParam = geral, LParam = (IntPtr)(Teclas.Estendida(ev) ? 1L << 24 : 0) };
            foreach (var f in Application.Filtros.ToList()) if (f.PreFilterMessage(ref m)) return;
            if (desce && vk == 0x73 && alt) Fechar(CloseReason.UserClosing);
        }
        internal static void Traduzir(IntPtr h)
        {
            foreach (char ch in TextoTecla) { if (ch < 0x20) continue; var m = new Message { HWnd = h, Msg = 0x102, WParam = ch }; foreach (var f in Application.Filtros.ToList()) if (f.PreFilterMessage(ref m)) break; }
        }
    }

    public sealed class ToolTip : IDisposable
    {
        public int InitialDelay { get; set; } = 500; public int ReshowDelay { get; set; } public int AutoPopDelay { get; set; } = 5000;
        readonly Timer t = new(); string? texto; Form? f; bool aberta;
        public ToolTip() => t.Tick += (_, _) => { if (aberta || f == null || string.IsNullOrEmpty(texto) || f.IsDisposed) { Fecha(); return; } var c = f.PointToClient(Cursor.Position); N.mq_dica(f.Id, texto, c.X / f.Escala + 2, c.Y / f.Escala + 20); aberta = true; t.Stop(); t.Interval = AutoPopDelay; t.Start(); };
        void Fecha() { t.Stop(); if (aberta && f != null) N.mq_dica(f.Id, "", 0, 0); aberta = false; }
        public void SetToolTip(Control c, string? s) { if (s == texto) return; bool ja = aberta; Fecha(); texto = s; f = c.Dona; if (!string.IsNullOrEmpty(s)) { t.Interval = ja ? Math.Max(1, ReshowDelay) : InitialDelay; t.Start(); } }
        public void Hide(Control c) => Fecha();
        public void Dispose() => Fecha();
    }

    public sealed class NotifyIcon : IDisposable
    {
        int id; string texto = ""; Icon? ic; bool vis;
        public event MouseEventHandler? MouseClick; public event Action<bool>? Roda;
        public NotifyIcon() => Ui.Bandeja += Chegou;
        void Chegou(int i, int o, int v) { if (i != id || id == 0) return; if (o == 3) Roda?.Invoke(v > 0); else Ui.ComCursor(() => MouseClick?.Invoke(this, new(o == 1 ? MouseButtons.Left : MouseButtons.Right, 1, 0, 0, 0))); }
        public string Text { get => texto; set { texto = value; if (id != 0) N.mq_bandeja_texto(id, value); } }
        public Icon? Icon { get => ic; set { ic = value; Por(); } }
        unsafe void Por() { if (id == 0 || ic == null) return; var p = ic.Png(); fixed (byte* q = p) N.mq_bandeja_icone(id, q, p.Length); }
        public bool Visible { get => vis; set { if (vis == value) return; vis = value; if (value) { id = N.mq_bandeja_nova("mirra", "Sair do Mirra"); Text = texto; Por(); } else { N.mq_bandeja_fim(id); id = 0; } } }
        public void ShowBalloonTip(int ms, string titulo, string t, ToolTipIcon i) => N.mq_notif(new Text.Json.Nodes.JsonObject { ["tag"] = "mirra-aviso", ["app"] = "Mirra", ["desktop"] = "io.github.finjackin1.Mirra", ["icone"] = i == ToolTipIcon.Warning ? "dialog-warning" : "io.github.finjackin1.Mirra", ["titulo"] = titulo, ["corpo"] = t, ["passageira"] = true, ["tempo"] = ms }.ToJsonString());
        public void Dispose() { Visible = false; Ui.Bandeja -= Chegou; }
    }

    public sealed class OpenFileDialog : IDisposable
    {
        public bool Multiselect { get; set; } public string Title { get; set; } = ""; public string[] FileNames { get; private set; } = [];
        public DialogResult ShowDialog(Form f) { FileNames = (Marshal.PtrToStringUTF8(N.mq_escolher(f.Id, Title, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), 0)) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries); return FileNames.Length > 0 ? DialogResult.OK : DialogResult.Cancel; }
        public void Dispose() { }
    }
    public sealed class FolderBrowserDialog : IDisposable
    {
        public string Description { get; set; } = ""; public bool UseDescriptionForTitle { get; set; } public string SelectedPath { get; set; } = "";
        public DialogResult ShowDialog(Form f) { var r = Marshal.PtrToStringUTF8(N.mq_escolher(f.Id, Description, SelectedPath, 1)) ?? ""; if (r.Length == 0) return DialogResult.Cancel; SelectedPath = r; return DialogResult.OK; }
        public void Dispose() { }
    }
}

namespace Mirra { static class ApplicationConfiguration { public static void Initialize() => Ui.Iniciar(); } }

namespace Mirra.Linux
{
    /// <summary>Tecla do Linux (número do evdev e tecla do Qt) -> código VK_* do Windows, que é o que o Mirra conhece.</summary>
    static class Teclas
    {
        public static bool Estendida(int ev) => ev is 96 or 97 or 98 or 100 or (>= 102 and <= 111) or 125 or 126 or 127;
        public static int Vk(int ev, int qt)
        {
            if (qt is >= 'A' and <= 'Z' && ev is >= 16 and <= 50) return qt; // letra segue o layout do teclado
            if (ev is >= 2 and <= 10) return 0x31 + ev - 2; if (ev == 11) return 0x30;
            if (ev is >= 59 and <= 68) return 0x70 + ev - 59;
            return ev switch
            {
                1 => 0x1B, 12 => 0xBD, 13 => 0xBB, 14 => 8, 15 => 9, 28 => 0x0D, 29 => 0xA2, 26 => 0xDB, 27 => 0xDD, 39 => 0xBA, 40 => 0xDE, 41 => 0xC0, 42 => 0xA0, 43 => 0xDC, 51 => 0xBC, 52 => 0xBE, 53 => 0xBF, 54 => 0xA1,
                55 => 0x6A, 56 => 0xA4, 57 => 0x20, 58 => 0x14, 69 => 0x90, 70 => 0x91, 71 => 0x67, 72 => 0x68, 73 => 0x69, 74 => 0x6D, 75 => 0x64, 76 => 0x65, 77 => 0x66, 78 => 0x6B, 79 => 0x61, 80 => 0x62, 81 => 0x63, 82 => 0x60, 83 => 0x6E,
                86 => 0xE2, 87 => 0x7A, 88 => 0x7B, 89 => 0xC1, 96 => 0x0D, 97 => 0xA3, 98 => 0x6F, 99 => 0x2C, 100 => 0xA5, 102 => 0x24, 103 => 0x26, 104 => 0x21, 105 => 0x25, 106 => 0x27, 107 => 0x23, 108 => 0x28, 109 => 0x22, 110 => 0x2D, 111 => 0x2E,
                119 => 0x13, 121 => 0xC2, 125 => 0x5B, 126 => 0x5C, 127 => 0x5D,
                >= 16 and <= 25 => "QWERTYUIOP"[ev - 16], >= 30 and <= 38 => "ASDFGHJKL"[ev - 30], >= 44 and <= 50 => "ZXCVBNM"[ev - 44], _ => 0,
            };
        }
        /// <summary>Combinação do Windows (MOD_* + VK) no formato do Qt, para o atalho global.</summary>
        public static string Qt(uint mod, uint vk)
        {
            string t = vk switch
            {
                (>= 0x30 and <= 0x39) or (>= 0x41 and <= 0x5A) => ((char)vk).ToString(), >= 0x70 and <= 0x87 => "F" + (vk - 0x6F), >= 0x60 and <= 0x69 => "Num+" + (vk - 0x60),
                0x20 => "Space", 0x0D => "Return", 0x09 => "Tab", 0x08 => "Backspace", 0x1B => "Esc", 0x21 => "PgUp", 0x22 => "PgDown", 0x23 => "End", 0x24 => "Home", 0x25 => "Left", 0x26 => "Up", 0x27 => "Right", 0x28 => "Down", 0x2C => "Print", 0x2D => "Ins", 0x2E => "Del", 0x13 => "Pause",
                0xBA => ";", 0xBB => "=", 0xBC => ",", 0xBD => "-", 0xBE => ".", 0xBF => "/", 0xC0 => "`", 0xDB => "[", 0xDC => "\\", 0xDD => "]", 0xDE => "'", 0x6A => "Num+*", 0x6B => "Num++", 0x6D => "Num+-", 0x6F => "Num+/", _ => "",
            };
            return t == "" ? "" : ((mod & 2) != 0 ? "Ctrl+" : "") + ((mod & 1) != 0 ? "Alt+" : "") + ((mod & 4) != 0 ? "Shift+" : "") + ((mod & 8) != 0 ? "Meta+" : "") + t;
        }
    }

    /// <summary>Funções do Windows que os arquivos originais chamam pelo nome, com o efeito equivalente aqui.</summary>
    static class Win32
    {
        sealed class Regiao { public int Alt, Corte; }
        static readonly Dictionary<IntPtr, Regiao> regs = []; static int prox = 1;
        static Form? F(IntPtr h) => Ui.Janelas.GetValueOrDefault((int)h);
        public static int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int sz) { if (attr == 38 && F(h) is { Especie: 1 } f) { f.Vidro = v == 3; N.mq_jan_vidro(f.Id, v == 3 ? 1 : 0); } return 0; }
        public static int DwmFlush() => 1; // sem o equivalente: a animação usa o relógio de 8 ms
        public static bool ReleaseCapture() => true;
        public static IntPtr SendMessage(IntPtr h, int msg, int w, int l) { if (msg == 0xA1 && w == 2 && F(h) is { } f) f.Arrastar(); return 0; }
        public static short GetKeyState(int vk) { short r = 0; if (Form.Baixas.Contains(vk)) r = unchecked((short)0x8000); if (vk == 0x14 && Form.Caps) r |= 1; return r; }
        public static short GetAsyncKeyState(int vk) => GetKeyState(vk);
        public static IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h) { lock (regs) { regs[prox] = new() { Alt = y2 - 1, Corte = y2 - 1 }; return prox++; } }
        public static IntPtr CreateRectRgn(int x1, int y1, int x2, int y2) { lock (regs) { regs[prox] = new() { Alt = y2, Corte = y2 }; return prox++; } }
        public static int CombineRgn(IntPtr d, IntPtr a, IntPtr b, int modo) { lock (regs) regs[d].Corte = Math.Min(regs[a].Corte, regs[b].Corte); return 1; }
        public static bool DeleteObject(IntPtr o) { lock (regs) return regs.Remove(o); }
        /// <summary>Nos painéis: a região cortada embaixo = quanto o conteúdo está descido. Nas outras janelas o recorte curvo é do VideoGpu.</summary>
        public static int SetWindowRgn(IntPtr h, IntPtr r, bool red) { Regiao? g; lock (regs) regs.Remove(r, out g); if (F(h) is { Especie: 1 } f) { f.Desce = g == null ? 0 : Math.Max(0, g.Alt - g.Corte); N.mq_jan_desce(f.Id, (f.DeCima ? -f.Desce : f.Desce) / f.EscalaTela); } return 1; }
        public static bool SetWindowPos(IntPtr h, IntPtr d, int x, int y, int w, int a, uint fl) { if (F(h) is { } f) f.Bounds = new(x, y - f.Desce, w, a); return true; }
        public static bool SystemParametersInfo(uint a, uint p, ref bool v, uint w) { v = N.mq_animacoes() != 0; return true; }
        public static IntPtr MonitorFromPoint(Point p, uint f) => Array.FindIndex(Screen.AllScreens, s => s.Equals(Screen.FromPoint(p))) + 1;
        public static int GetDpiForMonitor(IntPtr m, int t, out uint x, out uint y) { var l = Screen.AllScreens; int i = (int)m - 1; x = y = (uint)Math.Round(96 * (i >= 0 && i < l.Length ? l[i].Escala : 1)); return 0; }
        public static IntPtr GetForegroundWindow() => Form.ActiveForm?.Handle ?? 0;
        public static IntPtr GetAncestor(IntPtr h, uint f) => h;
        public static int GetSystemMetricsForDpi(int i, uint dpi) => (int)Math.Round(22 * dpi / 96.0); // ícone da bandeja do Plasma: 22 px
        public static bool DestroyIcon(IntPtr h) { Icon.Soltar(h); return true; }
        /// <summary>Só para os testes (--testar-janela): mouse de mentira num painel de vídeo.</summary>
        public static bool PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l)
        {
            int x = (short)((long)l & 0xFFFF), y = (short)(((long)l >> 16) & 0xFFFF);
            Ui.Post(() =>
            {
                if (F(h) is not { } f) return; double e = f.Escala; int t = msg switch { 0x200 => 12, 0x201 or 0x207 => 10, 0x202 or 0x208 => 11, 0x20A => 13, _ => 0 }; if (t == 0) return;
                if (f.Controls.FirstOrDefault(c => c is Panel) is { } pa) { x += pa.Left; y += pa.Top; } // o ponto vem do conteúdo
                if (t == 13) { var p = f.PointToClient(new(x, y)); f.Nativo(13, p.X / e, p.Y / e, (short)((long)w >> 16), 0, ""); } else f.Nativo(t, x / e, y / e, msg is 0x207 or 0x208 ? 4 : t == 12 ? (int)w & 1 : 1, 0, "");
            });
            return true;
        }
        public static bool ClientToScreen(IntPtr h, ref Point p) { if (F(h) is { } f) p = f.PointToScreen(p); return true; }
        public static bool TranslateMessage(IntPtr h) { Form.Traduzir(h); return true; }
    }
}
