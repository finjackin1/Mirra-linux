using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

using static Mirra.Linux.Win32;

namespace Mirra;

/// <summary>
/// Central do Mirra (proposta B "Abas", 400x640): painel do botão direito no ícone da bandeja (ui\central.html),
/// no canto da área de trabalho; some ao clicar fora ou com Esc. Só mostra o que já funciona.
/// </summary>
sealed class PainelCentral : IDisposable
{
    const int LarguraCss = 400, AlturaCss = 640, MargemCss = 12;
    static readonly Color Fundo = Color.FromArgb(0x20, 0x20, 0x20); // SolidBackgroundFillColorBase (escuro) até a página pintar

    readonly Painel painel = new();
    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Fundo };
    // Player de mídia num cartão separado logo acima da Central, como o do Windows 11 (mesma página, ?cartao=1)
    const int VaoCss = 12;
    readonly Painel cartao = new() { SemAtivar = true, Text = "Player do Mirra" };
    readonly WebView2 webC = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Fundo };
    bool cartaoPronto;
    int alturaCartaoCss;
    string enviadoC = "";
    readonly Func<JsonObject> estado;
    readonly Action<JsonElement> comando;
    readonly System.Windows.Forms.Timer relogio = new() { Interval = 1000 };
    bool webPronto, iniciando, segurar;
    int tiques;
    /// <summary>A cada 2 s com o painel aberto (e ao abrir): hora de reler o celular.</summary>
    public Action? Reler;
    /// <summary>O painel acabou de sumir.</summary>
    public Action? Escondeu, Abriu;
    public bool Visivel => painel.Visible;
    /// <summary>Janela de Ajustes (engrenagem): recebe o mesmo estado e as mesmas mensagens que a Central.</summary>
    public JanelaAjustes? Ajustes;
    long escondidoEm;
    // Barra em cima da tela (como no Mac): abre logo abaixo dela, na direção do ícone clicado, e cresce para baixo
    const int MargemCimaCss = 6;
    bool deCima, doIcone; // doIcone: aberto pelo ícone com o efeito do KWin ligado (sai do ícone e volta para ele): sem o deslizar daqui
    Point? ancora;
    int alturaCss = AlturaCss; // a página manda a altura do conteúdo ("altura"); a janela cresce para cima
    string enviado = "";

    [StructLayout(LayoutKind.Sequential)] struct Margens { public int E, D, C, B; }

    /// <summary>
    /// Fundo acrílico como as Configurações rápidas do Windows 11 (DWMWA_SYSTEMBACKDROP_TYPE = DWMSBT_TRANSIENTWINDOW, Windows 11
    /// 22H2+, build 22621): a moldura do DWM cobre a janela toda e o WebView2 fica transparente. Sem suporte = fundo sólido.
    /// </summary>
    public static bool Acrilico { get; private set; }
    public bool QuerAcrilico = true;

    void AplicarAcrilico()
    {
        bool ok = false;
        if (QuerAcrilico)
        {
            try
            {
                int escuro = IconeBandeja.BarraEscura() ? 1 : 0, tipo = 3;
                DwmSetWindowAttribute(painel.Handle, 20, ref escuro, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE: tom do acrílico
                ok = DwmSetWindowAttribute(painel.Handle, 38, ref tipo, sizeof(int)) == 0;
            }
            catch { ok = false; }
        }
        if (!ok && Acrilico)
        {
            int nada = 1; // DWMSBT_NONE
            try { DwmSetWindowAttribute(painel.Handle, 38, ref nada, sizeof(int));  } catch { }
        }
        Acrilico = ok;
        painel.BackColor = ok ? Color.Black : Fundo; // preto na moldura estendida = transparente
        web.DefaultBackgroundColor = ok ? Color.Transparent : Fundo;
    }

    /// <summary>Tema ou opção mudou: reaplica (o tom do acrílico segue claro/escuro).</summary>
    public void RenovarAcrilico(bool quer) { QuerAcrilico = quer; if (painel.IsHandleCreated) AplicarAcrilico(); }

    /// <summary>"Efeitos de animação" do Windows (Acessibilidade): desligado = abre e fecha na hora.</summary>
    static bool ComAnimacao()
    {
        bool v = true;
        try { SystemParametersInfo(0x1042, 0, ref v, 0); } catch { } // SPI_GETCLIENTAREAANIMATION
        return v;
    }

    /// <summary>Como os painéis da barra de tarefas do Windows 11: a janela sobe saindo de uma linha invisível na base
    /// dela (perto da barra) e, ao fechar, desce para trás dessa linha. A janela anda e uma região corta o que passa da
    /// linha; no fim a região sai e o Windows volta a arredondar os cantos. Doc: learn.microsoft.com/windows/apps/design/signature-experiences/motion</summary>
    async Task Deslizar(Painel f, bool entrar)
    {
        int g = ++f.AnimGer;
        f.Animando = true;
        int ms = entrar ? 300 : 150;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            while (true)
            {
                if (g != f.AnimGer || !f.IsHandleCreated || !f.Visible) return;
                double t = Math.Min(1, sw.Elapsed.TotalMilliseconds / ms);
                // entrar: desacelera forte (Fluent "decelerate", cubic-bezier(0,0,0,1)); sair: acelera
                double p = entrar ? 1 - Math.Pow(1 - t, 4) : t * t * t;
                var r = f.Destino;
                int d = (int)Math.Round(r.Height * (entrar ? 1 - p : p));
                Quadro(f, r, d);
                if (t >= 1) break;
                if (DwmFlush() != 0) await Task.Delay(8); else await Task.Yield(); // um quadro por atualização da tela
            }
        }
        finally
        {
            if (g == f.AnimGer)
            {
                f.Animando = false;
                if (entrar && f.IsHandleCreated) { SetWindowRgn(f.Handle, IntPtr.Zero, true); if (f.Bounds != f.Destino) f.Bounds = f.Destino; }
            }
        }
    }

    /// <summary>Janela d px abaixo do destino, cortada na base do destino (cantos de cima redondos como os do Windows).</summary>
    void Quadro(Painel f, Rectangle r, int d)
    {
        bool aj = ajustando;
        ajustando = true;
        try
        {
            int raio = (int)Math.Round(16 * f.DeviceDpi / 96f) + 1; // 8 px de canto (DWMWCP_ROUND)
            IntPtr rgn = CreateRoundRectRgn(0, 0, r.Width + 1, r.Height + 1, raio, raio), corte = CreateRectRgn(0, 0, r.Width, Math.Max(0, r.Height - d));
            CombineRgn(rgn, rgn, corte, 1); // RGN_AND
            DeleteObject(corte);
            SetWindowRgn(f.Handle, rgn, true); // a janela fica dona da região
            SetWindowPos(f.Handle, IntPtr.Zero, r.X, r.Y + d, r.Width, r.Height, 0x0014); // SWP_NOZORDER | SWP_NOACTIVATE
        }
        finally { ajustando = aj; }
    }

    /// <summary>Mostra já escondida atrás da linha (sem piscar inteira) e sobe.</summary>
    void MostrarSubindo(Painel f, Rectangle destino)
    {
        f.Destino = destino;
        if (doIcone || !ComAnimacao() || destino.X < -30000 || destino.Height <= 0) { f.Show(); return; }
        f.AnimGer++;
        f.Animando = true;
        Quadro(f, destino, destino.Height);
        f.Show();
        _ = Deslizar(f, true);
    }

    /// <summary>O foco foi para a Central ou para o cartão do player: trocar entre os dois não fecha nada.</summary>
    bool FocoNosso()
    {
        var f = GetAncestor(GetForegroundWindow(), 2); // GA_ROOT
        return f != IntPtr.Zero && ((painel.IsHandleCreated && f == painel.Handle) || (cartao.IsHandleCreated && f == cartao.Handle));
    }

    /// <summary>Escala do monitor onde fica o ponto. Form.DeviceDpi antes de mostrar ainda é a do monitor anterior
    /// (dotnet/winforms#4854): no 1º clique em outro monitor o painel saía do tamanho errado.</summary>
    static float EscalaEm(Point p)
    {
        try { if (GetDpiForMonitor(MonitorFromPoint(p, 2), 0, out uint x, out _) == 0 && x > 0) return x / 96f; } catch { }
        return 1f;
    }

    sealed class Painel : Form
    {
        public Painel()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Fundo;
            Text = "Central do Mirra";
        }
        public bool SemAtivar;
        /// <summary>Subindo/descendo (Deslizar): a posição é da animação; Aplicar só guarda o alvo.</summary>
        public bool Animando;
        public int AnimGer;
        public Rectangle Destino;
        protected override bool ShowWithoutActivation => SemAtivar;
        protected override CreateParams CreateParams
        {
            get { var c = base.CreateParams; c.ExStyle |= 0x80; return c; } // WS_EX_TOOLWINDOW: fora do Alt+Tab
        }
    }

    public PainelCentral(Func<JsonObject> estado, Action<JsonElement> comando)
    {
        this.estado = estado;
        this.comando = comando;
        painel.Controls.Add(web);
        cartao.Controls.Add(webC);
        // o clique no cartão tira o foco da Central (e vice-versa): espera o Windows trocar e só fecha se saiu dos dois
        painel.Deactivate += (_, _) => painel.BeginInvoke(() => { if (!segurar && !FocoNosso()) Esconder(); });
        cartao.Deactivate += (_, _) => cartao.BeginInvoke(() => { if (!segurar && !FocoNosso()) Esconder(); });
        cartao.DpiChanged += (_, e) => { e.Cancel = true; PosicionarCartao(); };
        // o tamanho é sempre nosso: o Windows/WinForms reescalam a janela ao trocar de monitor (WM_DPICHANGED),
        // às vezes depois do Show; cancela isso e qualquer mudança fora de Aplicar volta para o alvo
        painel.DpiChanged += (_, e) => { e.Cancel = true; Corrigir("dpi " + e.DeviceDpiOld + "→" + e.DeviceDpiNew); };
        painel.SizeChanged += (_, _) => { if (!ajustando && painel.Visible && alvo != default && painel.Bounds != alvo) Corrigir("tamanho " + painel.Bounds); };
        relogio.Tick += (_, _) =>
        {
            Atualizar(); // posição dos players enquanto está aberto
            if (++tiques % 2 == 0) Reler?.Invoke();
        };
    }

    public async Task IniciarAsync()
    {
        if (webPronto || iniciando) return;
        iniciando = true;
        try
        {
            _ = painel.Handle;
            _ = web.Handle;
            int pref = 2; // DWMWCP_ROUND
            try { DwmSetWindowAttribute(painel.Handle, 33, ref pref, sizeof(int)); } catch { }
            int sem = 1; // DWMWA_TRANSITIONS_FORCEDISABLED: sem o esmaecer padrão do Windows por cima da subida
            try { DwmSetWindowAttribute(painel.Handle, 3, ref sem, sizeof(int)); } catch { }
            AplicarAcrilico();
            var env = await CoreWebView2Environment.CreateAsync(null, Base.WebViewDir);
            await web.EnsureCoreWebView2Async(env);
            // a escala do conteúdo é nossa: sozinho o WebView2 leva alguns ms para notar o monitor novo e a página
            // aparecia gigante no 1º clique em outro monitor (ShouldDetectMonitorScaleChanges / RasterizationScale)
            if (Controlador is { } ctl)
            {
                ctl.ShouldDetectMonitorScaleChanges = false;
                var b = painel.Bounds;
                if (b.X > -30000) Escalar(EscalaEm(new Point(b.X + b.Width / 2, b.Bottom - 1)));
            }
            var cw = web.CoreWebView2;
            cw.Settings.AreDefaultContextMenusEnabled = false;
            cw.Settings.IsStatusBarEnabled = false;
            cw.Settings.IsZoomControlEnabled = false;
            cw.Settings.AreBrowserAcceleratorKeysEnabled = false;
            cw.SetVirtualHostNameToFolderMapping("mirra.local", Base.Ui, CoreWebView2HostResourceAccessKind.Allow);
            cw.WebMessageReceived += (_, e) =>
            {
                // arquivos soltos no painel chegam como objetos; viram uma mensagem com os caminhos
                if (e.AdditionalObjects is { Count: > 0 } soltos)
                {
                    var caminhos = soltos.OfType<CoreWebView2File>().Select(x => (JsonNode?)JsonValue.Create(x.Path)).ToArray();
                    Mensagem(new JsonObject { ["tipo"] = "arquivos", ["caminhos"] = new JsonArray(caminhos) }.ToJsonString());
                }
                else Mensagem(e.WebMessageAsJson);
            };
            cw.Navigate("https://mirra.local/central.html");
            _ = IniciarCartaoAsync(env);
        }
        catch (Exception e) { Base.Log("central: webview: " + e.Message); iniciando = false; }
    }

    async Task IniciarCartaoAsync(CoreWebView2Environment env)
    {
        try
        {
            _ = cartao.Handle;
            _ = webC.Handle;
            int pref = 2; // DWMWCP_ROUND
            try { DwmSetWindowAttribute(cartao.Handle, 33, ref pref, sizeof(int)); } catch { }
            int sem = 1;
            try { DwmSetWindowAttribute(cartao.Handle, 3, ref sem, sizeof(int)); } catch { }
            await webC.EnsureCoreWebView2Async(env);
            if (CampoCtl?.GetValue(webC) is CoreWebView2Controller ctl) ctl.ShouldDetectMonitorScaleChanges = false;
            var cw = webC.CoreWebView2;
            cw.Settings.AreDefaultContextMenusEnabled = false;
            cw.Settings.IsStatusBarEnabled = false;
            cw.Settings.IsZoomControlEnabled = false;
            cw.Settings.AreBrowserAcceleratorKeysEnabled = false;
            cw.WebMessageReceived += (_, e) => MensagemCartao(e.WebMessageAsJson);
            cw.Navigate("https://mirra.local/central.html?cartao=1");
        }
        catch (Exception e) { Base.Log("central: cartão do player: " + e.Message); }
    }

    void MensagemCartao(string json)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            var r = d.RootElement;
            switch (r.GetProperty("tipo").GetString())
            {
                case "pronto":
                    cartaoPronto = true;
                    enviadoC = "";
                    Atualizar();
                    break;
                case "altura":
                    alturaCartaoCss = Math.Clamp(r.GetProperty("h").GetInt32(), 0, AlturaCss);
                    AtualizarCartao();
                    break;
                case "esconder":
                    Esconder();
                    break;
                default:
                    Mensagem(json); // botões do player: o mesmo caminho da Central
                    break;
            }
        }
        catch (Exception e) { Base.Log("central: cartão: " + e.Message); }
    }

    /// <summary>Cartão aparece só com a Central aberta e algum player tocando no celular.</summary>
    void AtualizarCartao(JsonObject? est = null)
    {
        if (!cartao.IsHandleCreated) return;
        bool tem = (est ?? estado())["players"] is JsonArray a && a.Count > 0;
        bool quer = painel.Visible && cartaoPronto && tem && alturaCartaoCss > 0;
        if (quer)
        {
            PosicionarCartao();
            if (!cartao.Visible) { MostrarSubindo(cartao, cartao.Destino); PosicionarCartao(); }
        }
        else if (cartao.Visible && !fechando) { cartao.Hide(); Restaurar(cartao); }
    }

    /// <summary>Mesma largura da Central, 12 px acima dela.</summary>
    void PosicionarCartao()
    {
        if (!cartao.IsHandleCreated) return;
        var b = alvo != default ? alvo : painel.Bounds;
        if (b.Width <= 0) return;
        float e = b.X > -30000 ? EscalaEm(new Point(b.X + b.Width / 2, b.Bottom - 1)) : painel.DeviceDpi / 96f;
        int h = (int)Math.Round(Math.Max(1, alturaCartaoCss) * e), vao = (int)Math.Round(VaoCss * e);
        if (b.X > -30000) h = Math.Min(h, Math.Max(1, b.Top - vao - Screen.FromRectangle(b).WorkingArea.Top));
        if (deCima && b.X > -30000) h = Math.Min((int)Math.Round(Math.Max(1, alturaCartaoCss) * e), Math.Max(1, Screen.FromRectangle(b).WorkingArea.Bottom - b.Bottom - vao));
        var r = new Rectangle(b.X, deCima ? b.Bottom + vao : b.Top - vao - h, b.Width, h);
        cartao.Destino = r;
        if (!cartao.Animando && cartao.Bounds != r) cartao.Bounds = r;
        try { if (CampoCtl?.GetValue(webC) is CoreWebView2Controller c && Math.Abs(c.RasterizationScale - e) > 0.001) c.RasterizationScale = e; } catch { }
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
                    Atualizar();
                    break;
                case "altura":
                    alturaCss = Math.Clamp(r.GetProperty("h").GetInt32(), 200, AlturaCss);
                    if (painel.Visible) Redimensionar();
                    break;
                case "esconder":
                    Esconder();
                    break;
                case "ajustes":
                    string? pag = r.TryGetProperty("pagina", out var pg) && pg.ValueKind == JsonValueKind.String ? pg.GetString() : null;
                    if (Ajustes is { Visivel: true } && pag == null) { Ajustes.Esconder(); break; } // a mesma engrenagem fecha
                    Esconder();
                    Ajustes?.Alternar(pag ?? "");
                    break;
                default:
                    comando(r.Clone());
                    break;
            }
        }
        catch (Exception e) { Base.Log("central: " + e.Message); }
    }

    public void Atualizar()
    {
        Ajustes?.Atualizar();
        if (!webPronto || web.CoreWebView2 == null || !painel.Visible) return;
        try
        {
            var est = estado();
            string j = est.ToJsonString();
            if (cartaoPronto && webC.CoreWebView2 != null && j != enviadoC) { enviadoC = j; webC.CoreWebView2.PostWebMessageAsJson(j); }
            AtualizarCartao(est);
            if (j == enviado) return;
            enviado = j;
            web.CoreWebView2.PostWebMessageAsJson(j);
        }
        catch (Exception e) { Base.Log("central: envio: " + e.Message); }
    }

    bool abrindo;

    /// <summary>Prepara o painel escondido (sem nada na tela) para o 1º clique já abrir pronto.</summary>
    public async Task PrepararAsync()
    {
        await IniciarAsync();
        if (!painel.Visible) { Posicionar(Screen.FromPoint(Cursor.Position).WorkingArea); Memoria(true); }
    }

    public async void Alternar()
    {
        if (painel.Visible) { Esconder(); return; }
        // o clique no ícone tira o foco do painel antes (Deactivate): esse mesmo clique não reabre
        if (Environment.TickCount64 - escondidoEm < 300 || abrindo) return;
        abrindo = true;
        try { await AbrirAsync(); }
        catch (Exception e) { Base.Log("central: abrir: " + e.Message); }
        finally { abrindo = false; }
    }

    /// <summary>Só mostra depois de saber a altura certa: com a janela ainda escondida, pinta o estado e mede a página
    /// (o layout funciona escondido); assim nunca aparece com o tamanho antigo e depois encolhe.</summary>
    async Task AbrirAsync()
    {
        var cursor = Cursor.Position;
        _ = IniciarAsync();
        for (int i = 0; i < 50 && !webPronto; i++) await Task.Delay(100);
        var tela = Screen.FromPoint(cursor);
        var area = tela.WorkingArea;
        // clique numa barra, em cima ou embaixo: abre na direção do ícone
        ancora = tela.Bounds.Contains(cursor) && (cursor.Y < area.Top || cursor.Y >= area.Bottom) ? cursor : null;
        doIcone = ancora != null && Mirra.Linux.N.mq_efeito_icone() != 0;
        Posicionar(area); // largura e escala certas antes de medir (a página sempre tem 400 px de CSS)
        enviado = "";
        if (webPronto && web.CoreWebView2 != null)
        {
            try
            {
                string j = estado().ToJsonString();
                enviado = j;
                string r = await web.CoreWebView2.ExecuteScriptAsync($"painel.classList.add('sem-anim');pintar({j});medir();altEnv");
                if (int.TryParse(r, out int h) && h > 0) alturaCss = Math.Clamp(h, 200, AlturaCss);
            }
            catch (Exception e) { Base.Log("central: medir: " + e.Message); }
        }
        if (painel.Visible) { LiberarAnimacoes(); return; }
        Posicionar(area);
        MostrarSubindo(painel, alvo); // sobe da barra de tarefas, como os painéis do Windows 11
        Posicionar(area); // se o Windows reescalou ao entrar no monitor (WM_DPICHANGED), volta ao tamanho certo
        Corrigir("depois de abrir"); // e de novo quando as mensagens do Show terminarem
        LiberarAnimacoes();
        if (Math.Abs(painel.DeviceDpi / 96f - EscalaEm(Cursor.Position)) > 0.01f)
            Base.Log($"central: abriu com dpi da janela {painel.DeviceDpi}, monitor {EscalaEm(Cursor.Position) * 96}");
        Frente.Trazer(painel);
        web.Focus();
        Atualizar();
        relogio.Start();
        Memoria(false);
        Abriu?.Invoke();
        Reler?.Invoke();
    }

    /// <summary>Canto de baixo à direita da área de trabalho, no tamanho da escala desse monitor.</summary>
    void Posicionar(Rectangle area)
    {
        float e = EscalaEm(new Point(area.Right - 1, area.Bottom - 1));
        int w = (int)Math.Round(LarguraCss * e), m = (int)Math.Round(MargemCss * e);
        int h = Math.Min((int)Math.Round(alturaCss * e), area.Height - 2 * m);
        var tela = Screen.FromRectangle(area).Bounds;
        // com barra nos dois lados (painel e dock), vale a do clique
        painel.DeCima = cartao.DeCima = deCima = area.Top > tela.Top + 3 && !(ancora is { } a && tela.Contains(a) && a.Y >= area.Bottom);
        int x = area.Right - w - m, mc = (int)Math.Round(MargemCimaCss * e);
        if (ancora is { } p && tela.Contains(p)) x = Math.Max(area.Left + m, Math.Min(p.X - w / 2, x));
        Aplicar(new Rectangle(x, deCima ? area.Top + mc : area.Bottom - h - m, w, h));
        Escalar(e);
    }

    // o WinForms WebView2 não expõe o controlador; o campo existe no pacote 1.0.3537.50 (se sumir, nada muda)
    static readonly System.Reflection.FieldInfo? CampoCtl = typeof(WebView2).GetField("_coreWebView2Controller",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
    CoreWebView2Controller? Controlador => CampoCtl?.GetValue(web) as CoreWebView2Controller;

    void Escalar(float e)
    {
        try
        {
            if (Controlador is { } c && Math.Abs(c.RasterizationScale - e) > 0.001)
            {
                c.RasterizationScale = e;
                Base.Log($"central: escala do conteúdo → {e}");
            }
        }
        catch (Exception x) { Base.Log("central: escala: " + x.Message); }
    }

    Rectangle alvo;
    bool ajustando, corrigindo;
    void Aplicar(Rectangle r)
    {
        alvo = r;
        painel.Destino = r;
        if (cartao.Visible) PosicionarCartao(); // o cartão acompanha a Central quando ela cresce ou encolhe
        if (painel.Animando || painel.Bounds == r) return; // subindo: a animação vai até o alvo novo
        ajustando = true;
        try { painel.Bounds = r; } finally { ajustando = false; }
    }

    /// <summary>Volta ao tamanho certo do monitor onde o painel está (depois da mensagem atual terminar).</summary>
    void Corrigir(string motivo)
    {
        if (corrigindo || alvo == default || !painel.IsHandleCreated) return;
        corrigindo = true;
        painel.BeginInvoke(() =>
        {
            corrigindo = false;
            if (!painel.Visible || alvo.X < -30000) return;
            var antes = painel.Bounds;
            Posicionar(Screen.FromRectangle(alvo).WorkingArea);
            if (painel.Bounds != antes) Base.Log($"central: tamanho corrigido ({motivo}): {antes} → {painel.Bounds}");
        });
    }

    /// <summary>Nova altura com a base no mesmo lugar (perto da barra de tarefas).</summary>
    void Redimensionar()
    {
        var b = painel.Bounds;
        float e = b.X > -30000 ? EscalaEm(new Point(b.X + b.Width / 2, b.Bottom - 1)) : painel.DeviceDpi / 96f;
        int h = (int)Math.Round(alturaCss * e);
        if (b.X > -30000)
        {
            var area = Screen.FromRectangle(b).WorkingArea;
            h = Math.Min(h, area.Height - 2 * (int)Math.Round(MargemCss * e));
        }
        if (h != b.Height) Aplicar(new Rectangle(b.X, deCima ? b.Y : b.Bottom - h, b.Width, h));
    }

    public void Enviar(JsonObject m)
    {
        Ajustes?.Enviar(m);
        try { if (webPronto) web.CoreWebView2?.PostWebMessageAsJson(m.ToJsonString()); }
        catch (Exception e) { Base.Log("central: envio: " + e.Message); }
    }

    /// <summary>Janela de escolher arquivo sem o painel sumir por perder o foco.</summary>
    public string[] EscolherArquivos()
    {
        segurar = true;
        try
        {
            using var d = new OpenFileDialog { Multiselect = true, Title = "Enviar ao celular" };
            return d.ShowDialog(painel) == DialogResult.OK ? d.FileNames : [];
        }
        finally { segurar = false; }
    }

    public void Esconder()
    {
        if (!painel.Visible || fechando) return;
        escondidoEm = Environment.TickCount64;
        relogio.Stop();
        enviadoC = ""; // ao reabrir, o cartão recebe o estado de novo
        if (!doIcone && ComAnimacao() && painel.Bounds.X > -30000) { _ = DescerESumir(); return; }
        Sumir();
    }

    bool fechando;
    /// <summary>Desce para trás da barra (150 ms, acelerando) e some; o cartão desce junto.</summary>
    async Task DescerESumir()
    {
        fechando = true;
        try { await Task.WhenAll(cartao.Visible ? [Deslizar(painel, false), Deslizar(cartao, false)] : new[] { Deslizar(painel, false) }); }
        catch (Exception e) { Base.Log("central: fechar: " + e.Message); }
        finally { fechando = false; Sumir(); }
    }

    /// <summary>Escondida: os dois WebView2 soltam memória (MemoryUsageTargetLevel.Low) e a página continua pronta.</summary>
    void Memoria(bool baixa)
    {
        var n = baixa ? CoreWebView2MemoryUsageTargetLevel.Low : CoreWebView2MemoryUsageTargetLevel.Normal;
        try { if (webPronto && web.CoreWebView2 != null) web.CoreWebView2.MemoryUsageTargetLevel = n; } catch { }
        try { if (cartaoPronto && webC.CoreWebView2 != null) webC.CoreWebView2.MemoryUsageTargetLevel = n; } catch { }
    }

    void Sumir()
    {
        if (cartao.Visible) cartao.Hide();
        Restaurar(cartao);
        painel.Hide();
        Restaurar(painel);
        Memoria(true);
        Escondeu?.Invoke();
    }

    /// <summary>Escondida: sem região e no lugar certo (a próxima abertura sem animação já sai inteira).</summary>
    void Restaurar(Painel f)
    {
        f.AnimGer++;
        f.Animando = false;
        if (!f.IsHandleCreated) return;
        SetWindowRgn(f.Handle, IntPtr.Zero, false);
        if (f.Destino != default && f.Bounds != f.Destino) { ajustando = true; try { f.Bounds = f.Destino; } finally { ajustando = false; } }
    }

    /// <summary>Tira o 'sem-anim' posto para medir escondido. Antes só o visibilitychange da página tirava, e ele nem
    /// sempre dispara (voltar das opções, Esc no editar): as animações das camadas paravam de vez.</summary>
    void LiberarAnimacoes()
    {
        try { if (webPronto && web.CoreWebView2 != null) _ = web.CoreWebView2.ExecuteScriptAsync("requestAnimationFrame(()=>painel.classList.remove('sem-anim'))"); }
        catch { }
    }

    /// <summary>Teste fora da tela: mostra em -32000 e grava uma imagem de cada aba.</summary>
    public async Task<bool> CapturarAsync(string pasta)
    {
        painel.SemAtivar = true;
        await IniciarAsync();
        for (int i = 0; i < 100 && !webPronto; i++) await Task.Delay(100);
        if (!webPronto) return false;
        painel.Bounds = new Rectangle(-32000, -32000, (int)Math.Round(LarguraCss * painel.DeviceDpi / 96f), (int)Math.Round(alturaCss * painel.DeviceDpi / 96f));
        Directory.CreateDirectory(pasta);
        // confere a medição com a janela escondida (o que AbrirAsync usa) contra a medição já visível
        string escondido = await web.CoreWebView2.ExecuteScriptAsync($"painel.classList.add('sem-anim');pintar({estado().ToJsonString()});medir();altEnv");
        painel.Show();
        Atualizar();
        await Task.Delay(900);
        string visivel = await web.CoreWebView2.ExecuteScriptAsync("medir();altEnv");
        File.WriteAllText(Path.Combine(pasta, "central-altura.txt"), $"escondido={escondido} visivel={visivel}");
        foreach (var aba in new[] { "celular", "mirra", "apps" }.Select((n, i) => (n, i)))
        {
            await web.CoreWebView2.ExecuteScriptAsync($"aba({aba.i})");
            await Task.Delay(900);
            using var f = File.Create(Path.Combine(pasta, $"central-{aba.n}.png"));
            await web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, f);
        }
        // telas de celulares pareados e do QR code (o PNG de verdade, gerado agora)
        string qr = "data:image/png;base64," + Convert.ToBase64String(Pareamento.NovoQr());
        Pareamento.CancelarQr();
        foreach (var (n, js) in new[] { ("detalhes", "aba(0);document.body.classList.add('tec');painel.querySelector('.qs-pag .tl').focus();const s=painel.querySelector('.sl');s.classList.add('roda');s.querySelector('.sl-b').dataset.v=getComputedStyle(s).getPropertyValue('--p')"), ("celulares", "aba(0);telaCelulares()"), ("qr", $"telaQr();painel.querySelector('[data-qr-cod]').innerHTML='<img src=\"{qr}\">'") })
        {
            await web.CoreWebView2.ExecuteScriptAsync(js);
            await Task.Delay(700);
            using var f = File.Create(Path.Combine(pasta, $"central-{n}.png"));
            await web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, f);
        }
        painel.Hide();
        return true;
    }

    public void Dispose()
    {
        relogio.Dispose();
        try { painel.Close(); painel.Dispose(); } catch { }
        try { cartao.Close(); cartao.Dispose(); } catch { }
    }
}
