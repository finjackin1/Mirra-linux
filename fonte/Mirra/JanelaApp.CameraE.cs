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
/// Webcam, proposta E (estilo câmera Samsung + Expert RAW; docs/prototipos/camera/proposta-E.html, aprovada 20/12):
/// modos Pro | Foto | Vídeo ao lado do disparo; Pro com fichas ISO, Velocidade, Brilho, Foco e Branco (régua + Auto);
/// histograma (amplia em RGB), zebra e realce de foco calculados no PC sobre o quadro; grade, faixas de proporção,
/// filtros (prévia + foto), timer; toque = foco + sol do brilho, segurar = trava AE/AF. A folha de controles rápidos
/// (clique direito) é a JanelaCamOpcoes. O que depende do celular só aparece se a câmera deixar (pacote 13).
/// </summary>
sealed partial class JanelaApp
{
    // ---------------------------------------------------------------- estado (proposta E)
    bool camPro; float camModoPos = 1, camProOp;
    int camTimer, camProp, camGrade, camFiltro, camFInt = 100;
    /// <summary>Efeito Realce (luz, granulado, detalhe): abre como ele deixou, ligado ou não, na mesma força (pedido 24/12).</summary>
    bool camEstudio; int camEstInt = 70;
    void PorEstudio() { if (gpu != null) { gpu.Estudio = camEstudio ? camEstInt : 0; gpu.Redesenhar(); } }
    int camAwb, camKelvin = 5200, camMatiz, camIso, camTempoUs;
    bool camTrava, camHisto, camPeaking, camZebra, camEstab = true;
    int camFlicker, camRuido;
    float camHistoOp, camHistoG, camHistoGAlvo;
    int camDialK = -1, camDialIdx; float camDialOp, camDialFrac, camDialMostra; long camDialPula;
    long camSolAte; bool camSolArrasta; float camSolOp;
    long camTravaDesde; PointF camTravaPt;
    long camContaFim; System.Windows.Forms.Timer? camRelogioConta;
    float camFaixa; // 0 = sem faixas .. alvo da proporção (animado)
    readonly float[] camAperto = new float[(int)Cc.N];
    int infoCapac, infoAwb, infoFlicker, infoRuido, infoIsoMin, infoIsoMax, infoTempoMin, infoTempoMax;
    const int CapSensor = 1, CapPos = 2, CapAeTrava = 4, CapAwbTrava = 8, CapOis = 16;

    bool CamAnalisa => camHisto || camPeaking || camZebra;
    bool TemSensor => !infoChegou || (infoCapac & CapSensor) != 0;
    int BitsAwb => !infoChegou ? 63 : infoAwb | 1;
    bool TemEstab => !infoChegou || (infoCapac & CapOis) != 0;
    int BitsFlicker => !infoChegou ? 15 : infoFlicker;
    int BitsRuido => !infoChegou ? 7 : infoRuido;
    int AwbEfetivo => camAwb > 0 && (BitsAwb & (1 << camAwb)) != 0 ? camAwb : 0;

    static readonly Color4 Amarelo = C(0xFF, 0xD6, 0x0A), SobreAc = C(0x00, 0x1a, 0x26);

    void LerOpcoesE(Func<string, int, int> ler)
    {
        // o menu só tem Espelhar, Formato e Realce (pedido 24/12): o que saiu dele volta ao normal, não fica preso ligado
        camTimer = camProp = camGrade = camFiltro = camFlicker = camRuido = 0; camFInt = 100; camEstab = true;
        camEstudio = ler("camEstudio", 0) != 0; camEstInt = Math.Clamp(ler("camEstInt", 70), 10, 100);
        camAwb = Math.Clamp(ler("camAwb", 0), 0, 5);
        camKelvin = Math.Clamp(ler("camKelvin", 5200), 2300, 10000);
        camMatiz = Math.Clamp(ler("camMatiz", 0), -10, 10);
        camIso = Math.Max(0, ler("camIso", 0));
        camTempoUs = Math.Max(0, ler("camTempo", 0));
        camHisto = camPro && ler("camHisto", 0) != 0; camPeaking = false; camRealceDoFoco = false; camZebra = false; // histograma só no Pro, onde está o botão dele; realce só pelo foco manual
        camHistoOp = camHisto ? 1 : 0;
        camFaixa = AlvoFaixa();
    }

    void EnviarControlesE()
    {
        EnviarComando($"CAM ISO {(camPro ? camIso : 0)}");
        EnviarComando($"CAM TEMPO {(camPro ? camTempoUs : 0)}");
        EnviarComando($"CAM AWB {camAwb}");
        EnviarComando($"CAM KELVIN {camKelvin}");
        EnviarComando($"CAM MATIZ {camMatiz}");
        EnviarComando("CAM AETRAVA 0");
        EnviarComando($"CAM FLICKER {camFlicker}");
        EnviarComando($"CAM ESTAB {(camEstab ? 1 : 0)}");
        EnviarComando($"CAM RUIDO {camRuido}");
    }

    static string NomeProp(int p) => p switch { 1 => "4:3", 2 => "1:1", _ => "16:9" };
    static readonly string[] NomesBranco = ["Auto", "Luz do dia", "Nublado", "Lâmpada", "Fluorescente", "Manual"];
    string TextoBranco() => AwbEfetivo == 5 ? camKelvin + " K" : NomesBranco[AwbEfetivo];

    // ---------------------------------------------------------------- modos
    /// <summary>0 Pro, 1 Foto, 2 Vídeo. Fora do Pro, ISO e velocidade voltam ao automático (como no Galaxy).</summary>
    void MudarModo(int m)
    {
        if (camGravador != null) { Avisar("Pare a gravação para trocar o modo"); return; }
        if (m == ModoIdx) return;
        camPro = m == 0; camModoVideo = m == 2; camModoDesde = Environment.TickCount64;
        Salvar("camModo", camPro ? 2 : camModoVideo ? 1 : 0);
        FecharDial();
        if (!camPro && camHisto) MudouE("camHisto", 0);
        EnviarComando($"CAM ISO {(camPro ? camIso : 0)}");
        EnviarComando($"CAM TEMPO {(camPro ? camTempoUs : 0)}");
        AtualizarDica();
        gpu?.Redesenhar();
    }

    void Disparar()
    {
        if (camModoVideo || camGravador != null) { AlternarGravacao(); return; }
        if (camContaFim > 0) return;
        if (camTimer > 0)
        {   // contagem grande no meio; no fim, a foto
            camContaFim = Environment.TickCount64 + camTimer * 1000;
            camRelogioConta ??= new System.Windows.Forms.Timer { Interval = 50 };
            camRelogioConta.Tick -= PassoConta; camRelogioConta.Tick += PassoConta;
            camRelogioConta.Start();
            gpu?.Redesenhar();
            return;
        }
        TirarFoto();
    }

    void PassoConta(object? s, EventArgs e)
    {
        if (camContaFim == 0) { camRelogioConta?.Stop(); return; }
        if (Environment.TickCount64 >= camContaFim) { camContaFim = 0; camRelogioConta?.Stop(); TirarFoto(); }
        gpu?.Redesenhar();
    }

    // ---------------------------------------------------------------- foco, sol, trava
    /// <summary>true = o realce foi ligado sozinho pelo foco manual (não por ele): desliga quando o foco sai do manual.</summary>
    bool camRealceDoFoco;

    void FocoSaiuDoManual()
    {
        if (!camRealceDoFoco) return;
        if (camPeaking) MudouE("camRealce", 0);
        camRealceDoFoco = false; Salvar("camRealceFoco", 0);
    }

    void FocarAqui(Point p)
    {
        FocoSaiuDoManual();
        if (camTrava) MudouNoPainel("camTrava", 0);
        float W = Math.Max(1, painelVideo.ClientSize.Width), H = Math.Max(1, painelVideo.ClientSize.Height);
        EnviarComando($"CAM FOCOP {(int)Math.Round(NaImagem(p.X / W) * 10000)} {(int)Math.Round(p.Y / H * 10000)}");
        if (CamFoco != 1) CamFoco = 1;
        camFocoPt = p; camFocoDesde = Environment.TickCount64;
        camSolAte = Environment.TickCount64 + 2600;
        gpu?.Redesenhar();
    }

    /// <summary>Segurou na imagem: foca ali e, quando o foco assentar, trava foco, brilho e branco (AE/AF).</summary>
    void TravarEm(Point p)
    {
        float W = Math.Max(1, painelVideo.ClientSize.Width), H = Math.Max(1, painelVideo.ClientSize.Height);
        EnviarComando($"CAM FOCOP {(int)Math.Round(NaImagem(p.X / W) * 10000)} {(int)Math.Round(p.Y / H * 10000)}");
        CamFoco = 1; FocoSaiuDoManual();
        camTrava = true; camTravaPt = p; camTravaDesde = Environment.TickCount64;
        camFocoDesde = 0; camSolAte = 0;
        _ = Task.Delay(700).ContinueWith(_ => { try { BeginInvoke(new Action(() => { if (camTrava) EnviarComando("CAM AETRAVA 1"); })); } catch { } });
        camOpcoes?.Atualizar();
        gpu?.Redesenhar();
    }

    void MudarEv(int v)
    {
        if (v == CamEv) return;
        CamEv = v; EnviarComando($"CAM EV {v}"); Salvar("camEv", v);
        camOpcoes?.Atualizar();
        gpu?.Redesenhar();
    }

    // ---------------------------------------------------------------- Pro: fichas e dial
    static readonly int[] IsosPadrao = [50, 64, 80, 100, 125, 160, 200, 250, 320, 400, 500, 640, 800, 1000, 1250, 1600, 2000, 2500, 3200, 4000, 5000, 6400];
    static readonly (int Us, string T)[] TemposPadrao = [(125, "1/8000"), (250, "1/4000"), (500, "1/2000"), (1000, "1/1000"), (2000, "1/500"), (4000, "1/250"),
        (8000, "1/125"), (16667, "1/60"), (33333, "1/30"), (66667, "1/15"), (125000, "1/8"), (250000, "1/4"), (500000, "1/2"), (1000000, "1\"")];

    int[] IsosDaCamera() { var l = IsosPadrao.Where(v => infoIsoMax <= 0 || (v >= infoIsoMin && v <= infoIsoMax)).ToArray(); return l.Length > 0 ? l : IsosPadrao; }
    (int Us, string T)[] TemposDaCamera() { var l = TemposPadrao.Where(v => infoTempoMax <= 0 || (v.Us >= infoTempoMin && v.Us <= infoTempoMax)).ToArray(); return l.Length > 0 ? l : TemposPadrao; }
    static string TempoTxt(int us) => TemposPadrao.OrderBy(t => Math.Abs(t.Us - us)).First().T;
    bool FocoManualOk => !infoChegou || infoFocoMin > 0;

    (string Nome, string Valor, bool Man, bool Ok)[] FichasPro() =>
    [
        ("ISO", camIso == 0 ? "Auto" : camIso.ToString(CultureInfo.InvariantCulture), camIso != 0, TemSensor),
        ("Velocidade", camTempoUs == 0 ? "Auto" : TempoTxt(camTempoUs), camTempoUs != 0, TemSensor),
        ("Brilho", Ev(CamEv), CamEv != 0, true),
        ("Foco", CamFoco == 2 ? DistTxt(CamFocoD) : "Auto", CamFoco == 2, FocoManualOk),
        ("Branco", AwbEfetivo == 0 ? "Auto" : TextoBranco(), AwbEfetivo != 0, (BitsAwb & 62) != 0),
    ];

    string DicaFicha(int i)
    {
        var f = FichasPro();
        if (i < 0 || i >= f.Length) return "";
        return f[i].Ok ? f[i].Nome + ": clique para ajustar" : f[i].Nome + ": esta câmera não deixa ajustar";
    }

    /// <summary>Valores da régua da ficha aberta (o que vai para o celular).</summary>
    int[] DialValores() => camDialK switch
    {
        0 => IsosDaCamera(),
        1 => TemposDaCamera().Select(t => t.Us).ToArray(),
        2 => Enumerable.Range(EvLimite(false), EvLimite(true) - EvLimite(false) + 1).ToArray(),
        3 => Enumerable.Range(0, 21).Select(i => i * 5).ToArray(),
        4 => Enumerable.Range(0, 78).Select(i => 2300 + i * 100).ToArray(),
        _ => [],
    };

    string DialTexto(int v) => camDialK switch
    {
        0 => "ISO " + v, 1 => TempoTxt(v) + " s", 2 => Ev(v), 3 => DistTxt(v), 4 => v + " K", _ => "",
    };

    string DialRotulo(int v) => camDialK switch
    {
        0 => v.ToString(CultureInfo.InvariantCulture), 1 => TempoTxt(v), 2 => Ev(v), 3 => v == 0 ? "perto" : v == 100 ? "∞" : "",
        4 => (v / 1000f).ToString("0.0", CultureInfo.GetCultureInfo("pt-BR")) + "K", _ => "",
    };

    static int Perto(int[] vals, int v) { int m = 0; for (int i = 1; i < vals.Length; i++) if (Math.Abs(vals[i] - v) < Math.Abs(vals[m] - v)) m = i; return m; }

    bool DialNoAuto => camDialK switch { 0 => camIso == 0, 1 => camTempoUs == 0, 3 => CamFoco != 2, 4 => AwbEfetivo == 0, _ => false };

    void AlternarDial(int i) { if (camDialK == i) FecharDial(); else AbrirDial(i); }

    void AbrirDial(int i)
    {
        var f = FichasPro();
        if (i < 0 || i >= f.Length) return;
        if (!f[i].Ok) { Avisar("Esta câmera não deixa ajustar " + f[i].Nome.ToLowerInvariant()); return; }
        camDialK = i;
        var vals = DialValores();
        camDialIdx = i switch
        {
            0 => Perto(vals, camIso == 0 ? 200 : camIso),
            1 => Perto(vals, camTempoUs == 0 ? 16667 : camTempoUs),
            2 => Perto(vals, CamEv),
            3 => Perto(vals, CamFoco == 2 ? CamFocoD : 100),
            _ => Perto(vals, AwbEfetivo == 5 ? camKelvin : 5200),
        };
        camDialFrac = camDialMostra = camDialIdx;
        AtualizarDica();
        gpu?.Redesenhar();
    }

    void FecharDial() { camDialK = -1; gpu?.Redesenhar(); }

    void DialIr(int n)
    {
        var vals = DialValores();
        if (vals.Length == 0) return;
        n = Math.Clamp(n, 0, vals.Length - 1);
        bool mudouIdx = n != camDialIdx;
        camDialIdx = n;
        if (!camReguaArr) camDialFrac = n;
        int v = vals[n];
        if (mudouIdx || DialNoAuto) camDialPula = Environment.TickCount64;
        switch (camDialK)
        {
            case 0: if (camIso != v) { camIso = v; EnviarComando($"CAM ISO {v}"); Salvar("camIso", v); } break;
            case 1: if (camTempoUs != v) { camTempoUs = v; EnviarComando($"CAM TEMPO {v}"); Salvar("camTempo", v); } break;
            case 2: MudarEv(v); break;
            case 3:
                if (CamFoco != 2 || CamFocoD != v)
                {
                    CamFoco = 2; CamFocoD = v;
                    EnviarComando("CAM FOCO 2"); EnviarComando($"CAM FOCOD {v}");
                    Salvar("camFoco", 2); Salvar("camFocoD", v);
                }
                break;
            case 4:
                if (camAwb != 5 || camKelvin != v)
                {
                    camAwb = 5; camKelvin = v;
                    EnviarComando("CAM AWB 5"); EnviarComando($"CAM KELVIN {v}");
                    Salvar("camAwb", 5); Salvar("camKelvin", v);
                }
                break;
        }
        camOpcoes?.Atualizar();
        gpu?.Redesenhar();
    }

    void DialAuto()
    {
        switch (camDialK)
        {
            case 0: camIso = 0; EnviarComando("CAM ISO 0"); Salvar("camIso", 0); break;
            case 1: camTempoUs = 0; EnviarComando("CAM TEMPO 0"); Salvar("camTempo", 0); break;
            case 3: CamFoco = 0; EnviarComando("CAM FOCO 0"); Salvar("camFoco", 0); FocoSaiuDoManual(); break;
            case 4: MudouE("camAwb", 0); break;
        }
        camOpcoes?.Atualizar();
        gpu?.Redesenhar();
    }

    void DialPadrao() { if (camDialK == 2) DialIr(Perto(DialValores(), 0)); else DialAuto(); }

    // ---------------------------------------------------------------- folha de controles rápidos
    JanelaCamOpcoes CriarFolha() => camOpcoes ??= new JanelaCamOpcoes(this, EstadoCamera, MudouNoPainel,
        () => { camPainel = null; camPainelFechou = Environment.TickCount64; gpu?.Redesenhar(); }, RecortarTela, FolhaEm);

    /// <summary>Folha (JanelaCamOpcoes) no ponto da tela; sub = já dentro de um ajuste ("" = grade).</summary>
    void AbrirFolha(string sub, Point? tela)
    {
        Mexeu();
        CriarFolha();
        camPainel = sub;
        camOpcoes.Retrato = CamRetrato;
        var jan = painelVideo.RectangleToScreen(painelVideo.ClientRectangle);
        var pt = tela ?? new Point(jan.X + jan.Width / 2, jan.Y + jan.Height / 4);
        _ = camOpcoes.MostrarAsync(sub, pt, jan);
        gpu?.Redesenhar();
    }

    /// <summary>Folha mudou de lugar (tela) ou fechou (vazio): a sombra embaixo dela acompanha.</summary>
    void FolhaEm(Rectangle tela)
    {
        bool nova = camFolhaRet.IsEmpty;
        camFolhaRet = tela.IsEmpty ? default : (RectangleF)painelVideo.RectangleToClient(tela);
        if (nova && !tela.IsEmpty) camFolhaDesde = Environment.TickCount64;
        gpu?.Redesenhar();
    }

    /// <summary>Pedaço da imagem desenhada (vídeo + controles) embaixo de um retângulo da tela; null se não vier em 300 ms.</summary>
    Task<Bitmap?> RecortarTela(Rectangle tela)
    {
        var g = gpu;
        if (g == null) return Task.FromResult<Bitmap?>(null);
        var tcs = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        g.RecorteFeito = b => { if (!tcs.TrySetResult(b)) b.Dispose(); };
        g.PedirRecorte(painelVideo.RectangleToClient(tela));
        g.PedirQuadro();
        _ = Task.Delay(300).ContinueWith(_ => tcs.TrySetResult(null));
        return tcs.Task;
    }

    JsonObject EstadoCamera() => new()
    {
        ["frontal"] = !Traseira, ["luz"] = CamFlash, ["luzInt"] = CamFlashN, ["temLuz"] = !Traseira || !infoChegou || infoForca > 0,
        ["temForca"] = !Traseira || !infoChegou || infoForca > 1,
        ["timer"] = camTimer, ["prop"] = camProp, ["ev"] = CamEv, ["evMin"] = EvLimite(false), ["evMax"] = EvLimite(true), ["trava"] = camTrava,
        ["awb"] = AwbEfetivo, ["awbBits"] = BitsAwb, ["k"] = camKelvin, ["matiz"] = camMatiz,
        ["filtro"] = camFiltro, ["fInt"] = camFInt, ["estudio"] = camEstudio, ["estInt"] = camEstInt,["grade"] = camGrade,
        ["esp"] = camEspelho, ["qr"] = CamQr, ["retrato"] = CamRetrato, ["som"] = CamSom,
        ["histo"] = camHisto, ["realce"] = camPeaking, ["zebra"] = camZebra,
        ["giro"] = CamGiro, ["nitidez"] = CamLimite, ["flicker"] = camFlicker, ["flickerBits"] = BitsFlicker,
        ["estab"] = camEstab, ["temEstab"] = TemEstab, ["ruido"] = camRuido, ["ruidoBits"] = BitsRuido, ["pasta"] = DescPastas(),
    };

    /// <summary>Opções novas da proposta E (folha, fichas, botões ao lado do disparo). true = era dela.</summary>
    bool MudouE(string k, int v)
    {
        switch (k)
        {
            case "camTimer": camTimer = v is 2 or 5 or 10 ? v : 0; Salvar(k, camTimer); break;
            case "camProp": camProp = Math.Clamp(v, 0, 2); Salvar(k, camProp); break;
            case "camGrade": camGrade = Math.Clamp(v, 0, 3); Salvar(k, camGrade); break;
            case "camFiltro": camFiltro = Math.Clamp(v, 0, Filtros.Length - 1); Salvar(k, camFiltro); break;
            case "camEstudio": camEstudio = v != 0; PorEstudio(); Salvar(k, camEstudio ? 1 : 0); Base.Log($"webcam: realce {(camEstudio ? "ligado, força " + camEstInt : "desligado")}"); Avisar(camEstudio ? "Realce ligado" : "Realce desligado"); break;
            case "camEstInt": camEstInt = Math.Clamp(v, 10, 100); PorEstudio(); Salvar(k, camEstInt); break;
            case "camFInt":camFInt = Math.Clamp(v, 0, 100); Salvar(k, camFInt); break;
            case "camAwb":
                camAwb = Math.Clamp(v, 0, 5);
                if (camAwb != 5 && camMatiz != 0) { camMatiz = 0; EnviarComando("CAM MATIZ 0"); Salvar("camMatiz", 0); }
                EnviarComando($"CAM AWB {camAwb}"); Salvar(k, camAwb);
                if (camAwb == 5) EnviarComando($"CAM KELVIN {camKelvin}");
                break;
            case "camKelvin": camKelvin = Math.Clamp(v, 2300, 10000); EnviarComando($"CAM KELVIN {camKelvin}"); Salvar(k, camKelvin); break;
            case "camMatiz": camMatiz = Math.Clamp(v, -10, 10); EnviarComando($"CAM MATIZ {camMatiz}"); Salvar(k, camMatiz); break;
            case "camTrava":
                camTrava = v != 0;
                EnviarComando($"CAM AETRAVA {(camTrava ? 1 : 0)}");
                if (camTrava) { camTravaPt = PointF.Empty; camTravaDesde = Environment.TickCount64; }
                Avisar(camTrava ? "Foco e brilho travados" : "Foco e brilho soltos");
                break;
            case "camHisto": camHisto = v != 0; Salvar(k, v != 0 ? 1 : 0); break;
            case "camRealce": camPeaking = v != 0; camRealceDoFoco = false; Salvar(k, v != 0 ? 1 : 0); Salvar("camRealceFoco", 0); break;
            case "camZebra": camZebra = v != 0; Salvar(k, v != 0 ? 1 : 0); break;
            case "camFlicker": camFlicker = Math.Clamp(v, 0, 3); EnviarComando($"CAM FLICKER {camFlicker}"); Salvar(k, camFlicker); break;
            case "camEstab": camEstab = v != 0; EnviarComando($"CAM ESTAB {(camEstab ? 1 : 0)}"); Salvar(k, camEstab ? 1 : 0); break;
            case "camRuido": camRuido = Math.Clamp(v, 0, 2); EnviarComando($"CAM RUIDO {camRuido}"); Salvar(k, camRuido); break;
            default: return false;
        }
        return true;
    }

    // ---------------------------------------------------------------- filtros (mesmas contas do CSS: Filter Effects, W3C)
    /// <summary>Matriz 4x5 (linhas: saída R, G, B, A; colunas: entrada R, G, B, A e constante).</summary>
    sealed record Filtro(string Nome, float[,] M);

    static float[,] Ident() { var m = new float[4, 5]; for (int i = 0; i < 4; i++) m[i, i] = 1; return m; }
    static float[,] Vezes(float[,] b, float[,] a)
    {   // b depois de a
        var r = new float[4, 5];
        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++) { float s = 0; for (int k = 0; k < 4; k++) s += b[i, k] * a[k, j]; r[i, j] = s; }
            float c = b[i, 4]; for (int k = 0; k < 4; k++) c += b[i, k] * a[k, 4]; r[i, 4] = c;
        }
        return r;
    }
    static float[,] De3(float[] v) { var m = Ident(); for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) m[i, j] = v[i * 3 + j]; return m; }
    static float[,] Brilho(float b) => De3([b, 0, 0, 0, b, 0, 0, 0, b]);
    static float[,] Contraste(float c) { var m = De3([c, 0, 0, 0, c, 0, 0, 0, c]); for (int i = 0; i < 3; i++) m[i, 4] = .5f - .5f * c; return m; }
    static float[,] Saturar(float s) => De3([.213f + .787f * s, .715f - .715f * s, .072f - .072f * s, .213f - .213f * s, .715f + .285f * s, .072f - .072f * s, .213f - .213f * s, .715f - .715f * s, .072f + .928f * s]);
    static float[,] Sepia(float a)
    {
        float u = 1 - a;
        return De3([.393f + .607f * u, .769f - .769f * u, .189f - .189f * u, .349f - .349f * u, .686f + .314f * u, .168f - .168f * u, .272f - .272f * u, .534f - .534f * u, .131f + .869f * u]);
    }
    static float[,] Matiz(float graus)
    {
        float c = MathF.Cos(graus * MathF.PI / 180), s = MathF.Sin(graus * MathF.PI / 180);
        return De3([.213f + c * .787f - s * .213f, .715f - c * .715f - s * .715f, .072f - c * .072f + s * .928f,
                    .213f - c * .213f + s * .143f, .715f + c * .285f + s * .140f, .072f - c * .072f - s * .283f,
                    .213f - c * .213f - s * .787f, .715f - c * .715f + s * .715f, .072f + c * .928f + s * .072f]);
    }
    static float[,] Cadeia(params float[][,] fs) { var m = Ident(); foreach (var f in fs) m = Vezes(f, m); return m; }

    static readonly Filtro[] Filtros =
    [
        new("Original", Ident()),
        new("Quente", Cadeia(Sepia(.35f), Saturar(1.25f), Brilho(1.03f))),
        new("Frio", Cadeia(Matiz(-12), Saturar(.9f), Brilho(1.02f), Contraste(1.05f))),
        new("Vívido", Cadeia(Saturar(1.6f), Contraste(1.12f))),
        new("Suave", Cadeia(Contraste(.86f), Brilho(1.08f), Saturar(.85f))),
        new("P&B", Cadeia(Saturar(0), Contraste(1.1f))),
        new("Filme", Cadeia(Sepia(.2f), Contraste(.92f), Saturar(.8f), Brilho(1.04f))),
    ];

    /// <summary>Filtro escolhido misturado com o original pela intensidade (como a imagem filtrada por cima, com opacidade).</summary>
    float[,] MatrizFiltro()
    {
        var f = Filtros[Math.Clamp(camFiltro, 0, Filtros.Length - 1)].M; var id = Ident(); float t = camFInt / 100f;
        var r = new float[4, 5];
        for (int i = 0; i < 4; i++) for (int j = 0; j < 5; j++) r[i, j] = id[i, j] + (f[i, j] - id[i, j]) * t;
        return r;
    }

    /// <summary>Foto: recorte da proporção (no meio) e filtro.</summary>
    Bitmap TratarFoto(Bitmap b)
    {
        var rec = new Rectangle(0, 0, b.Width, b.Height);
        if (camProp != 0)
        {
            float ra = RazaoProp(b.Width >= b.Height);
            if (b.Width / (float)b.Height > ra) { int w = (int)Math.Round(b.Height * ra); rec = new Rectangle((b.Width - w) / 2, 0, w, b.Height); }
            else { int h = (int)Math.Round(b.Width / ra); rec = new Rectangle(0, (b.Height - h) / 2, b.Width, h); }
        }
        if (camFiltro == 0 && rec.Size == b.Size) return b;
        var nova = new Bitmap(rec.Width, rec.Height, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(nova);
        using var ia = new ImageAttributes();
        if (camFiltro != 0)
        {
            var m = MatrizFiltro(); var cm = new ColorMatrix();
            for (int i = 0; i < 4; i++) { for (int j = 0; j < 4; j++) cm[j, i] = m[i, j]; cm[4, i] = m[i, 4]; }
            cm[4, 4] = 1;
            ia.SetColorMatrix(cm);
        }
        g.DrawImage(b, new Rectangle(0, 0, rec.Width, rec.Height), rec.X, rec.Y, rec.Width, rec.Height, GraphicsUnit.Pixel, ia);
        return nova;
    }

    /// <summary>Largura/altura da proporção escolhida, deitada ou em pé.</summary>
    float RazaoProp(bool deitada)
    {
        var (a, b) = camProp switch { 1 => (4f, 3f), 2 => (1f, 1f), _ => (16f, 9f) };
        return deitada ? a / b : b / a;
    }
    float AlvoFaixa() => camProp == 0 ? 0 : 1;

    // ---------------------------------------------------------------- análise do quadro (histograma, zebra, realce)
    long camAnUlt;
    volatile int[][]? camAnHist;              // 4 x 64: R, G, B, luz
    volatile byte[]? camAnSobre; int camAnW, camAnH; volatile int camAnGen; int camAnGenDesenhada = -1;
    ID2D1Bitmap? camAnBmp;

    /// <summary>Thread do vídeo, ~10 por segundo: amostra o NV12 em 480 px de largura (como o protótipo).</summary>
    unsafe void Analisar(byte* d, int pitch, int altTex, int w, int h)
    {
        long agora = Environment.TickCount64;
        if (agora - camAnUlt < 100 || w < 8 || h < 8) return;
        camAnUlt = agora;
        try
        {
            const int AW = 480;
            int AH = Math.Max(2, (int)Math.Round(AW * h / (float)w));
            var hs = new int[4][]; for (int i = 0; i < 4; i++) hs[i] = new int[64];
            var L = new float[AW * AH];
            byte* uvBase = d + (long)pitch * altTex;
            for (int y = 0; y < AH; y++)
            {
                int sy = Math.Min(h - 1, (int)((y + .5f) * h / AH));
                byte* yl = d + (long)pitch * sy, uvl = uvBase + (long)pitch * (sy / 2);
                for (int x = 0; x < AW; x++)
                {
                    int sx = Math.Min(w - 1, (int)((x + .5f) * w / AW));
                    int Y = yl[sx] - 16, U = uvl[sx & ~1] - 128, V = uvl[(sx & ~1) + 1] - 128, c = 298 * Y;
                    int r = Math.Clamp((c + 459 * V + 128) >> 8, 0, 255), g = Math.Clamp((c - 55 * U - 136 * V + 128) >> 8, 0, 255), b = Math.Clamp((c + 541 * U + 128) >> 8, 0, 255);
                    float l = .299f * r + .587f * g + .114f * b;
                    L[y * AW + x] = l;
                    hs[0][r >> 2]++; hs[1][g >> 2]++; hs[2][b >> 2]++; hs[3][Math.Min(63, (int)l >> 2)]++;
                }
            }
            camAnHist = hs;
            if (camZebra || camPeaking)
            {
                var o = new byte[AW * AH * 4];
                for (int y = 1; y < AH - 1; y++)
                    for (int x = 1; x < AW - 1; x++)
                    {
                        int p = y * AW + x, q = p * 4;
                        if (camZebra && L[p] > 235 && ((x + y) % 8) < 4) { o[q] = o[q + 1] = o[q + 2] = o[q + 3] = 200; continue; }
                        if (camPeaking)
                        {
                            float gx = L[p + 1] - L[p - 1], gy = L[p + AW] - L[p - AW];
                            if (gx * gx + gy * gy > 5200) { o[q] = 83; o[q + 1] = 235; o[q + 2] = 55; o[q + 3] = 235; } // rgb(60,255,90) a .92, pré-multiplicado
                        }
                    }
                camAnW = AW; camAnH = AH; camAnSobre = o; camAnGen++;
            }
            else camAnSobre = null;
            gpu?.PedirQuadro();
        }
        catch (Exception e) { Base.Log("webcam: analise: " + e.Message); }
    }

    // ---------------------------------------------------------------- desenho (thread do vídeo)
    static float Saida(float t) => 1 - (1 - t) * (1 - t) * (1 - t);
    static float Mola(float t) { t = Math.Clamp(t, 0, 1); float u = t - 1; return 1 + 2.70158f * u * u * u + 1.70158f * u * u; } // ease-out-back (--mola)
    static Color4 Mul(Color4 c, float a) => new(c.R, c.G, c.B, c.A * a);
    static Color4 Mix(Color4 a, Color4 b, float t) => new(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t, a.A + (b.A - a.A) * t);
    static float Ir(float v, float alvo, float dt, float tau) { v += (alvo - v) * (1 - MathF.Exp(-dt / tau)); return MathF.Abs(v - alvo) < .002f ? alvo : v; }

    /// <summary>Apertado (0..1, animado 80 ms): o botão encolhe.</summary>
    float Aperto(Cc c, float dt)
    {
        int i = (int)c;
        camAperto[i] = Ir(camAperto[i], camApertado == i && camHover == i ? 1 : 0, dt, .03f);
        return camAperto[i];
    }

    /// <summary>"Vidro" da proposta E: rgba(28,28,28,.62), borda branca 10%, sombra 0 2px 6px + 0 10px 30px.</summary>
    void Vidro(ID2D1RenderTarget a, ID2D1SolidColorBrush p, RectangleF r, float raio, float op)
    {
        float e = camEsc;
        for (int i = 1; i <= 3; i++)
        {
            var s = RectangleF.Inflate(r, i * 2.5f * e, i * 2.5f * e); s.Offset(0, (2 + i * 2) * e);
            p.Color = new Color4(0, 0, 0, .035f * op);
            a.FillRoundedRectangle(new RoundedRectangle(s, raio + i * 2.5f * e, raio + i * 2.5f * e), p);
        }
        p.Color = new Color4(28 / 255f, 28 / 255f, 28 / 255f, .62f * op);
        a.FillRoundedRectangle(new RoundedRectangle(r, raio, raio), p);
        p.Color = new Color4(1, 1, 1, .10f * op);
        a.DrawRoundedRectangle(new RoundedRectangle(RectangleF.Inflate(r, -.5f * e, -.5f * e), raio, raio), p, 1 * e);
    }

    /// <summary>Botão redondo de vidro (.red): hover rgba(60,60,60,.75), apertado 88% com mola; liga = azul.</summary>
    void Redondo(ID2D1RenderTarget a, ID2D1SolidColorBrush p, Cc c, string ico, float op, float dt, bool liga = false, float giro = 0, float escala = 1, float px = 18)
    {
        float e = camEsc; var r = L0(c); float h = Realce(c, dt);
        float s = (1 - .12f * Aperto(c, dt)) * escala;
        var cc = new Vector2(r.X + r.Width / 2, r.Y + r.Height / 2);
        var rr = new RectangleF(cc.X - r.Width / 2 * s, cc.Y - r.Height / 2 * s, r.Width * s, r.Height * s);
        Vidro(a, p, rr, rr.Width / 2, op);
        if (liga) Fundo(a, p, rr, rr.Width / 2, CorAc, op);
        else if (h > .01f) Fundo(a, p, rr, rr.Width / 2, new Color4(60 / 255f, 60 / 255f, 60 / 255f, .75f * h), op);
        if (giro != 0) a.Transform = Matrix3x2.CreateRotation(giro * MathF.PI / 180, cc) * a.Transform;
        Icone(a, ico, px * e * s, liga ? SobreAc : Branco, cc.X, cc.Y, op);
        if (giro != 0) a.Transform = Matrix3x2.CreateRotation(-giro * MathF.PI / 180, cc) * a.Transform;
    }

    void DesenharControlesCamera(ID2D1RenderTarget alvo, ID2D1Factory f, float W, float H)
    {
        if (!ReferenceEquals(alvo, camAlvo)) { LiberarRecursosCamera(false); camAlvo = alvo; }
        camPincel ??= alvo.CreateSolidColorBrush(Branco);
        long agora = Environment.TickCount64;
        float dt = camUltDesenho == 0 ? 0.033f : Math.Min(0.2f, (agora - camUltDesenho) / 1000f);
        camUltDesenho = agora;
        var p = camPincel;

        // filtro na prévia (a imagem que já está no quadro passa pela matriz de cor)
        if (camFiltro != 0 && camFInt > 0) DesenharFiltro(alvo, W, H);

        // ocioso: 3 s parado (ou 0,7 s fora da janela) -> controles somem; folha, escolha, Pro aberto ou QR seguram
        bool segura = camPainel != null || camEscolher || camHover >= 0 || camApertado >= 0 || camAbaixo || camQrOp > 0.05f
            || camDialK >= 0 || camReguaArr || camSolArrasta || camContaFim > 0;
        if (segura) camUltMexeu = agora;
        bool mostra = agora - camUltMexeu < (camDentro ? 3000 : 700);
        camVis = Ir(camVis, mostra ? 1 : 0, dt, .08f);

        // QR à vista: aparece e segue o código; some 1,5 s depois de não ser mais lido
        bool qrVivo = CamQr && camQrTexto != null && agora - Interlocked.Read(ref camQrVisto) < 1500 || (camHover == (int)Cc.QrAcao && camQrTexto != null);
        if (qrVivo && !camQrAlvo.IsEmpty)
        {
            if (camQrMostra.IsEmpty || camQrOp < 0.05f) camQrMostra = camQrAlvo;
            else
            {
                float k = 1 - MathF.Exp(-dt / 0.12f);
                camQrMostra = new RectangleF(camQrMostra.X + (camQrAlvo.X - camQrMostra.X) * k, camQrMostra.Y + (camQrAlvo.Y - camQrMostra.Y) * k,
                    camQrMostra.Width + (camQrAlvo.Width - camQrMostra.Width) * k, camQrMostra.Height + (camQrAlvo.Height - camQrMostra.Height) * k);
            }
        }
        camQrOp = Ir(camQrOp, qrVivo ? 1 : 0, dt, .08f);

        // animações de estado (250 ms ease-out; modos e Pro)
        camModoPos = Ir(camModoPos, ModoIdx, dt, .06f);
        camProOp = Ir(camProOp, camPro ? 1 : 0, dt, .06f);
        camDialOp = Ir(camDialOp, camPro && camDialK >= 0 ? 1 : 0, dt, .06f);
        if (camDialOp == 0 && !camPro) camDialK = -1;
        camHistoOp = Ir(camHistoOp, camHisto ? 1 : 0, dt, .06f);
        camHistoG = Ir(camHistoG, camHistoGAlvo, dt, .08f);
        camDialMostra = camReguaArr ? camDialFrac : Ir(camDialMostra, camDialIdx, dt, .06f);
        camFaixa = Ir(camFaixa, AlvoFaixa(), dt, .08f);
        bool solVis = agora < camSolAte || camSolArrasta;
        camSolOp = Ir(camSolOp, solVis ? 1 : 0, dt, .06f);

        var L = Montar(W, H);
        float e = camEsc;
        camLei = L;
        float op = camVis;

        DesenharAnalise(alvo, p, W, H);
        DesenharGrade(alvo, p, W, H);
        DesenharFaixas(alvo, p, W, H);

        if (MostraRostos) DesenharRostos(alvo, p, W, H);
        if (camQrOp > 0.01f && !camQrMostra.IsEmpty) Cantos(alvo, p, QrNaJanela(W, H), 8 * e, 3 * e, 16 * e, Mul(CorAc, camQrOp));

        DesenharFoco(alvo, p, agora);

        // disparo: clarão branco (.85 -> 0, 260 ms)
        if (camDisparoDesde > 0)
        {
            float t = (agora - camDisparoDesde) / 260f;
            if (t >= 1) camDisparoDesde = 0;
            else { p.Color = new Color4(1, 1, 1, .85f * (1 - t)); alvo.FillRectangle(new RectangleF(0, 0, W, H), p); }
        }
        // trocar câmera: a imagem escurece e volta
        if (camTrocaDesde > 0)
        {
            float ms = agora - camTrocaDesde;
            float a = ms < 300 ? .3f * Entra(ms / 300f) : .3f * (1 - Entra((ms - 300) / 300f));
            if (ms > 640) a = 0;
            if (a > .005f) { p.Color = new Color4(0, 0, 0, a); alvo.FillRectangle(new RectangleF(0, 0, W, H), p); }
        }

        if (op > 0.01f)
        {
            // sombra da coluna do disparo (deitada: 112 px à direita até .35; em pé: 150 px embaixo até .5)
            using (var st = alvo.CreateGradientStopCollection(new[] { new GradientStop { Position = 0, Color = new Color4(0, 0, 0, 0) }, new GradientStop { Position = 1, Color = new Color4(0, 0, 0, CamRetrato ? .5f : .35f) } }))
            using (var g = alvo.CreateLinearGradientBrush(CamRetrato
                ? new LinearGradientBrushProperties { StartPoint = new Vector2(0, H - 150 * e), EndPoint = new Vector2(0, H) }
                : new LinearGradientBrushProperties { StartPoint = new Vector2(W - 112 * e, 0), EndPoint = new Vector2(W, 0) }, st))
            {
                g.Opacity = op;
                alvo.FillRectangle(L.Trilho, g);
            }
            float d = (1 - op) * 8 * e;
            alvo.Transform = Matrix3x2.CreateTranslation(0, -d);
            DesenharTopo(alvo, p, L, op, dt, agora);
            DesenharHisto(alvo, f, p, L, op);
            alvo.Transform = CamRetrato ? Matrix3x2.CreateTranslation(0, d) : Matrix3x2.CreateTranslation(d, 0);
            DesenharColuna(alvo, p, L, op, dt, agora);
            DesenharModos(alvo, p, L, op, dt);
            DesenharZoom(alvo, p, L, op, dt);
            alvo.Transform = Matrix3x2.CreateTranslation(0, CamRetrato ? -d : d);
            DesenharPro(alvo, p, L, op, dt, agora);
            alvo.Transform = Matrix3x2.Identity;
        }
        DesenharSol(alvo, p, L);
        DesenharConta(alvo, p, W, H, agora);
        DesenharVoo(alvo, p, L, W, H);

        // gravando: pílula no alto (fica mesmo ocioso); ponto vermelho pisca 1 s
        if (camGravador != null)
        {
            var r = L.Rec;
            Vidro(alvo, p, r, r.Height / 2, 1);
            float pisca = ((agora - camGravaDesde) % 1000) < 500 ? 1f : .25f;
            p.Color = Mul(Vermelho, pisca);
            alvo.FillEllipse(new Ellipse(new Vector2(r.X + 12 * e + 4.5f * e, r.Y + r.Height / 2), 4.5f * e, 4.5f * e), p);
            Txt(alvo, TextoRec(), 14 * e, "semi", Branco, r.X + 12 * e + 9 * e + 8 * e, r.Y + r.Height / 2, 1);
        }

        if (L.Vis[(int)Cc.QrAcao] && camQrTexto is { } qt) DesenharBotaoQr(alvo, p, L.R[(int)Cc.QrAcao], QrNaJanela(W, H), qt, camQrOp, dt);

        // aviso no alto (62 px): escolhendo rosto (fixo) ou o último aviso (some depois do tempo)
        string? aviso = null; float opA = 1f;
        if (camEscolher) aviso = camRostos.Length == 0 ? "Nenhum rosto à vista" : "Clique no rosto que a câmera vai seguir";
        else if (camAviso is { } t0)
        {
            long falta = Interlocked.Read(ref camAvisoAte) - agora;
            if (falta > 0) { opA = Math.Min(1f, falta / 150f) * Math.Min(1f, (agora - camAvisoDesde) / 150f); aviso = t0; }
            else camAviso = null;
        }
        if (aviso != null)
        {
            var m = Medir(aviso, 13 * e, "texto");
            float pw = m.W + 28 * e, ph = 32 * e;
            var caixa = new RectangleF((W - pw) / 2, 62 * e - 6 * e * (1 - opA), pw, ph);
            Vidro(alvo, p, caixa, ph / 2, opA);
            Txt(alvo, aviso, 13 * e, "texto", Branco, caixa.X + 14 * e, caixa.Y + ph / 2, opA);
        }

        bool sombraAnima = DesenharSombraFolha(alvo, agora);

        // animações em andamento pedem o próximo quadro (nunca Redesenhar aqui: seria um quadro dentro do outro)
        if (sombraAnima) gpu?.PedirQuadro();
        bool anim = camVooBmp != null || (camTrocaDesde > 0 && agora - camTrocaDesde < 700) || camAtivoDesde.Values.Any(v => agora - v < 300)
            || (camUltimaDesde > 0 && agora - camUltimaDesde < 500) || MathF.Abs(camMiolo - (camGravador != null ? 1 : 0)) > .01f
            || MathF.Abs(camModoPos - ModoIdx) > .001f || (camProOp > 0 && camProOp < 1) || (camDialOp > 0 && camDialOp < 1)
            || (camHistoOp > 0 && camHistoOp < 1) || MathF.Abs(camHistoG - camHistoGAlvo) > .001f || MathF.Abs(camDialMostra - camDialIdx) > .002f
            || MathF.Abs(camFaixa - AlvoFaixa()) > .002f || (camSolOp > 0 && camSolOp < 1) || solVis || camFocoDesde > 0 || camDisparoDesde > 0
            || (camTravaDesde > 0 && agora - camTravaDesde < 400) || camContaFim > 0 || camGravador != null || (camVis > 0 && camVis < 1)
            || agora - camDialPula < 160 || camAperto.Any(v => v > 0 && v < 1) || (camQrOp > 0 && camQrOp < 1);
        if (anim) gpu?.PedirQuadro();
    }

    // ---------------------------------------------------------------- sombra da folha
    // A folha é outra janela (WebView2); a sombra dela (box-shadow 0 4px 12px .35 + 0 24px 60px .45 do protótipo) é
    // desenhada aqui, embaixo dela, e entra no recorte que vira o fundo de vidro. Calculada no processador (desfoque
    // gaussiano ~ 3 caixas), uma vez por tamanho; como no CSS, não passa por baixo da folha.
    internal RectangleF camFolhaRet; internal long camFolhaDesde;
    ID2D1Bitmap? camSombraBmp; SizeI camSombraTam; int camSombraPad;

    bool DesenharSombraFolha(ID2D1RenderTarget alvo, long agora)
    {
        var r = camFolhaRet;
        if (r.Width < 8 || r.Height < 8 || (camOpcoes == null && !teste)) return false;
        try
        {
            float e = camEsc, t = Math.Clamp((agora - camFolhaDesde) / 250f, 0, 1);
            var tam = new SizeI((int)MathF.Round(r.Width), (int)MathF.Round(r.Height));
            if (camSombraBmp == null || camSombraTam.Width != tam.Width || camSombraTam.Height != tam.Height)
            {
                camSombraBmp?.Dispose(); camSombraBmp = null;
                var (px, pad, cw, ch) = CalcularSombra(tam.Width, tam.Height, e);
                unsafe
                {
                    fixed (byte* p = px)
                        camSombraBmp = alvo.CreateBitmap(new SizeI(cw, ch), (IntPtr)p, (uint)(cw * 4),
                            new BitmapProperties(new D2DPixelFormat(Format.B8G8R8A8_UNorm, D2DAlpha.Premultiplied)));
                }
                camSombraTam = tam; camSombraPad = pad;
            }
            float P = camSombraPad;
            alvo.DrawBitmap(camSombraBmp, new RectangleF(MathF.Round(r.X) - P, MathF.Round(r.Y) - P, tam.Width + 2 * P, tam.Height + 2 * P),
                Entra(t), BitmapInterpolationMode.NearestNeighbor, null);
            return t < 1;
        }
        catch (Exception ex) { Base.Log("webcam: sombra da folha: " + ex.Message); camFolhaRet = default; return false; }
    }

    /// <summary>Imagem BGRA pré-multiplicada (preto com alfa) da sombra de um retângulo w x h de cantos 24*e, com
    /// folga pad em volta. Alfa = as duas sombras compostas (over), zerado dentro do retângulo.</summary>
    static (byte[] px, int pad, int cw, int ch) CalcularSombra(int w, int h, float e)
    {
        int pad = (int)MathF.Ceiling((24 + 3 * 30) * e);
        int cw = w + 2 * pad, ch = h + 2 * pad;
        float raio = 24 * e;
        var forma = new float[cw * ch];
        // cobertura do retângulo de cantos curvos (borda suavizada em 1 px)
        for (int y = 0; y < ch; y++)
            for (int x = 0; x < cw; x++)
            {
                float qx = MathF.Abs(x + .5f - pad - w / 2f) - (w / 2f - raio), qy = MathF.Abs(y + .5f - pad - h / 2f) - (h / 2f - raio);
                float fora = MathF.Sqrt(MathF.Max(qx, 0) * MathF.Max(qx, 0) + MathF.Max(qy, 0) * MathF.Max(qy, 0)) + MathF.Min(MathF.Max(qx, qy), 0) - raio;
                forma[y * cw + x] = Math.Clamp(.5f - fora, 0, 1);
            }
        float[] Camada(float dy, float desfoque)
        {
            var a = new float[cw * ch];
            int d = (int)MathF.Round(dy * e);
            for (int y = 0; y < ch; y++)
            {
                int ys = y - d;
                if (ys < 0 || ys >= ch) continue;
                Array.Copy(forma, ys * cw, a, y * cw, cw);
            }
            Desfocar(a, cw, ch, desfoque / 2 * e);
            return a;
        }
        var a1 = Camada(4, 12); var a2 = Camada(24, 60);
        var px = new byte[cw * ch * 4];
        for (int i = 0; i < forma.Length; i++)
        {
            float s1 = .35f * a1[i], s2 = .45f * a2[i];
            float a = (1 - (1 - s1) * (1 - s2)) * (1 - forma[i]);
            px[i * 4 + 3] = (byte)Math.Clamp((int)MathF.Round(a * 255), 0, 255); // preto pré-multiplicado: só o alfa
        }
        return (px, pad, cw, ch);
    }

    /// <summary>Desfoque gaussiano aproximado por 3 médias em caixa (horizontal e vertical), desvio sigma.</summary>
    static void Desfocar(float[] a, int w, int h, float sigma)
    {
        int rr = Math.Max(1, (int)MathF.Round((MathF.Sqrt(12 * sigma * sigma / 3 + 1) - 1) / 2));
        var tmp = new float[Math.Max(w, h)];
        var lin = new float[Math.Max(w, h)];
        void Passa(int n, Func<int, int> idx)
        {
            for (int i = 0; i < n; i++) lin[i] = a[idx(i)];
            float soma = 0; int k = 2 * rr + 1;
            for (int i = -rr; i <= rr; i++) soma += i >= 0 && i < n ? lin[i] : 0;
            for (int i = 0; i < n; i++)
            {
                tmp[i] = soma / k;
                int sai = i - rr, entra = i + rr + 1;
                if (sai >= 0) soma -= lin[sai];
                if (entra < n) soma += lin[entra];
            }
            for (int i = 0; i < n; i++) a[idx(i)] = tmp[i];
        }
        for (int vez = 0; vez < 3; vez++)
        {
            for (int y = 0; y < h; y++) { int yy = y; Passa(w, x => yy * w + x); }
            for (int x = 0; x < w; x++) { int xx = x; Passa(h, y => y * w + xx); }
        }
    }

    // ---------------------------------------------------------------- partes do desenho
    ID2D1Bitmap? camFiltroBmp; ID2D1DeviceContext? camDc; ID2D1Effect? camFiltroFx; SizeI camFiltroTam;

    unsafe void DesenharFiltro(ID2D1RenderTarget alvo, float W, float H)
    {
        try
        {
            camDc ??= alvo.QueryInterfaceOrNull<ID2D1DeviceContext>();
            if (camDc == null) return;
            var tam = new SizeI((int)W, (int)H);
            if (camFiltroBmp == null || camFiltroTam.Width != tam.Width || camFiltroTam.Height != tam.Height)
            {
                camFiltroBmp?.Dispose();
                camFiltroBmp = alvo.CreateBitmap(tam, new BitmapProperties(new D2DPixelFormat(Format.B8G8R8A8_UNorm, D2DAlpha.Ignore)));
                camFiltroTam = tam;
                camFiltroFx?.Dispose(); camFiltroFx = null;
            }
            camFiltroBmp.CopyFromRenderTarget(alvo);
            camFiltroFx ??= new ID2D1Effect(camDc.CreateEffect(EffectGuids.ColorMatrix));
            camFiltroFx.SetInput(0, camFiltroBmp, true);
            var m = MatrizFiltro();
            // D2D (Matrix5x4, vetor linha): saída = [r g b a 1] x M; M[i][j] = entrada i -> saída j
            var mm = stackalloc float[20];
            for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) mm[i * 4 + j] = m[j, i];
            for (int j = 0; j < 4; j++) mm[16 + j] = m[j, 4];
            camFiltroFx.SetValue((uint)ColorMatrixProperties.ColorMatrix, PropertyType.Matrix5x4, mm, 80);
            int um = 1;
            camFiltroFx.SetValue((uint)ColorMatrixProperties.ClampOutput, PropertyType.Bool, &um, 4);
            using (var saida = camFiltroFx.Output) camDc.DrawImage(saida, null, null, InterpolationMode.NearestNeighbor, CompositeMode.SourceCopy);
        }
        catch (Exception ex) { Base.Log("webcam: filtro: " + ex.Message); camFiltro = 0; }
    }

    void DesenharAnalise(ID2D1RenderTarget a, ID2D1SolidColorBrush p, float W, float H)
    {
        if (!(camZebra || camPeaking)) return;
        var buf = camAnSobre;
        if (buf == null) return;
        int gen = camAnGen, w = camAnW, h = camAnH;
        if (buf.Length != w * h * 4) return;
        if (gen != camAnGenDesenhada || camAnBmp == null)
        {
            var tamOk = camAnBmp != null && (int)camAnBmp.PixelSize.Width == w && (int)camAnBmp.PixelSize.Height == h;
            if (!tamOk) { camAnBmp?.Dispose(); camAnBmp = null; }
            unsafe
            {
                fixed (byte* b = buf)
                {
                    if (camAnBmp == null) camAnBmp = a.CreateBitmap(new SizeI(w, h), (IntPtr)b, (uint)(w * 4), new BitmapProperties(new D2DPixelFormat(Format.B8G8R8A8_UNorm, D2DAlpha.Premultiplied)));
                    else camAnBmp.CopyFromMemory((IntPtr)b, (uint)(w * 4));
                }
            }
            camAnGenDesenhada = gen;
        }
        if (camEspelho) a.Transform = Matrix3x2.CreateScale(-1, 1, new Vector2(W / 2, 0));
        a.DrawBitmap(camAnBmp, new RectD(0, 0, W, H), 1, BitmapInterpolationMode.Linear, null);
        a.Transform = Matrix3x2.Identity;
    }

    void DesenharGrade(ID2D1RenderTarget a, ID2D1SolidColorBrush p, float W, float H)
    {
        if (camGrade == 0) return;
        float e = camEsc;
        void Linha(float x, float y, float w, float h)
        {
            p.Color = new Color4(0, 0, 0, .25f); a.FillRectangle(new RectangleF(x + 1 * e, y + 1 * e, w, h), p);
            p.Color = new Color4(1, 1, 1, .38f); a.FillRectangle(new RectangleF(x, y, w, h), p);
        }
        if (camGrade == 3) { Linha(W / 2, H / 2 - 14 * e, 1 * e, 28 * e); Linha(W / 2 - 14 * e, H / 2, 28 * e, 1 * e); return; }
        int n = camGrade == 2 ? 4 : 3;
        for (int k = 1; k < n; k++) { Linha(W * k / n, 0, 1 * e, H); Linha(0, H * k / n, W, 1 * e); }
    }

    void DesenharFaixas(ID2D1RenderTarget a, ID2D1SolidColorBrush p, float W, float H)
    {
        if (camFaixa < .002f || camProp == 0 && camFaixa < .002f) return;
        float ra = RazaoProp(!CamRetrato), w = W, h = W / ra;
        if (h > H) { h = H; w = H * ra; }
        float dx = (W - w) / 2 * camFaixa, dy = (H - h) / 2 * camFaixa;
        p.Color = new Color4(0, 0, 0, .72f);
        if (dx > .5f) { a.FillRectangle(new RectangleF(0, 0, dx, H), p); a.FillRectangle(new RectangleF(W - dx, 0, dx, H), p); }
        if (dy > .5f) { a.FillRectangle(new RectangleF(0, 0, W, dy), p); a.FillRectangle(new RectangleF(0, H - dy, W, dy), p); }
    }

    /// <summary>Anel de foco (76 px, 2,4 s) e quadrado amarelo da trava com "AE/AF travado".</summary>
    void DesenharFoco(ID2D1RenderTarget a, ID2D1SolidColorBrush p, long agora)
    {
        float e = camEsc;
        if (camTrava && !camTravaPt.IsEmpty)
        {
            float t = (agora - camTravaDesde) / 380f, s = 1.4f - .4f * Mola(t), o = Math.Clamp(t * 2, 0, 1), lado = 76 * e * s;
            var r = new RectangleF(camTravaPt.X - lado / 2, camTravaPt.Y - lado / 2, lado, lado);
            p.Color = new Color4(0, 0, 0, .25f * o);
            a.DrawRoundedRectangle(new RoundedRectangle(RectangleF.Inflate(r, .5f * e, .5f * e), 10 * e, 10 * e), p, 1 * e);
            p.Color = Mul(Amarelo, o);
            a.DrawRoundedRectangle(new RoundedRectangle(RectangleF.Inflate(r, -1 * e, -1 * e), 10 * e, 10 * e), p, 2 * e);
            const string rot = "AE/AF travado";
            var m = Medir(rot, 12 * e, "semi");
            var pr = new RectangleF(camTravaPt.X - (m.W + 16 * e) / 2, camTravaPt.Y - 38 * e - 30 * e, m.W + 16 * e, 20 * e);
            Fundo(a, p, pr, 10 * e, Amarelo, o);
            Txt(a, rot, 12 * e, "semi", Preto, pr.X + 8 * e, pr.Y + pr.Height / 2, o);
            return;
        }
        if (camFocoDesde <= 0) return;
        float ms = agora - camFocoDesde, tt = ms / 2400f;
        if (camSolArrasta) tt = .5f;
        if (tt >= 1) { camFocoDesde = 0; return; }
        float op = tt < .12f ? tt / .12f : tt < .8f ? 1 : 1 - (tt - .8f) / .2f;
        float sc = tt < .12f ? 1.5f - .5f * Entra(tt / .12f) : 1f, raio = 37 * e * sc;
        var c = new Vector2(camFocoPt.X, camFocoPt.Y);
        p.Color = new Color4(0, 0, 0, .25f * op);
        a.DrawEllipse(new Ellipse(c, raio + 1.5f * e, raio + 1.5f * e), p, 1 * e);
        p.Color = new Color4(1, 1, 1, op);
        a.DrawEllipse(new Ellipse(c, raio, raio), p, 2 * e);
    }

    /// <summary>Sol do brilho: linha vertical de 120 px ao lado do foco; o sol sobe e desce com o EV (24 px por EV).</summary>
    void DesenharSol(ID2D1RenderTarget a, ID2D1SolidColorBrush p, Leiaute L)
    {
        if (camSolOp < .01f) return;
        float e = camEsc, o = camSolOp;
        var r = new RectangleF(camFocoPt.X + 52 * e, camFocoPt.Y - 60 * e, 30 * e, 120 * e);
        p.Color = new Color4(1, 1, 1, .55f * o);
        a.FillRoundedRectangle(new RoundedRectangle(new RectangleF(r.X + 14 * e, r.Y, 2 * e, r.Height), 1 * e, 1 * e), p);
        float ev = CamEv / 3f, cy = r.Y + (49 - ev * 24) * e + 11 * e, cx = r.X + 15 * e;
        p.Color = new Color4(0, 0, 0, .35f * o);
        a.FillEllipse(new Ellipse(new Vector2(cx, cy), 12 * e, 12 * e), p);
        Icone(a, "", 20 * e, Amarelo, cx, cy, o);
    }

    /// <summary>Contagem do timer: número grande no meio (entra grande, fica, sai pequeno; 1 s cada).</summary>
    void DesenharConta(ID2D1RenderTarget a, ID2D1SolidColorBrush p, float W, float H, long agora)
    {
        if (camContaFim <= 0) return;
        long falta = camContaFim - agora;
        if (falta <= 0) return;
        int n = (int)Math.Ceiling(falta / 1000.0);
        float t = 1 - (falta % 1000 == 0 ? 1000 : falta % 1000) / 1000f;
        float o = t < .2f ? t / .2f : t < .8f ? 1 : 1 - (t - .8f) / .2f;
        float s = t < .2f ? 1.6f - .6f * Entra(t / .2f) : t < .8f ? 1 : 1 - .2f * (t - .8f) / .2f;
        float e = camEsc, px = 120 * e;
        string txt = n.ToString(CultureInfo.InvariantCulture);
        var m = Medir(txt, px, "leve");
        var c = new Vector2(W / 2, H / 2);
        a.Transform = Matrix3x2.CreateScale(s, c);
        Txt(a, txt, px, "leve", new Color4(0, 0, 0, .35f), c.X - m.W / 2 + 2 * e, c.Y + 4 * e, o);
        Txt(a, txt, px, "leve", Branco, c.X - m.W / 2, c.Y, o);
        a.Transform = Matrix3x2.Identity;
    }

    void DesenharTopo(ID2D1RenderTarget a, ID2D1SolidColorBrush p, Leiaute L, float op, float dt, long agora)
    {
        float e = camEsc;
        // Seguir rosto (pílula): ligado = azul; escolhendo = borda azul pulsando
        {
            var r = L.R[(int)Cc.Seguir]; float h = Realce(Cc.Seguir, dt), s = 1 - .06f * Aperto(Cc.Seguir, dt);
            var cc = new Vector2(r.X + r.Width / 2, r.Y + r.Height / 2);
            r = new RectangleF(cc.X - r.Width / 2 * s, cc.Y - r.Height / 2 * s, r.Width * s, r.Height * s);
            Color4 cor = Branco;
            Vidro(a, p, r, r.Height / 2, op);
            if (Seguindo) { Fundo(a, p, r, r.Height / 2, CorAc, op); cor = SobreAc; }
            else if (camEscolher)
            {
                float pul = (1 - MathF.Cos(MathF.PI * 2 * (agora % 1600) / 1600f)) / 2;
                p.Color = Mul(Mix(CorAc, new Color4(96 / 255f, 205 / 255f, 1, .25f), pul), op);
                a.DrawRoundedRectangle(new RoundedRectangle(RectangleF.Inflate(r, -.5f * e, -.5f * e), r.Height / 2, r.Height / 2), p, 1 * e);
                cor = CorAcTexto;
                gpu?.PedirQuadro();
            }
            else if (h > .01f) Fundo(a, p, r, r.Height / 2, new Color4(60 / 255f, 60 / 255f, 60 / 255f, .75f * h), op);
            float cy = r.Y + r.Height / 2;
            if (CamRetrato) Icone(a, "", 18 * e, cor, r.X + r.Width / 2, cy, op);
            else { Icone(a, "", 18 * e, cor, r.X + 12 * e + 9 * e, cy, op); Txt(a, TextoSeguir(), 14 * e, "texto", cor, r.X + 12 * e + 18 * e + 9 * e, cy, op); }
        }
        // ícones amarelos do que está ligado (entram crescendo com mola, 250 ms)
        var vistos = new HashSet<string>();
        for (int i = 0; i < camAtivos.Length && i < 6; i++)
        {
            var (k, ico, _, _) = camAtivos[i];
            vistos.Add(k);
            if (!camAtivoDesde.TryGetValue(k, out long desde)) camAtivoDesde[k] = desde = agora;
            float ent = Mola((agora - desde) / 250f), o = op * Math.Clamp((agora - desde) / 120f, 0, 1);
            var r0 = L.R[(int)Cc.Ativo0 + i];
            var cc = new Vector2(r0.X + r0.Width / 2, r0.Y + r0.Height / 2);
            float h = Realce(Cc.Ativo0 + i, dt), s = (.4f + .6f * ent) * (1 - .12f * Aperto(Cc.Ativo0 + i, dt));
            if (h > .01f) { p.Color = new Color4(0, 0, 0, .35f * h * o); a.FillEllipse(new Ellipse(cc, 15 * e * s, 15 * e * s), p); }
            Icone(a, ico, 15 * e * s, new Color4(0, 0, 0, .6f), cc.X, cc.Y + 1 * e, o);
            Icone(a, ico, 15 * e * s, Amarelo, cc.X, cc.Y, o);
        }
        foreach (var k in camAtivoDesde.Keys.Where(k => !vistos.Contains(k)).ToList()) camAtivoDesde.Remove(k);
        Redondo(a, p, Cc.Fechar, "", op, dt);
    }

    void DesenharHisto(ID2D1RenderTarget a, ID2D1Factory f, ID2D1SolidColorBrush p, Leiaute L, float op)
    {
        if (camHistoOp < .01f) return;
        float e = camEsc, o = op * camHistoOp;
        var r = L.R[(int)Cc.Histo];
        r.Offset(0, -8 * e * (1 - camHistoOp));
        Vidro(a, p, r, 12 * e, o);
        var hs = camAnHist;
        if (hs == null) return;
        var area = RectangleF.Inflate(r, -8 * e, -8 * e);
        bool grande = camHistoG > .5f;
        int[] linhas = grande ? [3, 0, 1, 2] : [3];
        Color4[] cores = [new(1, 80 / 255f, 80 / 255f, .75f), new(90 / 255f, 230 / 255f, 110 / 255f, .75f), new(90 / 255f, 150 / 255f, 1, .8f), new(1, 1, 1, .85f)];
        float alt = grande ? area.Height / 4 : area.Height;
        for (int n = 0; n < linhas.Length; n++)
        {
            var h = hs[linhas[n]]; int mx = Math.Max(1, h.Max());
            float y0 = area.Y + (grande ? alt * (n + 1) : area.Height);
            using var g = f.CreatePathGeometry();
            using (var s = g.Open())
            {
                s.BeginFigure(new Vector2(area.X, y0), FigureBegin.Filled);
                for (int b = 0; b < 64; b++) s.AddLine(new Vector2(area.X + b / 63f * area.Width, y0 - MathF.Sqrt(h[b] / (float)mx) * (alt - 4 * e)));
                s.AddLine(new Vector2(area.Right, y0));
                s.EndFigure(FigureEnd.Closed);
                s.Close();
            }
            p.Color = Mul(cores[linhas[n]], o);
            a.FillGeometry(g, p);
        }
    }

    void DesenharColuna(ID2D1RenderTarget a, ID2D1SolidColorBrush p, Leiaute L, float op, float dt, long agora)
    {
        float e = camEsc;
        bool grava = camGravador != null;
        // trocar câmera: o ícone gira 180° (400 ms)
        {
            float t = Entra((agora - camTrocaDesde) / 400f);
            float g = camTrocaDesde == 0 ? camGiroCam : (camGiroCam >= 90 ? 180 * t : 180 + 180 * t) % 360;
            Redondo(a, p, Cc.Cam, "", op, dt, false, g);
        }
        // botões do Pro ao lado do disparo (histograma e trava): surgem com mola
        if (camProOp > .01f)
        {
            float s = .6f + .4f * Mola(camProOp), o = op * camProOp;
            Redondo(a, p, Cc.P1, "", o, dt, camHisto, 0, s, 16);
            Redondo(a, p, Cc.P2, "", o, dt, camTrava, 0, s, 16);
        }
        // disparador: anel branco de 4 px; miolo 56 branco (vermelho no Vídeo) que vira quadrado de 26 gravando
        {
            var r = L.R[(int)Cc.Disp];
            var c = new Vector2(r.X + r.Width / 2, r.Y + r.Height / 2);
            camMiolo = Ir(camMiolo, grava ? 1 : 0, dt, .06f);
            camVermelho = Ir(camVermelho, camModoVideo || grava ? 1 : 0, dt, .06f);
            float s = 1 - .1f * Aperto(Cc.Disp, dt);
            for (int i = 1; i <= 3; i++)
            {   // sombra 0 2px 10px rgba(0,0,0,.35)
                p.Color = new Color4(0, 0, 0, .06f * op);
                a.FillEllipse(new Ellipse(new Vector2(c.X, c.Y + 2 * e), (36 + i * 2.5f) * e * s, (36 + i * 2.5f) * e * s), p);
            }
            p.Color = new Color4(1, 1, 1, op);
            a.DrawEllipse(new Ellipse(c, 34 * e * s, 34 * e * s), p, 4 * e * s);
            float tique = camDisparoDesde > 0 && agora - camDisparoDesde < 120 ? .82f : 1f;
            float lado = (56 - 30 * camMiolo) * e * s * tique, raio = (28 - 21 * camMiolo) * e * s * tique;
            p.Color = Mul(Mix(Branco, Vermelho, camVermelho), op);
            a.FillRoundedRectangle(new RoundedRectangle(new RectangleF(c.X - lado / 2, c.Y - lado / 2, lado, lado), raio, raio), p);
        }
        // última captura: quadrado de 46 (cantos 12) com borda branca; "chega" com mola (350 ms); vídeo = selo de play
        {
            var r = L.R[(int)Cc.Ultima];
            var c = new Vector2(r.X + r.Width / 2, r.Y + r.Height / 2);
            var mini = camUltimaMini;
            float pula = 1;
            if (mini != null && camUltimaDesde > 0)
            {
                float t = (agora - camUltimaDesde) / 350f;
                if (t >= 0 && t < 1) pula = .7f + .3f * Mola(t);
            }
            float s = pula * (1 - .1f * Aperto(Cc.Ultima, dt)), lado = 46 * e * s, raio = 12 * e * s;
            var q = new RectangleF(c.X - lado / 2, c.Y - lado / 2, lado, lado);
            Fundo(a, p, q, raio, new Color4(.2f, .2f, .2f, 1), op);
            if (mini != null)
            {
                if (!ReferenceEquals(mini, camUltimaMiniDesenhada))
                {
                    camMiniD2d?.Dispose(); camMiniD2d = null;
                    var bd = mini.LockBits(new Rectangle(0, 0, mini.Width, mini.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                    try { camMiniD2d = a.CreateBitmap(new SizeI(mini.Width, mini.Height), bd.Scan0, (uint)bd.Stride, new BitmapProperties(new D2DPixelFormat(Format.B8G8R8A8_UNorm, D2DAlpha.Premultiplied))); }
                    finally { mini.UnlockBits(bd); }
                    camUltimaMiniDesenhada?.Dispose();
                    camUltimaMiniDesenhada = mini;
                }
                if (camMiniD2d != null)
                {
                    using var bb = a.CreateBitmapBrush(camMiniD2d, new BitmapBrushProperties { ExtendModeX = ExtendMode.Clamp, ExtendModeY = ExtendMode.Clamp, InterpolationMode = BitmapInterpolationMode.Linear });
                    float k = lado / camMiniD2d.PixelSize.Width;
                    bb.Transform = Matrix3x2.CreateScale(k) * Matrix3x2.CreateTranslation(q.X, q.Y);
                    bb.Opacity = op;
                    a.FillRoundedRectangle(new RoundedRectangle(q, raio, raio), bb);
                }
            }
            p.Color = new Color4(1, 1, 1, .85f * op);
            a.DrawRoundedRectangle(new RoundedRectangle(RectangleF.Inflate(q, -1 * e * s, -1 * e * s), raio - 1 * e, raio - 1 * e), p, 2 * e * s);
            if (mini != null && camUltimaVideo)
            {
                var bc = new Vector2(q.Right - 9 * e * s, q.Bottom - 9 * e * s);
                p.Color = new Color4(0, 0, 0, .6f * op);
                a.FillEllipse(new Ellipse(bc, 7 * e * s, 7 * e * s), p);
                Icone(a, "", 9 * e * s, Branco, bc.X, bc.Y, op);
            }
        }
    }
    float camVermelho;

    void DesenharModos(ID2D1RenderTarget a, ID2D1SolidColorBrush p, Leiaute L, float op, float dt)
    {
        float e = camEsc, om = op * (camGravador != null ? .35f : 1f);
        int sel = ModoIdx;
        for (int i = 0; i < 3; i++)
        {
            var c = Cc.MPro + i; var r = L.R[(int)c];
            float h = camGravador != null ? 0 : Realce(c, dt), s = 1 - .1f * Aperto(c, dt);
            bool on = i == sel;
            float px = (on ? 14 : 13) * e;
            string fonte = on ? "semi" : "texto";
            var m = Medir(NomesModo[i], px, fonte);
            float x = r.Right - 4 * e - m.W, cy = r.Y + r.Height / 2;
            if (CamRetrato) x = r.X + (r.Width - m.W) / 2;
            var cor = on ? Amarelo : Mix(T2, Branco, h);
            if (s < .999f) a.Transform = Matrix3x2.CreateScale(s, new Vector2(x + m.W / 2, cy)) * a.Transform;
            Txt(a, NomesModo[i], px, fonte, new Color4(0, 0, 0, .6f), x, cy + 1 * e, om);
            Txt(a, NomesModo[i], px, fonte, cor, x, cy, om);
            if (s < .999f) a.Transform = Matrix3x2.CreateScale(1 / s, new Vector2(x + m.W / 2, cy)) * a.Transform;
        }
    }

    void DesenharZoom(ID2D1RenderTarget a, ID2D1SolidColorBrush p, Leiaute L, float op, float dt)
    {
        float e = camEsc;
        Vidro(a, p, L.Lentes, Math.Min(L.Lentes.Width, L.Lentes.Height) / 2, op);
        int n = Seguindo ? 1 : Lentes().Length, daVez = Seguindo ? 0 : LenteDaVez();
        for (int k = 0; k < n; k++)
        {
            var c0 = Cc.Lente0 + k;
            var r = L.R[(int)c0]; float h = Realce(c0, dt);
            bool on = k == daVez;
            camLenteOn[k] = Ir(camLenteOn[k], on ? 1 : 0, dt, .06f);
            float q = camLenteOn[k], s = (1 + .12f * Mola(q)) * (1 - .1f * Aperto(c0, dt)), rad = 19 * e * s;
            var c = new Vector2(r.X + r.Width / 2, r.Y + r.Height / 2);
            var fundo = Mix(Mix(new Color4(0, 0, 0, .25f), new Color4(1, 1, 1, .14f), on ? 0 : h), new Color4(0, 0, 0, .55f), q);
            p.Color = Mul(fundo, op);
            a.FillEllipse(new Ellipse(c, rad, rad), p);
            string t = TextoLente(k);
            float px = (on ? 13 : 12) * e;
            var m = Medir(t, px, "semi");
            Txt(a, t, px, "semi", Mix(Branco, Amarelo, q), c.X - m.W / 2, c.Y, op);
        }
    }

    void DesenharPro(ID2D1RenderTarget a, ID2D1SolidColorBrush p, Leiaute L, float op, float dt, long agora)
    {
        if (camProOp < .01f) return;
        float e = camEsc, o = op * camProOp;
        var fs = FichasPro();
        // dial (Auto + régua): abre crescendo para cima das fichas
        if (camDialOp > .01f && camDialK >= 0)
        {
            var d = L.Dial;
            Vidro(a, p, d, Math.Min(18 * e, d.Height / 2), o * camDialOp);
            a.PushAxisAlignedClip(new RectD(d.X, d.Y, d.Width, d.Height), AntialiasMode.PerPrimitive);
            float od = o * camDialOp;
            if (camDialK != 2)
            {
                var r = L.R[(int)Cc.DAuto]; float h = Realce(Cc.DAuto, dt), s = 1 - .08f * Aperto(Cc.DAuto, dt);
                var cc = new Vector2(r.X + r.Width / 2, r.Y + r.Height / 2);
                r = new RectangleF(cc.X - r.Width / 2 * s, cc.Y - r.Height / 2 * s, r.Width * s, r.Height * s);
                bool auto = DialNoAuto;
                if (auto) Fundo(a, p, r, r.Height / 2, Amarelo, od);
                else
                {
                    Fundo(a, p, r, r.Height / 2, new Color4(1, 1, 1, .07f + .05f * h), od);
                    p.Color = new Color4(1, 1, 1, .10f * od);
                    a.DrawRoundedRectangle(new RoundedRectangle(RectangleF.Inflate(r, -.5f * e, -.5f * e), r.Height / 2, r.Height / 2), p, 1 * e);
                }
                var m = Medir("Auto", 12 * e, "semi");
                Txt(a, "Auto", 12 * e, "semi", auto ? Preto : Branco, cc.X - m.W / 2, cc.Y, od);
            }
            DesenharReguaPro(a, p, L.R[(int)Cc.DRegua], od, agora);
            a.PopAxisAlignedClip();
        }
        // fichas
        Vidro(a, p, L.Fichas, L.Fichas.Height / 2, o);
        for (int i = 0; i < fs.Length; i++)
        {
            var c = Cc.Ficha0 + i; var r = L.R[(int)c];
            float h = fs[i].Ok ? Realce(c, dt) : 0, s = 1 - .08f * Aperto(c, dt);
            var cc = new Vector2(r.X + r.Width / 2, r.Y + r.Height / 2);
            r = new RectangleF(cc.X - r.Width / 2 * s, cc.Y - r.Height / 2 * s, r.Width * s, r.Height * s);
            float oi = o * (fs[i].Ok ? 1 : .35f);
            if (camDialK == i) Fundo(a, p, r, r.Height / 2, new Color4(1, 1, 1, .16f), oi);
            else if (h > .01f) Fundo(a, p, r, r.Height / 2, new Color4(1, 1, 1, .08f * h), oi);
            var m1 = Medir(fs[i].Nome, 10 * e * s, "texto");
            Txt(a, fs[i].Nome, 10 * e * s, "texto", T3, cc.X - m1.W / 2, cc.Y - 8 * e * s, oi);
            var m2 = Medir(fs[i].Valor, 13 * e * s, "semi");
            Txt(a, fs[i].Valor, 13 * e * s, "semi", fs[i].Man ? Amarelo : Branco, cc.X - m2.W / 2, cc.Y + 7 * e * s, oi);
        }
    }

    /// <summary>Régua do Samsung: riscos de 12 px, rótulo a cada ~1/7, marcador amarelo no meio, valor em cima; pontas somem.</summary>
    void DesenharReguaPro(ID2D1RenderTarget a, ID2D1SolidColorBrush p, RectangleF box, float o, long agora)
    {
        if (box.Width < 10) return;
        float e = camEsc, P = 12 * e;
        var vals = DialValores();
        if (vals.Length == 0) return;
        int passoRot = Math.Max(1, (int)Math.Round(vals.Length / 7f));
        using var mst = a.CreateGradientStopCollection(new[] { new GradientStop { Position = 0, Color = new Color4(0, 0, 0, 0) }, new GradientStop { Position = .18f, Color = new Color4(0, 0, 0, 1) }, new GradientStop { Position = .82f, Color = new Color4(0, 0, 0, 1) }, new GradientStop { Position = 1, Color = new Color4(0, 0, 0, 0) } });
        using var masc = a.CreateLinearGradientBrush(new LinearGradientBrushProperties { StartPoint = new Vector2(box.X, 0), EndPoint = new Vector2(box.Right, 0) }, mst);
        using var cam = a.CreateLayer(null);
        a.PushLayer(new LayerParameters { ContentBounds = new RectD(box.X, box.Y, box.Width, box.Height), OpacityBrush = masc, Opacity = 1, MaskTransform = Matrix3x2.Identity, MaskAntialiasMode = AntialiasMode.PerPrimitive }, cam);
        float meio = box.X + box.Width / 2, y0 = box.Y + 24 * e;
        int i0 = Math.Max(0, (int)Math.Floor(camDialMostra - box.Width / 2 / P) - 1), i1 = Math.Min(vals.Length - 1, (int)Math.Ceiling(camDialMostra + box.Width / 2 / P) + 1);
        for (int i = i0; i <= i1; i++)
        {
            float x = meio + (i - camDialMostra) * P;
            bool maior = i % passoRot == 0;
            p.Color = new Color4(1, 1, 1, (maior ? .85f : .45f) * o);
            a.FillRoundedRectangle(new RoundedRectangle(new RectangleF(x - 1 * e, y0 + (maior ? 1 : 4) * e, 2 * e, (maior ? 14 : 8) * e), 1 * e, 1 * e), p);
            if (maior)
            {
                string t = DialRotulo(vals[i]);
                if (t.Length > 0) { var m = Medir(t, 10 * e, "texto"); Txt(a, t, 10 * e, "texto", T3, x - m.W / 2, y0 + 16 * e + 6 * e, o); }
            }
        }
        // valor em cima (pula 15% quando muda)
        string v = DialTexto(vals[Math.Clamp(camDialIdx, 0, vals.Length - 1)]);
        float pula = agora - camDialPula < 150 ? 1 + .15f * MathF.Sin((agora - camDialPula) / 150f * MathF.PI) : 1;
        var mv = Medir(v, 14 * e, "semi");
        var cv = new Vector2(meio, box.Y + 9 * e);
        if (pula > 1.001f) a.Transform = Matrix3x2.CreateScale(pula, cv) * a.Transform;
        Txt(a, v, 14 * e, "semi", Amarelo, meio - mv.W / 2, cv.Y, o);
        if (pula > 1.001f) a.Transform = Matrix3x2.CreateScale(1 / pula, cv) * a.Transform;
        a.PopLayer();
        // marcador
        p.Color = new Color4(0, 0, 0, .3f * o);
        a.FillRoundedRectangle(new RoundedRectangle(new RectangleF(meio - 2.5f * e, box.Y + 20 * e, 5 * e, 22 * e), 2 * e, 2 * e), p);
        p.Color = Mul(Amarelo, o);
        a.FillRoundedRectangle(new RoundedRectangle(new RectangleF(meio - 1.5f * e, box.Y + 21 * e, 3 * e, 20 * e), 2 * e, 2 * e), p);
    }
}

sealed partial class JanelaApp
{
    /// <summary>Teste: a foto de fundo vira NV12 (BT.709 limitada, como o celular manda) e passa pela análise de verdade.</summary>
    static unsafe void AnalisarTeste(JanelaApp j, Bitmap b)
    {
        int w = b.Width & ~1, h = b.Height & ~1, pitch = w;
        var nv = new byte[pitch * h * 3 / 2];
        var bd = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < h; y++)
            {
                byte* l = (byte*)bd.Scan0 + (long)bd.Stride * y;
                for (int x = 0; x < w; x++)
                {
                    float B = l[x * 4], G = l[x * 4 + 1], R = l[x * 4 + 2];
                    float Y = .2126f * R + .7152f * G + .0722f * B;
                    nv[y * pitch + x] = (byte)Math.Clamp(16 + Y * 219 / 255, 0, 255);
                    if ((x & 1) == 0 && (y & 1) == 0)
                    {
                        float U = (B - Y) / 1.8556f, V = (R - Y) / 1.5748f;
                        int o = pitch * h + (y / 2) * pitch + x;
                        nv[o] = (byte)Math.Clamp(128 + U * 224 / 255, 0, 255); nv[o + 1] = (byte)Math.Clamp(128 + V * 224 / 255, 0, 255);
                    }
                }
            }
        }
        finally { b.UnlockBits(bd); }
        fixed (byte* p = nv) { j.camAnUlt = 0; j.Analisar(p, pitch, h, w, h); }
    }
}
