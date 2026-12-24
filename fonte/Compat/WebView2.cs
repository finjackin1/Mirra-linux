using System.Runtime.InteropServices;
using Mirra;
using Mirra.Linux;

// O mesmo contrato do WebView2, sobre o navegador do Qt (também Chromium).
namespace Microsoft.Web.WebView2.Core
{
    public enum CoreWebView2HostResourceAccessKind { Allow }
    public enum CoreWebView2MemoryUsageTargetLevel { Normal, Low }
    public enum CoreWebView2CapturePreviewImageFormat { Png }
    public sealed class CoreWebView2Environment { public static Task<CoreWebView2Environment> CreateAsync(string? a, string dir) => Task.FromResult(new CoreWebView2Environment()); }
    public sealed class CoreWebView2Settings { public bool AreDefaultContextMenusEnabled, IsStatusBarEnabled, IsZoomControlEnabled, AreBrowserAcceleratorKeysEnabled; }
    public sealed class CoreWebView2File(string p) { public string Path => p; }
    public sealed class CoreWebView2WebMessageReceivedEventArgs(string j, List<object>? o) : EventArgs { public string WebMessageAsJson => j; public List<object>? AdditionalObjects => o; }
    public sealed class CoreWebView2NavigationCompletedEventArgs(bool ok) : EventArgs { public bool IsSuccess => ok; }
    public sealed class CoreWebView2Controller { public bool ShouldDetectMonitorScaleChanges; public double RasterizationScale = 1; } // o Qt acompanha a escala do monitor sozinho
    public sealed class CoreWebView2
    {
        readonly int id; int ped; readonly Dictionary<int, TaskCompletionSource<string>> js = [];
        internal CoreWebView2(int id) => this.id = id;
        public CoreWebView2Settings Settings { get; } = new(); public CoreWebView2MemoryUsageTargetLevel MemoryUsageTargetLevel { get; set; }
        public event EventHandler<CoreWebView2WebMessageReceivedEventArgs>? WebMessageReceived; public event EventHandler<CoreWebView2NavigationCompletedEventArgs>? NavigationCompleted;
        public event Action<string>? ErroDeScript;
        public void SetVirtualHostNameToFolderMapping(string a, string b, CoreWebView2HostResourceAccessKind k) { }
        public void Navigate(string u) => N.mq_web_abrir(id, u);
        public void PostWebMessageAsJson(string j) => N.mq_web_msg(id, j);
        public Task<string> ExecuteScriptAsync(string s) { var t = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously); js[++ped] = t; N.mq_web_js(id, ped, s); return t.Task; }
        public Task CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat f, Stream s) { string a = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"mirra-{Environment.ProcessId}-{id}.png"); if (N.mq_web_foto(id, a) != 0) { using (var o = File.OpenRead(a)) o.CopyTo(s); File.Delete(a); } return Task.CompletedTask; }
        internal void Nativo(int t, double x, string s)
        {
            if (t == 40) WebMessageReceived?.Invoke(this, new(s, null));
            else if (t == 41) NavigationCompleted?.Invoke(this, new(x != 0));
            else if (t == 42) { if (js.Remove((int)x, out var q)) q.TrySetResult(s); }
            else if (t == 43) WebMessageReceived?.Invoke(this, new("{}", [.. System.Text.Json.JsonSerializer.Deserialize<string[]>(s)!.Select(p => (object)new CoreWebView2File(p))]));
            else { ErroDeScript?.Invoke(s); Base.Log("pagina: " + s); }
        }
    }
}
namespace Microsoft.Web.WebView2.WinForms
{
    using Microsoft.Web.WebView2.Core;
    public sealed class WebView2 : Control
    {
        CoreWebView2Controller? _coreWebView2Controller; Color cor = Color.White;
        public Color DefaultBackgroundColor { get => cor; set { cor = value; if (CoreWebView2 != null) N.mq_web_fundo(Dona!.Id, unchecked((uint)value.ToArgb())); } }
        public CoreWebView2 CoreWebView2 { get; private set; } = null!;
        public Task EnsureCoreWebView2Async(CoreWebView2Environment e) { if (CoreWebView2 == null) { int id = (int)Handle; N.mq_web_nova(id, unchecked((uint)cor.ToArgb())); _coreWebView2Controller = new(); CoreWebView2 = new(id); } return Task.CompletedTask; }
        public override bool Focus() { if (CoreWebView2 != null) N.mq_web_foco(Dona!.Id); return true; }
        internal void Nativo(int t, double x, string s) => CoreWebView2?.Nativo(t, x, s);
    }
}
