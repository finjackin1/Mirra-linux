package com.finjackin.mirra.motor;

import android.graphics.Bitmap;
import android.graphics.PointF;
import android.graphics.Rect;
import android.graphics.SurfaceTexture;
import android.hardware.Sensor;
import android.hardware.SensorEvent;
import android.hardware.SensorEventListener;
import android.hardware.SensorManager;
import android.hardware.camera2.CameraCaptureSession;
import android.hardware.camera2.CameraCharacteristics;
import android.hardware.camera2.CameraDevice;
import android.hardware.camera2.CameraManager;
import android.hardware.camera2.CaptureRequest;
import android.hardware.camera2.CaptureResult;
import android.hardware.camera2.TotalCaptureResult;
import android.hardware.camera2.params.MeteringRectangle;
import android.hardware.camera2.params.StreamConfigurationMap;
import android.opengl.EGL14;
import android.opengl.EGLConfig;
import android.opengl.EGLContext;
import android.opengl.EGLDisplay;
import android.opengl.EGLExt;
import android.opengl.EGLSurface;
import android.opengl.GLES11Ext;
import android.opengl.GLES20;
import android.os.Build;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.SystemClock;
import android.util.Range;
import android.util.Rational;
import android.util.Size;
import android.util.SizeF;
import android.view.Surface;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.FloatBuffer;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;

/**
 * Webcam com enquadramento automático (pedido dele 20/12/2026).
 * Câmera aberta pelo motor (uid do shell, igual ao scrcpy CameraCapture: CameraManager com contexto do shell, Android 12+)
 * na maior resolução 4:3 que ainda dá 30 quadros/s, numa SurfaceTexture. O OpenGL recorta e gira (4 amostras por pixel
 * para reduzir sem serrilhar) direto na superfície do codificador (1920x1080). Como o recorte é feito aqui e não no
 * processador da câmera (SCALER_CROP_REGION), a detecção de rostos continua vendo a imagem inteira.
 * Horizonte travado (pedido 20/12, "como o horizon lock da Samsung"): o sensor de gravidade dá o giro do celular em
 * qualquer ângulo; a imagem sai sempre em pé (16:9) e o recorte é encolhido para não mostrar cantos pretos.
 * Câmera da frente espelhada (ele vai para a direita, a imagem vai para a direita), em qualquer posição do celular.
 * Rostos: SEMPRE YuNet (Yunet.java; reserva android.media.FaceDetector) na própria imagem exibida, cópia
 * pequena lida da GPU. Rastreio próprio (ids por proximidade), filtro 1€ + mola curta (como os filtros de
 * enquadramento automático: OBS StreamFX Auto Framing, Roboflow).
 * Coordenadas "em pé": imagem já girada (e espelhada), normalizada 0..1 no quadro de giro de 90° mais próximo (wu x hu).
 */
final class Webcam implements SurfaceTexture.OnFrameAvailableListener, SensorEventListener {
    private final MotorMain.Sessao s;
    private Surface saida;
    private volatile int outW, outH;
    private final int fps;
    private EGLConfig eglCfg;

    // Opções (comandos CAM do PC)
    private volatile int zoom = 50;          // 0 = aberto (rosto pequeno) .. 100 = rosto bem fechado
    private volatile boolean auto = true;    // segue o rosto; desligado = imagem inteira
    private volatile boolean tudo;           // escolhendo rosto: mostra a imagem inteira por enquanto
    private volatile boolean limite = true;  // não amplia além do que a câmera tem de nitidez
    private volatile int alvoPedido = -1;    // id escolhido no PC; -1 = automático (o maior)
    private volatile int giroExtra;          // 0..3 (x90° horário), correção manual
    private volatile int espelhoModo = -1;   // -1 = automático (frontal espelha), 0 = não, 1 = sim
    private volatile boolean traseira;
    // Posição do rosto seguido no quadro (-1..1: esquerda/direita, cima/baixo; 0 = meio, um pouco acima) e modo livre
    // (sem seguir): centro e zoom escolhidos no PC (roda do mouse no ponteiro, arrastar move)
    private volatile float posX, posY;
    private volatile float livreX = .5f, livreY = .5f;
    // Arrasto no PC: o recorte vai direto para onde a mão levou (sem mola) até 400 ms depois do último
    // comando. SEGURA = seguindo rosto (centro em pé, o rosto é ignorado enquanto arrasta); LIVRE também pula.
    private volatile float seguraX, seguraY;
    private volatile long seguraAte, saltoAte;
    private volatile int zoomLivre;          // 0 = imagem inteira .. 100 = 4x
    private volatile boolean livreDoRecorte; // AUTO 0: o livre nasce do recorte atual
    private volatile float zoomX;            // zoom do recorte no livre (1..30); 0 = usa zoomLivre

    // Controles da câmera (proposta C, 20/12): lente (CONTROL_ZOOM_RATIO), lanterna/luz da tela, exposição, foco
    private volatile float lenteRazao = 1f;
    private volatile boolean flash;
    private volatile int flashNivel = 60;    // %
    private volatile int evTercos;           // -6..+6 (terços de EV)
    private volatile int focoModo;           // 0 automático, 1 ponto, 2 manual
    private volatile int focoDist = 60;      // 0 perto .. 100 longe
    // Foco no rosto seguido (Linux, 22/12): área dele no sensor (x, y, largura, altura em 0..1); null = sem rosto
    private volatile float[] focoRosto;
    private volatile long tFocoPonto;        // último clique de foco no PC
    private long proxFocoRosto, tFocoVisto, proxLogFoco;
    // Foco direto (24/12): a distância da lente (dioptrias) é proporcional ao tamanho do rosto. Aprende a proporção quando o
    // automático firma; rosto mudou de tamanho = lente vai direto, sem busca, e o automático volta em seguida para conferir.
    private volatile float focoDireto = -1;  // dioptrias mandadas agora; -1 = automático
    private float focoProp, focoTam;         // dioptrias por tamanho; tamanho do último foco certo
    private int focoId = -1;
    private long tFocoDireto, tFocoFirme;
    private volatile int estadoAf = -1;
    private volatile boolean zerarFoco;      // trocou de câmera ou lente: aprende de novo
    private CaptureRequest.Builder pedido;
    private CaptureRequest.Key<Integer> chaveForca; // android.flash.strengthLevel (API 35)
    private int forcaMax, maxAf;
    private boolean temFlash, cenaRosto, focoVeloz; // focoVeloz = tem CONTINUOUS_PICTURE (foca mais rápido que o de vídeo)
    private Range<Float> faixaZoom;
    private Range<Integer> faixaEv;
    private float passoEv = 1f / 3, focoMin, tele;
    // Proposta E (Pro / Expert RAW): ISO e tempo manuais, branco, travas, anticintilação, estabilização ótica, ruído
    private volatile int isoManual;          // 0 = automático
    private volatile long tempoManualUs;     // 0 = automático (microssegundos)
    private volatile int awbModo;            // 0 auto, 1 luz do dia, 2 nublado, 3 lâmpada, 4 fluorescente, 5 manual (Kelvin)
    private volatile int kelvin = 5200, matiz; // matiz -10 (verde) .. +10 (magenta)
    private volatile boolean aeTrava, estab;
    private volatile int flicker = -1, ruido = -1; // -1 = padrão da câmera; flicker 0 auto 1 50Hz 2 60Hz 3 desl.; ruído 0 auto 1 alta 2 desl.
    private int capac, awbBits, flickerBits, ruidoBits; // bits do que a câmera deixa (pacote 13)
    private Range<Integer> faixaIso;
    private Range<Long> faixaTempo;
    private volatile long ultTempo = 33_000_000L; private volatile int ultIso = 200; // últimos do automático (base do manual)
    private volatile float ultFoco;
    private volatile android.hardware.camera2.params.ColorSpaceTransform ultMatriz;
    static final int CAP_SENSOR = 1, CAP_POS = 2, CAP_AE_TRAVA = 4, CAP_AWB_TRAVA = 8, CAP_OIS = 16;
    private boolean luzTelaAcesa;
    private int luzTelaNivel = -1;

    private HandlerThread fio;
    private Handler h;
    private CameraDevice dev;
    private CameraCaptureSession sessaoCam;
    private String idCam;
    private int sensorOri;
    private boolean frontal;
    private Rect ativo;
    private int srcW, srcH;
    private boolean detectorCamera; // false = FaceDetector (fallback)
    private volatile String erro;

    // OpenGL
    private EGLDisplay eglDpy = EGL14.EGL_NO_DISPLAY;
    private EGLContext eglCtx = EGL14.EGL_NO_CONTEXT;
    private EGLSurface eglSup = EGL14.EGL_NO_SURFACE;
    private int prog, texCam, aPos, aUv, uDx, uDy;
    private SurfaceTexture st;
    // Matriz da SurfaceTexture (getTransformMatrix): na frontal o Android costuma incluir espelho horizontal. Sem ela a
    // imagem fica num espelho e os rostos (coordenadas do sensor) no outro: o enquadramento corria para o lado errado.
    private final float[] stM = new float[16];
    private String stMLog = "";
    private Surface camSup;
    private final FloatBuffer vPos = buf(new float[]{-1, 1, -1, -1, 1, 1, 1, -1});
    private final FloatBuffer vUv = buf(new float[8]);
    private int fbo, texDet, detW, detH;
    private volatile boolean detectando;
    // YuNet: nota mínima 0.6 (o exemplo do OpenCV usa 0.9; rosto de lado dá nota menor). Carregado uma vez por processo.
    private static final float LIMIAR_YUNET = 0.6f;
    private static Yunet yunetCache;
    private static boolean yunetFalhou;
    private long proxLogYunet;

    private static synchronized Yunet yunet() {
        if (yunetCache == null && !yunetFalhou) {
            try { yunetCache = Yunet.doRecurso(); MotorMain.log("webcam: YuNet carregado"); }
            catch (Throwable t) { yunetFalhou = true; MotorMain.log("webcam: YuNet não carregou, usando FaceDetector", t); }
        }
        return yunetCache;
    }

    // Giro: gravidade (sensor) -> ângulo do celular -> giro horário da imagem do sensor (theta)
    private SensorManager sm;
    private volatile float anguloCel = Float.NaN; // giro anti-horário do celular em graus (0 = em pé), suavizado
    private float gx, gy;
    private boolean gIni;
    private volatile long tUltimoSensor;
    private float theta = Float.NaN;
    // Geometria do quadro atual (thread da câmera): seno/cosseno de theta, espelho, quadro em pé wu x hu
    private volatile float cosT = 1, sinT;
    private volatile boolean espelhar;
    private volatile float wu = 1, hu = 1;

    // Enquadramento (em pé, normalizado): centro e altura do recorte
    private float cx = .5f, cy = .5f, ch = 1f;
    private volatile float chMaxUlt = 1f;
    private float tcx = .5f, tcy = .5f, tch = 1f; // alvo em andamento
    private long tUltimoQuadro, proxEnvio, proxGiro, proxLogGiro;
    private int rotTela; // rotação da tela do celular (0..3), só se o sensor não responder

    // Rastreio
    private static final class Rosto { int id; float x, y, w, h; long visto; float vx, vy, e;  // e = tamanho pela distância (olhos e boca; não muda com o ângulo)
        float ve;
    }

    /** Filtro 1€ (Casiez, Roussel e Vogel, CHI 2012): parado corta forte (sem tremer), andando corta pouco (sem atraso).
     *  Velocidade medida em alturas de rosto por segundo, para valer perto ou longe da câmera. */
    private static final float EURO_MIN = 2f, EURO_BETA = 3f, EURO_DCUT = 2.5f;
    private static float euroAlfa(float corte, float dt) { float tau = 1f / (6.2831853f * corte); return 1f / (1f + tau / dt); }
    /** Devolve {valor filtrado, velocidade filtrada}. */
    private static float[] euro(float atual, float novo, float vel, float escala, float min, float dt) {
        float v = (novo - atual) / dt / Math.max(escala, 1e-3f);
        vel += euroAlfa(EURO_DCUT, dt) * (v - vel);
        float corte = min + EURO_BETA * Math.abs(vel);
        return new float[]{atual + euroAlfa(corte, dt) * (novo - atual), vel};
    }
    private final ArrayList<Rosto> rostos = new ArrayList<>();
    private int proxId = 1, seguido = -1;
    private float ultX = .5f, ultY = .5f;
    private long perdidoDesde;

    Webcam(MotorMain.Sessao s, Surface saida, int outW, int outH, int fps, boolean traseira) {
        this.s = s; this.saida = saida; this.outW = outW; this.outH = outH; this.fps = fps; this.traseira = traseira;
    }

    private static FloatBuffer buf(float[] v) {
        FloatBuffer b = ByteBuffer.allocateDirect(v.length * 4).order(ByteOrder.nativeOrder()).asFloatBuffer();
        b.put(v).position(0);
        return b;
    }

    /** Liga OpenGL, sensor e câmera; espera até 6 s a câmera abrir. */
    boolean iniciar() {
        fio = new HandlerThread("Mirra-Camera");
        fio.start();
        h = new Handler(fio.getLooper());
        final CountDownLatch pronto = new CountDownLatch(1);
        final boolean[] ok = {false};
        h.post(new Runnable() {
            @Override public void run() {
                try {
                    iniciarGl();
                    ligarSensor();
                    abrirCamera(pronto, ok);
                } catch (Throwable t) {
                    MotorMain.log("webcam: nao iniciou", t);
                    pronto.countDown();
                }
            }
        });
        try { pronto.await(6, TimeUnit.SECONDS); } catch (InterruptedException ignored) {}
        if (!ok[0]) { MotorMain.log("webcam: camera nao abriu" + (erro != null ? " (" + erro + ")" : "")); parar(); }
        else iniciarVigia();
        return ok[0];
    }

    /** Vigia fora da thread da câmera: sinal de vida a cada 0,5 s (sem ele, quadros parados derrubam a ligação) e,
     *  se 2,5 s sem quadro desenhado, registra o estado e onde a thread da câmera está (diagnóstico). */
    private volatile long tQuadroOk;
    private void iniciarVigia() {
        tQuadroOk = SystemClock.uptimeMillis();
        final HandlerThread meu = fio;
        Thread t = new Thread(new Runnable() {
            @Override public void run() {
                boolean avisou = false;
                while (fio == meu && meu != null) {
                    try { Thread.sleep(500); } catch (InterruptedException e) { return; }
                    s.controle(9, new byte[]{0});
                    long sem = SystemClock.uptimeMillis() - tQuadroOk;
                    if (sem > 2500 && !avisou) {
                        avisou = true;
                        StringBuilder sb = new StringBuilder();
                        for (StackTraceElement el : meu.getStackTrace()) { sb.append("\n    ").append(el); if (sb.length() > 1500) break; }
                        MotorMain.log("webcam: " + sem + " ms sem quadro (zoomX " + zoomX + " zoomLivre " + zoomLivre + " auto " + auto + " tudo " + tudo
                            + " ch " + ch + " iso " + isoManual + " tempo " + tempoManualUs + " awb " + awbModo + " trava " + aeTrava + "); thread da camera em:" + sb);
                    } else if (sem < 1000) avisou = false;
                }
            }
        }, "Mirra-Camera-Vigia");
        t.setDaemon(true);
        t.start();
    }

    void parar() {
        final HandlerThread f = fio;
        if (f == null) return;
        final CountDownLatch fim = new CountDownLatch(1);
        h.post(new Runnable() {
            @Override public void run() {
                try { if (sm != null) sm.unregisterListener(Webcam.this); } catch (Throwable ignored) {}
                religar.parar(); jaLigou = false;
                flash = false; atualizarLuzTela();
                fecharCamera();
                liberarGl();
                fim.countDown();
            }
        });
        try { fim.await(3, TimeUnit.SECONDS); } catch (InterruptedException ignored) {}
        f.quitSafely();
        fio = null;
        MotorMain.log("webcam: parada");
    }

    /** CAM <chave> <valor> vindo do PC. */
    void comando(String[] p) {
        if (p.length < 3) return;
        try {
            String k = p[1];
            int v = (int) Float.parseFloat(p[2]);
            if ("ZOOM".equals(k)) { zoom = Math.max(0, Math.min(100, v)); }
            else if ("AUTO".equals(k)) {
                if (auto && v == 0) livreDoRecorte = true; // ZOOML/LIVRE logo depois (abertura) cancelam
                auto = v != 0;
                if (!auto) focoRosto = null;
                aplicarNaCamera();
            }
            else if ("TUDO".equals(k)) tudo = v != 0;
            else if ("LIMITE".equals(k)) limite = v != 0;
            else if ("GIRO".equals(k)) giroExtra = ((v % 4) + 4) % 4;
            else if ("ESPELHO".equals(k)) espelhoModo = v < 0 ? -1 : v != 0 ? 1 : 0;
            else if ("POSX".equals(k)) posX = Math.max(-100, Math.min(100, v)) / 100f;
            else if ("POSY".equals(k)) posY = Math.max(-100, Math.min(100, v)) / 100f;
            else if ("ZOOML".equals(k)) { zoomLivre = Math.max(0, Math.min(100, v)); zoomX = 0; livreDoRecorte = false; }
            else if ("ZOOMX".equals(k)) { zoomX = Math.max(1f, Math.min(30f, Float.parseFloat(p[2]) / 1000f)); livreDoRecorte = false; }
            else if ("LENTE".equals(k)) { float l = Float.parseFloat(p[2]) / 1000f; if (l != lenteRazao) zerarFoco = true; lenteRazao = l; aplicarNaCamera(); }
            else if ("FLASH".equals(k)) { flash = v != 0; aplicarNaCamera(); }
            else if ("FLASHN".equals(k)) { flashNivel = Math.max(1, Math.min(100, v)); aplicarNaCamera(); }
            else if ("EV".equals(k)) { evTercos = Math.max(-12, Math.min(12, v)); aplicarNaCamera(); }
            else if ("FOCO".equals(k)) { focoModo = Math.max(0, Math.min(2, v)); aplicarNaCamera(); }
            else if ("FOCOD".equals(k)) { focoDist = Math.max(0, Math.min(100, v)); aplicarNaCamera(); }
            else if ("ISO".equals(k)) { isoManual = Math.max(0, v); aplicarNaCamera(); }
            else if ("TEMPO".equals(k)) { tempoManualUs = Math.max(0, Long.parseLong(p[2])); aplicarNaCamera(); }
            else if ("AWB".equals(k)) { awbModo = Math.max(0, Math.min(5, v)); aplicarNaCamera(); }
            else if ("KELVIN".equals(k)) { kelvin = Math.max(2000, Math.min(12000, v)); aplicarNaCamera(); }
            else if ("MATIZ".equals(k)) { matiz = Math.max(-10, Math.min(10, v)); aplicarNaCamera(); }
            else if ("AETRAVA".equals(k)) { aeTrava = v != 0; aplicarNaCamera(); }
            else if ("FLICKER".equals(k)) { flicker = Math.max(-1, Math.min(3, v)); aplicarNaCamera(); }
            else if ("ESTAB".equals(k)) { estab = v != 0; aplicarNaCamera(); }
            else if ("RUIDO".equals(k)) { ruido = Math.max(-1, Math.min(2, v)); aplicarNaCamera(); }
            else if ("FOCOP".equals(k) && p.length >= 4) {
                final float u = v / 10000f, w = Float.parseFloat(p[3]) / 10000f;
                h.post(new Runnable() { @Override public void run() { focarPonto(u, w); } });
            }
            else if ("LIVRE".equals(k) && p.length >= 4) { // centro em pé x10000
                livreX = v / 10000f;
                livreY = Float.parseFloat(p[3]) / 10000f;
                livreDoRecorte = false;
                if (p.length >= 5 && "ARRASTO".equals(p[4])) saltoAte = SystemClock.uptimeMillis() + 400;
            }
            else if ("SEGURA".equals(k) && p.length >= 4) { // arrastando seguindo rosto: centro em pé x10000
                seguraX = v / 10000f;
                seguraY = Float.parseFloat(p[3]) / 10000f;
                saltoAte = seguraAte = SystemClock.uptimeMillis() + 400;
            }
            else if ("ALVO".equals(k)) {
                alvoPedido = v;
                if (v >= 0) { seguido = v; perdidoDesde = 0; }
            } else if ("LADO".equals(k)) {
                final boolean t = v != 0;
                if (t != traseira) h.post(new Runnable() {
                    @Override public void run() {
                        traseira = t;
                        lenteRazao = 1f; zerarFoco = true;
                        fecharCamera();
                        synchronized (rostos) { rostos.clear(); }
                        seguido = -1; alvoPedido = -1;
                        cx = cy = tcx = tcy = .5f; ch = tch = 1f;
                        vel[0] = vel[1] = vel[2] = 0;
                        theta = Float.NaN;
                        try { abrirCamera(new CountDownLatch(1), new boolean[1]); }
                        catch (Throwable e) { MotorMain.log("webcam: troca de camera falhou", e); religar.caiu(); }
                    }
                });
            }
            MotorMain.log("webcam: " + k + " = " + v);
        } catch (Throwable t) { MotorMain.log("webcam: comando " + Arrays.toString(p), t); }
    }

    // ---------------------------------------------------------------- sensor de gravidade

    /** Gravidade (ou acelerômetro) na thread da câmera. No app_process o getSystemService pode faltar: aí o
     *  SystemSensorManager escondido é criado direto com o Looper desta thread. */
    private void ligarSensor() {
        try {
            try { sm = (SensorManager) MotorMain.sysCtx.getSystemService(android.content.Context.SENSOR_SERVICE); } catch (Throwable ignored) {}
            if (sm == null) {
                java.lang.reflect.Constructor<?> c = Class.forName("android.hardware.SystemSensorManager")
                    .getDeclaredConstructor(android.content.Context.class, android.os.Looper.class);
                c.setAccessible(true);
                sm = (SensorManager) c.newInstance(MotorMain.sysCtx, fio.getLooper());
            }
            Sensor g = sm.getDefaultSensor(Sensor.TYPE_GRAVITY);
            if (g == null) g = sm.getDefaultSensor(Sensor.TYPE_ACCELEROMETER);
            if (g == null) { MotorMain.log("webcam: sem sensor de gravidade (giro pela tela)"); return; }
            boolean ok = sm.registerListener(this, g, SensorManager.SENSOR_DELAY_GAME, h);
            MotorMain.log("webcam: sensor " + g.getName() + (ok ? " ligado" : " recusado"));
        } catch (Throwable t) { MotorMain.log("webcam: sensor falhou (giro pela tela)", t); }
    }

    @Override public void onSensorChanged(SensorEvent e) {
        float x = e.values[0], y = e.values[1];
        if (!gIni) { gx = x; gy = y; gIni = true; }
        gx += (x - gx) * 0.2f; gy += (y - gy) * 0.2f; // tira o tremor da mão
        tUltimoSensor = SystemClock.uptimeMillis();
        // Celular quase deitado na mesa (gravidade quase toda no eixo z): o ângulo fica onde estava
        if (Math.hypot(gx, gy) < 3.5) return;
        // x pra cima = girado 90° anti-horário (igual ao Surface.ROTATION_90)
        anguloCel = (float) Math.toDegrees(Math.atan2(gx, gy));
    }

    @Override public void onAccuracyChanged(Sensor sensor, int accuracy) {}

    // ---------------------------------------------------------------- volta sozinha quando o sistema tira a câmera
    private boolean jaLigou; // a primeira abertura falhou = a janela fecha com o motivo, como sempre
    private CameraManager.AvailabilityCallback vigiaCam;
    private final Religar religar = new Religar(new Religar.Camera() {
        @Override public void abrir() throws Exception { fecharCamera(); zerarFoco = true; abrirCamera(new CountDownLatch(1), new boolean[1]); }
        @Override public void depois(Runnable r, long ms) { h.postDelayed(r, ms); }
        @Override public long agora() { return SystemClock.uptimeMillis(); }
        @Override public void vigiar(boolean liga) {
            try {
                CameraManager cm = Controles.cameras();
                if (vigiaCam != null) { cm.unregisterAvailabilityCallback(vigiaCam); vigiaCam = null; }
                if (!liga) return;
                vigiaCam = new CameraManager.AvailabilityCallback() {
                    @Override public void onCameraAvailable(String id) { if (id.equals(idCam)) religar.livre(true); }
                    @Override public void onCameraUnavailable(String id) { if (id.equals(idCam)) religar.livre(false); }
                };
                cm.registerAvailabilityCallback(vigiaCam, h);
            } catch (Throwable t) { MotorMain.log("webcam: vigia da camera", t); religar.livre(true); }
        }
    });

    private void caiu(CameraDevice d) {
        try { d.close(); } catch (Throwable ignored) {}
        if (dev != null && dev != d) return; // aviso atrasado de uma câmera já trocada
        dev = null; sessaoCam = null; pedido = null;
        if (jaLigou) religar.caiu();
    }

    // ---------------------------------------------------------------- câmera

    private void abrirCamera(final CountDownLatch pronto, final boolean[] ok) throws Exception {
        CameraManager cm = Controles.cameras();
        String escolhido = null;
        CameraCharacteristics car = null;
        int querido = traseira ? CameraCharacteristics.LENS_FACING_BACK : CameraCharacteristics.LENS_FACING_FRONT;
        // Do lado pedido: a primeira; atrás, de preferência a lógica (várias lentes: troca pela CONTROL_ZOOM_RATIO)
        for (String id : cm.getCameraIdList()) {
            CameraCharacteristics c = cm.getCameraCharacteristics(id);
            Integer lado = c.get(CameraCharacteristics.LENS_FACING);
            if (lado == null || lado != querido) continue;
            if (escolhido == null) { escolhido = id; car = c; }
            if (!traseira) break;
            if (multiCamera(c)) { escolhido = id; car = c; break; }
        }
        if (escolhido == null) { String[] l = cm.getCameraIdList(); if (l.length == 0) throw new IllegalStateException("sem camera"); escolhido = l[0]; car = cm.getCameraCharacteristics(escolhido); }
        idCam = escolhido;
        Integer ori = car.get(CameraCharacteristics.SENSOR_ORIENTATION);
        sensorOri = ori != null ? ori : 0;
        Integer lado = car.get(CameraCharacteristics.LENS_FACING);
        frontal = lado != null && lado == CameraCharacteristics.LENS_FACING_FRONT;
        ativo = car.get(CameraCharacteristics.SENSOR_INFO_ACTIVE_ARRAY_SIZE);

        // Maior tamanho com o formato do sensor (normalmente 4:3) que ainda faz 30 quadros/s, até 4032 de largura
        StreamConfigurationMap mapa = car.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP);
        Size[] tams = mapa.getOutputSizes(SurfaceTexture.class);
        float aspSensor = ativo != null ? ativo.width() / (float) ativo.height() : 4f / 3f;
        Size melhor = null;
        for (Size t : tams) {
            if (t.getWidth() > 4032 || Math.abs(t.getWidth() / (float) t.getHeight() - aspSensor) > 0.02f) continue;
            long dur = mapa.getOutputMinFrameDuration(SurfaceTexture.class, t);
            if (dur > 1_000_000_000L / Math.max(fps, 24) + 1_000_000L) continue;
            if (melhor == null || (long) t.getWidth() * t.getHeight() > (long) melhor.getWidth() * melhor.getHeight()) melhor = t;
        }
        if (melhor == null) for (Size t : tams) if (t.getWidth() <= 1920 && (melhor == null || t.getWidth() > melhor.getWidth())) melhor = t;
        srcW = melhor.getWidth(); srcH = melhor.getHeight();
        st.setDefaultBufferSize(srcW, srcH);

        int[] modos = car.get(CameraCharacteristics.STATISTICS_INFO_AVAILABLE_FACE_DETECT_MODES);
        int modoRosto = CameraCharacteristics.STATISTICS_FACE_DETECT_MODE_OFF;
        if (modos != null) for (int m : modos) if (m > modoRosto) modoRosto = m;
        Integer maxRostos = car.get(CameraCharacteristics.STATISTICS_INFO_MAX_FACE_COUNT);
        detectorCamera = modoRosto != CameraCharacteristics.STATISTICS_FACE_DETECT_MODE_OFF && maxRostos != null && maxRostos > 0;
        final int modoRostoF = modoRosto;

        Range<Integer> faixa = null;
        Range<Integer>[] faixas = car.get(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES);
        if (faixas != null) for (Range<Integer> r : faixas) {
            if (r.getUpper() != fps) continue;
            if (faixa == null || r.getLower() > faixa.getLower()) faixa = r;
        }
        final Range<Integer> faixaF = faixa;
        lerControles(cm, car);
        MotorMain.log("webcam: camera " + idCam + (frontal ? " frontal" : " traseira") + " " + srcW + "x" + srcH + " sensor " + sensorOri
            + " graus, rostos na imagem exibida (FaceDetector), foco no rosto " + (detectorCamera ? "sim" : "nao") + ", fps " + faixa);


        cm.openCamera(idCam, new CameraDevice.StateCallback() {
            @Override public void onOpened(CameraDevice d) {
                dev = d;
                try {
                    CameraCaptureSession.StateCallback sessaoCb = new CameraCaptureSession.StateCallback() {
                        @Override public void onConfigured(CameraCaptureSession cs) {
                            sessaoCam = cs;
                            try {
                                CaptureRequest.Builder b = d.createCaptureRequest(CameraDevice.TEMPLATE_RECORD);
                                b.addTarget(camSup);
                                if (faixaF != null) b.set(CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE, faixaF);
                                if (detectorCamera) b.set(CaptureRequest.STATISTICS_FACE_DETECT_MODE, modoRostoF);
                                b.set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_VIDEO);
                                // estabilização digital corta as bordas e anda sozinha: o enquadramento já é nosso
                                b.set(CaptureRequest.CONTROL_VIDEO_STABILIZATION_MODE, CaptureRequest.CONTROL_VIDEO_STABILIZATION_MODE_OFF);
                                pedido = b;
                                aplicarPedido();
                                ok[0] = true;
                                enviarControles();
                                MotorMain.log(religar.caida() ? "webcam: camera voltou" : "webcam: camera ligada");
                                jaLigou = true; religar.abriu();
                            } catch (Throwable t) { erro = String.valueOf(t); MotorMain.log("webcam: pedido falhou", t); caiu(d); }
                            pronto.countDown();
                        }
                        @Override public void onConfigureFailed(CameraCaptureSession cs) { erro = "sessao recusada"; caiu(d); pronto.countDown(); }
                    };
                    criarSessao(d, sessaoCb);
                } catch (Throwable t) { erro = String.valueOf(t); MotorMain.log("webcam: sessao falhou", t); caiu(d); pronto.countDown(); }
            }
            @Override public void onDisconnected(CameraDevice d) { MotorMain.log("webcam: camera desligada pelo sistema"); caiu(d); pronto.countDown(); }
            @Override public void onError(CameraDevice d, int e) { erro = "erro " + e; MotorMain.log("webcam: camera erro " + e); caiu(d); pronto.countDown(); }
        }, h);
    }

    /** Sessão sem o espelho automático da frontal (OutputConfiguration.MIRROR_MODE_NONE, Android 13+): a textura chega
     *  como o sensor vê, igual às coordenadas dos rostos da câmera. O espelho para quem olha é feito por nós (espelhar). */
    private void criarSessao(CameraDevice d, CameraCaptureSession.StateCallback cb) throws Exception {
        if (Build.VERSION.SDK_INT >= 33) {
            android.hardware.camera2.params.OutputConfiguration oc = new android.hardware.camera2.params.OutputConfiguration(camSup);
            oc.setMirrorMode(android.hardware.camera2.params.OutputConfiguration.MIRROR_MODE_NONE);
            final Handler hs = h;
            d.createCaptureSession(new android.hardware.camera2.params.SessionConfiguration(
                android.hardware.camera2.params.SessionConfiguration.SESSION_REGULAR, java.util.Collections.singletonList(oc),
                new java.util.concurrent.Executor() { @Override public void execute(Runnable r) { hs.post(r); } }, cb));
        } else d.createCaptureSession(java.util.Collections.singletonList(camSup), cb, h);
    }

    private void fecharCamera() {
        try { if (sessaoCam != null) sessaoCam.close(); } catch (Throwable ignored) {}
        sessaoCam = null;
        try { if (dev != null) dev.close(); } catch (Throwable ignored) {}
        dev = null;
        pedido = null;
    }

    // ---------------------------------------------------------------- controles (lente, lanterna, exposição, foco)

    private static boolean multiCamera(CameraCharacteristics c) {
        int[] caps = c.get(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES);
        if (caps != null) for (int x : caps) if (x == CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES_LOGICAL_MULTI_CAMERA) return true;
        return false;
    }

    /** Distância focal equivalente a 35 mm (para achar a teleobjetiva entre as lentes físicas). */
    private static float equivalente(CameraCharacteristics c) {
        float[] fs = c.get(CameraCharacteristics.LENS_INFO_AVAILABLE_FOCAL_LENGTHS);
        SizeF t = c.get(CameraCharacteristics.SENSOR_INFO_PHYSICAL_SIZE);
        if (fs == null || fs.length == 0 || t == null || t.getWidth() <= 0) return 0;
        return fs[0] * 43.27f / (float) Math.hypot(t.getWidth(), t.getHeight());
    }

    /** Limites que o celular informa: faixa de zoom (lentes), lanterna e força, exposição, foco. */
    @SuppressWarnings("unchecked")
    private void lerControles(CameraManager cm, CameraCharacteristics car) {
        faixaZoom = Build.VERSION.SDK_INT >= 30 ? car.get(CameraCharacteristics.CONTROL_ZOOM_RATIO_RANGE) : null;
        Boolean fl = car.get(CameraCharacteristics.FLASH_INFO_AVAILABLE);
        temFlash = fl != null && fl;
        // força da lanterna num pedido da câmera aberta: chaves da API 35, achadas pelo nome (android.jar 34)
        forcaMax = 1; chaveForca = null;
        try {
            for (CameraCharacteristics.Key<?> k : car.getKeys())
                if ("android.flash.torchStrengthMaxLevel".equals(k.getName())) { Object o = car.get(k); if (o instanceof Integer) forcaMax = (Integer) o; }
            if (forcaMax > 1) for (CaptureRequest.Key<?> k : car.getAvailableCaptureRequestKeys())
                if ("android.flash.strengthLevel".equals(k.getName())) chaveForca = (CaptureRequest.Key<Integer>) k;
        } catch (Throwable t) { MotorMain.log("webcam: forca da lanterna", t); }
        if (chaveForca == null) forcaMax = 1;
        faixaEv = car.get(CameraCharacteristics.CONTROL_AE_COMPENSATION_RANGE);
        Rational r = car.get(CameraCharacteristics.CONTROL_AE_COMPENSATION_STEP);
        passoEv = r != null && r.floatValue() > 0 ? r.floatValue() : 1f / 3;
        Float fm = car.get(CameraCharacteristics.LENS_INFO_MINIMUM_FOCUS_DISTANCE);
        focoMin = fm != null ? fm : 0;
        Integer ma = car.get(CameraCharacteristics.CONTROL_MAX_REGIONS_AF);
        maxAf = ma != null ? ma : 0;
        int[] afs = car.get(CameraCharacteristics.CONTROL_AF_AVAILABLE_MODES);
        focoVeloz = false;
        if (afs != null) for (int m : afs) if (m == CameraCharacteristics.CONTROL_AF_MODE_CONTINUOUS_PICTURE) focoVeloz = true;
        int[] cenas = car.get(CameraCharacteristics.CONTROL_AVAILABLE_SCENE_MODES);
        cenaRosto = false;
        if (cenas != null) for (int c : cenas) if (c == CameraCharacteristics.CONTROL_SCENE_MODE_FACE_PRIORITY) cenaRosto = true;
        tele = 0;
        if (!frontal && Build.VERSION.SDK_INT >= 28 && multiCamera(car)) {
            float principal = equivalente(car);
            for (String f : car.getPhysicalCameraIds()) {
                try {
                    float e = equivalente(cm.getCameraCharacteristics(f));
                    if (principal > 0 && e / principal > 1.8f) tele = Math.max(tele, e / principal);
                } catch (Throwable ignored) {}
            }
        }
        if (tele > 0) { tele = Math.round(tele * 10) / 10f; if (Math.abs(tele - Math.round(tele)) < 0.15f) tele = Math.round(tele); }
        if (faixaZoom != null && tele > faixaZoom.getUpper()) tele = 0;
        MotorMain.log("webcam: controles zoom " + faixaZoom + " tele " + tele + " flash " + temFlash + " forca " + forcaMax
            + " ev " + faixaEv + " passo " + passoEv + " focoMin " + focoMin + " af " + maxAf + " cenaRosto " + cenaRosto + " focoVeloz " + focoVeloz);
        // Proposta E: o que mais ela deixa (o PC só mostra o que estiver aqui)
        capac = 0; awbBits = 0; flickerBits = 0; ruidoBits = 0;
        try {
            int[] caps = car.get(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES);
            if (caps != null) for (int c : caps) {
                if (c == CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES_MANUAL_SENSOR) capac |= CAP_SENSOR;
                if (c == CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES_MANUAL_POST_PROCESSING) capac |= CAP_POS;
            }
            faixaIso = car.get(CameraCharacteristics.SENSOR_INFO_SENSITIVITY_RANGE);
            faixaTempo = car.get(CameraCharacteristics.SENSOR_INFO_EXPOSURE_TIME_RANGE);
            if (faixaIso == null || faixaTempo == null) capac &= ~CAP_SENSOR;
            if (Boolean.TRUE.equals(car.get(CameraCharacteristics.CONTROL_AE_LOCK_AVAILABLE))) capac |= CAP_AE_TRAVA;
            if (Boolean.TRUE.equals(car.get(CameraCharacteristics.CONTROL_AWB_LOCK_AVAILABLE))) capac |= CAP_AWB_TRAVA;
            int[] ois = car.get(CameraCharacteristics.LENS_INFO_AVAILABLE_OPTICAL_STABILIZATION);
            if (ois != null) for (int o : ois) if (o == CameraCharacteristics.LENS_OPTICAL_STABILIZATION_MODE_ON) capac |= CAP_OIS;
            int[] awb = car.get(CameraCharacteristics.CONTROL_AWB_AVAILABLE_MODES);
            if (awb != null) for (int a : awb) {
                if (a == CameraCharacteristics.CONTROL_AWB_MODE_DAYLIGHT) awbBits |= 2;
                if (a == CameraCharacteristics.CONTROL_AWB_MODE_CLOUDY_DAYLIGHT) awbBits |= 4;
                if (a == CameraCharacteristics.CONTROL_AWB_MODE_INCANDESCENT) awbBits |= 8;
                if (a == CameraCharacteristics.CONTROL_AWB_MODE_FLUORESCENT) awbBits |= 16;
                if (a == CameraCharacteristics.CONTROL_AWB_MODE_OFF && (capac & CAP_POS) != 0) awbBits |= 32;
            }
            int[] fl2 = car.get(CameraCharacteristics.CONTROL_AE_AVAILABLE_ANTIBANDING_MODES);
            if (fl2 != null) for (int a : fl2) {
                if (a == CameraCharacteristics.CONTROL_AE_ANTIBANDING_MODE_AUTO) flickerBits |= 1;
                if (a == CameraCharacteristics.CONTROL_AE_ANTIBANDING_MODE_50HZ) flickerBits |= 2;
                if (a == CameraCharacteristics.CONTROL_AE_ANTIBANDING_MODE_60HZ) flickerBits |= 4;
                if (a == CameraCharacteristics.CONTROL_AE_ANTIBANDING_MODE_OFF) flickerBits |= 8;
            }
            int[] nr = car.get(CameraCharacteristics.NOISE_REDUCTION_AVAILABLE_NOISE_REDUCTION_MODES);
            if (nr != null) for (int a : nr) {
                if (a == CameraCharacteristics.NOISE_REDUCTION_MODE_FAST) ruidoBits |= 1;
                if (a == CameraCharacteristics.NOISE_REDUCTION_MODE_HIGH_QUALITY) ruidoBits |= 2;
                if (a == CameraCharacteristics.NOISE_REDUCTION_MODE_OFF) ruidoBits |= 4;
            }
        } catch (Throwable t) { MotorMain.log("webcam: capacidades", t); }
        // O que mais esta câmera deixa ajustar (para decidir controles novos no clique direito)
        try {
            MotorMain.log("webcam: extras " + (frontal ? "frontal" : "traseira")
                + " capac " + Arrays.toString(car.get(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES))
                + " awb " + Arrays.toString(car.get(CameraCharacteristics.CONTROL_AWB_AVAILABLE_MODES))
                + " awbTrava " + car.get(CameraCharacteristics.CONTROL_AWB_LOCK_AVAILABLE)
                + " aeTrava " + car.get(CameraCharacteristics.CONTROL_AE_LOCK_AVAILABLE)
                + " iso " + car.get(CameraCharacteristics.SENSOR_INFO_SENSITIVITY_RANGE)
                + " tempo " + car.get(CameraCharacteristics.SENSOR_INFO_EXPOSURE_TIME_RANGE)
                + " estab " + Arrays.toString(car.get(CameraCharacteristics.CONTROL_AVAILABLE_VIDEO_STABILIZATION_MODES))
                + " ois " + Arrays.toString(car.get(CameraCharacteristics.LENS_INFO_AVAILABLE_OPTICAL_STABILIZATION))
                + " flicker " + Arrays.toString(car.get(CameraCharacteristics.CONTROL_AE_AVAILABLE_ANTIBANDING_MODES))
                + " efeitos " + Arrays.toString(car.get(CameraCharacteristics.CONTROL_AVAILABLE_EFFECTS))
                + " ruido " + Arrays.toString(car.get(CameraCharacteristics.NOISE_REDUCTION_AVAILABLE_NOISE_REDUCTION_MODES))
                + " nitidez " + Arrays.toString(car.get(CameraCharacteristics.EDGE_AVAILABLE_EDGE_MODES))
                + " cenas " + Arrays.toString(car.get(CameraCharacteristics.CONTROL_AVAILABLE_SCENE_MODES))
                + " extendida " + (android.os.Build.VERSION.SDK_INT >= 30 ? String.valueOf(car.get(CameraCharacteristics.CONTROL_AVAILABLE_EXTENDED_SCENE_MODE_CAPABILITIES) != null) : "?"));
        } catch (Throwable t) { MotorMain.log("webcam: extras", t); }
    }

    /** Pacote 13 para o PC: o que esta câmera deixa fazer. */
    private void enviarControles() {
        ByteBuffer b = ByteBuffer.allocate(4 * 19);
        b.putInt(frontal ? 1 : 0);
        b.putInt(Math.round((faixaZoom != null ? faixaZoom.getLower() : 1f) * 1000));
        b.putInt(Math.round((faixaZoom != null ? faixaZoom.getUpper() : 1f) * 1000));
        b.putInt(Math.round(tele * 1000));
        b.putInt(temFlash || frontal ? forcaMax : 0);
        b.putInt(faixaEv != null ? faixaEv.getLower() : 0).putInt(faixaEv != null ? faixaEv.getUpper() : 0);
        b.putInt(Math.round(passoEv * 1000)).putInt(Math.round(focoMin * 1000)).putInt(maxAf);
        // 10..18 (proposta E): capacidades, branco, cintilação, ruído, ISO mín/máx, tempo mín/máx (µs)
        b.putInt(capac).putInt(awbBits).putInt(flickerBits).putInt(ruidoBits);
        b.putInt(faixaIso != null ? faixaIso.getLower() : 0).putInt(faixaIso != null ? faixaIso.getUpper() : 0);
        b.putInt(faixaTempo != null ? (int) Math.min(Integer.MAX_VALUE, faixaTempo.getLower() / 1000) : 0);
        b.putInt(faixaTempo != null ? (int) Math.min(Integer.MAX_VALUE, faixaTempo.getUpper() / 1000) : 0);
        b.putInt(0);
        s.controle(13, b.array());
    }

    private void aplicarNaCamera() {
        Handler hh = h;
        if (hh != null) hh.post(new Runnable() { @Override public void run() { aplicarPedido(); } });
    }

    private final CameraCaptureSession.CaptureCallback cbQuadro = new CameraCaptureSession.CaptureCallback() {
        @Override public void onCaptureCompleted(CameraCaptureSession c, CaptureRequest r, TotalCaptureResult res) {
            // rostos da câmera não são usados (coordenadas do sensor, cada celular espelha a frontal de um jeito)
            // últimos valores do automático: base do ISO/tempo manual e da matriz de cor do branco manual
            try {
                if (isoManual == 0 && tempoManualUs == 0) {
                    Long t = res.get(CaptureResult.SENSOR_EXPOSURE_TIME); Integer i = res.get(CaptureResult.SENSOR_SENSITIVITY);
                    if (t != null && t > 0) ultTempo = t;
                    if (i != null && i > 0) ultIso = i;
                }
                if (awbModo != 5) { android.hardware.camera2.params.ColorSpaceTransform m = res.get(CaptureResult.COLOR_CORRECTION_TRANSFORM); if (m != null) ultMatriz = m; }
                Integer ef = res.get(CaptureResult.CONTROL_AF_STATE); MeteringRectangle[] ar = res.get(CaptureResult.CONTROL_AF_REGIONS);
                estadoAf = ef != null ? ef : -1;
                if (agoraLog()) estadoFoco = ef + " area " + (ar == null || ar.length == 0 ? "nenhuma" : ar[0].getX() + "," + ar[0].getY() + " " + ar[0].getWidth() + "x" + ar[0].getHeight() + " peso " + ar[0].getMeteringWeight());
                if (!aeTrava) { Float f = res.get(CaptureResult.LENS_FOCUS_DISTANCE); if (f != null) ultFoco = f; }
            } catch (Throwable ignored) {}
        }
    };

    private long proxEstado;
    private boolean agoraLog() { long a = SystemClock.uptimeMillis(); if (a < proxEstado) return false; proxEstado = a + 200; return true; }

    /** Monta o pedido repetido com lente, lanterna, exposição e foco (thread da câmera). */
    private void aplicarPedido() {
        atualizarLuzTela();
        CaptureRequest.Builder b = pedido;
        CameraCaptureSession cs = sessaoCam;
        if (b == null || cs == null) return;
        try {
            if (faixaZoom != null && Build.VERSION.SDK_INT >= 30)
                b.set(CaptureRequest.CONTROL_ZOOM_RATIO, Math.max(faixaZoom.getLower(), Math.min(faixaZoom.getUpper(), frontal ? 1f : lenteRazao)));
            boolean lanterna = flash && !frontal && temFlash;
            b.set(CaptureRequest.CONTROL_AE_MODE, CaptureRequest.CONTROL_AE_MODE_ON);
            b.set(CaptureRequest.FLASH_MODE, lanterna ? CaptureRequest.FLASH_MODE_TORCH : CaptureRequest.FLASH_MODE_OFF);
            if (chaveForca != null && lanterna) b.set(chaveForca, Math.max(1, Math.min(forcaMax, Math.round(flashNivel / 100f * forcaMax))));
            if (faixaEv != null)
                b.set(CaptureRequest.CONTROL_AE_EXPOSURE_COMPENSATION, Math.max(faixaEv.getLower(), Math.min(faixaEv.getUpper(), Math.round(evTercos / 3f / passoEv))));
            boolean cena = false;
            if (focoModo == 2 && focoMin > 0) {
                b.set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_OFF);
                b.set(CaptureRequest.LENS_FOCUS_DISTANCE, dioptrias(focoDist));
            } else if (focoModo == 1 && maxAf > 0) {
                b.set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_AUTO);
            } else {
                b.set(CaptureRequest.CONTROL_AF_MODE, auto && focoVeloz ? CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_PICTURE : CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_VIDEO);
                cena = auto && cenaRosto; // seguindo rosto: o foco (e a luz) priorizam o rosto
            }
            if (focoModo != 1) { b.set(CaptureRequest.CONTROL_AF_REGIONS, null); b.set(CaptureRequest.CONTROL_AE_REGIONS, null); }
            if (focoModo == 0 && auto && focoDireto >= 0) {
                b.set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_OFF);
                b.set(CaptureRequest.LENS_FOCUS_DISTANCE, focoDireto);
            }
            // foco contínuo na área do rosto seguido (sem disparo: a lente acompanha sem "caçar"); a luz continua com a cena
            MeteringRectangle fr = focoModo == 0 && auto ? areaFoco(focoRosto) : null;
            if (fr != null) b.set(CaptureRequest.CONTROL_AF_REGIONS, new MeteringRectangle[]{ fr });
            b.set(CaptureRequest.CONTROL_MODE, cena ? CaptureRequest.CONTROL_MODE_USE_SCENE_MODE : CaptureRequest.CONTROL_MODE_AUTO);
            if (cena) b.set(CaptureRequest.CONTROL_SCENE_MODE, CaptureRequest.CONTROL_SCENE_MODE_FACE_PRIORITY);
            aplicarExtras(b);
            b.set(CaptureRequest.CONTROL_AF_TRIGGER, CaptureRequest.CONTROL_AF_TRIGGER_IDLE);
            cs.setRepeatingRequest(b.build(), cbQuadro, h);
        } catch (Throwable t) { MotorMain.log("webcam: aplicar controles", t); }
    }

    /** Proposta E: ISO/tempo manuais (AE desligado; o que não foi escolhido fica no último do automático), branco
     *  (modos ou Kelvin pelos ganhos), travas de brilho/branco/foco, anticintilação, estabilização ótica e ruído. */
    private void aplicarExtras(CaptureRequest.Builder b) {
        boolean manual = (capac & CAP_SENSOR) != 0 && (isoManual > 0 || tempoManualUs > 0);
        if (manual) {
            int iso = isoManual > 0 ? isoManual : ultIso;
            long t = tempoManualUs > 0 ? tempoManualUs * 1000 : ultTempo;
            if (faixaIso != null) iso = Math.max(faixaIso.getLower(), Math.min(faixaIso.getUpper(), iso));
            if (faixaTempo != null) t = Math.max(faixaTempo.getLower(), Math.min(faixaTempo.getUpper(), t));
            b.set(CaptureRequest.CONTROL_MODE, CaptureRequest.CONTROL_MODE_AUTO); // cena (rosto) mandaria no AE
            b.set(CaptureRequest.CONTROL_AE_MODE, CaptureRequest.CONTROL_AE_MODE_OFF);
            b.set(CaptureRequest.SENSOR_SENSITIVITY, iso);
            b.set(CaptureRequest.SENSOR_EXPOSURE_TIME, t);
            b.set(CaptureRequest.SENSOR_FRAME_DURATION, Math.max(t, 33_333_333L));
        }
        b.set(CaptureRequest.CONTROL_AE_LOCK, aeTrava && !manual && (capac & CAP_AE_TRAVA) != 0);
        // branco
        int awb = CaptureRequest.CONTROL_AWB_MODE_AUTO;
        if (awbModo == 1 && (awbBits & 2) != 0) awb = CaptureRequest.CONTROL_AWB_MODE_DAYLIGHT;
        else if (awbModo == 2 && (awbBits & 4) != 0) awb = CaptureRequest.CONTROL_AWB_MODE_CLOUDY_DAYLIGHT;
        else if (awbModo == 3 && (awbBits & 8) != 0) awb = CaptureRequest.CONTROL_AWB_MODE_INCANDESCENT;
        else if (awbModo == 4 && (awbBits & 16) != 0) awb = CaptureRequest.CONTROL_AWB_MODE_FLUORESCENT;
        if (awbModo == 5 && (awbBits & 32) != 0) {
            b.set(CaptureRequest.CONTROL_AWB_MODE, CaptureRequest.CONTROL_AWB_MODE_OFF);
            b.set(CaptureRequest.COLOR_CORRECTION_MODE, CaptureRequest.COLOR_CORRECTION_MODE_TRANSFORM_MATRIX);
            b.set(CaptureRequest.COLOR_CORRECTION_GAINS, ganhosKelvin(kelvin, matiz));
            if (ultMatriz != null) b.set(CaptureRequest.COLOR_CORRECTION_TRANSFORM, ultMatriz);
        } else {
            b.set(CaptureRequest.CONTROL_AWB_MODE, awb);
            b.set(CaptureRequest.COLOR_CORRECTION_MODE, CaptureRequest.COLOR_CORRECTION_MODE_FAST);
        }
        b.set(CaptureRequest.CONTROL_AWB_LOCK, aeTrava && awbModo == 0 && (capac & CAP_AWB_TRAVA) != 0);
        // trava do foco: fica na distância de agora (precisa de foco manual)
        if (aeTrava && focoModo != 2 && focoMin > 0) {
            b.set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_OFF);
            b.set(CaptureRequest.LENS_FOCUS_DISTANCE, ultFoco);
        }
        if (flicker >= 0) {
            int[] m = { CaptureRequest.CONTROL_AE_ANTIBANDING_MODE_AUTO, CaptureRequest.CONTROL_AE_ANTIBANDING_MODE_50HZ,
                        CaptureRequest.CONTROL_AE_ANTIBANDING_MODE_60HZ, CaptureRequest.CONTROL_AE_ANTIBANDING_MODE_OFF };
            if ((flickerBits & (1 << flicker)) != 0) b.set(CaptureRequest.CONTROL_AE_ANTIBANDING_MODE, m[flicker]);
        }
        if ((capac & CAP_OIS) != 0)
            b.set(CaptureRequest.LENS_OPTICAL_STABILIZATION_MODE, estab ? CaptureRequest.LENS_OPTICAL_STABILIZATION_MODE_ON : CaptureRequest.LENS_OPTICAL_STABILIZATION_MODE_OFF);
        if (ruido >= 0) {
            int[] m = { CaptureRequest.NOISE_REDUCTION_MODE_FAST, CaptureRequest.NOISE_REDUCTION_MODE_HIGH_QUALITY, CaptureRequest.NOISE_REDUCTION_MODE_OFF };
            if ((ruidoBits & (1 << ruido)) != 0) b.set(CaptureRequest.NOISE_REDUCTION_MODE, m[ruido]);
        }
    }

    /** Kelvin -> ganhos R, G, G, B (cor do corpo negro pela aproximação de Tanner Helland; o ganho neutraliza essa cor).
     *  Matiz: + tira verde (magenta), - põe verde. */
    static android.hardware.camera2.params.RggbChannelVector ganhosKelvin(int k, int matiz) {
        double t = k / 100.0, r, g, bl;
        if (t <= 66) { r = 255; g = 99.4708025861 * Math.log(t) - 161.1195681661; }
        else { r = 329.698727446 * Math.pow(t - 60, -0.1332047592); g = 288.1221695283 * Math.pow(t - 60, -0.0755148492); }
        if (t >= 66) bl = 255; else if (t <= 19) bl = 1; else bl = 138.5177312231 * Math.log(t - 10) - 305.0447927307;
        r = Math.max(1, Math.min(255, r)); g = Math.max(1, Math.min(255, g)); bl = Math.max(1, Math.min(255, bl));
        float gr = (float) (g / r), gb = (float) (g / bl), gg = 1f - matiz * 0.02f;
        float n = Math.min(gr, Math.min(gb, gg)); // nenhum ganho abaixo de 1
        return new android.hardware.camera2.params.RggbChannelVector(gr / n, gg / n, gg / n, gb / n);
    }

    /** 0 = perto .. 100 = longe (mesma escala do PC: 10 cm a 6 m; acima de 92 = infinito) -> dioptrias. */
    private float dioptrias(int d) {
        if (d > 92) return 0f;
        double m = 0.1 * Math.pow(60, d / 100.0);
        return (float) Math.min(focoMin, 1 / m);
    }

    private MeteringRectangle areaFoco(float[] q) {
        if (q == null || maxAf <= 0 || ativo == null) return null;
        int W = ativo.width(), H = ativo.height();
        int x = Math.max(0, Math.min(W - 2, Math.round(q[0] * W))), y = Math.max(0, Math.min(H - 2, Math.round(q[1] * H)));
        int w = Math.max(1, Math.min(W - 1 - x, Math.round(q[2] * W))), a = Math.max(1, Math.min(H - 1 - y, Math.round(q[3] * H)));
        return new MeteringRectangle(x, y, w, a, MeteringRectangle.METERING_WEIGHT_MAX);
    }

    private void focarDireto(Rosto r, long agora) {
        if (zerarFoco) { zerarFoco = false; focoProp = focoTam = 0; tFocoFirme = 0; focoDireto = -1; }
        boolean pode = r != null && auto && focoModo == 0 && !aeTrava && focoMin > 0;
        if (!pode || r.id != focoId) { // outro rosto: tamanho de cabeça parecido, a proporção continua valendo
            tFocoFirme = 0;
            if (r != null) { focoId = r.id; if (focoProp > 0) focoTam = 0; }
            if (!pode) { if (focoDireto >= 0) { focoDireto = -1; aplicarNaCamera(); } return; }
        }
        float tam = r.e * hu;
        if (focoDireto >= 0) {
            if (Math.abs(tam / focoTam - 1) < 0.08f) {
                if (agora - tFocoDireto > 300) { focoDireto = -1; tFocoFirme = 0; aplicarNaCamera(); } // confere no automático
                return;
            }
            if (agora - tFocoDireto < 66) return;
        } else {
            // automático firme há 0,3 s com o rosto parado: aprende
            boolean firme = estadoAf == CaptureResult.CONTROL_AF_STATE_PASSIVE_FOCUSED && Math.abs(r.ve) < 0.3f && ultFoco > 0.05f;
            if (!firme) tFocoFirme = 0;
            else if (tFocoFirme == 0) tFocoFirme = agora;
            else if (agora - tFocoFirme > 300) {
                float p = ultFoco / tam;
                focoProp = focoProp > 0 ? focoProp + (p - focoProp) * 0.1f : p;
                focoTam += (tam - focoTam) * (focoTam > 0 ? 0.1f : 1f);
            }
            if (focoProp <= 0 || (focoTam > 0 && Math.abs(tam / focoTam - 1) < 0.15f)) return;
        }
        focoTam = tam; tFocoDireto = agora;
        focoDireto = Math.max(0, Math.min(focoMin, focoProp * tam));
        aplicarNaCamera();
        if (agora >= proxLogDireto) { proxLogDireto = agora + 2000; MotorMain.log("webcam: foco direto " + focoDireto + ", lente estava " + ultFoco + ", proporcao x1000 " + focoProp * 1000); }
    }
    private long proxLogDireto;

    /** Seguindo um rosto, o foco é sempre dele: manda a área nova quando ele anda ou muda de tamanho (25%), no máximo
     *  10 vezes por segundo. Clique de foco no PC vale 3 s e volta ao rosto; foco manual e trava AE/AF são respeitados. */
    private void focarRosto(Rosto r, long agora) {
        focarDireto(r, agora);
        if (maxAf <= 0 || agora < proxFocoRosto) return;
        proxFocoRosto = agora + 100;
        float[] v = focoRosto;
        if (!auto || r == null) {
            if (v != null && (!auto || agora - tFocoVisto > 1500)) { focoRosto = null; aplicarNaCamera(); }
            return;
        }
        tFocoVisto = agora;
        // miolo do rosto (70%): fora fica o fundo, que puxaria o foco
        float[] o = new float[2]; float x0 = 1, y0 = 1, x1 = 0, y1 = 0;
        for (int i = 0; i < 4; i++) {
            paraSensor(r.x + ((i & 1) - .5f) * r.w * .7f, r.y + ((i >> 1) - .5f) * r.h * .7f, o);
            x0 = Math.min(x0, o[0]); x1 = Math.max(x1, o[0]); y0 = Math.min(y0, o[1]); y1 = Math.max(y1, o[1]);
        }
        x0 = Math.max(0, x0); y0 = Math.max(0, y0); x1 = Math.min(1, x1); y1 = Math.min(1, y1);
        if (x1 - x0 < .005f || y1 - y0 < .005f) return;
        float[] q = { x0, y0, x1 - x0, y1 - y0 };
        boolean volta = focoModo == 1 && !aeTrava && agora - tFocoPonto > 3000;
        boolean mudou = v == null || Math.abs((q[0] + q[2] / 2) - (v[0] + v[2] / 2)) > .25f * v[2]
            || Math.abs((q[1] + q[3] / 2) - (v[1] + v[3] / 2)) > .25f * v[3] || Math.abs(q[3] / v[3] - 1) > .25f;
        if (volta) focoModo = 0;
        if (!volta && !mudou) return;
        focoRosto = q;
        aplicarNaCamera();
        if (agora >= proxLogFoco) {
            proxLogFoco = agora + 5000;
            MotorMain.log("webcam: foco no rosto " + Math.round(q[0] * 100) + "," + Math.round(q[1] * 100) + " " + Math.round(q[2] * 100) + "x" + Math.round(q[3] * 100) + "%, lente " + ultFoco + ", estado " + estadoFoco);
        }
    }
    private volatile String estadoFoco = "?";

    /** Foco no ponto clicado no PC (u,v da saída): vira coordenada do sensor e dispara o foco automático lá. */
    private void focarPonto(float u, float v) {
        CaptureRequest.Builder b = pedido;
        CameraCaptureSession cs = sessaoCam;
        if (b == null || cs == null || maxAf <= 0 || ativo == null) return;
        try {
            focoModo = 1; tFocoPonto = SystemClock.uptimeMillis();
            float cw = ch * hu * outW / outH / wu;
            float[] o = new float[2];
            paraSensor(cx + (u - .5f) * cw, cy + (v - .5f) * ch, o);
            int W = ativo.width(), H = ativo.height(), lado = Math.round(0.1f * Math.min(W, H));
            int x = Math.max(0, Math.min(W - lado, Math.round(o[0] * W) - lado / 2));
            int y = Math.max(0, Math.min(H - lado, Math.round(o[1] * H) - lado / 2));
            MeteringRectangle[] reg = { new MeteringRectangle(x, y, lado, lado, MeteringRectangle.METERING_WEIGHT_MAX) };
            b.set(CaptureRequest.CONTROL_AF_REGIONS, reg);
            b.set(CaptureRequest.CONTROL_AE_REGIONS, reg);
            b.set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_AUTO);
            b.set(CaptureRequest.CONTROL_MODE, CaptureRequest.CONTROL_MODE_AUTO);
            b.set(CaptureRequest.CONTROL_AF_TRIGGER, CaptureRequest.CONTROL_AF_TRIGGER_IDLE);
            cs.setRepeatingRequest(b.build(), cbQuadro, h);
            b.set(CaptureRequest.CONTROL_AF_TRIGGER, CaptureRequest.CONTROL_AF_TRIGGER_START);
            cs.capture(b.build(), null, h);
            b.set(CaptureRequest.CONTROL_AF_TRIGGER, CaptureRequest.CONTROL_AF_TRIGGER_IDLE);
            MotorMain.log("webcam: foco no ponto " + x + "," + y);
        } catch (Throwable t) { MotorMain.log("webcam: foco no ponto", t); }
    }

    /** Frontal com "flash": a tela do celular fica branca no brilho escolhido (atividade LuzTela do app). */
    private void atualizarLuzTela() {
        final boolean quer = flash && frontal && fio != null;
        final int n = flashNivel;
        if (quer == luzTelaAcesa && (!quer || n == luzTelaNivel)) return;
        luzTelaAcesa = quer; luzTelaNivel = quer ? n : -1;
        final String[] cmd = quer
            ? new String[]{"am", "start", "-n", "com.finjackin.mirra/.LuzTela", "--ei", "nivel", String.valueOf(n)}
            : new String[]{"am", "broadcast", "-a", "com.finjackin.mirra.LUZ_FECHAR", "-p", "com.finjackin.mirra"};
        new Thread(new Runnable() {
            @Override public void run() {
                try { Process pr = Runtime.getRuntime().exec(cmd); pr.waitFor(); }
                catch (Throwable t) { MotorMain.log("webcam: luz da tela", t); }
            }
        }, "Mirra-LuzTela").start();
    }

    // ---------------------------------------------------------------- OpenGL

    private static final String VS =
        "attribute vec4 aPos; attribute vec2 aUv; varying highp vec2 uv;\n" +
        "void main() { gl_Position = aPos; uv = aUv; }\n";
    private static final String FS =
        "#extension GL_OES_EGL_image_external : require\n" +
        "precision highp float; uniform samplerExternalOES t; uniform vec2 dx; uniform vec2 dy; varying highp vec2 uv;\n" +
        "void main() { gl_FragColor = 0.25 * (texture2D(t, uv + dx + dy) + texture2D(t, uv - dx + dy) + texture2D(t, uv + dx - dy) + texture2D(t, uv - dx - dy)); }\n";

    private void iniciarGl() {
        eglDpy = EGL14.eglGetDisplay(EGL14.EGL_DEFAULT_DISPLAY);
        int[] v = new int[2];
        if (!EGL14.eglInitialize(eglDpy, v, 0, v, 1)) throw new IllegalStateException("eglInitialize");
        int[] attr = {EGL14.EGL_RED_SIZE, 8, EGL14.EGL_GREEN_SIZE, 8, EGL14.EGL_BLUE_SIZE, 8, EGL14.EGL_ALPHA_SIZE, 8,
            EGL14.EGL_RENDERABLE_TYPE, EGL14.EGL_OPENGL_ES2_BIT, 0x3142 /* EGL_RECORDABLE_ANDROID */, 1, EGL14.EGL_NONE};
        EGLConfig[] cfg = new EGLConfig[1];
        int[] n = new int[1];
        if (!EGL14.eglChooseConfig(eglDpy, attr, 0, cfg, 0, 1, n, 0) || n[0] == 0) throw new IllegalStateException("eglChooseConfig");
        eglCtx = EGL14.eglCreateContext(eglDpy, cfg[0], EGL14.EGL_NO_CONTEXT, new int[]{EGL14.EGL_CONTEXT_CLIENT_VERSION, 2, EGL14.EGL_NONE}, 0);
        eglCfg = cfg[0];
        eglSup = EGL14.eglCreateWindowSurface(eglDpy, cfg[0], saida, new int[]{EGL14.EGL_NONE}, 0);
        if (!EGL14.eglMakeCurrent(eglDpy, eglSup, eglSup, eglCtx)) throw new IllegalStateException("eglMakeCurrent");
        prog = programa(VS, FS);
        aPos = GLES20.glGetAttribLocation(prog, "aPos");
        aUv = GLES20.glGetAttribLocation(prog, "aUv");
        uDx = GLES20.glGetUniformLocation(prog, "dx");
        uDy = GLES20.glGetUniformLocation(prog, "dy");
        int[] t = new int[1];
        GLES20.glGenTextures(1, t, 0);
        texCam = t[0];
        GLES20.glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, texCam);
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_MIN_FILTER, GLES20.GL_LINEAR);
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_MAG_FILTER, GLES20.GL_LINEAR);
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_WRAP_S, GLES20.GL_CLAMP_TO_EDGE);
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_WRAP_T, GLES20.GL_CLAMP_TO_EDGE);
        st = new SurfaceTexture(texCam);
        st.setOnFrameAvailableListener(this, h);
        camSup = new Surface(st);
    }

    private static int programa(String vs, String fs) {
        int p = GLES20.glCreateProgram();
        GLES20.glAttachShader(p, sombreador(GLES20.GL_VERTEX_SHADER, vs));
        GLES20.glAttachShader(p, sombreador(GLES20.GL_FRAGMENT_SHADER, fs));
        GLES20.glLinkProgram(p);
        int[] ok = new int[1];
        GLES20.glGetProgramiv(p, GLES20.GL_LINK_STATUS, ok, 0);
        if (ok[0] == 0) throw new IllegalStateException("link: " + GLES20.glGetProgramInfoLog(p));
        return p;
    }

    private static int sombreador(int tipo, String src) {
        int s = GLES20.glCreateShader(tipo);
        GLES20.glShaderSource(s, src);
        GLES20.glCompileShader(s);
        int[] ok = new int[1];
        GLES20.glGetShaderiv(s, GLES20.GL_COMPILE_STATUS, ok, 0);
        if (ok[0] == 0) throw new IllegalStateException("shader: " + GLES20.glGetShaderInfoLog(s));
        return s;
    }

    /** Retrato/paisagem: o codificador novo (outro tamanho) passa a receber os quadros. Espera a thread da câmera. */
    boolean trocarSaida(final Surface nova, final int w, final int hh) {
        final boolean[] ok = {false};
        final CountDownLatch feito = new CountDownLatch(1);
        h.post(new Runnable() {
            @Override public void run() {
                try {
                    EGL14.eglMakeCurrent(eglDpy, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_CONTEXT);
                    if (eglSup != EGL14.EGL_NO_SURFACE) EGL14.eglDestroySurface(eglDpy, eglSup);
                    eglSup = EGL14.eglCreateWindowSurface(eglDpy, eglCfg, nova, new int[]{EGL14.EGL_NONE}, 0);
                    if (!EGL14.eglMakeCurrent(eglDpy, eglSup, eglSup, eglCtx)) throw new IllegalStateException("eglMakeCurrent");
                    saida = nova;
                    outW = w; outH = hh;
                    ok[0] = true;
                    MotorMain.log("webcam: saida " + w + "x" + hh);
                } catch (Throwable t) { MotorMain.log("webcam: troca de saida", t); }
                feito.countDown();
            }
        });
        try { feito.await(3, TimeUnit.SECONDS); } catch (InterruptedException ignored) {}
        return ok[0];
    }

    private void liberarGl() {
        try { if (camSup != null) camSup.release(); } catch (Throwable ignored) {}
        try { if (st != null) st.release(); } catch (Throwable ignored) {}
        if (eglDpy != EGL14.EGL_NO_DISPLAY) {
            EGL14.eglMakeCurrent(eglDpy, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_CONTEXT);
            if (eglSup != EGL14.EGL_NO_SURFACE) EGL14.eglDestroySurface(eglDpy, eglSup);
            if (eglCtx != EGL14.EGL_NO_CONTEXT) EGL14.eglDestroyContext(eglDpy, eglCtx);
            EGL14.eglTerminate(eglDpy);
        }
        eglDpy = EGL14.EGL_NO_DISPLAY;
    }

    // ---------------------------------------------------------------- geometria (giro em qualquer ângulo)

    /** Giro horário (graus) que deixa a imagem do sensor em pé. Fórmula do Android (CaptureRequest.JPEG_ORIENTATION):
     *  com o giro anti-horário do celular "a", frontal = sensor + a, traseira = sensor - a. Sem sensor: rotação da tela. */
    private float giroAlvo() {
        float a = SystemClock.uptimeMillis() - tUltimoSensor < 2000 && !Float.isNaN(anguloCel) ? anguloCel : rotTela * 90;
        return (frontal ? sensorOri + a : sensorOri - a) + giroExtra * 90;
    }

    private static float difAngulo(float para, float de) {
        float d = (para - de) % 360f;
        if (d > 180) d -= 360;
        if (d < -180) d += 360;
        return d;
    }

    /** Em pé (u,v) -> sensor (s,t), os dois 0..1. Pixels em volta do centro: espelha, desfaz o giro (anti-horário). */
    private void paraSensor(float u, float v, float[] o) {
        float x = (u - .5f) * wu, y = (v - .5f) * hu;
        if (espelhar) x = -x;
        o[0] = (x * cosT + y * sinT) / srcW + .5f;
        o[1] = (-x * sinT + y * cosT) / srcH + .5f;
    }

    /** Sensor (s,t) -> textura (s, 1 - t), com o espelho horizontal da matriz da SurfaceTexture (frontal). Só o sinal do
     *  x é usado: o resto da matriz (inversão vertical de sempre) já está embutido no "1 - t" que a traseira usa. */
    private void paraTextura(float[] o, float[] uvs, int i) {
        boolean espelhoTex = stM[0] < -.5f && Math.abs(stM[4]) < .5f;
        uvs[i * 2] = espelhoTex ? 1 - o[0] : o[0];
        uvs[i * 2 + 1] = 1 - o[1];
    }

    /** Sensor (s,t) -> em pé (u,v). */
    private void paraEmPe(float sn, float tn, float[] o) {
        float xs = (sn - .5f) * srcW, ys = (tn - .5f) * srcH;
        float x = xs * cosT - ys * sinT, y = xs * sinT + ys * cosT;
        if (espelhar) x = -x;
        o[0] = x / wu + .5f;
        o[1] = y / hu + .5f;
    }

    /** O recorte (centro cx,cy, altura ch, largura cw) cai inteiro dentro da imagem do sensor? */
    private boolean cabe(float ccx, float ccy, float cw, float cch) {
        float[] o = new float[2];
        for (int i = 0; i < 4; i++) {
            paraSensor(ccx + ((i & 1) - .5f) * cw, ccy + ((i >> 1) - .5f) * cch, o);
            if (o[0] < -0.001f || o[0] > 1.001f || o[1] < -0.001f || o[1] > 1.001f) return false;
        }
        return true;
    }

    @Override public void onFrameAvailable(SurfaceTexture t) {
        if (eglDpy == EGL14.EGL_NO_DISPLAY) return;
        try {
            st.updateTexImage();
            st.getTransformMatrix(stM);
            String ml = Math.round(stM[0]) + " " + Math.round(stM[4]) + " " + Math.round(stM[12]) + " / " + Math.round(stM[1]) + " " + Math.round(stM[5]) + " " + Math.round(stM[13]);
            if (!ml.equals(stMLog)) { stMLog = ml; MotorMain.log("webcam: matriz da textura " + ml + (frontal ? " (frontal)" : " (traseira)")); }
            long agora = SystemClock.uptimeMillis();
            if (agora >= proxGiro) {
                proxGiro = agora + 500;
                int[] tf = Espelho.telaFisica();
                if (tf != null) rotTela = tf[2] & 3;
            }
            float dt = tUltimoQuadro == 0 ? 0.033f : Math.min(0.2f, (agora - tUltimoQuadro) / 1000f);
            tUltimoQuadro = agora;

            // Giro suavizado (sem tremer com a mão; vira rápido quando o celular vira de vez)
            float alvoT = giroAlvo();
            if (Float.isNaN(theta)) theta = alvoT;
            else {
                float d = difAngulo(alvoT, theta);
                float k = (float) (1 - Math.exp(-dt / (Math.abs(d) > 30 ? 0.08 : 0.18)));
                if (Math.abs(d) > 0.3f) theta += d * k;
            }
            theta = ((theta % 360f) + 360f) % 360f;
            if (agora >= proxLogGiro) { proxLogGiro = agora + 10_000; MotorMain.log("webcam: giro " + Math.round(theta) + " graus (celular " + (Float.isNaN(anguloCel) ? "?" : String.valueOf(Math.round(anguloCel))) + ")"); }
            int r = Math.round(theta / 90f) & 3;
            double rad = Math.toRadians(theta);
            cosT = (float) Math.cos(rad); sinT = (float) Math.sin(rad);
            espelhar = espelhoModo == 1 || (espelhoModo == -1 && frontal);
            wu = (r & 1) == 0 ? srcW : srcH; hu = (r & 1) == 0 ? srcH : srcW;
            // Maior recorte 16:9 centrado que cabe na imagem girada pelo resto do ângulo (sem cantos pretos)
            double fi = Math.abs(Math.toRadians(theta - r * 90f + (theta - r * 90f > 180 ? -360 : 0)));
            float asp = outW / (float) outH, cf = (float) Math.cos(fi), sf = (float) Math.sin(fi);
            float chPx = Math.min(wu / (asp * cf + sf), hu / (asp * sf + cf));
            float chMax = Math.min(1f, chPx / hu) * 0.995f;

            chMaxUlt = chMax;
            enquadrar(dt, agora, chMax);
            float cw = ch * hu * outW / outH / wu;

            if (!detectando) copiarParaDetector(); // todo quadro, assim que o detector fica livre

            // 4 cantos da saída (cima-esq, baixo-esq, cima-dir, baixo-dir) -> textura (s, 1 - t)
            float[] o = new float[2];
            float[] uvs = new float[8];
            float[][] cantos = {{0, 0}, {0, 1}, {1, 0}, {1, 1}};
            for (int i = 0; i < 4; i++) {
                paraSensor(cx + (cantos[i][0] - .5f) * cw, cy + (cantos[i][1] - .5f) * ch, o);
                paraTextura(o, uvs, i);
            }
            desenhar(uvs, outW, outH);
            EGLExt.eglPresentationTimeANDROID(eglDpy, eglSup, st.getTimestamp());
            EGL14.eglSwapBuffers(eglDpy, eglSup);
            tQuadroOk = agora;
            if (agora >= proxEnvio) { proxEnvio = agora + 100; enviarRostos(cw); }
        } catch (Throwable e) { // o mesmo erro em todo quadro: registra uma vez a cada 5 s
            long ag = SystemClock.uptimeMillis();
            String m = String.valueOf(e);
            if (!m.equals(erroQuadro) || ag - tErroQuadro > 5000) { erroQuadro = m; tErroQuadro = ag; MotorMain.log("webcam: quadro", e); }
        }
    }
    private String erroQuadro; private long tErroQuadro;

    private void desenhar(float[] uvs, int w, int hh) {
        GLES20.glViewport(0, 0, w, hh);
        GLES20.glUseProgram(prog);
        GLES20.glActiveTexture(GLES20.GL_TEXTURE0);
        GLES20.glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, texCam);
        // meio passo de pixel da saída, em coordenadas da textura (4 amostras = reduz sem serrilhar)
        GLES20.glUniform2f(uDx, (uvs[4] - uvs[0]) / w * .25f, (uvs[5] - uvs[1]) / w * .25f);
        GLES20.glUniform2f(uDy, (uvs[2] - uvs[0]) / hh * .25f, (uvs[3] - uvs[1]) / hh * .25f);
        vUv.put(uvs).position(0);
        GLES20.glEnableVertexAttribArray(aPos);
        GLES20.glVertexAttribPointer(aPos, 2, GLES20.GL_FLOAT, false, 0, vPos);
        GLES20.glEnableVertexAttribArray(aUv);
        GLES20.glVertexAttribPointer(aUv, 2, GLES20.GL_FLOAT, false, 0, vUv);
        GLES20.glDrawArrays(GLES20.GL_TRIANGLE_STRIP, 0, 4);
    }

    // ---------------------------------------------------------------- enquadramento

    private void enquadrar(float dt, long agora, float chMax) {
        float chMin = Math.min(chMax, (limite ? 0.8f : 0.25f) * outH / hu); // limite: no máximo ~1,25x de ampliação
        Rosto alvo = alvoAtual(agora);
        focarRosto(tudo ? null : alvo, agora);
        float ax, ay, ah;
        float razao = hu * outW / outH / wu; // largura do recorte / altura (normalizadas)
        boolean livre = !auto && !tudo;
        if (livreDoRecorte) { // deixou de seguir: o modo livre começa onde o recorte está (sem pulo)
            livreDoRecorte = false;
            livreX = cx; livreY = cy;
            zoomLivre = Math.max(0, Math.min(100, Math.round((chMax / Math.max(ch, 1e-3f) - 1) / 3f * 100f)));
            zoomX = Math.max(1f, chMax / Math.max(ch, 1e-3f));
        }
        if (tudo) { ax = .5f; ay = .5f; ah = chMax; }
        else if (livre) {
            float zx = zoomX > 0 ? zoomX : 1 + 3 * zoomLivre / 100f;
            ah = Math.max(limite ? chMin : chMax / 30f, Math.min(chMax, chMax / zx));
            float aw = ah * razao;
            ax = Math.max(aw / 2, Math.min(1 - aw / 2, livreX));
            ay = Math.max(ah / 2, Math.min(1 - ah / 2, livreY));
            livreX = ax; livreY = ay; // preso na borda: arrastar de volta responde na hora
        }
        else if (alvo != null) {
            float frac = 0.10f + 0.45f * zoom / 100f; // altura do rosto / altura da saída
            ah = Math.max(chMin, Math.min(chMax, alvo.e / frac)); // pela distância, não pelo ângulo do rosto
            // posição escolhida no PC: 0 = meio, rosto um pouco acima (espaço para os ombros); ±1 = 35% para o lado
            ax = alvo.x - 0.35f * posX * ah * razao;
            ay = alvo.y + (0.12f - 0.35f * posY) * ah;
        } else {
            // sem rosto: tira todo o zoom (quando alguém aparecer, volta a fechar)
            ax = .5f; ay = .5f; ah = chMax;
        }
        // Zoom simples (24/12, pedido): com rosto enquadra, sem rosto abre. Sem correção em etapas.
        boolean segura = auto && !tudo && agora < seguraAte;
        if (segura) { ax = seguraX; ay = seguraY; ah = ch; }
        if (auto && !tudo && !segura && alvo != null) { // folga mínima: só o tremor da medida com a pessoa parada
            tch = folga(tch, ah, 0.04f * ah);
            tcx = folga(tcx, ax, 0.01f * ah * razao); tcy = folga(tcy, ay, 0.01f * ah);
        } else { tcx = ax; tcy = ay; tch = ah; }
        // O alvo fica sempre dentro da imagem: a câmera desacelera e encosta na borda, em vez de bater e voltar
        tch = Math.max(Math.min(tch, chMax), chMin);
        float[] t = {tcx, tcy};
        prender(t, tch * razao, tch);
        tcx = t[0]; tcy = t[1];
        if (!tudo && agora < saltoAte) { // arrastando: na hora e no pixel
            cx = tcx; cy = tcy; vel[0] = vel[1] = 0;
        }
        // Mola sem saltos: diferença grande vai na hora, pequena anda macio (o detector mede ~18x/s e oscila; rápido
        // sempre, cada medida virava um tranco)
        float tp = 0.04f, tz = 0.05f;
        if (!livre) {
            tp = ritmo((float) Math.hypot((tcx - cx) / razao, tcy - cy) / ch, 0.02f, 0.10f, 0.35f, 0.08f);
            tz = ritmo(Math.abs(tch / ch - 1), 0.04f, 0.25f, 0.50f, 0.10f);
        }
        cx = mola(cx, tcx, 0, tp, dt);
        cy = mola(cy, tcy, 1, tp, dt);
        ch = mola(ch, tch, 2, tz, dt);
        float chP = Math.max(Math.min(ch, chMax), chMin * 0.999f);
        if (chP != ch) { ch = chP; vel[2] = 0; }
        float[] c = {cx, cy};
        prender(c, ch * razao, ch); // celular torto: puxa para o meio só o necessário, de forma contínua
        if (c[0] != cx) vel[0] = 0;
        if (c[1] != cy) vel[1] = 0;
        cx = c[0]; cy = c[1];
    }

    /** Tempo da mola pela diferença: até "de" = calmo, de "ate" em diante = rapido, contínuo no meio. */
    private static float ritmo(float dif, float de, float ate, float calmo, float rapido) {
        float k = Math.max(0, Math.min(1, (dif - de) / (ate - de)));
        return calmo + (rapido - calmo) * k;
    }

    /** Segue o valor novo a no máximo "f" de distância: contínuo, sem degrau. */
    private static float folga(float atual, float novo, float f) { return Math.max(novo - f, Math.min(novo + f, atual)); }

    private final float[] vel = new float[3]; // velocidades da mola (x, y, altura)

    /** Suavização criticamente amortecida (Game Programming Gems 4, cap. 1.10; a mesma do SmoothDamp do Unity). */
    private float mola(float atual, float alvo, int i, float tempo, float dt) {
        float w = 2f / tempo, x = w * dt, e = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
        float d = atual - alvo, t = (vel[i] + w * d) * dt;
        vel[i] = (vel[i] - w * t) * e;
        return alvo + (d + t) * e;
    }

    /** Prende o centro c (x, y) para o recorte caber na imagem: encosta nas bordas; se o celular está torto,
     *  aproxima do meio só o necessário (busca binária, contínua; nada de saltos de 20%). */
    private void prender(float[] c, float cw, float cch) {
        c[0] = Math.max(cw / 2, Math.min(1 - cw / 2, c[0]));
        c[1] = Math.max(cch / 2, Math.min(1 - cch / 2, c[1]));
        if (cabe(c[0], c[1], cw, cch)) return;
        float lo = 0, hi = 1;
        for (int i = 0; i < 14; i++) {
            float m = (lo + hi) / 2;
            if (cabe(.5f + (c[0] - .5f) * m, .5f + (c[1] - .5f) * m, cw, cch)) lo = m; else hi = m;
        }
        c[0] = .5f + (c[0] - .5f) * lo;
        c[1] = .5f + (c[1] - .5f) * lo;
    }

    /** Rosto a seguir: o escolhido no PC (se sumiu, um que reapareça perto); automático = o seguido ou o maior. */
    private Rosto alvoAtual(long agora) {
        synchronized (rostos) {
            Rosto atual = null;
            for (Rosto r : rostos) if (r.id == seguido) atual = r;
            if (atual != null && agora - atual.visto < 400) { perdidoDesde = 0; ultX = atual.x; ultY = atual.y; return atual; }
            if (perdidoDesde == 0) perdidoDesde = agora;
            if (alvoPedido >= 0) {
                // escolhido sumiu: o rosto novo mais perto de onde ele estava vira o escolhido (saiu e voltou)
                Rosto perto = null; float dm = 0.25f;
                for (Rosto r : rostos) {
                    if (agora - r.visto > 300) continue;
                    float d = (float) Math.hypot(r.x - ultX, r.y - ultY);
                    if (d < dm) { dm = d; perto = r; }
                }
                if (perto != null && agora - perdidoDesde > 150) { seguido = alvoPedido = perto.id; perdidoDesde = 0; return perto; }
                if (agora - perdidoDesde < 1500) return null; // espera ele voltar (sem zoom: a imagem inteira)
                alvoPedido = -1; // sumiu de vez: procura outros rostos (o maior), ou volta ao zoom normal
            }
            Rosto maior = null;
            for (Rosto r : rostos) if (agora - r.visto < 300 && (maior == null || r.e > maior.e)) maior = r;
            if (maior != null) { seguido = maior.id; perdidoDesde = 0; }
            return maior;
        }
    }

    /** Detecções novas (em pé: centro x,y e tamanho w,h) -> trilhas com id. */
    private void atualizarRostos(float[][] dets, long agora) {
        synchronized (rostos) {
            boolean[] usado = new boolean[rostos.size()];
            // uma pessoa só: movimento brusco (até 3 rostos de distância) continua sendo ela, sem esperar o antigo vencer
            int recentes = 0;
            for (Rosto r : rostos) if (agora - r.visto < 400) recentes++;
            float alcance = dets.length == 1 && recentes == 1 ? 3f : 1f;
            for (float[] d : dets) {
                int melhor = -1; float dm = alcance;
                for (int i = 0; i < rostos.size(); i++) {
                    if (usado[i]) continue;
                    Rosto r = rostos.get(i);
                    float dist = (float) Math.hypot(d[0] - r.x, d[1] - r.y) / Math.max(d[3], r.h);
                    if (dist < dm) { dm = dist; melhor = i; }
                }
                Rosto r;
                if (melhor >= 0) {
                    usado[melhor] = true;
                    r = rostos.get(melhor);
                    float dt = Math.max(0.01f, Math.min(0.5f, (agora - r.visto) / 1000f));
                    float[] fx = euro(r.x, d[0], r.vx, r.e, EURO_MIN, dt); r.x = fx[0]; r.vx = fx[1];
                    float[] fy = euro(r.y, d[1], r.vy, r.e, EURO_MIN, dt); r.y = fy[0]; r.vy = fy[1];
                    float[] fe = euro(r.e, d.length > 5 ? d[5] : d[3], r.ve, r.e, 1f, dt); r.e = fe[0]; r.ve = fe[1];
                    r.w += (d[2] - r.w) * .7f; r.h += (d[3] - r.h) * .7f;
                } else {
                    r = new Rosto();
                    r.id = proxId++; r.x = d[0]; r.y = d[1]; r.w = d[2]; r.h = d[3]; r.e = d.length > 5 ? d[5] : d[3];
                    rostos.add(r);
                }
                r.visto = agora;
            }
            for (int i = rostos.size() - 1; i >= 0; i--) {
                Rosto r = rostos.get(i);
                if (agora - r.visto > (r.id == seguido ? 5000 : 1500)) rostos.remove(i);
            }
        }
    }

    /** Rostos SEMPRE achados na própria imagem exibida (em pé, mesmo giro e espelho da saída, via paraSensor/paraTextura):
     *  o que o detector vê é o que aparece, espelhado ou não. YuNet (pega rosto de lado) numa cópia pequena, outra
     *  thread; se os pesos não carregarem, android.media.FaceDetector (só de frente). */
    private void copiarParaDetector() {
        int w = 320, hh = Math.round(320 * hu / wu / 2) * 2;
        if (fbo == 0 || detW != w || detH != hh) {
            detW = w; detH = hh;
            int[] t = new int[1];
            if (texDet == 0) { GLES20.glGenTextures(1, t, 0); texDet = t[0]; }
            GLES20.glBindTexture(GLES20.GL_TEXTURE_2D, texDet);
            GLES20.glTexImage2D(GLES20.GL_TEXTURE_2D, 0, GLES20.GL_RGBA, detW, detH, 0, GLES20.GL_RGBA, GLES20.GL_UNSIGNED_BYTE, null);
            GLES20.glTexParameteri(GLES20.GL_TEXTURE_2D, GLES20.GL_TEXTURE_MIN_FILTER, GLES20.GL_LINEAR);
            if (fbo == 0) { GLES20.glGenFramebuffers(1, t, 0); fbo = t[0]; }
            GLES20.glBindFramebuffer(GLES20.GL_FRAMEBUFFER, fbo);
            GLES20.glFramebufferTexture2D(GLES20.GL_FRAMEBUFFER, GLES20.GL_COLOR_ATTACHMENT0, GLES20.GL_TEXTURE_2D, texDet, 0);
        }
        GLES20.glBindFramebuffer(GLES20.GL_FRAMEBUFFER, fbo);
        float[] o = new float[2], uvs = new float[8];
        // FBO: linha 0 do glReadPixels = embaixo; desenha de ponta-cabeça para ler já em pé
        float[][] cantos = {{0, 1}, {0, 0}, {1, 1}, {1, 0}};
        for (int i = 0; i < 4; i++) { paraSensor(cantos[i][0], cantos[i][1], o); paraTextura(o, uvs, i); }
        desenhar(uvs, detW, detH);
        final ByteBuffer px = ByteBuffer.allocateDirect(detW * detH * 4);
        GLES20.glReadPixels(0, 0, detW, detH, GLES20.GL_RGBA, GLES20.GL_UNSIGNED_BYTE, px);
        GLES20.glBindFramebuffer(GLES20.GL_FRAMEBUFFER, 0);
        detectando = true;
        final int dw = detW, dh = detH;
        new Thread(new Runnable() {
            @Override public void run() {
                try {
                    int[] argb = new int[dw * dh];
                    px.position(0);
                    for (int i = 0; i < argb.length; i++) {
                        int rr = px.get() & 255, gg = px.get() & 255, bb = px.get() & 255; px.get();
                        argb[i] = 0xFF000000 | (rr << 16) | (gg << 8) | bb;
                    }
                    float[][] dets;
                    Yunet yn = yunet();
                    if (yn != null) {
                        long t0 = SystemClock.uptimeMillis();
                        ArrayList<float[]> achados = yn.achar(argb, dw, dh, LIMIAR_YUNET);
                        dets = achados.toArray(new float[0][]);
                        long ms = SystemClock.uptimeMillis() - t0;
                        if (t0 >= proxLogYunet) { proxLogYunet = t0 + 10_000; MotorMain.log("webcam: YuNet " + dw + "x" + dh + " " + ms + " ms, " + dets.length + " rosto(s)" + (dets.length > 0 ? ", nota " + Math.round(dets[0][4] * 100) + ", distância/caixa " + Math.round(dets[0][5] / dets[0][3] * 100) + "%" : "")); }
                    } else {
                        Bitmap bmp = Bitmap.createBitmap(argb, dw, dh, Bitmap.Config.RGB_565);
                        android.media.FaceDetector.Face[] fs = new android.media.FaceDetector.Face[8];
                        int n = new android.media.FaceDetector(dw, dh, fs.length).findFaces(bmp, fs);
                        bmp.recycle();
                        dets = new float[n][];
                        PointF m = new PointF();
                        for (int i = 0; i < n; i++) {
                            fs[i].getMidPoint(m);
                            float ed = fs[i].eyesDistance();
                            dets[i] = new float[]{m.x / dw, (m.y + 0.35f * ed) / dh, 2.2f * ed / dw, 2.6f * ed / dh};
                        }
                    }
                    atualizarRostos(dets, SystemClock.uptimeMillis());
                } catch (Throwable t) { MotorMain.log("webcam: detector de rostos", t); }
                detectando = false;
            }
        }, "Mirra-Rostos").start();
    }

    /** Pacote 12 para o PC: opções, recorte e rostos (em pé, x10000). */
    private void enviarRostos(float cw) {
        ArrayList<Rosto> lista;
        long agora = SystemClock.uptimeMillis();
        synchronized (rostos) {
            lista = new ArrayList<>();
            for (Rosto r : rostos) if (agora - r.visto < 600 && lista.size() < 12) lista.add(r);
        }
        ByteBuffer b = ByteBuffer.allocate(4 * (11 + lista.size() * 5));
        int flags = (tudo ? 1 : 0) | (auto ? 2 : 0) | (limite ? 4 : 0) | (traseira ? 8 : 0) | 16 | (perdidoDesde != 0 ? 32 : 0) | (espelhar ? 64 : 0) | (zoomLivre << 8)
            | (Math.min(4095, Math.round(chMaxUlt / Math.max(ch, 1e-3f) * 100)) << 16); // zoom do recorte x100
        b.putInt(flags).putInt(zoom).putInt(seguido).putInt(alvoPedido);
        b.putInt(Math.round((cx - cw / 2) * 10000)).putInt(Math.round((cy - ch / 2) * 10000)).putInt(Math.round(cw * 10000)).putInt(Math.round(ch * 10000));
        b.putInt(Math.round(wu)).putInt(Math.round(hu)).putInt(lista.size());
        for (Rosto r : lista)
            b.putInt(r.id).putInt(Math.round((r.x - r.w / 2) * 10000)).putInt(Math.round((r.y - r.h / 2) * 10000)).putInt(Math.round(r.w * 10000)).putInt(Math.round(r.h * 10000));
        s.controle(12, b.array());
    }
}
