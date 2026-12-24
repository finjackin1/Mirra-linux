using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

using static Mirra.Linux.Win32;

namespace Mirra;

/// <summary>Janela nativa do Windows para um app do celular: vídeo pela placa (VideoGpu), som (SomApp), toque e teclado.</summary>
sealed partial class JanelaApp : Form
{
    // Galaxy S26 Ultra: tela 1440×3120 (73,4 × 159,1 mm), raio dos cantos ~110 px de 1440.
    const double ULTRA_LARG = 1440, ULTRA_ALT = 3120;
    const float ULTRA_RAIO_REL = 110f / 1440f;
    // Altura padrão = fração da altura do monitor (mesmo espaço em qualquer monitor, pedido dele 21/nov)
    const double FRACAO_MONITOR = 0.66;
    // Moldura visível em volta da tela (pedido dele 24/12): em cima move, os outros lados e os cantos redimensionam
    int MolduraLado => telaCheia ? 0 : (int)Math.Round(DeviceDpi / 96.0 * 6);
    int MolduraTopo => telaCheia ? 0 : (int)Math.Round(DeviceDpi / 96.0 * 18);
    protected override Rectangle AreaConteudo => new(MolduraLado, MolduraTopo, Math.Max(1, ClientSize.Width - 2 * MolduraLado), Math.Max(1, ClientSize.Height - MolduraTopo - MolduraLado));
    void PorMoldura() { if (gpu != null) { gpu.MolduraLado = MolduraLado; gpu.MolduraTopo = MolduraTopo; } }
    protected override void MouseNaMoldura(int ht) { if (gpu == null) return; gpu.SobreAlca = ht == HTCAPTION; gpu.SobreBorda = ht != 0; gpu.Redesenhar(); }
    const int HTCAPTION = 2;
    static readonly Color CorMoldura = Color.FromArgb(20, 24, 33);
    static readonly List<JanelaApp> abertas = new();
    static readonly long Seg = System.Diagnostics.Stopwatch.Frequency;

    readonly string pkg, nomeApp;
    readonly PonteAndroid ponte;
    readonly PainelVideo painelVideo;
    readonly bool teste;
    Bitmap? iconeGrande; // vai para o VideoGpu (cortina)
    // Rotação pedida pelo app (Surface.ROTATION_*): o conteúdo chega girado no quadro fixo; ímpar = janela deitada
    volatile int rotacao;
    bool Deitada => (rotacao & 1) == 1;
    // Espelhamento da tela inteira ("@tela"): a tela espelho muda de formato quando o celular gira, então a imagem
    // já chega em pé (sem girar no PC) e as coordenadas são as do vídeo
    bool Espelho => pkg == "@tela";
    /// <summary>Espelho: 1 = som no PC, 4 = apagar a tela do celular, 8 = bloquear o celular ao fechar (menu do botão Espelhar).</summary>
    internal int ModoEspelho = 4 | 8;

    // Webcam ("@camera", pedido dele 20/12): janela = prévia do que a chamada vê (paisagem 16:9 ou retrato 9:16), com
    // barra de controles por cima (JanelaApp.Camera.cs). O vídeo também vai para a câmera virtual "Mirra" do Windows.
    bool Camera => pkg == "@camera";
    const int TAXA_CAMERA = 18_000_000; // vídeo menos comprimido: a pele e o cabelo chegam inteiros para a limpeza (o celular baixa sozinho se a rede não der conta)
    const double FRACAO_CAMERA = 0.42, FRACAO_CAMERA_RETRATO = 0.62;
    double LargRef => Camera ? (CamRetrato ? 1080 : 1920) : ULTRA_LARG;
    double AltRef => Camera ? (CamRetrato ? 1920 : 1080) : ULTRA_ALT;
    float RaioRel => Camera ? 0.025f : ULTRA_RAIO_REL;
    /// <summary>Opções da webcam (salvas em opc): zoom no rosto e livre 0..100, seguir rosto, limite de nitidez,
    /// traseira, posição do rosto -100..100, giro extra 0..3, espelho (-1 automático), retrato.</summary>
    internal int CamZoom = 50, CamZoomL, CamPosX, CamPosY, CamGiro, CamEspelho = 1;
    internal bool CamAuto = true, CamLimite = true, CamTraseira, CamRetrato, CamQr = true;
    // Último pacote 12 do celular: recorte e rostos (em pé, 0..1)
    volatile bool camTudo;
    int camSeguido = -1, camPedido = -1;
    RectangleF camRecorte = new(0, 0, 1, 1);
    (int Id, RectangleF R)[] camRostos = [];

    TcpSeguro? cliente;
    CanalSeguro? fluxo;
    VideoGpu? gpu;
    SomApp? som;
    VideoUdp? udp;
    volatile bool ativo = true;
    // Conexão sem queda (26ª parte): o motor dá um token à sessão; se a ligação cair (Wi-Fi) ou surgir caminho melhor
    // (cabo), outra ligação manda RETOMAR <token> e a janela continua com o último quadro enquanto isso.
    ulong tokenSessao;
    int geracao, reconectando;
    long tUltimoByte = Environment.TickCount64;
    bool camLogPedido;
    long tUltimoVivo;
    [DllImport("libc")] static extern int malloc_trim(nint sobra);
    static int enxugando;
    /// <summary>Devolve ao PC a memória que sobrou da abertura ou de uma janela de vídeo. Só com nenhuma janela aberta (a pausa não aparece).</summary>
    public static void Enxugar(int ms)
    {
        int vez = Interlocked.Increment(ref enxugando);
        _ = Task.Delay(ms).ContinueWith(_ =>
        {
            if (vez != Volatile.Read(ref enxugando)) return;
            lock (abertas) if (abertas.Count > 0) return;
            try { GC.Collect(2, GCCollectionMode.Aggressive, true, true); malloc_trim(0); } catch { }
        });
    }

    System.Threading.Timer? relogioLigacao;
    RitmoVideo? ritmoAtual;
    readonly object travaEnvio = new();
    const int SEM_BYTES_MS = 1500, CAMERA_ABRINDO_MS = 9000, ORFA_MAX_MS = 45_000;
    bool mousePressionado, redimensionando, wifiStreaming;
    int largRemota = 1080, altRemota = 2340;
    // Tela normal pedida ao celular (para voltar da tela cheia)
    int largNormal = 1080, altNormal = 2340, dpiNormal = 450, fpsRemoto = 60;

    // Tela cheia (pedido dele 22/nov): só com o app deitado; dois cliques no botão do meio liga/desliga, Esc sai.
    // A tela virtual passa a ter o tamanho/formato do monitor e o app redesenha nela (sem esticar).
    bool telaCheia, meioPressionado;
    Rectangle limitesAntes;
    Point pontoMeio;
    long tUltimoMeio;

    // Cortina de abertura (pedido dele 21/nov): ícone do app no centro até o vídeo ficar liso; some esmaecendo
    int faseCortina;   // 0 cobrindo, 1 esmaecendo, 2 sem cortina
    long tPrimeiroQuadro, tSuaveDesde, tUltimoQuadro, tInicioFade;
    readonly long tAberta = System.Diagnostics.Stopwatch.GetTimestamp();
    System.Windows.Forms.Timer? relogioCortina;
    const double CORTINA_MIN_S = 1.0, CORTINA_LISO_S = 0.7, CORTINA_BURACO_S = 0.15, CORTINA_MAX_S = 10.0, CORTINA_FADE_S = 0.25;

    /// <summary>Notificação a abrir junto com o app (definir antes do Show).</summary>
    public string? NotifChave;
    public int NotifIdx = -1;
    /// <summary>Só nos testes: grava pts/chegada/horário/apresentação de cada quadro neste arquivo.</summary>
    public static string? CsvRitmo;
    /// <summary>Só nos testes: o som vem para o PC e é jogado fora.</summary>
    public static bool DescartarSom;


    public JanelaApp(PonteAndroid p, string id, string nome, string? iconeB64, bool teste = false, bool conectarFora = false)
    {
        ponte = p; pkg = id; nomeApp = nome; this.teste = teste;
        Text = nome;
        FormBorderStyle = FormBorderStyle.None;
        AutoScaleMode = AutoScaleMode.None; // tamanho = fração do monitor, sem a escala do Windows
        BackColor = CorMoldura;
        StartPosition = FormStartPosition.Manual;
        ClientSize = TamanhoUltra();
        Location = teste ? new Point(-32000, -32000) : PosicaoInicial();
        lock (abertas) abertas.Add(this);
        FormClosed += (_, _) => { lock (abertas) abertas.Remove(this); Enxugar(10_000); };
        Icon = Base.IconeDeBase64(iconeB64) ?? IconeDoAtalho(id) ?? Base.CriarIconeMarca(32);
        iconeGrande = IconeGrande(id, iconeB64);

        // Sem barra de título: moldura em volta (em cima = mover; lados, embaixo e cantos = redimensionar); dentro = dedo;
        // Alt+arrastar/botão do meio movem; botão direito/Esc = Voltar; fechar = Voltar saindo do app ou Alt+F4.
        painelVideo = new PainelVideo { Dock = DockStyle.Fill, BackColor = CorMoldura, NaBorda = p => CodigoBorda(new Point(p.X + painelVideo!.Left, p.Y + painelVideo.Top)) != 0 };
        painelVideo.MouseDown += AoMouseDown;
        painelVideo.MouseMove += AoMouseMove;
        painelVideo.MouseUp += AoMouseUp;
        painelVideo.MouseWheel += AoMouseWheel;
        Controls.Add(painelVideo);

        // Teclado pego antes do WinForms (Alt, Tab, setas e atalhos não viram navegação da janela)
        filtroTeclado = new FiltroTeclado(this);
        Application.AddMessageFilter(filtroTeclado);
        Deactivate += (_, _) => SoltarTeclas();

        // Redimensionou pela borda: guarda o tamanho (fração do monitor). Outro monitor: mesma fração lá.
        ResizeEnd += (_, _) =>
        {
            if (telaCheia) return;
            if (redimensionando)
            {
                redimensionando = false;
                if (Camera) GuardarTamanhoCamera(); else SalvarFracao(Math.Max(painelVideo.Width, painelVideo.Height) / (double)Screen.FromHandle(Handle).Bounds.Height, Deitada);
            }
            AjustarAoMonitor();
        };
        DpiChanged += (_, e) => { e.Cancel = true; BeginInvoke(new Action(AjustarAoMonitor)); };

        Shown += async (_, _) =>
        {
            int pref = 1; // DWMWCP_DONOTROUND: o recorte é nosso (AplicarRecorte)
            try { DwmSetWindowAttribute(Handle, 33, ref pref, sizeof(int)); } catch { }
            AplicarRecorte();
            relogioCortina = new System.Windows.Forms.Timer { Interval = 16 };
            relogioCortina.Tick += (_, _) => AvancarCortina();
            relogioCortina.Start();
            if (!teste || conectarFora) await IniciarFluxoAsync();
        };
    }

    /// <summary>Tela com a fração da altura do monitor, proporção do S26 Ultra; deitada troca os lados. Mais a moldura, tudo
    /// dentro da área útil.</summary>
    Size TamanhoUltra()
    {
        var tela = IsHandleCreated ? Screen.FromHandle(Handle) : Screen.FromPoint(Cursor.Position);
        var area = tela.WorkingArea;
        double ap = tela.Bounds.Height * (Camera ? (CamRetrato ? camFracaoR ?? FRACAO_CAMERA_RETRATO : camFracaoP ?? FRACAO_CAMERA) : FracaoMonitor(Deitada)), lp = ap * LargRef / AltRef;
        int mx = 2 * MolduraLado, my = MolduraTopo + MolduraLado;
        double maxAlt = Deitada ? area.Width - mx : area.Height - my, maxLarg = Deitada ? area.Height - my : area.Width - mx;
        double f = Math.Min(1.0, Math.Min(maxAlt / ap, maxLarg / lp));
        int w = (int)Math.Round(lp * f), h = (int)Math.Round(ap * f);
        return Deitada ? new Size(h + mx, w + my) : new Size(w + mx, h + my);
    }

    /// <summary>Centro do monitor ou, se já houver janela de app nele, cascata a partir da última.</summary>
    Point PosicaoInicial()
    {
        var tela = Screen.FromPoint(Cursor.Position);
        var area = tela.WorkingArea;
        JanelaApp? ultima;
        lock (abertas) ultima = abertas.LastOrDefault(j => j != this && !j.IsDisposed && j.Visible && Screen.FromRectangle(j.Bounds).Equals(tela));
        if (ultima == null) return new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
        int passo = (int)Math.Round(tela.Bounds.Height * 0.03);
        var p = new Point(ultima.Left + passo, ultima.Top + passo);
        return p.X + Width > area.Right || p.Y + Height > area.Bottom ? new Point(area.Left + passo, area.Top + passo) : p;
    }

    /// <summary>Recorta a janela nos cantos curvos do S26 Ultra.</summary>
    void AplicarRecorte()
    {
        if (!IsHandleCreated || telaCheia) return;
        int d = (int)Math.Round(RaioRel * Math.Min(ClientSize.Width, ClientSize.Height) * 2);
        var rgn = CreateRoundRectRgn(0, 0, ClientSize.Width + 1, ClientSize.Height + 1, d, d);
        if (SetWindowRgn(Handle, rgn, true) == 0) DeleteObject(rgn); // sucesso: a região passa a ser do Windows
    }

    protected override void OnClientSizeChanged(EventArgs e) { base.OnClientSizeChanged(e); PorMoldura(); AplicarRecorte(); }

    void AjustarAoMonitor()
    {
        if (!IsHandleCreated || IsDisposed || telaCheia) return;
        var alvo = TamanhoUltra();
        if (Math.Abs(ClientSize.Width - alvo.Width) > 2 || Math.Abs(ClientSize.Height - alvo.Height) > 2) ClientSize = alvo;
    }

    // ---- Tamanho salvo (fração da altura do monitor; deitada fica à parte em "fracaoGirada") ----
    static double? fracaoSalva, fracaoGiradaSalva;
    static string ArqTamanho => Path.Combine(Base.Config, "janela-app.json");
    static double FracaoMonitor(bool girada)
    {
        if (fracaoSalva == null)
        {
            double f = FRACAO_MONITOR;
            try
            {
                using var d = JsonDocument.Parse(File.ReadAllText(ArqTamanho));
                f = d.RootElement.GetProperty("fracao").GetDouble();
                if (d.RootElement.TryGetProperty("fracaoGirada", out var g)) fracaoGiradaSalva = Math.Clamp(g.GetDouble(), 0.15, 2.0);
            }
            catch { }
            fracaoSalva = Math.Clamp(f, 0.15, 1.0);
        }
        return girada ? fracaoGiradaSalva ?? fracaoSalva.Value : fracaoSalva.Value;
    }
    static void SalvarFracao(double f, bool girada)
    {
        FracaoMonitor(false); // carrega o arquivo antes de regravar
        if (girada) fracaoGiradaSalva = Math.Clamp(f, 0.15, 2.0); else fracaoSalva = Math.Clamp(f, 0.15, 1.0);
        try
        {
            object dados = fracaoGiradaSalva is double g
                ? new { fracao = Math.Round(fracaoSalva!.Value, 4), fracaoGirada = Math.Round(g, 4) }
                : new { fracao = Math.Round(fracaoSalva!.Value, 4) };
            File.WriteAllText(ArqTamanho, JsonSerializer.Serialize(dados));
        }
        catch (Exception e) { Base.Log("salvar tamanho da janela: " + e.Message); }
    }

    /// <summary>Moldura: HTCAPTION em cima, HT* de redimensionar nos lados, embaixo e nos cantos; 0 na tela do app.</summary>
    int CodigoBorda(Point p)
    {
        if (telaCheia) return 0;
        int w = ClientSize.Width, h = ClientSize.Height; var t = AreaConteudo;
        // dentro da tela? (cantos curvos: o que passa da curva é moldura)
        double r = RaioRel * Math.Min(t.Width, t.Height);
        double dx = Math.Max(Math.Max(t.Left + r - p.X, p.X - (t.Right - r)), 0), dy = Math.Max(Math.Max(t.Top + r - p.Y, p.Y - (t.Bottom - r)), 0);
        if (t.Contains(p) && dx * dx + dy * dy <= r * r) return 0;
        int c = Math.Max((int)Math.Round(DeviceDpi / 96.0 * 24), (int)(r + MolduraLado)), fino = Math.Max(4, MolduraLado / 2);
        bool l = p.X < c, d = p.X >= w - c, ci = p.Y < c, bx = p.Y >= h - c;
        if (ci && l) return 13; // HTTOPLEFT
        if (ci && d) return 14; // HTTOPRIGHT
        if (bx && l) return 16; // HTBOTTOMLEFT
        if (bx && d) return 17; // HTBOTTOMRIGHT
        return p.Y < fino ? 12 : p.Y < t.Top ? HTCAPTION : p.X < t.Left ? 10 : p.X >= t.Right ? 11 : 15; // HTTOP, mover, HTLEFT, HTRIGHT, HTBOTTOM
    }

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x84) // WM_NCHITTEST: só chega pelas bordas (o painel devolve HTTRANSPARENT nelas)
        {
            long lp = (long)m.LParam;
            int ht = CodigoBorda(PointToClient(new Point(unchecked((short)lp), unchecked((short)(lp >> 16)))));
            m.Result = ht != 0 ? ht : 1; // HTCLIENT
            return;
        }
        if (m.Msg == 0xA3 && (int)m.WParam == HTCAPTION) return; // duplo clique na moldura não maximiza
        if (m.Msg == 0x214) // WM_SIZING
        {
            redimensionando = true;
            var rc = Marshal.PtrToStructure<RECT>(m.LParam);
            ManterProporcao(ref rc, (int)m.WParam);
            Marshal.StructureToPtr(rc, m.LParam, false);
            m.Result = 1;
            return;
        }
        base.WndProc(ref m);
    }

    /// <summary>WM_SIZING: mantém a proporção da tela, presa pelo lado oposto ao puxado.</summary>
    void ManterProporcao(ref RECT rc, int lado)
    {
        // WMSZ: 1 esq, 2 dir, 3 cima, 4 cima-esq, 5 cima-dir, 6 baixo, 7 baixo-esq, 8 baixo-dir
        double razao = Deitada ? AltRef / LargRef : LargRef / AltRef; // largura / altura
        int mx = 2 * MolduraLado, my = MolduraTopo + MolduraLado; // a proporção é da tela, sem a moldura
        double w = Math.Max(1, rc.R - rc.L - mx), h = Math.Max(1, rc.B - rc.T - my);
        if (lado is 1 or 2) h = w / razao;
        else if (lado is 3 or 6) w = h * razao;
        else if (w / razao > h) h = w / razao; else w = h * razao;
        if (Math.Min(w, h) < 140) { double f = 140 / Math.Min(w, h); w *= f; h *= f; } // lado menor >= 140 px
        var area = Screen.FromHandle(Handle).WorkingArea;
        double fMax = Math.Min(1.0, Math.Min((area.Width - mx) / w, (area.Height - my) / h));
        int iw = (int)Math.Round(w * fMax) + mx, ih = (int)Math.Round(h * fMax) + my;
        if (lado is 1 or 4 or 7) rc.L = rc.R - iw; else rc.R = rc.L + iw;
        if (lado is 3 or 4 or 5) rc.T = rc.B - ih; else rc.B = rc.T + ih;
    }

    // Testes fora da tela (--testar-janela, autoteste)
    internal IntPtr HandlePainel => painelVideo.Handle;
    internal Size TamanhoPainel => painelVideo.ClientSize;
    internal int Quadros => gpu?.Quadros ?? 0;
    internal bool VideoAtivo => gpu?.Ativo == true;
    internal bool DeitadaAgora => Deitada;
    internal int Retomadas, UltimaRetomadaMs = -1;
    /// <summary>--testar-moldura: janela à vista, sem celular, com um quadro H.264 de arquivo; anota tamanho, lugar e cliques.</summary>
    internal static int TestarMoldura(string id, string h264, string saida)
    {
        Application.EnableVisualStyles();
        var j = new JanelaApp(new PonteAndroid(), id, "Teste", null, teste: true) { Location = new Point(400, 150) };
        void Nota(string s) => File.AppendAllText(saida, s + "\n");
        void Onde(string q) => Nota($"{q} janela {j.Left},{j.Top} {j.Width}x{j.Height} tela {j.painelVideo.Width}x{j.painelVideo.Height} em {j.painelVideo.Left},{j.painelVideo.Top}");
        j.painelVideo.MouseDown += (_, e) => Nota($"clique {e.X},{e.Y} toque {j.Ponto(e.Location)}");
        j.ResizeEnd += (_, _) => Onde("fim");
        j.painelVideo.MouseDown += (_, e) => Nota($"na imagem {j.NaImagem(e.X / (float)j.painelVideo.Width):0.000}");
        j.Shown += async (_, _) => { var b = File.ReadAllBytes(h264); await Task.Delay(300); if (j.Camera) j.EspelharJanela(true); unsafe { j.gpu!.CopiaCpuAtiva = null; j.gpu.CopiaCpu = (d, p, at, l, a) => { byte* uv = d + (long)p * at + (long)p * (a * 3 / 8); Nota($"webcam: V esquerda {uv[41]} direita {uv[l - 41]}"); }; } for (int i = 0; i < 3; i++) j.gpu!.Decodificar(b, i, true); j.gpu!.OpacidadeCortina = 0; j.relogioCortina?.Stop(); j.gpu.Redesenhar(); Onde("inicio"); };
        if (File.Exists(saida + ".opc")) { var arq = saida + ".opc"; var m = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(arq))!; j.CamOpcLer = (k, p) => m.TryGetValue(k, out int v) ? v : p; j.CamOpcaoMudou = (k, v) => { m[k] = v; File.WriteAllText(arq, JsonSerializer.Serialize(m)); }; }
        if (saida.Contains("estudio")) j.Shown += async (_, _) =>
        {
            var b = File.ReadAllBytes(h264); await Task.Delay(1500); long k = 100; double luz = 0;
            unsafe { j.gpu!.CopiaCpu = (d, p, at, l, a) => { long s = 0; for (int y = 0; y < a; y += 8) for (int x = 0; x < l; x += 8) s += d[(long)p * y + x]; luz = s / (a / 8.0 * (l / 8)); }; }
            j.gpu.LimparImagem(true); j.gpu.RostoLuz(new RectangleF(.411f, .245f, .178f, .417f));
            async Task Passa(string q) { int n0 = j.gpu.Quadros; await Task.Run(() => { for (int i = 0; i < 40; i++) { j.gpu.Decodificar(b, k++, true); Thread.Sleep(15); } }); Nota($"{q}: menu={j.EstadoCamera()["estudio"]} brilho={luz:0.0} quadros={j.gpu.Quadros - n0}"); }
            if (j.CamOpcLer != null) { j.IniciarControlesCamera(); j.PorEstudio(); await Passa("como foi deixado, força " + j.camEstInt); } else await Passa("desligado"); j.MudouNoPainel("camEstudio", 1); await Passa("ligado"); j.MudouNoPainel("camEstInt", 100); await Passa("100%"); j.CamTecla('E'); await Passa("tecla E");
            for (int i = 0; i < 12; i++) { j.CamTecla((int)'E'); await Task.Run(() => j.gpu.Decodificar(b, k++, true)); } await Passa("12 trocas seguidas"); j.CamTecla('E'); await Passa("ligado de novo"); Nota("fim do teste"); for (int i = 0; i < 700; i++) { await Task.Run(() => j.gpu.Decodificar(b, k++, true)); await Task.Delay(40); if (i % 25 == 0) Nota($"estado {j.EstadoCamera()["esp"]} {j.EstadoCamera()["retrato"]} {j.EstadoCamera()["estudio"]} {j.EstadoCamera()["estInt"]}"); }
        };
        Application.Run(j);
        return 0;
    }
    internal bool TemToken => tokenSessao != 0;
    /// <summary>Teste: queda simulada (fecha o socket da ligação atual como se a rede tivesse caído).</summary>
    internal void SimularQueda() { Base.Log($"ligacao {pkg}: queda simulada (teste)"); try { cliente?.Client.Close(); } catch { } }
    internal string InfoTela => $"remota {largRemota}x{altRemota} cheia={telaCheia} janela {Bounds.Width}x{Bounds.Height} painel {painelVideo.Width}x{painelVideo.Height}";
    internal void SalvarQuadro(string png) { using var b = gpu?.CapturarTela(); b?.Save(png, System.Drawing.Imaging.ImageFormat.Png); }

    /// <summary>Teto de 10 Mbps (pedido dele, igual ao padrão do Parsec): 10 Mbps em 1080x2340 a 60 fps,
    /// proporcional aos pixels e a √(fps/60); entre 4 e 10 Mbps.</summary>
    static int TaxaBits(int w, int h, int fps) =>
        (int)Math.Clamp(10_000_000 * (w * (double)h / (1080.0 * 2340.0)) * Math.Sqrt(Math.Max(1, fps) / 60.0), 4_000_000, 10_000_000);

    internal void AlternarTelaCheia() { if (telaCheia) SairTelaCheia(); else EntrarTelaCheia(); }

    void EntrarTelaCheia()
    {
        if (Espelho || telaCheia || !Deitada || fluxo == null || IsDisposed) return;
        var b = Screen.FromHandle(Handle).Bounds;
        if (b.Width <= b.Height) { Base.Log($"janela {pkg}: tela cheia ignorada (monitor em pé {b.Width}x{b.Height})"); return; }
        if (mousePressionado) { Toque(3, painelVideo.PointToClient(Cursor.Position)); mousePressionado = false; }
        // Tela virtual "em pé" (largura = altura do monitor): o app deitado gira dentro dela como já acontece hoje
        int w = b.Height & ~1, h = b.Width & ~1;
        int dpi = (int)Math.Round(450.0 * w / 1080);
        limitesAntes = Bounds;
        telaCheia = true;
        SetWindowRgn(Handle, IntPtr.Zero, true);
        if (gpu != null) gpu.SemCantos = true;
        Bounds = teste ? new Rectangle(-32000, -32000, b.Width, b.Height) : b; // teste: fora da tela
        (largRemota, altRemota) = (w, h);
        EnviarComando($"TAMANHO {w} {h} {dpi} {TaxaBits(w, h, fpsRemoto)}");
        Base.Log($"janela {pkg}: tela cheia {b.Width}x{b.Height} (tela virtual {w}x{h} dpi {dpi})");
        gpu?.Redesenhar();
    }

    void SairTelaCheia()
    {
        if (!telaCheia || IsDisposed) return;
        if (mousePressionado) { Toque(3, painelVideo.PointToClient(Cursor.Position)); mousePressionado = false; }
        telaCheia = false;
        if (gpu != null) gpu.SemCantos = false;
        (largRemota, altRemota) = (largNormal, altNormal);
        EnviarComando($"TAMANHO {largNormal} {altNormal} {dpiNormal} {TaxaBits(largNormal, altNormal, fpsRemoto)}");
        Bounds = limitesAntes;
        AplicarRecorte();
        Base.Log($"janela {pkg}: saiu da tela cheia");
        gpu?.Redesenhar();
    }

    async Task IniciarFluxoAsync()
    {
        if (Camera) { await IniciarCameraAsync(); return; }
        // Imagem, densidade e fps exatamente os da tela do celular (comando TELA do motor)
        var (w, h, fps, dpi) = await ponte.TelaCelularAsync() ?? (1080, 2340, 60, 0);
        if (w > h) (w, h) = (h, w);
        (largRemota, altRemota) = (w, h);
        if (gpu != null) { gpu.LargVideo = w; gpu.AltVideo = h; }
        if (dpi <= 0) dpi = (int)Math.Round(450.0 * w / 1080); // densidade da Samsung em FHD+
        (largNormal, altNormal, dpiNormal, fpsRemoto) = (w, h, dpi, fps);
        Base.Log($"janela {pkg}: tela do celular {w}x{h} {fps} fps dpi {dpi}");
        int bitrate = TaxaBits(w, h, fps);
        if (!DescartarSom) som = new SomApp(pkg, nomeApp, AtalhosMenu.IconeDoApp(pkg));

        cliente = await ponte.AbrirSessaoAppAsync(pkg, w, h, dpi, bitrate, fps, Espelho ? ModoEspelho : 1 /* som no PC; espelho: bits do menu Espelhar */, NotifChave, NotifIdx);
        ComecarFluxo();
    }

    /// <summary>Webcam: 1920x1080 (retrato 1080x1920) 30 fps (o celular recorta de 12 MP), câmera virtual ligada em paralelo.</summary>
    async Task IniciarCameraAsync()
    {
        const int fps = 30;
        int w = CamRetrato ? 1080 : 1920, h = CamRetrato ? 1920 : 1080;
        IniciarControlesCamera();
        (largRemota, altRemota, largNormal, altNormal, fpsRemoto) = (w, h, w, h, fps);
        if (gpu != null)
        {
            gpu.LargVideo = w; gpu.AltVideo = h;
            gpu.LimparImagem(true);
            gpu.EstudioParou = () => { try { BeginInvoke(new Action(() => { camEstudio = false; PorEstudio(); Base.Log("webcam: realce parou (placa ocupada)"); Avisar("Realce desligado: placa de vídeo ocupada", 2600); camOpcoes?.Atualizar(); })); } catch { } };
            PorEstudio();
            camFluxoTras = CamTraseira; EspelharJanela(!CamTraseira && CamEspelho != 0);
            unsafe { gpu.CopiaCpu = CopiaWebcam; }
            gpu.CopiaCpuAtiva = () => (CameraVirtual.Clientes > 0 && !CameraVirtual.Congelada) || (CamQr && camQr.QuerQuadro) || CamPrecisaQuadro;
        }
        if (!teste) _ = Task.Run(() =>
        {
            bool ok = CameraVirtual.Ligar();
            if (!ok) try { BeginInvoke(new Action(() => Base.Log("webcam: câmera virtual não ligou (prévia continua)"))); } catch { }
        });
        cliente = await ponte.AbrirSessaoAppAsync(pkg, w, h, 0, TAXA_CAMERA, fps, CamTraseira ? 16 : 0, null, -1);
        ComecarFluxo();
        if (cliente == null) return;
        EnviarComando("CAM ESPELHO 0"); // webcam, foto e gravação sempre no sentido real; o espelho é só da janela
        EnviarComando($"CAM ZOOM {CamZoom}");
        EnviarComando($"CAM AUTO {(CamAuto ? 1 : 0)}");
        EnviarControlesIniciais(); // lente e zoom vão quando o celular disser os limites (pacote 13)
        EnviarComando($"CAM LIMITE {(CamLimite ? 1 : 0)}");
        EnviarComando($"CAM POSX {CamPosX}");
        EnviarComando($"CAM POSY {CamPosY}");
        if (CamGiro != 0) EnviarComando($"CAM GIRO {CamGiro}");
    }

    void ComecarFluxo()
    {
        if (cliente == null) return;
        try { cliente.ReceiveBufferSize = 1 << 20; } catch { } // absorve rajadas do Wi-Fi
        // O Windows segura o ACK até 200 ms: SIO_TCP_SET_ACK_FREQUENCY = 1 confirma cada pacote na hora
        try { Qos.AckRapido(cliente.Client); }
        catch (Exception e) { Base.Log("video: ACK imediato falhou: " + e.Message); }
        fluxo = cliente.GetStream();
        WifiStreaming.Ligar(); wifiStreaming = true;
        new Thread(LacoVideo) { IsBackground = true, Name = "Mirra-Video-" + pkg }.Start();
        var (c, f, g) = (cliente, fluxo, geracao);
        _ = Task.Run(() => LacoRecepcaoAsync(c, f, g));
        ponte.ViaMudou += AoMudarVia;
        relogioLigacao = new System.Threading.Timer(_ => VigiarLigacao(), null, 250, 250);
    }

    /// <summary>A cada 250 ms: manda VIVO (0,5 s) e, se o celular ficou 1,5 s sem mandar nada (ele pinga a cada
    /// 0,5 s), dá a ligação por morta: fecha o socket e o laço de recepção vai procurar outro caminho.</summary>
    void VigiarLigacao()
    {
        if (!ativo || tokenSessao == 0 || Volatile.Read(ref reconectando) != 0) return;
        long agora = Environment.TickCount64;
        if (agora - tUltimoVivo >= 500) { tUltimoVivo = agora; EnviarComando("VIVO"); }
        // Câmera abrindo: o celular fica calado até ela ligar (ele mesmo espera até 6 s; a primeira vez é a mais lenta).
        int limite = Camera && Interlocked.Read(ref tPrimeiroQuadro) == 0 ? CAMERA_ABRINDO_MS : SEM_BYTES_MS;
        if (agora - Interlocked.Read(ref tUltimoByte) > limite)
        {
            Base.Log($"ligacao {pkg}: {limite} ms sem nada do celular, trocando de caminho");
            Interlocked.Exchange(ref tUltimoByte, agora);
            try { cliente?.Close(); } catch { }
        }
    }

    /// <summary>Ponte achou outro caminho: cabo ligado = abre a ligação nova e só então solta a velha (sem corte).
    /// Pioras (cabo saiu, Wi-Fi caiu) chegam como ligação morta e passam por <see cref="ReconectarAsync"/>.</summary>
    void AoMudarVia(string host, string via)
    {
        if (!ativo || tokenSessao == 0) return;
        string atual = (cliente?.Client.RemoteEndPoint as System.Net.IPEndPoint)?.Address.ToString() ?? "";
        // Melhora: cabo sempre; Wi-Fi só se a ligação atual é pela internet
        bool melhora = via == "Cabo USB" ? !atual.EndsWith("127.0.0.1") : via == "Wi-Fi" && atual.EndsWith(Internet.HostLocal);
        if (!melhora) return;
        if (Interlocked.CompareExchange(ref reconectando, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var (cli, acabou) = await ponte.RetomarSessaoAsync(tokenSessao, host);
                if (cli != null) { Base.Log($"ligacao {pkg}: trocou para {via} sem cortar"); AdotarLigacao(cli); }
                else if (acabou) FecharJanela("sessão acabou no celular");
            }
            finally { Volatile.Write(ref reconectando, 0); }
        });
    }

    /// <summary>Passa a usar a ligação nova (o motor já fechou a velha): laço de recepção novo, UDP novo pela oferta dela.</summary>
    void AdotarLigacao(TcpSeguro cli)
    {
        try { cli.ReceiveBufferSize = 1 << 20; } catch { }
        Qos.AckRapido(cli.Client);
        var velho = cliente;
        int g;
        lock (travaEnvio)
        {
            g = ++geracao;
            cliente = cli;
            fluxo = cli.GetStream();
        }
        var u = udp; udp = null; u?.Dispose();
        try { velho?.Close(); } catch { }
        Interlocked.Exchange(ref tUltimoByte, Environment.TickCount64);
        if (ritmoAtual != null) ritmoAtual.Recomecar = true;
        var f = fluxo;
        _ = Task.Run(() => LacoRecepcaoAsync(cli, f, g));
        if (!ativo) { try { cli.Close(); } catch { } }
    }

    /// <summary>Ligação caiu: tenta RETOMAR por todos os caminhos a cada ~0,5 s, por até 45 s (a janela fica com o último quadro).</summary>
    async Task ReconectarAsync()
    {
        if (Interlocked.CompareExchange(ref reconectando, 1, 0) != 0) return;
        try
        {
            var relogio = System.Diagnostics.Stopwatch.StartNew();
            int rodadas = 0;
            if (Internet.TemWorker) _ = Internet.GarantirAsync(15_000); // túnel já vai abrindo enquanto tenta Wi-Fi/cabo
            while (ativo && relogio.ElapsedMilliseconds < ORFA_MAX_MS)
            {
                foreach (var host in ponte.CandidatosRetomar())
                {
                    if (!ativo) return;
                    var (cli, acabou) = await ponte.RetomarSessaoAsync(tokenSessao, host);
                    if (acabou) { FecharJanela("sessão acabou no celular"); return; }
                    if (cli != null)
                    {
                        Base.Log($"ligacao {pkg}: retomada por {host} em {relogio.ElapsedMilliseconds} ms ({rodadas + 1} rodadas)");
                        UltimaRetomadaMs = (int)relogio.ElapsedMilliseconds; Retomadas++;
                        AdotarLigacao(cli);
                        return;
                    }
                }
                rodadas++;
                await Task.Delay(500);
            }
            FecharJanela($"celular não voltou em {ORFA_MAX_MS / 1000} s");
        }
        finally { Volatile.Write(ref reconectando, 0); }
    }

    void FecharJanela(string motivo)
    {
        filaVideo.Writer.TryComplete();
        if (!ativo || IsDisposed) return;
        Base.Log($"fluxo {pkg}: {motivo}, fechando janela");
        ativo = false;
        try { BeginInvoke(new Action(() => { Hide(); Close(); })); } catch { }
    }

    // SingleReader = false de propósito: o leitor único não aceita TryPeek/Count em todas as versões
    readonly System.Threading.Channels.Channel<(byte[] Nal, long Pts, long ChegadaUs)> filaVideo =
        System.Threading.Channels.Channel.CreateUnbounded<(byte[], long, long)>(new() { SingleReader = false });

    /// <summary>Thread do vídeo: cada quadro aparece no ritmo do celular (RitmoVideo). Todos são decodificados
    /// (H.264 precisa); só se pula a exibição de um atrasado quando o seguinte também já está atrasado.</summary>
    void LacoVideo()
    {
        var ritmo = new RitmoVideo();
        ritmoAtual = ritmo;
        var csv = CsvRitmo != null ? new StringBuilder("pts_us;chegada_us;horario_us;decod_us;mostrou\n") : null;
        using var espera = new EsperaPrecisa();
        long proxLog = RitmoVideo.AgoraUs() + 5_000_000;
        try
        {
            var leitor = filaVideo.Reader;
            bool naoMostrado = false; // quadro decodificado sem apresentar
            while (leitor.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                while (leitor.TryRead(out var q))
                {
                    if (!ativo) return;
                    long horario = q.Pts > 0 ? ritmo.Horario(q.Pts, q.ChegadaUs) : 0; // SPS/PPS (pts 0): na hora
                    espera.Ate(horario, 150);
                    if (!ativo || gpu == null) return;
                    long agora = RitmoVideo.AgoraUs();
                    bool mostrar = !(agora > horario + 2_000 && leitor.TryPeek(out var prox) && ritmo.Previsto(prox.Pts) <= agora);
                    if (!mostrar) ritmo.Pulados++;
                    bool novo = gpu.Decodificar(q.Nal, q.Pts, mostrar);
                    if (!mostrar) naoMostrado |= novo;
                    else
                    {
                        if (novo) MarcarQuadro();
                        else if (naoMostrado) gpu.Redesenhar();
                        naoMostrado = false;
                    }
                    csv?.Append(FormattableString.Invariant($"{q.Pts};{q.ChegadaUs};{horario};{agora};{(mostrar ? 1 : 0)}\n"));
                    if (agora >= proxLog) { proxLog = agora + 30_000_000; LogRitmo(ritmo); }
                }
        }
        catch (Exception e) { if (ativo) Base.Log($"video {pkg}: {e.Message}"); }
        finally
        {
            if (ritmo.Quadros > 0) LogRitmo(ritmo);
            if (csv != null && CsvRitmo != null) try { File.WriteAllText(CsvRitmo, csv.ToString()); } catch { }
        }
    }

    void LogRitmo(RitmoVideo r)
    {
        Base.Log(FormattableString.Invariant(
            $"video {pkg}: {r.Quadros} quadros, folga {r.FolgaMs:F0} ms, {r.Atrasados} atrasados (pior {r.MaiorAtrasoMs:F0} ms), {r.Pulados} pulados, maior buraco {r.MaiorBuracoMs:F0} ms (no celular {r.MaiorIntervaloPtsMs:F0} ms){(gpu?.QuadrosPerdidos > 0 ? $", {gpu.QuadrosPerdidos} recusados" : "")}"));
        r.ZerarEstatistica();
        if (udp != null) Base.Log($"video {pkg}: {udp.Resumo()}");
    }

    /// <summary>Quadro inteiro chegou (TCP ou UDP): vai para a thread do vídeo.</summary>
    void ChegouQuadro(byte[] nal, long pts) => filaVideo.Writer.TryWrite((nal, pts, RitmoVideo.AgoraUs()));

    /// <summary>Recepção de UMA ligação (geração g). Fim da ligação sem o app ter saído (tipo 3) não fecha a
    /// janela: vai tentar RETOMAR a sessão por outro caminho. Ligação substituída (geração velha) só termina.</summary>
    async Task LacoRecepcaoAsync(TcpSeguro cli, CanalSeguro fl, int g)
    {
        byte[] cab = new byte[13];
        bool appSaiu = false;
        try
        {
            while (ativo && g == geracao)
            {
                if (!await LerExatoAsync(fl, cab, 5)) break;
                Interlocked.Exchange(ref tUltimoByte, Environment.TickCount64);
                byte tipo = cab[0];
                int tam = BinaryPrimitives.ReadInt32BigEndian(cab.AsSpan(1));
                if (tam <= 0 || tam > 8_000_000) break;

                if (tipo == 1) // vídeo H.264: pts u64 + NAL
                {
                    if (!await LerExatoAsync(fl, cab, 8)) break;
                    long pts = BinaryPrimitives.ReadInt64BigEndian(cab);
                    byte[] nal = new byte[tam];
                    if (!await LerExatoAsync(fl, nal, tam)) break;
                    Interlocked.Exchange(ref tUltimoByte, Environment.TickCount64);
                    if (g == geracao && udp?.Recebendo != true) ChegouQuadro(nal, pts); // já no UDP: sobras do TCP são ignoradas
                }
                else if (tipo == 5 && tam is 6 or 8) // oferta UDP: porta u16 + token u32 [+ porta do resgate u16]
                {
                    if (!await LerExatoAsync(fl, cab, tam)) break;
                    int porta = BinaryPrimitives.ReadUInt16BigEndian(cab);
                    uint tok = BinaryPrimitives.ReadUInt32BigEndian(cab.AsSpan(2));
                    int portaR = tam == 8 ? BinaryPrimitives.ReadUInt16BigEndian(cab.AsSpan(6)) : 0;
                    var ip = (cli.Client.RemoteEndPoint as System.Net.IPEndPoint)?.Address;
                    if (ip != null && ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
                    if (ip != null && !System.Net.IPAddress.IsLoopback(ip) && g == geracao)
                    {
                        try
                        {
                            var novo = new VideoUdp(ip, porta, portaR, tok, pkg, (n, p, _) => ChegouQuadro(n, p), fl);
                            var velho = udp; udp = novo; velho?.Dispose();
                            Base.Log($"video {pkg}: UDP+FEC com {ip}:{porta}");
                        }
                        catch (Exception e) { Base.Log($"video {pkg}: UDP falhou, continua TCP: {e.Message}"); }
                    }
                }
                else if (tipo == 2) // áudio PCM 48 kHz 16 bits estéreo
                {
                    byte[] pcm = new byte[tam];
                    if (!await LerExatoAsync(fl, pcm, tam)) break;
                    if (g == geracao) som?.EscreverPcm(pcm, tam);
                }
                else if (tipo == 3) // app saiu da tela virtual
                {
                    Base.Log($"app saiu da tela: {pkg}, fechando janela");
                    if (Camera) _ = Task.Run(async () => // motivo da falha da câmera vem do registro do celular
                    {
                        string? r = await ponte.ControleAsync("LOG 25 webcam", 5000);
                        Base.Log("camera no celular: " + (r ?? "(sem resposta)").Replace((char)0x2028, '\n'));
                    });
                    appSaiu = true;
                    break;
                }
                else if (tipo == 4 && tam == 1) // rotação da tela virtual
                {
                    if (!await LerExatoAsync(fl, cab, 1)) break;
                    int rot = cab[0] & 3;
                    try { BeginInvoke(new Action(() => AplicarRotacao(rot))); } catch { }
                }
                else if (tipo == 8 && tam == 8) // token da sessão (para RETOMAR)
                {
                    if (!await LerExatoAsync(fl, cab, 8)) break;
                    tokenSessao = BinaryPrimitives.ReadUInt64BigEndian(cab);
                }
                else if (tipo == 12 && tam >= 44 && tam <= 4096) // webcam: opções, recorte e rostos (em pé, x10000)
                {
                    var d = new byte[tam];
                    if (!await LerExatoAsync(fl, d, tam)) break;
                    if (g == geracao) ChegouRostos(d);
                }
                else if (tipo == 13 && tam >= 40 && tam <= 256) // webcam: o que a câmera deixa (lentes, lanterna, exposição, foco)
                {
                    var d = new byte[tam];
                    if (!await LerExatoAsync(fl, d, tam)) break;
                    if (g == geracao) ChegouControles(d);
                }
                else if (!await LerExatoAsync(fl, new byte[tam], tam)) break; // 9 = sinal de vida; desconhecido: pula
            }
        }
        catch (Exception e) { if (ativo && g == geracao) Base.Log($"fluxo {pkg}: {e.Message}"); } // fechada por ele: leitura cancelada é normal
        if (g != geracao || !ativo) return; // ligação trocada ou janela fechando
        if (appSaiu || tokenSessao == 0) { var u = udp; udp = null; u?.Dispose(); FecharJanela(appSaiu ? "app saiu" : "fim"); return; }
        Base.Log($"ligacao {pkg}: caiu, procurando outro caminho (janela continua)");
        if (Camera && !camLogPedido)
        {   // câmera muda (sem quadros = sem pacote 12): o motivo fica no registro do celular
            camLogPedido = true;
            _ = Task.Run(async () =>
            {
                string? r = await ponte.ControleAsync("LOG 40 webcam", 5000);
                Base.Log("camera no celular (ligação caiu): " + (r ?? "(sem resposta)").Replace((char)0x2028, '\n'));
            });
        }
        try { cli.Close(); } catch { }
        await ReconectarAsync();
    }

    /// <summary>Thread do vídeo: anota cada quadro mostrado (para saber se o vídeo já está liso).</summary>
    void MarcarQuadro()
    {
        long agora = System.Diagnostics.Stopwatch.GetTimestamp();
        if (Interlocked.Read(ref tPrimeiroQuadro) == 0) { Interlocked.Exchange(ref tSuaveDesde, agora); Interlocked.Exchange(ref tPrimeiroQuadro, agora); }
        else if (agora - Interlocked.Read(ref tUltimoQuadro) > CORTINA_BURACO_S * Seg) Interlocked.Exchange(ref tSuaveDesde, agora);
        Interlocked.Exchange(ref tUltimoQuadro, agora);
    }

    /// <summary>Relógio da interface: tira a cortina quando o vídeo está liso (ou no tempo máximo), esmaecendo.</summary>
    void AvancarCortina()
    {
        long agora = System.Diagnostics.Stopwatch.GetTimestamp();
        if (faseCortina == 0)
        {
            long t1 = Interlocked.Read(ref tPrimeiroQuadro);
            if (t1 == 0) return;
            bool pronto = agora - t1 >= CORTINA_MIN_S * Seg && agora - Interlocked.Read(ref tSuaveDesde) >= CORTINA_LISO_S * Seg
                && agora - Interlocked.Read(ref tUltimoQuadro) < CORTINA_BURACO_S * Seg;
            if (!pronto && agora - tAberta < CORTINA_MAX_S * Seg) return;
            Base.Log(FormattableString.Invariant($"janela {pkg}: cortina sai {(agora - tAberta) / (double)Seg:F1} s após abrir ({(pronto ? "vídeo liso" : "tempo máximo")})"));
            faseCortina = 1;
            tInicioFade = agora;
        }
        float op = (float)Math.Max(0, 1 - (agora - tInicioFade) / (CORTINA_FADE_S * Seg));
        if (op <= 0) { faseCortina = 2; relogioCortina?.Stop(); }
        if (gpu != null) { gpu.OpacidadeCortina = op; gpu.Redesenhar(); }
    }

    /// <summary>Ícone do app em alta (maior imagem do .ico dos atalhos; senão o PNG da lista).</summary>
    static Bitmap? IconeGrande(string pkg, string? b64)
    {
        try { var f = AtalhosMenu.IconeDoApp(pkg); if (File.Exists(f)) { using var ic = new Icon(f, 256, 256); return ic.ToBitmap(); } } catch { }
        try { using var ms = new MemoryStream(Convert.FromBase64String(b64!)); using var b = new Bitmap(ms); return new Bitmap(b); }
        catch { return null; }
    }

    /// <summary>Gira a imagem e, se mudou de pé para deitado, a janela (mesmo centro, dentro da área útil).</summary>
    void AplicarRotacao(int rot)
    {
        if (IsDisposed || rot == rotacao) return;
        if (telaCheia && (rot & 1) == 0) SairTelaCheia(); // app ficou em pé: sai da tela cheia
        bool trocaFormato = ((rot ^ rotacao) & 1) == 1;
        Base.Log($"janela {pkg}: rotacao {rotacao} -> {rot}");
        if (mousePressionado) { Toque(3, painelVideo.PointToClient(Cursor.Position)); mousePressionado = false; } // ACTION_CANCEL
        rotacao = rot;
        if (gpu != null) gpu.Rotacao = Espelho ? 0 : rot;
        if (trocaFormato)
        {
            var centro = new Point(Left + Width / 2, Top + Height / 2);
            ClientSize = TamanhoUltra();
            if (!teste)
            {
                var area = Screen.FromPoint(centro).WorkingArea;
                Location = new Point(Math.Clamp(centro.X - Width / 2, area.Left, Math.Max(area.Left, area.Right - Width)),
                                     Math.Clamp(centro.Y - Height / 2, area.Top, Math.Max(area.Top, area.Bottom - Height)));
            }
        }
        gpu?.Redesenhar();
    }

    static async Task<bool> LerExatoAsync(Stream st, byte[] buf, int n) =>
        await st.ReadAtLeastAsync(buf.AsMemory(0, n), n, throwOnEndOfStream: false) == n;

    /// <summary>Ponto do painel -> coordenadas da tela virtual já girada (o Android injeta no espaço lógico).</summary>
    string Ponto(Point p)
    {
        bool troca = Deitada && !Espelho;
        int lw = troca ? altRemota : largRemota, lh = troca ? largRemota : altRemota;
        float x = Math.Clamp(p.X / (float)Math.Max(1, painelVideo.Width) * lw, 0, lw);
        float y = Math.Clamp(p.Y / (float)Math.Max(1, painelVideo.Height) * lh, 0, lh);
        return FormattableString.Invariant($"{x:F0} {y:F0}");
    }

    void Toque(int acao, Point p) => EnviarComando($"TOQUE {acao} {Ponto(p)}"); // 0 desce, 1 sobe, 2 move, 3 cancela

    void AoMouseDown(object? s, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Middle)
        {   // Dois cliques: tela cheia. Arrastar: move a janela (só depois de andar, para o laço de mover do Windows
            // não engolir o 2º clique)
            long agora = Environment.TickCount64;
            var d = SystemInformation.DoubleClickSize;
            if (agora - tUltimoMeio <= SystemInformation.DoubleClickTime && Math.Abs(e.X - pontoMeio.X) <= d.Width && Math.Abs(e.Y - pontoMeio.Y) <= d.Height)
            {
                tUltimoMeio = 0; meioPressionado = false;
                AlternarTelaCheia();
                return;
            }
            tUltimoMeio = agora; pontoMeio = e.Location; meioPressionado = true;
            return;
        }
        if (e.Button == MouseButtons.Left && Baixa(0x12) && !telaCheia)
        {   // Alt + esquerdo: move a janela
            ReleaseCapture(); SendMessage(Handle, 0xA1 /* WM_NCLBUTTONDOWN */, HTCAPTION, 0);
            return;
        }
        if (Camera) { CamMouseDown(e); return; }
        if (e.Button == MouseButtons.Right) EnviarComando("VOLTAR");
        else if (e.Button == MouseButtons.Left) { mousePressionado = true; Toque(0, e.Location); }
    }
    void AoMouseMove(object? s, MouseEventArgs e)
    {
        if (meioPressionado)
        {
            var d = SystemInformation.DragSize;
            if (Math.Abs(e.X - pontoMeio.X) > d.Width || Math.Abs(e.Y - pontoMeio.Y) > d.Height)
            {
                meioPressionado = false; tUltimoMeio = 0;
                if (!telaCheia) { ReleaseCapture(); SendMessage(Handle, 0xA1 /* WM_NCLBUTTONDOWN */, HTCAPTION, 0); }
            }
            return;
        }
        if (Camera) { CamMouseMove(e); return; }
        if (mousePressionado) Toque(2, e.Location);
    }
    void AoMouseUp(object? s, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Middle) meioPressionado = false;
        if (Camera) { CamMouseUp(e); return; }
        if (e.Button != MouseButtons.Left || !mousePressionado) return;
        mousePressionado = false;
        Toque(1, e.Location);
    }
    void AoMouseWheel(object? s, MouseEventArgs e)
    {
        if (Camera) { CamRoda(e); return; }
        EnviarComando($"RODA {Ponto(e.Location)} {(e.Delta > 0 ? "1.0" : "-1.0")}");
    }

    // ---- Teclado (como o scrcpy com --prefer-text): caractere pronto (WM_CHAR, com acento/AltGr) vai como TEXTO;
    // tecla de controle ou com Ctrl/Alt/Win vai como TECLA <ação> <keycode> <meta> (atalhos funcionam).
    readonly FiltroTeclado filtroTeclado;
    readonly HashSet<int> teclasEnviadas = new();

    static bool Baixa(int vk) => (GetKeyState(vk) & 0x8000) != 0;

    sealed class FiltroTeclado(JanelaApp j) : IMessageFilter
    {
        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg < 0x100 || m.Msg > 0x109 || !j.IsHandleCreated || Form.ActiveForm != j) return false;
            int r = j.TratarTecla(m.Msg, (int)(long)m.WParam, (long)m.LParam);
            if (r == 2)
            {   // tecla de texto: gera o WM_CHAR (tecla morta/AltGr) e o WinForms não vê a tecla
                TranslateMessage(m.HWnd);
                return true;
            }
            return r == 1;
        }
    }

    /// <summary>A barra de tarefas mostra a janela com o ícone e o nome do atalho do app.</summary>
    public override string AppId => AtalhosMenu.IdDoApp(pkg);
    protected override void TextoDireto(string s) { if (!Camera && s.Length is > 0 and < 5000) EnviarComando("TEXTO " + Convert.ToBase64String(Encoding.UTF8.GetBytes(s))); }

    /// <summary>0 = deixa passar, 1 = consumida, 2 = vira WM_CHAR.</summary>
    int TratarTecla(int msg, int wp, long lp)
    {
        if (Camera) return (msg == 0x100 && CamTecla(wp)) ? 1 : 0; // webcam: atalhos dos controles; o resto é do Windows
        bool estendida = (lp & (1L << 24)) != 0;
        bool altGr = Baixa(0xA5) && Baixa(0xA2); // AltGr = RAlt + LCtrl falso
        switch (msg)
        {
            case 0x102: case 0x106: // WM_CHAR, WM_SYSCHAR (controles já foram como TECLA)
                if (wp >= 0x20 && wp != 0x7F) EnviarComando("TEXTO " + Convert.ToBase64String(Encoding.UTF8.GetBytes(((char)wp).ToString())));
                return 1;
            case 0x103: case 0x107: return 1; // tecla morta: o acento sai no próximo WM_CHAR
            case 0x100: case 0x104: // KEYDOWN
            {
                if (wp is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C) return 1; // modificadores: vão no meta
                if (wp == 0x73 && Baixa(0x12) && !altGr) { SoltarTeclas(); BeginInvoke(new Action(Close)); return 1; } // Alt+F4
                if (wp == 0x1B && telaCheia) { BeginInvoke(new Action(SairTelaCheia)); return 1; } // Esc em tela cheia: sai (não é Voltar)
                int kc = VkParaKeyCodeAndroid(wp, estendida);
                if (kc == 0) return 2;
                if (EhTeclaDeTexto(wp) && !((Baixa(0x11) || Baixa(0x12)) && !altGr) && !Baixa(0x5B) && !Baixa(0x5C)) return 2;
                teclasEnviadas.Add(wp);
                EnviarComando($"TECLA 0 {kc} {MetaAtual(altGr)}");
                return 1;
            }
            case 0x101: case 0x105: // KEYUP
                if (teclasEnviadas.Remove(wp)) EnviarComando($"TECLA 1 {VkParaKeyCodeAndroid(wp, estendida)} {MetaAtual(altGr)}");
                return 1;
        }
        return 0;
    }

    void SoltarTeclas()
    {
        foreach (int vk in teclasEnviadas) EnviarComando($"TECLA 1 {VkParaKeyCodeAndroid(vk, false)} 0");
        teclasEnviadas.Clear();
    }

    static bool EhTeclaDeTexto(int vk) =>
        vk == 0x20 || (vk >= 0x30 && vk <= 0x39) || (vk >= 0x41 && vk <= 0x5A) ||
        (vk >= 0x60 && vk <= 0x6F && vk != 0x6C) || (vk >= 0xBA && vk <= 0xC0) || (vk >= 0xDB && vk <= 0xDF) || vk == 0xE2;

    static int MetaAtual(bool altGr)
    {
        int m = 0;
        if (Baixa(0xA0)) m |= 0x1 | 0x40;          // SHIFT_ON | SHIFT_LEFT_ON
        if (Baixa(0xA1)) m |= 0x1 | 0x80;          // SHIFT_RIGHT_ON
        if (!altGr)
        {
            if (Baixa(0xA2)) m |= 0x1000 | 0x2000; // CTRL_ON | CTRL_LEFT_ON
            if (Baixa(0xA3)) m |= 0x1000 | 0x4000; // CTRL_RIGHT_ON
            if (Baixa(0xA4)) m |= 0x2 | 0x10;      // ALT_ON | ALT_LEFT_ON
            if (Baixa(0xA5)) m |= 0x2 | 0x20;      // ALT_RIGHT_ON
        }
        if (Baixa(0x5B)) m |= 0x10000 | 0x20000;   // META_ON | META_LEFT_ON
        if (Baixa(0x5C)) m |= 0x10000 | 0x40000;   // META_RIGHT_ON
        if ((GetKeyState(0x14) & 1) != 0) m |= 0x100000; // CAPS_LOCK_ON
        return m;
    }

    static int VkParaKeyCodeAndroid(int vk, bool estendida) => vk switch
    {
        0x08 => 67,  // Backspace -> DEL
        0x09 => 61,  // Tab
        0x0D => estendida ? 160 : 66, // Enter (numérico = NUMPAD_ENTER)
        0x13 => 121, // Pause -> BREAK
        0x14 => 115, // CapsLock
        0x1B => 4,   // Esc -> BACK
        0x20 => 62,  // Espaço
        0x21 => 92, 0x22 => 93, // PageUp, PageDown
        0x23 => 123, 0x24 => 122, // End, Home
        0x25 => 21, 0x26 => 19, 0x27 => 22, 0x28 => 20, // setas
        0x2C => 120, // PrintScreen -> SYSRQ
        0x2D => 124, // Insert
        0x2E => 112, // Delete -> FORWARD_DEL
        >= 0x30 and <= 0x39 => 7 + (vk - 0x30),   // 0..9
        >= 0x41 and <= 0x5A => 29 + (vk - 0x41),  // A..Z
        0x5D => 82,  // Menu
        >= 0x60 and <= 0x69 => 144 + (vk - 0x60), // numérico 0..9
        0x6A => 155, 0x6B => 157, 0x6D => 156, 0x6E => 158, 0x6F => 154, // * + - . /
        >= 0x70 and <= 0x7B => 131 + (vk - 0x70), // F1..F12
        0x90 => 143, 0x91 => 116, // NumLock, ScrollLock
        0xBA => 74, 0xBB => 70, 0xBC => 55, 0xBD => 69, 0xBE => 56, 0xBF => 76, 0xC0 => 68, // ; = , - . / `
        0xDB => 71, 0xDC => 73, 0xDD => 72, 0xDE => 75, 0xE2 => 73, // [ \ ] ' \(ABNT)
        _ => 0
    };

    /// <summary>Clique numa notificação com a janela já aberta: o motor abre o item dela nesta tela.</summary>
    public void AbrirNotificacao(string k, int i) => EnviarComando($"NOTIF {k} {i}");

    void EnviarComando(string cmd)
    {
        lock (travaEnvio) { try { fluxo?.Write(Encoding.UTF8.GetBytes(cmd + "\n")); } catch { } }
    }

    static Icon? IconeDoAtalho(string pkg)
    {
        try { var f = AtalhosMenu.IconeDoApp(pkg); return File.Exists(f) ? new Icon(f) : null; } catch { return null; }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Mesmo AppUserModelID do atalho: a barra de tarefas mostra o app e "Fixar" relança pelo atalho
        AtalhosMenu.MarcarJanela(Handle, pkg, nomeApp);
        if (gpu == null)
        {
            gpu = new VideoGpu(painelVideo.Handle, painelVideo.ClientSize.Width, painelVideo.ClientSize.Height, RaioRel, CorMoldura, iconeGrande);
            // Tamanho real do vídeo (o celular pode reduzir o pedido na tela cheia): o toque segue ele
            gpu.TamanhoMudou = (vw, vh) => { try { BeginInvoke(new Action(() => (largRemota, altRemota) = (vw, vh))); } catch { } };
            iconeGrande = null;
            painelVideo.Gpu = gpu; PorMoldura();
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        AtalhosMenu.DesmarcarJanela(Handle);
        ativo = false;
        Application.RemoveMessageFilter(filtroTeclado);
        ponte.ViaMudou -= AoMudarVia;
        relogioLigacao?.Dispose();
        EnviarComando("FECHAR");
        try { cliente?.Close(); } catch { }
        udp?.Dispose();
        filaVideo.Writer.TryComplete();
        if (wifiStreaming) { wifiStreaming = false; WifiStreaming.Desligar(); }
        try { som?.Dispose(); } catch { }
        try { gpu?.Dispose(); } catch { }
        relogioCortina?.Stop(); relogioCortina?.Dispose();
        if (Camera) FecharOpcoesCamera();
        if (Camera && !teste) { CameraVirtual.Congelada = false; _ = Task.Run(CameraVirtual.Desligar); }
        base.OnFormClosing(e);
    }

    /// <summary>Painel do vídeo: a placa desenha no HWND (swap chain), o GDI não pinta nada.</summary>
    sealed class PainelVideo : Panel
    {
        public PainelVideo() => SetStyle(ControlStyles.Opaque | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        public VideoGpu? Gpu;
        public Func<Point, bool>? NaBorda;
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x84 && NaBorda != null) // WM_NCHITTEST nas bordas: passa para a janela (mover/redimensionar)
            {
                long lp = (long)m.LParam;
                if (NaBorda(PointToClient(new Point(unchecked((short)lp), unchecked((short)(lp >> 16)))))) { m.Result = -1; return; } // HTTRANSPARENT
            }
            base.WndProc(ref m);
        }
        protected override void OnPaint(PaintEventArgs e) => Gpu?.Redesenhar();
        protected override void OnResize(EventArgs e) { base.OnResize(e); Gpu?.Redimensionar(ClientSize.Width, ClientSize.Height); }
    }
}
