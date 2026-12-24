package com.finjackin.mirra;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.content.ComponentName;
import android.content.Context;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageManager;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Canvas;
import android.graphics.drawable.Drawable;
import android.media.AudioAttributes;
import android.media.AudioManager;
import android.media.MediaMetadata;
import android.media.VolumeProvider;
import android.media.session.MediaController;
import android.media.session.MediaSession;
import android.media.session.MediaSessionManager;
import android.media.session.PlaybackState;
import android.net.Uri;
import android.os.Bundle;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.SystemClock;
import android.service.notification.StatusBarNotification;
import android.util.Base64;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.BufferedReader;
import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.io.OutputStream;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * Players dos dois lados (canal MIDIA, mesmo caminho e senha das notificações).
 * Celular -> PC: todos os players ativos do celular (MediaSessionManager pelo ouvinte de notificações), com capa,
 * posição, ações e botões próprios do app. Linhas JSON: t=art (imagem por hash, mandada uma vez), t=cel (lista inteira),
 * t=cmdpc (botão apertado no card do player do PC).
 * PC -> celular: o player principal do PC vira um card de mídia do Android (MediaSession própria) com aleatório e fechar.
 * Comandos do PC: PC {json} / PCFIM / ART h b64 / CMD id acao [arg] / TESTE [FIM] / PING.
 */
final class Midia {
    static final String CANAL = "mirra_midia";
    static final int ID_NOTIF = 4343;
    static final String ACAO_ALEAT = "mirra.aleatorio", ACAO_FECHAR = "mirra.fechar";

    private static HandlerThread thread;
    private static Handler h;
    private static final Object trava = new Object();
    private static OutputStream pc;          // um PC por vez (o último que conectou)
    private static Context ctx;

    // celular -> PC
    private static MediaSessionManager msm;
    private static MediaSessionManager.OnActiveSessionsChangedListener ouvinteLista;
    private static final Map<String, MediaController> controles = new HashMap<>();
    private static final Map<String, MediaController.Callback> retornos = new HashMap<>();
    private static final Set<String> artesEnviadas = new HashSet<>();
    private static final Map<Object, String> hashPorBitmap = new java.util.WeakHashMap<>();
    private static final Map<String, String> iconesAcao = new HashMap<>();   // pkg:res -> hash
    private static final Map<String, String> nomesApp = new HashMap<>();
    private static final Set<String> fechadas = new HashSet<>();              // id fechado no PC: some até voltar a tocar
    private static boolean agendado;
    private static String ultimaLista = "";
    private static final Map<String, long[]> ultimasPos = new HashMap<>();

    // PC -> celular
    private static MediaSession sessPc;
    private static JSONObject estadoPc;
    private static final Map<String, Bitmap> artesPc = new HashMap<>();
    /** Volume do app no PC como sessão remota (setPlaybackToRemote): o painel de volume do Android mostra a barra
     *  deste player e as teclas de volume mexem no PC enquanto ele toca. 20 passos de 5% (o PC usa 0-100). */
    private static VolumeProvider volPc;
    private static final int VOL_PASSOS = 20;
    private static long volMexidoEm; // eco do PC logo depois de mexer aqui não puxa a barra de volta

    // teste
    private static MediaSession sessTeste;

    private static Handler h() {
        synchronized (trava) {
            if (h == null) {
                thread = new HandlerThread("Mirra-Midia");
                thread.start();
                h = new Handler(thread.getLooper());
            }
            return h;
        }
    }

    private static void naFila(Runnable r) { h().post(r); }

    // ---------------- conexão ----------------

    static void atenderPc(Context c, final OutputStream out, BufferedReader br) {
        ctx = c.getApplicationContext();
        synchronized (trava) { pc = out; }
        naFila(new Runnable() { @Override public void run() { ligar(); } });
        try {
            String l;
            while ((l = br.readLine()) != null) {
                final String cmd = l.trim();
                if (cmd.isEmpty()) continue;
                if (cmd.equals("PING")) { enviar("{\"t\":\"pong\"}"); continue; }
                naFila(new Runnable() {
                    @Override public void run() {
                        try { comando(cmd); }
                        catch (Throwable t) { enviar("{\"t\":\"erro\",\"m\":" + JSONObject.quote(String.valueOf(t)) + "}"); }
                    }
                });
            }
        } catch (Throwable ignored) {
        } finally {
            boolean ultimo;
            synchronized (trava) { ultimo = pc == out; if (ultimo) pc = null; }
            if (ultimo) naFila(new Runnable() { @Override public void run() { desligar(); } });
        }
    }

    private static void enviar(String linha) {
        OutputStream o;
        synchronized (trava) { o = pc; }
        if (o == null) return;
        try { synchronized (o) { o.write((linha + "\n").getBytes("UTF-8")); o.flush(); } } catch (Throwable ignored) {}
    }

    private static void ligar() {
        try {
            msm = (MediaSessionManager) ctx.getSystemService(Context.MEDIA_SESSION_SERVICE);
            ComponentName comp = new ComponentName(ctx, Notificacoes.class);
            if (ouvinteLista == null) {
                ouvinteLista = new MediaSessionManager.OnActiveSessionsChangedListener() {
                    @Override public void onActiveSessionsChanged(List<MediaController> l) { atualizarControles(l); }
                };
                msm.addOnActiveSessionsChangedListener(ouvinteLista, comp, h());
            }
            artesEnviadas.clear();
            ultimaLista = "";
            atualizarControles(msm.getActiveSessions(comp));
        } catch (Throwable t) {
            enviar("{\"t\":\"erro\",\"m\":" + JSONObject.quote("sem acesso aos players: " + t) + "}");
        }
    }

    private static void desligar() {
        try { if (msm != null && ouvinteLista != null) msm.removeOnActiveSessionsChangedListener(ouvinteLista); } catch (Throwable ignored) {}
        ouvinteLista = null;
        for (Map.Entry<String, MediaController> e : controles.entrySet()) {
            try { e.getValue().unregisterCallback(retornos.get(e.getKey())); } catch (Throwable ignored) {}
        }
        controles.clear();
        retornos.clear();
        tirarPc();
        tirarTeste();
    }

    // ---------------- celular -> PC ----------------

    static String idDe(MediaController c) { return c.getPackageName() + "@" + Integer.toHexString(c.getSessionToken().hashCode()); }

    private static void atualizarControles(List<MediaController> lista) {
        Set<String> agora = new HashSet<>();
        if (lista != null) {
            for (MediaController c : lista) {
                if (ctx.getPackageName().equals(c.getPackageName()) && (sessTeste == null || !c.getSessionToken().equals(sessTeste.getSessionToken()))) continue;
                final String id = idDe(c);
                agora.add(id);
                if (controles.containsKey(id)) continue;
                MediaController.Callback cb = new MediaController.Callback() {
                    @Override public void onPlaybackStateChanged(PlaybackState s) {
                        if (s != null && s.getState() == PlaybackState.STATE_PLAYING) fechadas.remove(id);
                        agendar();
                    }
                    @Override public void onMetadataChanged(MediaMetadata m) { agendar(); }
                    @Override public void onSessionDestroyed() { agendar(); }
                };
                c.registerCallback(cb, h());
                controles.put(id, c);
                retornos.put(id, cb);
            }
        }
        for (String id : new ArrayList<>(controles.keySet())) {
            if (agora.contains(id)) continue;
            try { controles.get(id).unregisterCallback(retornos.get(id)); } catch (Throwable ignored) {}
            controles.remove(id);
            retornos.remove(id);
            fechadas.remove(id);
        }
        agendar();
    }

    /** Junta rajadas de mudanças (capa + título + estado chegam separados) num envio só. */
    private static void agendar() {
        if (agendado) return;
        agendado = true;
        h().postDelayed(new Runnable() { @Override public void run() { agendado = false; enviarLista(false); } }, 120);
    }

    static boolean visivel(int st) {
        return st == PlaybackState.STATE_PLAYING || st == PlaybackState.STATE_PAUSED || st == PlaybackState.STATE_BUFFERING
            || st == PlaybackState.STATE_CONNECTING || st == PlaybackState.STATE_SKIPPING_TO_NEXT
            || st == PlaybackState.STATE_SKIPPING_TO_PREVIOUS || st == PlaybackState.STATE_SKIPPING_TO_QUEUE_ITEM
            || st == PlaybackState.STATE_FAST_FORWARDING || st == PlaybackState.STATE_REWINDING;
    }

    private static void enviarLista(boolean forcar) {
        try {
            JSONArray l = new JSONArray();
            for (Map.Entry<String, MediaController> e : controles.entrySet()) {
                String id = e.getKey();
                MediaController c = e.getValue();
                PlaybackState s = c.getPlaybackState();
                MediaMetadata m = c.getMetadata();
                if (s == null || !visivel(s.getState()) || m == null || fechadas.contains(id)) continue;
                String ti = texto(m, MediaMetadata.METADATA_KEY_TITLE);
                if (ti == null) ti = texto(m, MediaMetadata.METADATA_KEY_DISPLAY_TITLE);
                if (ti == null) continue;
                JSONObject j = new JSONObject();
                j.put("id", id);
                j.put("pkg", c.getPackageName());
                j.put("app", nomeApp(c.getPackageName()));
                j.put("ti", ti);
                String ar = texto(m, MediaMetadata.METADATA_KEY_ARTIST);
                if (ar == null) ar = texto(m, MediaMetadata.METADATA_KEY_DISPLAY_SUBTITLE);
                if (ar == null) ar = texto(m, MediaMetadata.METADATA_KEY_ALBUM_ARTIST);
                if (ar != null) j.put("ar", ar);
                String al = texto(m, MediaMetadata.METADATA_KEY_ALBUM);
                if (al != null) j.put("al", al);
                j.put("dur", Math.max(0, m.getLong(MediaMetadata.METADATA_KEY_DURATION)));
                j.put("pos", posicao(s));
                j.put("vel", s.getPlaybackSpeed());
                int st = s.getState();
                j.put("st", st == PlaybackState.STATE_PLAYING || st == PlaybackState.STATE_FAST_FORWARDING || st == PlaybackState.STATE_REWINDING ? 2
                    : st == PlaybackState.STATE_PAUSED ? 1 : 3);
                j.put("a", s.getActions());
                String art = arte(m);
                if (art != null) j.put("art", art);
                List<PlaybackState.CustomAction> cas = s.getCustomActions();
                if (cas != null && !cas.isEmpty()) {
                    JSONArray ca = new JSONArray();
                    for (PlaybackState.CustomAction x : cas) {
                        JSONObject o = new JSONObject();
                        o.put("a", x.getAction());
                        o.put("n", x.getName() == null ? "" : x.getName().toString());
                        String ic = iconeAcao(c.getPackageName(), x.getIcon());
                        if (ic != null) o.put("i", ic);
                        ca.put(o);
                    }
                    j.put("c", ca);
                }
                l.put(j);
            }
            String txt = l.toString();
            // posição muda sempre: compara sem ela para não mandar a lista a cada evento igual
            String chave = txt.replaceAll("\"pos\":\\d+,", "");
            // ...mas manda se alguma posição pulou (barra arrastada no celular)
            long agora = SystemClock.elapsedRealtime();
            boolean pulou = false;
            for (int i = 0; i < l.length(); i++) {
                JSONObject j = l.getJSONObject(i);
                long[] u = ultimasPos.get(j.getString("id"));
                if (u == null) continue;
                long esperado = u[0] + (j.getInt("st") == 2 ? (long) ((agora - u[1]) * j.getDouble("vel")) : 0);
                if (Math.abs(j.getLong("pos") - esperado) > 2000) pulou = true;
            }
            if (!forcar && !pulou && chave.equals(ultimaLista)) return;
            ultimaLista = chave;
            ultimasPos.clear();
            for (int i = 0; i < l.length(); i++) {
                JSONObject j = l.getJSONObject(i);
                ultimasPos.put(j.getString("id"), new long[]{j.getLong("pos"), agora});
            }
            enviar("{\"t\":\"cel\",\"l\":" + txt + "}");
        } catch (Throwable t) {
            enviar("{\"t\":\"erro\",\"m\":" + JSONObject.quote("lista: " + t) + "}");
        }
    }

    static long posicao(PlaybackState s) {
        long p = s.getPosition();
        if (p < 0) return 0;
        if (s.getState() == PlaybackState.STATE_PLAYING && s.getLastPositionUpdateTime() > 0)
            p += (long) ((SystemClock.elapsedRealtime() - s.getLastPositionUpdateTime()) * s.getPlaybackSpeed());
        return Math.max(0, p);
    }

    private static String texto(MediaMetadata m, String k) {
        CharSequence cs = m.getText(k);
        if (cs == null) return null;
        String s = cs.toString().trim();
        return s.isEmpty() ? null : s;
    }

    private static String nomeApp(String pkg) {
        String n = nomesApp.get(pkg);
        if (n != null) return n;
        try {
            PackageManager pm = ctx.getPackageManager();
            ApplicationInfo ai = pm.getApplicationInfo(pkg, 0);
            n = String.valueOf(pm.getApplicationLabel(ai));
        } catch (Throwable t) { n = pkg; }
        nomesApp.put(pkg, n);
        return n;
    }

    /** Capa/miniatura (o que o app der: arte, capa do álbum, ícone de exibição ou endereço). Mandada uma vez por hash. */
    private static String arte(MediaMetadata m) {
        Bitmap b = null;
        for (String k : new String[]{MediaMetadata.METADATA_KEY_ART, MediaMetadata.METADATA_KEY_ALBUM_ART, MediaMetadata.METADATA_KEY_DISPLAY_ICON}) {
            try { b = m.getBitmap(k); } catch (Throwable ignored) {}
            if (b != null) break;
        }
        if (b == null) {
            for (String k : new String[]{MediaMetadata.METADATA_KEY_ART_URI, MediaMetadata.METADATA_KEY_ALBUM_ART_URI, MediaMetadata.METADATA_KEY_DISPLAY_ICON_URI}) {
                String u = m.getString(k);
                if (u == null || u.isEmpty()) continue;
                String hc = hashPorBitmap.get(u);
                if (hc != null) return hc;
                try (InputStream in = ctx.getContentResolver().openInputStream(Uri.parse(u))) {
                    b = BitmapFactory.decodeStream(in);
                } catch (Throwable ignored) {}
                if (b != null) { String r = mandarArte(b, 512, true); if (r != null) hashPorBitmap.put(u, r); return r; }
            }
            return null;
        }
        String hc = hashPorBitmap.get(b);
        if (hc != null) return hc;
        String r = mandarArte(b, 512, true);
        if (r != null) hashPorBitmap.put(b, r);
        return r;
    }

    private static String mandarArte(Bitmap b, int lado, boolean jpeg) {
        try {
            int w = b.getWidth(), hh = b.getHeight();
            if (w <= 0 || hh <= 0) return null;
            float esc = Math.min(1f, (float) lado / Math.max(w, hh));
            Bitmap u = esc < 1f ? Bitmap.createScaledBitmap(b, Math.max(1, Math.round(w * esc)), Math.max(1, Math.round(hh * esc)), true) : b;
            ByteArrayOutputStream bos = new ByteArrayOutputStream();
            u.compress(jpeg ? Bitmap.CompressFormat.JPEG : Bitmap.CompressFormat.PNG, 88, bos);
            byte[] dados = bos.toByteArray();
            String hc = hash(dados);
            if (artesEnviadas.add(hc)) enviar("{\"t\":\"art\",\"h\":\"" + hc + "\",\"b\":\"" + Base64.encodeToString(dados, Base64.NO_WRAP) + "\"}");
            return hc;
        } catch (Throwable t) { return null; }
    }

    private static String iconeAcao(String pkg, int res) {
        if (res == 0) return null;
        String k = pkg + ":" + res;
        if (iconesAcao.containsKey(k)) {
            String hc = iconesAcao.get(k);
            if (hc != null && !artesEnviadas.contains(hc)) { iconesAcao.remove(k); return iconeAcao(pkg, res); }
            return hc;
        }
        String hc = null;
        try {
            Context pc = ctx.createPackageContext(pkg, 0);
            Drawable d = pc.getDrawable(res);
            if (d != null) {
                Bitmap bmp = Bitmap.createBitmap(48, 48, Bitmap.Config.ARGB_8888);
                Canvas cv = new Canvas(bmp);
                d.setBounds(0, 0, 48, 48);
                d.draw(cv);
                hc = mandarArte(bmp, 48, false);
            }
        } catch (Throwable ignored) {}
        iconesAcao.put(k, hc);
        return hc;
    }

    static String hash(byte[] b) {
        try {
            byte[] d = MessageDigest.getInstance("SHA-1").digest(b);
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < 8; i++) sb.append(String.format("%02x", d[i]));
            return sb.toString();
        } catch (Throwable t) { return Integer.toHexString(java.util.Arrays.hashCode(b)); }
    }

    /** CMD <id> <acao> [arg]: botão apertado no PC num player do celular. */
    private static void comandoCelular(String id, String acao, String arg) {
        final MediaController c = controles.get(id);
        if (c == null) throw new IllegalStateException("player sumiu");
        MediaController.TransportControls t = c.getTransportControls();
        PlaybackState s = c.getPlaybackState();
        long acts = s == null ? 0 : s.getActions();
        switch (acao) {
            case "play": t.play(); break;
            case "pause": t.pause(); break;
            case "prox": t.skipToNext(); break;
            case "ant": t.skipToPrevious(); break;
            case "seek": t.seekTo(Long.parseLong(arg)); break;
            case "mais10": case "menos10": {
                long d = acao.equals("mais10") ? 10000 : -10000;
                if ((acts & PlaybackState.ACTION_SEEK_TO) != 0 && s != null) {
                    long p = posicao(s) + d;
                    long dur = c.getMetadata() == null ? 0 : c.getMetadata().getLong(MediaMetadata.METADATA_KEY_DURATION);
                    if (dur > 0) p = Math.min(p, dur - 500);
                    t.seekTo(Math.max(0, p));
                } else if (d > 0) t.fastForward(); else t.rewind();
                break;
            }
            case "custom": t.sendCustomAction(Notificacoes.deB64(arg), null); break;
            case "fechar": {
                fechadas.add(id);
                if ((acts & PlaybackState.ACTION_STOP) != 0) t.stop(); else t.pause();
                final String pkg = c.getPackageName();
                final MediaSession.Token tok = c.getSessionToken();
                // Sem o player tocando o app costuma soltar o card; se ficar, tira a notificação de mídia dele
                h().postDelayed(new Runnable() { @Override public void run() { tirarNotificacaoDe(pkg, tok); } }, 800);
                enviarLista(true);
                break;
            }
            default: throw new IllegalArgumentException("acao " + acao);
        }
    }

    private static void tirarNotificacaoDe(String pkg, MediaSession.Token tok) {
        Notificacoes n = Notificacoes.instancia;
        if (n == null) return;
        try {
            for (StatusBarNotification sbn : n.getActiveNotifications()) {
                if (!pkg.equals(sbn.getPackageName())) continue;
                Bundle e = sbn.getNotification().extras;
                Object t = e == null ? null : e.get(Notification.EXTRA_MEDIA_SESSION);
                if (tok.equals(t)) n.cancelNotification(sbn.getKey());
            }
        } catch (Throwable ignored) {}
    }

    // ---------------- comandos ----------------

    private static void comando(String cmd) throws Exception {
        if (cmd.startsWith("PC ")) { mostrarPc(new JSONObject(cmd.substring(3))); return; }
        String[] p = cmd.split(" ", 4);
        switch (p[0]) {
            case "PCFIM": tirarPc(); break;
            case "ART": {
                byte[] b = Base64.decode(p[2], Base64.DEFAULT);
                Bitmap bmp = BitmapFactory.decodeByteArray(b, 0, b.length);
                if (bmp != null) {
                    if (artesPc.size() > 8) artesPc.clear();
                    artesPc.put(p[1], bmp);
                    if (estadoPc != null && p[1].equals(estadoPc.optString("art"))) mostrarPc(estadoPc);
                }
                break;
            }
            case "CMD": comandoCelular(p[1], p[2], p.length > 3 ? p[3] : null); break;
            case "LISTA": enviarLista(true); break;
            case "TESTE": if (p.length > 1 && p[1].equals("FIM")) tirarTeste(); else criarTeste(); break;
            default: throw new IllegalArgumentException("comando " + p[0]);
        }
    }

    // ---------------- PC -> celular ----------------

    /** PC {ti, ar, al, app, dur, pos, vel, st (0 parado/1 pausado/2 tocando), prev, next, seek, aleat (ausente = sem), art}. */
    private static void mostrarPc(JSONObject j) {
        estadoPc = j;
        if (sessPc == null) {
            sessPc = new MediaSession(ctx, "MirraPC");
            sessPc.setCallback(new MediaSession.Callback() {
                @Override public void onPlay() { cmdPc("play", 0); }
                @Override public void onPause() { cmdPc("pause", 0); }
                @Override public void onStop() { cmdPc("fechar", 0); }
                @Override public void onSkipToNext() { cmdPc("prox", 0); }
                @Override public void onSkipToPrevious() { cmdPc("ant", 0); }
                @Override public void onSeekTo(long pos) { cmdPc("seek", pos); }
                @Override public void onFastForward() { cmdPc("mais10", 0); }
                @Override public void onRewind() { cmdPc("menos10", 0); }
                @Override public void onCustomAction(String a, Bundle b) {
                    if (ACAO_FECHAR.equals(a)) cmdPc("fechar", 0);
                    else if (ACAO_ALEAT.equals(a)) cmdPc("aleat", 0);
                }
            }, h());
        }
        String app = j.optString("app", "PC");
        Bitmap art = artesPc.get(j.optString("art", ""));
        MediaMetadata.Builder mb = new MediaMetadata.Builder()
            .putString(MediaMetadata.METADATA_KEY_TITLE, j.optString("ti", app))
            .putString(MediaMetadata.METADATA_KEY_ARTIST, j.optString("ar", ""))
            .putString(MediaMetadata.METADATA_KEY_ALBUM, j.optString("al", ""))
            .putLong(MediaMetadata.METADATA_KEY_DURATION, j.optLong("dur", 0));
        if (art != null) mb.putBitmap(MediaMetadata.METADATA_KEY_ART, art);
        sessPc.setMetadata(mb.build());

        int st = j.optInt("st", 1);
        long acts = PlaybackState.ACTION_PLAY | PlaybackState.ACTION_PAUSE | PlaybackState.ACTION_PLAY_PAUSE | PlaybackState.ACTION_STOP;
        if (j.optBoolean("prev")) acts |= PlaybackState.ACTION_SKIP_TO_PREVIOUS;
        if (j.optBoolean("next")) acts |= PlaybackState.ACTION_SKIP_TO_NEXT;
        if (j.optBoolean("seek") && j.optLong("dur", 0) > 0) acts |= PlaybackState.ACTION_SEEK_TO;
        PlaybackState.Builder pb = new PlaybackState.Builder()
            .setActions(acts)
            .setState(st == 2 ? PlaybackState.STATE_PLAYING : st == 1 ? PlaybackState.STATE_PAUSED : PlaybackState.STATE_STOPPED,
                j.optLong("pos", 0), st == 2 ? (float) j.optDouble("vel", 1) : 0f, SystemClock.elapsedRealtime());
        if (j.has("aleat")) {
            boolean lig = j.optBoolean("aleat");
            pb.addCustomAction(new PlaybackState.CustomAction.Builder(ACAO_ALEAT, lig ? "Aleatório: ligado" : "Aleatório: desligado",
                recurso(lig ? "mi_aleatorio_lig" : "mi_aleatorio")).build());
        }
        pb.addCustomAction(new PlaybackState.CustomAction.Builder(ACAO_FECHAR, "Fechar", recurso("mi_fechar")).build());
        sessPc.setPlaybackState(pb.build());
        volumePc(j);
        sessPc.setActive(true);

        NotificationManager nm = (NotificationManager) ctx.getSystemService(Context.NOTIFICATION_SERVICE);
        NotificationChannel ch = new NotificationChannel(CANAL, "Player do PC", NotificationManager.IMPORTANCE_LOW);
        ch.setShowBadge(false);
        ch.setSound(null, null);
        nm.createNotificationChannel(ch);
        Notification.Builder nb = new Notification.Builder(ctx, CANAL)
            .setSmallIcon(recurso("mi_nota"))
            .setContentTitle(j.optString("ti", app))
            .setContentText(j.optString("ar", ""))
            .setSubText("PC · " + app)
            .setShowWhen(false)
            .setOnlyAlertOnce(true)
            .setOngoing(st == 2)
            .setCategory(Notification.CATEGORY_TRANSPORT)
            .setVisibility(Notification.VISIBILITY_PUBLIC)
            .setStyle(new Notification.MediaStyle().setMediaSession(sessPc.getSessionToken()));
        if (art != null) nb.setLargeIcon(art);
        nm.notify(ID_NOTIF, nb.build());
    }

    /** vol (0-100) presente = o app do PC tem som no mixer do Windows: sessão remota com barra própria. Ausente = volta a local. */
    private static void volumePc(JSONObject j) {
        if (!j.has("vol")) {
            if (volPc != null) {
                volPc = null;
                sessPc.setPlaybackToLocal(new AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA)
                    .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).build());
            }
            return;
        }
        int passo = Math.max(0, Math.min(VOL_PASSOS, Math.round(j.optInt("vol", 0) * VOL_PASSOS / 100f)));
        if (volPc == null) {
            volPc = new VolumeProvider(VolumeProvider.VOLUME_CONTROL_ABSOLUTE, VOL_PASSOS, passo) {
                @Override public void onSetVolumeTo(int v) { mudarVolPc(this, v); }
                @Override public void onAdjustVolume(int dir) {
                    if (dir == AudioManager.ADJUST_RAISE || dir == AudioManager.ADJUST_LOWER) mudarVolPc(this, getCurrentVolume() + dir);
                }
            };
            sessPc.setPlaybackToRemote(volPc);
        } else if (SystemClock.elapsedRealtime() - volMexidoEm > 1500 && volPc.getCurrentVolume() != passo) {
            volPc.setCurrentVolume(passo); // mudou no PC (mixer, teclado): a barra do celular acompanha
        }
    }

    private static void mudarVolPc(VolumeProvider p, int v) {
        v = Math.max(0, Math.min(VOL_PASSOS, v));
        volMexidoEm = SystemClock.elapsedRealtime();
        p.setCurrentVolume(v);
        enviar("{\"t\":\"cmdpc\",\"a\":\"vol\",\"p\":" + (v * 100 / VOL_PASSOS) + "}");
    }

    private static void cmdPc(String a, long pos) {
        enviar("{\"t\":\"cmdpc\",\"a\":\"" + a + "\",\"p\":" + pos + "}");
        if ("fechar".equals(a)) tirarPc();
    }

    private static int recurso(String nome) {
        int id = ctx.getResources().getIdentifier(nome, "drawable", ctx.getPackageName());
        return id != 0 ? id : android.R.drawable.ic_media_play;
    }

    private static void tirarPc() {
        estadoPc = null;
        volPc = null;
        try { ((NotificationManager) ctx.getSystemService(Context.NOTIFICATION_SERVICE)).cancel(ID_NOTIF); } catch (Throwable ignored) {}
        if (sessPc != null) { try { sessPc.release(); } catch (Throwable ignored) {} sessPc = null; }
    }

    // ---------------- teste (--testar-midia no PC): player falso, sem som e sem notificação ----------------

    private static void criarTeste() {
        tirarTeste();
        sessTeste = new MediaSession(ctx, "MirraTeste");
        sessTeste.setCallback(new MediaSession.Callback() {
            @Override public void onPlay() { estadoTeste(PlaybackState.STATE_PLAYING, -1); }
            @Override public void onPause() { estadoTeste(PlaybackState.STATE_PAUSED, -1); }
            @Override public void onStop() { estadoTeste(PlaybackState.STATE_STOPPED, -1); }
            @Override public void onSeekTo(long p) { estadoTeste(-1, p); }
            @Override public void onSkipToNext() { metaTeste("Faixa 2"); }
            @Override public void onCustomAction(String a, Bundle b) { metaTeste("Custom " + a); }
        }, h());
        Bitmap b = Bitmap.createBitmap(64, 64, Bitmap.Config.ARGB_8888);
        b.eraseColor(0xFF3366CC);
        metaTesteBmp = b;
        metaTeste("Faixa de teste");
        estadoTeste(PlaybackState.STATE_PLAYING, 1000);
        sessTeste.setActive(true);
        atualizarControles(msm.getActiveSessions(new ComponentName(ctx, Notificacoes.class)));
    }

    private static Bitmap metaTesteBmp;
    private static int stTeste = PlaybackState.STATE_PLAYING;
    private static long posTeste;

    private static void metaTeste(String ti) {
        sessTeste.setMetadata(new MediaMetadata.Builder()
            .putString(MediaMetadata.METADATA_KEY_TITLE, ti)
            .putString(MediaMetadata.METADATA_KEY_ARTIST, "Mirra")
            .putLong(MediaMetadata.METADATA_KEY_DURATION, 200000)
            .putBitmap(MediaMetadata.METADATA_KEY_ART, metaTesteBmp).build());
    }

    private static void estadoTeste(int st, long pos) {
        if (st >= 0) stTeste = st;
        if (pos >= 0) posTeste = pos;
        sessTeste.setPlaybackState(new PlaybackState.Builder()
            .setActions(PlaybackState.ACTION_PLAY | PlaybackState.ACTION_PAUSE | PlaybackState.ACTION_STOP | PlaybackState.ACTION_SEEK_TO
                | PlaybackState.ACTION_SKIP_TO_NEXT | PlaybackState.ACTION_SKIP_TO_PREVIOUS)
            .addCustomAction(new PlaybackState.CustomAction.Builder("teste.curtir", "Curtir", recurso("mi_nota")).build())
            .setState(stTeste, posTeste, 1f, SystemClock.elapsedRealtime()).build());
    }

    private static void tirarTeste() {
        if (sessTeste != null) { try { sessTeste.release(); } catch (Throwable ignored) {} sessTeste = null; }
    }
}
