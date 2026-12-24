package com.finjackin.mirra.motor;

import android.app.ActivityManager;
import android.bluetooth.BluetoothAdapter;
import android.bluetooth.BluetoothDevice;
import android.bluetooth.BluetoothManager;
import android.content.AttributionSource;
import android.content.Context;
import android.content.ContextWrapper;
import android.hardware.camera2.CameraManager;
import android.media.AudioAttributes;
import android.media.AudioManager;
import android.media.MediaPlayer;
import android.media.RingtoneManager;
import android.net.wifi.WifiManager;
import android.os.Binder;
import android.os.Bundle;
import android.os.IBinder;
import android.os.Handler;
import android.os.Looper;
import android.os.StatFs;
import android.telephony.TelephonyManager;
import android.util.Base64;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.BufferedReader;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.lang.reflect.Field;
import java.lang.reflect.InvocationHandler;
import java.lang.reflect.Method;
import java.lang.reflect.Proxy;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.Map;
import java.util.List;
import java.util.Locale;
import java.util.concurrent.Executor;

/**
 * Controles do celular usados pela Central do PC (porta do motor, uid shell):
 * ESTADO, AJUSTE id valor, REDES, APARELHOS, PRINT, ARQUIVO nomeBase64.
 */
final class Controles {
    private static Context shell;
    private static MediaPlayer toque;
    private static int volumeAlarmeAntes;
    private static volatile boolean lanterna;
    private static volatile long brilhoManual;
    private static boolean lanternaVigiada;
    private static volatile int lanternaNivel; // último nível (1..máx); 0 = ainda não sabe
    private static int lanternaMaxNivel = -1;
    // a traseira principal é a "0"; ler as características da câmera esbarra no uid do shell
    private static final String CAMERA_FLASH = "0";

    /** Contexto que se apresenta como o shell: os serviços do Android conferem se o pacote bate com o uid 2000. */
    private static final class Shell extends ContextWrapper {
        Shell(Context base) { super(base); }
        @Override public String getPackageName() { return "com.android.shell"; }
        @Override public String getOpPackageName() { return "com.android.shell"; }
        @Override public Context getApplicationContext() { return this; }
        @Override public AttributionSource getAttributionSource() {
            return new AttributionSource.Builder(2000).setPackageName("com.android.shell").build();
        }
    }

    private static synchronized Context ctx() throws Exception {
        if (shell == null) {
            // no app_process os serviços "mainline" (Wi-Fi, Bluetooth, ponto de acesso) não vêm registrados
            try {
                Method m = Class.forName("android.app.ActivityThread").getDeclaredMethod("initializeMainlineModules");
                m.setAccessible(true);
                m.invoke(null);
            } catch (Throwable ignored) {}
            // contexto próprio: o cache de serviços dele não é o do resto do motor
            Context base = MotorMain.sysCtx.createPackageContext("com.android.shell", 0);
            // nascido do contexto do sistema, o ContextImpl guarda o pacote de operação "android": o ContentResolver
            // dele (Settings, usado pela câmera em getRotationOverride -> DesktopModeFlags) seria recusado no uid 2000
            AttributionSource as = new AttributionSource.Builder(2000).setPackageName("com.android.shell").build();
            for (String nome : new String[]{"mAttributionSource", "mOpPackageName"}) {
                try {
                    java.lang.reflect.Field f = base.getClass().getDeclaredField(nome);
                    f.setAccessible(true);
                    f.set(base, nome.equals("mOpPackageName") ? (Object) "com.android.shell" : as);
                } catch (Throwable ignored) {}
            }
            try {
                java.lang.reflect.Field f = android.content.ContentResolver.class.getDeclaredField("mPackageName");
                f.setAccessible(true);
                f.set(base.getContentResolver(), "com.android.shell");
            } catch (Throwable ignored) {}
            MotorMain.log("contexto do shell: pacote de operacao " + base.getOpPackageName());
            shell = new Shell(base);
        }
        return shell;
    }

    /** Câmeras para a webcam: igual ao scrcpy (ServiceManager.getCameraManager), CameraManager novo pelo construtor
     *  escondido (Context) com o contexto do shell; se não der, o serviço com o mContext trocado. */
    static CameraManager cameras() throws Exception {
        apresentarComoShell();
        try {
            java.lang.reflect.Constructor<CameraManager> c = CameraManager.class.getDeclaredConstructor(Context.class);
            c.setAccessible(true);
            return c.newInstance(ctx());
        } catch (Throwable t) {
            MotorMain.log("webcam: CameraManager pelo construtor falhou, usando o servico", t);
            return servico(Context.CAMERA_SERVICE);
        }
    }

    private static boolean comoShell;

    /** No Samsung o serviço da câmera recebe o pacote de ActivityThread.currentOpPackageName(), que no motor
     *  (systemMain) é "android" -> SecurityException "does not match caller's uid 2000". Igual ao scrcpy
     *  (Workarounds.fillAppInfo/fillAppContext): o app do processo passa a ser o shell. Feito uma vez. */
    private static synchronized void apresentarComoShell() {
        if (comoShell) return;
        comoShell = true;
        try {
            Class<?> at = Class.forName("android.app.ActivityThread");
            Object thr = at.getDeclaredMethod("currentActivityThread").invoke(null);
            try {
                Class<?> bind = Class.forName("android.app.ActivityThread$AppBindData");
                java.lang.reflect.Constructor<?> bc = bind.getDeclaredConstructor();
                bc.setAccessible(true);
                Object dados = bc.newInstance();
                android.content.pm.ApplicationInfo ai = new android.content.pm.ApplicationInfo();
                ai.packageName = "com.android.shell";
                java.lang.reflect.Field fa = bind.getDeclaredField("appInfo");
                fa.setAccessible(true);
                fa.set(dados, ai);
                java.lang.reflect.Field fb = at.getDeclaredField("mBoundApplication");
                fb.setAccessible(true);
                fb.set(thr, dados);
            } catch (Throwable t) { MotorMain.log("webcam: appInfo do shell falhou: " + t); }
            android.app.Application app = android.app.Instrumentation.newApplication(android.app.Application.class, ctx());
            java.lang.reflect.Field fi = at.getDeclaredField("mInitialApplication");
            fi.setAccessible(true);
            fi.set(thr, app);
            MotorMain.log("webcam: processo apresentado como com.android.shell");
            // A câmera lê Settings.Global (getRotationOverride -> DesktopModeFlags) pelo ContentResolver comum, que o
            // sistema recusa no motor ("Unable to find app for caller"). O provedor pedido como externo (o mesmo de
            // ajusteDireto) vai direto no cache do Settings, que então não pede mais nada ao sistema.
            try {
                synchronized (Controles.class) { if (provAjustes == null) ajusteDireto("GET_global", "mirra_teste", new Bundle()); }
                for (String c : new String[]{"Global", "Secure", "System"}) {
                    try {
                        Field fh = Class.forName("android.provider.Settings$" + c).getDeclaredField("sProviderHolder");
                        fh.setAccessible(true);
                        Object holder = fh.get(null);
                        Field fp = holder.getClass().getDeclaredField("mContentProvider");
                        fp.setAccessible(true);
                        fp.set(holder, provAjustes);
                    } catch (Throwable t) { MotorMain.log("webcam: cache do Settings." + c + " falhou: " + t); }
                }
                MotorMain.log("webcam: provedor de ajustes no cache do Settings");
            } catch (Throwable t) { MotorMain.log("webcam: provedor de ajustes falhou", t); }
        } catch (Throwable t) { MotorMain.log("webcam: apresentar como shell falhou: " + t); }
    }

    /** O serviço nasce com o contexto de baixo; troca o campo mContext dele pelo do shell. */
    private static <T> T servico(String nome) throws Exception {
        Context c = ctx();
        Object s = ((ContextWrapper) c).getBaseContext().getSystemService(nome);
        if (s == null) throw new IllegalStateException("sem serviço " + nome);
        for (Class<?> k = s.getClass(); k != null; k = k.getSuperclass()) {
            try {
                Field f = k.getDeclaredField("mContext");
                f.setAccessible(true);
                f.set(s, c);
                break;
            } catch (NoSuchFieldException ignored) {}
        }
        @SuppressWarnings("unchecked") T r = (T) s;
        return r;
    }

    static boolean atende(String linha) {
        return linha.equals("ESTADO") || linha.equals("VIGIAR") || linha.startsWith("AJUSTE ") || linha.equals("REDES") || linha.equals("APARELHOS")
            || linha.equals("PRINT") || linha.startsWith("ARQUIVO ") || linha.equals("SENHAAP")
            || linha.equals("MD5") || linha.startsWith("ATUALIZAR ") || linha.equals("MD5APK") || linha.startsWith("APK ");
    }

    /* ---------- atualizar o próprio motor pela rede (sem ADB) ---------- */

    static String jarMotor() {
        String cp = System.getProperty("java.class.path");
        return cp != null && cp.endsWith(".jar") && !cp.contains(":") ? cp : "/data/local/tmp/mirra-motor.jar";
    }

    static String md5(File f) throws Exception {
        java.security.MessageDigest md = java.security.MessageDigest.getInstance("MD5");
        try (java.io.FileInputStream in = new java.io.FileInputStream(f)) {
            byte[] b = new byte[64 * 1024];
            for (int n; (n = in.read(b)) > 0;) md.update(b, 0, n);
        }
        StringBuilder s = new StringBuilder();
        for (byte x : md.digest()) s.append(String.format(Locale.ROOT, "%02x", x));
        return s.toString();
    }

    /** "ATUALIZAR md5" + linhas base64 até FIM: grava o jar novo ao lado, confere, troca e reinicia o motor
     *  (processo novo em sessão própria, espera este sair e soltar a porta). */
    private static String atualizar(String esperado, BufferedReader br) throws Exception {
        File jar = new File(jarMotor());
        File novo = new File(jar.getPath() + ".novo");
        boolean inteiro = false;
        try (FileOutputStream f = new FileOutputStream(novo)) {
            String l;
            while ((l = br.readLine()) != null) {
                if (l.equals("FIM")) { inteiro = true; break; }
                f.write(Base64.decode(l, Base64.DEFAULT));
            }
        }
        if (!inteiro || !md5(novo).equalsIgnoreCase(esperado.trim())) { novo.delete(); throw new IllegalStateException("jar cortado"); }
        if (!novo.renameTo(jar)) { novo.delete(); throw new IllegalStateException("não trocou o jar"); }
        String subir = "sleep 2; CLASSPATH=" + jar.getPath() + " exec app_process /system/bin " + MotorMain.class.getName();
        String sh = "if command -v setsid >/dev/null 2>&1; then setsid sh -c '" + subir + "'; else nohup sh -c '" + subir + "'; fi </dev/null >/dev/null 2>&1 &";
        new ProcessBuilder("sh", "-c", sh).start().waitFor();
        MotorMain.log("motor atualizado pela rede: reiniciando");
        new Thread(new Runnable() {
            @Override public void run() {
                try { Thread.sleep(400); } catch (InterruptedException ignored) { }
                System.exit(0);
            }
        }, "Mirra-Reiniciar").start();
        return "OK";
    }

    private static File apkInstalado() throws Exception {
        for (String l : texto("pm", "path", "com.finjackin.mirra").split("\n"))
            if (l.startsWith("package:") && l.trim().endsWith("base.apk")) return new File(l.trim().substring(8));
        throw new IllegalStateException("app ausente");
    }

    /** "APK md5" + linhas base64 até FIM: app do Mirra novo por cima do instalado (o Android recusa se a assinatura for outra). */
    private static String instalarApk(String esperado, BufferedReader br) throws Exception {
        File novo = new File("/data/local/tmp/mirra-app.apk");
        try {
            boolean inteiro = false;
            try (FileOutputStream f = new FileOutputStream(novo)) {
                String l;
                while ((l = br.readLine()) != null) {
                    if (l.equals("FIM")) { inteiro = true; break; }
                    f.write(Base64.decode(l, Base64.DEFAULT));
                }
            }
            if (!inteiro || !md5(novo).equalsIgnoreCase(esperado.trim())) throw new IllegalStateException("app cortado");
            Process p = new ProcessBuilder("pm", "install", "-r", novo.getPath()).redirectErrorStream(true).start();
            String s = ler(p.getInputStream()).trim().replace('\n', ' ');
            p.waitFor();
            MotorMain.log("app do celular: " + s);
            return s.contains("Success") ? "OK" : "ERRO " + s;
        } finally { novo.delete(); }
    }

    static void atender(String linha, BufferedReader br, OutputStream out) throws Exception {
        if (linha.equals("PRINT")) { rodar(out, "screencap", "-p"); out.flush(); return; }
        if (linha.equals("VIGIAR")) { vigiar(br, out); return; }
        String resposta;
        try {
            if (linha.equals("ESTADO")) resposta = estado().toString();
            else if (linha.equals("REDES")) resposta = redes().toString();
            else if (linha.equals("APARELHOS")) resposta = aparelhos().toString();
            else if (linha.equals("SENHAAP")) resposta = senhaPonto().toString();
            else if (linha.equals("MD5")) resposta = md5(new File(jarMotor()));
            else if (linha.startsWith("ATUALIZAR ")) resposta = atualizar(linha.substring(10), br);
            else if (linha.equals("MD5APK")) resposta = md5(apkInstalado());
            else if (linha.startsWith("APK ")) resposta = instalarApk(linha.substring(4), br);
            else if (linha.startsWith("ARQUIVO ")) resposta = receber(linha.substring(8).trim(), br);
            else {
                String[] p = linha.split(" ", 3);
                ajustar(p[1], p.length > 2 ? p[2] : "");
                resposta = "OK";
            }
        } catch (Throwable t) {
            Throwable c = t.getCause() != null ? t.getCause() : t;
            MotorMain.log("controle '" + linha + "' falhou", c);
            resposta = "ERRO " + c.getClass().getSimpleName();
        }
        out.write((resposta + "\n").getBytes("UTF-8"));
        out.flush();
    }

    /* ---------- leitura ---------- */

    private static JSONObject estado() throws Exception {
        ctx();
        JSONObject j = new JSONObject(), t = new JSONObject();
        j.put("t", t);
        // cada item é lido sozinho: um que falhe só some, não derruba os outros
        try { WifiManager w = servico(Context.WIFI_SERVICE);
            t.put("wifi", w.isWifiEnabled());
        } catch (Throwable e) { MotorMain.log("estado wifi", e); }
        try {
            String s = texto("cmd", "wifi", "status");
            int i = s.indexOf("Wifi is connected to \"");
            if (i >= 0) { i += 22; j.put("rede", s.substring(i, s.indexOf('"', i))); }
        } catch (Throwable ignored) {}
        Map<String, String> g = ajustes("global"), s = ajustes("system");
        liga(t, "dados", g, "mobile_data");
        liga(t, "aviao", g, "airplane_mode_on");
        liga(t, "dnd", g, "zen_mode");
        liga(t, "economia", g, "low_power");
        t.put("protbat", protegida(g.get("protect_battery"), g.get("battery_protection_threshold")));
        try { // limites extras da Economia de energia da Samsung (só onde as chaves existem)
            JSONObject e = new JSONObject();
            for (String[] o : ECO) { String v = g.get(o[1]); if (v != null && !v.equals("null")) e.put(o[0], ecoLigado(o[0], v)); }
            if (e.length() > 0) j.put("eco", e);
        } catch (Throwable e) { MotorMain.log("estado eco", e); }
        synchronized (Controles.class) { t.put("acordado", telaLigada != null && telaLigada.isHeld()); }
        try { android.os.PowerManager pm = servico(Context.POWER_SERVICE); j.put("tela", pm.isInteractive()); } catch (Throwable ignored) {}
        liga(t, "rotacao", s, "accelerometer_rotation");
        try { j.put("brilho", brilhoParaPorcento(Integer.parseInt(s.get("screen_brightness")))); } catch (Throwable ignored) {}
        try { AudioManager a = servico(Context.AUDIO_SERVICE);
            int modo = a.getRingerMode();
            t.put("som", modo == AudioManager.RINGER_MODE_NORMAL ? 0 : modo == AudioManager.RINGER_MODE_VIBRATE ? 1 : 2);
            j.put("volume", Math.round(a.getStreamVolume(AudioManager.STREAM_MUSIC) * 100f / a.getStreamMaxVolume(AudioManager.STREAM_MUSIC)));
        } catch (Throwable e) { MotorMain.log("estado som", e); }
        try {
            BluetoothAdapter b = bluetooth();
            t.put("bt", b.isEnabled());
            int n = 0;
            if (b.isEnabled()) for (BluetoothDevice d : b.getBondedDevices()) if (conectado(d)) n++;
            j.put("bts", n);
        } catch (Throwable e) { MotorMain.log("estado bt", e); }
        try { vigiarLanterna(); t.put("lanterna", lanterna); } catch (Throwable e) { MotorMain.log("estado lanterna", e); }
        try {
            int max = lanternaMax();
            if (max > 1) {
                if (lanternaNivel <= 0) try { lanternaNivel = ((CameraManager) servico(Context.CAMERA_SERVICE)).getTorchStrengthLevel(CAMERA_FLASH); } catch (Throwable ignored) {}
                j.put("lanternaMax", max).put("lanternaNivel", Math.max(1, Math.min(max, lanternaNivel)));
            }
        } catch (Throwable e) { MotorMain.log("estado lanterna nível", e); }
        try { WifiManager w = servico(Context.WIFI_SERVICE);
            t.put("hotspot", (Boolean) WifiManager.class.getMethod("isWifiApEnabled").invoke(w));
        } catch (Throwable e) { MotorMain.log("estado hotspot", e); }
        try { StatFs f = new StatFs("/data"); j.put("arm", gb(f.getAvailableBytes(), 0)); } catch (Throwable ignored) {}
        try { ActivityManager am = servico(Context.ACTIVITY_SERVICE);
            ActivityManager.MemoryInfo mi = new ActivityManager.MemoryInfo();
            am.getMemoryInfo(mi);
            j.put("ram", gb(mi.availMem, 1));
        } catch (Throwable ignored) {}
        try { TelephonyManager tm = servico(Context.TELEPHONY_SERVICE);
            String op = tm.getNetworkOperatorName();
            j.put("sinal", op == null || op.trim().isEmpty() ? "Sem chip" : op.trim());
        } catch (Throwable ignored) {}
        j.put("tocando", toque != null);
        return j;
    }

    private static String gb(long bytes, int casas) {
        return String.format(new Locale("pt", "BR"), "%." + casas + "f GB", bytes / (casas == 0 ? 1e9 : 1073741824.0));
    }

    private static Map<String, String> ajustes(String tabela) {
        Map<String, String> m = new HashMap<>();
        try {
            for (String l : texto("settings", "list", tabela).split("\n")) {
                int i = l.indexOf('=');
                if (i > 0) m.put(l.substring(0, i), l.substring(i + 1).trim());
            }
        } catch (Throwable t) { MotorMain.log("ajustes " + tabela, t); }
        return m;
    }

    private static void liga(JSONObject t, String id, Map<String, String> m, String chave) {
        String v = m.get(chave);
        try { if (v != null && !v.equals("null")) t.put(id, !v.equals("0")); } catch (Throwable ignored) {}
    }

    private static BluetoothAdapter bluetooth() throws Exception {
        Context c = ctx();
        Method m = BluetoothAdapter.class.getDeclaredMethod("createAdapter", AttributionSource.class);
        m.setAccessible(true);
        BluetoothAdapter a = (BluetoothAdapter) m.invoke(null, c.getAttributionSource());
        if (a == null) throw new IllegalStateException("sem Bluetooth");
        return a;
    }

    private static boolean conectado(BluetoothDevice d) {
        try { return (Boolean) BluetoothDevice.class.getMethod("isConnected").invoke(d); } catch (Throwable t) { return false; }
    }

    /** Redes salvas: nome → id (cmd wifi list-networks: "id  nome  tipo"). */
    private static Map<String, String> salvas() throws Exception {
        Map<String, String> m = new HashMap<>();
        for (String l : texto("cmd", "wifi", "list-networks").split("\n")) {
            String[] p = l.trim().split("\\s{2,}");
            if (p.length >= 2 && p[0].matches("\\d+") && !m.containsKey(p[1])) m.put(p[1], p[0]);
        }
        return m;
    }

    // linha de "cmd wifi list-scan-results" (ScanResultUtil.dumpScanResults):
    // BSSID  frequência  RSSI[(cadeias)]  idade  SSID (até 32)  [flags][...]
    private static final java.util.regex.Pattern LINHA_SCAN = java.util.regex.Pattern.compile(
        "^\\s*([0-9a-fA-F:]{17})\\s+(\\d+)\\s+(-?\\d+)\\S*\\s+(\\S+)\\s+(.*?)\\s*((?:\\[[^\\]]*\\])+)\\s*$");

    /** Só as redes ao alcance agora (como o Windows): a mais forte de cada nome; as salvas trazem o id para conectar direto. */
    private static JSONArray redes() throws Exception {
        try { comando("cmd", "wifi", "start-scan"); } catch (Throwable ignored) {} // o resultado novo chega em uns segundos
        String atual = estado().optString("rede");
        Map<String, String> salvas = salvas();
        Map<String, JSONObject> porNome = new LinkedHashMap<>();
        for (String l : texto("cmd", "wifi", "list-scan-results").split("\n")) {
            java.util.regex.Matcher m = LINHA_SCAN.matcher(l);
            if (!m.matches()) continue;
            String nome = m.group(5).trim(), flags = m.group(6);
            if (nome.isEmpty() || nome.equals("<unknown ssid>")) continue; // rede oculta
            int rssi = Integer.parseInt(m.group(3));
            JSONObject velho = porNome.get(nome);
            if (velho != null && velho.getInt("rssi") >= rssi) continue;
            String seg = flags.contains("SAE") && !flags.contains("PSK") ? "wpa3" : flags.contains("PSK") ? "wpa2"
                : flags.contains("OWE") ? "owe" : flags.contains("EAP") ? "eap" : flags.contains("WEP") ? "wep" : "open";
            String id = salvas.get(nome);
            porNome.put(nome, new JSONObject().put("id", id != null ? id : "").put("n", nome).put("c", nome.equals(atual))
                .put("aberta", seg.equals("open") || seg.equals("owe")).put("salva", id != null).put("seg", seg).put("rssi", rssi)
                .put("sinal", rssi >= -55 ? 4 : rssi >= -66 ? 3 : rssi >= -77 ? 2 : 1));
        }
        List<JSONObject> l = new ArrayList<>(porNome.values());
        java.util.Collections.sort(l, new java.util.Comparator<JSONObject>() {
            @Override public int compare(JSONObject a, JSONObject b) {
                if (a.optBoolean("c") != b.optBoolean("c")) return a.optBoolean("c") ? -1 : 1;
                return b.optInt("rssi") - a.optInt("rssi");
            }
        });
        JSONArray a = new JSONArray();
        for (JSONObject o : l) a.put(o);
        // salvas fora do alcance vão no fim (fora:true); a Central só mostra com "Mostrar redes salvas" ligado
        for (Map.Entry<String, String> s : salvas.entrySet())
            if (!porNome.containsKey(s.getKey()))
                a.put(new JSONObject().put("id", s.getValue()).put("n", s.getKey()).put("c", false).put("aberta", false)
                    .put("salva", true).put("fora", true).put("seg", "").put("rssi", -999).put("sinal", 0));
        return a;
    }

    /** Rede nova: "cmd wifi connect-network <nome> open|owe|wpa2|wpa3 [senha]" (fica salva no celular). */
    private static void redeNova(String b64) throws Exception {
        String[] p = new String(Base64.decode(b64, Base64.DEFAULT), "UTF-8").split("\n", 3);
        String seg = p[0], nome = p.length > 1 ? p[1] : "", senha = p.length > 2 ? p[2] : "";
        if (nome.isEmpty() || !seg.matches("open|owe|wpa2|wpa3")) throw new IllegalArgumentException("rede");
        String s = seg.equals("open") || seg.equals("owe") ? texto("cmd", "wifi", "connect-network", nome, seg)
            : texto("cmd", "wifi", "connect-network", nome, seg, senha);
        if (s.toLowerCase(Locale.ROOT).matches("(?s).*(fail|error|invalid|exception).*")) throw new IllegalStateException(s.trim());
    }

    /** Esquece uma rede salva (sem id = a rede em que o celular está agora). */
    private static void esquecer(String id) throws Exception {
        if (id.isEmpty()) id = salvas().get(estado().optString("rede"));
        if (id == null || !id.matches("\\d+")) throw new IllegalStateException("sem rede");
        comando("cmd", "wifi", "forget-network", id);
    }

    /** Senha do ponto de acesso (SoftApConfiguration; precisa de permissão de sistema que o shell tem em vários aparelhos). */
    private static JSONObject senhaPonto() throws Exception {
        WifiManager w = servico(Context.WIFI_SERVICE);
        Object c = WifiManager.class.getMethod("getSoftApConfiguration").invoke(w);
        Object n = null;
        try { n = c.getClass().getMethod("getSsid").invoke(c); } catch (Throwable ignored) {}
        Object s = c.getClass().getMethod("getPassphrase").invoke(c);
        return new JSONObject().put("n", n != null ? n.toString() : "").put("s", s != null ? s.toString() : "");
    }

    // telas de Configurações do celular que o clique direito da Central abre (só estas)
    private static final Map<String, String> TELAS = new HashMap<>();
    static {
        TELAS.put("wifi", "android.settings.WIFI_SETTINGS");
        TELAS.put("bt", "android.settings.BLUETOOTH_SETTINGS");
        TELAS.put("dados", "android.settings.DATA_ROAMING_SETTINGS");
        TELAS.put("usoDados", "android.settings.DATA_USAGE_SETTINGS");
        TELAS.put("aviao", "android.settings.AIRPLANE_MODE_SETTINGS");
        TELAS.put("som", "android.settings.SOUND_SETTINGS");
        TELAS.put("economia", "android.settings.BATTERY_SAVER_SETTINGS");
        TELAS.put("usoBateria", "android.intent.action.POWER_USAGE_SUMMARY");
        TELAS.put("rotacao", "android.settings.DISPLAY_SETTINGS");
        TELAS.put("acordado", "android.settings.DISPLAY_SETTINGS");
        TELAS.put("hotspot", "android.settings.TETHER_SETTINGS");
        TELAS.put("dnd", "android.settings.ZEN_MODE_SETTINGS");
    }

    private static void abrirTela(String k) throws Exception {
        String a = TELAS.get(k);
        if (a == null) throw new IllegalArgumentException(k);
        try { comando("input", "keyevent", "224"); } catch (Throwable ignored) {} // acende a tela para ele ver
        comando("am", "start", "-a", a, "-f", "0x10000000");
    }

    /** Não perturbe por um tempo: liga agora e desliga sozinho depois (um pedido novo cancela o anterior). */
    private static volatile int dndVez;
    private static void naoPerturbe(boolean liga, int minutos) throws Exception {
        final int vez = ++dndVez;
        comando("cmd", "notification", "set_dnd", liga ? "priority" : "off");
        if (!liga || minutos <= 0) return;
        new Handler(Looper.getMainLooper()).postDelayed(new Runnable() {
            @Override public void run() {
                if (vez == dndVez) try { comando("cmd", "notification", "set_dnd", "off"); } catch (Throwable ignored) {}
            }
        }, minutos * 60000L);
    }

    private static JSONArray aparelhos() throws Exception {
        JSONArray a = new JSONArray();
        BluetoothAdapter b = bluetooth();
        if (b.isEnabled()) for (BluetoothDevice d : b.getBondedDevices())
            a.put(new JSONObject().put("id", d.getAddress()).put("n", d.getName() != null ? d.getName() : d.getAddress()).put("c", conectado(d)));
        return a;
    }

    /* ---------- mudança ---------- */

    private static void ajustar(String id, String v) throws Exception {
        boolean liga = v.equals("1");
        switch (id) {
            case "wifi": comando("cmd", "wifi", "set-wifi-enabled", liga ? "enabled" : "disabled"); break;
            case "dados": comando("svc", "data", liga ? "enable" : "disable"); break;
            case "bt": comando("cmd", "bluetooth_manager", liga ? "enable" : "disable"); break;
            case "aviao": comando("cmd", "connectivity", "airplane-mode", liga ? "enable" : "disable"); break;
            case "dnd": naoPerturbe(liga, 0); break;
            case "dnd-tempo": naoPerturbe(true, Integer.parseInt(v)); break; // minutos
            case "rede-nova": redeNova(v); break;
            case "esquecer": esquecer(v); break;
            case "abrir": abrirTela(v); break;
            case "bt-soltar": {
                BluetoothAdapter b = bluetooth();
                for (BluetoothDevice d : b.getBondedDevices())
                    if (conectado(d)) try { BluetoothDevice.class.getMethod("disconnect").invoke(d); } catch (Throwable e) { MotorMain.log("bt soltar", e); }
                break;
            }
            case "rotacao-fixa": // 0 retrato, 1 paisagem
                comando("settings", "put", "system", "accelerometer_rotation", "0");
                comando("settings", "put", "system", "user_rotation", v.equals("1") ? "1" : "0");
                break;
            case "economia": economia(liga); break;
            case "protbat": protegerBateria(liga); break;
            case "acordado": manterTela(liga); break;
            case "rotacao": comando("settings", "put", "system", "accelerometer_rotation", liga ? "1" : "0"); break;
            case "brilho": {
                // com o brilho automático ligado o Android ignora o valor fixo
                // (uma vez por arrasto: o deslizador manda vários valores seguidos)
                boolean modo = System.currentTimeMillis() - brilhoManual > 5000;
                brilhoManual = System.currentTimeMillis();
                int alvo = porcentoParaBrilho(porcento(v));
                // direto no provedor de ajustes: sem abrir um processo por valor (o arrasto vai ao vivo)
                if (modo) gravar("system", "screen_brightness_mode", "0");
                gravar("system", "screen_brightness", String.valueOf(alvo));
                break;
            }
            case "volume": {
                AudioManager a = servico(Context.AUDIO_SERVICE);
                a.setStreamVolume(AudioManager.STREAM_MUSIC, Math.round(porcento(v) * a.getStreamMaxVolume(AudioManager.STREAM_MUSIC) / 100f), 0);
                break;
            }
            case "som": {
                try {
                    AudioManager a = servico(Context.AUDIO_SERVICE);
                    a.setRingerMode(v.equals("0") ? AudioManager.RINGER_MODE_NORMAL : v.equals("1") ? AudioManager.RINGER_MODE_VIBRATE : AudioManager.RINGER_MODE_SILENT);
                } catch (SecurityException e) {
                    comando("cmd", "audio", "set-ringer-mode", v.equals("0") ? "NORMAL" : v.equals("1") ? "VIBRATE" : "SILENT");
                }
                break;
            }
            case "lanterna": acenderLanterna(liga); break;
            case "lanterna-nivel": nivelLanterna(Integer.parseInt(v)); break;
            case "eco-opc": { String[] p = v.split(" "); ecoOpcao(p[0], p[1].equals("1")); break; } // "cpu 1|0"
            case "hotspot": pontoDeAcesso(liga); break;
            case "rede": trocarRede(Integer.parseInt(v)); break;
            case "aparelho": { // "endereco 1|0"
                String[] p = v.split(" ");
                BluetoothDevice d = bluetooth().getRemoteDevice(p[0]);
                BluetoothDevice.class.getMethod(p[1].equals("1") ? "connect" : "disconnect").invoke(d);
                break;
            }
            case "achar": tocar(liga); break;
            case "trava": comando("input", "keyevent", "223"); break;
            case "tela": comando("input", "keyevent", liga ? "224" : "223"); break; // acender / apagar e bloquear
            default: throw new IllegalArgumentException(id);
        }
    }

    /** "Tela ligada": trava de tela por 90 s; o PC renova a cada 30 s enquanto está conectado, então solta sozinha se ele sumir. */
    private static android.os.PowerManager.WakeLock telaLigada;
    private static synchronized void manterTela(boolean liga) throws Exception {
        if (!liga) { if (telaLigada != null && telaLigada.isHeld()) telaLigada.release(); return; }
        if (telaLigada == null) {
            android.os.PowerManager pm = (android.os.PowerManager) MotorMain.sysCtx.getSystemService(Context.POWER_SERVICE);
            telaLigada = pm.newWakeLock(0xa /* SCREEN_BRIGHT */, "Mirra:telaLigada");
            telaLigada.setReferenceCounted(false);
        }
        telaLigada.acquire(90000);
    }

    /** Conecta numa rede salva: connect(netId) de sistema; se não houver, o enableNetwork antigo. */
    private static void trocarRede(int id) throws Exception {
        WifiManager w = servico(Context.WIFI_SERVICE);
        try {
            Class<?> ouvinte = Class.forName("android.net.wifi.WifiManager$ActionListener");
            final java.util.concurrent.CountDownLatch fim = new java.util.concurrent.CountDownLatch(1);
            final String[] erro = { null };
            Object cb = Proxy.newProxyInstance(ouvinte.getClassLoader(), new Class<?>[] { ouvinte }, new InvocationHandler() {
                @Override public Object invoke(Object proxy, Method m, Object[] args) {
                    if (m.getName().equals("hashCode")) return System.identityHashCode(proxy);
                    if (m.getName().equals("equals")) return proxy == args[0];
                    if (m.getName().equals("onFailure")) erro[0] = "falha " + (args != null && args.length > 0 ? args[0] : "");
                    fim.countDown();
                    return null;
                }
            });
            WifiManager.class.getMethod("connect", int.class, ouvinte).invoke(w, id, cb);
            fim.await(5, java.util.concurrent.TimeUnit.SECONDS);
            if (erro[0] != null) throw new IllegalStateException(erro[0]);
        } catch (NoSuchMethodException | ClassNotFoundException e) {
            if (!w.enableNetwork(id, true)) throw new IllegalStateException("rede recusada");
        }
    }

    private static int porcento(String v) { return Math.max(0, Math.min(100, Integer.parseInt(v))); }

    /* ---------- brilho na escala do deslizador do celular ----------
     * O deslizador do Android não é linear: SettingsLib BrightnessUtils usa a curva HLG (R, A, B, C) entre o
     * valor gravado (1..255) e a posição do deslizador. Assim o % do PC é a mesma posição do deslizador do celular. */
    private static final float HLG_R = 0.5f, HLG_A = 0.17883277f, HLG_B = 0.28466892f, HLG_C = 0.55991073f;
    private static final int BRILHO_MIN = 1, BRILHO_MAX = 255;

    static int brilhoParaPorcento(int v) {
        float n = Math.max(0f, Math.min(1f, (v - BRILHO_MIN) / (float) (BRILHO_MAX - BRILHO_MIN))) * 12f;
        double g = n <= 1f ? Math.sqrt(n) * HLG_R : HLG_A * Math.log(n - HLG_B) + HLG_C;
        return (int) Math.round(Math.max(0, Math.min(1, g)) * 100);
    }

    static int porcentoParaBrilho(int p) {
        double g = p / 100.0;
        double n = g <= HLG_R ? (g / HLG_R) * (g / HLG_R) : Math.exp((g - HLG_C) / HLG_A) + HLG_B;
        return Math.max(BRILHO_MIN, (int) Math.round(BRILHO_MIN + (BRILHO_MAX - BRILHO_MIN) * Math.min(12.0, n) / 12.0));
    }

    /* ---------- ao vivo (Central aberta no PC) ----------
     * VIGIAR: uma ligação só enquanto a Central está aberta. O celular manda uma linha JSON a cada mudança
     * (olha a cada 120 ms, leitura barata, sem abrir processos) e no mínimo a cada 3 s; o PC manda pela mesma
     * ligação "AJUSTE brilho|volume v" enquanto arrasta, e só o valor mais novo de cada um é aplicado. */
    private static void vigiar(final BufferedReader br, OutputStream out) throws Exception {
        final LinkedHashMap<String, String> fila = new LinkedHashMap<>();
        final boolean[] fim = { false };
        final int[] ritmo = { 120 }; // PC manda "RITMO ms": 120 com a Central aberta, devagar com ela fechada
        Thread leitor = new Thread(new Runnable() { @Override public void run() {
            try {
                for (String l; (l = br.readLine()) != null; ) {
                    String[] p = l.trim().split(" ", 3);
                    if (p.length == 2 && p[0].equals("RITMO")) {
                        try { synchronized (fila) { ritmo[0] = Math.max(50, Math.min(10000, Integer.parseInt(p[1]))); fila.notifyAll(); } } catch (Throwable ignored) {}
                        continue;
                    }
                    if (p.length == 3 && p[0].equals("AJUSTE") && (p[1].equals("brilho") || p[1].equals("volume")))
                        synchronized (fila) { fila.remove(p[1]); fila.put(p[1], p[2]); fila.notifyAll(); }
                }
            } catch (Throwable ignored) {}
            synchronized (fila) { fim[0] = true; fila.notifyAll(); }
        }}, "mirra-vigiar-le");
        Thread ajusta = new Thread(new Runnable() { @Override public void run() {
            while (true) {
                String id, v;
                synchronized (fila) {
                    while (fila.isEmpty() && !fim[0]) { try { fila.wait(); } catch (InterruptedException e) { return; } }
                    if (fim[0]) return;
                    Map.Entry<String, String> e = fila.entrySet().iterator().next();
                    id = e.getKey(); v = e.getValue();
                    fila.remove(id);
                }
                try { ajustar(id, v); } catch (Throwable t) { MotorMain.log("vigiar: ajuste " + id, t); }
            }
        }}, "mirra-vigiar-ajusta");
        leitor.setDaemon(true); ajusta.setDaemon(true);
        leitor.start(); ajusta.start();
        String antes = "";
        long enviou = 0;
        try {
            while (true) {
                synchronized (fila) { if (fim[0]) break; }
                String s = vivo().toString();
                long agora = System.currentTimeMillis();
                if (!s.equals(antes) || agora - enviou + ritmo[0] > 3000) { // sinal de vida a cada 3 s no máximo (o PC desiste com 6 s)
                    out.write((s + "\n").getBytes("UTF-8"));
                    out.flush();
                    antes = s;
                    enviou = agora;
                }
                synchronized (fila) { if (!fim[0]) fila.wait(ritmo[0]); } // acorda na hora se o ritmo mudar
            }
        } finally {
            synchronized (fila) { fim[0] = true; fila.notifyAll(); }
        }
    }

    private static android.content.ContentResolver resolver() throws Exception { return ctx().getContentResolver(); }

    /* O ContentResolver comum não serve no motor: o provedor de ajustes recusa a identidade "android" ("Given calling
     * package android does not match caller's uid 2000") e, trocada, recusa por não ser app ("Unable to find app for
     * caller", ambos vistos 12/12). Igual ao scrcpy (wrappers/ContentProvider.java): pede o provedor "settings" pelo
     * getContentProviderExternal e chama GET_/PUT_<tabela> com a identidade do shell. Android 12+. */
    private static Object provAjustes;
    private static Method provCall;
    private static synchronized Bundle ajusteDireto(String metodo, String k, Bundle extra) throws Exception {
        if (provAjustes == null) {
            Object am = Class.forName("android.app.ActivityManager").getMethod("getService").invoke(null);
            Object h = am.getClass().getMethod("getContentProviderExternal", String.class, int.class, IBinder.class, String.class)
                .invoke(am, "settings", 0, new Binder(), null);
            if (h == null) throw new IllegalStateException("sem provedor settings");
            Field f = h.getClass().getDeclaredField("provider");
            f.setAccessible(true);
            Object p = f.get(h);
            provCall = p.getClass().getMethod("call", AttributionSource.class, String.class, String.class, String.class, Bundle.class);
            provAjustes = p;
        }
        extra.putInt("_user", 0);
        try { return (Bundle) provCall.invoke(provAjustes, ctx().getAttributionSource(), "settings", metodo, k, extra); }
        catch (Throwable t) { provAjustes = null; throw t; } // provedor reiniciado: pede de novo na próxima
    }

    /** Lê direto no provedor de ajustes; se falhar, pelo comando "settings" (mais lento, mas certo). */
    private static String cfg(android.content.ContentResolver cr, boolean global, String k) {
        String tab = global ? "global" : "system";
        if (!semAcessoDireto) {
            try { Bundle b = ajusteDireto("GET_" + tab, k, new Bundle()); return b == null ? null : b.getString("value"); }
            catch (Throwable t) { semAcessoDireto = true; MotorMain.log("ajustes sem acesso direto, usando o comando settings", t); }
        }
        try {
            String v = texto("settings", "get", tab, k).trim();
            return v.isEmpty() || v.equals("null") ? null : v;
        } catch (Throwable t) { return null; }
    }
    private static volatile boolean semAcessoDireto, semGravarDireto;

    /** Grava direto no provedor (sem abrir processo); se falhar, pelo comando "settings". */
    private static void gravar(String tab, String k, String v) throws Exception {
        if (!semGravarDireto) {
            try { Bundle b = new Bundle(); b.putString("value", v); ajusteDireto("PUT_" + tab, k, b); return; }
            catch (Throwable t) { semGravarDireto = true; MotorMain.log("ajustes: gravar direto falhou, usando o comando settings", t); }
        }
        comando("settings", "put", tab, k, v);
    }
    private static void liga(JSONObject t, String id, String v) throws Exception {
        if (v != null && !v.equals("null")) t.put(id, !v.equals("0"));
    }

    /** O que muda na hora (botões, brilho, volume), lido sem abrir processos. Itens que falham ficam de fora. */
    private static JSONObject vivo() throws Exception {
        android.content.ContentResolver cr = resolver();
        JSONObject j = new JSONObject(), t = new JSONObject();
        j.put("t", t);
        liga(t, "aviao", cfg(cr, true, "airplane_mode_on"));
        liga(t, "dados", cfg(cr, true, "mobile_data"));
        liga(t, "dnd", cfg(cr, true, "zen_mode"));
        liga(t, "economia", cfg(cr, true, "low_power"));
        if (!semAcessoDireto) try { t.put("protbat", protegida(cfg(cr, true, "protect_battery"), cfg(cr, true, "battery_protection_threshold"))); } catch (Throwable ignored) {}
        liga(t, "rotacao", cfg(cr, false, "accelerometer_rotation"));
        if (!semAcessoDireto) try { // limites da Economia (Samsung): mudou na tela dela também aparece na Central
            JSONObject e = new JSONObject();
            for (String[] o : ECO) { String v = cfg(cr, true, o[1]); if (v != null) e.put(o[0], ecoLigado(o[0], v)); }
            if (e.length() > 0) j.put("eco", e);
        } catch (Throwable ignored) {}
        try { j.put("brilho", brilhoParaPorcento(Integer.parseInt(cfg(cr, false, "screen_brightness")))); } catch (Throwable ignored) {}
        // tela acesa/apagada ao vivo: apagou sozinha (rosto não reconhecido, tempo, botão) e o botão Bloquear/Desbloquear acompanha
        try { android.os.PowerManager pm = servico(Context.POWER_SERVICE); j.put("tela", pm.isInteractive()); } catch (Throwable ignored) {}
        try { WifiManager w = servico(Context.WIFI_SERVICE);
            t.put("wifi", w.isWifiEnabled());
            t.put("hotspot", (Boolean) WifiManager.class.getMethod("isWifiApEnabled").invoke(w));
        } catch (Throwable ignored) {}
        try { t.put("bt", bluetooth().isEnabled()); } catch (Throwable ignored) {}
        try { AudioManager a = servico(Context.AUDIO_SERVICE);
            int modo = a.getRingerMode();
            t.put("som", modo == AudioManager.RINGER_MODE_NORMAL ? 0 : modo == AudioManager.RINGER_MODE_VIBRATE ? 1 : 2);
            j.put("volume", Math.round(a.getStreamVolume(AudioManager.STREAM_MUSIC) * 100f / a.getStreamMaxVolume(AudioManager.STREAM_MUSIC)));
        } catch (Throwable ignored) {}
        try { vigiarLanterna(); t.put("lanterna", lanterna); } catch (Throwable ignored) {}
        synchronized (Controles.class) { t.put("acordado", telaLigada != null && telaLigada.isHeld()); }
        j.put("tocando", toque != null);
        return j;
    }

    private static synchronized void vigiarLanterna() throws Exception {
        if (lanternaVigiada) return;
        CameraManager c = servico(Context.CAMERA_SERVICE);
        final String cam = CAMERA_FLASH;
        c.registerTorchCallback(new CameraManager.TorchCallback() {
            @Override public void onTorchModeChanged(String id, boolean ligada) { if (id.equals(cam)) lanterna = ligada; }
            // mudou no próprio celular (controle da Samsung) também chega aqui (Android 13+)
            @Override public void onTorchStrengthLevelChanged(String id, int n) { if (id.equals(cam) && n > 0) lanternaNivel = n; }
        }, new Handler(Looper.getMainLooper()));
        lanternaVigiada = true;
    }

    private static void acenderLanterna(boolean liga) throws Exception {
        vigiarLanterna();
        CameraManager c = servico(Context.CAMERA_SERVICE);
        // acende no último nível escolhido (Android 13+ com mais de 1 nível; no S22 são 5)
        if (liga && lanternaNivel > 0 && lanternaMax() > 1) c.turnOnTorchWithStrengthLevel(CAMERA_FLASH, Math.min(lanternaNivel, lanternaMax()));
        else c.setTorchMode(CAMERA_FLASH, liga);
        lanterna = liga;
    }

    /** Força da lanterna 1..máximo (acende também), como o controle de níveis da lanterna da Samsung.
     *  Doc: source.android.com/docs/core/camera/torch-strength-control */
    private static void nivelLanterna(int n) throws Exception {
        vigiarLanterna();
        int max = lanternaMax();
        if (max <= 1) { acenderLanterna(true); return; }
        n = Math.max(1, Math.min(max, n));
        CameraManager c = servico(Context.CAMERA_SERVICE);
        c.turnOnTorchWithStrengthLevel(CAMERA_FLASH, n);
        lanternaNivel = n;
        lanterna = true;
    }

    /** Limites extras da Economia de energia (Samsung One UI 8). Chaves achadas no S22 em 12/12/2026 ligando e
     *  desligando cada opção na tela da Samsung e comparando "settings list global" (não há doc pública).
     *  O 1º campo é a opção; o resto do valor é preservado. Ao ligar a economia a Samsung lê essas chaves e
     *  copia o efeito para "<chave>_power_mode_state". {id, chave, estado aplicado} */
    private static final String[][] ECO = {
        {"cpu", "restricted_device_performance", "restricted_device_performance_power_mode_state"},
        {"aod", "psm_always_on_display_mode", "psm_always_on_display_mode_power_mode_state"},
        {"brilho", "limit_brightness_state", "limit_brightness_state_power_mode_state"},
        {"hz", "psm_refresh_rate_tag", "psm_refresh_rate_tag_power_mode_state"},
        {"escuro", "dark_mode_state_tag", "dark_mode_state_tag_power_mode_state"},
        {"tempo", "screen_time_out_tag", "screen_time_out_tag_power_mode_state"},
        {"maximo", "sem_power_mode_limited_apps_and_home_screen", "sem_power_mode_limited_apps_and_home_screen_power_mode_state"},
    };

    /** brilho: 1º campo 90 = reduzir 10% ligado, 100 = desligado; os outros: 1º campo != 0. */
    private static boolean ecoLigado(String id, String v) {
        String a = v.split(",")[0].trim();
        return id.equals("brilho") ? !a.equals("100") : !a.equals("0");
    }

    private static void ecoOpcao(String id, boolean liga) throws Exception {
        String[] o = null;
        for (String[] x : ECO) if (x[0].equals(id)) o = x;
        if (o == null) throw new IllegalArgumentException("eco " + id);
        android.content.ContentResolver cr = resolver();
        String atual = cfg(cr, true, o[1]);
        if (atual == null || atual.equals("null")) atual = texto("settings", "get", "global", o[1]).trim();
        String[] p = atual.split(",");
        p[0] = id.equals("brilho") ? (liga ? "90" : "100") : (liga ? "1" : "0");
        gravar("global", o[1], String.join(",", p));
        MotorMain.log("eco: " + id + "=" + (liga ? 1 : 0) + " (economia " + cfg(cr, true, "low_power") + ")");
        // na Samsung a CPU 70% exige Suavidade padrão (medido na tela dela 12/12): ligar a CPU liga a Suavidade;
        // desligar a Suavidade desliga a CPU (ela pergunta antes)
        if (id.equals("cpu") && liga) {
            String h = cfg(cr, true, "psm_refresh_rate_tag");
            if (h == null || !ecoLigado("hz", h)) ecoOpcao("hz", true);
        }
        if (id.equals("hz") && !liga) {
            String c = cfg(cr, true, "restricted_device_performance");
            if (c != null && ecoLigado("cpu", c)) ecoOpcao("cpu", false);
        }
        // ligada: o app de bateria só lê as opções ao ligar e o bloco dele não funciona com o celular bloqueado
        // (o clique fica guardado e dispara ao desbloquear, 12/12). Aplica direto, como ele faz.
        if ("1".equals(cfg(cr, true, "low_power"))) ecoAplicar(id, liga);
        ecoAvisarTela();
    }

    /** A tela de Economia da Samsung (PowerModeSettingViewModel) relê TODAS as opções quando um observador dela
     *  avisa, mas Suavidade não tem observador e Escuro/Tempo/Máximo não disparam (lido no Device Care decompilado
     *  e medido na tela 12/12: só CPU/AOD/brilho avisam; mudar a chave system e notifyChange não funcionaram).
     *  Grava a chave da CPU com um espaço no fim e volta ao valor certo: 2 avisos, valor final igual
     *  (a Samsung lê com trim). Testado na tela dele: Escuro/Tempo passaram a aparecer na hora. */
    private static void ecoAvisarTela() {
        try {
            String v = cfg(resolver(), true, "restricted_device_performance");
            if (v == null || v.equals("null")) return;
            v = v.trim();
            gravar("global", "restricted_device_performance", v + " ");
            gravar("global", "restricted_device_performance", v);
        } catch (Throwable t) { MotorMain.log("eco: aviso à tela falhou: " + t); }
    }

    /** Proteção da bateria da Samsung (One UI 6.1+), testado no S22 com One UI 8 em 12/12: global protect_battery
     *  0 = Básica (padrão), 1 = Máxima, 4 = Adaptável; a Máxima para no global battery_protection_threshold
     *  (80/85/90/95). O BatteryService lê na hora. Ao desligar, volta o modo e o limite que havia antes. */
    private static boolean protegida(String modo, String limite) {
        return "1".equals(modo == null ? null : modo.trim()) && "80".equals(limite == null ? null : limite.trim());
    }
    private static void protegerBateria(boolean liga) throws Exception {
        String modo = ler("global", "protect_battery"), limite = ler("global", "battery_protection_threshold");
        if (liga) {
            if (!protegida(modo, limite)) gravar("global", "mirra_protbat_antes", (modo == null ? "0" : modo.trim()) + "," + (limite == null ? "95" : limite.trim()));
            gravar("global", "battery_protection_threshold", "80");
            gravar("global", "protect_battery", "1");
        } else {
            String[] a = (ler("global", "mirra_protbat_antes") + ",").split(",");
            String m = a[0].matches("[0-9]+") ? a[0] : "0";
            String l = a.length > 1 && a[1].matches("[0-9]+") ? a[1] : "95";
            if (m.equals("1") && l.equals("80")) { m = "0"; l = "95"; }
            gravar("global", "protect_battery", m);
            gravar("global", "battery_protection_threshold", l);
        }
    }

    private static String ler(String tab, String k) {
        if (!semAcessoDireto) try { Bundle b = ajusteDireto("GET_" + tab, k, new Bundle()); return b == null ? null : b.getString("value"); }
        catch (Throwable ignored) {}
        try { String v = texto("settings", "get", tab, k).trim(); return v.isEmpty() || v.equals("null") ? null : v; }
        catch (Throwable t) { return null; }
    }
    private static int lerInt(String tab, String k, int padrao) {
        try { return Integer.parseInt(ler(tab, k).trim()); } catch (Throwable t) { return padrao; }
    }

    /** Faz o que o app de bateria da Samsung (Device Care, com.samsung.android.lool) faz ao ligar/desligar cada
     *  opção com a economia ligada. Lido no app decompilado em 12/12 (PowerModeCpuLimit, PowerModeAod,
     *  PowerModeBrightness, PowerModeRefreshRate, PowerModeDarkMode, PowerModeScreenTimeOut; base PowerModeConfig
     *  usa "<chave>_power_mode_state" como "já aplicado"). Funciona com o celular bloqueado. */
    private static void ecoAplicar(String id, boolean liga) throws Exception {
        String[] o = null;
        for (String[] x : ECO) if (x[0].equals(id)) o = x;
        if (o == null || id.equals("maximo")) return; // a Samsung só deixa mudar o máximo com a economia desligada
        if (liga == (lerInt("global", o[2], 0) == 1)) return;
        String s = liga ? "1" : "0";
        switch (id) {
            case "cpu": break; // a Samsung só marca o estado; o sistema lê dele
            case "aod":
                comando("am", "broadcast", "-a", "com.samsung.android.app.aodservice.PSM_APPLY", "-p", "com.samsung.android.app.aodservice",
                    "--ei", "isPSM", s, "--ei", "isAODEnable", s);
                gravar("global", "pms_settings_aod_enabled", s);
                break;
            case "brilho": {
                if (lerInt("system", "screen_brightness_mode", 0) == 0) { // manual: 90% ou volta (1,11111)
                    int b = lerInt("system", "screen_brightness", -1);
                    if (b > 0) gravar("system", "screen_brightness", String.valueOf(Math.max(1, Math.min(255, Math.round(b * (liga ? 0.9f : 1.11111f))))));
                }
                int lim = 100;
                if (liga) try { lim = Integer.parseInt(ler("global", "limit_brightness_state").split(",")[0].trim()); } catch (Throwable t) { lim = 90; }
                gravar("global", "auto_brightness_limit", String.valueOf(lim));
                break;
            }
            case "hz": {
                String r = ler("global", "sem_power_mode_refresh_rate");
                String[] p = (r == null ? "0,0,-1,0" : r).split(",");
                if (liga) { // guarda a taxa do usuário e põe a padrão (0)
                    int atual = lerInt("secure", "refresh_rate_mode", 1);
                    // 0 = Padrão já (resto de economia antiga): ele escolheu voltar a Adaptável (1) em 12/12
                    if (atual == 0) atual = 1;
                    p[0] = String.valueOf(atual);
                    gravar("global", "sem_power_mode_refresh_rate", String.join(",", p));
                    gravar("secure", "pms_override_refresh_rate_mode", String.valueOf(atual));
                    gravar("secure", "refresh_rate_mode", "0");
                } else {
                    gravar("secure", "refresh_rate_mode", p[0].trim());
                    gravar("secure", "pms_override_refresh_rate_mode", "-1");
                }
                gravar("global", "pms_settings_refresh_rate_enabled", s);
                break;
            }
            case "escuro": {
                int noite = lerInt("secure", "ui_night_mode", 1); // 1 claro, 2 escuro, 0 automático
                if (liga) {
                    gravar("secure", "last_secure_ui_night_mode_power_mode", String.valueOf(noite));
                    gravar("system", "backup_dark_mode", String.valueOf(noite));
                    if (noite != 2) comando("cmd", "uimode", "night", "yes");
                } else {
                    int antes = lerInt("system", "backup_dark_mode", -1);
                    if (antes >= 0 && antes != noite) comando("cmd", "uimode", "night", antes == 2 ? "yes" : antes == 1 ? "no" : "auto");
                    gravar("system", "backup_dark_mode", "-1");
                    gravar("secure", "last_secure_ui_night_mode_power_mode", "-1");
                }
                gravar("global", "pms_settings_dark_mode_enabled", s);
                break;
            }
            case "tempo": {
                int atual = lerInt("system", "screen_off_timeout", 0);
                if (liga) {
                    gravar("system", "backup_screen_off_timeout", String.valueOf(atual > 0 ? atual : 30000));
                    gravar("system", "screen_off_timeout", "30000");
                    gravar("global", "pms_settings_screen_time_out_enabled", "30000");
                } else {
                    int antes = lerInt("system", "backup_screen_off_timeout", 0);
                    if (antes > 0 && atual == 30000) gravar("system", "screen_off_timeout", String.valueOf(antes));
                    gravar("system", "backup_screen_off_timeout", "0");
                    gravar("global", "pms_settings_screen_time_out_enabled", "0");
                }
                break;
            }
        }
        gravar("global", o[2], s);
        MotorMain.log("eco: " + id + " aplicado direto = " + s);
    }

    /** Bloco "Economia de energia" do painel rápido: é do app de bateria da Samsung (Device Care). Só ele aplica os
     *  extras (CPU 70%, Hz, escuro...); "cmd power set-mode" liga só a economia básica do Android (testado 12/12).
     *  As outras portas do Device Care exigem permissão de sistema. "cmd statusbar click-tile" clica o bloco. */
    private static final String BLOCO_ECO = "com.samsung.android.lool/com.samsung.android.sm.battery.ui.mode.BatteryModeTile";
    private static volatile long ecoMarca;

    private static void economia(boolean liga) throws Exception {
        if (liga == "1".equals(cfg(resolver(), true, "low_power"))) return;
        // bloqueado o Android guarda o clique até desbloquear (e ligaria/desligaria depois): usa o modo básico
        if (bloqueado()) MotorMain.log("economia: celular bloqueado, modo básico do Android + opções aplicadas direto");
        else if (clicarEco(liga)) return;
        else MotorMain.log("economia: o bloco da Samsung não respondeu, modo básico do Android + opções aplicadas direto");
        comando("cmd", "power", "set-mode", liga ? "1" : "0");
        for (String[] o : ECO) { // o que o bloco faria: liga as opções marcadas / desliga as aplicadas
            String v = cfg(resolver(), true, o[1]);
            try { ecoAplicar(o[0], liga && v != null && ecoLigado(o[0], v)); } catch (Throwable t) { MotorMain.log("eco " + o[0], t); }
        }
        ecoAvisarTela();
    }

    /** Clica o bloco e espera a economia chegar ao estado pedido. Logo depois de mudar a Samsung ignora o clique
     *  (medido 12/12: religar 0,3 s depois de desligar falhou, 0,6 s funcionou): até 3 cliques, 2 s cada. */
    private static synchronized boolean clicarEco(boolean liga) throws Exception {
        android.content.ContentResolver cr = resolver();
        for (int tentativa = 0; tentativa < 3; tentativa++) {
            if (liga == "1".equals(cfg(cr, true, "low_power"))) return true;
            comando("cmd", "statusbar", "click-tile", BLOCO_ECO);
            for (int i = 0; i < 20; i++) {
                Thread.sleep(100);
                if (liga == "1".equals(cfg(cr, true, "low_power"))) return true;
            }
            MotorMain.log("economia: a Samsung ignorou o clique, tentando de novo");
        }
        return false;
    }

    private static boolean bloqueado() {
        try { android.app.KeyguardManager k = servico(Context.KEYGUARD_SERVICE); return k.isKeyguardLocked(); }
        catch (Throwable e) {
            try { return texto("dumpsys", "window").contains("mDreamingLockscreen=true"); } catch (Throwable e2) { return false; }
        }
    }

    /** FLASH_INFO_STRENGTH_MAXIMUM_LEVEL; com o uid do shell as características da câmera podem falhar: lê do dumpsys. */
    private static synchronized int lanternaMax() {
        if (lanternaMaxNivel >= 0) return lanternaMaxNivel;
        int m = 1;
        try {
            CameraManager c = servico(Context.CAMERA_SERVICE);
            Integer v = c.getCameraCharacteristics(CAMERA_FLASH).get(android.hardware.camera2.CameraCharacteristics.FLASH_INFO_STRENGTH_MAXIMUM_LEVEL);
            if (v != null) m = v;
        } catch (Throwable e) {
            try {
                java.util.regex.Matcher x = java.util.regex.Pattern.compile("strengthMaximumLevel[^\\n]*\\n\\s*\\[\\s*(\\d+)").matcher(texto("dumpsys", "media.camera"));
                while (x.find()) m = Math.max(m, Integer.parseInt(x.group(1)));
            } catch (Throwable e2) { MotorMain.log("lanterna níveis", e2); }
        }
        lanternaMaxNivel = m;
        MotorMain.log("lanterna: " + m + " níveis");
        return m;
    }

    /** TetheringManager por reflexão (não há comando de shell para o ponto de acesso). */
    private static void pontoDeAcesso(boolean liga) throws Exception {
        Object tm = servico("tethering");
        Class<?> classe = Class.forName("android.net.TetheringManager");
        if (!liga) { classe.getMethod("stopTethering", int.class).invoke(tm, 0); return; }
        Class<?> pedido = Class.forName("android.net.TetheringManager$TetheringRequest");
        Class<?> construtor = Class.forName("android.net.TetheringManager$TetheringRequest$Builder");
        Object b = construtor.getConstructor(int.class).newInstance(0);
        Object req = construtor.getMethod("build").invoke(b);
        Class<?> retorno = Class.forName("android.net.TetheringManager$StartTetheringCallback");
        final java.util.concurrent.CountDownLatch fim = new java.util.concurrent.CountDownLatch(1);
        final String[] erro = { null };
        Object cb = Proxy.newProxyInstance(retorno.getClassLoader(), new Class<?>[] { retorno }, new InvocationHandler() {
            @Override public Object invoke(Object proxy, Method m, Object[] args) {
                if (m.getName().equals("hashCode")) return System.identityHashCode(proxy);
                if (m.getName().equals("equals")) return proxy == args[0];
                MotorMain.log("ponto de acesso: " + m.getName() + (args != null && args.length > 0 ? " " + args[0] : ""));
                if (m.getName().equals("onTetheringFailed")) erro[0] = "falha " + (args != null && args.length > 0 ? args[0] : "");
                fim.countDown();
                return null;
            }
        });
        Executor ja = new Executor() { @Override public void execute(Runnable r) { r.run(); } };
        classe.getMethod("startTethering", pedido, Executor.class, retorno).invoke(tm, req, ja, cb);
        fim.await(8, java.util.concurrent.TimeUnit.SECONDS);
        if (erro[0] != null) throw new IllegalStateException(erro[0]);
    }

    /** Toca o alarme no volume máximo para achar o celular; para sozinho em 1 minuto. */
    private static synchronized void tocar(boolean liga) throws Exception {
        final AudioManager a = servico(Context.AUDIO_SERVICE);
        if (toque != null) {
            try { toque.stop(); toque.release(); } catch (Throwable ignored) {}
            toque = null;
            a.setStreamVolume(AudioManager.STREAM_ALARM, volumeAlarmeAntes, 0);
        }
        if (!liga) return;
        volumeAlarmeAntes = a.getStreamVolume(AudioManager.STREAM_ALARM);
        a.setStreamVolume(AudioManager.STREAM_ALARM, a.getStreamMaxVolume(AudioManager.STREAM_ALARM), 0);
        final MediaPlayer m = new MediaPlayer();
        m.setAudioAttributes(new AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_ALARM).build());
        m.setDataSource(ctx(), RingtoneManager.getDefaultUri(RingtoneManager.TYPE_ALARM));
        m.setLooping(true);
        m.prepare();
        m.start();
        toque = m;
        new Handler(Looper.getMainLooper()).postDelayed(new Runnable() {
            @Override public void run() {
                if (toque == m) try { tocar(false); } catch (Throwable ignored) {}
            }
        }, 60000);
    }

    /** Linhas em base64 até "FIM"; grava em Download sem sobrescrever o que já existe. */
    private static String receber(String nomeB64, BufferedReader br) throws Exception {
        String nome = new File(new String(Base64.decode(nomeB64, Base64.DEFAULT), "UTF-8")).getName();
        if (nome.isEmpty() || nome.startsWith(".")) nome = "arquivo";
        File pasta = new File("/sdcard/Download");
        File destino = new File(pasta, nome);
        int ponto = nome.lastIndexOf('.');
        for (int i = 1; destino.exists(); i++)
            destino = new File(pasta, ponto > 0 ? nome.substring(0, ponto) + " (" + i + ")" + nome.substring(ponto) : nome + " (" + i + ")");
        boolean inteiro = false;
        try (FileOutputStream f = new FileOutputStream(destino)) {
            String l;
            while ((l = br.readLine()) != null) {
                if (l.equals("FIM")) { inteiro = true; break; }
                f.write(Base64.decode(l, Base64.DEFAULT));
            }
        }
        if (!inteiro) { destino.delete(); throw new IllegalStateException("envio cortado"); }
        comando("am", "broadcast", "-a", "android.intent.action.MEDIA_SCANNER_SCAN_FILE", "-d", android.net.Uri.fromFile(destino).toString());
        return "OK";
    }

    /* ---------- processos ---------- */

    private static void comando(String... cmd) throws Exception {
        Process p = new ProcessBuilder(cmd).redirectErrorStream(true).start();
        String saida = ler(p.getInputStream());
        if (p.waitFor() != 0) throw new IllegalStateException(saida.trim());
    }

    private static String texto(String... cmd) throws Exception {
        Process p = new ProcessBuilder(cmd).start();
        String s = ler(p.getInputStream());
        p.waitFor();
        return s;
    }

    private static String ler(InputStream in) throws Exception {
        ByteArrayOutputStream b = new ByteArrayOutputStream();
        copiar(in, b);
        return b.toString("UTF-8");
    }

    private static void rodar(OutputStream out, String... cmd) throws Exception {
        Process p = new ProcessBuilder(cmd).start();
        copiar(p.getInputStream(), out);
        p.waitFor();
    }

    private static void copiar(InputStream in, OutputStream out) throws Exception {
        byte[] buf = new byte[65536];
        for (int n; (n = in.read(buf)) > 0; ) out.write(buf, 0, n);
    }
}
