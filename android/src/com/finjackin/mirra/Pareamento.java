package com.finjackin.mirra;

import android.content.ContentProvider;
import android.content.ContentValues;
import android.content.Context;
import android.content.SharedPreferences;
import android.database.Cursor;
import android.net.Uri;
import android.os.Binder;
import android.os.Bundle;
import android.os.Process;
import android.util.Base64;

import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;

/**
 * PCs pareados com este celular: cada um com a própria chave de 32 bytes (do QR code ou do cabo).
 * Guardados só no app (SharedPreferences privadas). O motor (uid shell) e o PC pelo cabo (adb shell "content call")
 * chegam aqui pelo provedor, que só atende o shell, o root e o próprio app:
 *   chave(pcId) -> {chave}, id -> {id}, parear("pcId|chaveHex|nomeHex") -> {id}, confere("pcId|provaHex") -> {ok}.
 */
public class Pareamento extends ContentProvider {
    public static final String AUTORIDADE = "com.finjackin.mirra.pareamento";

    static SharedPreferences prefs(Context c) { return c.getSharedPreferences("pareamento", Context.MODE_PRIVATE); }

    /** Identidade deste celular (sorteada uma vez). */
    public static synchronized String id(Context c) {
        SharedPreferences p = prefs(c);
        String id = p.getString("id", null);
        if (id == null) { id = Seguro.hex(Seguro.sortear(16)); p.edit().putString("id", id).commit(); }
        return id;
    }

    public static byte[] chave(Context c, String pcId) {
        String v = prefs(c).getString("pc." + pcId, null);
        if (v == null) return null;
        byte[] k = Seguro.deHex(v.split("\\|")[0]);
        return k.length == 32 ? k : null;
    }

    public static void salvar(Context c, String pcId, byte[] k, String nome) {
        prefs(c).edit().putString("pc." + pcId, Seguro.hex(k) + "|" + Base64.encodeToString(nome.getBytes(java.nio.charset.StandardCharsets.UTF_8), Base64.NO_WRAP)).commit();
    }

    public static void remover(Context c, String pcId) { prefs(c).edit().remove("pc." + pcId).commit(); }

    /** {pcId, nome} de cada PC pareado. */
    public static List<String[]> lista(Context c) {
        List<String[]> l = new ArrayList<>();
        for (Map.Entry<String, ?> e : prefs(c).getAll().entrySet()) {
            if (!e.getKey().startsWith("pc.")) continue;
            String nome = "PC";
            try { nome = new String(Base64.decode(String.valueOf(e.getValue()).split("\\|")[1], Base64.DEFAULT), "UTF-8"); } catch (Throwable ignored) {}
            l.add(new String[] { e.getKey().substring(3), nome });
        }
        return l;
    }

    /** QR do PC: "MIRRA1;pcId;chave(base64url);nome(base64url)". Devolve o nome do PC ou null se não for do Mirra. */
    public static String lerQr(Context c, String texto) {
        if (texto == null) return null;
        String[] p = texto.trim().split(";");
        if (p.length < 4 || !p[0].equals("MIRRA1") || !p[1].matches("[0-9a-f]{32}")) return null;
        byte[] k;
        String nome;
        try {
            k = Base64.decode(p[2], Base64.URL_SAFE | Base64.NO_WRAP | Base64.NO_PADDING);
            nome = new String(Base64.decode(p[3], Base64.URL_SAFE | Base64.NO_WRAP | Base64.NO_PADDING), "UTF-8");
        } catch (Throwable t) { return null; }
        if (k.length != 32) return null;
        salvar(c, p[1], k, nome);
        return nome;
    }

    /** Chaves do lado do app (servidor da porta 47910). */
    public static Seguro.Chaves chavesDoApp(final Context c) {
        return new Seguro.Chaves() {
            @Override public byte[] chave(String pcId) {
                return "local".equals(pcId) ? Seguro.chaveLocal(Notificacoes.SENHA) : Pareamento.chave(c, pcId);
            }
            @Override public String celId() { return id(c); }
        };
    }

    @Override public boolean onCreate() { return true; }

    @Override
    public Bundle call(String metodo, String arg, Bundle extras) {
        int uid = Binder.getCallingUid();
        if (uid != 2000 && uid != 0 && uid != Process.myUid()) throw new SecurityException("so o motor do Mirra");
        Context c = getContext();
        Bundle r = new Bundle();
        if ("id".equals(metodo)) { r.putString("id", id(c)); return r; }
        if ("chave".equals(metodo)) {
            byte[] k = arg == null ? null : chave(c, arg);
            if (k != null) r.putString("chave", Seguro.hex(k));
            return r;
        }
        if ("parear".equals(metodo) && arg != null) {
            String[] p = arg.split("\\|");
            byte[] k = p.length >= 2 ? Seguro.deHex(p[1]) : new byte[0];
            if (p.length < 2 || !p[0].matches("[0-9a-f]{32}") || k.length != 32) { r.putString("erro", "invalido"); return r; }
            String nome = "PC";
            try { if (p.length > 2 && Seguro.deHex(p[2]).length > 0) nome = new String(Seguro.deHex(p[2]), "UTF-8"); } catch (Throwable ignored) {}
            salvar(c, p[0], k, nome);
            r.putString("id", id(c));
            return r;
        }
        if ("confere".equals(metodo) && arg != null) {
            String[] p = arg.split("\\|");
            byte[] k = p.length == 2 ? chave(c, p[0]) : null;
            r.putString("id", id(c));
            r.putBoolean("ok", k != null && MessageDigest.isEqual(Seguro.deHex(p[1]), Seguro.hmac(k, "mirra-confere")));
            return r;
        }
        return null;
    }

    @Override public Cursor query(Uri uri, String[] p, String s, String[] a, String o) { return null; }
    @Override public String getType(Uri uri) { return null; }
    @Override public Uri insert(Uri uri, ContentValues v) { return null; }
    @Override public int delete(Uri uri, String s, String[] a) { return 0; }
    @Override public int update(Uri uri, ContentValues v, String s, String[] a) { return 0; }
}
