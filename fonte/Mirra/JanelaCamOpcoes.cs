using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

using static Mirra.Linux.Win32;

namespace Mirra;

/// <summary>
/// Painéis suspensos da webcam (ui\camera-opcoes.html, proposta C): Flash/Luz da tela, Exposição, Foco e Opções.
/// Janela pequena sem moldura que nasce embaixo do botão da faixa, dentro da janela da câmera; um por vez; o mesmo
/// botão, Esc ou clicar fora fecha. Recebe o estado da câmera e manda (chave, valor).
/// </summary>
sealed class JanelaCamOpcoes : IDisposable
{
    static readonly Color Fundo = Color.FromArgb(0x26, 0x26, 0x26); // folha da proposta E (rgba(30,30,30,.86) sobre a imagem)

    sealed class Popup : Form
    {
        protected override CreateParams CreateParams
        {
            get { var c = base.CreateParams; return c; } // sem sombra do Windows: a sombra (CSS do protótipo) vem desenhada na câmera
        }
        protected override bool ShowWithoutActivation => false;
        protected override bool EhFilha => true;
    }

    readonly Popup janela = new()
    {
        Text = "Câmera",
        FormBorderStyle = FormBorderStyle.None,
        ShowInTaskbar = false,
        StartPosition = FormStartPosition.Manual,
        BackColor = Fundo,
        Location = new Point(-32000, -32000),
    };
    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Fundo };
    readonly Form dono;
    readonly Func<JsonObject> estado;
    readonly Action<string, int> mudar;
    readonly Action fechou;
    readonly Func<Rectangle, Task<Bitmap?>> recortar;
    readonly Action<Rectangle> posicionou;
    readonly System.Windows.Forms.Timer relogioFundo = new() { Interval = 100 };
    bool fundoIndo;
    bool webPronto, iniciando;
    string enviado = "", painel = "opc";
    int alturaCss = 200;
    Rectangle area;
    TaskCompletionSource? pronto;


    public bool Visivel => janela.Visible && !fechando;

    public JanelaCamOpcoes(Form dono, Func<JsonObject> estado, Action<string, int> mudar, Action fechou,
        Func<Rectangle, Task<Bitmap?>> recortar, Action<Rectangle> posicionou)
    {
        this.dono = dono;
        this.estado = estado;
        this.mudar = mudar;
        this.fechou = fechou;
        this.recortar = recortar;
        this.posicionou = posicionou;
        relogioFundo.Tick += (_, _) => { if (janela.Visible) _ = EnviarFundoAsync(); else relogioFundo.Stop(); };
        janela.Controls.Add(web);
        janela.Deactivate += (_, _) => { if (janela.Visible && !janela.ContainsFocus) Esconder(); }; // clicar fora fecha
        // O Deactivate falha quando o foco está dentro do WebView2 ou a janela não chegou a ser ativada: além dele,
        // qualquer botão do mouse apertado fora da folha (em qualquer lugar da tela) fecha.
        relogioFora.Tick += (_, _) =>
        {
            if (!janela.Visible || fechando) { relogioFora.Stop(); return; }
            bool apertado = false;
            foreach (int vk in new[] { 0x01, 0x02, 0x04, 0x05, 0x06 }) if ((GetAsyncKeyState(vk) & 0x8000) != 0) apertado = true;
            bool novo = apertado && !foraAntes; // só um clique novo (o que abriu a folha ainda pode estar apertado)
            foraAntes = apertado;
            if (novo && !janela.Bounds.Contains(Cursor.Position)) Esconder();
        };
    }
    readonly System.Windows.Forms.Timer relogioFora = new() { Interval = 20 };
    int geracaoAbre;
    bool foraAntes;

    /// <summary>Liga o WebView2 antes do primeiro clique direito (a folha abre na hora).</summary>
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
            int escuro = 1, canto = 1, borda = unchecked((int)0xFFFFFFFE); // sem cantos nem borda do Windows (DWMWCP_DONOTROUND, DWMWA_COLOR_NONE): cantos de 24 px e borda vêm do HTML
            try { DwmSetWindowAttribute(janela.Handle, 20, ref escuro, sizeof(int)); } catch { }
            try { DwmSetWindowAttribute(janela.Handle, 33, ref canto, sizeof(int)); } catch { }
            try { DwmSetWindowAttribute(janela.Handle, 34, ref borda, sizeof(int)); } catch { }
            var env = await CoreWebView2Environment.CreateAsync(null, Base.WebViewDir);
            await web.EnsureCoreWebView2Async(env);
            var cw = web.CoreWebView2;
            cw.Settings.AreDefaultContextMenusEnabled = false;
            cw.Settings.IsStatusBarEnabled = false;
            cw.Settings.IsZoomControlEnabled = false;
            cw.Settings.AreBrowserAcceleratorKeysEnabled = false;
            cw.SetVirtualHostNameToFolderMapping("mirra.local", Base.Ui, CoreWebView2HostResourceAccessKind.Allow);
            cw.WebMessageReceived += (_, e) => Mensagem(e.WebMessageAsJson);
            cw.Navigate("https://mirra.local/camera-opcoes.html");
            await Task.WhenAny(pronto.Task, Task.Delay(8000));
        }
        catch (Exception e) { Base.Log("camera paineis: webview: " + e.Message); iniciando = false; }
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
                    iniciando = false;
                    enviado = "";
                    pronto?.TrySetResult();
                    Atualizar(true);
                    break;
                case "esconder": Esconder(); break;
                case "altura":
                    int h = r.GetProperty("h").GetInt32();
                    if (h != alturaCss) { alturaCss = h; if (janela.Visible) Posicionar(); }
                    break;
                case "opc": mudar(r.GetProperty("k").GetString() ?? "", r.GetProperty("v").GetInt32()); break;
                case "pasta": mudar("pasta", 0); break;
            }
        }
        catch (Exception e) { Base.Log("camera paineis: " + e.Message); }
    }

    /// <summary>Proposta E: a folha nasce no ponto do clique (centrada nele, embaixo dele), sempre dentro da janela da
    /// câmera (10 px de folga); 392 px deitada, 316 em pé. Se crescer além do fundo, sobe.</summary>
    public bool Retrato;
    void Posicionar()
    {
        float esc = dono.DeviceDpi / 96f;
        int m = (int)(10 * esc);
        int larg = Math.Min((int)((Retrato ? 316 : 392) * esc), area.Width - 2 * m);
        int alt = Math.Min((int)(alturaCss * esc), area.Height - 2 * m);
        int x = Math.Clamp(ponto.X - larg / 2, area.X + m, Math.Max(area.X + m, area.Right - m - larg));
        int y = Math.Clamp(ponto.Y, area.Y + m, Math.Max(area.Y + m, area.Bottom - m - alt));
        var b = new Rectangle(x, y, larg, Math.Max(80, alt));
        if (b == janela.Bounds) return;
        janela.Bounds = b;
        if (janela.Visible) { posicionou(b); _ = EnviarFundoAsync(); }
    }
    Point ponto;

    public async Task MostrarAsync(string qual, Point pontoTela, Rectangle janelaTela)
    {
        int minha = ++geracaoAbre; // cliques seguidos: só a última abertura segue (antes duas davam Show em dobro)
        try
        {
            await IniciarAsync();
            if (minha != geracaoAbre || janela.IsDisposed) return;
            if (fechando) { fechando = false; geracaoFecha++; janela.Hide(); } // reabrindo no meio do fechar: nasce de novo
            painel = qual; ponto = pontoTela; area = janelaTela;
            enviado = "";
            Atualizar(true);
            Posicionar();
            float esc = dono.DeviceDpi / 96f;
            int ox = (int)((ponto.X - janela.Left) / esc), oy = (int)((ponto.Y - janela.Top) / esc);
            if (webPronto) await web.CoreWebView2.ExecuteScriptAsync($"mostrar('{qual}', {ox}, {oy})");
            if (minha != geracaoAbre || janela.IsDisposed) return;
            Posicionar();
            if (!janela.Visible)
            {
                posicionou(janela.Bounds);
                await EnviarFundoAsync(); // o vidro já nasce com a imagem de trás (sem piscar cinza)
                if (minha != geracaoAbre || janela.IsDisposed) return;
                if (!janela.Visible) janela.Show(dono);
                relogioFundo.Start();
            }
            if (!relogioFora.Enabled) { foraAntes = true; relogioFora.Start(); }
            janela.Activate();
            if (webPronto) _ = web.CoreWebView2.ExecuteScriptAsync("abriu()");
        }
        catch (Exception e) { Base.Log("camera paineis: abrir: " + e.Message); }
    }

    /// <summary>Fecha como no protótipo: a folha some em 150 ms (encolhe para .86 e apaga) e só então a janela sai.</summary>
    public void Esconder()
    {
        if (!janela.Visible || fechando) return;
        fechando = true;
        relogioFundo.Stop(); relogioFora.Stop();
        fechou();
        int minha = ++geracaoFecha;
        if (webPronto) { try { _ = web.CoreWebView2.ExecuteScriptAsync("fechar()"); } catch { } }
        _ = Task.Delay(webPronto ? 160 : 0).ContinueWith(_ =>
        {
            if (minha != geracaoFecha || !fechando) return;
            fechando = false;
            janela.Hide();
            posicionou(Rectangle.Empty);
        }, TaskScheduler.FromCurrentSynchronizationContext());
        try { dono.Activate(); } catch { }
    }
    bool fechando;
    int geracaoFecha;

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
        catch (Exception e) { Base.Log("camera paineis: envio: " + e.Message); }
    }

    /// <summary>Fundo de vidro: a imagem da câmera atrás da folha (com folga para o desfoque das bordas) vai para o HTML,
    /// que a mostra nítida fora dos cantos curvos e desfocada (blur 24 + saturate 1,4, o backdrop-filter do protótipo)
    /// por baixo da cor rgba(30,30,30,.86). Atualiza a cada 100 ms enquanto aberta.</summary>
    async Task EnviarFundoAsync()
    {
        if (fundoIndo || !webPronto || web.CoreWebView2 == null) return;
        fundoIndo = true;
        try
        {
            float esc = dono.DeviceDpi / 96f;
            var jb = janela.Bounds;
            int m = (int)(32 * esc);
            var r = Rectangle.Intersect(Rectangle.Inflate(jb, m, m), area);
            if (r.Width < 4 || r.Height < 4) return;
            using var bmp = await recortar(r);
            if (bmp == null || web.CoreWebView2 == null) return;
            string url = await Task.Run(() =>
            {
                using var ms = new MemoryStream();
                var enc = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
                using var ps = new System.Drawing.Imaging.EncoderParameters(1);
                ps.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 88L);
                bmp.Save(ms, enc, ps);
                return "data:image/jpeg;base64," + Convert.ToBase64String(ms.GetBuffer(), 0, (int)ms.Length);
            });
            if (web.CoreWebView2 == null) return;
            var j = new JsonObject
            {
                ["fundo"] = url,
                ["fx"] = (r.X - jb.X) / esc, ["fy"] = (r.Y - jb.Y) / esc, ["fw"] = r.Width / esc, ["fh"] = r.Height / esc,
            };
            web.CoreWebView2.PostWebMessageAsJson(j.ToJsonString());
        }
        catch (Exception e) { Base.Log("camera paineis: fundo: " + e.Message); }
        finally { fundoIndo = false; }
    }

    public void Dispose()
    {
        geracaoAbre++;
        relogioFundo.Dispose(); relogioFora.Dispose();
        try { web.Dispose(); } catch { }
        try { janela.Dispose(); } catch { }
    }
}
