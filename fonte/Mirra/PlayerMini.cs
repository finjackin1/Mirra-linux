using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

using static Mirra.Linux.Win32;

namespace Mirra;

/// <summary>
/// Mini player do Mirra: 2º ícone da bandeja (só enquanto houver player tocando no celular); o clique abre/fecha um
/// painel (WebView2, ui\player.html) no canto da área de trabalho, que some ao clicar fora ou com Esc.
/// </summary>
sealed class PlayerMini : IDisposable
{
    const int LarguraCss = 380, MargemCss = 12;
    readonly Midia midia;
    readonly NotifyIcon icone = new() { Text = "Players do celular" };
    readonly Painel painel = new();
    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(13, 15, 20) };
    readonly Dictionary<string, byte[]> artes = [];
    readonly HashSet<string> artesEnviadas = [];
    List<PlayerCel> atual = [];
    bool webPronto, iniciando, descartado;
    int alturaCss = 200;
    long escondidoEm;


    sealed class Painel : Form
    {
        public Painel()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Color.FromArgb(13, 15, 20);
            Text = "Players do celular";
        }
        public bool SemAtivar;
        protected override bool ShowWithoutActivation => SemAtivar;
        protected override CreateParams CreateParams
        {
            get { var c = base.CreateParams; c.ExStyle |= 0x80; return c; } // WS_EX_TOOLWINDOW: fora do Alt+Tab
        }
    }

    public PlayerMini(Midia midia, Control ui)
    {
        this.midia = midia;
        icone.Icon = CriarIcone(32);
        icone.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) Alternar(); };
        painel.Controls.Add(web);
        painel.Deactivate += (_, _) => Esconder();
        midia.Mudou += l =>
        {
            // roda na thread da Midia: copia as capas/ícones agora (o dicionário dela só muda lá)
            var bytes = new Dictionary<string, byte[]>();
            foreach (var p in l)
            {
                if (midia.Arte(p.Art) is byte[] a) bytes[p.Art!] = a;
                foreach (var c in p.C) if (midia.Arte(c.I) is byte[] b) bytes[c.I!] = b;
            }
            try { ui.BeginInvoke(() => Receber(l, bytes)); } catch { }
        };
    }

    void Receber(List<PlayerCel> lista, Dictionary<string, byte[]> bytes)
    {
        if (descartado) return;
        atual = lista;
        foreach (var (h, b) in bytes) artes[h] = b;
        if (artes.Count > 200)
            foreach (var h in artes.Keys.Where(k => !bytes.ContainsKey(k)).ToList()) { artes.Remove(h); artesEnviadas.Remove(h); }
        bool tem = lista.Count > 0;
        if (tem)
        {
            var p = lista.FirstOrDefault(x => x.St == 2) ?? lista[0];
            string dica = $"{p.App}: {p.Ti}";
            icone.Text = dica.Length > 63 ? dica[..62] + "…" : dica;
            if (!webPronto && !iniciando) _ = IniciarWebAsync();
        }
        else if (painel.Visible) Esconder();
        if (icone.Visible != tem && !SemIcone) icone.Visible = tem;
        EnviarLista();
    }

    async Task IniciarWebAsync()
    {
        iniciando = true;
        try
        {
            _ = painel.Handle;
            _ = web.Handle;
            int pref = 2; // DWMWCP_ROUND
            try { DwmSetWindowAttribute(painel.Handle, 33, ref pref, sizeof(int)); } catch { }
            var env = await CoreWebView2Environment.CreateAsync(null, Base.WebViewDir);
            await web.EnsureCoreWebView2Async(env);
            var cw = web.CoreWebView2;
            cw.Settings.AreDefaultContextMenusEnabled = false;
            cw.Settings.IsStatusBarEnabled = false;
            cw.Settings.IsZoomControlEnabled = false;
            cw.Settings.AreBrowserAcceleratorKeysEnabled = false;
            cw.SetVirtualHostNameToFolderMapping("mirra.local", Base.Ui, CoreWebView2HostResourceAccessKind.Allow);
            cw.WebMessageReceived += (_, e) => Mensagem(e.WebMessageAsJson);
            cw.Navigate("https://mirra.local/player.html");
        }
        catch (Exception e) { Base.Log("mini player: webview: " + e.Message); iniciando = false; }
    }

    void Mensagem(string json)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            var r = d.RootElement;
            string S(string c) => r.TryGetProperty(c, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            switch (S("tipo"))
            {
                case "pronto":
                    webPronto = true;
                    iniciando = false;
                    artesEnviadas.Clear();
                    EnviarLista();
                    break;
                case "altura":
                    if (r.TryGetProperty("h", out var h) && h.TryGetDouble(out var hv)) { alturaCss = Math.Max(60, (int)Math.Ceiling(hv)); if (painel.Visible) Posicionar(); }
                    break;
                case "esconder":
                    Esconder();
                    break;
                case "cmd":
                    {
                        string id = S("id"), a = S("a"), arg = S("arg");
                        if (id.Length > 0 && a.Length > 0) midia.Comando(id, a, arg.Length > 0 ? arg : null);
                        break;
                    }
            }
        }
        catch (Exception e) { Base.Log("mini player: " + e.Message); }
    }

    void EnviarLista()
    {
        if (!webPronto || web.CoreWebView2 == null) return;
        var novas = new JsonObject();
        var l = new JsonArray();
        void Arte(string? h)
        {
            if (h == null || artesEnviadas.Contains(h) || !artes.TryGetValue(h, out var b)) return;
            string mime = b.Length > 3 && b[0] == 0x89 && b[1] == 'P' ? "image/png" : b.Length > 2 && b[0] == 0xFF && b[1] == 0xD8 ? "image/jpeg"
                : b.Length > 11 && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' ? "image/webp" : "image/png";
            novas[h] = $"data:{mime};base64,{Convert.ToBase64String(b)}";
            artesEnviadas.Add(h);
        }
        foreach (var p in atual)
        {
            Arte(p.Art);
            var c = new JsonArray();
            foreach (var x in p.C)
            {
                Arte(x.I);
                var o = new JsonObject { ["a"] = x.A, ["n"] = x.N, ["b"] = Midia.B64Url(x.A) };
                if (x.I != null && artes.ContainsKey(x.I)) o["i"] = x.I;
                c.Add(o);
            }
            var j = new JsonObject
            {
                ["id"] = p.Id, ["app"] = p.App, ["ti"] = p.Ti, ["ar"] = p.Ar, ["al"] = p.Al,
                ["dur"] = p.Dur, ["pos"] = p.PosAgora, ["vel"] = p.Vel, ["st"] = p.St, ["a"] = p.Acoes, ["c"] = c,
            };
            if (p.Art != null && artes.ContainsKey(p.Art)) j["art"] = p.Art;
            l.Add(j);
        }
        var m = new JsonObject { ["tipo"] = "lista", ["l"] = l, ["artes"] = novas };
        try { web.CoreWebView2.PostWebMessageAsJson(m.ToJsonString()); } catch (Exception e) { Base.Log("mini player: envio: " + e.Message); }
    }

    void Alternar()
    {
        if (painel.Visible) { Esconder(); return; }
        // o clique no ícone tira o foco do painel antes (Deactivate): esse mesmo clique não reabre
        if (Environment.TickCount64 - escondidoEm < 300) return;
        if (atual.Count == 0) return;
        Posicionar();
        painel.Show();
        Frente.Trazer(painel);
        web.Focus();
        try { if (webPronto) web.CoreWebView2?.PostWebMessageAsJson("{\"tipo\":\"abrir\"}"); } catch { }
    }

    void Posicionar()
    {
        var tela = Screen.FromPoint(Cursor.Position);
        var area = tela.WorkingArea;
        float e = painel.DeviceDpi / 96f;
        int w = (int)Math.Round(LarguraCss * e), m = (int)Math.Round(MargemCss * e);
        int h = Math.Min((int)Math.Round(alturaCss * e), (int)(area.Height * 0.7));
        painel.Bounds = new Rectangle(area.Right - w - m, area.Bottom - h - m, w, h);
    }

    void Esconder()
    {
        if (!painel.Visible) return;
        escondidoEm = Environment.TickCount64;
        painel.Hide();
    }

    /// <summary>Nota musical clara num círculo escuro com borda na cor de destaque (mesma família do ícone do Mirra).</summary>
    static Icon CriarIcone(int tam)
    {
        using var bmp = new Bitmap(tam, tam);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            float s = tam / 32f;
            using var fundo = new SolidBrush(Color.FromArgb(13, 15, 20));
            using var borda = new Pen(Color.FromArgb(56, 189, 248), Math.Max(1.5f, 2 * s));
            using var nota = new SolidBrush(Color.FromArgb(56, 189, 248));
            g.FillEllipse(fundo, 2 * s, 2 * s, 28 * s, 28 * s);
            g.DrawEllipse(borda, 2 * s, 2 * s, 28 * s, 28 * s);
            // duas cabeças, hastes e barra
            g.FillEllipse(nota, 8.5f * s, 18.5f * s, 6.5f * s, 5f * s);
            g.FillEllipse(nota, 17.5f * s, 16.5f * s, 6.5f * s, 5f * s);
            g.FillRectangle(nota, 13.2f * s, 9.5f * s, 1.8f * s, 11.5f * s);
            g.FillRectangle(nota, 22.2f * s, 7.5f * s, 1.8f * s, 11.5f * s);
            using var barra = new GraphicsPath();
            barra.AddPolygon([new PointF(13.2f * s, 9.5f * s), new PointF(24f * s, 7.5f * s), new PointF(24f * s, 10.5f * s), new PointF(13.2f * s, 12.5f * s)]);
            g.FillPath(nota, barra);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    /// <summary>Teste: sem ícone na bandeja; mostra o painel fora da tela e salva a imagem (só para o --testar-midia).</summary>
    public bool SemIcone;

    public async Task<(int alturaCss, bool ok)> CapturarAsync(string png)
    {
        for (int i = 0; i < 100 && !webPronto; i++) await Task.Delay(100);
        if (!webPronto) return (0, false);
        await Task.Delay(800);
        painel.SemAtivar = true;
        painel.Bounds = new Rectangle(-32000, -32000, (int)Math.Round(LarguraCss * painel.DeviceDpi / 96f), (int)Math.Round(alturaCss * painel.DeviceDpi / 96f));
        painel.Show();
        web.CoreWebView2.PostWebMessageAsJson("{\"tipo\":\"abrir\"}");
        await Task.Delay(800);
        using (var f = File.Create(png)) await web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, f);
        painel.Hide();
        return (alturaCss, true);
    }

    public void Dispose()
    {
        descartado = true;
        icone.Visible = false;
        icone.Dispose();
        try { painel.Close(); painel.Dispose(); } catch { }
    }
}
