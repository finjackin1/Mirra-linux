using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Vortice.Direct2D1;
using Color4 = Vortice.Mathematics.Color4;
using RectD = Vortice.Mathematics.Rect;
using SizeI = Vortice.Mathematics.SizeI;
using D2DAlpha = Vortice.DCommon.AlphaMode;
using D2DPixelFormat = Vortice.DCommon.PixelFormat;
using Format = Vortice.DXGI.Format;

namespace Mirra;

/// <summary>
/// Webcam, proposta D (escolhida por ele 20/12; protótipo docs/prototipos/camera/proposta-D.html), como nos celulares:
/// no alto Seguir rosto (esq.), ícones do que está ligado + Ajustes + Fechar (dir.); trilho de captura à direita
/// (em pé: embaixo) = trocar câmera / disparador com Foto|Vídeo / última captura; lentes como bolinhas ao lado, zoom
/// contínuo entre lentes e régua que aparece ao girar a roda. Seguindo rosto: roda = zoom no rosto e setas nas bordas.
/// QR lido: quadrado no código e um botão embaixo. Tudo desenhado no Direct2D só na janela (a câmera virtual recebe o
/// vídeo sem os controles); Ajustes (grade 4x2 que desliza para cada ajuste) = JanelaCamOpcoes.
/// </summary>
sealed partial class JanelaApp
{
    enum Cc { Seguir, Ativo0, Ativo1, Ativo2, Ativo3, Ativo4, Ativo5, Fechar, Lente0, Lente1, Lente2, Cam, P1, Disp, P2, Ultima, MPro, MFoto, MVideo,
        Ficha0, Ficha1, Ficha2, Ficha3, Ficha4, DAuto, DRegua, Histo, Sol, QrAcao, N }

    sealed class Leiaute
    {
        public readonly RectangleF[] R = new RectangleF[(int)Cc.N];
        public readonly bool[] Vis = new bool[(int)Cc.N];
        public RectangleF Trilho, Lentes, Modos, Rec, Fichas, Dial;
        public float PrecW, PrecH; // tamanho mínimo para tudo caber nesta escala
    }

    // ---------------------------------------------------------------- estado
    internal Action<string, int>? CamOpcaoMudou;  // Janela salva (nome, valor) em opc
    internal Func<string, int, int>? CamOpcLer;   // Janela lê opc (nome, padrão)
    internal bool CamFlash, CamSom = true;
    internal int CamFlashN = 60, CamEv, CamFoco, CamFocoD = 60;
    readonly float[] camZl = new float[2];        // zoom 0..100 (escala log da faixa toda): frontal, traseira
    bool camModoVideo;                            // Foto | Vídeo embaixo do disparador
    float camBaseEnviada = -1;                    // lente física mandada ao celular (CONTROL_ZOOM_RATIO)
    // ativos no alto: (subpágina da folha, ícone, texto, dica)
    (string K, string Ico, string T, string D)[] camAtivos = [];
    readonly Dictionary<string, long> camAtivoDesde = new();   // quando cada ícone apareceu (animação de entrada)
    readonly float[] camLenteOn = new float[3];                // 0 bolinha 34, 1 a da vez 42 (animado)
    long camReguaAte, camTrocaDesde, camModoDesde, camGravaMudou; float camReguaOp, camMiolo; // miolo: 0 círculo, 1 quadrado gravando
    volatile Bitmap? camVooBmp; long camVooDesde; ID2D1Bitmap? camVooD2d; Bitmap? camVooDesenhado;
    float camGiroCam; // ícone de trocar câmera: 0 ou 180 graus (animado)
    // o que a câmera do celular deixa (pacote 13)
    bool infoFrontal = true; float infoZMin = 1, infoZMax = 1, infoTele, infoPassoEv = 1 / 3f, infoFocoMin;
    int infoForca, infoEvMin, infoEvMax, infoMaxAf;
    bool infoChegou;

    static readonly Color4 CorAc = C(0x60, 0xCD, 0xFF), CorAcTexto = C(0x99, 0xEB, 0xFF), Branco = new(1, 1, 1, 1);
    static readonly Color4 T2 = new(1, 1, 1, .773f), T3 = new(1, 1, 1, .529f), Preto = new(0, 0, 0, 1);
    static readonly Color4 CtlH = new(1, 1, 1, .082f), CtlP = new(1, 1, 1, .031f), Ctl = new(1, 1, 1, .059f), Liga16 = new(1, 1, 1, .16f);
    static readonly Color4 AcF = new(96 / 255f, 205 / 255f, 1, .18f), Vermelho = C(0xE5, 0x48, 0x4D), Verde = C(0x6C, 0xCB, 0x5F);
    static Color4 C(int r, int g, int b, float a = 1) => new(r / 255f, g / 255f, b / 255f, a);

    readonly LeitorQr camQr = new();
    volatile bool camEspelho, camFluxoTras; // espelho só na janela: caixas, cliques e arrasto passam por NaImagem/NaJanela
    void EspelharJanela(bool liga) { camEspelho = liga; if (gpu != null) { gpu.Espelhar = liga; gpu.Redesenhar(); } }
    /// <summary>Posição horizontal (0..1) da janela na imagem do celular, e o contrário.</summary>
    float NaImagem(float x) => camEspelho ? 1 - x : x;
    RectangleF NaJanela(RectangleF r) => camEspelho ? new(1 - r.Right, r.Y, r.Width, r.Height) : r;
    volatile int camHover = -1, camApertado = -1, camRostoHover = -1;
    readonly float[] camRealce = new float[(int)Cc.N];
    volatile Leiaute? camLei;
    long camUltDesenho;
    float camEsc = 1f, camEscBase = 1f; // base = DPI; camEsc encolhe quando a janela é pequena demais
    ToolTip? camDica;
    JanelaCamOpcoes? camOpcoes;
    string? camPainel;              // Ajustes aberto ("" grade, flash, exp, foco, mais)
    long camPainelFechou; string? camPainelFechado;
    volatile bool camEscolher;      // Seguir ligado, esperando o clique no rosto
    // ocioso: controles somem depois de 3 s parado
    long camUltMexeu; volatile bool camDentro = true; float camVis = 1;
    // arrastar, roda, cliques
    bool camAbaixo, camArrastando;
    Point camPontoAbaixo;
    RectangleF camRecAbaixo;
    int camPosXAbaixo, camPosYAbaixo;
    long camUltEnvio, camUltRoda, camZoomMexido, camUltCliqueZ;
    // aviso no alto
    volatile string? camAviso; long camAvisoAte, camAvisoDesde;
    // QR: texto, caixa (0..1 da janela, suavizada), até quando aparece, botão acabou de agir
    volatile string? camQrTexto; RectangleF camQrAlvo, camQrMostra; long camQrVisto, camQrFeito; float camQrOp;
    // foco no ponto (animação), disparo da foto
    PointF camFocoPt; long camFocoDesde, camDisparoDesde;
    // foto e gravação
    volatile bool camQuerFoto;
    volatile GravadorMp4? camGravador;
    long camGravaDesde;
    volatile Bitmap? camUltimaMini; volatile bool camUltimaVideo; volatile string? camUltimaArq; Bitmap? camUltimaMiniDesenhada;
    long camUltimaDesde;
    // rostos na janela (0..1) e se é o seguido
    volatile (int Id, RectangleF R, bool Alvo)[] camCaixas = [];
    // salvar sem gravar o arquivo a cada passo
    readonly Dictionary<string, int> camSalvar = new();
    System.Windows.Forms.Timer? camRelogioSalvar;
    // Direct2D
    ID2D1RenderTarget? camAlvo;
    ID2D1SolidColorBrush? camPincel;
    ID2D1LinearGradientBrush? camDegrade;
    ID2D1Bitmap? camMiniD2d;
    float camDegradeAlt;
    readonly Dictionary<string, (ID2D1Bitmap Bmp, float W, float H)> camTextos = new();
    static readonly Dictionary<string, (float W, float H)> camMedidas = new();

    bool Seguindo => CamAuto && !camEscolher;
    /// <summary>Caixas dos rostos (e clicar nelas) só sem rosto selecionado: escolhendo, ou Seguir sem ninguém seguido.</summary>
    bool MostraRostos => camEscolher || camTudo || (CamAuto && camSeguido < 0);
    bool Traseira => !infoFrontal;
    int ZlIdx => Traseira ? 1 : 0;

    // ---------------------------------------------------------------- lentes e zoom
    // Zoom contínuo como nos celulares (iPhone, Galaxy): as lentes são atalhos; a câmera troca de lente física sozinha
    // ao passar de 1× e da tele. Faixa: traseira = mínimo..máximo do celular; frontal = 1..4. "Manter a nitidez" = até 3× da maior lente.
    bool TemUw => infoZMin < 0.95f;
    bool TemTele => infoTele > 1.5f;
    (float Min, float Max) Faixa()
    {
        if (!Traseira) return (1f, CamLimite ? 3f : 4f);
        float min = TemUw ? infoZMin : 1f, topo = TemTele ? infoTele : 1f;
        float max = Math.Max(topo, infoZMax);
        if (CamLimite) max = Math.Min(max, topo * 3);
        return (min, Math.Max(min * 1.01f, max));
    }
    /// <summary>Atalhos (bolinhas): traseira 0,6 / 1 / tele; frontal 1 / 2.</summary>
    float[] Lentes()
    {
        if (!Traseira) return [1f, 2f];
        var l = new List<float>(3);
        if (TemUw) l.Add(infoZMin);
        l.Add(1f);
        if (TemTele) l.Add(infoTele);
        return l.ToArray();
    }
    float Razao() { var (a, b) = Faixa(); return a * MathF.Pow(b / a, Math.Max(0, camZl[ZlIdx]) / 100f); }
    float ZlDe(float r) { var (a, b) = Faixa(); return Math.Clamp(MathF.Log(r / a) / MathF.Log(b / a) * 100, 0, 100); }
    /// <summary>Lente "da vez": a maior que não passa do zoom atual (ela mostra o valor exato).</summary>
    int LenteDaVez() { var ls = Lentes(); float r = Razao(); int k = 0; for (int i = 0; i < ls.Length; i++) if (r >= ls[i] - .001f) k = i; return k; }
    /// <summary>Lente física para o CONTROL_ZOOM_RATIO: a maior lente de verdade que não passa do zoom.</summary>
    float BaseFisica() { if (!Traseira) return 1f; float r = Razao(), b = TemUw ? infoZMin : 1f; if (r >= 1 - .001f) b = 1f; if (TemTele && r >= infoTele - .001f) b = infoTele; return b; }
    static string Fx(float v) => (v < 10 ? (MathF.Round(v * 10) / 10).ToString("0.#", CultureInfo.GetCultureInfo("pt-BR")) : MathF.Round(v).ToString(CultureInfo.InvariantCulture)) + "×";
    static string FxSem(float v) => Fx(v)[..^1];

    /// <summary>Lente física (só quando muda) e zoom do recorte (o resto) para o celular.</summary>
    void EnviarZoom(bool forcar = false)
    {
        float b = BaseFisica();
        if (forcar || MathF.Abs(b - camBaseEnviada) > .001f) { EnviarComando($"CAM LENTE {(int)Math.Round(b * 1000)}"); camBaseEnviada = b; }
        EnviarComando($"CAM ZOOMX {(int)Math.Round(Razao() / b * 1000)}");
    }

    static string ChaveZl(int i) => i == 1 ? "camZlTr" : "camZlF";

    // ---------------------------------------------------------------- início
    void LerTamanhoCamera()
    {
        if (CamOpcLer is not { } ler) return;
        int tp = ler("camTam", 0), tr = ler("camTamR", 0);
        if (tp >= 100) camFracaoP = Math.Min(1.0, tp / 1000.0);
        if (tr >= 100) camFracaoR = Math.Min(1.0, tr / 1000.0);
    }

    /// <summary>Antes do Show, com as opções já definidas: a janela nasce em pé/deitada e no tamanho salvo. Mudar o formato
    /// logo depois de mostrar pode se perder no Wayland (a resposta do sistema ainda traz o tamanho antigo).</summary>
    internal void PrepararCamera()
    {
        LerTamanhoCamera();
        ClientSize = TamanhoUltra();
        if (!teste) Location = PosicaoInicial();
    }

    void IniciarControlesCamera()
    {
        LerTamanhoCamera();
        var centro = new Point(Left + Width / 2, Top + Height / 2);
        ClientSize = TamanhoUltra();
        if (!teste) Location = PosicaoNaArea(centro);
        camEsc = camEscBase = DeviceDpi / 96f;
        if (CamOpcLer is { } ler)
        {
            CamFlash = false; CamFlashN = Math.Clamp(ler("camFlashN", 60), 10, 100);
            CamEv = Math.Clamp(ler("camEv", 0), -6, 6); CamFoco = Math.Clamp(ler("camFoco", 0), 0, 2);
            CamFocoD = Math.Clamp(ler("camFocoD", 60), 0, 100); CamSom = true;
            int modo = Math.Clamp(ler("camModo", 0), 0, 2); camModoVideo = modo == 1; camPro = modo == 2; camModoPos = ModoIdx; camProOp = camPro ? 1 : 0;
            LerOpcoesE(ler);
            for (int i = 0; i < 2; i++) camZl[i] = Math.Clamp(ler(ChaveZl(i), -10), -10, 1000) / 10f; // -1 = ainda não escolhido (começa em 1×)
        }
        if (CamFoco == 1) CamFoco = 0; // foco no ponto não vale entre aberturas (o ponto era de outra cena)
        infoFrontal = !CamTraseira;
        camDica = new ToolTip { InitialDelay = 500, ReshowDelay = 80, AutoPopDelay = 6000 };
        painelVideo.MouseLeave += (_, _) => { MudarHover(-1); camRostoHover = -1; camDentro = false; camUltMexeu = Environment.TickCount64 - 2300; };
        painelVideo.MouseEnter += (_, _) => { camDentro = true; Mexeu(); };
        camRelogioSalvar = new System.Windows.Forms.Timer { Interval = 600 };
        camRelogioSalvar.Tick += (_, _) =>
        {
            camRelogioSalvar.Stop();
            foreach (var (k, v) in camSalvar) CamOpcaoMudou?.Invoke(k, v);
            camSalvar.Clear();
        };
        // o celular tirou a câmera (outro app, desbloqueio por rosto): a imagem para e o motor liga de novo sozinho; aqui só avisa
        camRelogioParada = new System.Windows.Forms.Timer { Interval = 500 };
        camRelogioParada.Tick += (_, _) => VerParada();
        camRelogioParada.Start();
        LocationChanged += (_, _) => camOpcoes?.Esconder();
        _ = CriarFolha().PrepararAsync(); // WebView2 já ligado: o primeiro clique direito não espera
        if (gpu != null) gpu.Sobreposicao = DesenharControlesCamera;
        camQr.Leu += (texto, caixa, novo) =>
        {
            camQrTexto = texto;
            if (!caixa.IsEmpty) camQrAlvo = caixa;
            Interlocked.Exchange(ref camQrVisto, Environment.TickCount64);
            if (novo) Base.Log($"webcam: qr lido ({texto.Length} caracteres, {TipoQr(texto)})");
        };
        Mexeu();
    }

    System.Windows.Forms.Timer? camRelogioParada; bool camParada;
    void VerParada()
    {
        long ult = Interlocked.Read(ref tUltimoQuadro);
        if (ult == 0) return;
        double s = (System.Diagnostics.Stopwatch.GetTimestamp() - ult) / (double)Seg;
        if (s > 1.8)
        {
            if (!camParada) Base.Log("webcam: imagem parada, esperando o celular");
            camParada = true; Avisar("O celular pausou a câmera. Volta sozinha quando ela ficar livre", 1200);
        }
        else if (camParada) { camParada = false; Base.Log("webcam: imagem voltou"); Avisar("Câmera de volta"); }
    }

    /// <summary>Opções guardadas mandadas ao celular no começo da sessão (o zoom vai quando a câmera disser os limites).</summary>
    void EnviarControlesIniciais()
    {
        EnviarComando($"CAM FLASHN {CamFlashN}");
        EnviarComando($"CAM FLASH {(CamFlash ? 1 : 0)}");
        EnviarComando($"CAM EV {CamEv}");
        EnviarComando($"CAM FOCOD {CamFocoD}");
        EnviarComando($"CAM FOCO {CamFoco}");
        EnviarControlesE();
    }

    /// <summary>Thread do vídeo: quadro NV12 vai para a câmera virtual, o QR, a foto e a gravação.</summary>
    unsafe void CopiaWebcam(byte* dados, int pitch, int altTex, int larg, int alt)
    {
        CameraVirtual.Publicar(dados, pitch, altTex, larg, alt);
        if (CamQr) camQr.Alimentar(dados, pitch, larg, alt, false);
        camGravador?.Quadro(dados, pitch, altTex, larg, alt);
        if (CamAnalisa) Analisar(dados, pitch, altTex, larg, alt);
        if (camMiniVideo is { } va)
        {   // miniatura do vídeo que acabou de ser salvo: o quadro de agora
            camMiniVideo = null;
            try { using var b = Nv12ParaBitmap(dados, pitch, altTex, larg, alt); NovaUltima(b, va, true); }
            catch (Exception e) { Base.Log("webcam: miniatura: " + e.Message); }
        }
        if (camQuerFoto)
        {
            camQuerFoto = false;
            try
            {
                var bmp = Nv12ParaBitmap(dados, pitch, altTex, larg, alt);
                Task.Run(() => SalvarFoto(bmp));
            }
            catch (Exception e) { Base.Log("webcam: foto: " + e.Message); }
        }
    }

    internal bool CamPrecisaQuadro => camQuerFoto || camGravador != null || camMiniVideo != null || CamAnalisa;

    Point PosicaoNaArea(Point centro)
    {
        var area = Screen.FromPoint(centro).WorkingArea;
        return new Point(Math.Clamp(centro.X - Width / 2, area.Left, Math.Max(area.Left, area.Right - Width)),
                         Math.Clamp(centro.Y - Height / 2, area.Top, Math.Max(area.Top, area.Bottom - Height)));
    }

    // ---------------------------------------------------------------- leiaute (unidades do protótipo x escala)

    /// <summary>Monta na escala do DPI; se não couber, encolhe tudo (controles e texto) até caber.</summary>
    Leiaute Montar(float W, float H)
    {
        camEsc = camEscBase;
        var L = MontarCom(W, H);
        float f = Math.Min(W / L.PrecW, H / L.PrecH);
        if (f < 1) { camEsc = camEscBase * Math.Max(0.4f, f * 0.97f); L = MontarCom(W, H); }
        return L;
    }

    // tamanhos da proposta E (px a 96 dpi; docs/prototipos/camera/proposta-E.html)
    static readonly string[] NomesModo = ["Pro", "Foto", "Vídeo"];
    int ModoIdx => camPro ? 0 : camModoVideo ? 2 : 1;

    Leiaute MontarCom(float W, float H)
    {
        var L = new Leiaute();
        float e = camEsc;
        float S(float v) => v * e;
        var R = L.R; var V = L.Vis;
        bool ret = CamRetrato;
        long agora = Environment.TickCount64;

        // alto: Seguir rosto (esq.); ícones do que está ligado + Fechar (dir.)
        float pw = ret ? S(40) : S(12 + 18 + 9 + 16) + Medir(TextoSeguir(), S(14), "texto").W;
        R[(int)Cc.Seguir] = new RectangleF(S(16), S(14), pw, S(40));
        R[(int)Cc.Fechar] = new RectangleF(W - S(14) - S(44), S(14), S(44), S(44));
        V[(int)Cc.Seguir] = V[(int)Cc.Fechar] = true;
        camAtivos = Ativos();
        float x = R[(int)Cc.Fechar].X - S(8) - S(4);
        for (int i = camAtivos.Length - 1; i >= 0; i--)
        {
            x -= S(30);
            R[(int)Cc.Ativo0 + i] = new RectangleF(x, S(14 + 7), S(30), S(30));
            V[(int)Cc.Ativo0 + i] = true;
            x -= S(2);
        }
        float ativosW = camAtivos.Length * S(32);

        // histograma (16, 66): 168x84, grande 300x190
        if (camHistoOp > 0.01f)
        {
            float g = camHistoG;
            R[(int)Cc.Histo] = new RectangleF(S(16), S(ret ? 62 : 66), S(168 + 132 * g), S(84 + 106 * g));
            V[(int)Cc.Histo] = camHistoOp > .5f;
        }

        // coluna do disparo: deitada = 112 px à direita; em pé = 150 px embaixo
        if (!ret)
        {
            float c0 = W - S(112), m = H / 2;
            L.Trilho = new RectangleF(c0, 0, S(112), H);
            R[(int)Cc.Cam] = new RectangleF(c0 + S(34), m - S(160), S(44), S(44));
            R[(int)Cc.P1] = new RectangleF(c0 + S(38), m - S(94), S(36), S(36));
            R[(int)Cc.Disp] = new RectangleF(c0 + S(21), m - S(36), S(72), S(72));
            R[(int)Cc.P2] = new RectangleF(c0 + S(38), m + S(58), S(36), S(36));
            R[(int)Cc.Ultima] = new RectangleF(c0 + S(33), m + S(116), S(46), S(46));
        }
        else
        {
            L.Trilho = new RectangleF(0, H - S(150), W, S(150));
            R[(int)Cc.Cam] = new RectangleF(W - S(30 + 44), H - S(34 + 44), S(44), S(44));
            R[(int)Cc.Ultima] = new RectangleF(S(30), H - S(33 + 46), S(46), S(46));
            R[(int)Cc.Disp] = new RectangleF(W / 2 - S(36), H - S(20 + 72), S(72), S(72));
            R[(int)Cc.P1] = new RectangleF(W / 2 - S(98), H - S(38 + 36), S(36), S(36));
            R[(int)Cc.P2] = new RectangleF(W / 2 + S(62), H - S(38 + 36), S(36), S(36));
        }
        V[(int)Cc.Cam] = V[(int)Cc.Disp] = V[(int)Cc.Ultima] = true;
        V[(int)Cc.P1] = V[(int)Cc.P2] = camPro && camProOp > .5f;

        // modos Pro | Foto | Vídeo (fita: o escolhido fica no meio)
        {
            int sel = ModoIdx;
            var ws = new float[3];
            for (int i = 0; i < 3; i++) ws[i] = Medir(NomesModo[i], S(i == sel ? 14 : 13), i == sel ? "semi" : "texto").W + S(8);
            RectangleF uni = RectangleF.Empty;
            if (!ret)
            {
                float xr = W - S(112);
                for (int i = 0; i < 3; i++)
                {
                    var r = new RectangleF(xr - ws[i], H / 2 - S(15) + (i - camModoPos) * S(30), ws[i], S(30));
                    R[(int)Cc.MPro + i] = r; V[(int)Cc.MPro + i] = true;
                    uni = uni.IsEmpty ? r : RectangleF.Union(uni, r);
                }
            }
            else
            {
                var o = new float[3]; float acc = 0;
                for (int i = 0; i < 3; i++) { o[i] = acc; acc += ws[i]; }
                int a = Math.Clamp((int)MathF.Floor(camModoPos), 0, 2), b = Math.Min(2, a + 1);
                float f = camModoPos - a, ca = o[a] + ws[a] / 2, cb = o[b] + ws[b] / 2, c = ca + (cb - ca) * f;
                for (int i = 0; i < 3; i++)
                {
                    var r = new RectangleF(W / 2 - c + o[i], H - S(104 + 30), ws[i], S(30));
                    R[(int)Cc.MPro + i] = r; V[(int)Cc.MPro + i] = true;
                    uni = uni.IsEmpty ? r : RectangleF.Union(uni, r);
                }
            }
            L.Modos = uni;
        }

        // zoom: pílula de vidro com as lentes (38 px, 6 entre elas, 5 de borda)
        {
            int n = Seguindo ? 1 : Lentes().Length;
            float comp = S(10 + 38 * n + 6 * (n - 1));
            L.Lentes = !ret ? new RectangleF(W - S(186) - S(48), H / 2 - comp / 2, S(48), comp)
                            : new RectangleF(W / 2 - comp / 2, H - S(144) - S(48), comp, S(48));
            for (int k = 0; k < n; k++)
            {
                R[(int)Cc.Lente0 + k] = !ret ? new RectangleF(L.Lentes.X + S(5), L.Lentes.Y + S(5) + k * S(44), S(38), S(38))
                                             : new RectangleF(L.Lentes.X + S(5) + k * S(44), L.Lentes.Y + S(5), S(38), S(38));
                V[(int)Cc.Lente0 + k] = true;
            }
        }

        // Pro: fichas embaixo + dial (Auto + régua) em cima delas
        if (camProOp > 0.01f)
        {
            var fs = FichasPro();
            float soma = 0; var cw = new float[fs.Length];
            for (int i = 0; i < fs.Length; i++)
            {
                cw[i] = Math.Max(S(ret ? 58 : 78), Math.Max(Medir(fs[i].Valor, S(13), "semi").W, Medir(fs[i].Nome, S(10), "texto").W) + S(20));
                soma += cw[i];
            }
            float fw = S(10) + soma + S(4) * (fs.Length - 1), cx = ret ? W / 2 : W / 2 - S(60);
            float baixo = ret ? H - S(196) : H - S(18), sobe = (1 - camProOp) * S(20);
            L.Fichas = new RectangleF(cx - fw / 2, baixo - S(52) + sobe, fw, S(52));
            float xx = L.Fichas.X + S(5);
            for (int i = 0; i < fs.Length; i++)
            {
                R[(int)Cc.Ficha0 + i] = new RectangleF(xx, L.Fichas.Y + S(5), cw[i], S(42));
                V[(int)Cc.Ficha0 + i] = camPro && camProOp > .5f;
                xx += cw[i] + S(4);
            }
            if (camDialOp > 0.01f)
            {
                float dw = S(ret ? 320 : 440), dh = S(72) * camDialOp;
                L.Dial = new RectangleF(cx - dw / 2, L.Fichas.Y - S(10) - dh, dw, dh);
                bool temAuto = camDialK != 2; // Brilho não tem Auto
                float aw = temAuto ? Medir("Auto", S(12), "semi").W + S(24) : 0;
                R[(int)Cc.DAuto] = new RectangleF(L.Dial.X + S(12), L.Dial.Y + S(10) + S(12), aw, S(30));
                V[(int)Cc.DAuto] = temAuto && camDialK >= 0 && camDialOp > .5f;
                float rx = L.Dial.X + S(12) + (temAuto ? aw + S(10) : 0);
                R[(int)Cc.DRegua] = new RectangleF(rx, L.Dial.Y + S(10), L.Dial.Right - S(12) - rx, S(54));
                V[(int)Cc.DRegua] = camDialK >= 0 && camDialOp > .5f;
            }
        }

        // sol do brilho ao lado do foco tocado
        if (agora < camSolAte || camSolArrasta)
        {
            R[(int)Cc.Sol] = new RectangleF(camFocoPt.X + S(52), camFocoPt.Y - S(60), S(30), S(120));
            V[(int)Cc.Sol] = true;
        }

        // gravando: pílula no alto, no meio
        if (camGravador != null)
        {
            float rw = S(12 + 9 + 8 + 14) + Medir(TextoRec(), S(14), "semi").W;
            L.Rec = new RectangleF((W - rw) / 2, S(16), rw, S(30));
        }
        // botão do QR: embaixo do quadrado (em cima, perto do fim), dentro da janela
        if (camQrOp > 0.01f && camQrTexto is { } qt && !camQrMostra.IsEmpty)
        {
            var (_, t1, t2) = InfoQr(qt);
            float tw = Math.Max(Medir(t1, S(14), "semi").W, Medir(t2, S(12), "texto").W);
            float bw2 = Math.Min(S(260), S(12 + 18 + 10 + 14) + tw), bh = S(44);
            var m = QrNaJanela(W, H);
            float bx = m.X + m.Width / 2 - bw2 / 2, by = m.Bottom + S(14);
            if (by + bh > H - S(64)) by = m.Y - bh - S(14);
            bx = Math.Max(S(8), Math.Min(W - bw2 - S(8), bx));
            R[(int)Cc.QrAcao] = new RectangleF(bx, by, bw2, bh);
            V[(int)Cc.QrAcao] = true;
        }
        // espaço mínimo para nada se encostar
        float alto = S(16) + pw + S(8) + ativosW + S(4 + 8 + 44 + 14);
        if (!ret)
        {
            L.PrecW = Math.Max(alto, S(camPro ? 800 : 420));
            L.PrecH = S(camPro ? 380 : 360);
        }
        else
        {
            L.PrecW = Math.Max(alto, S(camPro ? 336 : 300));
            L.PrecH = S(camPro ? 196 + 52 + 10 + 72 + 66 + 24 : 360);
        }
        return L;
    }

    string TextoSeguir() => camEscolher ? "Escolha o rosto" : Seguindo ? "Seguindo rosto" : "Seguir rosto";
    static string Ev(int tercos) => tercos == 0 ? "0,0" : (tercos > 0 ? "+" : "−") + (Math.Abs(tercos) / 3f).ToString("0.0", CultureInfo.GetCultureInfo("pt-BR"));
    static string DistTxt(int d) { if (d > 92) return "∞"; double m = .1 * Math.Pow(60, d / 100.0); return m < 1 ? Math.Round(m * 100) + " cm" : m.ToString("0.0", CultureInfo.GetCultureInfo("pt-BR")) + " m"; }
    string TextoLente(int k) { if (Seguindo) return CamZoom + "%"; var ls = Lentes(); return k == LenteDaVez() ? Fx(Razao()) : FxSem(ls[k]); }
    string TextoRec() { long s = Math.Max(0, (Environment.TickCount64 - camGravaDesde) / 1000); return $"{s / 60:00}:{s % 60:00}"; }

    /// <summary>O que está fora do padrão, como ícone amarelo no alto (como o Galaxy); clique abre aquele ajuste na folha.</summary>
    (string K, string Ico, string T, string D)[] Ativos()
    {
        var a = new List<(string, string, string, string)>(6);
        if (CamFlash && (!Traseira || infoForca > 0)) a.Add(("luz", Traseira ? "" : "", "", (Traseira ? "Lanterna " : "Tela acesa ") + CamFlashN + "%"));
        if (camTimer > 0) a.Add(("timer", "", "", $"Timer {camTimer} s"));
        if (camProp != 0) a.Add(("prop", "", "", "Proporção " + NomeProp(camProp)));
        if (camFiltro != 0 || camEstudio) a.Add(("filtros", "", "", camEstudio ? "Realce" + (camFiltro != 0 ? " + " + Filtros[camFiltro].Nome : "") : "Filtro " + Filtros[camFiltro].Nome));
        if (AwbEfetivo != 0) a.Add(("branco", "", "", "Branco " + TextoBranco()));
        if (camTrava) a.Add(("brilho", "", "", "Foco e brilho travados"));
        return a.ToArray();
    }

    Cc Em(Point p)
    {
        var L = camLei;
        if (L == null) return (Cc)(-1);
        if (L.Vis[(int)Cc.QrAcao] && L.R[(int)Cc.QrAcao].Contains(p)) return Cc.QrAcao;
        if (L.Vis[(int)Cc.Sol] && RectangleF.Inflate(L.R[(int)Cc.Sol], 6 * camEsc, 0).Contains(p)) return Cc.Sol;
        if (camVis < 0.5f) return (Cc)(-1);
        for (int i = 0; i < (int)Cc.Sol; i++)
        {
            if (!L.Vis[i]) continue;
            var c = (Cc)i;
            var r = L.R[i];
            if (c is >= Cc.MPro and <= Cc.MVideo && camGravador != null) continue;
            bool dentro = c is Cc.Disp or Cc.Cam or Cc.P1 or Cc.P2 or >= Cc.Lente0 and <= Cc.Lente2
                ? Vector2.DistanceSquared(new Vector2(p.X, p.Y), new Vector2(r.X + r.Width / 2, r.Y + r.Height / 2)) <= r.Width * r.Width / 4
                : r.Contains(p);
            if (dentro) return c;
        }
        return (Cc)(-1);
    }

    /// <summary>Em cima de algo que não é a imagem (barra, pílula, fichas): não foca nem arrasta.</summary>
    bool NaFaixa(Point p)
    {
        var L = camLei;
        if (L == null || camVis < 0.5f) return false;
        return L.Lentes.Contains(p) || L.Modos.Contains(p) || (camPro && (L.Fichas.Contains(p) || (camDialOp > .5f && L.Dial.Contains(p))));
    }

    string Dica(Cc c) => c switch
    {
        Cc.Seguir => (Seguindo ? "Seguindo um rosto (clique para parar). Clique em outro rosto para trocar" : camEscolher ? "Clique num rosto da imagem (Esc cancela)" : "Seguir rosto: a câmera acompanha a pessoa") + "   F",
        >= Cc.Ativo0 and <= Cc.Ativo5 => (int)c - (int)Cc.Ativo0 < camAtivos.Length ? camAtivos[(int)c - (int)Cc.Ativo0].D + (camAtivos[(int)c - (int)Cc.Ativo0].K == "filtros" ? " (clique para mudar)" : " (clique para desligar)") : "",
        Cc.Fechar => "Fechar a câmera",
        >= Cc.Lente0 and <= Cc.Lente2 => Seguindo ? "Zoom no rosto: gire a roda (duplo clique volta ao padrão)"
            : (int)c - (int)Cc.Lente0 < Lentes().Length ? "Lente " + Fx(Lentes()[(int)c - (int)Cc.Lente0]) + " (a roda dá zoom)" : "",
        Cc.Cam => (Traseira ? "Câmera traseira (clique para a frontal)" : "Câmera frontal (clique para a traseira)") + "   C",
        Cc.Disp => (camGravador != null ? "Parar a gravação" : camModoVideo ? "Gravar vídeo" + (CamSom ? " com som" : " sem som") : camTimer > 0 ? $"Tirar foto em {camTimer} s" : "Tirar foto") + "   Espaço",
        Cc.P1 => "Histograma",
        Cc.P2 => "Travar foco e brilho (AE/AF)",
        Cc.MPro => "Pro: ISO, velocidade, brilho, foco e branco à mão",
        Cc.MFoto => "Foto",
        Cc.MVideo => "Vídeo (G grava direto)",
        Cc.Ultima => camUltimaMini == null ? "Nenhuma captura ainda" : camUltimaVideo ? "Abrir o último vídeo" : "Abrir a última foto",
        >= Cc.Ficha0 and <= Cc.Ficha4 => DicaFicha((int)c - (int)Cc.Ficha0),
        Cc.DAuto => "Volta para automático",
        Cc.DRegua => "Arraste ou gire a roda · duplo clique volta ao padrão",
        Cc.Histo => camHistoG > .5f ? "Histograma: clique para diminuir" : "Histograma: clique para ver maior, com vermelho, verde e azul",
        Cc.Sol => "Arraste para clarear ou escurecer",
        Cc.QrAcao => camQrTexto is { } t && TipoQr(t) == "texto" ? "Copia o texto do QR code" : "Abre no navegador",
        _ => "",
    };

    RectangleF QrNaJanela(float W, float H)
    {
        var q = NaJanela(camQrMostra); float i = 6 * camEsc;
        return new RectangleF(q.X * W - i, q.Y * H - i, q.Width * W + 2 * i, q.Height * H + 2 * i);
    }


    void MudarHover(int i)
    {
        if (i == camHover) return;
        camHover = i;
        if (camDica != null)
        {
            if (i < 0) { camDica.Hide(painelVideo); camDica.SetToolTip(painelVideo, null); }
            else camDica.SetToolTip(painelVideo, Dica((Cc)i));
        }
        gpu?.Redesenhar();
    }

    void AtualizarDica() { if (camHover >= 0 && camDica != null) camDica.SetToolTip(painelVideo, Dica((Cc)camHover)); }

    void Mexeu() { camUltMexeu = Environment.TickCount64; }

    // ---------------------------------------------------------------- mouse
    // Proposta E: clique na imagem = foco + sol do brilho; segurar 600 ms = trava AE/AF; arrastar = mover; roda = zoom;
    // direito = folha de controles rápidos no ponteiro; régua do Pro e sol arrastam.

    bool camReguaArr, camSegurou; int camReguaX0; float camReguaI0;
    int camSolY0, camSolEv0;
    System.Windows.Forms.Timer? camRelogioSeg;

    void CamMouseDown(MouseEventArgs e)
    {
        Mexeu();
        // Clique fora de uma aba aberta (qualquer botão) só fecha a aba, como no celular
        if (Environment.TickCount64 - camPainelFechou < 300) return; // a folha fechou com este clique (Deactivate vem antes)
        if (camOpcoes?.Visivel == true) { camOpcoes.Esconder(); return; }
        if (camDialK >= 0 && camLei is { } LD && !LD.Dial.Contains(e.Location) && !LD.R[(int)Cc.DAuto].Contains(e.Location)
            && (e.Button != MouseButtons.Left || !LD.Fichas.Contains(e.Location)))
        { FecharDial(); return; } // fichas com o esquerdo: trocam de régua
        if (e.Button == MouseButtons.Right) { AbrirFolha("", painelVideo.PointToScreen(e.Location)); return; }
        if (e.Button == MouseButtons.Middle)
        {   // clique da roda: zera a posição (seguindo = rosto no meio; livre = imagem no meio)
            if (Seguindo) CentralizarRosto();
            else if (!camEscolher) EnviarLivre(.5f, .5f);
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        var b = Em(e.Location);
        if (b == Cc.DRegua)
        {
            if (e.Clicks >= 2) { DialPadrao(); return; }
            camReguaArr = true; camReguaX0 = e.X; camReguaI0 = camDialIdx; camDialFrac = camDialIdx;
            painelVideo.Capture = true;
            gpu?.Redesenhar();
            return;
        }
        if (b == Cc.Sol)
        {
            camSolArrasta = true; camSolY0 = e.Y; camSolEv0 = CamEv;
            painelVideo.Capture = true;
            return;
        }
        if (b >= 0)
        {
            camApertado = (int)b;
            if (b == Cc.Lente0 && Seguindo && e.Clicks >= 2) { MudarZoomRosto(55); camApertado = -1; }
            gpu?.Redesenhar();
            return;
        }
        if (NaFaixa(e.Location)) return;
        camAbaixo = true; camArrastando = false; camSegurou = false;
        camPontoAbaixo = e.Location;
        camRecAbaixo = camRecorte;
        camPosXAbaixo = CamPosX; camPosYAbaixo = CamPosY;
        if (!MostraRostos)
        {
            camRelogioSeg ??= new System.Windows.Forms.Timer { Interval = 600 };
            camRelogioSeg.Tick -= SegurouImagem; camRelogioSeg.Tick += SegurouImagem;
            camRelogioSeg.Stop(); camRelogioSeg.Start();
        }
    }

    void SegurouImagem(object? s, EventArgs e)
    {
        camRelogioSeg?.Stop();
        if (!camAbaixo || camArrastando) return;
        camSegurou = true;
        TravarEm(camPontoAbaixo);
    }

    void CamMouseMove(MouseEventArgs e)
    {
        Mexeu();
        float W = Math.Max(1, painelVideo.ClientSize.Width), H = Math.Max(1, painelVideo.ClientSize.Height);
        if (camReguaArr)
        {
            float f = camReguaI0 - (e.X - camReguaX0) / (12 * camEsc);
            camDialFrac = Math.Clamp(f, 0, Math.Max(0, DialValores().Length - 1));
            DialIr((int)MathF.Round(camDialFrac));
            gpu?.Redesenhar();
            return;
        }
        if (camSolArrasta)
        {
            int ev = (int)MathF.Round(camSolEv0 - (e.Y - camSolY0) / (24 * camEsc) * 3);
            MudarEv(Math.Clamp(ev, EvLimite(false), EvLimite(true)));
            camSolAte = Environment.TickCount64 + 1800;
            return;
        }
        if (camAbaixo)
        {
            var d = SystemInformation.DragSize;
            if (!camArrastando && !camEscolher && !camSegurou && (Math.Abs(e.X - camPontoAbaixo.X) > d.Width || Math.Abs(e.Y - camPontoAbaixo.Y) > d.Height))
            {
                camArrastando = true;
                camRelogioSeg?.Stop();
                painelVideo.Cursor = Cursors.SizeAll;
            }
            if (!camArrastando) return;
            float dx = (camEspelho ? -1 : 1) * (e.X - camPontoAbaixo.X) / W, dy = (e.Y - camPontoAbaixo.Y) / H;
            long agora = Environment.TickCount64;
            if (agora - camUltEnvio < 8) return; // ~120 por segundo: anda junto com a mão
            camUltEnvio = agora;
            var r = camRecAbaixo;
            if (Seguindo)
            {   // a imagem anda junto com a mão, no pixel (SEGURA: o celular para de seguir enquanto arrasta);
                // ao soltar, o rosto fica onde ela levou (POSX/POSY, ±100 = 35% do quadro)
                float fx = Math.Clamp(camPosXAbaixo + dx / 0.35f * 100, -100, 100), fy = Math.Clamp(camPosYAbaixo + dy / 0.35f * 100, -100, 100);
                float ex = (fx - camPosXAbaixo) / 100 * 0.35f, ey = (fy - camPosYAbaixo) / 100 * 0.35f;
                EnviarComando($"CAM SEGURA {(int)Math.Round(Math.Clamp(r.X + r.Width / 2 - ex * r.Width, 0, 1) * 10000)} {(int)Math.Round(Math.Clamp(r.Y + r.Height / 2 - ey * r.Height, 0, 1) * 10000)}");
                MudarPos((int)Math.Round(fx), (int)Math.Round(fy), false);
            }
            else EnviarLivre(r.X + r.Width / 2 - dx * r.Width, r.Y + r.Height / 2 - dy * r.Height, true);
            return;
        }
        var b = Em(e.Location);
        MudarHover((int)b);
        int rosto = b < 0 && MostraRostos ? RostoEm(e.Location) : -1;
        if (rosto != camRostoHover) { camRostoHover = rosto; gpu?.Redesenhar(); }
        painelVideo.Cursor = camVis < 0.5f && b < 0 ? CursorNenhum : b == Cc.Sol ? Cursors.SizeNS : b == Cc.DRegua ? Cursors.SizeWE
            : b >= 0 || rosto >= 0 ? Cursors.Hand : Cursors.Default;
    }

    static Cursor? cursorNenhum;
    static Cursor CursorNenhum
    {   // ocioso: ponteiro some (cursor: none do protótipo)
        get
        {
            if (cursorNenhum != null) return cursorNenhum;
            using var b = new Bitmap(1, 1, PixelFormat.Format32bppArgb);
            return cursorNenhum = new Cursor(b.GetHicon());
        }
    }

    void CamMouseUp(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (camReguaArr) { camReguaArr = false; painelVideo.Capture = false; camDialFrac = camDialIdx; gpu?.Redesenhar(); return; }
        if (camSolArrasta) { camSolArrasta = false; painelVideo.Capture = false; camSolAte = Environment.TickCount64 + 1800; gpu?.Redesenhar(); return; }
        if (camApertado >= 0)
        {
            var b = (Cc)camApertado;
            camApertado = -1;
            if (Em(e.Location) == b) Acionar(b);
            gpu?.Redesenhar();
            return;
        }
        if (!camAbaixo) return;
        camAbaixo = false;
        camRelogioSeg?.Stop();
        if (camArrastando)
        {
            camArrastando = false;
            painelVideo.Cursor = Cursors.Default;
            if (CamPosX != camPosXAbaixo) Salvar("camPosX", CamPosX);
            if (CamPosY != camPosYAbaixo) Salvar("camPosY", CamPosY);
            return;
        }
        if (camSegurou) return;
        if (MostraRostos)
        {
            int id = RostoEm(e.Location);
            if (id >= 0) { SeguirRosto(id); return; }
        }
        FocarAqui(e.Location);
    }

    void CamRoda(MouseEventArgs e)
    {
        Mexeu();
        long agora = Environment.TickCount64;
        int d = e.Delta > 0 ? 1 : -1;
        var sob = Em(e.Location);
        if (sob == Cc.DRegua) { DialIr(camDialIdx - d); camDialFrac = camDialIdx; return; }
        if (camLei is { } L0 && L0.Modos.Contains(e.Location) && camGravador == null)
        {
            if (agora - camUltRoda < 150) return;
            camUltRoda = agora;
            MudarModo(Math.Clamp(ModoIdx - d, 0, 2));
            return;
        }
        if (agora - camUltRoda < 40) return;
        camUltRoda = agora;
        if (Seguindo) MudarZoomRosto(CamZoom + d * 5);
        else if (!camEscolher)
        {
            int i = ZlIdx; float antes = Math.Max(0, camZl[i]), z = Math.Clamp(antes + d * 6, 0, 100);
            if (z == antes) return;
            // zoom no ponteiro: o ponto embaixo dele fica no mesmo lugar da janela
            var r = camRecorte;
            float z0 = Razao();
            camZl[i] = z;
            float f = z0 / Razao();
            float sx = NaImagem(e.X / (float)Math.Max(1, painelVideo.ClientSize.Width)), sy = e.Y / (float)Math.Max(1, painelVideo.ClientSize.Height);
            float px = r.X + sx * r.Width, py = r.Y + sy * r.Height, nw = r.Width * f, nh = r.Height * f;
            camZoomMexido = agora;
            float b0 = camBaseEnviada;
            EnviarZoom();
            // trocou de lente física: o quadro muda de campo, então o recorte volta ao meio
            if (MathF.Abs(b0 - camBaseEnviada) > .001f) EnviarLivre(.5f, .5f);
            else EnviarLivre(px - (sx - .5f) * nw, py - (sy - .5f) * nh);
            Salvar(ChaveZl(i), (int)Math.Round(z * 10));
        }
        AtualizarDica();
        gpu?.Redesenhar();
    }

    void MudarZoomRosto(int z)
    {
        z = Math.Clamp(z, 0, 100);
        if (z == CamZoom) return;
        CamZoom = z;
        EnviarComando($"CAM ZOOM {z}");
        Salvar("camZoom", z);
    }

    void MudarZoomLivre(float z)
    {
        int i = ZlIdx;
        z = Math.Clamp(z, 0, 100);
        if (z == camZl[i]) return;
        camZl[i] = z;
        camZoomMexido = Environment.TickCount64;
        EnviarZoom();
        Salvar(ChaveZl(i), (int)Math.Round(z * 10));
    }

    /// <summary>Centro do modo livre (em pé 0..1). arrasto = o celular pula direto para lá, sem mola.</summary>
    void EnviarLivre(float cx, float cy, bool arrasto = false) =>
        EnviarComando($"CAM LIVRE {(int)Math.Round(Math.Clamp(cx, 0, 1) * 10000)} {(int)Math.Round(Math.Clamp(cy, 0, 1) * 10000)}" + (arrasto ? " ARRASTO" : ""));

    static string TextoPos(int v, string menos, string mais) => v == 0 ? "meio" : (v < 0 ? menos : mais) + " " + Math.Abs(v);

    void Avisar(string t, int ms = 1400)
    {
        if (camAviso == null || Environment.TickCount64 > Interlocked.Read(ref camAvisoAte)) camAvisoDesde = Environment.TickCount64;
        camAviso = t;
        Interlocked.Exchange(ref camAvisoAte, Environment.TickCount64 + ms);
        gpu?.Redesenhar();
    }

    /// <summary>Rosto (id) embaixo do ponto da janela, com folga de 30% em volta; -1 = nenhum.</summary>
    int RostoEm(Point p)
    {
        var rec = camRecorte;
        float x = rec.X + NaImagem(p.X / (float)Math.Max(1, painelVideo.Width)) * rec.Width;
        float y = rec.Y + p.Y / (float)Math.Max(1, painelVideo.Height) * rec.Height;
        int achou = -1; float menor = float.MaxValue;
        foreach (var (id, r) in camRostos)
        {
            var maior = RectangleF.Inflate(r, r.Width * 0.3f, r.Height * 0.3f);
            if (!maior.Contains(x, y)) continue;
            float dist = MathF.Abs(r.X + r.Width / 2 - x) + MathF.Abs(r.Y + r.Height / 2 - y);
            if (dist < menor) { menor = dist; achou = id; }
        }
        return achou;
    }


    void MudarPos(int px, int py, bool salvar)
    {
        if (px != CamPosX) { CamPosX = px; EnviarComando($"CAM POSX {px}"); if (salvar) Salvar("camPosX", px); }
        if (py != CamPosY) { CamPosY = py; EnviarComando($"CAM POSY {py}"); if (salvar) Salvar("camPosY", py); }
        AtualizarDica();
    }

    void CentralizarRosto() => MudarPos(0, 0, true);

    // ---------------------------------------------------------------- ações

    void Acionar(Cc b)
    {
        switch (b)
        {
            case Cc.Seguir: AlternarSeguir(); break;
            case >= Cc.Ativo0 and <= Cc.Ativo5:
                {
                    int i = b - Cc.Ativo0;
                    if (i < camAtivos.Length && camLei is { } L)
                    {
                        var r = L.R[(int)b];
                        switch (camAtivos[i].K)
                        {
                            case "branco": MudouNoPainel("camAwb", 0); break;
                            case "brilho": MudouNoPainel("camTrava", 0); break;
                            default: AbrirFolha("", painelVideo.PointToScreen(new Point((int)(r.X + r.Width / 2), (int)r.Bottom))); break;
                        }
                    }
                    break;
                }
            case Cc.Fechar: Close(); return;
            case >= Cc.Lente0 and <= Cc.Lente2: if (!Seguindo) TrocarLente(b - Cc.Lente0); break;
            case Cc.Cam: TrocarCamera(); break;
            case Cc.Disp: Disparar(); break;
            case Cc.P1: MudouNoPainel("camHisto", camHisto ? 0 : 1); break;
            case Cc.P2: MudouNoPainel("camTrava", camTrava ? 0 : 1); break;
            case Cc.MPro or Cc.MFoto or Cc.MVideo: MudarModo(b - Cc.MPro); break;
            case Cc.Ultima: AbrirUltima(); break;
            case >= Cc.Ficha0 and <= Cc.Ficha4: AlternarDial(b - Cc.Ficha0); break;
            case Cc.DAuto: DialAuto(); break;
            case Cc.Histo: camHistoGAlvo = camHistoGAlvo > .5f ? 0 : 1; break;
            case Cc.QrAcao: AcaoQr(); break;
        }
        AtualizarDica();
        camOpcoes?.Atualizar();
        gpu?.Redesenhar();
    }

    void AlternarSeguir()
    {
        if (CamAuto || camEscolher)
        {   // desliga: o livre começa onde o recorte está
            if (camEscolher) EscolherRosto(false);
            CamAuto = false;
            EnviarComando("CAM AUTO 0");
            EnviarComando("CAM ALVO -1");
            Salvar("camAuto", 0);
            Avisar("Seguir rosto desligado");
        }
        else
        {
            CamAuto = true;
            EnviarComando("CAM AUTO 1");
            Salvar("camAuto", 1);
            var rostos = camRostos;
            if (rostos.Length == 1) SeguirRosto(rostos[0].Id); // um rosto só: nem precisa escolher
            else EscolherRosto(true);
        }
        AtualizarDica();
        camOpcoes?.Atualizar();
    }

    void AlternarEspelho()
    {
        bool novo = !camEspelho;
        EspelharJanela(novo);
        if (!camFluxoTras) { CamEspelho = novo ? 1 : 0; Salvar("camEspelhoJan", CamEspelho); } // na traseira vale só agora
        Avisar(novo ? "Janela espelhada" : "Janela sem espelho");
    }

    void AlternarQr()
    {
        CamQr = !CamQr;
        Salvar("camQr", CamQr ? 1 : 0);
        if (!CamQr) { camQrTexto = null; camQrVisto = 0; }
        Avisar(CamQr ? "Ler QR code ligado" : "Ler QR code desligado");
    }

    void SeguirRosto(int id)
    {
        Base.Log($"webcam: seguir rosto {id}");
        EnviarComando($"CAM ALVO {id}");
        if (camEscolher || camTudo) EscolherRosto(false);
        Avisar("Seguindo o rosto");
    }

    /// <summary>Escolher rosto: o celular mostra a imagem inteira com as caixas; a chamada fica com a imagem parada.</summary>
    void EscolherRosto(bool liga)
    {
        camEscolher = liga;
        CameraVirtual.Congelada = liga;
        camTudo = liga;
        EnviarComando($"CAM TUDO {(liga ? 1 : 0)}");
        gpu?.Redesenhar();
    }

    void TrocarCamera()
    {
        CamTraseira = !CamTraseira;
        infoFrontal = !CamTraseira; infoChegou = false;
        // como nos celulares: a câmera nova começa em 1× (a faixa vem com os controles do celular)
        camZl[ZlIdx] = -1; camBaseEnviada = -1;
        camGiroCam = camGiroCam >= 90 ? 0 : 180; camTrocaDesde = Environment.TickCount64;
        EnviarComando($"CAM LADO {(CamTraseira ? 1 : 0)}");
        Salvar("camTraseira", CamTraseira ? 1 : 0);
        Avisar(CamTraseira ? "Câmera traseira" : "Câmera frontal");
        camOpcoes?.Atualizar();
    }

    /// <summary>Bolinha da lente: o zoom vai direto para ela (a câmera troca de lente física sozinha).</summary>
    void TrocarLente(int k)
    {
        var ls = Lentes();
        if (k < 0 || k >= ls.Length) return;
        MudarZoomLivre(ZlDe(ls[k]));
        if (camBaseEnviada >= 0) EnviarLivre(.5f, .5f);
    }

    void AlternarFormato() { camOpcoes?.Esconder(); TrocarFormato(); Avisar(CamRetrato ? "Formato em pé" : "Formato deitado"); }

    /// <summary>Retrato/paisagem: a janela troca de formato (mesmo centro) e o celular troca o codificador.</summary>
    void TrocarFormato()
    {
        CamRetrato = !CamRetrato;
        Salvar("camRetrato", CamRetrato ? 1 : 0);
        PararGravacao(); // o tamanho do vídeo muda
        var centro = new Point(Left + Width / 2, Top + Height / 2);
        ClientSize = TamanhoUltra();
        if (!teste) Location = PosicaoNaArea(centro);
        int w = CamRetrato ? 1080 : 1920, h = CamRetrato ? 1920 : 1080;
        (largRemota, altRemota, largNormal, altNormal) = (w, h, w, h);
        EnviarComando($"TAMANHO {w} {h} 0 {TAXA_CAMERA}");
        Base.Log($"webcam: formato {(CamRetrato ? "retrato" : "paisagem")} {w}x{h}");
    }

    /// <summary>Tamanho escolhido pela borda (altura / altura do monitor), à parte para em pé e deitada.</summary>
    double? camFracaoP, camFracaoR;
    void GuardarTamanhoCamera()
    {
        double f = Math.Clamp(painelVideo.Height / (double)Screen.FromHandle(Handle).Bounds.Height, 0.1, 1.0);
        if (CamRetrato) camFracaoR = f; else camFracaoP = f;
        Salvar(CamRetrato ? "camTamR" : "camTam", (int)Math.Round(f * 1000));
    }

    void Salvar(string k, int v)
    {
        camSalvar[k] = v;
        camRelogioSalvar?.Stop();
        camRelogioSalvar?.Start();
    }

    // ---------------------------------------------------------------- QR

    static string TipoQr(string t)
    {
        string s = t.Trim();
        if (s.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return "imagem";
        if (UrlQr(s) is not { } u) return "texto";
        string cam = u.AbsolutePath.ToLowerInvariant();
        return cam.EndsWith(".png") || cam.EndsWith(".jpg") || cam.EndsWith(".jpeg") || cam.EndsWith(".gif") || cam.EndsWith(".webp")
            || cam.EndsWith(".bmp") || cam.EndsWith(".svg") || cam.EndsWith(".avif") ? "imagem" : "link";
    }

    static Uri? UrlQr(string s)
    {
        if (s.Contains(' ') || s.Contains('\n')) return null;
        if (s.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) s = "https://" + s;
        return Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https") ? u : null;
    }

    /// <summary>(ícone, ação, o que mostra) do botão do QR.</summary>
    static (string Ico, string Acao, string Mostra) InfoQr(string t)
    {
        string s = t.Trim(), tipo = TipoQr(s);
        string Curto(string x) { x = x.ReplaceLineEndings(" · "); return x.Length > 40 ? x[..39] + "…" : x; }
        if (tipo == "texto") return ("", "Copiar texto", Curto(s));
        if (s.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return ("", "Abrir imagem", "imagem no QR code");
        var u = UrlQr(s)!;
        string mostra = u.Host.StartsWith("www.") ? u.Host[4..] : u.Host;
        if (tipo == "imagem") return ("", "Abrir imagem", Curto(Path.GetFileName(u.AbsolutePath) is { Length: > 0 } n ? n : mostra));
        return ("", "Abrir link", Curto(mostra + (u.PathAndQuery == "/" ? "" : u.PathAndQuery)));
    }

    void AcaoQr()
    {
        if (camQrTexto is not { } t) return;
        string s = t.Trim(), tipo = TipoQr(s);
        camQrFeito = Environment.TickCount64;
        if (tipo == "texto")
        {
            bool ok = false;
            for (int i = 0; i < 4 && !ok; i++) try { Clipboard.SetText(t); ok = true; } catch { Thread.Sleep(40); }
            Avisar(ok ? "Texto copiado para a área de transferência" : "Não deu para copiar (área de transferência ocupada)", 2200);
            return;
        }
        try
        {
            string alvo;
            if (s.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {   // imagem dentro do QR: página local com ela, aberta no navegador
                alvo = Path.Combine(Path.GetTempPath(), "mirra-qr.html");
                File.WriteAllText(alvo, $"<!doctype html><meta charset=utf-8><title>QR</title><body style=\"margin:0;background:#202020;display:grid;place-items:center;height:100vh\"><img src=\"{System.Net.WebUtility.HtmlEncode(s)}\">");
            }
            else alvo = UrlQr(s)!.AbsoluteUri;
            Process.Start(new ProcessStartInfo(alvo) { UseShellExecute = true });
            Avisar(tipo == "imagem" ? "Abrindo a imagem no navegador…" : "Abrindo no navegador…", 2200);
        }
        catch (Exception e) { Base.Log("webcam: qr abrir: " + e.Message); Avisar("Não deu para abrir", 2200); }
    }

    // ---------------------------------------------------------------- foto e gravação

    static string PastaFotos => PastasCaptura().Fotos;
    static string PastaVideos => PastasCaptura().Videos;
    static string ArqPastas => Path.Combine(Base.Config, "camera-pastas.txt");

    /// <summary>Pastas de fotos e vídeos: Imagens\Mirra e Vídeos\Mirra, ou a escolhida nas opções (mesma pasta para os dois).</summary>
    static (string Fotos, string Videos) PastasCaptura()
    {
        try { if (File.Exists(ArqPastas) && File.ReadAllText(ArqPastas).Trim() is { Length: > 0 } p && Directory.Exists(p)) return (p, p); } catch { }
        return (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Mirra"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Mirra"));
    }

    static string DescPastas()
    {
        try { if (File.Exists(ArqPastas) && File.ReadAllText(ArqPastas).Trim() is { Length: > 0 } p && Directory.Exists(p)) return p; } catch { }
        return "Imagens\\Mirra e Vídeos\\Mirra";
    }

    void EscolherPasta()
    {
        using var d = new FolderBrowserDialog { Description = "Pasta das fotos e vídeos da câmera", UseDescriptionForTitle = true, SelectedPath = PastaFotos };
        camOpcoes?.Esconder();
        if (d.ShowDialog(this) != DialogResult.OK) return;
        try { File.WriteAllText(ArqPastas, d.SelectedPath); } catch (Exception e) { Base.Log("webcam: pasta: " + e.Message); }
        camOpcoes?.Atualizar(true);
    }

    static string NomeArquivo(string pasta, string ext)
    {
        Directory.CreateDirectory(pasta);
        string b = "Mirra " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss"), p = Path.Combine(pasta, b + ext);
        for (int i = 2; File.Exists(p); i++) p = Path.Combine(pasta, $"{b} ({i}){ext}");
        return p;
    }

    internal void TirarFoto()
    {
        camQuerFoto = true;
        camDisparoDesde = Environment.TickCount64;
        gpu?.Redesenhar();
    }

    void SalvarFoto(Bitmap bmp0)
    {
        var bmp = bmp0;
        try
        {
            bmp = TratarFoto(bmp0); // proposta E: recorte da proporção e filtro
            if (!ReferenceEquals(bmp, bmp0)) bmp0.Dispose();
            string arq = NomeArquivo(PastaFotos, ".jpg");
            var cod = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var ps = new EncoderParameters(1);
            ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 95L);
            bmp.Save(arq, cod, ps);
            // a foto encolhe e voa até a miniatura (como o Pixel): cópia pequena para o desenho
            int vw = Math.Min(640, bmp.Width), vh = Math.Max(1, (int)Math.Round(bmp.Height * (vw / (double)bmp.Width)));
            var voo = new Bitmap(vw, vh, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(voo)) { g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear; g.DrawImage(bmp, 0, 0, vw, vh); }
            var velhoVoo = camVooBmp;
            camVooBmp = voo; camVooDesde = Environment.TickCount64;
            _ = velhoVoo; // liberado pela thread do desenho
            NovaUltima(bmp, arq, false);
            Base.Log("webcam: foto " + arq);
            BeginInvoke(new Action(() => Avisar("Foto salva em " + NomePasta(PastaFotos, "Imagens"), 2000)));
        }
        catch (Exception e) { Base.Log("webcam: foto: " + e.Message); try { BeginInvoke(new Action(() => Avisar("Não deu para salvar a foto", 2000))); } catch { } }
        finally { bmp.Dispose(); }
    }

    static string NomePasta(string p, string especial) =>
        File.Exists(ArqPastas) && DescPastas() is var d && !d.StartsWith("Imagens\\") ? d : especial + "\\Mirra";

    /// <summary>Miniatura redonda da última captura (botão embaixo à direita).</summary>
    void NovaUltima(Bitmap fonte, string arq, bool video)
    {
        int lado = (int)Math.Round(40 * camEsc);
        var mini = new Bitmap(lado, lado, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(mini))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.Clear(Color.Transparent);
            int q = Math.Min(fonte.Width, fonte.Height);
            using var tb = new TextureBrush(fonte, new Rectangle((fonte.Width - q) / 2, (fonte.Height - q) / 2, q, q));
            tb.ScaleTransform(lado / (float)q, lado / (float)q);
            g.FillEllipse(tb, 0, 0, lado, lado);
        }
        var velha = camUltimaMini;
        // foto: a miniatura "pula" quando a foto que voa chega (420 ms)
        camUltimaMini = mini; camUltimaVideo = video; camUltimaArq = arq; camUltimaDesde = Environment.TickCount64 + (video ? 0 : 420);
        _ = velha; // a antiga é liberada pela thread do desenho quando trocar a imagem do Direct2D
        gpu?.Redesenhar();
    }

    void AbrirUltima()
    {
        if (camUltimaArq is not { } a || !File.Exists(a)) return;
        try { Process.Start(new ProcessStartInfo(a) { UseShellExecute = true }); Avisar("Abrindo…"); }
        catch (Exception e) { Base.Log("webcam: abrir captura: " + e.Message); }
    }

    void AlternarGravacao()
    {
        if (camGravador != null) { PararGravacao(); return; }
        try
        {
            int w = CamRetrato ? 1080 : 1920, h = CamRetrato ? 1920 : 1080;
            string arq = NomeArquivo(PastaVideos, ".mp4");
            var g = new GravadorMp4(arq, w, h, 30, CamSom);
            camGravaDesde = Environment.TickCount64;
            camGravador = g;
            if (!camModoVideo) { camModoVideo = true; Salvar("camModo", 1); }
            Avisar(g.ComSom ? "Gravando com som" : "Gravando sem som");
            Base.Log($"webcam: gravando {arq} ({(g.ComSom ? "com" : "sem")} som)");
        }
        catch (Exception e) { Base.Log("webcam: gravar: " + e.Message); Avisar("Não deu para gravar", 2000); }
    }

    void PararGravacao()
    {
        var g = camGravador;
        if (g == null) return;
        camGravador = null;
        Thread.Sleep(40); // o quadro em andamento termina
        bool ok = g.Terminar();
        if (!ok) { try { File.Delete(g.Arquivo); } catch { } Avisar("A gravação ficou vazia", 2000); return; }
        Base.Log("webcam: vídeo " + g.Arquivo);
        Avisar("Vídeo salvo em " + NomePasta(PastaVideos, "Vídeos"), 2000);
        camMiniVideo = g.Arquivo;
    }
    volatile string? camMiniVideo;

    /// <summary>NV12 (BT.709, faixa limitada) -> imagem 24 bits.</summary>
    static unsafe Bitmap Nv12ParaBitmap(byte* d, int pitch, int altTex, int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            byte* uvBase = d + (long)pitch * altTex;
            Parallel.For(0, h, y =>
            {
                byte* yl = d + (long)pitch * y, uvl = uvBase + (long)pitch * (y / 2), o = (byte*)bd.Scan0 + (long)bd.Stride * y;
                for (int x = 0; x < w; x++)
                {
                    int Y = yl[x] - 16, U = uvl[x & ~1] - 128, V = uvl[(x & ~1) + 1] - 128;
                    int c = 298 * Y;
                    int r = (c + 459 * V + 128) >> 8, g = (c - 55 * U - 136 * V + 128) >> 8, b = (c + 541 * U + 128) >> 8;
                    o[x * 3] = (byte)Math.Clamp(b, 0, 255); o[x * 3 + 1] = (byte)Math.Clamp(g, 0, 255); o[x * 3 + 2] = (byte)Math.Clamp(r, 0, 255);
                }
            });
        }
        finally { bmp.UnlockBits(bd); }
        return bmp;
    }

    // ---------------------------------------------------------------- painéis (flash, exposição, foco, opções)
    void FecharOpcoesCamera()
    {
        camRelogioSalvar?.Stop();
        foreach (var (k, v) in camSalvar) CamOpcaoMudou?.Invoke(k, v);
        camSalvar.Clear();
        PararGravacao();
        camRelogioSeg?.Dispose(); camRelogioConta?.Dispose(); camRelogioParada?.Dispose();
        camOpcoes?.Dispose();
        camOpcoes = null;
        camDica?.Dispose();
        LiberarRecursosCamera(true);
    }

    /// <summary>Faixa da exposição em terços que o celular aceita (máx. ±2 EV, como no protótipo).</summary>
    int EvLimite(bool max)
    {
        if (!infoChegou || infoPassoEv <= 0) return max ? 6 : -6;
        float ev = (max ? infoEvMax : infoEvMin) * infoPassoEv * 3;
        return Math.Clamp((int)Math.Round(ev), -6, 6);
    }

    /// <summary>Mudança feita num painel.</summary>
    void MudouNoPainel(string k, int v)
    {
        switch (k)
        {
            case "camFlash": CamFlash = v != 0; EnviarComando($"CAM FLASH {(CamFlash ? 1 : 0)}"); break;
            case "camFlashN": CamFlashN = v = Math.Clamp(v, 10, 100); EnviarComando($"CAM FLASHN {v}"); if (!CamFlash) { CamFlash = true; EnviarComando("CAM FLASH 1"); Salvar("camFlash", 1); } break;
            case "camEv": CamEv = v = Math.Clamp(v, -6, 6); EnviarComando($"CAM EV {v}"); break;
            case "camFoco":
                CamFoco = v = Math.Clamp(v, 0, 2);
                EnviarComando($"CAM FOCO {v}");
                if (v != 2) FocoSaiuDoManual();
                if (v == 1) { camOpcoes?.Esconder(); Avisar("Clique na imagem onde quer o foco", 2400); }
                break;
            case "camFocoD": CamFocoD = v = Math.Clamp(v, 0, 100); EnviarComando($"CAM FOCOD {v}"); break;
            case "camSom": CamSom = v != 0; break;
            case "camGiro": CamGiro = v = ((v % 4) + 4) % 4; EnviarComando($"CAM GIRO {v}"); break;
            case "camLimite":
                {   // a faixa muda: o zoom (em x) fica o mesmo, dentro da faixa nova
                    float r = Razao();
                    CamLimite = v != 0; EnviarComando($"CAM LIMITE {(CamLimite ? 1 : 0)}");
                    if (camZl[ZlIdx] >= 0) camZl[ZlIdx] = ZlDe(r);
                    EnviarZoom();
                    break;
                }
            case "camQr": if ((v != 0) != CamQr) AlternarQr(); Fim(); return;
            case "camEspelho": if ((v != 0) != camEspelho) AlternarEspelho(); Fim(); return;
            case "camFmt": AlternarFormato(); Fim(); return;
            case "pasta": EscolherPasta(); return;
            default: if (MudouE(k, v)) Fim(); return;
        }
        Salvar(k, k is "camFlash" or "camSom" or "camLimite" ? (v != 0 ? 1 : 0) : v);
        Fim();
        void Fim() { AtualizarDica(); camOpcoes?.Atualizar(); gpu?.Redesenhar(); }
    }

    /// <summary>Opção mudada pelo menu da Central com a prévia aberta.</summary>
    internal void MudarOpcaoCamera(string chave, int v)
    {
        switch (chave)
        {
            case "camZoom": CamZoom = Math.Clamp(v, 0, 100); EnviarComando($"CAM ZOOM {CamZoom}"); break;
            case "camPosX": CamPosX = Math.Clamp(v, -100, 100); EnviarComando($"CAM POSX {CamPosX}"); break;
            case "camPosY": CamPosY = Math.Clamp(v, -100, 100); EnviarComando($"CAM POSY {CamPosY}"); break;
            case "camLimite": CamLimite = v != 0; EnviarComando($"CAM LIMITE {(CamLimite ? 1 : 0)}"); break;
            case "camTraseira": if ((v != 0) != CamTraseira) TrocarCamera(); break;
            case "camGiro": CamGiro = ((v % 4) + 4) % 4; EnviarComando($"CAM GIRO {CamGiro}"); break;
            case "camAuto": if ((v != 0) != CamAuto) AlternarSeguir(); break;
        }
        camOpcoes?.Atualizar();
    }

    /// <summary>Teclas da webcam (F, M, E, R, Q, C, G, espaço, O, Esc). true = usada.</summary>
    bool CamTecla(int vk)
    {
        Mexeu();
        switch (vk)
        {
            case 'F': AlternarSeguir(); break;
            case 'M': AlternarEspelho(); break;
            case 'E': MudouE("camEstudio", camEstudio ? 0 : 1); break;
            case 'R': AlternarFormato(); break;
            case 'Q': AlternarQr(); break;
            case 'C': TrocarCamera(); break;
            case 'G': AlternarGravacao(); break;
            case 0x20: Disparar(); break;
            case 'O': AbrirFolha("", null); break;
            case 0x1B:
                if (camOpcoes?.Visivel == true) camOpcoes.Esconder();
                else if (camDialK >= 0) FecharDial();
                else if (camEscolher) AlternarSeguir();
                else return false;
                break;
            default: return false;
        }
        AtualizarDica();
        camOpcoes?.Atualizar();
        gpu?.Redesenhar();
        return true;
    }

    // ---------------------------------------------------------------- pacotes do celular (thread da recepção)

    /// <summary>Pacote 12: recorte e rostos (em pé, x10000) -> caixas na janela.</summary>
    void ChegouRostos(byte[] d)
    {
        int I(int i) => BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(i * 4));
        int flags = I(0);
        camTudo = (flags & 1) != 0;
        bool tras = (flags & 8) != 0; // trocou de câmera de verdade: só a frontal nasce espelhada
        if (tras != camFluxoTras) { camFluxoTras = tras; EspelharJanela(!tras && CamEspelho != 0); }
        int glz = (flags >> 16) & 0xFFF;
        if ((flags & 2) == 0 && glz > 0 && Environment.TickCount64 - camZoomMexido > 1500 && infoChegou)
        {   // livre: o zoom nasce do recorte (deixou de seguir)
            float b = camBaseEnviada > 0 ? camBaseEnviada : BaseFisica(), razao = b * glz / 100f;
            if (MathF.Abs(razao / Razao() - 1) > .015f) camZl[ZlIdx] = ZlDe(razao);
        }
        camSeguido = I(2); camPedido = I(3);
        var rec = new RectangleF(I(4) / 10000f, I(5) / 10000f, Math.Max(1e-4f, I(6) / 10000f), Math.Max(1e-4f, I(7) / 10000f));
        int n = Math.Min(I(10), (d.Length / 4 - 11) / 5);
        var lista = new (int, RectangleF)[n];
        var caixas = new List<(int, RectangleF, bool)>(n);
        for (int k = 0; k < n; k++)
        {
            int b = 11 + k * 5;
            var r = new RectangleF(I(b + 1) / 10000f, I(b + 2) / 10000f, I(b + 3) / 10000f, I(b + 4) / 10000f);
            lista[k] = (I(b), r);
            var j = new RectangleF((r.X - rec.X) / rec.Width, (r.Y - rec.Y) / rec.Height, r.Width / rec.Width, r.Height / rec.Height);
            if (j.Right > 0 && j.Bottom > 0 && j.X < 1 && j.Y < 1) caixas.Add((I(b), j, !camEscolher && I(b) == camSeguido));
        }
        camRecorte = rec;
        camRostos = lista;
        camCaixas = caixas.ToArray();
        // Realce: a luz vai para o rosto seguido ou, sem um, para o maior
        gpu?.RostoLuz(caixas.Count == 0 ? null : caixas.OrderByDescending(c => c.Item3).ThenByDescending(c => c.Item2.Width * c.Item2.Height).First().Item2);
        if (gpu != null) gpu.Caixas = null; // as caixas são desenhadas com os controles
    }

    /// <summary>Pacote 13: o que esta câmera deixa (lentes, lanterna, exposição, foco). Manda lente e zoom.</summary>
    void ChegouControles(byte[] d)
    {
        int I(int i) => BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(i * 4));
        infoFrontal = I(0) != 0;
        infoZMin = Math.Max(0.1f, I(1) / 1000f); infoZMax = Math.Max(infoZMin, I(2) / 1000f); infoTele = I(3) / 1000f;
        infoForca = I(4); infoEvMin = I(5); infoEvMax = I(6); infoPassoEv = I(7) / 1000f; infoFocoMin = I(8) / 1000f; infoMaxAf = I(9);
        if (d.Length >= 4 * 18)
        {   // proposta E: o que mais esta câmera deixa
            infoCapac = I(10); infoAwb = I(11); infoFlicker = I(12); infoRuido = I(13);
            infoIsoMin = I(14); infoIsoMax = I(15); infoTempoMin = I(16); infoTempoMax = I(17);
        }
        else infoCapac = infoAwb = infoFlicker = infoRuido = 0;
        infoChegou = true;
        if (camZl[ZlIdx] < 0) camZl[ZlIdx] = ZlDe(1f); // câmera nova: 1×
        Base.Log($"webcam: controles {(infoFrontal ? "frontal" : "traseira")} zoom {infoZMin}-{infoZMax} tele {infoTele} forca {infoForca} ev {infoEvMin}..{infoEvMax} foco {infoFocoMin} af {infoMaxAf} capac {infoCapac} awb {infoAwb} flicker {infoFlicker} ruido {infoRuido} iso {infoIsoMin}-{infoIsoMax} tempo {infoTempoMin}-{infoTempoMax}us");
        try
        {
            BeginInvoke(new Action(() =>
            {
                EnviarZoom(true);
                AtualizarDica();
                camOpcoes?.Atualizar();
            }));
        }
        catch { }
    }

    // ---------------------------------------------------------------- desenho (thread do vídeo)


    /// <summary>Realce animado (83 ms) de um controle: 0 nada, 1 mouse em cima.</summary>
    float Realce(Cc c, float dt)
    {
        int i = (int)c;
        float alvoR = camHover == i ? 1f : 0f;
        camRealce[i] += (alvoR - camRealce[i]) * (1 - MathF.Exp(-dt / 0.03f));
        return camRealce[i];
    }


    void Fundo(ID2D1RenderTarget a, ID2D1SolidColorBrush p, RectangleF r, float raio, Color4 c, float op)
    {
        if (c.A * op < 0.003f) return;
        p.Color = Mul(c, op);
        a.FillRoundedRectangle(new RoundedRectangle(r, raio, raio), p);
    }

    void Sep(ID2D1RenderTarget a, ID2D1SolidColorBrush p, float x, float cy, float op)
    {
        float e = camEsc;
        p.Color = new Color4(1, 1, 1, .082f * op);
        a.FillRectangle(new RectangleF(x, cy - 10 * e, 1 * e, 20 * e), p);
    }

    static readonly Color4 Hover48 = new(48 / 255f, 48 / 255f, 48 / 255f, .86f), Hover52 = new(52 / 255f, 52 / 255f, 52 / 255f, .88f);
    static float Entra(float t) { t = Math.Clamp(t, 0, 1); float u = 1 - t; return 1 - u * u * u * u * u; } // cubic-bezier(0,0,0,1)

    RectangleF L0(Cc c) => camLei!.R[(int)c];

    /// <summary>A foto encolhe e voa até a miniatura (420 ms), como no Pixel.</summary>
    void DesenharVoo(ID2D1RenderTarget a, ID2D1SolidColorBrush p, Leiaute L, float W, float H)
    {
        var bmp = camVooBmp;
        if (bmp == null) return;
        float ms = Environment.TickCount64 - camVooDesde;
        if (ms >= 420)
        {
            camVooBmp = null; camVooD2d?.Dispose(); camVooD2d = null;
            var velho = camVooDesenhado; camVooDesenhado = null;
            velho?.Dispose();
            if (!ReferenceEquals(velho, bmp)) bmp.Dispose();
            return;
        }
        float e = camEsc;
        if (!ReferenceEquals(bmp, camVooDesenhado))
        {
            camVooD2d?.Dispose(); camVooD2d = null;
            var bd = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try { camVooD2d = a.CreateBitmap(new SizeI(bmp.Width, bmp.Height), bd.Scan0, (uint)bd.Stride, new BitmapProperties(new D2DPixelFormat(Format.B8G8R8A8_UNorm, D2DAlpha.Premultiplied))); }
            finally { bmp.UnlockBits(bd); }
            if (camVooDesenhado != null && !ReferenceEquals(camVooDesenhado, bmp)) camVooDesenhado.Dispose();
            camVooDesenhado = bmp;
        }
        if (camVooD2d == null) return;
        float t = Entra(ms / 420f), o = ms < 300 ? 1 : Math.Max(0, 1 - (ms - 300) / 200f);
        var u = L.R[(int)Cc.Ultima];
        var r = new RectangleF(u.X * t, u.Y * t, W + (u.Width - W) * t, H + (u.Height - H) * t);
        float raio = 8 * e + 4 * e * t; // a última é quadrada (12 px)
        using var bb = a.CreateBitmapBrush(camVooD2d, new BitmapBrushProperties { ExtendModeX = ExtendMode.Clamp, ExtendModeY = ExtendMode.Clamp, InterpolationMode = BitmapInterpolationMode.Linear });
        float s = Math.Max(r.Width / bmp.Width, r.Height / bmp.Height); // cover
        bb.Transform = Matrix3x2.CreateScale(s) * Matrix3x2.CreateTranslation(r.X + (r.Width - bmp.Width * s) / 2, r.Y + (r.Height - bmp.Height * s) / 2);
        bb.Opacity = o;
        a.FillRoundedRectangle(new RoundedRectangle(r, raio, raio), bb);
        p.Color = new Color4(1, 1, 1, o);
        a.DrawRoundedRectangle(new RoundedRectangle(RectangleF.Inflate(r, -1 * e, -1 * e), raio, raio), p, 2 * e);
    }

    void DesenharBotaoQr(ID2D1RenderTarget a, ID2D1SolidColorBrush p, RectangleF r, RectangleF m, string texto, float op, float dt)
    {
        float e = camEsc, h = Realce(Cc.QrAcao, dt);
        var (ico, t1, t2) = InfoQr(texto);
        float sobe = (1 - op) * -4 * e;
        r.Offset(0, sobe);
        bool acima = r.Bottom <= m.Y;
        Vidro(a, p, r, 8 * e, op);
        if (h > 0.01f) Fundo(a, p, r, 8 * e, new Color4(48 / 255f, 48 / 255f, 48 / 255f, .92f * h), op);
        // ponta apontando para o QR (quadrado girado de 10 px)
        var ponta = new Vector2(r.X + r.Width / 2, acima ? r.Bottom : r.Y);
        p.Color = new Color4(32 / 255f, 32 / 255f, 32 / 255f, .80f * op);
        a.Transform = Matrix3x2.CreateRotation(MathF.PI / 4, ponta);
        a.FillRectangle(new RectangleF(ponta.X - 5 * e, ponta.Y - 5 * e, 10 * e, 10 * e), p);
        a.Transform = Matrix3x2.Identity;
        bool feito = Environment.TickCount64 - camQrFeito < 1400;
        float cy = r.Y + r.Height / 2;
        Icone(a, ico, 18 * e, feito ? Verde : CorAc, r.X + 12 * e + 9 * e, cy, op);
        float x = r.X + 12 * e + 18 * e + 10 * e, maxW = r.Right - 14 * e - x;
        Txt(a, Cortar(t1, 14 * e, "semi", maxW), 14 * e, "semi", Branco, x, cy - 8 * e, op);
        Txt(a, Cortar(t2, 12 * e, "texto", maxW), 12 * e, "texto", T3, x, cy + 9 * e, op);
    }

    string Cortar(string t, float px, string fonte, float maxW)
    {
        if (Medir(t, px, fonte).W <= maxW) return t;
        while (t.Length > 1 && Medir(t + "…", px, fonte).W > maxW) t = t[..^1];
        return t + "…";
    }

    void DesenharRostos(ID2D1RenderTarget a, ID2D1SolidColorBrush p, float W, float H)
    {
        float e = camEsc;
        foreach (var (id, ri, alvoR) in camCaixas)
        {
            var rn = NaJanela(ri); var r = new RectangleF(rn.X * W, rn.Y * H, rn.Width * W, rn.Height * H);
            bool hover = camRostoHover == id && !alvoR;
            float o = Seguindo && !alvoR ? .45f : 1f;
            if (hover) { r = RectangleF.Inflate(r, 4 * e, 4 * e); o = 1; }
            var cor = alvoR ? CorAc : new Color4(1, 1, 1, hover ? 1 : .92f);
            // sombra (drop-shadow) e borda de 3 px por dentro
            var dentro = RectangleF.Inflate(r, -1.5f * e, -1.5f * e);
            p.Color = new Color4(0, 0, 0, .35f * o);
            if (alvoR || hover) a.DrawRoundedRectangle(new RoundedRectangle(dentro, 10 * e, 10 * e), p, 5 * e);
            else Cantos(a, p, r, 10 * e, 5 * e, 14 * e, new Color4(0, 0, 0, .35f * o));
            if (alvoR || hover) { p.Color = Mul(cor, o); a.DrawRoundedRectangle(new RoundedRectangle(dentro, 10 * e, 10 * e), p, 3 * e); }
            else Cantos(a, p, r, 10 * e, 3 * e, 14 * e, Mul(cor, o));
            if (hover)
            {   // rótulo embaixo
                const string t = "Seguir este rosto";
                var m = Medir(t, 12 * e, "texto");
                var caixa = new RectangleF(r.X + r.Width / 2 - (m.W + 18 * e) / 2, r.Bottom + 8 * e, m.W + 18 * e, 26 * e);
                Vidro(a, p, caixa, 4 * e, 1);
                Txt(a, t, 12 * e, "texto", Branco, caixa.X + 9 * e, caixa.Y + caixa.Height / 2, 1);
            }
        }
    }

    /// <summary>Só os cantos (lado x lado) de um retângulo arredondado com borda por dentro.</summary>
    void Cantos(ID2D1RenderTarget a, ID2D1SolidColorBrush p, RectangleF r, float raio, float esp, float lado, Color4 cor)
    {
        p.Color = cor;
        var dentro = RectangleF.Inflate(r, -esp / 2, -esp / 2);
        foreach (var (x, y) in new[] { (r.X, r.Y), (r.Right - lado, r.Y), (r.X, r.Bottom - lado), (r.Right - lado, r.Bottom - lado) })
        {
            a.PushAxisAlignedClip(new RectD(x, y, lado, lado), AntialiasMode.PerPrimitive);
            a.DrawRoundedRectangle(new RoundedRectangle(dentro, raio, raio), p, esp);
            a.PopAxisAlignedClip();
        }
    }

    // ---------------------------------------------------------------- texto e ícones (GDI+ -> imagem do Direct2D)

    static string FamiliaDe(string fonte) => fonte switch
    {
        "icone" => "Segoe Fluent Icons", "semi" => "Segoe UI Variable Text Semibold", "leve" => "Segoe UI Variable Display Light", _ => "Segoe UI Variable Text",
    };
    static string ReservaDe(string fonte) => fonte switch { "icone" => "Segoe MDL2 Assets", "semi" => "Segoe UI Semibold", "leve" => "Segoe UI Light", _ => "Segoe UI" };

    static Font NovaFonte(string fonte, float px)
    {
        var f = new Font(FamiliaDe(fonte), px, FontStyle.Regular, GraphicsUnit.Pixel);
        if (f.Name == FamiliaDe(fonte)) return f;
        f.Dispose();
        return new Font(ReservaDe(fonte), px, FontStyle.Regular, GraphicsUnit.Pixel);
    }

    /// <summary>Largura e altura do texto (a mesma da imagem desenhada).</summary>
    static (float W, float H) Medir(string t, float px, string fonte)
    {
        string chave = fonte + "|" + px + "|" + t;
        lock (camMedidas)
        {
            if (camMedidas.TryGetValue(chave, out var m)) return m;
            if (camMedidas.Count > 400) camMedidas.Clear();
            using var fo = NovaFonte(fonte, px);
            using var b0 = new Bitmap(1, 1);
            using var g0 = Graphics.FromImage(b0);
            var tam = g0.MeasureString(t, fo, int.MaxValue, StringFormat.GenericTypographic);
            return camMedidas[chave] = ((float)Math.Ceiling(tam.Width), fo.GetHeight());
        }
    }

    (ID2D1Bitmap Bmp, float W, float H)? Imagem(ID2D1RenderTarget alvo, string t, float px, string fonte, Color4 cor)
    {
        string chave = $"{fonte}|{px}|{cor.R:0.000},{cor.G:0.000},{cor.B:0.000},{cor.A:0.000}|{t}";
        if (camTextos.TryGetValue(chave, out var c)) return c;
        try
        {
            if (camTextos.Count > 160) LiberarTextos();
            using var fo = NovaFonte(fonte, px);
            var m = Medir(t, px, fonte);
            int w = Math.Max(1, (int)m.W + 4), h = Math.Max(1, (int)Math.Ceiling(m.H) + 2);
            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                using var br = new SolidBrush(Color.FromArgb((int)(cor.A * 255), (int)(cor.R * 255), (int)(cor.G * 255), (int)(cor.B * 255)));
                g.DrawString(t, fo, br, 2, 1, StringFormat.GenericTypographic);
            }
            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                var d2 = alvo.CreateBitmap(new SizeI(w, h), bd.Scan0, (uint)bd.Stride, new BitmapProperties(new D2DPixelFormat(Format.B8G8R8A8_UNorm, D2DAlpha.Premultiplied)));
                return camTextos[chave] = (d2, w, h);
            }
            finally { bmp.UnlockBits(bd); }
        }
        catch (Exception e) { Base.Log("webcam texto: " + e.Message); return null; }
    }

    /// <summary>Texto com a esquerda em x e o meio da linha em cy.</summary>
    void Txt(ID2D1RenderTarget a, string t, float px, string fonte, Color4 cor, float x, float cy, float op)
    {
        if (op < 0.01f || Imagem(a, t, px, fonte, cor) is not { } im) return;
        float y = MathF.Round(cy - (im.H - 2) / 2 - 1);
        a.DrawBitmap(im.Bmp, new RectD(MathF.Round(x - 2), y, im.W, im.H), op, BitmapInterpolationMode.NearestNeighbor, null);
    }

    /// <summary>Ícone (Segoe Fluent Icons) centrado em (cx, cy).</summary>
    void Icone(ID2D1RenderTarget a, string g, float px, Color4 cor, float cx, float cy, float op)
    {
        if (op < 0.01f || Imagem(a, g, px, "icone", cor) is not { } im) return;
        var m = Medir(g, px, "icone");
        float x = MathF.Round(cx - m.W / 2 - 2), y = MathF.Round(cy - px / 2 - 1 - (m.H - px) / 2);
        a.DrawBitmap(im.Bmp, new RectD(x, y, im.W, im.H), op, BitmapInterpolationMode.NearestNeighbor, null);
    }

    // ---------------------------------------------------------------- teste sem celular

    /// <summary>--testar-barra-camera png "cenario" [fundo]: desenha os controles sobre uma imagem e salva em PNG.
    /// Cenário (palavras separadas por espaço): retrato tras seguir escolher qr=link|texto|imagem grava ev flash foco=ponto|manual
    /// hover=N ultima foto.</summary>
    internal static int TestarBarra(string png, string cenario, string? fundo)
    {
        var pal = cenario.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Tem(string k) => pal.Contains(k);
        string? Val(string k) => pal.FirstOrDefault(p => p.StartsWith(k + "="))?[(k.Length + 1)..];
        bool retrato = Tem("retrato");
        var j = new JanelaApp(new PonteAndroid(), "@camera", "Câmera", null, teste: true) { CamRetrato = retrato, CamAuto = Tem("seguir") };
        j.camEsc = j.camEscBase = Val("esc") is { } es ? float.Parse(es, CultureInfo.InvariantCulture) : 1f;
        j.infoFrontal = !Tem("tras"); j.infoChegou = true; j.infoZMin = .6f; j.infoZMax = 30; j.infoTele = 3; j.infoForca = 5;
        j.infoEvMin = -4; j.infoEvMax = 4; j.infoPassoEv = .5f; j.infoFocoMin = 10; j.infoMaxAf = 1;
        j.camEscolher = Tem("escolher");
        if (Tem("ev")) j.CamEv = 2;
        if (Tem("flash")) j.CamFlash = true;
        j.CamFoco = Val("foco") switch { "ponto" => 1, "manual" => 2, _ => 0 };
        j.CamQr = !Tem("semqr");
        if (Tem("esp")) j.camEspelho = true;
        if (Tem("estudio")) j.camEstudio = true;
        if (Tem("video")) j.camModoVideo = true;
        if (Tem("grava")) j.camModoVideo = true;
        j.camZl[j.ZlIdx] = j.ZlDe(1f);
        if (Val("zl") is { } zl) j.camZl[j.ZlIdx] = float.Parse(zl, CultureInfo.InvariantCulture);
        if (Tem("regua")) { j.camReguaAte = Environment.TickCount64 + 60_000; j.camReguaOp = 1; }
        if (Tem("grava")) { j.camMiolo = 1; j.camVermelho = 1; } else if (Tem("video")) j.camVermelho = 1;
        for (int k = 0; k < 3; k++) j.camLenteOn[k] = k == (j.Seguindo ? 0 : j.LenteDaVez()) ? 1 : 0;
        if (Val("hover") is { } hv) { j.camHover = int.Parse(hv); j.camRealce[j.camHover] = 1; }
        int W = retrato ? 340 : 960, H = retrato ? 604 : 540;
        W = (int)(W * j.camEsc); H = (int)(H * j.camEsc);
        if (Val("w") is { } vw) W = int.Parse(vw);
        if (Val("h") is { } vh) H = int.Parse(vh);
        if (Tem("seguir")) j.camCaixas = [(1, new RectangleF(.08f, .14f, .14f, .30f), false), (2, new RectangleF(.50f, .33f, .14f, .34f), true)];
        if (Tem("escolher")) j.camCaixas = [(1, new RectangleF(.08f, .14f, .14f, .30f), false), (2, new RectangleF(.50f, .33f, .14f, .34f), false)];
        if (Val("qr") is { } q)
        {
            j.camQrTexto = q switch { "texto" => "Wi-Fi Casa · senha 4821-xk", "imagem" => "https://mirra.app/cardapio.png", _ => "https://mirra.app/convite?sala=7Q2" };
            j.camQrVisto = Environment.TickCount64 + 60_000;
            j.camQrAlvo = j.camQrMostra = new RectangleF(.43f, .40f, .06f * 960 / W * (retrato ? 1 : 1), .06f * 960 / H * (retrato ? 1 : 1));
            j.camQrOp = 1;
        }
        if (Tem("grava")) { j.camGravaDesde = Environment.TickCount64 - 65_000; }
        if (Tem("ultima"))
        {
            using var b = new Bitmap(64, 64);
            using (var g = Graphics.FromImage(b)) g.Clear(Color.SteelBlue);
            j.NovaUltima(b, "", Tem("grava")); j.camUltimaDesde = 0;
        }
        j.camAviso = Val("aviso")?.Replace('_', ' '); j.camAvisoAte = Environment.TickCount64 + 5000; j.camAvisoDesde = 0;
        // proposta E
        if (Tem("folha")) { j.camFolhaRet = new RectangleF(284 * j.camEsc, 74 * j.camEsc, 392 * j.camEsc, 456 * j.camEsc); j.camFolhaDesde = 0; }
        if (Tem("semman")) j.infoCapac = 0; else j.infoCapac = 31;
        j.infoAwb = Tem("semman") ? 0 : 63; j.infoFlicker = 15; j.infoRuido = 7; j.infoIsoMin = 50; j.infoIsoMax = 3200; j.infoTempoMin = 100; j.infoTempoMax = 1000000;
        if (Tem("pro")) { j.camPro = true; j.camModoVideo = false; j.camProOp = 1; }
        j.camModoPos = j.ModoIdx;
        if (Val("dial") is { } dk) { j.AbrirDial(int.Parse(dk)); j.camDialOp = 1; if (Val("idx") is { } di) { j.DialIr(int.Parse(di)); j.camDialMostra = j.camDialIdx; } }
        if (Tem("histo")) { j.camHisto = true; j.camHistoOp = 1; }
        if (Tem("grande")) j.camHistoG = j.camHistoGAlvo = 1;
        if (Tem("zebra")) j.camZebra = true;
        if (Tem("realce")) j.camPeaking = true;
        if (Val("grade") is { } gr) j.camGrade = int.Parse(gr);
        if (Val("prop") is { } pr) { j.camProp = int.Parse(pr); j.camFaixa = 1; }
        if (Val("filtro") is { } fi) j.camFiltro = int.Parse(fi);
        if (Val("timer") is { } ti) j.camTimer = int.Parse(ti);
        if (Val("awb") is { } aw) j.camAwb = int.Parse(aw);
        if (Tem("trava")) { j.camTrava = true; j.camTravaPt = new PointF(W0(retrato) * .45f * j.camEsc, H0(retrato) * .5f * j.camEsc); j.camTravaDesde = Environment.TickCount64 - 5000; }
        if (Tem("foco")) { j.camFocoPt = new PointF(W0(retrato) * .45f * j.camEsc, H0(retrato) * .5f * j.camEsc); j.camFocoDesde = Environment.TickCount64 - 800; j.camSolAte = Environment.TickCount64 + 60_000; j.camSolOp = 1; j.CamEv = 2; }
        if (Tem("conta")) j.camContaFim = Environment.TickCount64 + 2500;
        if (Tem("ultima") && Tem("pro")) j.camUltimaDesde = 0;
        static float W0(bool r) => r ? 340 : 960;
        static float H0(bool r) => r ? 604 : 540;
        using var bmp = new Bitmap(W, H, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            if (fundo != null && File.Exists(fundo))
            {   // a foto do protótipo, cobrindo a janela (como background-size: cover)
                using var im = Image.FromFile(fundo);
                float s = Math.Max(W / (float)im.Width, H / (float)im.Height);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(im, (W - im.Width * s) / 2, (H - im.Height * s) / 2, im.Width * s, im.Height * s);
            }
            else
            {
                using var br = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, W, H), Color.FromArgb(120, 140, 160), Color.FromArgb(40, 45, 50), 60f);
                g.FillRectangle(br, 0, 0, W, H);
            }
        }
        if (j.CamAnalisa) AnalisarTeste(j, bmp);
        // mesmo caminho da janela: textura da GPU (a foto por baixo) + alvo do Direct2D sem alfa, lida de volta
        using var f = new ID2D1Factory();
        if (Tem("grava")) j.camGravador = GravadorFalso();
        using (var tela = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(W, H, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul)))
        using (var alvo = new ID2D1RenderTarget(tela))
        {
            for (int i = 0; i < 2; i++)
            {   // o 1º desenho mede; o 2º sai com os realces no lugar
                alvo.BeginDraw(); tela.Canvas.DrawBitmap(bmp.B, 0, 0);
                j.camUltDesenho = Environment.TickCount64 - 5000; j.camUltMexeu = Environment.TickCount64;
                j.DesenharControlesCamera(alvo, f, W, H);
                alvo.EndDraw();
            }
            j.LiberarRecursosCamera(true);
            tela.ReadPixels(bmp.B.Info, bmp.B.GetPixels(), bmp.B.RowBytes, 0, 0);
        }
        j.camGravador = null;
        bmp.Save(png, ImageFormat.Png);
        j.Dispose();
        return 0;
    }

    /// <summary>Só para o teste: um gravador "de mentira" (o selo REC aparece sem abrir arquivo).</summary>
    static GravadorMp4? GravadorFalso() => (GravadorMp4)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GravadorMp4));

    void LiberarTextos()
    {
        foreach (var v in camTextos.Values) v.Bmp.Dispose();
        camTextos.Clear();
    }

    void LiberarRecursosCamera(bool tudo)
    {
        LiberarTextos();
        camPincel?.Dispose(); camPincel = null;
        camDegrade?.Dispose(); camDegrade = null;
        camMiniD2d?.Dispose(); camMiniD2d = null; camUltimaMiniDesenhada = null;
        camFiltroFx?.Dispose(); camFiltroFx = null; camFiltroBmp?.Dispose(); camFiltroBmp = null; camDc?.Dispose(); camDc = null;
        camAnBmp?.Dispose(); camAnBmp = null; camAnGenDesenhada = -1;
        camSombraBmp?.Dispose(); camSombraBmp = null;
        if (!tudo) return;
    }
}
