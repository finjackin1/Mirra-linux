package com.finjackin.mirra.motor;

import android.content.Context;
import android.hardware.display.DisplayManager;
import android.hardware.display.VirtualDisplay;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioRecord;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaFormat;
import android.os.Build;
import android.os.Looper;
import android.os.SystemClock;
import android.view.InputDevice;
import android.view.InputEvent;
import android.util.Base64;
import android.view.KeyCharacterMap;
import android.view.KeyEvent;
import android.view.MotionEvent;
import android.view.Surface;

import com.finjackin.mirra.MirraService;

import java.io.BufferedReader;
import java.io.DataOutputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.lang.reflect.Method;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.text.Normalizer;

public class MotorMain {
    public static final int PORTA_MOTOR = 47911;
    static Context sysCtx;
    private static Object inputManager;
    private static Method injectInputEvent;
    private static Method setDisplayId;

    // ---- Manter as telas virtuais acordadas SEM mexer na tela fisica do celular ----
    // Cada tela virtual tem grupo de energia proprio (OWN_DISPLAY_GROUP). Uma trava de tela presa ao displayId
    // (newWakeLock oculto com displayId, Android 13+) mantem so esse grupo ligado; a tela do aparelho segue
    // apagando/acendendo normal. Nunca usar KEYCODE_WAKEUP nem trava sem displayId com ACQUIRE_CAUSES_WAKEUP.
    private static int sessoesAtivas = 0;
    private static android.os.PowerManager.WakeLock travaCpu;
    private static final java.util.Map<Integer, android.os.PowerManager.WakeLock> travasTela = new java.util.HashMap<>();
    private static Thread vigia;
    private static boolean logouMetodos = false;

    private static android.os.PowerManager.WakeLock novaTravaTela(int displayId, boolean acordar) {
        try {
            android.os.PowerManager pm = (android.os.PowerManager) sysCtx.getSystemService(Context.POWER_SERVICE);
            Method m = android.os.PowerManager.class.getMethod("newWakeLock", int.class, String.class, int.class);
            // SCREEN_BRIGHT_WAKE_LOCK (0xa) [| ACQUIRE_CAUSES_WAKEUP (0x10000000): acorda so o grupo deste displayId]
            int nivel = 0xa | (acordar ? 0x10000000 : 0);
            android.os.PowerManager.WakeLock wl = (android.os.PowerManager.WakeLock) m.invoke(pm, nivel, "Mirra:tela" + displayId, displayId);
            wl.setReferenceCounted(false);
            wl.acquire();
            return wl;
        } catch (Throwable t) {
            if (!logouMetodos) {
                logouMetodos = true;
                StringBuilder sb = new StringBuilder();
                for (Method mm : android.os.PowerManager.class.getDeclaredMethods())
                    if (mm.getName().toLowerCase().contains("wake")) sb.append(mm.toString()).append(" | ");
                log("trava por tela indisponivel (tela fisica intocada). Metodos: " + sb, t);
            }
            return null;
        }
    }

    static int estadoTela(int displayId) {
        try {
            DisplayManager dm = (DisplayManager) sysCtx.getSystemService(Context.DISPLAY_SERVICE);
            android.view.Display d = dm.getDisplay(displayId);
            return d == null ? -1 : d.getState();
        } catch (Throwable t) { return -1; }
    }

    static synchronized void sessaoComecou(int displayId) {
        sessoesAtivas++;
        // Trava de tela so em grupo proprio: no grupo 0 ela seguraria/acenderia a tela fisica do celular.
        android.os.PowerManager.WakeLock wl = telasGrupoProprio.contains(displayId) ? novaTravaTela(displayId, false) : null;
        if (wl == null) log("tela " + displayId + " sem grupo proprio: sem trava de tela (celular intocado)");
        if (wl != null) { travasTela.put(displayId, wl); log("trava da tela " + displayId + " adquirida (estado=" + estadoTela(displayId) + ")"); }
        if (sessoesAtivas != 1) return;
        try {
            android.os.PowerManager pm = (android.os.PowerManager) sysCtx.getSystemService(Context.POWER_SERVICE);
            travaCpu = pm.newWakeLock(1 /* PARTIAL: so processador, nao acende tela */, "Mirra:cpu");
            travaCpu.setReferenceCounted(false);
            travaCpu.acquire();
        } catch (Throwable t) { log("trava de processador falhou", t); }
        vigia = new Thread(new Runnable() {
            @Override public void run() {
                int[] avisos = new int[1];
                while (true) {
                    Integer[] ids;
                    synchronized (MotorMain.class) {
                        if (sessoesAtivas <= 0) return;
                        ids = travasTela.keySet().toArray(new Integer[0]);
                    }
                    for (Integer id : ids) {
                        int st = estadoTela(id);
                        if (st != android.view.Display.STATE_OFF) continue; // 0 = desconhecido (comum em tela virtual): nao mexe
                        // Grupo da tela virtual dormiu: acorda SO ele (trava com displayId + ACQUIRE_CAUSES_WAKEUP).
                        synchronized (MotorMain.class) {
                            android.os.PowerManager.WakeLock velha = travasTela.get(id);
                            if (velha == null) continue;
                            android.os.PowerManager.WakeLock nova = novaTravaTela(id, true);
                            if (nova != null) {
                                travasTela.put(id, nova);
                                try { velha.release(); } catch (Throwable ignored) {}
                            }
                        }
                        if (avisos[0]++ < 20) log("tela virtual " + id + " estava desligada (estado=" + st + "): acordada so ela, agora=" + estadoTela(id));
                    }
                    try { Thread.sleep(1000); } catch (Throwable ignored) {}
                }
            }
        }, "Mirra-Vigia");
        vigia.setDaemon(true);
        vigia.start();
    }

    static synchronized void sessaoTerminou(int displayId) {
        if (sessoesAtivas > 0) sessoesAtivas--;
        android.os.PowerManager.WakeLock wl = travasTela.remove(displayId);
        if (wl != null) try { wl.release(); } catch (Throwable ignored) {}
        if (sessoesAtivas == 0 && travaCpu != null) {
            try { travaCpu.release(); } catch (Throwable ignored) {}
            travaCpu = null;
            log("travas liberadas");
        }
    }

    static synchronized void log(String m) {
        try {
            java.io.File arq = new java.io.File("/data/local/tmp/mirra-motor.log");
            if (arq.length() > 512 * 1024) arq.renameTo(new java.io.File("/data/local/tmp/mirra-motor.log.1")); // rodízio: no máximo ~1 MB
            java.io.FileWriter fw = new java.io.FileWriter(arq, true);
            fw.write(new java.text.SimpleDateFormat("HH:mm:ss.SSS").format(new java.util.Date()) + " " + m + "\n");
            fw.close();
        } catch (Throwable ignored) {}
    }

    /** Ajuste de teste num arquivo do celular (só o shell grava em /data/local/tmp); sem arquivo = padrão. */
    static int lerInteiro(String arq, int padrao) {
        try {
            byte[] b = java.nio.file.Files.readAllBytes(java.nio.file.Paths.get(arq));
            return Integer.parseInt(new String(b, "UTF-8").trim());
        } catch (Throwable t) { return padrao; }
    }

    static String lerTexto(String arq, String padrao) {
        try { return new String(java.nio.file.Files.readAllBytes(java.nio.file.Paths.get(arq)), "UTF-8"); }
        catch (Throwable t) { return padrao; }
    }

    static void log(String m, Throwable t) {
        java.io.StringWriter sw = new java.io.StringWriter();
        t.printStackTrace(new java.io.PrintWriter(sw));
        log(m + ": " + sw);
    }

    public static void main(String[] args) {
        log("motor iniciando");
        MirraService.semIconeVivo = true; // ver MirraService.carregarIcone: ícone vivo derruba o app_process
        try {
            if (Looper.getMainLooper() == null) {
                Looper.prepareMainLooper();
            }
            Class<?> atClass = Class.forName("android.app.ActivityThread");
            Method sysMain = atClass.getDeclaredMethod("systemMain");
            sysMain.setAccessible(true);
            Object at = sysMain.invoke(null);
            Method getSysCtx = atClass.getDeclaredMethod("getSystemContext");
            getSysCtx.setAccessible(true);
            sysCtx = (Context) getSysCtx.invoke(at);
        } catch (Throwable t) { log("sysCtx falhou", t); }
        log("sysCtx=" + (sysCtx != null));

        try {
            Class<?> imClass = Class.forName("android.hardware.input.InputManager");
            Method getInst = imClass.getDeclaredMethod("getInstance");
            getInst.setAccessible(true);
            inputManager = getInst.invoke(null);
            injectInputEvent = imClass.getDeclaredMethod("injectInputEvent", InputEvent.class, int.class);
            injectInputEvent.setAccessible(true);
            setDisplayId = InputEvent.class.getDeclaredMethod("setDisplayId", int.class);
            setDisplayId.setAccessible(true);
        } catch (Throwable t) { log("inputManager falhou", t); }
        log("input=" + (injectInputEvent != null) + " setDisplayId=" + (setDisplayId != null));

        System.out.println("MIRRA_MOTOR_PRONTO " + PORTA_MOTOR);
        System.out.flush();

        new Thread(new Runnable() {
            @Override public void run() { prepararApk(); }
        }, "Mirra-PrepararApk").start();

        // Servidor numa thread; a thread principal fica no Looper (avisos do Android, ex.: área de transferência mudou)
        new Thread(new Runnable() {
            @Override
            public void run() {
                try {
                    // motor que se atualizou pela rede: o antigo pode ainda estar soltando a porta
                    ServerSocket srv = null;
                    for (int i = 0; srv == null; i++) {
                        try { srv = new ServerSocket(PORTA_MOTOR); }
                        catch (java.net.BindException e) { if (i >= 20) throw e; Thread.sleep(500); }
                    }
                    while (true) {
                        final Socket cli = srv.accept();
                        cli.setTcpNoDelay(true);
                        new Thread(new Runnable() {
                            @Override
                            public void run() {
                                atender(cli);
                            }
                        }, "Mirra-MotorCli").start();
                    }
                } catch (Throwable t) {
                    log("servidor do motor caiu", t);
                    System.exit(1);
                }
            }
        }, "Mirra-MotorSrv").start();
        Internet.iniciar();
        Looper.loop();
    }

    static final String PACOTE_APK = "com.finjackin.mirra";

    /** Usa o poder de shell do motor (o mesmo do Shizuku) para o app Mirra nunca ser freado pelo Android:
     *  fora da economia de bateria/soneca, sempre "ativo", liberado em segundo plano, e com permissão de religar a
     *  Depuração sem fio depois de reiniciar o celular (WRITE_SECURE_SETTINGS) e de ler notificações. */
    private static void prepararApk() {
        String[][] cmds = {
            {"cmd", "deviceidle", "whitelist", "+" + PACOTE_APK},
            {"cmd", "deviceidle", "whitelist", "+com.android.shell"}, // motor (uid shell) com rede mesmo em soneca: modo internet
            {"cmd", "appops", "set", PACOTE_APK, "RUN_ANY_IN_BACKGROUND", "allow"},
            {"cmd", "appops", "set", PACOTE_APK, "RUN_IN_BACKGROUND", "allow"},
            {"am", "set-standby-bucket", PACOTE_APK, "active"},
            {"pm", "grant", PACOTE_APK, "android.permission.WRITE_SECURE_SETTINGS"},
            {"pm", "grant", PACOTE_APK, "android.permission.POST_NOTIFICATIONS"},
            // Acesso às notificações (o mesmo que a pessoa ligaria em Configurações; Android 15+ bloqueia isso
            // para apps instalados fora da loja, mas o shell pode) e sem esconder códigos de verificação.
            {"cmd", "notification", "allow_listener", PACOTE_APK + "/" + PACOTE_APK + ".Notificacoes"},
            {"cmd", "appops", "set", PACOTE_APK, "RECEIVE_SENSITIVE_NOTIFICATIONS", "allow"},
        };
        for (String[] c : cmds) {
            try {
                String r = rodar(c);
                log("preparar apk: " + c[0] + " " + c[1] + " " + c[c.length - 1] + " -> " + (r.isEmpty() ? "ok" : r.replace('\n', ' ')));
            } catch (Throwable t) { log("preparar apk falhou: " + java.util.Arrays.toString(c) + ": " + t); }
        }
    }

    // ---- Área de transferência PC <-> celular (igual ao scrcpy: ClipboardManager comum se dizendo "shell") ----
    private static android.content.ClipboardManager clipboard;
    private static final java.util.List<DataOutputStream> clientesClip = new java.util.concurrent.CopyOnWriteArrayList<>();
    private static volatile String ultimoClip; // último texto trocado (evita eco PC -> celular -> PC)
    private static volatile String ultimoUriClip; // endereço da última imagem que o PC colocou aqui (evita eco)
    private static volatile String ultimaImgHash; // última imagem trocada (sha1)
    static final int MAX_CLIP = 512 * 1024;
    static final int MAX_IMG = 12 * 1024 * 1024;
    static final String AUTORIDADE_CLIP = "content://com.finjackin.mirra.clip/";

    private static synchronized android.content.ClipboardManager areaTransferencia() {
        if (clipboard != null || sysCtx == null) return clipboard;
        try {
            final Context ctx = contextoShell();
            android.content.ClipboardManager cm = (android.content.ClipboardManager) sysCtx.getSystemService(Context.CLIPBOARD_SERVICE);
            if (cm == null) { log("area de transferencia: servico ausente"); return null; }
            // O ClipboardManager manda o nome do pacote do mContext ("android"); o serviço exige o do uid (shell)
            java.lang.reflect.Field f = android.content.ClipboardManager.class.getDeclaredField("mContext");
            f.setAccessible(true);
            f.set(cm, ctx);
            cm.addPrimaryClipChangedListener(new android.content.ClipboardManager.OnPrimaryClipChangedListener() {
                @Override public void onPrimaryClipChanged() {
                    if (clientesClip.isEmpty()) return; // sem PC: nem lê (ler pode mostrar aviso no celular)
                    new Thread(new Runnable() { @Override public void run() { clipMudouNoCelular(); } }, "Mirra-Clip").start();
                }
            });
            clipboard = cm;
            log("area de transferencia: pronta");
        } catch (Throwable t) { log("area de transferencia falhou", t); }
        return clipboard;
    }

    private static void clipMudouNoCelular() {
        try {
            android.content.ClipData cd = clipboard.getPrimaryClip();
            if (cd == null || cd.getItemCount() == 0) return;
            android.content.ClipData.Item it = cd.getItemAt(0);
            android.content.ClipDescription desc = cd.getDescription();
            String mimeImg = null;
            if (desc != null) for (int i = 0; i < desc.getMimeTypeCount(); i++) {
                if (desc.getMimeType(i).startsWith("image/")) { mimeImg = desc.getMimeType(i); break; }
            }
            if (it.getUri() != null && mimeImg != null) { imagemMudouNoCelular(it.getUri(), mimeImg); return; }
            CharSequence cs = it.getText();
            if (cs == null) cs = it.coerceToText(contextoShell());
            if (cs == null) return;
            String txt = cs.toString();
            if (txt.isEmpty() || txt.length() > MAX_CLIP || txt.equals(ultimoClip)) return;
            ultimoClip = txt;
            enviarClip(("T " + Base64.encodeToString(txt.getBytes("UTF-8"), Base64.NO_WRAP) + "\n").getBytes("UTF-8"));
            log("area de transferencia: celular -> PC (" + txt.length() + " car.)");
        } catch (Throwable t) { log("ler area de transferencia falhou", t); }
    }

    private static void enviarClip(byte[] msg) {
        for (DataOutputStream o : clientesClip) {
            try { synchronized (o) { o.write(msg); o.flush(); } } catch (Throwable ignored) {}
        }
    }

    private static String sha1(byte[] b) {
        try {
            byte[] h = java.security.MessageDigest.getInstance("SHA-1").digest(b);
            StringBuilder sb = new StringBuilder();
            for (byte x : h) sb.append(String.format("%02x", x & 0xff));
            return sb.toString();
        } catch (Throwable t) { return String.valueOf(java.util.Arrays.hashCode(b)); }
    }

    /** Abre um arquivo de um ContentProvider direto, no próprio motor (o mesmo que o comando "content read/write"
     *  faz, mas sem abrir outro processo Java, que levava segundos): IActivityManager.getContentProviderExternal +
     *  IContentProvider.openFile como shell. A referência ao provedor é solta logo; o descritor continua valendo. */
    private static android.os.ParcelFileDescriptor abrirNoProvedor(android.net.Uri uri, String modo) throws Exception {
        Object am = Class.forName("android.app.ActivityManager").getMethod("getService").invoke(null);
        String aut = uri.getAuthority();
        android.os.IBinder token = new android.os.Binder();
        Method get = null;
        for (Method m : am.getClass().getMethods()) if (m.getName().equals("getContentProviderExternal")) { get = m; break; }
        if (get == null) throw new Exception("getContentProviderExternal ausente");
        Object holder = get.getParameterTypes().length >= 4 ? get.invoke(am, aut, 0, token, "*mirra*") : get.invoke(am, aut, 0, token);
        if (holder == null) throw new Exception("provedor nao encontrado: " + aut);
        try {
            Object prov = holder.getClass().getField("provider").get(holder);
            for (Method m : prov.getClass().getMethods()) {
                if (!m.getName().equals("openFile")) continue;
                Class<?>[] p = m.getParameterTypes();
                Object[] a = new Object[p.length];
                boolean depoisUri = false;
                int strings = 0;
                for (int i = 0; i < p.length; i++) {
                    if (p[i].getName().equals("android.content.AttributionSource"))
                        a[i] = new android.content.AttributionSource.Builder(android.os.Process.myUid()).setPackageName("com.android.shell").build();
                    else if (p[i] == android.net.Uri.class) { a[i] = uri; depoisUri = true; }
                    else if (p[i] == String.class) a[i] = depoisUri ? modo : (strings++ == 0 ? "com.android.shell" : null);
                }
                android.os.ParcelFileDescriptor fd = (android.os.ParcelFileDescriptor) m.invoke(prov, a);
                if (fd == null) throw new Exception("openFile devolveu nulo");
                return fd;
            }
            throw new Exception("openFile ausente");
        } finally {
            try {
                for (Method m : am.getClass().getMethods()) {
                    if (m.getName().equals("removeContentProviderExternalAsUser")) { m.invoke(am, aut, token, 0); break; }
                    if (m.getName().equals("removeContentProviderExternal")) { m.invoke(am, aut, token); break; }
                }
            } catch (Throwable ignored) {}
        }
    }

    /** ContentProvider.call direto no motor, como shell (mesmo caminho do abrirNoProvedor). */
    static android.os.Bundle chamarProvedor(String aut, String metodo, String arg, android.os.Bundle extras) throws Exception {
        Object am = Class.forName("android.app.ActivityManager").getMethod("getService").invoke(null);
        android.os.IBinder token = new android.os.Binder();
        Method get = null;
        for (Method m : am.getClass().getMethods()) if (m.getName().equals("getContentProviderExternal")) { get = m; break; }
        if (get == null) throw new Exception("getContentProviderExternal ausente");
        Object holder = get.getParameterTypes().length >= 4 ? get.invoke(am, aut, 0, token, "*mirra*") : get.invoke(am, aut, 0, token);
        if (holder == null) throw new Exception("provedor nao encontrado: " + aut);
        try {
            Object prov = holder.getClass().getField("provider").get(holder);
            for (Method m : prov.getClass().getMethods()) {
                if (!m.getName().equals("call")) continue;
                Class<?>[] p = m.getParameterTypes();
                int nStr = 0;
                boolean temAtrib = false;
                for (Class<?> c : p) { if (c == String.class) nStr++; if (c.getName().equals("android.content.AttributionSource")) temAtrib = true; }
                // Android 12+: (AttributionSource, autoridade, metodo, arg, Bundle); antes: (pacote, [tag,] autoridade, metodo, arg, Bundle).
                // O antigo call(pacote, metodo, arg, Bundle) também tem 3 textos, mas manda autoridade "unknown": pular.
                if (nStr == 3 && !temAtrib) continue;
                String[] strs = nStr == 3 ? new String[]{aut, metodo, arg}
                    : nStr == 4 ? new String[]{"com.android.shell", aut, metodo, arg}
                    : nStr == 5 ? new String[]{"com.android.shell", null, aut, metodo, arg} : null;
                if (strs == null) continue;
                Object[] a = new Object[p.length];
                int s = 0;
                for (int i = 0; i < p.length; i++) {
                    if (p[i].getName().equals("android.content.AttributionSource"))
                        a[i] = new android.content.AttributionSource.Builder(android.os.Process.myUid()).setPackageName("com.android.shell").build();
                    else if (p[i] == String.class) a[i] = strs[s++];
                    else if (p[i] == android.os.Bundle.class) a[i] = extras;
                }
                return (android.os.Bundle) m.invoke(prov, a);
            }
            throw new Exception("call ausente");
        } finally {
            try {
                for (Method m : am.getClass().getMethods()) {
                    if (m.getName().equals("removeContentProviderExternalAsUser")) { m.invoke(am, aut, token, 0); break; }
                    if (m.getName().equals("removeContentProviderExternal")) { m.invoke(am, aut, token); break; }
                }
            } catch (Throwable ignored) {}
        }
    }

    static final String AUTORIDADE_NOTIF = "com.finjackin.mirra.notif";

    /** NOTIF / MIDIA: liga o PC ao ouvinte de notificações ou aos players do APK (127.0.0.1:47910 com a senha do NotifProvider). */
    private static void sessaoNotif(final Socket cli, final BufferedReader brPc, final OutputStream outPc, final String canal) {
        Socket apk = null;
        try {
            android.os.Bundle r = chamarProvedor(AUTORIDADE_NOTIF, "senha", null, null);
            if (r == null || r.getString("senha") == null) throw new Exception("sem senha do provedor");
            log("notif: ouvinte " + (r.getBoolean("ouvinte") ? "ligado" : "ainda nao ligado"));
            for (int i = 0; i < 30 && apk == null; i++) {
                try { apk = new Socket("127.0.0.1", MirraService.PORTA); }
                catch (Throwable t) { try { Thread.sleep(200); } catch (InterruptedException e) { return; } }
            }
            if (apk == null) throw new Exception("servico do APK fora do ar");
            apk.setTcpNoDelay(true);
            final Socket apkF = apk;
            com.finjackin.mirra.Seguro.Canal cApk = conectarApp(apk);
            final OutputStream outApk = cApk.out;
            outApk.write((canal + "\n").getBytes("UTF-8"));
            outApk.flush();
            log(canal.toLowerCase() + ": PC conectado");
            new Thread(new Runnable() {
                @Override public void run() {
                    try {
                        String l;
                        while ((l = brPc.readLine()) != null) { outApk.write((l + "\n").getBytes("UTF-8")); outApk.flush(); }
                    } catch (Throwable ignored) {}
                    try { apkF.close(); } catch (Throwable ignored) {}
                }
            }, "Mirra-NotifPc").start();
            java.io.InputStream inApk = cApk.in;
            byte[] buf = new byte[65536];
            int n;
            while ((n = inApk.read(buf)) > 0) { outPc.write(buf, 0, n); outPc.flush(); }
        } catch (Throwable t) {
            log(canal + ": sessao falhou", t);
        } finally {
            log(canal + ": PC desconectado");
            if (apk != null) try { apk.close(); } catch (Throwable ignored) {}
            try { cli.close(); } catch (Throwable ignored) {}
        }
    }

    /** Tarefas raiz do pacote em outras telas vêm para a tela da janela (sem fechar o app: force-stop cancelaria
     *  os PendingIntents das notificações). Devolve quantas moveu. */
    private static int trazerTarefasDoPacote(String pkg, int displayId) {
        int movidas = 0;
        try {
            Object svc = Class.forName("android.app.ActivityTaskManager").getMethod("getService").invoke(null);
            java.util.List<?> lista = (java.util.List<?>) svc.getClass().getMethod("getAllRootTaskInfos").invoke(svc);
            if (lista == null) return 0;
            for (Object t : lista) {
                int tela = t.getClass().getField("displayId").getInt(t);
                if (tela == displayId) continue;
                boolean doPacote = false;
                for (String campo : new String[]{"baseActivity", "topActivity", "realActivity"}) {
                    try {
                        Object c = t.getClass().getField(campo).get(t);
                        if (c instanceof android.content.ComponentName && pkg.equals(((android.content.ComponentName) c).getPackageName())) doPacote = true;
                    } catch (NoSuchFieldException ignored) {}
                }
                if (!doPacote) continue;
                int id = -1;
                try { id = t.getClass().getField("taskId").getInt(t); } catch (NoSuchFieldException e) { id = t.getClass().getField("rootTaskId").getInt(t); }
                try {
                    svc.getClass().getMethod("moveRootTaskToDisplay", int.class, int.class).invoke(svc, id, displayId);
                    movidas++;
                    log("notif: tarefa " + id + " de " + pkg + " movida da tela " + tela + " para " + displayId);
                } catch (Throwable e) { log("notif: mover tarefa " + id + " falhou", e); }
            }
        } catch (Throwable t) { log("notif: listar tarefas falhou", t); }
        return movidas;
    }

    /** Abre o clique (idx -1) ou a ação idx da notificação na tela virtual da janela do app.
     *  Devolve false se não conseguiu (quem chamou abre o app normal). */
    static boolean abrirNotificacaoNaTela(String pkg, int displayId, String chaveB64, int idx) {
        try {
            android.os.Bundle ex = new android.os.Bundle();
            ex.putInt("idx", idx);
            android.os.Bundle r = chamarProvedor(AUTORIDADE_NOTIF, "pi", chaveB64, ex);
            if (r == null || r.getString("erro") != null) { log("notif: sem PendingIntent (" + (r == null ? "nulo" : r.getString("erro")) + ")"); return false; }
            r.setClassLoader(android.app.PendingIntent.class.getClassLoader());
            android.app.PendingIntent pi = r.getParcelable("pi");
            if (pi == null) return false;
            if (pkg == null) pkg = r.getString("pkg");
            trazerTarefasDoPacote(pkg, displayId);
            android.app.ActivityOptions op = android.app.ActivityOptions.makeBasic();
            op.setLaunchDisplayId(displayId);
            // Liberar abrir tela "em segundo plano" com o poder do shell (Android 14+ exige pedir explicitamente)
            try {
                int modo = 1; // MODE_BACKGROUND_ACTIVITY_START_ALLOWED
                try { modo = android.app.ActivityOptions.class.getField("MODE_BACKGROUND_ACTIVITY_START_ALLOW_ALWAYS").getInt(null); } catch (Throwable ignored) {}
                android.app.ActivityOptions.class.getMethod("setPendingIntentBackgroundActivityStartMode", int.class).invoke(op, modo);
            } catch (Throwable ignored) {}
            pi.send(contextoShell(), 0, null, null, null, null, op.toBundle());
            log("notif: PendingIntent enviado para a tela " + displayId + " (" + pkg + ", acao " + idx + ")");
            // Se o app teimou em abrir noutra tela (tarefa já existente), traz de volta
            try { Thread.sleep(1000); } catch (InterruptedException ignored) {}
            trazerTarefasDoPacote(pkg, displayId);
            return true;
        } catch (Throwable t) { log("notif: abrir na tela falhou", t); return false; }
    }

    private static byte[] lerAte(java.io.InputStream in, int max) throws Exception {
        java.io.ByteArrayOutputStream bo = new java.io.ByteArrayOutputStream(1 << 20);
        byte[] buf = new byte[262144];
        int n;
        while ((n = in.read(buf)) > 0) {
            if (bo.size() + n > max) return null;
            bo.write(buf, 0, n);
        }
        return bo.toByteArray();
    }

    // Imagem copiada no celular: lê direto do provedor (o shell recebeu a permissão de leitura do endereço ao pegar
    // a área de transferência; reserva: comando "content read") e manda PNG/JPEG ao PC (outros formatos viram PNG).
    private static void imagemMudouNoCelular(android.net.Uri uri, String mime) throws Exception {
        String u = uri.toString();
        if (u.equals(ultimoUriClip)) return; // fomos nós que colocamos (veio do PC)
        long t0 = System.nanoTime();
        byte[] img;
        try {
            java.io.InputStream in = new android.os.ParcelFileDescriptor.AutoCloseInputStream(abrirNoProvedor(uri, "r"));
            try { img = lerAte(in, MAX_IMG); } finally { in.close(); }
        } catch (Throwable t) {
            log("area de transferencia: leitura direta falhou (" + (t.getCause() != null ? t.getCause() : t) + "), usando content read");
            Process pr = Runtime.getRuntime().exec(new String[]{"content", "read", "--uri", u});
            pr.getOutputStream().close();
            try { img = lerAte(pr.getInputStream(), MAX_IMG); } finally { pr.destroy(); }
        }
        if (img == null) { log("area de transferencia: imagem do celular grande demais (> 12 MB), nao enviada"); return; }
        if (img.length == 0) { log("area de transferencia: nao consegui ler a imagem " + u + " (" + mime + ")"); return; }
        if (!mime.equals("image/png") && !mime.equals("image/jpeg")) {
            android.graphics.Bitmap bm = android.graphics.BitmapFactory.decodeByteArray(img, 0, img.length);
            if (bm == null) { log("area de transferencia: formato de imagem nao suportado: " + mime); return; }
            java.io.ByteArrayOutputStream png = new java.io.ByteArrayOutputStream();
            bm.compress(android.graphics.Bitmap.CompressFormat.PNG, 100, png);
            bm.recycle();
            img = png.toByteArray();
            mime = "image/png";
        }
        String h = sha1(img);
        if (h.equals(ultimaImgHash)) return;
        ultimaImgHash = h;
        enviarClip(("I " + mime + " " + Base64.encodeToString(img, Base64.NO_WRAP) + "\n").getBytes("UTF-8"));
        log("area de transferencia: imagem celular -> PC (" + mime + ", " + img.length / 1024 + " KB, " + (System.nanoTime() - t0) / 1000000 + " ms)");
    }

    // Imagem copiada no PC: grava direto no ClipProvider do APK (reserva: comando "content write") e põe o endereço na área.
    private static void colocarImagemDoPc(android.content.ClipboardManager cm, String mime, byte[] img) throws Exception {
        String h = sha1(img);
        if (h.equals(ultimaImgHash)) return;
        long t0 = System.nanoTime();
        String ext = mime.equals("image/jpeg") ? ".jpg" : mime.equals("image/gif") ? ".gif" : mime.equals("image/webp") ? ".webp" : mime.equals("image/bmp") ? ".bmp" : ".png";
        String nome = "pc_" + h.substring(0, 16) + Long.toHexString(System.nanoTime() & 0xffffffL) + ext;
        String u = AUTORIDADE_CLIP + nome;
        android.net.Uri uri = android.net.Uri.parse(u);
        try {
            java.io.OutputStream os = new android.os.ParcelFileDescriptor.AutoCloseOutputStream(abrirNoProvedor(uri, "w"));
            try { os.write(img); } finally { os.close(); }
        } catch (Throwable t) {
            log("area de transferencia: gravacao direta falhou (" + (t.getCause() != null ? t.getCause() : t) + "), usando content write");
            java.io.File tmp = new java.io.File("/data/local/tmp/mirra-clip.bin");
            java.io.FileOutputStream fo = new java.io.FileOutputStream(tmp);
            try { fo.write(img); } finally { fo.close(); }
            String r = rodar("sh", "-c", "content write --uri " + u + " < " + tmp.getAbsolutePath());
            tmp.delete();
            if (!r.isEmpty()) { log("area de transferencia: gravar imagem no app falhou: " + r.replace('\n', ' ')); return; }
        }
        ultimaImgHash = h;
        ultimoUriClip = u;
        android.content.ClipData cd = new android.content.ClipData(new android.content.ClipDescription("Mirra", new String[]{mime}),
            new android.content.ClipData.Item(uri));
        cm.setPrimaryClip(cd);
        log("area de transferencia: imagem PC -> celular (" + mime + ", " + img.length / 1024 + " KB, " + (System.nanoTime() - t0) / 1000000 + " ms)");
    }

    // CLIP: canal fixo nos dois sentidos; linha "T <base64 utf-8>" = texto, "I <mime> <base64>" = imagem
    private static void sessaoClip(Socket cli, BufferedReader br, DataOutputStream out) {
        android.content.ClipboardManager cm = areaTransferencia();
        if (cm == null) { try { cli.close(); } catch (Throwable ignored) {} return; }
        clientesClip.add(out);
        log("area de transferencia: PC conectado");
        try {
            String l;
            while ((l = br.readLine()) != null) {
                if (l.startsWith("I ")) {
                    int esp = l.indexOf(' ', 2);
                    if (esp < 0) continue;
                    String mime = l.substring(2, esp);
                    if (!mime.startsWith("image/")) continue;
                    byte[] img = Base64.decode(l.substring(esp + 1).trim(), Base64.NO_WRAP);
                    if (img.length == 0 || img.length > MAX_IMG) continue;
                    try { colocarImagemDoPc(cm, mime, img); } catch (Throwable t) { log("area de transferencia: imagem do PC falhou", t); }
                    continue;
                }
                if (!l.startsWith("T ")) continue;
                String txt = new String(Base64.decode(l.substring(2).trim(), Base64.NO_WRAP), "UTF-8");
                if (txt.isEmpty() || txt.length() > MAX_CLIP || txt.equals(ultimoClip)) continue;
                ultimoClip = txt;
                cm.setPrimaryClip(android.content.ClipData.newPlainText("Mirra", txt));
                log("area de transferencia: PC -> celular (" + txt.length() + " car.)");
            }
        } catch (Throwable t) {
            log("area de transferencia: canal caiu: " + t);
        } finally {
            clientesClip.remove(out);
            try { cli.close(); } catch (Throwable ignored) {}
        }
    }

    /** "larg alt fps dpi" da tela do celular agora: resolução escolhida nele (FHD+/WQHD+), densidade atual e a taxa
     *  de quadros do ajuste "Fluidez de movimento" (Samsung refresh_rate_mode: 0 = Padrão 60 Hz, 1 = Adaptável,
     *  2 = Alta; fóruns XDA). Fora da Samsung: peak_refresh_rate do AOSP; sem nada: a maior taxa da tela. */
    static String telaDoCelular() {
        int w = 1080, h = 2340, dpi = 450, fps = 60;
        try {
            android.hardware.display.DisplayManager dm = sysCtx != null
                ? (android.hardware.display.DisplayManager) sysCtx.getSystemService(android.content.Context.DISPLAY_SERVICE) : null;
            android.view.Display d = dm != null ? dm.getDisplay(0) : null;
            float maxHz = 60f;
            if (d != null) {
                android.view.Display.Mode m = d.getMode();
                w = m.getPhysicalWidth(); h = m.getPhysicalHeight();
                for (android.view.Display.Mode o : d.getSupportedModes())
                    if (o.getPhysicalWidth() == w && o.getPhysicalHeight() == h) maxHz = Math.max(maxHz, o.getRefreshRate());
                android.util.DisplayMetrics dmx = new android.util.DisplayMetrics();
                d.getRealMetrics(dmx);
                if (dmx.densityDpi > 0) dpi = dmx.densityDpi;
                if (dmx.widthPixels > 0 && dmx.heightPixels > 0) { w = dmx.widthPixels; h = dmx.heightPixels; }
            }
            fps = Math.round(maxHz);
            String modo = lerAjuste("secure", "refresh_rate_mode");
            if (modo != null) { if (modo.equals("0")) fps = 60; }
            else {
                String pico = lerAjuste("system", "peak_refresh_rate");
                try { float p = Float.parseFloat(pico); if (p >= 24) fps = Math.min(fps, Math.round(p)); } catch (Throwable ignored) {}
            }
            if (w > h) { int t = w; w = h; h = t; }
        } catch (Throwable t) { log("tela do celular falhou", t); }
        return w + " " + h + " " + fps + " " + dpi;
    }

    static String lerAjuste(String tabela, String chave) {
        try {
            Process p = Runtime.getRuntime().exec(new String[] { "settings", "get", tabela, chave });
            BufferedReader r = new BufferedReader(new InputStreamReader(p.getInputStream()));
            String v = r.readLine();
            p.waitFor();
            return v == null || v.trim().isEmpty() || v.trim().equals("null") ? null : v.trim();
        } catch (Throwable t) { return null; }
    }

    /** Chaves dos PCs pareados (guardadas no app, lidas pelo provedor) e a local (app <-> motor). */
    private static volatile String celId;
    private static volatile long ultimaRecusa;
    static final com.finjackin.mirra.Seguro.Chaves CHAVES = new com.finjackin.mirra.Seguro.Chaves() {
        @Override public byte[] chave(String pcId) {
            try {
                if ("local".equals(pcId)) {
                    android.os.Bundle r = chamarProvedor(AUTORIDADE_NOTIF, "senha", null, null);
                    String s = r == null ? null : r.getString("senha");
                    return s == null ? null : com.finjackin.mirra.Seguro.chaveLocal(s);
                }
                android.os.Bundle r = chamarProvedor(com.finjackin.mirra.Pareamento.AUTORIDADE, "chave", pcId, null);
                String h = r == null ? null : r.getString("chave");
                return h == null ? null : com.finjackin.mirra.Seguro.deHex(h);
            } catch (Throwable t) { log("chave do PC " + pcId, t); return null; }
        }
        @Override public String celId() {
            if (celId == null) try {
                android.os.Bundle r = chamarProvedor(com.finjackin.mirra.Pareamento.AUTORIDADE, "id", null, null);
                if (r != null) celId = r.getString("id");
            } catch (Throwable t) { log("id do celular", t); }
            return celId != null ? celId : "0";
        }
    };
    /** Canal cifrado de cada ligação (a sessão de vídeo tira dele a chave do UDP). */
    static final java.util.Map<Socket, com.finjackin.mirra.Seguro.Canal> canais =
        java.util.Collections.synchronizedMap(new java.util.WeakHashMap<Socket, com.finjackin.mirra.Seguro.Canal>());

    /** Ligação local cifrada com o app (porta 47910). */
    static com.finjackin.mirra.Seguro.Canal conectarApp(Socket s) throws Exception {
        byte[] k = CHAVES.chave("local");
        if (k == null) throw new Exception("sem senha local do provedor");
        return com.finjackin.mirra.Seguro.conectar(s, "local", k);
    }

    private static boolean primeiraBateria = true;

    static void liberarMemoria() {
        new Thread(new Runnable() { @Override public void run() {
            try { Thread.sleep(500); System.gc(); System.runFinalization(); System.gc(); } catch (Throwable ignored) {}
        }}, "mirra-gc").start();
    }

    private static void atender(Socket cli) {
        try {
            // Só PCs pareados (QR code ou cabo) e o app daqui (pcId "local"); tudo cifrado daqui em diante
            com.finjackin.mirra.Seguro.Canal canal;
            try { canal = com.finjackin.mirra.Seguro.aceitar(cli, CHAVES); }
            catch (Throwable t) {
                // PC não pareado tenta de novo a cada 3 s: no máximo uma linha por minuto
                long agora = System.currentTimeMillis();
                if (agora - ultimaRecusa > 60000) { ultimaRecusa = agora; log("ligacao recusada de " + cli.getInetAddress() + ": " + t.getMessage()); }
                cli.close();
                return;
            }
            if (canal == null) { cli.close(); return; } // PING
            canais.put(cli, canal);
            BufferedReader br = new BufferedReader(new InputStreamReader(canal.in, "UTF-8"));
            OutputStream out = canal.out;
            String linha = br.readLine();
            if (linha == null) { cli.close(); return; }
            linha = linha.trim();
            if (linha.equals("INFO")) {
                String mod = Build.MODEL != null ? Build.MODEL.replace("\"", "") : "Android";
                String json = sysCtx != null
                    ? MirraService.montarInfo(sysCtx)
                    : "{\"modelo\":\"" + mod + "\",\"bateria\":85,\"temp\":32,\"motor\":true}";
                out.write((json + "\n").getBytes("UTF-8"));
                out.flush();
                cli.close();
                return;
            }
            if (linha.equals("CAMERAS")) { // teste sem ligar câmera: lista e lê as características (o caminho da webcam)
                StringBuilder sb = new StringBuilder();
                try {
                    android.hardware.camera2.CameraManager cm = Controles.cameras();
                    for (String id : cm.getCameraIdList()) {
                        android.hardware.camera2.CameraCharacteristics c = cm.getCameraCharacteristics(id);
                        sb.append("id ").append(id).append(" lado ").append(c.get(android.hardware.camera2.CameraCharacteristics.LENS_FACING))
                          .append(" giro ").append(c.get(android.hardware.camera2.CameraCharacteristics.SENSOR_ORIENTATION)).append("; ");
                    }
                } catch (Throwable t) { sb.append("ERRO ").append(t); log("CAMERAS", t); }
                out.write((sb + "\n").getBytes("UTF-8"));
                out.flush();
                cli.close();
                return;
            }
            if (linha.startsWith("LOG ")) { // diagnóstico sem adb: LOG n [trecho] -> últimas n linhas do registro (com o trecho)
                String[] a = linha.split(" ", 3);
                int n = 80;
                try { n = Math.max(1, Math.min(2000, Integer.parseInt(a[1]))); } catch (Throwable ignored) {}
                String filtro = a.length > 2 ? a[2].toLowerCase() : null;
                java.util.ArrayDeque<String> fila = new java.util.ArrayDeque<String>();
                try (BufferedReader lr = new BufferedReader(new java.io.FileReader("/data/local/tmp/mirra-motor.log"))) {
                    String l;
                    while ((l = lr.readLine()) != null) {
                        if (filtro != null && !l.toLowerCase().contains(filtro)) continue;
                        fila.addLast(l);
                        if (fila.size() > n) fila.removeFirst();
                    }
                } catch (Throwable t) { fila.addLast("erro: " + t); }
                StringBuilder sb = new StringBuilder();
                for (String l : fila) sb.append(l).append((char) 0x2028); // uma linha só: o PC lê até o \n
                sb.append('\n');
                out.write(sb.toString().getBytes("UTF-8"));
                out.flush();
                cli.close();
                return;
            }
            if ((linha.equals("APPS") || linha.startsWith("APPS ") || linha.equals("LISTA")) && sysCtx != null) {
                int tam = 48;
                if (linha.equals("LISTA")) tam = 0;
                else if (linha.startsWith("APPS ")) {
                    try { tam = Math.max(16, Math.min(256, Integer.parseInt(linha.substring(5).trim()))); } catch (Throwable ignored) {}
                }
                MirraService.enviarApps(sysCtx, out, tam);
                cli.close();
                liberarMemoria(); // os ícones abriram o APK de cada app (~80 MB mapeados): solta logo

                return;
            }
            if (linha.startsWith("INTERNET ")) {
                out.write((Internet.parear(linha) + "\n").getBytes("UTF-8"));
                out.flush();
                cli.close();
                return;
            }
            if (linha.startsWith("TUNEL ")) { // teste sem Worker: oferta pela rede local, resposta na mesma linha
                String r = Internet.atenderOferta(linha.substring(6));
                out.write(((r == null ? "ERRO" : r) + "\n").getBytes("UTF-8"));
                out.flush();
                cli.close();
                return;
            }
            if (linha.startsWith("MUDOU ") && sysCtx != null) { // MUDOU seq -> "OK seqAtual nPacotes bootMinuto" (getChangedPackages: barato)
                String r;
                try {
                    long desde = Long.parseLong(linha.substring(6).trim());
                    android.content.pm.ChangedPackages c = sysCtx.getPackageManager().getChangedPackages((int) Math.max(0, desde));
                    long boot = (System.currentTimeMillis() - android.os.SystemClock.elapsedRealtime()) / 60000;
                    r = "OK " + (c == null ? Math.max(0, desde) : c.getSequenceNumber()) + " " + (c == null ? 0 : c.getPackageNames().size()) + " " + boot;
                } catch (Throwable t) { r = "ERRO " + t; }
                out.write((r + "\n").getBytes("UTF-8"));
                out.flush();
                cli.close();
                return;
            }
            if (linha.startsWith("AUTOINICIO ")) { // AUTOINICIO 1|0|? -> "OK ligado" / "ERRO ..." (ele liga nos Ajustes)
                String r;
                try { r = autoinicio(linha.substring(11).trim()); } catch (Throwable t) { r = "ERRO " + t; log("autoinicio", t); }
                out.write((r + "\n").getBytes("UTF-8"));
                out.flush();
                cli.close();
                return;
            }
            if ((linha.startsWith("CHIP ") || linha.startsWith("ONDA ")) && sysCtx != null) { // selo de carregando: CHIP u claro -> "chave png"; ONDA u quadros -> "webp"
                String[] a = linha.split(" ");
                String r;
                try {
                    float u = Math.max(0.5f, Math.min(8f, Float.parseFloat(a[1])));
                    if (a[0].equals("CHIP")) {
                        com.finjackin.mirra.BateriaIcone.Estado e = com.finjackin.mirra.BateriaIcone.ler(sysCtx);
                        android.graphics.Bitmap b = com.finjackin.mirra.BateriaIcone.chipConteudo(Math.max(0, e.nivel), u, a.length > 2 && a[2].equals("1"));
                        java.io.ByteArrayOutputStream bo = new java.io.ByteArrayOutputStream();
                        b.compress(android.graphics.Bitmap.CompressFormat.PNG, 100, bo);
                        r = e.chave() + " " + android.util.Base64.encodeToString(bo.toByteArray(), android.util.Base64.NO_WRAP);
                    } else {
                        byte[] w = com.finjackin.mirra.BateriaIcone.onda(u, Math.max(1, Math.min(300, Integer.parseInt(a[2]))));
                        r = w == null ? "ERRO " + com.finjackin.mirra.BateriaIcone.erroOnda : android.util.Base64.encodeToString(w, android.util.Base64.NO_WRAP);
                    }
                } catch (Throwable t) { r = "ERRO " + t; log("chip: " + t); }
                out.write((r + "\n").getBytes("UTF-8"));
                out.flush();
                cli.close();
                return;
            }
            if (linha.startsWith("BATERIA ") && sysCtx != null) { // BATERIA maxW maxH claro(0/1) [simples] -> "chave png-base64" (bateria do One UI desenhada aqui)
                String[] a = linha.split(" ");
                String r;
                long t0 = System.currentTimeMillis();
                try {
                    int w = Math.max(8, Math.min(512, Integer.parseInt(a[1]))), h = Math.max(8, Math.min(256, Integer.parseInt(a[2])));
                    boolean claroB = a.length > 3 && a[3].equals("1");
                    if (a.length > 4 && a[4].equals("bandeja")) // BATERIA t t claro bandeja quadros -> faixa de quadros t x t
                        r = com.finjackin.mirra.BateriaIcone.ler(sysCtx).chave() + " " + com.finjackin.mirra.BateriaIcone.pngBandeja(sysCtx, Math.min(w, 256), claroB, a.length > 5 && !a[5].equals("raio") ? Integer.parseInt(a[5]) : 1, a.length > 5 && a[5].equals("raio"));
                    else
                        r = com.finjackin.mirra.BateriaIcone.ler(sysCtx).chave() + " " + com.finjackin.mirra.BateriaIcone.png(sysCtx, w, h, claroB, a.length > 4 && a[4].equals("simples"));
                } catch (Throwable t) { r = "ERRO " + t; log("bateria: " + t); }
                if (primeiraBateria) { primeiraBateria = false; log("bateria: desenho " + linha.substring(8) + " em " + (System.currentTimeMillis() - t0) + " ms, " + r.length() + " letras " + com.finjackin.mirra.BateriaIcone.erroFonte + com.finjackin.mirra.BateriaIcone.erroLer); }
                out.write((r + "\n").getBytes("UTF-8"));
                out.flush();
                cli.close();
                return;
            }
            if (linha.equals("SOMPC")) { // som do PC no celular: depois do "OK", PCM cru (o PC espera o OK antes de mandar)
                // marca EF (voz): o pouco que o celular manda de volta (confirmações do TCP) vai na fila de voz do Wi-Fi
                try { cli.setTrafficClass(0xB8); cli.setTcpNoDelay(true); } catch (Throwable ignored) {}
                android.os.IBinder wBaixa = travarWifi(4), wAlto = travarWifi(3); // Wi-Fi sem economia enquanto toca
                try { SomPc.tocar(canal.in, out); } catch (Throwable t) { log("sompc", t); }
                finally { soltarWifi(wBaixa); soltarWifi(wAlto); }
                cli.close();
                return;
            }
            if (Controles.atende(linha) && sysCtx != null) {
                Controles.atender(linha, br, out);
                cli.close();
                return;
            }
            if (linha.equals("TELA")) {
                out.write((telaDoCelular() + "\n").getBytes("UTF-8"));
                out.flush();
                cli.close();
                return;
            }
            if (linha.startsWith("ABRIR ")) {
                sessaoApp(linha, cli, br, new DataOutputStream(out));
                return;
            }
            if (linha.startsWith("RETOMAR ")) {
                retomarSessao(linha.substring(8).trim(), cli, br, new DataOutputStream(out));
                return;
            }
            if (linha.equals("CLIP")) {
                sessaoClip(cli, br, new DataOutputStream(out));
                return;
            }
            if (linha.equals("NOTIF") || linha.equals("MIDIA")) {
                sessaoNotif(cli, br, out, linha);
                return;
            }
            cli.close();
        } catch (Throwable t) {
            try { cli.close(); } catch (Throwable ignored) {}
        }
    }

    /** Envio da sessão por uma thread só: som sempre passa na frente do vídeo e a gravação de som nunca espera a rede
     *  (antes som e vídeo disputavam o socket e o som esperava cada quadro grande sair). */
    static final class Envio implements Runnable {
        final DataOutputStream out;
        final java.util.ArrayDeque<byte[]> som = new java.util.ArrayDeque<>();
        final java.util.ArrayDeque<byte[]> video = new java.util.ArrayDeque<>();
        final java.util.ArrayDeque<Boolean> videoConfig = new java.util.ArrayDeque<>();
        long bytesVideo;
        boolean fechado;

        Envio(DataOutputStream out) { this.out = out; }

        synchronized void som(byte[] pcm, int n) {
            byte[] p = ByteBuffer.allocate(5 + n).put((byte) 2).putInt(n).put(pcm, 0, n).array(); // 2 = áudio PCM
            if (som.size() >= 100) som.pollFirst(); // rede parada 1 s: guarda só o último segundo
            som.addLast(p);
            notifyAll();
        }

        synchronized void video(byte[] dados, int n, long pts, boolean config) {
            byte[] p = ByteBuffer.allocate(13 + n).put((byte) 1).putInt(n).putLong(pts).put(dados, 0, n).array(); // 1 = H.264
            video.addLast(p); videoConfig.addLast(config);
            bytesVideo += p.length;
            notifyAll();
        }

        synchronized long bytesVideoPendentes() { return bytesVideo; }

        /** Rede engasgou: descarta quadros ainda não enviados (menos SPS/PPS) e espera o próximo quadro-chave. */
        synchronized void descartarVideo() {
            java.util.ArrayDeque<byte[]> fica = new java.util.ArrayDeque<>();
            while (!video.isEmpty()) {
                byte[] p = video.pollFirst();
                if (videoConfig.pollFirst()) fica.addLast(p); else bytesVideo -= p.length;
            }
            for (byte[] p : fica) { video.addLast(p); videoConfig.addLast(true); }
        }

        synchronized void fechar() { fechado = true; notifyAll(); }

        @Override public void run() {
            try {
                while (true) {
                    byte[] p; boolean vazio;
                    synchronized (this) {
                        while (!fechado && som.isEmpty() && video.isEmpty()) wait();
                        if (fechado) return;
                        if (!som.isEmpty()) p = som.pollFirst();
                        else { p = video.pollFirst(); videoConfig.pollFirst(); bytesVideo -= p.length; }
                        vazio = som.isEmpty() && video.isEmpty();
                    }
                    synchronized (out) {
                        out.write(p);
                        if (vazio) out.flush();
                    }
                }
            } catch (Throwable t) {
                synchronized (this) { fechado = true; }
            }
        }
    }

    /** Ligação de uma sessão com o PC (um socket TCP + UDP opcional). A sessão troca de ligação sem fechar o app
     *  (cabo <-> Wi-Fi <-> internet): o PC abre outra e manda RETOMAR <token>; a velha é fechada. */
    static final class Elo {
        final Socket cli;
        final BufferedReader br;
        final DataOutputStream out;
        final Envio envio;
        VideoUdp udp;
        volatile boolean morto;

        Elo(Socket cli, BufferedReader br, DataOutputStream out) { this.cli = cli; this.br = br; this.out = out; envio = new Envio(out); }

        boolean vivo() { return !morto && !envio.fechado && !cli.isClosed(); }

        void fechar() {
            morto = true;
            envio.fechar();
            if (udp != null) udp.fechar();
            try { cli.close(); } catch (Throwable ignored) {}
        }
    }

    /** Sessão de um app: sobrevive à queda da ligação por até ORFA_MAX_MS (app, tela virtual e codificador continuam). */
    static final class Sessao {
        final long token;
        final String pkg;
        volatile Elo elo;
        volatile boolean trocou;       // ligação nova: o laço do vídeo pede quadro-chave
        volatile int rotacao;
        volatile byte[] config;        // SPS/PPS (vai na frente numa ligação nova por TCP)
        volatile MediaCodec codec;
        volatile int[] tela;           // {displayId} quando a tela virtual existe (espelho: 0, a tela física)
        volatile boolean espelho;      // "@tela": espelhamento da tela inteira
        volatile Webcam webcam;        // "@camera": webcam com enquadramento automático
        volatile float ex = 1f, ey = 1f; // espelho: tela virtual -> coordenadas da tela física
        final boolean[] vivo = new boolean[]{true};
        // TAMANHO w h dpi bitrate (tela cheia no PC): a thread de entradas guarda aqui e o laço principal troca o codificador
        final java.util.concurrent.atomic.AtomicReference<int[]> pedidoTamanho = new java.util.concurrent.atomic.AtomicReference<int[]>();

        Sessao(long token, String pkg) { this.token = token; this.pkg = pkg; }

        void som(byte[] pcm, int n) { Elo e = elo; if (e != null && e.vivo()) e.envio.som(pcm, n); }

        /** Pacote de controle na ligação atual (rotação, app saiu, sinal de vida). */
        void controle(int tipo, byte[] dados) {
            Elo e = elo;
            if (e == null || !e.vivo()) return;
            try {
                synchronized (e.out) { e.out.writeByte(tipo); e.out.writeInt(dados.length); e.out.write(dados); e.out.flush(); }
            } catch (Throwable t) { e.morto = true; }
        }
    }

    static final java.util.Map<Long, Sessao> sessoes = new java.util.concurrent.ConcurrentHashMap<>();
    static final long ORFA_MAX_MS = 45_000; // sem PC por mais que isso: a sessão acaba (app sai da tela virtual)
    static final java.security.SecureRandom sorteio = new java.security.SecureRandom();

    /** Monta a ligação: Wi-Fi/internet ganham oferta de vídeo UDP+FEC (pacote 5); cabo (loopback) fica só no TCP. */
    private static Elo novoElo(Socket cli, BufferedReader br, DataOutputStream out, String pkg) {
        Elo e = new Elo(cli, br, out);
        if (!cli.getInetAddress().isLoopbackAddress()) {
            try {
                com.finjackin.mirra.Seguro.Canal cn = canais.get(cli);
                if (cn == null) throw new IllegalStateException("ligacao sem canal cifrado");
                final VideoUdp u = new VideoUdp(cli.getInetAddress(), pkg, cn);
                new Thread(u, "Mirra-UdpRx-" + pkg).start();
                new Thread(new Runnable() { @Override public void run() { u.lacoEnvio(); } }, "Mirra-UdpTx-" + pkg).start();
                new Thread(new Runnable() { @Override public void run() { u.lacoVazao(); } }, "Mirra-UdpVazao-" + pkg).start();
                byte[] t5 = ByteBuffer.allocate(13).put((byte) 5).putInt(8).putShort((short) u.porta()).putInt(u.token)
                    .putShort((short) u.portaResgate()).array();
                synchronized (out) { out.write(t5); out.flush(); }
                e.udp = u;
                log("sessao " + pkg + ": udp oferecido na porta " + u.porta());
            } catch (Throwable t) { log("sessao " + pkg + ": udp indisponivel: " + t); }
        }
        // Buffer do kernel pequeno: senão o Linux aceita segundos de vídeo de uma vez e o som fica preso atrás dele
        try { cli.setSendBufferSize(256 * 1024); } catch (Throwable ignored) {}
        // DSCP AF41 (0x88): o Wi-Fi (WMM) põe os pacotes na fila de VÍDEO, na frente do tráfego comum do celular
        try { cli.setTrafficClass(0x88); } catch (Throwable ignored) {}
        new Thread(e.envio, "Mirra-Envio-" + pkg).start();
        return e;
    }

    private static void iniciarEntradas(final Elo e, final Sessao s, final int displayId) {
        new Thread(new Runnable() {
            @Override public void run() { lerEntradas(e, s, displayId); }
        }, "Mirra-Input-" + s.pkg).start();
    }

    // RETOMAR <token hex>: o PC achou outro caminho (ou o antigo caiu) e continua a mesma sessão por esta ligação.
    private static void retomarSessao(String tokHex, Socket cli, BufferedReader br, DataOutputStream out) {
        Sessao s = null;
        try { s = sessoes.get(Long.parseUnsignedLong(tokHex, 16)); } catch (Throwable ignored) {}
        if (s == null || s.tela == null) {
            log("retomar " + tokHex + ": sessao nao existe mais");
            try { synchronized (out) { out.writeByte(3); out.writeInt(1); out.writeByte(0); out.flush(); } } catch (Throwable ignored) {}
            try { cli.close(); } catch (Throwable ignored) {}
            return;
        }
        // Confirmação (tipo 8 com o token) é sempre o 1º pacote: o PC só adota a ligação depois de lê-la
        try { synchronized (out) { out.writeByte(8); out.writeInt(8); out.writeLong(s.token); out.flush(); } }
        catch (Throwable t) { try { cli.close(); } catch (Throwable ignored) {} return; }
        Elo novo = novoElo(cli, br, out, s.pkg);
        try { synchronized (out) { out.writeByte(4); out.writeInt(1); out.writeByte(s.rotacao); out.flush(); } }
        catch (Throwable t) { novo.fechar(); return; }
        byte[] cfg = s.config;
        if (cfg != null) {
            if (novo.udp != null) novo.udp.guardarConfig(cfg, cfg.length);
            novo.envio.video(cfg, cfg.length, 0, true);
        }
        if (novo.udp != null) novo.udp.codec = s.codec;
        Elo velho = s.elo;
        boolean troca = velho != null && velho.vivo();
        s.elo = novo;
        s.trocou = true;
        if (velho != null) velho.fechar();
        log("sessao " + s.pkg + ": retomada por " + cli.getInetAddress().getHostAddress() + (troca ? " (troca sem queda)" : " (depois de queda)"));
        iniciarEntradas(novo, s, s.tela[0]);
    }

    /** Pede ao Wi-Fi do celular modo de baixa latência/alto desempenho enquanto a sessão existir (sem economia de
     *  energia entre pacotes). Chama IWifiManager direto como shell; se o aparelho recusar, só registra no log. */
    private static Object wifiManager() throws Exception {
        android.os.IBinder b = (android.os.IBinder) Class.forName("android.os.ServiceManager").getMethod("getService", String.class).invoke(null, "wifi");
        return Class.forName("android.net.wifi.IWifiManager$Stub").getMethod("asInterface", android.os.IBinder.class).invoke(null, b);
    }

    static android.os.IBinder travarWifi(int modo) {
        try {
            Object wifi = wifiManager();
            android.os.IBinder token = new android.os.Binder();
            for (Method m : wifi.getClass().getMethods()) {
                if (!m.getName().equals("acquireWifiLock")) continue;
                Class<?>[] tipos = m.getParameterTypes();
                Object[] args = new Object[tipos.length];
                int strings = 0;
                for (int i = 0; i < tipos.length; i++) {
                    if (tipos[i] == android.os.IBinder.class) args[i] = token;
                    else if (tipos[i] == int.class) args[i] = modo;
                    else if (tipos[i] == String.class) args[i] = strings++ == 0 ? "Mirra" : "com.android.shell";
                    else if (tipos[i] == android.os.Bundle.class) args[i] = new android.os.Bundle();
                    else if (tipos[i] == boolean.class) args[i] = false;
                    else args[i] = null; // WorkSource
                }
                Object r = m.invoke(wifi, args);
                log("wifi trava modo " + modo + ": " + r);
                return Boolean.FALSE.equals(r) ? null : token;
            }
            log("wifi trava: acquireWifiLock nao encontrado");
        } catch (Throwable t) {
            log("wifi trava modo " + modo + " recusada: " + (t.getCause() != null ? t.getCause() : t));
        }
        return null;
    }

    static void soltarWifi(android.os.IBinder token) {
        if (token == null) return;
        try {
            Object wifi = wifiManager();
            for (Method m : wifi.getClass().getMethods()) {
                if (!m.getName().equals("releaseWifiLock")) continue;
                Object[] args = new Object[m.getParameterTypes().length];
                args[0] = token;
                m.invoke(wifi, args);
                return;
            }
        } catch (Throwable ignored) {}
    }

    private static void pedirChave(MediaCodec codec) {
        android.os.Bundle pb = new android.os.Bundle();
        pb.putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0);
        codec.setParameters(pb);
    }

    /** Codificador H.264 com os extras de baixa latência; se recusar, tenta sem eles e depois sem CBR (fmt fica com o que valeu). */
    private static MediaCodec criarCodificador(MediaFormat fmt, String pkg) throws Exception {
        MediaCodec codec = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC);
        try {
            codec.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
            log("sessao " + pkg + ": codificador " + codec.getName() + " " + fmt);
            return codec;
        } catch (Throwable semExtras) {
            log("sessao " + pkg + ": extras recusados (" + semExtras + "), tentando sem eles");
            codec.release();
        }
        fmt.removeKey("vendor.qti-ext-enc-low-latency.enable");
        fmt.removeKey(MediaFormat.KEY_OPERATING_RATE);
        fmt.removeKey(MediaFormat.KEY_PROFILE);
        fmt.removeKey(MediaFormat.KEY_LEVEL);
        codec = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC);
        try {
            codec.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
            return codec;
        } catch (Throwable semCbr) {
            log("sessao " + pkg + ": CBR recusado (" + semCbr + "), usando taxa variavel");
            codec.release();
        }
        fmt.removeKey(MediaFormat.KEY_BITRATE_MODE);
        codec = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC);
        codec.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
        return codec;
    }

    /** Maior tamanho com a mesma proporção que o codificador aceita a esse fps (lados pares). */
    private static int[] tamanhoAceito(MediaCodec codec, int w, int h, int fps) {
        try {
            MediaCodecInfo.VideoCapabilities vc = codec.getCodecInfo().getCapabilitiesForType(MediaFormat.MIMETYPE_VIDEO_AVC).getVideoCapabilities();
            for (double f = 1.0; f > 0.2; f -= 0.05) {
                int a = ((int) Math.round(w * f)) & ~1, b = ((int) Math.round(h * f)) & ~1;
                if (vc.areSizeAndRateSupported(a, b, fps)) return new int[]{a, b};
            }
        } catch (Throwable t) { log("tamanhoAceito: " + t); }
        return new int[]{w & ~1, h & ~1};
    }

    // ABRIR <pkg> <w> <h> <dpi> <bitrate> <fps> <som>
    private static void sessaoApp(String cmd, final Socket cli, BufferedReader br, final DataOutputStream out) {
        String[] p = cmd.split("\\s+");
        if (p.length < 7) {
            try { cli.close(); } catch (Throwable ignored) {}
            return;
        }
        final String pkg = p[1];
        int w = Integer.parseInt(p[2]);
        int h = Integer.parseInt(p[3]);
        final int dpi = Integer.parseInt(p[4]);
        final int bitrate = Integer.parseInt(p[5]);
        final int fps = Integer.parseInt(p[6]);
        // 0 = sem som no PC, 1 = só no PC (some do celular), 2 = PC e celular
        // Espelho: bits extras 4 = apagar a tela física, 8 = bloquear o celular ao fechar (senão acende)
        final int modoBits = p.length >= 8 ? Integer.parseInt(p[7]) : 0;
        final int modoSom = modoBits & 3;
        // Aberto por uma notificação no PC: <chave b64> <ação (-1 = clique)>
        final String notifChave = p.length >= 10 && !p[8].equals("-") ? p[8] : null;
        int notifIdx = -1;
        try { if (notifChave != null) notifIdx = Integer.parseInt(p[9]); } catch (Throwable ignored) {}

        MediaCodec codec = null;
        ControleTaxa controle = null;
        Surface surface = null;
        VirtualDisplay vd = null;
        final Object[] capturaSom = new Object[3]; // [0] AudioRecord, [1] AudioPolicy, [2] uid na zona de foco do PC
        int nQuadros = 0;
        int idSessao = -1;
        android.os.IBinder wifiBaixaLat = null, wifiAltoDesemp = null;
        // Sessão com token: se a ligação cair ou o PC achar caminho melhor (cabo), ele manda RETOMAR <token> por outra
        // ligação e tudo continua (app, tela virtual e codificador não fecham).
        long tk;
        do { tk = sorteio.nextLong(); } while (tk == 0 || sessoes.containsKey(tk));
        final Sessao s = new Sessao(tk, pkg);
        final boolean[] vivo = s.vivo;
        // Espelhamento (pacote "@tela"): tela virtual espelho da tela física, entradas vão para a tela 0
        final boolean espelho = pkg.equals("@tela");
        s.espelho = espelho;
        // Webcam ("@camera"): sem tela virtual; a câmera desenha (recortada pelo enquadramento) no codificador.
        // Bit 16 do modo = câmera traseira.
        final boolean camera = pkg.equals("@camera");
        Webcam webcam = null;
        android.os.PowerManager.WakeLock travaEspelho = null;
        boolean apagouTela = false;
        final boolean espApagar = espelho && (modoBits & 4) != 0, espBloquear = espelho && (modoBits & 8) != 0;
        if (espelho) {
            int[] tf = Espelho.telaFisica();
            if (tf != null && (tf[0] > tf[1]) != (w > h)) { int t = w; w = h; h = t; } // celular deitado agora
        }

        try {
            // Wi-Fi direto (não pelo adb/cabo): novoElo oferece vídeo por UDP+FEC (pacote 5); o PC manda um olá para
            // essa porta e só então o vídeo passa para UDP (senão continua no TCP).
            synchronized (out) { out.writeByte(8); out.writeInt(8); out.writeLong(s.token); out.flush(); } // 8 = token da sessão (sempre o 1º pacote)
            s.elo = novoElo(cli, br, out, pkg);
            sessoes.put(s.token, s);
            wifiBaixaLat = travarWifi(4);   // WIFI_MODE_FULL_LOW_LATENCY
            wifiAltoDesemp = travarWifi(3); // WIFI_MODE_FULL_HIGH_PERF
            VideoUdp udp = s.elo.udp;

            MediaFormat fmt = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, w, h);
            fmt.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface);
            fmt.setInteger(MediaFormat.KEY_BIT_RATE, bitrate);
            fmt.setInteger(MediaFormat.KEY_FRAME_RATE, fps);
            // Quadro-chave a cada 10 s (igual ao scrcpy): quadros-chave são 10-20x maiores e a cada 1 s engasgavam o
            // Wi-Fi. Se a rede atrasar, um quadro-chave é pedido na hora (PARAMETER_KEY_REQUEST_SYNC_FRAME).
            // Por UDP o PC pede quadro-chave quando perde algo, então o periódico vira só seguro (60 s): cada um tem
            // ~300 KB e leva 20-30 ms para cruzar o Wi-Fi (engasgo pequeno a cada 10 s).
            fmt.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, udp != null ? 60 : 10);
            fmt.setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 100000L);
            fmt.setInteger(MediaFormat.KEY_PRIORITY, 0); // tempo real
            fmt.setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0);
            // Pesquisa (scrcpy #6238, 2026): KEY_LATENCY mínimo é 1 (0 era ignorado) = codificador entrega cada quadro
            // assim que termina, sem segurar fila.
            if (Build.VERSION.SDK_INT >= 30) fmt.setInteger(MediaFormat.KEY_LATENCY, 1);
            // Extras de baixa latência/qualidade; se o codificador recusar, caem fora na nova tentativa abaixo.
            // Snapdragon (8 Gen 3+): modo baixa latência do fabricante, corta 1-2 quadros (scrcpy #6238).
            fmt.setInteger("vendor.qti-ext-enc-low-latency.enable", 1);
            // Relógio do codificador no máximo (com prioridade tempo real): cada quadro sai mais rápido.
            fmt.setInteger(MediaFormat.KEY_OPERATING_RATE, Math.max(fps, 120) * 2);
            // Perfil High (padrão costuma ser Baseline): mais qualidade pelo mesmo tamanho, sem B-frames.
            fmt.setInteger(MediaFormat.KEY_PROFILE, MediaCodecInfo.CodecProfileLevel.AVCProfileHigh);
            fmt.setInteger(MediaFormat.KEY_LEVEL, MediaCodecInfo.CodecProfileLevel.AVCLevel52);
            // Taxa constante (CBR): sem picos de tamanho que engasgam o Wi-Fi. Se o codificador recusar, volta ao padrão.
            fmt.setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR);
            codec = criarCodificador(fmt, pkg);
            surface = codec.createInputSurface();
            codec.start();
            if (udp != null) udp.codec = codec;
            s.codec = codec;

            if (camera) {
                webcam = new Webcam(s, surface, w, h, fps, (modoBits & 16) != 0);
                if (!webcam.iniciar()) { webcam = null; s.controle(3, new byte[]{0}); return; }
                s.webcam = webcam;
                s.tela = new int[]{-1};
                log("sessao @camera: " + w + "x" + h + " " + fps + " fps");
                iniciarEntradas(s.elo, s, -1);
            } else if (espelho) {
                try { vd = Espelho.criar("Mirra_tela", w, h, surface); }
                catch (Throwable t) { log("espelho: tela espelho NAO criada", t); return; }
            } else { Acende.vigiar(pkg); vd = criarTelaVirtual("Mirra_" + pkg, w, h, dpi, surface); }
            if (!camera) {
            if (vd == null) { log("sessao " + pkg + ": tela virtual NAO criada, abortando (nao abre na tela fisica)"); return; }
            final int displayId = espelho ? 0 : vd.getDisplay().getDisplayId();
            final android.view.Display telaVd = vd.getDisplay();
            log("sessao " + pkg + ": displayId=" + vd.getDisplay().getDisplayId() + " " + w + "x" + h + " dpi=" + dpi);
            idSessao = vd.getDisplay().getDisplayId();
            s.tela = new int[]{displayId};
            sessaoComecou(idSessao);

            if (espelho) {
                // Acende e mantém acordada a tela física (sem isso o espelho fica preto quando ela dorme) e apaga só o painel
                try {
                    android.os.PowerManager pm = (android.os.PowerManager) sysCtx.getSystemService(Context.POWER_SERVICE);
                    travaEspelho = pm.newWakeLock(0x1000000a /* SCREEN_BRIGHT | ACQUIRE_CAUSES_WAKEUP */, "Mirra:espelho");
                    travaEspelho.setReferenceCounted(false);
                    travaEspelho.acquire();
                } catch (Throwable t) { log("espelho: trava de tela falhou", t); }
                acertarEscala(s, w, h);
                int[] tf = Espelho.telaFisica();
                if (tf != null) { s.rotacao = tf[2]; s.controle(4, new byte[]{(byte) tf[2]}); }
                try { Thread.sleep(400); } catch (Throwable ignored) {}
                if (espApagar) apagouTela = Espelho.ligarTelaFisica(false);
                else Espelho.ligarTelaFisica(true); // espelho anterior pode ter deixado o painel apagado (reaberto por troca de opção)
                final int dpiF = dpi, taxaF = bitrate;
                new Thread(new Runnable() {
                    @Override public void run() { vigiarGiroEspelho(s, dpiF, taxaF); }
                }, "Mirra-Giro").start();
            } else if (notifChave == null || !abrirNotificacaoNaTela(pkg, displayId, notifChave, notifIdx)) lancarPacoteNaTela(pkg, displayId);

            // Som só deste app (regra por UID): sai no PC enquanto a janela existir; o resto continua no celular.
            if (modoSom > 0) {
                new Thread(new Runnable() {
                    @Override
                    public void run() {
                        transmitirAudio(pkg, modoSom == 2, s, capturaSom);
                    }
                }, "Mirra-Audio-" + pkg).start();
            }

            // Vigia: app saiu da tela virtual (Voltar na tela inicial, fechou) -> avisa o PC (tipo 3) e encerra.
            if (!espelho) new Thread(new Runnable() {
                @Override
                public void run() {
                    vigiarAppNaTela(pkg, displayId, telaVd, s);
                }
            }, "Mirra-Vigia-" + pkg).start();

            // Thread de leitura de entradas (TOQUE, RODA, TECLA, VOLTAR, FECHAR, VIVO) da ligação atual
            iniciarEntradas(s.elo, s, displayId);
            }

            // Laço principal: NALUs H.264 vão para a fila de envio (UDP ou TCP). Se a rede atrasar ~0,25 s de vídeo, joga
            // fora o vídeo pendente e pede quadro-chave: a imagem pula para o presente em vez de acumular atraso.
            MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
            final long limiteAtraso = Math.max(160_000L, bitrate / 8L / 4); // ~0,25 s de vídeo parado na fila
            boolean esperandoChave = false;
            int descartes = 0;
            byte[] dados = new byte[256 * 1024];
            boolean porUdp = false;
            long orfaDesde = 0;
            controle = new ControleTaxa(codec, bitrate);
            while (vivo[0]) {
                Elo e = s.elo;
                Envio envio = e.envio;
                udp = e.udp;
                if (!e.vivo()) {
                    // Sem ligação (PC trocando de caminho ou rede caiu): o app continua; o codificador é esvaziado
                    // (guardando SPS/PPS) até o PC voltar com RETOMAR ou passar ORFA_MAX_MS.
                    long agora = SystemClock.uptimeMillis();
                    if (orfaDesde == 0) { orfaDesde = agora; log("sessao " + pkg + ": ligacao caiu, esperando o PC voltar"); }
                    if (agora - orfaDesde > ORFA_MAX_MS) { log("sessao " + pkg + ": PC nao voltou em " + ORFA_MAX_MS / 1000 + " s"); break; }
                    int ix = codec.dequeueOutputBuffer(info, 50000);
                    if (ix >= 0) {
                        ByteBuffer b = codec.getOutputBuffer(ix);
                        if (b != null && info.size > 0 && (info.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0) {
                            byte[] c = new byte[info.size];
                            b.position(info.offset); b.limit(info.offset + info.size); b.get(c);
                            s.config = c;
                        }
                        codec.releaseOutputBuffer(ix, false);
                    }
                    continue;
                }
                if (orfaDesde != 0) { log("sessao " + pkg + ": ligacao voltou em " + (SystemClock.uptimeMillis() - orfaDesde) + " ms"); orfaDesde = 0; }
                if (s.trocou) {
                    // Ligação nova: começa por um quadro-chave (UDP novo já exige; no TCP pula até ele)
                    s.trocou = false;
                    porUdp = false;
                    esperandoChave = udp == null || !udp.ativo();
                    pedirChave(codec);
                }
                int[] pt = s.pedidoTamanho.getAndSet(null);
                if (pt != null && (!camera || webcam != null)) {
                    // webcam: retrato/paisagem (pedido dele 20/12) = mesmo caminho, a câmera passa a desenhar na superfície nova
                    // Tela cheia (pesquisa: scrcpy 4.0 --flex-display): tela virtual com o tamanho/formato do monitor e o app
                    // redesenha nela (sem esticar). Codificador novo no tamanho que ele aceita (mesma proporção), troca a
                    // superfície e só então solta o antigo. O PC recebe SPS novo e o decodificador se reajusta.
                    MediaCodec novo = null;
                    Surface novaSup = null;
                    try {
                        int[] tam = tamanhoAceito(codec, pt[0], pt[1], fps);
                        fmt.setInteger(MediaFormat.KEY_WIDTH, tam[0]);
                        fmt.setInteger(MediaFormat.KEY_HEIGHT, tam[1]);
                        fmt.setInteger(MediaFormat.KEY_BIT_RATE, pt[3]);
                        novo = criarCodificador(fmt, pkg);
                        novaSup = novo.createInputSurface();
                        novo.start();
                        if (camera) { if (!webcam.trocarSaida(novaSup, tam[0], tam[1])) throw new IllegalStateException("webcam nao trocou de saida"); }
                        else {
                            vd.resize(tam[0], tam[1], pt[2]);
                            vd.setSurface(novaSup);
                        }
                        MediaCodec velho = codec;
                        Surface velhaSup = surface;
                        codec = novo;
                        surface = novaSup;
                        if (udp != null) udp.codec = novo;
                        s.codec = novo;
                        controle = new ControleTaxa(novo, pt[3]);
                        esperandoChave = false;
                        if (espelho) acertarEscala(s, tam[0], tam[1]);
                        try { velho.stop(); } catch (Throwable ignored) {}
                        try { velho.release(); } catch (Throwable ignored) {}
                        try { velhaSup.release(); } catch (Throwable ignored) {}
                        log("sessao " + pkg + ": tamanho " + pt[0] + "x" + pt[1] + " -> " + tam[0] + "x" + tam[1] + " dpi=" + pt[2] + " taxa=" + pt[3]);
                    } catch (Throwable t) {
                        log("sessao " + pkg + ": troca de tamanho falhou", t);
                        if (novo != null && novo != codec) {
                            try { novo.stop(); } catch (Throwable ignored) {}
                            try { novo.release(); } catch (Throwable ignored) {}
                            if (novaSup != null) try { novaSup.release(); } catch (Throwable ignored) {}
                        }
                    }
                    continue;
                }
                if (udp != null && udp.querChave) { udp.querChave = false; pedirChave(codec); }
                int idx = codec.dequeueOutputBuffer(info, 50000);
                if (idx < 0) continue;
                ByteBuffer buf = codec.getOutputBuffer(idx);
                int n = info.size;
                if (buf == null || n <= 0) { codec.releaseOutputBuffer(idx, false); continue; }
                boolean config = (info.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0;
                boolean chave = (info.flags & MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0;
                if (dados.length < n) dados = new byte[n * 2];
                buf.position(info.offset);
                buf.limit(info.offset + n);
                buf.get(dados, 0, n);
                codec.releaseOutputBuffer(idx, false);
                if (!config) controle.quadro(info.presentationTimeUs, n);
                if (config) s.config = java.util.Arrays.copyOf(dados, n);
                if (config && udp != null) udp.guardarConfig(dados, n);
                if (udp != null && udp.ativo()) {
                    if (!porUdp) { porUdp = true; log("sessao " + pkg + ": video agora por UDP"); }
                    if (config) continue;
                    // Por tempo, não por bytes: um quadro só de 1 MB (troca de vídeo no TikTok) sai em ~20 ms
                    // e antes passava do limite de bytes, descartava a fila e virava perda + quadro-chave
                    if (udp.atrasoUs() > 250_000) {
                        udp.descartar(); // recomeça pelo próximo quadro-chave (pedido pelo enviar)
                        if (++descartes <= 20) log("sessao " + pkg + ": udp atrasou, fila descartada (" + descartes + ")");
                    }
                    udp.enviar(dados, n, info.presentationTimeUs, chave);
                    continue;
                }
                if (!config && !esperandoChave && envio.bytesVideoPendentes() > limiteAtraso) {
                    envio.descartarVideo();
                    esperandoChave = true;
                    pedirChave(codec);
                    if (++descartes <= 20) log("sessao " + pkg + ": rede atrasou, video descartado ate o proximo quadro-chave (" + descartes + ")");
                }
                if (esperandoChave && chave) esperandoChave = false;
                if (config || !esperandoChave) {
                    if (++nQuadros <= 3) log("quadro #" + nQuadros + " " + n + " bytes flags=" + info.flags);
                    envio.video(dados, n, info.presentationTimeUs, config);
                }
            }
        } catch (Throwable t) {
            log("sessao " + pkg + " erro", t);
        } finally {
            log("sessao " + pkg + " encerrada");
            vivo[0] = false;
            sessoes.remove(s.token);
            Elo e = s.elo;
            if (e != null) {
                VideoUdp u = e.udp;
                if (u != null) log("sessao " + pkg + ": udp " + u.nacks + " NACKs, " + u.reenviados + " pedacos reenviados (" + u.resgatados + " pela fila de resgate), codificador pausado " + u.pausas + " vezes (" + u.pausadoUs / 1000 + " ms), maior fila " + u.piorFila / 1000 + " KB");
                e.fechar();
            }
            if (controle != null) log("sessao " + pkg + ": " + controle.resumo());
            soltarWifi(wifiBaixaLat);
            soltarWifi(wifiAltoDesemp);
            pararSom(capturaSom); // devolve o som do app ao celular mesmo com a leitura parada
            if (webcam != null) { s.webcam = null; webcam.parar(); }
            // Bloquear ao fechar: não acende o painel (o PC manda bloquear quando a pessoa fecha; ao acordar o sistema volta
            // o painel ao normal; se a ligação caiu, o celular dorme sozinho no tempo dele). Senão acende (como o scrcpy).
            boolean outroEspelho = false; // reaberto por troca de opção: o novo espelho manda no painel
            for (Sessao o : sessoes.values()) if (o.espelho) outroEspelho = true;
            if (apagouTela && !espBloquear && !outroEspelho) Espelho.ligarTelaFisica(true);
            if (travaEspelho != null) try { travaEspelho.release(); } catch (Throwable ignored) {}
            if (idSessao >= 0) sessaoTerminou(idSessao);
            liberarTela(vd);
            if (codec != null) {
                try { codec.stop(); } catch (Throwable ignored) {}
                try { codec.release(); } catch (Throwable ignored) {}
            }
            if (surface != null) try { surface.release(); } catch (Throwable ignored) {}
            try { cli.close(); } catch (Throwable ignored) {}
        }
    }

    // Último resumo por tela: antes era um só para todas, e com 2 apps abertos cada vigia via o resumo do outro
    // e gravava ~40 linhas grandes/s no log do celular.
    private static final java.util.Map<Integer, String> ultimoResumoTarefas = new java.util.concurrent.ConcurrentHashMap<>();

    // Conta tarefas visiveis na tela (IActivityTaskManager.getAllRootTaskInfosOnDisplay; -1 = API indisponivel).
    private static int tarefasVisiveis(Object svc, java.lang.reflect.Method m, int displayId) throws Exception {
        java.util.List<?> lista = (java.util.List<?>) m.invoke(svc, displayId);
        if (lista == null) return 0;
        int n = 0;
        StringBuilder sb = new StringBuilder();
        for (Object t : lista) {
            sb.append(t.toString().replace('\n', ' ')).append(" || ");
            boolean vis = true;
            try {
                java.lang.reflect.Field f = t.getClass().getField("visible");
                vis = f.getBoolean(t);
            } catch (NoSuchFieldException e) {
                try { vis = t.getClass().getField("isVisible").getBoolean(t); } catch (NoSuchFieldException ignored) {}
            }
            // isVisibleRequested cai para false no INICIO da animacao de saida (isVisible so no fim):
            // assim o PC fecha a janela antes de aparecer a tela preta.
            try { if (!t.getClass().getField("isVisibleRequested").getBoolean(t)) vis = false; } catch (NoSuchFieldException ignored) {}
            Object top = null;
            try { top = t.getClass().getField("topActivity").get(t); } catch (NoSuchFieldException ignored) { top = ""; }
            if (vis && top != null) n++;
        }
        String resumo = n + " de " + lista.size() + ": " + sb;
        if (!resumo.equals(ultimoResumoTarefas.put(displayId, resumo))) { log("tarefas tela " + displayId + ": " + resumo); }
        return n;
    }

    // Telas virtuais cujo app foi "para tras" (moveTaskToBack). Apps como o Instagram, no Voltar da tela principal,
    // nao fecham: pedem para ir para tras (no celular aparece a tela inicial). Na tela virtual nao ha nada atras,
    // entao o app continuava visivel e a janela nunca fechava. Aviso do sistema: ITaskStackListener.onTaskMovedToBack.
    private static final java.util.Set<Integer> telasParaTras = java.util.Collections.synchronizedSet(new java.util.HashSet<Integer>());
    private static Object ouvinteTarefas; // guardado para o binder nao ser coletado

    private static synchronized void registrarOuvinteTarefas(Object svc) {
        if (ouvinteTarefas != null) return;
        try {
            final String desc = "android.app.ITaskStackListener";
            final Class<?> ci = Class.forName(desc);
            java.lang.reflect.Field fc = Class.forName(desc + "$Stub").getDeclaredField("TRANSACTION_onTaskMovedToBack");
            fc.setAccessible(true);
            final int codParaTras = fc.getInt(null);
            final android.os.Binder binder = new android.os.Binder() {
                @Override
                protected boolean onTransact(int code, android.os.Parcel data, android.os.Parcel reply, int flags) {
                    if (code == INTERFACE_TRANSACTION) { if (reply != null) reply.writeString(desc); return true; }
                    if (code != codParaTras) return true; // demais avisos (todos oneway): ignorados
                    try {
                        data.enforceInterface(desc);
                        if (data.readInt() == 0) return true;
                        android.app.ActivityManager.RunningTaskInfo info = android.app.ActivityManager.RunningTaskInfo.CREATOR.createFromParcel(data);
                        int tela = info.getClass().getField("displayId").getInt(info);
                        if (telasDeSessao.contains(tela)) {
                            log("tarefa " + info.taskId + " foi para tras na tela " + tela + " (" + info.baseActivity + ")");
                            telasParaTras.add(tela);
                        }
                    } catch (Throwable t) { log("ouvinte de tarefas: aviso ilegivel", t); }
                    return true;
                }
            };
            Object proxy = java.lang.reflect.Proxy.newProxyInstance(ci.getClassLoader(), new Class<?>[]{ci}, new java.lang.reflect.InvocationHandler() {
                @Override
                public Object invoke(Object p, Method m, Object[] a) {
                    String n = m.getName();
                    if ("asBinder".equals(n)) return binder;
                    if ("hashCode".equals(n)) return System.identityHashCode(p);
                    if ("equals".equals(n)) return a != null && a[0] == p;
                    if ("toString".equals(n)) return "MirraOuvinteTarefas";
                    return null;
                }
            });
            svc.getClass().getMethod("registerTaskStackListener", ci).invoke(svc, proxy);
            ouvinteTarefas = proxy;
            log("ouvinte de tarefas registrado (codigo " + codParaTras + ")");
        } catch (Throwable t) { log("ouvinte de tarefas indisponivel", t); ouvinteTarefas = Boolean.FALSE; }
    }

    private static final java.util.Set<Integer> telasDeSessao = java.util.Collections.synchronizedSet(new java.util.HashSet<Integer>());

    private static void vigiarAppNaTela(String pkg, int displayId, android.view.Display tela, Sessao s) {
        Object svc;
        java.lang.reflect.Method m;
        try {
            Class<?> atm = Class.forName("android.app.ActivityTaskManager");
            svc = atm.getMethod("getService").invoke(null);
            m = svc.getClass().getMethod("getAllRootTaskInfosOnDisplay", int.class);
        } catch (Throwable t) { log("vigia " + pkg + ": API de tarefas indisponivel", t); return; }
        telasDeSessao.add(displayId);
        telasParaTras.remove(displayId);
        registrarOuvinteTarefas(svc);
        try { vigiarAppNaTela2(pkg, displayId, tela, s, svc, m); }
        finally { telasDeSessao.remove(displayId); telasParaTras.remove(displayId); }
    }

    private static void vigiarAppNaTela2(String pkg, int displayId, android.view.Display tela, Sessao s, Object svc, java.lang.reflect.Method m) {
        long inicio = System.currentTimeMillis();
        boolean visto = false;
        int vazios = 0;
        boolean logou = false;
        int rotEnviada = 0;
        long ultimoPing = 0;
        final boolean[] vivo = s.vivo;
        while (vivo[0]) {
            try { Thread.sleep(50); } catch (InterruptedException e) { return; }
            // Sinal de vida (tipo 9) a cada 0,5 s: com o vídeo no UDP e sem som o TCP ficaria mudo e o PC não saberia
            // se a ligação caiu (ele troca de caminho se passar 1,5 s sem nenhum byte).
            long agora = System.currentTimeMillis();
            if (agora - ultimoPing >= 500) { ultimoPing = agora; s.controle(9, new byte[]{0}); }
            // Rotação pedida pelo app (tela criada com ROTATES_WITH_CONTENT): o conteúdo chega girado dentro do
            // quadro fixo w x h; o PC gira a imagem e a janela (igual ao RemoteDisplay.java do exemplo VDM do AOSP).
            try {
                int r = tela.getRotation();
                if (r != rotEnviada) {
                    log("vigia " + pkg + ": rotacao da tela " + displayId + " = " + r);
                    s.rotacao = r; // ligação nova recebe a rotação atual no RETOMAR
                    s.controle(4, new byte[]{(byte) r}); // 4 = rotação da tela (0..3, Surface.ROTATION_*)
                    rotEnviada = r;
                }
            } catch (Throwable t) { if (rotEnviada != -2) { log("vigia " + pkg + ": rotacao falhou", t); rotEnviada = -2; } }
            int n;
            try { n = tarefasVisiveis(svc, m, displayId); }
            catch (Throwable t) { log("vigia " + pkg + ": falhou ao consultar tarefas", t); return; }
            if (!logou) { log("vigia " + pkg + ": tarefas visiveis=" + n); logou = true; }
            if (telasParaTras.remove(displayId)) { n = 0; vazios = 1; visto = true; } // foi para tras = saiu (como no celular)
            if (n > 0) { if (!visto) log("vigia " + pkg + ": app visivel na tela " + displayId); visto = true; vazios = 0; continue; }
            // Espera o app aparecer (ate 10 s) antes de considerar que saiu.
            if (!visto && System.currentTimeMillis() - inicio < 10000) continue;
            if (++vazios >= 2) { // 2 leituras seguidas (~100 ms) para não fechar numa troca de tarefa
                log("vigia " + pkg + ": tela " + displayId + " vazia, app saiu -> fechando sessao");
                s.controle(3, new byte[]{0}); // 3 = app saiu da tela (sem ligação: o RETOMAR do PC recebe 3 também)
                vivo[0] = false;
                return;
            }
        }
    }

    // ---- Tela virtual via VirtualDeviceManager (grupo de energia proprio de verdade) ----
    // Em Samsung/Android 16 o OWN_DISPLAY_GROUP do DisplayManager comum cai no grupo 0 (o da tela fisica):
    // a tela virtual apaga junto e acorda-la acende o celular. Um VirtualDevice ganha grupo proprio
    // (receita do MAA-Meow PR #295, testada em Samsung Android 16). Exige associacao companion do shell.
    static final String MAC_MIRRA = "02:4D:49:52:52:41";
    private static final java.util.Map<Integer, Object> dispositivosVirtuais = new java.util.HashMap<>();
    private static final java.util.Set<Integer> telasGrupoProprio = new java.util.HashSet<>();

    static Context contextoShell() {
        return new android.content.ContextWrapper(sysCtx) {
            @Override public String getPackageName() { return "com.android.shell"; }
            @Override public String getOpPackageName() { return "com.android.shell"; }
            @Override public Context getApplicationContext() { return this; }
            @Override public android.content.AttributionSource getAttributionSource() {
                return new android.content.AttributionSource.Builder(2000).setPackageName("com.android.shell").build();
            }
        };
    }

    private static int idAssociacao() throws Exception {
        for (int tentativa = 0; tentativa < 2; tentativa++) {
            String lista = rodar("cmd", "companiondevice", "list", "0");
            for (String l : lista.split("\n")) {
                if (l.contains("com.android.shell") && l.toUpperCase().contains(MAC_MIRRA)) {
                    String n = l.trim().split("[^0-9]+")[0];
                    if (!n.isEmpty()) return Integer.parseInt(n);
                }
            }
            if (tentativa == 0) {
                String o = Build.VERSION.SDK_INT >= 35
                    ? rodar("cmd", "companiondevice", "associate", "0", "com.android.shell", MAC_MIRRA, "android.app.role.COMPANION_DEVICE_APP_STREAMING", "false")
                    : rodar("cmd", "companiondevice", "associate", "0", "com.android.shell", MAC_MIRRA);
                log("associacao companion criada: " + o.replace('\n', ' '));
            }
        }
        throw new Exception("associacao companion nao apareceu");
    }

    // Le o grupo direto do DisplayManagerGlobal (o objeto Display guarda copia antiga sem Looper no app_process).
    static int grupoDaTela(VirtualDisplay vd) {
        try {
            int id = vd.getDisplay().getDisplayId();
            Class<?> cg = Class.forName("android.hardware.display.DisplayManagerGlobal");
            Object g = cg.getMethod("getInstance").invoke(null);
            Object di = cg.getMethod("getDisplayInfo", int.class).invoke(g, id);
            if (di != null) return di.getClass().getField("displayGroupId").getInt(di);
        } catch (Throwable ignored) {}
        try {
            Class<?> ci = Class.forName("android.view.DisplayInfo");
            Object di = ci.newInstance();
            android.view.Display d = vd.getDisplay();
            d.getClass().getMethod("getDisplayInfo", ci).invoke(d, di);
            return ci.getField("displayGroupId").getInt(di);
        } catch (Throwable t) { return -1; }
    }

    // Com outra tela virtual ja aberta, a nova nasce no grupo 0 e o sistema a move para o grupo do
    // dispositivo virtual logo depois (AOSP LogicalDisplayMapper reavalia em updateLogicalDisplaysLocked).
    static int esperarGrupo(VirtualDisplay vd) {
        int grupo = grupoDaTela(vd);
        long fim = android.os.SystemClock.uptimeMillis() + 600;
        while (grupo == 0 && android.os.SystemClock.uptimeMillis() < fim) {
            try { Thread.sleep(50); } catch (InterruptedException e) { break; }
            grupo = grupoDaTela(vd);
        }
        return grupo;
    }

    // Um dispositivo virtual so para todas as janelas: no Samsung/Android 16 o 2o dispositivo virtual simultaneo
    // deixava a tela no grupo 0 (testado 21/nov). Telas do mesmo dispositivo dividem o grupo dele (AOSP mDeviceDisplayGroupIds).
    private static Object dispositivoCompartilhado;
    private static final Object travaDispositivo = new Object();

    private static Object obterDispositivo() throws Exception {
        synchronized (travaDispositivo) {
            if (dispositivoCompartilhado == null) dispositivoCompartilhado = criarDispositivo();
            return dispositivoCompartilhado;
        }
    }

    private static VirtualDisplay criarTelaDispositivoVirtual(String nome, int w, int h, int dpi, Surface surface) {
        if (Build.VERSION.SDK_INT < 34) return null;
        Object dispositivo = null;
        try {
            dispositivo = obterDispositivo();
            if (dispositivo == null) return null;
            VirtualDisplay vd;
            try { vd = telaNoDispositivo(dispositivo, nome, w, h, dpi, surface); }
            catch (Throwable t) {
                // dispositivo pode ter sido fechado pelo sistema: cria outro (se nenhuma tela usa o atual)
                log("tela no dispositivo atual falhou, recriando dispositivo", t);
                synchronized (travaDispositivo) {
                    synchronized (MotorMain.class) { if (!dispositivosVirtuais.containsValue(dispositivo)) fecharDispositivo(dispositivo); }
                    dispositivoCompartilhado = null;
                }
                dispositivo = obterDispositivo();
                if (dispositivo == null) return null;
                vd = telaNoDispositivo(dispositivo, nome, w, h, dpi, surface);
            }
            int id = vd.getDisplay().getDisplayId();
            int grupo0 = grupoDaTela(vd);
            int grupo = grupo0 == 0 ? esperarGrupo(vd) : grupo0;
            log("tela por dispositivo virtual: displayId=" + id + " grupo=" + grupo + (grupo0 != grupo ? " (nasceu no " + grupo0 + ")" : "") + " estado=" + estadoTela(id));
            synchronized (MotorMain.class) {
                dispositivosVirtuais.put(id, dispositivo);
                if (grupo > 0) telasGrupoProprio.add(id);
            }
            return vd;
        } catch (Throwable t) {
            log("tela por dispositivo virtual falhou (usa a comum)", t);
            return null;
        }
    }

    private static VirtualDisplay telaNoDispositivo(Object dispositivo, String nome, int w, int h, int dpi, Surface surface) throws Exception {
        // SUPPORTS_TOUCH | ROTATES_WITH_CONTENT | DESTROY_CONTENT_ON_REMOVAL | TRUSTED | TOUCH_FEEDBACK_DISABLED | OWN_FOCUS | STEAL_TOP_FOCUS_DISABLED
        int flags = 0x40 | 0x80 | 0x100 | 0x400 | 0x2000 | 0x4000 | 0x10000;
        android.hardware.display.VirtualDisplayConfig cfg = new android.hardware.display.VirtualDisplayConfig.Builder(nome, w, h, dpi)
            .setSurface(surface).setFlags(flags).build();
        Method criarTela = dispositivo.getClass().getMethod("createVirtualDisplay",
            android.hardware.display.VirtualDisplayConfig.class, java.util.concurrent.Executor.class, VirtualDisplay.Callback.class);
        VirtualDisplay vd = (VirtualDisplay) criarTela.invoke(dispositivo, cfg,
            new java.util.concurrent.Executor() { @Override public void execute(Runnable r) { r.run(); } },
            new VirtualDisplay.Callback() {});
        if (vd == null) throw new Exception("VDM devolveu tela nula");
        return vd;
    }

    private static Object criarDispositivo() throws Exception {
        Object dispositivo = null;
        {
            int assoc = idAssociacao();
            Context ctx = contextoShell();
            Object binder = Class.forName("android.os.ServiceManager").getMethod("getService", String.class).invoke(null, "virtualdevice");
            Object svc = Class.forName("android.companion.virtual.IVirtualDeviceManager$Stub")
                .getMethod("asInterface", android.os.IBinder.class).invoke(null, binder);
            Class<?> cVdm = Class.forName("android.companion.virtual.VirtualDeviceManager");
            java.lang.reflect.Constructor<?> k = cVdm.getDeclaredConstructor(Class.forName("android.companion.virtual.IVirtualDeviceManager"), Context.class);
            k.setAccessible(true);
            Object vdm = k.newInstance(svc, ctx);
            Class<?> cParams = Class.forName("android.companion.virtual.VirtualDeviceParams");
            Class<?> cBuilder = Class.forName("android.companion.virtual.VirtualDeviceParams$Builder");
            Method criarDisp = cVdm.getMethod("createVirtualDevice", int.class, cParams);
            // Android 14+: por padrão cada dispositivo virtual tem área de transferência PRÓPRIA (apps das janelas do PC
            // copiavam/colavam numa área que o motor não vê). POLICY_TYPE_CLIPBOARD = DEVICE_POLICY_CUSTOM faz ele usar a
            // área do celular (AOSP VirtualDeviceParams; exige telas TRUSTED, que já criamos). Se recusar, cria sem.
            int polClip = -1, polCustom = 1;
            try { polClip = cParams.getField("POLICY_TYPE_CLIPBOARD").getInt(null); polCustom = cParams.getField("DEVICE_POLICY_CUSTOM").getInt(null); }
            catch (Throwable ignored) {}
            outer:
            for (int lock : new int[]{1 /* ALWAYS_UNLOCKED */, 0}) {
                for (boolean clipComum : polClip >= 0 ? new boolean[]{true, false} : new boolean[]{false}) {
                    try {
                        Object b = cBuilder.newInstance();
                        if (lock == 1) cBuilder.getMethod("setLockState", int.class).invoke(b, 1);
                        try { cBuilder.getMethod("setName", String.class).invoke(b, "Mirra"); } catch (Throwable ignored) {}
                        if (clipComum) cBuilder.getMethod("setDevicePolicy", int.class, int.class).invoke(b, polClip, polCustom);
                        dispositivo = criarDisp.invoke(vdm, assoc, cBuilder.getMethod("build").invoke(b));
                        if (dispositivo != null) {
                            log("dispositivo virtual criado (lock=" + lock + ", area de transferencia " + (clipComum ? "do celular" : "propria") + ")");
                            break outer;
                        }
                    } catch (Throwable t) { log("createVirtualDevice lock=" + lock + " clipComum=" + clipComum + " falhou", t); }
                }
            }
        }
        return dispositivo;
    }

    static void fecharDispositivo(Object dispositivo) {
        if (dispositivo == null) return;
        try { dispositivo.getClass().getMethod("close").invoke(dispositivo); } catch (Throwable ignored) {}
    }

    static void liberarTela(VirtualDisplay vd) {
        if (vd == null) return;
        int id = -1;
        try { id = vd.getDisplay().getDisplayId(); } catch (Throwable ignored) {}
        try { vd.release(); } catch (Throwable ignored) {}
        // Fecha o dispositivo compartilhado so quando a ultima tela dele sai
        synchronized (travaDispositivo) {
            Object disp;
            boolean emUso;
            synchronized (MotorMain.class) {
                disp = dispositivosVirtuais.remove(id); telasGrupoProprio.remove(id);
                emUso = disp != null && dispositivosVirtuais.containsValue(disp);
            }
            if (disp != null && !emUso) {
                fecharDispositivo(disp);
                if (disp == dispositivoCompartilhado) dispositivoCompartilhado = null;
                log("dispositivo virtual fechado (sem telas)");
            }
        }
    }

    private static VirtualDisplay criarTelaVirtual(String nome, int w, int h, int dpi, Surface surface) {
        VirtualDisplay porDispositivo = criarTelaDispositivoVirtual(nome, w, h, dpi, surface);
        if (porDispositivo != null) return porDispositivo;
        try {
            if (sysCtx != null) {
                // O shell (uid 2000) precisa se apresentar como com.android.shell (igual scrcpy FakeContext),
                // senao o DisplayManagerService recusa: "packageName must match the calling uid".
                Context shellCtx = new android.content.ContextWrapper(sysCtx) {
                    @Override public String getPackageName() { return "com.android.shell"; }
                    @Override public String getOpPackageName() { return "com.android.shell"; }
                    @Override public Context getApplicationContext() { return this; }
                };
                java.lang.reflect.Constructor<DisplayManager> cons = DisplayManager.class.getDeclaredConstructor(Context.class);
                cons.setAccessible(true);
                DisplayManager dm = cons.newInstance(shellCtx);
                // PUBLIC (1) | OWN_CONTENT_ONLY (8) | SUPPORTS_TOUCH (0x40) | ROTATES_WITH_CONTENT (0x80) | DESTROY_CONTENT_ON_REMOVAL (0x100) | TRUSTED (0x400)
                // Igual scrcpy NewDisplayCapture: PUBLIC|PRESENTATION|OWN_CONTENT_ONLY|TOUCH|ROTATES|DESTROY
                // + API33: TRUSTED|OWN_DISPLAY_GROUP|ALWAYS_UNLOCKED|TOUCH_FEEDBACK_DISABLED
                // + API34: OWN_FOCUS|DEVICE_DISPLAY_GROUP. Grupo/estado proprio: segue ativa com o celular apagado/bloqueado.
                int flags = 1 | 2 | 8 | 0x40 | 0x80 | 0x100;
                if (Build.VERSION.SDK_INT >= 33) {
                    flags |= 0x400 | 0x800 | 0x1000 | 0x2000;
                    if (Build.VERSION.SDK_INT >= 34) flags |= 0x4000 | 0x8000;
                }
                try {
                    return dm.createVirtualDisplay(nome, w, h, dpi, surface, flags);
                } catch (SecurityException se0) {
                    log("VirtualDisplay flags scrcpy negadas, tentando sem grupo/desbloqueio", se0);
                    flags = 1 | 8 | 0x40 | 0x80 | 0x100 | 0x400;
                }
                try {
                    return dm.createVirtualDisplay(nome, w, h, dpi, surface, flags);
                } catch (SecurityException se) {
                    log("VirtualDisplay flags completas negadas, tentando basicas", se);
                    return dm.createVirtualDisplay(nome, w, h, dpi, surface,
                        DisplayManager.VIRTUAL_DISPLAY_FLAG_PUBLIC | DisplayManager.VIRTUAL_DISPLAY_FLAG_OWN_CONTENT_ONLY);
                }
            }
            log("criarTelaVirtual: sysCtx nulo");
        } catch (Throwable t) { log("criarTelaVirtual falhou", t); }
        return null;
    }

    /**
     * "Iniciar sozinho no celular" (só quando ele liga nos Ajustes): 1) adbd ouvindo TCP 5555 também depois de reiniciar
     * (persist.adb.tcp.port, lido pelo adbd ao subir); 2) autorização de chave sem prazo (adb_allowed_connection_time 0,
     * padrão 7 dias); 3) chave do app autorizada: o app conecta em 127.0.0.1:5555 e manda a chave, e aqui
     * IAdbManager.allowDebugging(true, chave) aceita (precisa ser a mesma chave que está esperando). Desligar desfaz 1 e 2.
     */
    static String autoinicio(String arg) throws Exception {
        String aut = AUTORIDADE_NOTIF;
        // Celular de fábrica (sem root): o shell NÃO grava persist.adb.tcp.port (rótulo default_prop no SELinux).
        // Então: autorização sem prazo + o app religa a Depuração sem fio ao ligar e conta a porta dela ao PC (INFO "adbtls").
        if (arg.equals("?")) {
            android.os.Bundle b = chamarProvedor(aut, "adbligar", "?", null);
            boolean on = b != null && b.getBoolean("ligado") && "0".equals(rodar("settings", "get", "global", "adb_allowed_connection_time"));
            return "OK " + (on ? "ligado" : "desligado");
        }
        if (arg.equals("0")) {
            chamarProvedor(aut, "adbligar", "0", null);
            rodar("settings", "put", "global", "adb_allowed_connection_time", "604800000");
            return "OK desligado";
        }
        rodar("settings", "put", "global", "adb_allowed_connection_time", "0");
        if (!"0".equals(rodar("settings", "get", "global", "adb_allowed_connection_time"))) return "ERRO autorização sem prazo não ficou salva";
        chamarProvedor(aut, "adbchave", null, null); // app antigo só diz "ligado" se a chave existir
        chamarProvedor(aut, "adbligar", "1", null);
        return "OK ligado";
    }

    static String rodar(String... cmd) throws Exception {
        Process pr = Runtime.getRuntime().exec(cmd);
        pr.getOutputStream().close();
        StringBuilder sb = new StringBuilder();
        BufferedReader r = new BufferedReader(new InputStreamReader(pr.getInputStream(), "UTF-8"));
        String l;
        while ((l = r.readLine()) != null) sb.append(l).append('\n');
        BufferedReader e = new BufferedReader(new InputStreamReader(pr.getErrorStream(), "UTF-8"));
        while ((l = e.readLine()) != null) sb.append(l).append('\n');
        pr.waitFor();
        return sb.toString().trim();
    }

    // Abre o app SOMENTE na tela virtual (nunca na tela fisica).
    private static void lancarPacoteNaTela(String pkg, int displayId) {
        try {
            String res = rodar("cmd", "package", "resolve-activity", "--brief",
                "-c", "android.intent.category.LAUNCHER", pkg);
            String comp = null;
            for (String l : res.split("\n")) {
                l = l.trim();
                if (l.startsWith(pkg + "/")) comp = l;
            }
            log("resolve-activity " + pkg + " -> " + comp + " | " + res.replace('\n', ' '));
            if (comp == null) return;
            String o = rodar("cmd", "activity", "start-activity", "--display", String.valueOf(displayId),
                "-n", comp, "-a", "android.intent.action.MAIN", "-c", "android.intent.category.LAUNCHER");
            log("start-activity display " + displayId + ": " + o.replace('\n', ' '));
            if (o.contains("delivered to currently running") || o.contains("brought to the front")) {
                // App ja aberto em outra tela: o Android so traz a instancia existente.
                // Fecha o app e abre de novo para ele nascer na tela virtual (igual "+pkg" do scrcpy).
                rodar("am", "force-stop", pkg);
                o = rodar("cmd", "activity", "start-activity", "--display", String.valueOf(displayId),
                    "-n", comp, "-a", "android.intent.action.MAIN", "-c", "android.intent.category.LAUNCHER");
                log("relancado apos force-stop: " + o.replace('\n', ' '));
            }
        } catch (Throwable t) { log("lancarPacoteNaTela falhou", t); }
    }

    /** Captura só o som do app (AudioPolicy com regra por UID, como o "playback" do scrcpy).
     *  ambos=false: ROUTE_FLAG_LOOP_BACK (some do alto-falante do celular); true: LOOP_BACK_RENDER (toca nos dois). */
    private static void transmitirAudio(String pkg, boolean ambos, Sessao s, Object[] captura) {
        final boolean[] vivo = s.vivo;
        try {
            // Espelho ("@tela"): som do celular inteiro, só por uso (MEDIA, GAME, UNKNOWN), igual ao scrcpy; sem uid
            final boolean todo = pkg.equals("@tela");
            int uid = todo ? -1 : sysCtx.getPackageManager().getApplicationInfo(pkg, 0).uid;
            // uid de sistema (ex.: Configuracoes = 1000) e compartilhado por varios processos: a regra levaria o som deles todos
            if (!todo && uid % 100000 < 10000) { log("som " + pkg + ": uid de sistema " + uid + ", som fica no celular"); return; }
            AudioFormat formato = new AudioFormat.Builder().setSampleRate(48000)
                .setChannelMask(AudioFormat.CHANNEL_IN_STEREO).setEncoding(AudioFormat.ENCODING_PCM_16BIT).build();
            Class<?> cRegra = Class.forName("android.media.audiopolicy.AudioMixingRule");
            Class<?> cRegraB = Class.forName("android.media.audiopolicy.AudioMixingRule$Builder");
            Object rb = cRegraB.getConstructor().newInstance();
            cRegraB.getMethod("setTargetMixRole", int.class).invoke(rb, cRegra.getField("MIX_ROLE_PLAYERS").getInt(null));
            Method addRegra = cRegraB.getMethod("addMixRule", int.class, Object.class);
            if (!todo) addRegra.invoke(rb, cRegra.getField("RULE_MATCH_UID").getInt(null), Integer.valueOf(uid));
            int porUso = cRegra.getField("RULE_MATCH_ATTRIBUTE_USAGE").getInt(null);
            int[] usos = todo ? new int[]{AudioAttributes.USAGE_MEDIA, AudioAttributes.USAGE_GAME, AudioAttributes.USAGE_UNKNOWN} : new int[]{AudioAttributes.USAGE_ALARM, AudioAttributes.USAGE_ASSISTANCE_ACCESSIBILITY,
                AudioAttributes.USAGE_ASSISTANCE_NAVIGATION_GUIDANCE, AudioAttributes.USAGE_ASSISTANCE_SONIFICATION,
                AudioAttributes.USAGE_ASSISTANT, AudioAttributes.USAGE_GAME, AudioAttributes.USAGE_MEDIA,
                AudioAttributes.USAGE_NOTIFICATION, AudioAttributes.USAGE_NOTIFICATION_EVENT,
                AudioAttributes.USAGE_NOTIFICATION_RINGTONE, AudioAttributes.USAGE_UNKNOWN,
                AudioAttributes.USAGE_VOICE_COMMUNICATION, AudioAttributes.USAGE_VOICE_COMMUNICATION_SIGNALLING};
            for (int u : usos) addRegra.invoke(rb, porUso, new AudioAttributes.Builder().setUsage(u).build());
            try { cRegraB.getMethod("voiceCommunicationCaptureAllowed", boolean.class).invoke(rb, true); } catch (Throwable ignored) {}
            Object regra = cRegraB.getMethod("build").invoke(rb);

            Class<?> cMix = Class.forName("android.media.audiopolicy.AudioMix");
            Class<?> cMixB = Class.forName("android.media.audiopolicy.AudioMix$Builder");
            Object mb = cMixB.getConstructor(cRegra).newInstance(regra);
            cMixB.getMethod("setFormat", AudioFormat.class).invoke(mb, formato);
            int rota = cMix.getField(ambos ? "ROUTE_FLAG_LOOP_BACK_RENDER" : "ROUTE_FLAG_LOOP_BACK").getInt(null);
            cMixB.getMethod("setRouteFlags", int.class).invoke(mb, rota);
            Object mix = cMixB.getMethod("build").invoke(mb);

            Class<?> cPol = Class.forName("android.media.audiopolicy.AudioPolicy");
            Class<?> cPolB = Class.forName("android.media.audiopolicy.AudioPolicy$Builder");
            Object pb = cPolB.getConstructor(Context.class).newInstance(contextoShell());
            cPolB.getMethod("addMix", cMix).invoke(pb, mix);
            Object pol = cPolB.getMethod("build").invoke(pb);
            Method reg = AudioManager.class.getDeclaredMethod("registerAudioPolicyStatic", cPol);
            reg.setAccessible(true);
            int r = (Integer) reg.invoke(null, pol);
            if (r != 0) { log("som " + pkg + ": registerAudioPolicy=" + r); return; }
            synchronized (captura) { captura[1] = pol; if (!todo) captura[2] = uid; }
            if (!todo) FocoAudio.entrar(uid); // app de vídeo no celular não tira mais o foco (e o som) do app aberto no PC
            AudioRecord rec = criarGravacaoDaMix(cMix, mix, formato);
            synchronized (captura) { captura[0] = rec; }
            if (!vivo[0]) return;
            rec.startRecording();
            log("som " + pkg + ": uid=" + uid + (ambos ? " PC+celular" : " so PC"));
            byte[] pcm = new byte[1920]; // 10 ms de áudio estéreo 48 kHz 16-bit
            while (vivo[0]) {
                int lidos = rec.read(pcm, 0, pcm.length);
                if (lidos > 0) s.som(pcm, lidos); // não espera a rede: a thread de envio manda na frente do vídeo
                else if (lidos < 0) break;
            }
        } catch (Throwable t) {
            if (vivo[0]) log("som " + pkg + " falhou", t);
        } finally {
            pararSom(captura);
        }
    }

    /** Igual a AudioPolicy.createAudioRecordSink, mas com o contexto do shell: o original usa o pacote do processo
     *  ("android") e o AudioFlinger recusa (invalid attr ... uid 2000 packageName android). */
    private static AudioRecord criarGravacaoDaMix(Class<?> cMix, Object mix, AudioFormat formato) throws Exception {
        String reg = (String) cMix.getMethod("getRegistration").invoke(mix);
        AudioAttributes.Builder ab = new AudioAttributes.Builder();
        AudioAttributes.Builder.class.getMethod("setInternalCapturePreset", int.class).invoke(ab, 8); // REMOTE_SUBMIX
        Method tag = AudioAttributes.Builder.class.getMethod("addTag", String.class);
        tag.invoke(ab, "addr=" + reg);
        tag.invoke(ab, "fixedVolume"); // AudioRecord.SUBMIX_FIXED_VOLUME
        AudioAttributes attrs = ab.build();
        int buf = AudioRecord.getMinBufferSize(48000, AudioFormat.CHANNEL_IN_STEREO, AudioFormat.ENCODING_PCM_16BIT);
        if (buf <= 0) buf = 3840;
        AudioRecord.Builder rb = new AudioRecord.Builder();
        AudioRecord.Builder.class.getMethod("setAudioAttributes", AudioAttributes.class).invoke(rb, attrs);
        rb.setAudioFormat(formato).setBufferSizeInBytes(Math.max(buf * 2, 48000 * 4 / 5)); // folga de 200 ms contra perda (não soma atraso: lemos sempre)
        if (Build.VERSION.SDK_INT >= 31) rb.setContext(contextoShell());
        return rb.build();
    }

    /** Para a gravação e desfaz a regra de som (o app volta a tocar no celular). Pode ser chamado várias vezes. */
    private static void pararSom(Object[] captura) {
        Object rec, pol, uidFoco;
        synchronized (captura) {
            rec = captura[0]; pol = captura[1]; uidFoco = captura[2];
            captura[0] = null; captura[1] = null; captura[2] = null;
        }
        if (uidFoco != null) FocoAudio.sair((Integer) uidFoco);
        if (rec != null) {
            try { ((AudioRecord) rec).stop(); } catch (Throwable ignored) {}
            try { ((AudioRecord) rec).release(); } catch (Throwable ignored) {}
        }
        if (pol == null) return;
        try {
            Class<?> cPol = Class.forName("android.media.audiopolicy.AudioPolicy");
            for (String nome : new String[]{"unregisterAudioPolicyAsyncStatic", "unregisterAudioPolicyStatic"}) {
                try {
                    Method m = AudioManager.class.getDeclaredMethod(nome, cPol);
                    m.setAccessible(true);
                    m.invoke(null, pol);
                    log("som: regra removida (" + nome + ")");
                    return;
                } catch (NoSuchMethodException ignored) {}
            }
            AudioManager am = (AudioManager) sysCtx.getSystemService(Context.AUDIO_SERVICE);
            AudioManager.class.getMethod("unregisterAudioPolicy", cPol).invoke(am, pol);
            log("som: regra removida (unregisterAudioPolicy)");
        } catch (Throwable t) { log("som: falha ao remover regra", t); }
    }

    /** Espelho: fator da tela virtual (w x h, o que o PC vê) para a tela física lógica atual. */
    static void acertarEscala(Sessao s, int w, int h) {
        int[] tf = Espelho.telaFisica();
        if (tf == null || w <= 0 || h <= 0) return;
        s.ex = tf[0] / (float) w;
        s.ey = tf[1] / (float) h;
    }

    /** Espelho: celular girou -> avisa o PC (tipo 4) e, se mudou de pé para deitado, troca o formato da tela espelho. */
    static void vigiarGiroEspelho(Sessao s, int dpi, int taxa) {
        int rot = s.rotacao;
        while (s.vivo[0]) {
            try { Thread.sleep(250); } catch (Throwable ignored) {}
            int[] tf = Espelho.telaFisica();
            if (tf == null || tf[2] == rot) continue;
            boolean formato = ((tf[2] ^ rot) & 1) == 1;
            rot = tf[2];
            s.rotacao = rot;
            log("espelho: celular girou para " + rot + " (" + tf[0] + "x" + tf[1] + ")");
            if (formato) {
                s.pedidoTamanho.set(new int[]{tf[0], tf[1], dpi, taxa}); // tela espelho no formato novo (o laço do vídeo troca)
            }
            s.controle(4, new byte[]{(byte) rot});
        }
    }

    private static void lerEntradas(Elo e, Sessao s, int displayId) {
        final boolean[] vivo = s.vivo;
        final java.util.concurrent.atomic.AtomicReference<int[]> pedidoTamanho = s.pedidoTamanho;
        BufferedReader br = e.br;
        boolean comVivo = false;
        long downTime = SystemClock.uptimeMillis();
        try {
            String l;
            while (vivo[0] && !e.morto && (l = br.readLine()) != null) {
                String[] p = l.trim().replace(',', '.').split("\\s+"); // aceita decimal com virgula (PC em pt-BR)
                if (p.length == 0) continue;
                String cmd = p[0];
                if ("FECHAR".equals(cmd)) {
                    vivo[0] = false;
                    return;
                }
                if ("CAM".equals(cmd)) { Webcam w = s.webcam; if (w != null) w.comando(p); continue; }
                if (s.webcam != null && !"VIVO".equals(cmd) && !"TAMANHO".equals(cmd)) continue; // webcam: sem toque/tecla (não há tela virtual)
                if ("VIVO".equals(cmd)) {
                    // PC manda a cada 0,5 s: 4 s sem nada = ligação morta (Wi-Fi caiu sem FIN), espera o RETOMAR
                    if (!comVivo) { comVivo = true; try { e.cli.setSoTimeout(4000); } catch (Throwable ignored) {} }
                    continue;
                }
                try {
                if ("TOQUE".equals(cmd) && p.length >= 4) {
                    // TOQUE <0=down|1=up|2=move> <x> <y>
                    int acao = Integer.parseInt(p[1]);
                    float x = Float.parseFloat(p[2]) * s.ex;
                    float y = Float.parseFloat(p[3]) * s.ey;
                    long agora = SystemClock.uptimeMillis();
                    if (acao == MotionEvent.ACTION_DOWN) downTime = agora;
                    MotionEvent.PointerProperties[] pp = new MotionEvent.PointerProperties[]{new MotionEvent.PointerProperties()};
                    pp[0].id = 0;
                    pp[0].toolType = MotionEvent.TOOL_TYPE_FINGER;
                    MotionEvent.PointerCoords[] pc = new MotionEvent.PointerCoords[]{new MotionEvent.PointerCoords()};
                    pc[0].x = x;
                    pc[0].y = y;
                    pc[0].pressure = acao == MotionEvent.ACTION_UP ? 0f : 1f;
                    pc[0].size = 1f;
                    MotionEvent ev = MotionEvent.obtain(downTime, agora, acao, 1, pp, pc, 0, 0, 1f, 1f, 0, 0, InputDevice.SOURCE_TOUCHSCREEN, 0);
                    injetar(ev, displayId);
                    ev.recycle();
                } else if ("RODA".equals(cmd) && p.length >= 4) {
                    // RODA <x> <y> <vscroll>
                    float x = Float.parseFloat(p[1]) * s.ex;
                    float y = Float.parseFloat(p[2]) * s.ey;
                    float vs = Float.parseFloat(p[3]);
                    long agora = SystemClock.uptimeMillis();
                    MotionEvent.PointerProperties[] pp = new MotionEvent.PointerProperties[]{new MotionEvent.PointerProperties()};
                    pp[0].id = 0;
                    pp[0].toolType = MotionEvent.TOOL_TYPE_MOUSE;
                    MotionEvent.PointerCoords[] pc = new MotionEvent.PointerCoords[]{new MotionEvent.PointerCoords()};
                    pc[0].x = x;
                    pc[0].y = y;
                    pc[0].setAxisValue(MotionEvent.AXIS_VSCROLL, vs);
                    MotionEvent ev = MotionEvent.obtain(agora, agora, MotionEvent.ACTION_SCROLL, 1, pp, pc, 0, 0, 1f, 1f, 0, 0, InputDevice.SOURCE_MOUSE, 0);
                    injetar(ev, displayId);
                    ev.recycle();
                } else if ("TECLA".equals(cmd) && p.length >= 3) {
                    // TECLA <0=down|1=up> <keyCode> [meta]
                    int acao = Integer.parseInt(p[1]);
                    int kc = Integer.parseInt(p[2]);
                    int meta = p.length >= 4 ? Integer.parseInt(p[3]) : 0;
                    long agora = SystemClock.uptimeMillis();
                    KeyEvent ev = new KeyEvent(agora, agora, acao, kc, 0, meta, KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD);
                    injetar(ev, displayId);
                } else if ("TEXTO".equals(cmd) && p.length >= 2) {
                    // TEXTO <base64 utf8>: caracteres prontos (acentos do US-Intl ja montados no PC)
                    String txt = new String(Base64.decode(p[1], Base64.DEFAULT), "UTF-8");
                    injetarTexto(txt, displayId);
                } else if ("NOTIF".equals(cmd) && p.length >= 3) {
                    // NOTIF <chave b64> <ação>: notificação clicada no PC com a janela do app já aberta
                    final String k = p[1];
                    final int i = Integer.parseInt(p[2]);
                    final int tela = displayId;
                    new Thread(new Runnable() { @Override public void run() { abrirNotificacaoNaTela(null, tela, k, i); } }, "Mirra-NotifAbrir").start();
                } else if ("TAMANHO".equals(cmd) && p.length >= 5) {
                    // TAMANHO <w> <h> <dpi> <bitrate>: tela cheia liga/desliga; o laço do vídeo redimensiona a tela virtual
                    pedidoTamanho.set(new int[]{Integer.parseInt(p[1]), Integer.parseInt(p[2]), Integer.parseInt(p[3]), Integer.parseInt(p[4])});
                } else if ("VOLTAR".equals(cmd)) {
                    long agora = SystemClock.uptimeMillis();
                    injetar(new KeyEvent(agora, agora, KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_BACK, 0, 0, -1, 0, 0, InputDevice.SOURCE_KEYBOARD), displayId);
                    injetar(new KeyEvent(agora, agora, KeyEvent.ACTION_UP, KeyEvent.KEYCODE_BACK, 0, 0, -1, 0, 0, InputDevice.SOURCE_KEYBOARD), displayId);
                }
                } catch (RuntimeException ex) { log("comando ruim '" + l + "': " + ex); }
            }
        } catch (Throwable ignored) {
        } finally {
            // FECHAR encerra a sessão (vivo=false). Fim da ligação sem FECHAR (queda, troca de caminho) só mata
            // esta ligação: a sessão fica esperando o RETOMAR do PC por até ORFA_MAX_MS.
            if (vivo[0] && !e.morto) log("sessao " + s.pkg + ": ligacao com " + e.cli.getInetAddress().getHostAddress() + " terminou sem FECHAR");
            e.fechar();
        }
    }

    private static KeyCharacterMap mapaTeclas;

    // Como o scrcpy (injectText + KeyComposition): cada caractere vira as teclas do teclado virtual;
    // acentuado sem tecla propria (ex.: "é") vira tecla morta (acento combinante) + letra.
    private static void injetarTexto(String txt, int displayId) {
        if (mapaTeclas == null) mapaTeclas = KeyCharacterMap.load(KeyCharacterMap.VIRTUAL_KEYBOARD);
        for (int i = 0; i < txt.length(); i++) {
            char c = txt.charAt(i);
            KeyEvent[] evs = mapaTeclas.getEvents(new char[]{c});
            if (evs == null) {
                String d = Normalizer.normalize(String.valueOf(c), Normalizer.Form.NFD);
                if (d.length() == 2) evs = mapaTeclas.getEvents(new char[]{d.charAt(1), d.charAt(0)});
            }
            if (evs == null) { log("texto: sem tecla para U+" + Integer.toHexString(c)); continue; }
            for (KeyEvent ev : evs) injetar(ev, displayId);
        }
    }

    private static void injetar(InputEvent ev, int displayId) {
        try {
            if (setDisplayId != null && displayId > 0) {
                setDisplayId.invoke(ev, displayId);
            }
            if (injectInputEvent != null && inputManager != null) {
                injectInputEvent.invoke(inputManager, ev, 0);
            }
        } catch (Throwable ignored) {}
    }
}
