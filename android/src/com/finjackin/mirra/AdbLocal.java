package com.finjackin.mirra;

import android.content.Context;

import java.io.DataInputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.OutputStream;
import java.math.BigInteger;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.security.KeyFactory;
import java.security.KeyPair;
import java.security.KeyPairGenerator;
import java.security.interfaces.RSAPrivateKey;
import java.security.interfaces.RSAPublicKey;
import java.security.spec.PKCS8EncodedKeySpec;

/**
 * Cliente ADB mínimo, dentro do app, para o próprio celular (127.0.0.1:5555, ADB por TCP sem TLS): depois de reiniciar,
 * o app sobe o motor sozinho, sem PC. Protocolo do AOSP (packages/modules/adb docs/dev/protocol.md): mensagens de 24 bytes
 * little-endian (comando, arg0, arg1, tamanho, soma, comando^0xFFFFFFFF); CNXN -> AUTH TOKEN(1) -> AUTH SIGNATURE(2) com
 * RSA PKCS#1 v1.5 + DigestInfo SHA-1 sobre o token; chave desconhecida -> AUTH RSAPUBLICKEY(3) no formato android_pubkey
 * (base64 + " nome\0"), que o motor autoriza uma vez por IAdbManager.allowDebugging(true, chave).
 */
public final class AdbLocal {
    private AdbLocal() {}

    static final int CNXN = 0x4e584e43, AUTH = 0x48545541, OPEN = 0x4e45504f, OKAY = 0x59414b4f, CLSE = 0x45534c43, WRTE = 0x45545257;
    static final int VERSAO = 0x01000001, MAXDATA = 256 * 1024;
    static final String MOTOR = "CLASSPATH=/data/local/tmp/mirra-motor.jar nohup app_process /system/bin com.finjackin.mirra.motor.MotorMain >/dev/null 2>&1 &";

    static File arquivoChave(Context c) { return new File(c.getFilesDir(), "adb_chave.pk8"); }
    static File arquivoLigado(Context c) { return new File(c.getFilesDir(), "adb_autoinicio"); }

    public static boolean ligado(Context c) { return arquivoLigado(c).exists(); }

    public static void ligar(Context c, boolean on) {
        try {
            if (on) new FileOutputStream(arquivoLigado(c)).close();
            else { arquivoLigado(c).delete(); arquivoChave(c).delete(); }
        } catch (Throwable ignored) {}
    }

    static synchronized KeyPair chaves(Context c) throws Exception {
        File f = arquivoChave(c);
        KeyFactory kf = KeyFactory.getInstance("RSA");
        if (f.exists()) {
            byte[] b = new byte[(int) f.length()];
            try (DataInputStream in = new DataInputStream(new FileInputStream(f))) { in.readFully(b); }
            RSAPrivateKey pr = (RSAPrivateKey) kf.generatePrivate(new PKCS8EncodedKeySpec(b));
            java.security.interfaces.RSAPrivateCrtKey crt = (java.security.interfaces.RSAPrivateCrtKey) pr;
            RSAPublicKey pu = (RSAPublicKey) kf.generatePublic(new java.security.spec.RSAPublicKeySpec(crt.getModulus(), crt.getPublicExponent()));
            return new KeyPair(pu, pr);
        }
        KeyPairGenerator g = KeyPairGenerator.getInstance("RSA");
        g.initialize(2048);
        KeyPair kp = g.generateKeyPair();
        try (FileOutputStream o = new FileOutputStream(f)) { o.write(kp.getPrivate().getEncoded()); }
        return kp;
    }

    /** Chave pública no formato do adb (android_pubkey: 64 palavras, n0inv, módulo, rr, expoente; base64 + " mirra@celular"). */
    public static String chavePublica(Context c) throws Exception {
        RSAPublicKey pu = (RSAPublicKey) chaves(c).getPublic();
        BigInteger n = pu.getModulus(), r32 = BigInteger.ONE.shiftLeft(32);
        BigInteger n0inv = n.mod(r32).modInverse(r32).negate().mod(r32);
        BigInteger rr = BigInteger.ONE.shiftLeft(4096).mod(n);
        ByteBuffer bb = ByteBuffer.allocate(4 + 4 + 256 + 256 + 4).order(ByteOrder.LITTLE_ENDIAN);
        bb.putInt(64).putInt(n0inv.intValue());
        bb.put(le(n, 256)).put(le(rr, 256)).putInt(pu.getPublicExponent().intValue());
        return android.util.Base64.encodeToString(bb.array(), android.util.Base64.NO_WRAP) + " mirra@celular";
    }

    static byte[] le(BigInteger v, int tam) {
        byte[] be = v.toByteArray(), r = new byte[tam];
        for (int i = 0; i < tam && i < be.length; i++) r[i] = be[be.length - 1 - i];
        return r;
    }

    static final byte[] SHA1_INFO = {0x30, 0x21, 0x30, 0x09, 0x06, 0x05, 0x2b, 0x0e, 0x03, 0x02, 0x1a, 0x05, 0x00, 0x04, 0x14};

    /** RSA_sign(NID_sha1) do BoringSSL com o token no lugar do resumo: 00 01 FF.. 00 DigestInfo token, elevado a d. */
    static byte[] assinar(RSAPrivateKey pr, byte[] token) {
        int k = (pr.getModulus().bitLength() + 7) / 8;
        byte[] em = new byte[k];
        int t = SHA1_INFO.length + token.length;
        em[1] = 1;
        for (int i = 2; i < k - t - 1; i++) em[i] = (byte) 0xFF;
        System.arraycopy(SHA1_INFO, 0, em, k - t, SHA1_INFO.length);
        System.arraycopy(token, 0, em, k - token.length, token.length);
        byte[] s = new BigInteger(1, em).modPow(pr.getPrivateExponent(), pr.getModulus()).toByteArray();
        if (s.length == k) return s;
        byte[] o = new byte[k];
        if (s.length > k) System.arraycopy(s, s.length - k, o, 0, k); else System.arraycopy(s, 0, o, k - s.length, s.length);
        return o;
    }

    static void enviar(OutputStream o, int cmd, int a0, int a1, byte[] dados) throws Exception {
        int n = dados == null ? 0 : dados.length, soma = 0;
        for (int i = 0; i < n; i++) soma += dados[i] & 0xFF;
        ByteBuffer h = ByteBuffer.allocate(24).order(ByteOrder.LITTLE_ENDIAN);
        h.putInt(cmd).putInt(a0).putInt(a1).putInt(n).putInt(soma).putInt(~cmd);
        o.write(h.array());
        if (n > 0) o.write(dados);
        o.flush();
    }

    static final class Msg { int cmd, a0, a1; byte[] dados; }

    static Msg ler(DataInputStream in) throws Exception {
        byte[] h = new byte[24];
        in.readFully(h);
        ByteBuffer b = ByteBuffer.wrap(h).order(ByteOrder.LITTLE_ENDIAN);
        Msg m = new Msg();
        m.cmd = b.getInt(); m.a0 = b.getInt(); m.a1 = b.getInt();
        int n = b.getInt();
        if (n < 0 || n > MAXDATA * 4) throw new Exception("mensagem grande demais");
        m.dados = new byte[n];
        in.readFully(m.dados);
        return m;
    }

    /**
     * Conecta, autentica e roda um comando no shell; devolve a saída (ou null). esperaAutorizacao: ms esperando a pessoa
     * (ou o motor) aceitar a chave nova.
     */
    public static String shell(Context c, String comando, int esperaAutorizacao) {
        try (Socket s = new Socket()) {
            s.connect(new InetSocketAddress("127.0.0.1", 5555), 2000);
            s.setSoTimeout(5000);
            DataInputStream in = new DataInputStream(new java.io.BufferedInputStream(s.getInputStream()));
            OutputStream out = s.getOutputStream();
            KeyPair kp = chaves(c);
            enviar(out, CNXN, VERSAO, MAXDATA, "host::\0".getBytes("UTF-8"));
            boolean assinou = false, mandouChave = false;
            while (true) {
                Msg m = ler(in);
                if (m.cmd == CNXN) break;
                if (m.cmd != AUTH || m.a0 != 1) throw new Exception("resposta inesperada " + Integer.toHexString(m.cmd));
                if (!assinou) { assinou = true; enviar(out, AUTH, 2, 0, assinar((RSAPrivateKey) kp.getPrivate(), m.dados)); }
                else if (!mandouChave) {
                    mandouChave = true;
                    s.setSoTimeout(Math.max(5000, esperaAutorizacao));
                    enviar(out, AUTH, 3, 0, (chavePublica(c) + "\0").getBytes("UTF-8"));
                } else throw new Exception("chave recusada");
            }
            s.setSoTimeout(8000);
            enviar(out, OPEN, 1, 0, ("shell:" + comando + "\0").getBytes("UTF-8"));
            StringBuilder sb = new StringBuilder();
            int remoto = 0;
            while (true) {
                Msg m;
                try { m = ler(in); } catch (java.io.EOFException e) { break; }
                if (m.cmd == OKAY) { remoto = m.a0; continue; }
                if (m.cmd == WRTE) { sb.append(new String(m.dados, "UTF-8")); enviar(out, OKAY, 1, m.a0, null); continue; }
                if (m.cmd == CLSE) { if (remoto != 0) enviar(out, CLSE, 1, remoto, null); break; }
            }
            return sb.toString();
        } catch (Throwable t) {
            erro = String.valueOf(t);
            return null;
        }
    }

    public static volatile String erro = "";

    /** Sobe o motor (depois de reiniciar): espera o adbd do próprio celular aparecer, até ~3 min. */
    public static void subirMotor(Context c) {
        if (!ligado(c)) return;
        for (int i = 0; i < 60; i++) {
            if (motorVivo()) return;
            if (shell(c, MOTOR, 0) != null) {
                try { Thread.sleep(1500); } catch (Throwable ignored) {}
                if (motorVivo()) return;
            }
            try { Thread.sleep(3000); } catch (Throwable ignored) {}
        }
    }

    static boolean motorVivo() {
        try (Socket s = new Socket()) { s.connect(new InetSocketAddress("127.0.0.1", 47911), 500); return true; }
        catch (Throwable t) { return false; }
    }
}
