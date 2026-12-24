using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

using static Mirra.Linux.Win32;

namespace Mirra;

/// <summary>
/// Ajustes do Mirra (ui\ajustes.html): janela própria no jeito das Configurações do Windows 11 (painel de navegação à
/// esquerda, páginas com cartões à direita). Aberta pela engrenagem da Central; a mesma engrenagem fecha. Recebe o mesmo
/// estado e manda os mesmos comandos da Central. Fechar só esconde (reabre na hora).
/// </summary>
sealed class JanelaAjustes : IDisposable
{
    const int LarguraCss = 1000, AlturaCss = 680;
    static readonly Color Fundo = Color.FromArgb(0x20, 0x20, 0x20);

    readonly Form janela = new()
    {
        Text = "Ajustes do Mirra",
        FormBorderStyle = FormBorderStyle.FixedSingle,
        MaximizeBox = false,
        StartPosition = FormStartPosition.Manual,
        BackColor = Fundo,
        Icon = Base.CriarIconeMarca(32),
        Location = new Point(-32000, -32000),
    };
    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Fundo };
    readonly Func<JsonObject> estado;
    readonly Action<JsonElement> comando;
    bool webPronto, iniciando, posicionada;
    string enviado = "";
    TaskCompletionSource? pronto;


    public bool Visivel => janela.Visible && janela.WindowState != FormWindowState.Minimized;

    public JanelaAjustes(Func<JsonObject> estado, Action<JsonElement> comando)
    {
        this.estado = estado;
        this.comando = comando;
        janela.Controls.Add(web);
        janela.FormClosing += (_, e) =>
        {
            if (e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            Esconder();
        };
    }

    void Tema()
    {
        int escuro = IconeBandeja.BarraEscura() ? 1 : 0, mica = 2; // DWMWA_USE_IMMERSIVE_DARK_MODE, DWMWA_SYSTEMBACKDROP_TYPE = Mica
        try { DwmSetWindowAttribute(janela.Handle, 20, ref escuro, sizeof(int)); } catch { }
        try { DwmSetWindowAttribute(janela.Handle, 38, ref mica, sizeof(int)); } catch { }
        var c = escuro == 1 ? Fundo : Color.FromArgb(0xF3, 0xF3, 0xF3);
        janela.BackColor = c;
        web.DefaultBackgroundColor = c;
    }

    /// <summary>Logo depois que o Mirra abre: carrega a página escondida, para o 1º clique na engrenagem só mostrar.</summary>
    public Task PrepararAsync() => IniciarAsync();

    async Task IniciarAsync()
    {
        if (webPronto) return;
        if (iniciando) { if (pronto != null) await pronto.Task; return; }
        iniciando = true;
        pronto = new TaskCompletionSource();
        try
        {
            _ = janela.Handle;
            _ = web.Handle;
            Tema();
            var env = await CoreWebView2Environment.CreateAsync(null, Base.WebViewDir);
            await web.EnsureCoreWebView2Async(env);
            var cw = web.CoreWebView2;
            cw.Settings.AreDefaultContextMenusEnabled = false;
            cw.Settings.IsStatusBarEnabled = false;
            cw.Settings.IsZoomControlEnabled = false;
            cw.Settings.AreBrowserAcceleratorKeysEnabled = false;
            cw.SetVirtualHostNameToFolderMapping("mirra.local", Base.Ui, CoreWebView2HostResourceAccessKind.Allow);
            cw.WebMessageReceived += (_, e) => Mensagem(e.WebMessageAsJson);
            cw.Navigate("https://mirra.local/ajustes.html");
            await Task.WhenAny(pronto.Task, Task.Delay(8000));
        }
        catch (Exception e) { Base.Log("ajustes: webview: " + e.Message); iniciando = false; }
    }

    void Mensagem(string json)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            var r = d.RootElement;
            switch (r.GetProperty("tipo").GetString())
            {
                case "pronto":
                    webPronto = true;
                    if (!janela.Visible) Memoria(true);
                    iniciando = false;
                    enviado = "";
                    pronto?.TrySetResult();
                    Atualizar();
                    break;
                case "esconder":
                    Esconder();
                    break;
                default:
                    comando(r.Clone());
                    break;
            }
        }
        catch (Exception e) { Base.Log("ajustes: " + e.Message); }
    }

    /// <summary>A engrenagem da Central: abre; se já está aberta (e sem pedido de página), fecha.</summary>
    public void Alternar(string? pagina = null)
    {
        if (Visivel && pagina == null) { Esconder(); return; }
        _ = MostrarAsync(pagina);
    }

    public async Task MostrarAsync(string? pagina = null)
    {
        try
        {
            await IniciarAsync();
            if (!posicionada || !janela.Visible)
            {
                // tamanho fixo na escala do monitor do mouse, no meio da área de trabalho dele
                var p = Cursor.Position;
                float esc = 1f;
                try { if (GetDpiForMonitor(MonitorFromPoint(p, 2), 0, out uint x, out _) == 0 && x > 0) esc = x / 96f; } catch { }
                var area = Screen.FromPoint(p).WorkingArea;
                janela.ClientSize = new Size((int)(LarguraCss * esc), (int)(AlturaCss * esc));
                janela.Location = new Point(area.X + (area.Width - janela.Width) / 2, area.Y + Math.Max(0, (area.Height - janela.Height) / 2));
                posicionada = true;
            }
            Tema();
            enviado = "";
            Atualizar(forcar: true);
            if (pagina != null && webPronto) await web.CoreWebView2.ExecuteScriptAsync($"ir({JsonSerializer.Serialize(pagina)})");
            if (janela.WindowState == FormWindowState.Minimized) janela.WindowState = FormWindowState.Normal;
            Memoria(false);
            if (!janela.Visible) janela.Show();
            janela.Activate();
        }
        catch (Exception e) { Base.Log("ajustes: abrir: " + e.Message); }
    }

    /// <summary>Escondida: o WebView2 solta memória (MemoryUsageTargetLevel.Low) sem perder a página; aberta: normal.</summary>
    void Memoria(bool baixa)
    {
        try { if (webPronto && web.CoreWebView2 != null) web.CoreWebView2.MemoryUsageTargetLevel = baixa ? CoreWebView2MemoryUsageTargetLevel.Low : CoreWebView2MemoryUsageTargetLevel.Normal; }
        catch { }
    }

    public void Esconder()
    {
        if (!janela.Visible) return;
        janela.Hide();
        try { if (webPronto) _ = web.CoreWebView2.ExecuteScriptAsync("fechou()"); } catch { }
        Memoria(true);
    }

    public void Atualizar(bool forcar = false)
    {
        if (!webPronto || web.CoreWebView2 == null || (!forcar && !janela.Visible)) return;
        try
        {
            string j = estado().ToJsonString();
            if (j == enviado) return;
            enviado = j;
            web.CoreWebView2.PostWebMessageAsJson(j);
        }
        catch (Exception e) { Base.Log("ajustes: envio: " + e.Message); }
    }

    public void Enviar(JsonObject m)
    {
        try { if (webPronto) web.CoreWebView2?.PostWebMessageAsJson(m.ToJsonString()); }
        catch (Exception e) { Base.Log("ajustes: envio: " + e.Message); }
    }

    public void Dispose()
    {
        try { web.Dispose(); } catch { }
        try { janela.Dispose(); } catch { }
    }
}
