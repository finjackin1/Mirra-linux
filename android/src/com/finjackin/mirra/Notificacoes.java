package com.finjackin.mirra;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Person;
import android.app.RemoteInput;
import android.content.BroadcastReceiver;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageManager;
import android.graphics.Bitmap;
import android.graphics.drawable.Drawable;
import android.graphics.drawable.Icon;
import android.os.Build;
import android.os.Bundle;
import android.os.Parcelable;
import android.service.notification.NotificationListenerService;
import android.service.notification.StatusBarNotification;
import android.util.Base64;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.BufferedReader;
import java.io.ByteArrayOutputStream;
import java.io.OutputStream;
import java.security.SecureRandom;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 * Notificações do celular no PC. O PC só chega aqui pelo motor (adb/shell): o motor pede a senha ao NotifProvider
 * (só o shell recebe) e abre "NOTIF <senha>" no MirraService pelo 127.0.0.1. Cada linha enviada é um JSON:
 * t=sync (ativas ao conectar) / pronto (fim do sync) / posted / removed. Comandos do PC: RESP, ACAO, DISP, TESTE.
 */
public class Notificacoes extends NotificationListenerService {
    static volatile Notificacoes instancia;
    static final String SENHA = novaSenha();
    static final String TAG_TESTE = "mirra-teste";
    static final int ID_TESTE = 4242;
    static final String ACAO_RESP_TESTE = "com.finjackin.mirra.RESP_TESTE";
    static final String CANAL_TESTE = "mirra_teste";

    private static final List<OutputStream> assinantes = new CopyOnWriteArrayList<>();
    private static final ExecutorService fila = Executors.newSingleThreadExecutor();
    /** Ativas e as últimas 100 removidas (o PC ainda pode abrir uma que já sumiu do celular). */
    private static final Map<String, StatusBarNotification> ativas = new HashMap<>();
    private static final LinkedHashMap<String, StatusBarNotification> removidas = new LinkedHashMap<String, StatusBarNotification>(128, 0.75f, true) {
        @Override protected boolean removeEldestEntry(Map.Entry<String, StatusBarNotification> e) { return size() > 100; }
    };
    private static final Set<String> vistas = new HashSet<>();   // chaves já mandadas uma vez (atualização)
    private static final Set<String> enviadas = new HashSet<>(); // chaves que o PC está mostrando
    private static final Map<String, String> iconesApp = new HashMap<>();
    private BroadcastReceiver receptorTeste;

    private static String novaSenha() {
        byte[] b = new byte[24];
        new SecureRandom().nextBytes(b);
        return Base64.encodeToString(b, Base64.NO_WRAP | Base64.URL_SAFE | Base64.NO_PADDING);
    }

    static String chaveB64(String k) {
        try { return Base64.encodeToString(k.getBytes("UTF-8"), Base64.NO_WRAP | Base64.URL_SAFE | Base64.NO_PADDING); }
        catch (Exception e) { return ""; }
    }

    static String deB64(String s) {
        try { return new String(Base64.decode(s, Base64.URL_SAFE | Base64.NO_WRAP | Base64.NO_PADDING), "UTF-8"); }
        catch (Exception e) { return ""; }
    }

    // ---------------- ciclo do ouvinte ----------------

    @Override
    public void onListenerConnected() {
        instancia = this;
        try {
            receptorTeste = new BroadcastReceiver() {
                @Override public void onReceive(Context c, Intent i) { respostaDoTeste(i); }
            };
            IntentFilter f = new IntentFilter(ACAO_RESP_TESTE);
            if (Build.VERSION.SDK_INT >= 33) registerReceiver(receptorTeste, f, Context.RECEIVER_NOT_EXPORTED);
            else registerReceiver(receptorTeste, f);
        } catch (Throwable ignored) {}
        fila.execute(new Runnable() { @Override public void run() { recarregarAtivas(); } });
    }

    @Override
    public void onListenerDisconnected() {
        if (instancia == this) instancia = null;
        try { if (receptorTeste != null) unregisterReceiver(receptorTeste); } catch (Throwable ignored) {}
        receptorTeste = null;
        try { requestRebind(new ComponentName(this, Notificacoes.class)); } catch (Throwable ignored) {}
    }

    private void recarregarAtivas() {
        try {
            StatusBarNotification[] lista = getActiveNotifications();
            synchronized (ativas) {
                ativas.clear();
                if (lista != null) for (StatusBarNotification s : lista) ativas.put(s.getKey(), s);
            }
        } catch (Throwable ignored) {}
    }

    @Override
    public void onNotificationPosted(final StatusBarNotification sbn, final RankingMap rm) {
        synchronized (ativas) { ativas.put(sbn.getKey(), sbn); removidas.remove(sbn.getKey()); }
        if (assinantes.isEmpty()) { synchronized (vistas) { vistas.add(sbn.getKey()); } return; }
        fila.execute(new Runnable() { @Override public void run() { postada(sbn, rm, false); } });
    }

    @Override
    public void onNotificationRemoved(final StatusBarNotification sbn, RankingMap rm, final int motivo) {
        synchronized (ativas) { ativas.remove(sbn.getKey()); removidas.put(sbn.getKey(), sbn); }
        synchronized (vistas) { vistas.remove(sbn.getKey()); }
        fila.execute(new Runnable() { @Override public void run() { removida(sbn.getKey(), motivo); } });
    }

    private void postada(StatusBarNotification sbn, RankingMap rm, boolean sync) {
        try {
            String k = sbn.getKey();
            boolean jaVista;
            synchronized (vistas) { jaVista = !vistas.add(k); }
            if (!mostrar(sbn)) { if (enviadas.contains(k)) removida(k, 0); return; }
            // Filha chegou: o resumo do grupo (se o PC mostrava) sai, ficam as filhas
            String grupo = sbn.getGroupKey();
            if ((sbn.getNotification().flags & Notification.FLAG_GROUP_SUMMARY) == 0 && grupo != null) {
                List<String> resumos = new ArrayList<>();
                synchronized (ativas) {
                    for (StatusBarNotification o : ativas.values())
                        if (grupo.equals(o.getGroupKey()) && (o.getNotification().flags & Notification.FLAG_GROUP_SUMMARY) != 0 && enviadas.contains(o.getKey()))
                            resumos.add(o.getKey());
                }
                for (String r : resumos) removida(r, 0);
            }
            JSONObject j = montar(sbn, rm);
            j.put("t", sync ? "sync" : "posted");
            j.put("upd", jaVista && !sync);
            enviadas.add(k);
            enviar(j.toString());
        } catch (Throwable ignored) {}
    }

    private void removida(String k, int motivo) {
        if (!enviadas.remove(k)) return;
        try {
            JSONObject j = new JSONObject();
            j.put("t", "removed");
            j.put("key", chaveB64(k));
            j.put("r", motivo);
            enviar(j.toString());
        } catch (Throwable ignored) {}
    }

    /** O que vai para o PC: o que o celular mostra como aviso de verdade (sem serviços fixos, sem o próprio Mirra). */
    private boolean mostrar(StatusBarNotification sbn) {
        Notification n = sbn.getNotification();
        if (getPackageName().equals(sbn.getPackageName())) return TAG_TESTE.equals(sbn.getTag());
        boolean chamada = Notification.CATEGORY_CALL.equals(n.category);
        if (!chamada && (n.flags & (Notification.FLAG_ONGOING_EVENT | Notification.FLAG_FOREGROUND_SERVICE)) != 0) return false;
        if ((n.flags & Notification.FLAG_LOCAL_ONLY) != 0) return false;
        if ((n.flags & Notification.FLAG_GROUP_SUMMARY) != 0 && sbn.getGroupKey() != null) {
            synchronized (ativas) {
                for (StatusBarNotification o : ativas.values())
                    if (o != sbn && !o.getKey().equals(sbn.getKey()) && sbn.getGroupKey().equals(o.getGroupKey())
                        && (o.getNotification().flags & Notification.FLAG_GROUP_SUMMARY) == 0) return false;
            }
        }
        Bundle e = n.extras;
        if (e == null) return false;
        return texto(e, Notification.EXTRA_TITLE) != null || texto(e, Notification.EXTRA_TEXT) != null
            || e.get(Notification.EXTRA_MESSAGES) != null || e.get(Notification.EXTRA_TEXT_LINES) != null;
    }

    // ---------------- montar o JSON ----------------

    private static String texto(Bundle e, String chave) {
        CharSequence cs = e.getCharSequence(chave);
        if (cs == null) return null;
        String s = cs.toString().trim();
        return s.isEmpty() ? null : s;
    }

    private JSONObject montar(StatusBarNotification sbn, RankingMap rm) throws Exception {
        Notification n = sbn.getNotification();
        Bundle e = n.extras;
        JSONObject j = new JSONObject();
        String pkg = sbn.getPackageName();
        j.put("key", chaveB64(sbn.getKey()));
        j.put("pkg", pkg);
        j.put("app", nomeApp(pkg));
        j.put("when", n.when > 0 && e.getBoolean(Notification.EXTRA_SHOW_WHEN, true) ? n.when : sbn.getPostTime());
        String tit = texto(e, Notification.EXTRA_TITLE_BIG);
        if (tit == null) tit = texto(e, Notification.EXTRA_TITLE);
        if (tit != null) j.put("title", tit);
        String txt = texto(e, Notification.EXTRA_TEXT);
        if (txt != null) j.put("text", txt);
        String big = texto(e, Notification.EXTRA_BIG_TEXT);
        if (big != null && !big.equals(txt)) j.put("big", big);
        String sub = texto(e, Notification.EXTRA_SUB_TEXT);
        if (sub != null) j.put("sub", sub);
        String conv = texto(e, Notification.EXTRA_CONVERSATION_TITLE);
        if (conv != null) j.put("conv", conv);
        CharSequence[] linhas = e.getCharSequenceArray(Notification.EXTRA_TEXT_LINES);
        if (linhas != null && linhas.length > 0) {
            JSONArray a = new JSONArray();
            for (CharSequence l : linhas) if (l != null) a.put(l.toString());
            j.put("lines", a);
        }
        Parcelable[] msgs = e.getParcelableArray(Notification.EXTRA_MESSAGES);
        if (msgs != null && msgs.length > 0) {
            JSONArray a = new JSONArray();
            for (int i = Math.max(0, msgs.length - 5); i < msgs.length; i++) {
                if (!(msgs[i] instanceof Bundle)) continue;
                Bundle b = (Bundle) msgs[i];
                CharSequence t = b.getCharSequence("text");
                if (t == null) continue;
                String quem = null;
                Object p = b.get("sender_person");
                if (Build.VERSION.SDK_INT >= 28 && p instanceof Person && ((Person) p).getName() != null) quem = ((Person) p).getName().toString();
                if (quem == null && b.getCharSequence("sender") != null) quem = b.getCharSequence("sender").toString();
                JSONObject m = new JSONObject();
                m.put("s", quem == null ? "Você" : quem);
                m.put("t", t.toString());
                m.put("w", b.getLong("time"));
                a.put(m);
            }
            if (a.length() > 0) j.put("msgs", a);
        }
        if (n.color != 0) j.put("cor", String.format("#%06X", n.color & 0xFFFFFF));
        String ic = iconeApp(pkg);
        if (ic != null) j.put("icon", ic);
        try {
            Icon li = n.getLargeIcon();
            if (li != null) {
                Drawable d = li.loadDrawable(this);
                String b = MirraService.iconeBase64(d, 96);
                if (!"-".equals(b)) j.put("large", b);
            }
        } catch (Throwable ignored) {}
        String pic = imagemGrande(e);
        if (pic != null) j.put("pic", pic);

        JSONArray acts = new JSONArray();
        if (n.actions != null) {
            for (int i = 0; i < n.actions.length; i++) {
                Notification.Action ac = n.actions[i];
                if (ac == null || ac.actionIntent == null || ac.title == null) continue;
                JSONObject a = new JSONObject();
                a.put("i", i);
                a.put("t", ac.title.toString());
                RemoteInput ri = entradaLivre(ac);
                if (ri != null) {
                    a.put("input", true);
                    if (ri.getLabel() != null) a.put("label", ri.getLabel().toString());
                    CharSequence[] ch = ri.getChoices();
                    if (ch != null && ch.length > 0) {
                        JSONArray c = new JSONArray();
                        for (CharSequence x : ch) c.put(x.toString());
                        a.put("choices", c);
                    }
                }
                a.put("act", ehAtividade(ac.actionIntent));
                acts.put(a);
            }
        }
        if (acts.length() > 0) j.put("acts", acts);
        j.put("click", n.contentIntent != null);
        j.put("cact", n.contentIntent != null && ehAtividade(n.contentIntent));
        int imp = 3;
        boolean dnd = false;
        try {
            Ranking r = new Ranking();
            RankingMap mapa = rm != null ? rm : getCurrentRanking();
            if (mapa != null && mapa.getRanking(sbn.getKey(), r)) {
                imp = r.getImportance();
                dnd = !r.matchesInterruptionFilter();
            }
        } catch (Throwable ignored) {}
        j.put("imp", imp);
        j.put("dnd", dnd);
        j.put("oao", (n.flags & Notification.FLAG_ONLY_ALERT_ONCE) != 0);
        if (n.category != null) j.put("cat", n.category);
        return j;
    }

    static boolean ehAtividade(PendingIntent pi) {
        try { if (Build.VERSION.SDK_INT >= 31) return pi.isActivity(); } catch (Throwable ignored) {}
        return false;
    }

    static RemoteInput entradaLivre(Notification.Action ac) {
        RemoteInput[] ris = ac.getRemoteInputs();
        if (ris == null) return null;
        for (RemoteInput r : ris) if (r != null && r.getAllowFreeFormInput()) return r;
        for (RemoteInput r : ris) if (r != null && r.getChoices() != null && r.getChoices().length > 0) return r;
        return null;
    }

    private String nomeApp(String pkg) {
        try {
            PackageManager pm = getPackageManager();
            ApplicationInfo ai = pm.getApplicationInfo(pkg, 0);
            return String.valueOf(pm.getApplicationLabel(ai));
        } catch (Throwable t) { return pkg; }
    }

    private String iconeApp(String pkg) {
        synchronized (iconesApp) { if (iconesApp.containsKey(pkg)) return iconesApp.get(pkg); }
        String b = null;
        try {
            String r = MirraService.iconeBase64(getPackageManager().getApplicationIcon(pkg), 96);
            if (!"-".equals(r)) b = r;
        } catch (Throwable ignored) {}
        synchronized (iconesApp) { iconesApp.put(pkg, b); }
        return b;
    }

    private String imagemGrande(Bundle e) {
        try {
            Bitmap bmp = null;
            Object o = e.get(Notification.EXTRA_PICTURE);
            if (o instanceof Bitmap) bmp = (Bitmap) o;
            if (bmp == null && Build.VERSION.SDK_INT >= 31) {
                Object ic = e.get("android.pictureIcon"); // Notification.EXTRA_PICTURE_ICON
                if (ic instanceof Icon) {
                    Drawable d = ((Icon) ic).loadDrawable(this);
                    if (d != null && d.getIntrinsicWidth() > 0 && d.getIntrinsicHeight() > 0) {
                        bmp = Bitmap.createBitmap(d.getIntrinsicWidth(), d.getIntrinsicHeight(), Bitmap.Config.ARGB_8888);
                        android.graphics.Canvas c = new android.graphics.Canvas(bmp);
                        d.setBounds(0, 0, bmp.getWidth(), bmp.getHeight());
                        d.draw(c);
                    }
                }
            }
            if (bmp == null) return null;
            int w = bmp.getWidth(), h = bmp.getHeight();
            float esc = Math.min(1f, 720f / Math.max(w, h));
            Bitmap usar = esc < 1f ? Bitmap.createScaledBitmap(bmp, Math.max(1, Math.round(w * esc)), Math.max(1, Math.round(h * esc)), true) : bmp;
            ByteArrayOutputStream bos = new ByteArrayOutputStream();
            usar.compress(Bitmap.CompressFormat.JPEG, 82, bos);
            return Base64.encodeToString(bos.toByteArray(), Base64.NO_WRAP);
        } catch (Throwable t) { return null; }
    }

    // ---------------- PC conectado ----------------

    private static void enviar(String linha) {
        byte[] b;
        try { b = (linha + "\n").getBytes("UTF-8"); } catch (Exception e) { return; }
        for (OutputStream o : assinantes) {
            try { synchronized (o) { o.write(b); o.flush(); } }
            catch (Throwable t) { assinantes.remove(o); }
        }
    }

    private static void enviarPara(OutputStream o, String linha) {
        try { synchronized (o) { o.write((linha + "\n").getBytes("UTF-8")); o.flush(); } } catch (Throwable ignored) {}
    }

    /** Conexão do PC (via motor): manda todas as ativas, depois cada novidade; lê comandos até fechar. */
    static void atenderPc(final OutputStream out, BufferedReader br) {
        long fim = System.currentTimeMillis() + 6000;
        while (instancia == null && System.currentTimeMillis() < fim) {
            try { Thread.sleep(100); } catch (InterruptedException e) { return; }
        }
        final Notificacoes srv = instancia;
        if (srv == null) { enviarPara(out, "{\"t\":\"erro\",\"m\":\"sem acesso as notificacoes\"}"); return; }
        final Object pronto = new Object();
        final boolean[] ok = {false};
        fila.execute(new Runnable() {
            @Override public void run() {
                try {
                    srv.recarregarAtivas();
                    enviadas.clear();
                    List<StatusBarNotification> lista;
                    synchronized (ativas) { lista = new ArrayList<>(ativas.values()); }
                    // Mais antigas primeiro: no PC as mais novas ficam em cima
                    java.util.Collections.sort(lista, new java.util.Comparator<StatusBarNotification>() {
                        @Override public int compare(StatusBarNotification a, StatusBarNotification b) { return Long.compare(a.getPostTime(), b.getPostTime()); }
                    });
                    RankingMap rm = null;
                    try { rm = srv.getCurrentRanking(); } catch (Throwable ignored) {}
                    assinantes.add(out); // daqui em diante recebe posted/removed (na mesma fila: ordem garantida)
                    for (StatusBarNotification s : lista) {
                        synchronized (vistas) { vistas.add(s.getKey()); }
                        if (!srv.mostrar(s)) continue;
                        try {
                            JSONObject j = srv.montar(s, rm);
                            j.put("t", "sync");
                            j.put("upd", false);
                            enviadas.add(s.getKey());
                            enviarPara(out, j.toString());
                        } catch (Throwable ignored) {}
                    }
                    enviarPara(out, "{\"t\":\"pronto\"}");
                } finally {
                    synchronized (pronto) { ok[0] = true; pronto.notifyAll(); }
                }
            }
        });
        try {
            String l;
            while ((l = br.readLine()) != null) {
                final String cmd = l.trim();
                if (cmd.isEmpty()) continue;
                if (cmd.equals("PING")) { enviarPara(out, "{\"t\":\"pong\"}"); continue; }
                try { srv.comando(cmd, out); } catch (Throwable t) { enviarPara(out, "{\"t\":\"erro\",\"m\":" + JSONObject.quote(String.valueOf(t)) + "}"); }
            }
        } catch (Throwable ignored) {
        } finally {
            assinantes.remove(out);
        }
    }

    static StatusBarNotification acharNotificacao(String k) {
        synchronized (ativas) {
            StatusBarNotification s = ativas.get(k);
            if (s == null) s = removidas.get(k);
            return s;
        }
    }

    private void comando(String cmd, OutputStream out) throws Exception {
        String[] p = cmd.split(" ");
        switch (p[0]) {
            case "RESP": { // RESP <chave> <indice da ação> <texto b64>
                StatusBarNotification s = acharNotificacao(deB64(p[1]));
                if (s == null) throw new Exception("notificacao sumiu");
                Notification.Action ac = s.getNotification().actions[Integer.parseInt(p[2])];
                RemoteInput ri = entradaLivre(ac);
                if (ri == null) throw new Exception("acao sem resposta");
                String txt = p.length > 3 ? deB64(p[3]) : "";
                Intent i = new Intent();
                Bundle b = new Bundle();
                b.putCharSequence(ri.getResultKey(), txt);
                RemoteInput.addResultsToIntent(new RemoteInput[]{ri}, i, b);
                if (Build.VERSION.SDK_INT >= 28) RemoteInput.setResultsSource(i, RemoteInput.SOURCE_FREE_FORM_INPUT);
                ac.actionIntent.send(this, 0, i);
                enviarPara(out, "{\"t\":\"ok\",\"c\":\"RESP\"}");
                break;
            }
            case "ACAO": { // ACAO <chave> <indice>: ações que não abrem tela (Marcar como lida, Arquivar...)
                StatusBarNotification s = acharNotificacao(deB64(p[1]));
                if (s == null) throw new Exception("notificacao sumiu");
                s.getNotification().actions[Integer.parseInt(p[2])].actionIntent.send();
                enviarPara(out, "{\"t\":\"ok\",\"c\":\"ACAO\"}");
                break;
            }
            case "DISP": { // DISP <chave>: dispensada no PC -> some do celular também
                cancelNotification(deB64(p[1]));
                break;
            }
            case "TESTE": {
                if (p.length > 1 && p[1].equals("FIM")) {
                    ((NotificationManager) getSystemService(NOTIFICATION_SERVICE)).cancel(TAG_TESTE, ID_TESTE);
                } else postarTeste("Notificação de teste do Mirra");
                break;
            }
            default:
                throw new Exception("comando desconhecido " + p[0]);
        }
    }

    // ---------------- notificação de teste (--testar-notif no PC) ----------------

    private void postarTeste(String texto) {
        NotificationManager nm = (NotificationManager) getSystemService(NOTIFICATION_SERVICE);
        NotificationChannel ch = new NotificationChannel(CANAL_TESTE, "Teste do Mirra", NotificationManager.IMPORTANCE_MIN);
        ch.setShowBadge(false);
        ch.setSound(null, null);
        nm.createNotificationChannel(ch);
        PendingIntent abrir = null;
        for (String calc : new String[]{"com.sec.android.app.popupcalculator", "com.google.android.calculator", "com.android.calculator2"}) {
            Intent li = getPackageManager().getLaunchIntentForPackage(calc);
            if (li != null) { abrir = PendingIntent.getActivity(this, 1, li, PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT); break; }
        }
        Intent ri = new Intent(ACAO_RESP_TESTE).setPackage(getPackageName());
        PendingIntent resp = PendingIntent.getBroadcast(this, 2, ri, 0x02000000 /* FLAG_MUTABLE */ | PendingIntent.FLAG_UPDATE_CURRENT);
        RemoteInput entrada = new RemoteInput.Builder("t").setLabel("Responder ao teste").build();
        Notification.Action acao = new Notification.Action.Builder(Icon.createWithResource(this, android.R.drawable.ic_menu_send), "Responder", resp)
            .addRemoteInput(entrada).build();
        Notification.Builder b = new Notification.Builder(this, CANAL_TESTE)
            .setSmallIcon(android.R.drawable.stat_notify_chat)
            .setContentTitle("Mirra")
            .setContentText(texto)
            .setOnlyAlertOnce(true)
            .addAction(acao);
        if (abrir != null) b.setContentIntent(abrir);
        nm.notify(TAG_TESTE, ID_TESTE, b.build());
    }

    private void respostaDoTeste(Intent i) {
        Bundle r = RemoteInput.getResultsFromIntent(i);
        CharSequence t = r != null ? r.getCharSequence("t") : null;
        postarTeste("Resposta: " + (t == null ? "" : t));
    }
}
