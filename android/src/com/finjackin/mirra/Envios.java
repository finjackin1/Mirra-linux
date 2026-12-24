package com.finjackin.mirra;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.content.res.AssetFileDescriptor;
import android.database.Cursor;
import android.net.Uri;
import android.net.wifi.WifiManager;
import android.os.PowerManager;
import android.provider.OpenableColumns;
import android.webkit.MimeTypeMap;

import org.json.JSONObject;

import java.io.BufferedReader;
import java.io.FileInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.Socket;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.LinkedBlockingDeque;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.TimeUnit;

/**
 * Arquivos do celular para o PC. O PC deixa uma ligação aberta ("ENVIOS", porta do app); cada arquivo da fila vai por ela:
 *   cel -> PC  {"id","i","n","nome","tam"}      PC -> cel  "DE bytesQueJaTem" ou "NAO motivo"
 *   cel -> PC  [u32 tamanho][bytes]... e 0 no fim (-1 = cancelado)      PC -> cel  "OK" ou "NAO motivo"
 * Parado: o PC manda "PING", o celular responde ".". Caiu no meio: o arquivo volta para a fila e continua de onde parou.
 */
final class Envios {
    static final String CANCELAR = "com.finjackin.mirra.CANCELAR_ENVIOS";
    private static final String CANAL = "mirra_envios";
    private static final int AVISO = 47, BLOCO = 60 * 1024, MAX_TENTATIVAS = 8;

    static final class Item {
        String id, nome; Uri uri; long tam, inicio; AssetFileDescriptor fd;
        int i, n, tentativas; boolean usado; volatile boolean cancelado;
        void fechar() { try { fd.close(); } catch (Throwable ignored) {} }
    }

    private static final LinkedBlockingDeque<Item> fila = new LinkedBlockingDeque<>();
    private static final Map<String, Socket> pcs = new HashMap<>();
    // Contas do aviso (zeram quando a fila acaba)
    private static int total, feitos, falhas;
    private static String motivo;
    private static volatile Item atual;
    private static long ultimoAviso;

    static boolean pcLigado() { synchronized (pcs) { return !pcs.isEmpty(); } }

    /** Abre já (ver Compartilhar). null = não deu. Só "content://" de outros apps: nunca arquivos do próprio Mirra. */
    static Item abrir(Context c, Uri u) {
        try {
            String aut = u.getAuthority();
            if (!"content".equals(u.getScheme()) || aut == null || aut.substring(aut.lastIndexOf('@') + 1).startsWith("com.finjackin.mirra")) return null;
            Item i = new Item();
            i.uri = u; i.tam = -1;
            try (Cursor q = c.getContentResolver().query(u, null, null, null, null)) {
                if (q != null && q.moveToFirst()) {
                    int k = q.getColumnIndex(OpenableColumns.DISPLAY_NAME);
                    if (k >= 0) i.nome = q.getString(k);
                }
            } catch (Throwable ignored) {}
            i.fd = c.getContentResolver().openAssetFileDescriptor(u, "r");
            if (i.fd == null) return null;
            i.tam = i.fd.getLength();
            i.inicio = i.fd.getStartOffset();
            if (i.nome == null || i.nome.trim().isEmpty()) i.nome = u.getLastPathSegment() != null ? u.getLastPathSegment().replaceAll(".*[/:]", "") : "arquivo";
            String tipo = c.getContentResolver().getType(u), ext = tipo == null ? null : MimeTypeMap.getSingleton().getExtensionFromMimeType(tipo);
            if (i.nome.lastIndexOf('.') <= 0 && ext != null) i.nome += "." + ext;
            return i;
        } catch (Throwable t) { return null; }
    }

    static void enfileirar(Context c, List<Item> itens) {
        String lote = Seguro.hex(Seguro.sortear(8));
        synchronized (Envios.class) {
            total += itens.size();
            for (int k = 0; k < itens.size(); k++) { Item i = itens.get(k); i.id = lote; i.i = k + 1; i.n = itens.size(); fila.add(i); }
        }
        avisar(c, 0, true);
    }

    static void cancelar(Context c) {
        synchronized (Envios.class) {
            for (Item i; (i = fila.poll()) != null; ) i.fechar();
            Item a = atual;
            if (a != null) a.cancelado = true;
            total = feitos = falhas = 0; motivo = null;
        }
        c.getSystemService(NotificationManager.class).cancel(AVISO);
    }

    /** Ligação "ENVIOS" de um PC pareado; volta quando ela cai. */
    static void atenderPc(final Context c, final Socket s, String pc, final OutputStream out, BufferedReader br) {
        Socket velha;
        synchronized (pcs) { velha = pcs.put(pc, s); }
        if (velha != null) try { velha.close(); } catch (Throwable ignored) {} // o PC voltou: a ligação antiga já morreu
        final LinkedBlockingQueue<String> respostas = new LinkedBlockingQueue<>();
        final boolean[] ocupado = new boolean[1]; // protegido por "out"
        Thread manda = new Thread(new Runnable() {
            @Override public void run() {
                try {
                    while (!s.isClosed()) {
                        Item i = fila.take();
                        synchronized (Envios.class) { atual = i; }
                        synchronized (out) { ocupado[0] = true; }
                        try { enviar(c, i, out, respostas); }
                        finally { synchronized (out) { ocupado[0] = false; } }
                    }
                } catch (Throwable ignored) {
                } finally { try { s.close(); } catch (Throwable ignored) {} }
            }
        }, "Mirra-Envios");
        manda.start();
        if (!fila.isEmpty()) avisar(c, 0, true);
        try {
            for (String l; (l = br.readLine()) != null; ) {
                if (!l.equals("PING")) { respostas.add(l); continue; }
                synchronized (out) { if (!ocupado[0]) { out.write(".\n".getBytes("UTF-8")); out.flush(); } }
            }
        } catch (Throwable ignored) {
        } finally {
            manda.interrupt();
            try { s.close(); } catch (Throwable ignored) {}
            synchronized (pcs) { if (pcs.get(pc) == s) pcs.remove(pc); }
            if (!fila.isEmpty()) avisar(c, 0, true);
        }
    }

    private static final class NaoLeu extends Exception { }

    private static void enviar(Context c, Item i, OutputStream out, LinkedBlockingQueue<String> respostas) throws Exception {
        PowerManager.WakeLock acordado = c.getSystemService(PowerManager.class).newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "Mirra:envio");
        WifiManager.WifiLock wifi = ((WifiManager) c.getApplicationContext().getSystemService(Context.WIFI_SERVICE)).createWifiLock(WifiManager.WIFI_MODE_FULL_HIGH_PERF, "Mirra:envio");
        boolean acabou = false;
        try {
            acordado.acquire(6 * 3600 * 1000L); wifi.acquire();
            respostas.clear();
            JSONObject j = new JSONObject().put("id", i.id).put("i", i.i).put("n", i.n).put("nome", i.nome).put("tam", i.tam);
            out.write((j + "\n").getBytes("UTF-8")); out.flush();
            String r = resposta(respostas, 20);
            if (!r.startsWith("DE ")) { acabou = true; fim(c, i, r.startsWith("NAO ") ? r.substring(4) : r); return; }
            long pos = Long.parseLong(r.substring(3).trim());
            boolean leu = true;
            try { copiar(c, i, pos, out); } catch (NaoLeu e) { leu = false; }
            if (i.cancelado || !leu) {
                inteiro(out, -1); out.flush();
                acabou = true;
                resposta(respostas, 20);
                if (!i.cancelado) fim(c, i, "não deu para ler");
                return;
            }
            inteiro(out, 0); out.flush();
            r = resposta(respostas, 90);
            acabou = true;
            fim(c, i, r.equals("OK") ? null : r.startsWith("NAO ") ? r.substring(4) : r);
        } finally {
            if (wifi.isHeld()) wifi.release();
            if (acordado.isHeld()) acordado.release();
            boolean volta;
            synchronized (Envios.class) {
                if (atual == i) atual = null;
                volta = !acabou && !i.cancelado && ++i.tentativas < MAX_TENTATIVAS;
                if (volta) fila.addFirst(i); // caiu: continua quando o PC voltar
            }
            if (!volta) { i.fechar(); if (!acabou && !i.cancelado) fim(c, i, "a conexão caiu"); }
        }
    }

    private static void copiar(Context c, Item i, long pos, OutputStream out) throws Exception {
        InputStream in;
        try {
            in = new FileInputStream(i.fd.getFileDescriptor());
            try { ((FileInputStream) in).getChannel().position(i.inicio + pos); }
            catch (IOException semPosicao) { // o app manda por um cano: do começo só uma vez, depois precisa reabrir
                if (i.usado) in = c.getContentResolver().openInputStream(i.uri);
                for (long falta = pos; falta > 0; ) { long p = in.skip(falta); if (p <= 0) { if (in.read() < 0) throw new IOException("acabou antes"); p = 1; } falta -= p; }
            }
            i.usado = true;
        } catch (Throwable t) { throw new NaoLeu(); }
        byte[] b = new byte[BLOCO];
        while (!i.cancelado && (i.tam < 0 || pos < i.tam)) {
            int n;
            try { n = in.read(b, 0, i.tam < 0 ? BLOCO : (int) Math.min(BLOCO, i.tam - pos)); } catch (IOException e) { throw new NaoLeu(); }
            if (n < 0) { if (i.tam >= 0) throw new NaoLeu(); break; }
            if (n == 0) continue;
            inteiro(out, n);
            out.write(b, 0, n);
            pos += n;
            avisar(c, pos, false);
        }
    }

    private static void inteiro(OutputStream out, int v) throws IOException { out.write(v >>> 24); out.write(v >>> 16); out.write(v >>> 8); out.write(v); }

    private static String resposta(LinkedBlockingQueue<String> q, int s) throws Exception {
        String r = q.poll(s, TimeUnit.SECONDS);
        if (r == null) throw new IOException("PC nao respondeu");
        return r;
    }

    private static void fim(Context c, Item i, String erro) {
        i.fechar();
        synchronized (Envios.class) {
            if (atual == i) atual = null;
            if (i.cancelado) return;
            if (erro == null) feitos++; else { falhas++; motivo = i.nome + ": " + erro; }
        }
        avisar(c, 0, true);
    }

    private static synchronized void avisar(Context c, long pos, boolean ja) {
        long agora = android.os.SystemClock.elapsedRealtime();
        if (!ja && agora - ultimoAviso < 700) return;
        ultimoAviso = agora;
        if (total == 0) return;
        try {
            NotificationManager nm = c.getSystemService(NotificationManager.class);
            NotificationChannel ch = new NotificationChannel(CANAL, "Arquivos para o PC", NotificationManager.IMPORTANCE_LOW);
            ch.setShowBadge(false);
            nm.createNotificationChannel(ch);
            Notification.Builder b = new Notification.Builder(c, CANAL).setOnlyAlertOnce(true);
            boolean acabou = feitos + falhas >= total;
            if (acabou) {
                b.setSmallIcon(falhas > 0 ? android.R.drawable.stat_notify_error : android.R.drawable.stat_sys_upload_done).setAutoCancel(true)
                    .setContentTitle(feitos == 0 ? "Não foi para o PC" : feitos == 1 ? "Arquivo enviado para o PC" : feitos + " arquivos enviados para o PC");
                if (falhas > 0) b.setContentText((falhas > 1 ? falhas + " não foram. " : "") + motivo); else b.setTimeoutAfter(8000);
                total = feitos = falhas = 0; motivo = null;
            } else {
                Item a = atual;
                PendingIntent canc = PendingIntent.getService(c, 0, new Intent(c, MirraService.class).setAction(CANCELAR), PendingIntent.FLAG_IMMUTABLE);
                b.setOngoing(true).addAction(new Notification.Action.Builder(null, "Cancelar", canc).build());
                if (!pcLigado()) b.setSmallIcon(android.R.drawable.stat_sys_upload_done).setContentTitle("Esperando o PC").setContentText("Abra o Mirra no PC para enviar");
                else {
                    b.setSmallIcon(android.R.drawable.stat_sys_upload).setContentTitle("Enviando para o PC" + (total > 1 ? " (" + Math.min(total, feitos + falhas + 1) + " de " + total + ")" : ""));
                    if (a != null) b.setContentText(a.nome).setProgress(1000, a.tam > 0 ? (int) (pos * 1000 / a.tam) : 0, a.tam <= 0);
                }
            }
            nm.notify(AVISO, b.build());
        } catch (Throwable ignored) {}
    }
}
