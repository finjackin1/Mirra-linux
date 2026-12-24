package com.finjackin.mirra;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.pm.ServiceInfo;
import android.net.wifi.WifiManager;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.content.pm.ResolveInfo;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.drawable.Drawable;
import android.os.Build;
import android.os.IBinder;
import android.util.Base64;

import java.io.BufferedReader;
import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetSocketAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.util.Collections;
import java.util.Comparator;
import java.util.List;

public class MirraService extends Service {
    public static final int PORTA = 47910;
    private volatile boolean rodando = false;
    public static final int PORTA_DESCOBERTA = 47912;
    private static final String CANAL = "mirra_servico";
    private ServerSocket servidor;
    private DatagramSocket udp;
    private WifiManager.MulticastLock travaMulticast;

    @Override
    public void onCreate() {
        super.onCreate();
        rodando = true;
        ficarEmPrimeiroPlano();
        try {
            WifiManager wm = (WifiManager) getApplicationContext().getSystemService(WIFI_SERVICE);
            if (wm != null) {
                travaMulticast = wm.createMulticastLock("Mirra-descoberta");
                travaMulticast.setReferenceCounted(false);
                travaMulticast.acquire();
            }
        } catch (Throwable ignored) {}
        AdbPorta.iniciar(this);
        new Thread(new Runnable() {
            @Override
            public void run() {
                lacoServidor();
            }
        }, "Mirra-Servidor").start();
        new Thread(new Runnable() {
            @Override
            public void run() {
                lacoDescoberta();
            }
        }, "Mirra-Descoberta").start();
    }

    private void ficarEmPrimeiroPlano() {
        try {
            NotificationManager nm = (NotificationManager) getSystemService(NOTIFICATION_SERVICE);
            if (nm != null) {
                NotificationChannel ch = new NotificationChannel(CANAL, "Conexão com o PC", NotificationManager.IMPORTANCE_LOW);
                ch.setShowBadge(false);
                nm.createNotificationChannel(ch);
            }
            Intent abrir = new Intent(this, MainActivity.class);
            PendingIntent pi = PendingIntent.getActivity(this, 0, abrir, PendingIntent.FLAG_IMMUTABLE);
            Notification n = new Notification.Builder(this, CANAL)
                .setContentTitle("Mirra ativo")
                .setContentText("Pronto para o PC na mesma rede Wi-Fi")
                .setSmallIcon(android.R.drawable.stat_sys_data_bluetooth)
                .setContentIntent(pi)
                .setOngoing(true)
                .build();
            if (Build.VERSION.SDK_INT >= 29) {
                startForeground(1, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE);
            } else {
                startForeground(1, n);
            }
        } catch (Throwable ignored) {}
    }

    /** Responde à procura do PC: recebe "MIRRA?" por broadcast UDP e devolve o INFO direto para quem perguntou. */
    private void lacoDescoberta() {
        while (rodando) {
            try {
                udp = new DatagramSocket(null);
                udp.setReuseAddress(true);
                udp.setBroadcast(true);
                udp.bind(new InetSocketAddress(PORTA_DESCOBERTA));
                byte[] buf = new byte[256];
                while (rodando) {
                    DatagramPacket pk = new DatagramPacket(buf, buf.length);
                    udp.receive(pk);
                    String msg = new String(pk.getData(), 0, pk.getLength(), "UTF-8").trim();
                    if (!msg.startsWith("MIRRA?")) continue;
                    String json = montarInfo(this);
                    json = json.substring(0, json.length() - 1) + ",\"porta\":" + PORTA + ",\"id\":\"" + Pareamento.id(this) + "\"}";
                    byte[] resp = ("MIRRA " + json).getBytes("UTF-8");
                    udp.send(new DatagramPacket(resp, resp.length, pk.getAddress(), pk.getPort()));
                }
            } catch (Throwable t) {
                if (udp != null) try { udp.close(); } catch (Throwable ignored) {}
                try { Thread.sleep(2000); } catch (Throwable ignored) {}
            }
        }
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        if (intent != null && Envios.CANCELAR.equals(intent.getAction())) Envios.cancelar(this);
        if (intent != null && intent.getBooleanExtra("boot", false)) {
            new Thread(new Runnable() {
                @Override public void run() { religarDepuracaoSemFio(); }
            }, "Mirra-Depuracao").start();
            // "Iniciar sozinho": sem root não há porta fixa (5555) para o app subir o motor sozinho; quem sobe é o PC,
            // pela porta da Depuração sem fio que o app manda no INFO (AdbPorta)
        }
        return START_STICKY;
    }

    /** Depois de reiniciar, o Android desliga a Depuração sem fio e o PC perde o motor. Com WRITE_SECURE_SETTINGS
     *  (dada pelo motor via "pm grant", como o Shizuku faz no "iniciar ao ligar") o app religa sozinho assim que o
     *  Wi-Fi conectar; o PC já pareado acha o celular pelo mDNS e sobe o motor de novo. */
    private void religarDepuracaoSemFio() {
        if (checkSelfPermission("android.permission.WRITE_SECURE_SETTINGS") != PackageManager.PERMISSION_GRANTED) return;
        android.content.ContentResolver cr = getContentResolver();
        for (int i = 0; i < 90 && rodando; i++) { // até 3 min esperando o Wi-Fi
            try {
                if (android.provider.Settings.Global.getInt(cr, "adb_enabled", 0) != 1) return; // depuração USB desligada pela pessoa
                if (android.provider.Settings.Global.getInt(cr, "adb_wifi_enabled", 0) == 1) return;
                if (wifiConectado()) {
                    android.provider.Settings.Global.putInt(cr, "adb_wifi_enabled", 1);
                    return;
                }
            } catch (Throwable ignored) {}
            try { Thread.sleep(2000); } catch (Throwable ignored) {}
        }
    }

    private boolean wifiConectado() {
        try {
            android.net.ConnectivityManager cm = (android.net.ConnectivityManager) getSystemService(CONNECTIVITY_SERVICE);
            android.net.NetworkCapabilities nc = cm.getNetworkCapabilities(cm.getActiveNetwork());
            return nc != null && nc.hasTransport(android.net.NetworkCapabilities.TRANSPORT_WIFI);
        } catch (Throwable t) { return false; }
    }

    @Override
    public void onDestroy() {
        rodando = false;
        if (servidor != null) try { servidor.close(); } catch (Throwable ignored) {}
        if (udp != null) try { udp.close(); } catch (Throwable ignored) {}
        if (travaMulticast != null) try { travaMulticast.release(); } catch (Throwable ignored) {}
        super.onDestroy();
    }

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }

    private void lacoServidor() {
        try {
            servidor = new ServerSocket(PORTA);
            while (rodando) {
                final Socket cli = servidor.accept();
                cli.setTcpNoDelay(true);
                new Thread(new Runnable() {
                    @Override
                    public void run() {
                        atender(cli);
                    }
                }, "Mirra-Cliente").start();
            }
        } catch (Throwable ignored) {}
    }

    private void atender(Socket cli) {
        try {
            // Só PCs pareados (QR code ou cabo) e o motor (pcId "local"); tudo cifrado daqui em diante
            Seguro.Canal canal = Seguro.aceitar(cli, Pareamento.chavesDoApp(this));
            if (canal == null) { cli.close(); return; } // PING
            boolean local = canal.par.equals("local") && cli.getInetAddress().isLoopbackAddress();
            OutputStream out = canal.out;
            BufferedReader br = new BufferedReader(new InputStreamReader(canal.in, "UTF-8"));
            String linha = br.readLine();
            if (linha == null) { cli.close(); return; }
            linha = linha.trim();
            if (linha.equals("INFO")) {
                String json = montarInfo(this);
                out.write((json + "\n").getBytes("UTF-8"));
                out.flush();
                cli.close();
                return;
            }
            if (linha.equals("APPS")) {
                enviarApps(this, out);
                cli.close();
                return;
            }
            // Notificações: só pelo próprio celular (motor, que provou ter a senha que só o shell recebe do NotifProvider)
            if (linha.startsWith("NOTIF") && local) {
                cli.setSoTimeout(0);
                Notificacoes.atenderPc(out, br);
                cli.close();
                return;
            }
            // Arquivos do "Compartilhar > Mirra": o PC fica ligado aqui esperando
            if (linha.equals("ENVIOS") && !canal.par.equals("local")) {
                cli.setSoTimeout(0);
                Envios.atenderPc(this, cli, canal.par, out, br);
                return;
            }
            // Players (mesmo caminho das notificações)
            if (linha.startsWith("MIDIA") && local) {
                cli.setSoTimeout(0);
                Midia.atenderPc(this, out, br);
                cli.close();
                return;
            }
            cli.close();
        } catch (Throwable t) {
            try { cli.close(); } catch (Throwable ignored) {}
        }
    }

    public static String montarInfo(Context ctx) {
        BateriaIcone.Estado e = BateriaIcone.ler(ctx); // no motor (shell) cai no dumpsys
        int bat = Math.max(0, e.nivel), temp = e.temp;
        boolean carregando = e.carregando;
        boolean motor = false;
        Socket s = null;
        try {
            s = new Socket("127.0.0.1", 47911);
            s.setSoTimeout(300);
            s.getOutputStream().write("PING\n".getBytes("UTF-8"));
            motor = true;
        } catch (Throwable ignored) {
        } finally {
            if (s != null) try { s.close(); } catch (Throwable ignored) {}
        }
        String mod = Build.MODEL != null ? Build.MODEL.replace("\"", "") : "Android";
        String marca = Build.MANUFACTURER != null ? Build.MANUFACTURER.replace("\"", "").toLowerCase() : "";
        String nome = null; // nome que a pessoa deu ao celular (Configurações > Sobre o telefone), ex.: "S22"
        try { nome = android.provider.Settings.Global.getString(ctx.getContentResolver(), "device_name"); } catch (Throwable ignored) {}
        if (nome == null || nome.trim().isEmpty()) nome = lerComando("settings", "get", "global", "device_name");
        if (nome == null || nome.trim().isEmpty() || nome.trim().equals("null")) nome = mod;
        nome = nome.trim().replace("\\", "").replace("\"", "");
        String batk = e.chave();
        return "{\"modelo\":\"" + mod + "\",\"nome\":\"" + nome + "\",\"marca\":\"" + marca + "\",\"bateria\":" + bat + ",\"carregando\":" + carregando + ",\"temp\":" + temp+ ",\"motor\":" + (motor ? "true" : "false") + ",\"batk\":\"" + batk + "\"" + (AdbPorta.porta > 0 ? ",\"adbtls\":" + AdbPorta.porta : "") + "}";
    }

    static String lerComando(String... cmd) {
        try {
            Process p = Runtime.getRuntime().exec(cmd);
            String l = new java.io.BufferedReader(new java.io.InputStreamReader(p.getInputStream())).readLine();
            p.waitFor();
            return l;
        } catch (Throwable t) { return null; }
    }

    public static void enviarApps(Context ctx, OutputStream out) throws Exception {
        enviarApps(ctx, out, 48);
    }

    /** tam = lado do ícone em px; 0 = sem ícone ("-"), só pacote e nome (lista leve para conferir mudanças). */
    public static void enviarApps(Context ctx, OutputStream out, int tam) throws Exception {
        final PackageManager pm = ctx.getPackageManager();
        Intent main = new Intent(Intent.ACTION_MAIN, null);
        main.addCategory(Intent.CATEGORY_LAUNCHER);
        List<ResolveInfo> lista = pm.queryIntentActivities(main, 0);
        Collections.sort(lista, new Comparator<ResolveInfo>() {
            @Override
            public int compare(ResolveInfo a, ResolveInfo b) {
                String na = String.valueOf(a.loadLabel(pm));
                String nb = String.valueOf(b.loadLabel(pm));
                return na.compareToIgnoreCase(nb);
            }
        });
        for (ResolveInfo ri : lista) {
            if (ri.activityInfo == null) continue;
            String pkg = ri.activityInfo.packageName;
            if ("com.finjackin.mirra".equals(pkg)) continue;
            String nome = String.valueOf(ri.loadLabel(pm)).replace('\t', ' ').replace('\n', ' ').trim();
            if (nome.isEmpty()) nome = pkg;
            String b64 = tam > 0 ? iconeBase64(carregarIcone(pm, ri, tam), tam) : "-";
            String linha = pkg + "\t" + nome + "\t" + b64 + "\n";
            out.write(linha.getBytes("UTF-8"));
        }
        out.write("FIM\n".getBytes("UTF-8"));
        out.flush();
    }

    /**
     * true no motor (app_process): lá não há fonte padrão carregada e os "ícones vivos" da Samsung
     * (Calendário/Relógio desenham texto) derrubam o processo inteiro num abort nativo
     * ("gDefaultTypeface == nullptr"), levando junto todas as janelas abertas.
     */
    public static volatile boolean semIconeVivo;

    static Drawable carregarIcone(PackageManager pm, ResolveInfo ri, int tam) {
        if (!semIconeVivo) return ri.loadIcon(pm);
        try {
            // Lê o recurso do ícone direto do app, sem passar pelo LiveIconLoader
            int res = ri.getIconResource();
            android.content.pm.ApplicationInfo ai = ri.activityInfo.applicationInfo;
            if (res == 0 && ai != null) res = ai.icon;
            if (res != 0 && ai != null) {
                android.content.res.Resources r = pm.getResourcesForApplication(ai);
                int dens = tam >= 96 ? android.util.DisplayMetrics.DENSITY_XXXHIGH : android.util.DisplayMetrics.DENSITY_XHIGH;
                Drawable d = r.getDrawableForDensity(res, dens, null);
                if (d != null) return d;
            }
        } catch (Throwable ignored) {
        }
        return null; // sem ícone é melhor que derrubar o motor
    }

    public static String iconeBase64(Drawable d, int tam) {
        if (d == null) return "-";
        try {
            Bitmap bmp = Bitmap.createBitmap(tam, tam, Bitmap.Config.ARGB_8888);
            Canvas c = new Canvas(bmp);
            d.setBounds(0, 0, tam, tam);
            d.draw(c);
            ByteArrayOutputStream bos = new ByteArrayOutputStream();
            bmp.compress(Bitmap.CompressFormat.PNG, 100, bos);
            bmp.recycle();
            return Base64.encodeToString(bos.toByteArray(), Base64.NO_WRAP);
        } catch (Throwable t) {
            return "-";
        }
    }

}
