package com.finjackin.mirra;

import java.io.ByteArrayOutputStream;
import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.Socket;
import java.security.MessageDigest;
import java.security.SecureRandom;

import javax.crypto.Cipher;
import javax.crypto.Mac;
import javax.crypto.spec.GCMParameterSpec;
import javax.crypto.spec.SecretKeySpec;

/**
 * Toda ligação PC <-> celular (motor 47911 e app 47910) passa por aqui (par do Seguro.cs).
 * Cada PC pareado tem uma chave de 32 bytes só dele (QR code ou cabo). Aperto de mão:
 *   PC  -> "MIRRA-OLA 1 <pcId> <nC>"
 *   cel -> "OK <celId> <nS> <provaS>"   (ou "ERRO naopareado")
 *   PC  -> "<provaC>"
 * provas = HMAC-SHA256(chave, ...) com os dois sorteios: os dois lados provam que têm a chave sem mandá-la.
 * Depois tudo vai cifrado com AES-256-GCM (chave própria por sentido, contador como nonce): registros
 * [u32 tamanho][cifrado + etiqueta de 16]. "PING" (só responde PONG) é a única coisa aceita sem aperto de mão.
 * Ligações locais app <-> motor usam o pcId "local" (chave tirada da senha que só o shell recebe).
 */
public final class Seguro {
    public static final String VERSAO = "1";
    static final int MAX_REG = 65536, ETIQ = 16;
    static final SecureRandom SORTEIO = new SecureRandom();

    public interface Chaves {
        /** Chave de 32 bytes deste PC (ou de "local"); null = não pareado. */
        byte[] chave(String pcId);
        String celId();
    }

    public static final class Canal {
        public final InputStream in;
        public final OutputStream out;
        public final String par;
        private final byte[] udp;

        Canal(InputStream in, OutputStream out, String par, byte[] udp) { this.in = in; this.out = out; this.par = par; this.udp = udp; }

        /** Chave do vídeo UDP desta ligação: lado "cel" (celular manda) ou "pc"; token da oferta. */
        public byte[] chaveUdp(String lado, int token) {
            return hmac(udp, "mirra-udp-" + lado + "|" + String.format("%08x", token));
        }
    }

    /** Servidor: "PING" -> PONG e devolve null; aperto de mão certo -> Canal; qualquer outra coisa -> exceção. */
    public static Canal aceitar(Socket s, Chaves ch) throws Exception {
        int antes = s.getSoTimeout();
        s.setSoTimeout(10000);
        InputStream in = s.getInputStream();
        OutputStream out = s.getOutputStream();
        String l = lerLinha(in);
        if (l.equals("PING")) { // quem pinga (app daqui) às vezes já fechou: tudo bem
            try { out.write("PONG\n".getBytes("UTF-8")); out.flush(); } catch (IOException ignored) {}
            return null;
        }
        String[] p = l.split(" ");
        if (p.length < 4 || !p[0].equals("MIRRA-OLA") || !p[1].equals(VERSAO) || p[3].length() != 32) throw new IOException("sem aperto de mao");
        String pcId = p[2], nC = p[3];
        byte[] k = ch.chave(pcId);
        if (k == null || k.length != 32) { out.write("ERRO naopareado\n".getBytes("UTF-8")); out.flush(); throw new IOException("PC nao pareado: " + pcId); }
        String celId = ch.celId(), nS = hex(sortear(16)), base = nC + "|" + nS;
        out.write(("OK " + celId + " " + nS + " " + hex(hmac(k, "mirra-prova-s|" + pcId + "|" + celId + "|" + base)) + "\n").getBytes("UTF-8"));
        out.flush();
        byte[] provaC = deHex(lerLinha(in));
        if (!MessageDigest.isEqual(provaC, hmac(k, "mirra-prova-c|" + pcId + "|" + celId + "|" + base))) throw new IOException("prova errada de " + pcId);
        s.setSoTimeout(antes);
        return new Canal(new Entrada(in, hmac(k, "mirra-cs|" + base)), new Saida(out, hmac(k, "mirra-sc|" + base)), pcId, hmac(k, "mirra-udp|" + base));
    }

    /** Cliente (ligações locais app <-> motor). */
    public static Canal conectar(Socket s, String pcId, byte[] k) throws Exception {
        int antes = s.getSoTimeout();
        s.setSoTimeout(10000);
        InputStream in = s.getInputStream();
        OutputStream out = s.getOutputStream();
        String nC = hex(sortear(16));
        out.write(("MIRRA-OLA " + VERSAO + " " + pcId + " " + nC + "\n").getBytes("UTF-8"));
        out.flush();
        String[] p = lerLinha(in).split(" ");
        if (p.length < 4 || !p[0].equals("OK")) throw new IOException("recusado: " + p[0]);
        String celId = p[1], base = nC + "|" + p[2];
        if (!MessageDigest.isEqual(deHex(p[3]), hmac(k, "mirra-prova-s|" + pcId + "|" + celId + "|" + base))) throw new IOException("prova errada do celular");
        out.write((hex(hmac(k, "mirra-prova-c|" + pcId + "|" + celId + "|" + base)) + "\n").getBytes("UTF-8"));
        out.flush();
        s.setSoTimeout(antes);
        return new Canal(new Entrada(in, hmac(k, "mirra-sc|" + base)), new Saida(out, hmac(k, "mirra-cs|" + base)), celId, hmac(k, "mirra-udp|" + base));
    }

    /** Chave das ligações locais (app <-> motor) a partir da senha que só o shell recebe do NotifProvider. */
    public static byte[] chaveLocal(String senha) {
        try { return MessageDigest.getInstance("SHA-256").digest(("mirra-local|" + senha).getBytes("UTF-8")); }
        catch (Exception e) { throw new IllegalStateException(e); }
    }

    // ---------- registros cifrados ----------

    static byte[] nonce(long n) {
        byte[] b = new byte[12];
        for (int i = 0; i < 8; i++) b[4 + i] = (byte) (n >>> (56 - 8 * i));
        return b;
    }

    static final class Saida extends OutputStream {
        private final OutputStream out;
        private final SecretKeySpec chave;
        private final Cipher c;
        private long n;
        // write(int) (DataOutputStream.writeByte/writeInt) junta aqui até o próximo write(byte[]) ou flush
        private final byte[] miudos = new byte[64];
        private int nMiudos;

        Saida(OutputStream out, byte[] k) throws Exception {
            this.out = out;
            chave = new SecretKeySpec(k, "AES");
            c = Cipher.getInstance("AES/GCM/NoPadding");
        }

        private void registro(byte[] b, int off, int len) throws IOException {
            try {
                c.init(Cipher.ENCRYPT_MODE, chave, new GCMParameterSpec(128, nonce(n++)));
                byte[] r = new byte[4 + len + ETIQ];
                int t = len + ETIQ;
                r[0] = (byte) (t >>> 24); r[1] = (byte) (t >>> 16); r[2] = (byte) (t >>> 8); r[3] = (byte) t;
                c.doFinal(b, off, len, r, 4);
                out.write(r);
            } catch (IOException e) { throw e; } catch (Exception e) { throw new IOException(e); }
        }

        private void soltarMiudos() throws IOException {
            if (nMiudos == 0) return;
            int m = nMiudos;
            nMiudos = 0;
            registro(miudos, 0, m);
        }

        @Override public synchronized void write(int b) throws IOException {
            miudos[nMiudos++] = (byte) b;
            if (nMiudos == miudos.length) soltarMiudos();
        }

        @Override public synchronized void write(byte[] b, int off, int len) throws IOException {
            if (nMiudos > 0) {
                if (nMiudos + len <= MAX_REG) { // cabeçalho miúdo + dados no mesmo registro
                    byte[] j = new byte[nMiudos + len];
                    System.arraycopy(miudos, 0, j, 0, nMiudos);
                    System.arraycopy(b, off, j, nMiudos, len);
                    nMiudos = 0;
                    registro(j, 0, j.length);
                    return;
                }
                soltarMiudos();
            }
            while (len > 0) {
                int m = Math.min(len, MAX_REG);
                registro(b, off, m);
                off += m; len -= m;
            }
        }

        @Override public synchronized void flush() throws IOException { soltarMiudos(); out.flush(); }
        @Override public void close() throws IOException { try { flush(); } catch (IOException ignored) {} out.close(); }
    }

    static final class Entrada extends InputStream {
        private final InputStream in;
        private final SecretKeySpec chave;
        private final Cipher c;
        private long n;
        private byte[] buf = new byte[0];
        private int pos, fim;

        Entrada(InputStream in, byte[] k) throws Exception {
            this.in = in;
            chave = new SecretKeySpec(k, "AES");
            c = Cipher.getInstance("AES/GCM/NoPadding");
        }

        /** false = fim limpo da ligação (entre registros). */
        private boolean proximo() throws IOException {
            byte[] cab = new byte[4];
            int lido = 0;
            while (lido < 4) {
                int r = in.read(cab, lido, 4 - lido);
                if (r < 0) { if (lido == 0) return false; throw new EOFException(); }
                lido += r;
            }
            int t = ((cab[0] & 0xFF) << 24) | ((cab[1] & 0xFF) << 16) | ((cab[2] & 0xFF) << 8) | (cab[3] & 0xFF);
            if (t < ETIQ || t > MAX_REG + ETIQ) throw new IOException("registro invalido");
            byte[] ct = new byte[t];
            lido = 0;
            while (lido < t) { int r = in.read(ct, lido, t - lido); if (r < 0) throw new EOFException(); lido += r; }
            try {
                c.init(Cipher.DECRYPT_MODE, chave, new GCMParameterSpec(128, nonce(n++)));
                buf = c.doFinal(ct);
            } catch (Exception e) { throw new IOException("registro adulterado"); }
            pos = 0; fim = buf.length;
            return true;
        }

        @Override public synchronized int read() throws IOException {
            while (pos >= fim) if (!proximo()) return -1;
            return buf[pos++] & 0xFF;
        }

        @Override public synchronized int read(byte[] b, int off, int len) throws IOException {
            if (len == 0) return 0;
            while (pos >= fim) if (!proximo()) return -1;
            int m = Math.min(len, fim - pos);
            System.arraycopy(buf, pos, b, off, m);
            pos += m;
            return m;
        }

        @Override public synchronized int available() { return fim - pos; }
        @Override public void close() throws IOException { in.close(); }
    }

    // ---------- UDP (vídeo): [u64 contador][cifrado + etiqueta] ----------

    public static final class Udp {
        private final SecretKeySpec chaveTx, chaveRx;
        private final Cipher cTx, cRx;
        private long n = 1;

        public Udp(byte[] tx, byte[] rx) throws Exception {
            chaveTx = new SecretKeySpec(tx, "AES");
            chaveRx = new SecretKeySpec(rx, "AES");
            cTx = Cipher.getInstance("AES/GCM/NoPadding");
            cRx = Cipher.getInstance("AES/GCM/NoPadding");
        }

        public synchronized byte[] selar(byte[] p, int off, int len) throws Exception {
            long k = n++;
            byte[] r = new byte[8 + len + ETIQ];
            for (int i = 0; i < 8; i++) r[i] = (byte) (k >>> (56 - 8 * i));
            cTx.init(Cipher.ENCRYPT_MODE, chaveTx, new GCMParameterSpec(128, nonce(k)));
            cTx.doFinal(p, off, len, r, 8);
            return r;
        }

        /** Abre no próprio buffer (a partir da posição 0); devolve o tamanho ou -1 se não for nosso/adulterado. */
        public synchronized int abrir(byte[] b, int len, byte[] dst) {
            if (len < 8 + ETIQ) return -1;
            long k = 0;
            for (int i = 0; i < 8; i++) k = (k << 8) | (b[i] & 0xFF);
            try {
                cRx.init(Cipher.DECRYPT_MODE, chaveRx, new GCMParameterSpec(128, nonce(k)));
                return cRx.doFinal(b, 8, len - 8, dst, 0);
            } catch (Exception e) { return -1; }
        }
    }

    // ---------- utilidades ----------

    static String lerLinha(InputStream in) throws IOException {
        ByteArrayOutputStream b = new ByteArrayOutputStream();
        while (true) {
            int c = in.read();
            if (c < 0) throw new EOFException();
            if (c == '\n') break;
            if (b.size() > 600) throw new IOException("linha longa");
            b.write(c);
        }
        return new String(b.toByteArray(), "UTF-8").trim();
    }

    public static byte[] hmac(byte[] k, String msg) {
        try {
            Mac m = Mac.getInstance("HmacSHA256");
            m.init(new SecretKeySpec(k, "HmacSHA256"));
            return m.doFinal(msg.getBytes("UTF-8"));
        } catch (Exception e) { throw new IllegalStateException(e); }
    }

    public static byte[] sortear(int n) { byte[] b = new byte[n]; SORTEIO.nextBytes(b); return b; }

    public static String hex(byte[] b) {
        StringBuilder s = new StringBuilder(b.length * 2);
        for (byte x : b) s.append(Character.forDigit((x >> 4) & 15, 16)).append(Character.forDigit(x & 15, 16));
        return s.toString();
    }

    public static byte[] deHex(String s) {
        if (s == null || (s.length() & 1) != 0) return new byte[0];
        byte[] b = new byte[s.length() / 2];
        for (int i = 0; i < b.length; i++) {
            int a = Character.digit(s.charAt(2 * i), 16), c = Character.digit(s.charAt(2 * i + 1), 16);
            if (a < 0 || c < 0) return new byte[0];
            b[i] = (byte) ((a << 4) | c);
        }
        return b;
    }
}
