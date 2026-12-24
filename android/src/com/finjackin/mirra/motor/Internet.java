package com.finjackin.mirra.motor;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.net.URI;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;

import javax.crypto.Cipher;
import javax.crypto.Mac;
import javax.crypto.spec.GCMParameterSpec;
import javax.crypto.spec.SecretKeySpec;
import javax.net.ssl.HttpsURLConnection;
import javax.net.ssl.SSLSocket;
import javax.net.ssl.SSLSocketFactory;

/** Modo internet (4G/5G), lado do celular (par do Internet.cs). O PC manda "INTERNET <segredo> <url> <chave>" pelo
 *  Wi-Fi/cabo; o motor guarda em /data/local/tmp/mirra-internet e fica ligado ao Worker da Cloudflare
 *  (/ws/{sala}/cel, WebSocket). Oferta do PC (cifrada com o segredo) -> resposta com os endereços daqui; os dois
 *  furam o NAT e o túnel UDP leva as ligações TCP do PC até 127.0.0.1 (47910/47911) daqui. */
final class Internet {
    static final String ARQ = "/data/local/tmp/mirra-internet";
    static volatile byte[] segredo = new byte[0];
    static volatile String url = "", chave = "";
    private static final Object trava = new Object();
    private static Tunel tunel;
    private static final Map<Long, Long> idsVistos = new ConcurrentHashMap<>();
    private static volatile Socket ws;
    private static Thread lacoWs;
    private static final SecureRandom rnd = new SecureRandom();

    private static String configWs() { return url + " " + chave + " " + hexMaiusc(segredo); }

    static boolean temWorker() { return segredo.length == 32 && url.length() > 0 && chave.length() > 0; }

    static void iniciar() {
        try {
            String[] p = MotorMain.lerTexto(ARQ, "").trim().split("\\s+");
            if (p.length >= 3) aplicar(p[0], p[1], p[2]);
        } catch (Throwable t) { MotorMain.log("internet: config", t); }
        garantirWs();
    }

    private static void aplicar(String seg, String u, String c) {
        segredo = hex(seg);
        url = "-".equals(u) ? "" : u;
        chave = "-".equals(c) ? "" : c;
    }

    /** "INTERNET <segredo hex> <url|-> <chave|->" vindo do PC pelo Wi-Fi/cabo. */
    static String parear(String linha) {
        String[] p = linha.trim().split("\\s+");
        if (p.length < 4 || p[1].length() != 64) return "ERRO";
        String novo = p[1] + " " + p[2] + " " + p[3];
        if (novo.equals(MotorMain.lerTexto(ARQ, "").trim())) return "OK";
        try {
            java.io.FileOutputStream f = new java.io.FileOutputStream(ARQ);
            f.write(novo.getBytes("UTF-8"));
            f.close();
            new java.io.File(ARQ).setReadable(false, false);
            new java.io.File(ARQ).setReadable(true, true);
        } catch (Throwable t) { MotorMain.log("internet: gravar", t); }
        aplicar(p[1], p[2], p[3]);
        MotorMain.log("internet: pareado (worker " + (url.isEmpty() ? "nenhum" : url) + ")");
        Socket s = ws;
        if (s != null) try { s.close(); } catch (Throwable ignored) {} // religa com a configuração nova
        garantirWs();
        return "OK";
    }

    // ---------- cifra da sinalização ----------
    static byte[] hmac(byte[] k, byte[] d) throws Exception {
        Mac m = Mac.getInstance("HmacSHA256");
        m.init(new SecretKeySpec(k, "HmacSHA256"));
        return m.doFinal(d);
    }

    static String hexMaiusc(byte[] b) {
        StringBuilder sb = new StringBuilder();
        for (byte x : b) sb.append(String.format("%02X", x & 0xff));
        return sb.toString();
    }

    static byte[] hex(String s) {
        byte[] b = new byte[s.length() / 2];
        for (int i = 0; i < b.length; i++) b[i] = (byte) Integer.parseInt(s.substring(2 * i, 2 * i + 2), 16);
        return b;
    }

    static String sala() throws Exception {
        byte[] h = MessageDigest.getInstance("SHA-256").digest(("mirra-sala:" + hexMaiusc(segredo)).getBytes("UTF-8"));
        return hexMaiusc(h).toLowerCase().substring(0, 32);
    }

    private static String cifrar(JSONObject o) throws Exception {
        byte[] plano = o.toString().getBytes("UTF-8");
        byte[] nonce = new byte[12];
        rnd.nextBytes(nonce);
        Cipher c = Cipher.getInstance("AES/GCM/NoPadding");
        c.init(Cipher.ENCRYPT_MODE, new SecretKeySpec(hmac(segredo, "mirra-sinal".getBytes("UTF-8")), "AES"), new GCMParameterSpec(128, nonce));
        byte[] ct = c.doFinal(plano);
        byte[] b = new byte[12 + ct.length];
        System.arraycopy(nonce, 0, b, 0, 12);
        System.arraycopy(ct, 0, b, 12, ct.length);
        return android.util.Base64.encodeToString(b, android.util.Base64.NO_WRAP);
    }

    private static JSONObject decifrar(String s) {
        try {
            byte[] b = android.util.Base64.decode(s.trim(), android.util.Base64.DEFAULT);
            Cipher c = Cipher.getInstance("AES/GCM/NoPadding");
            c.init(Cipher.DECRYPT_MODE, new SecretKeySpec(hmac(segredo, "mirra-sinal".getBytes("UTF-8")), "AES"), new GCMParameterSpec(128, b, 0, 12));
            return new JSONObject(new String(c.doFinal(b, 12, b.length - 12), "UTF-8"));
        } catch (Throwable t) { return null; }
    }

    // ---------- oferta do PC -> resposta + túnel ----------
    /** Monta o túnel para a oferta e devolve a resposta cifrada (ou null se a oferta não vale). */
    static String atenderOferta(String blob) {
        if (segredo.length != 32) return null;
        JSONObject o = decifrar(blob);
        if (o == null || !"oferta".equals(o.optString("t"))) { MotorMain.log("internet: oferta inválida"); return null; }
        long id = o.optLong("id"), ts = o.optLong("ts");
        if (Math.abs(System.currentTimeMillis() - ts) > 10 * 60 * 1000L) { MotorMain.log("internet: oferta velha"); return null; }
        long agora = System.currentTimeMillis();
        for (Map.Entry<Long, Long> e : idsVistos.entrySet()) if (agora - e.getValue() > 20 * 60 * 1000L) idsVistos.remove(e.getKey());
        if (idsVistos.put(id, agora) != null) { MotorMain.log("internet: oferta repetida"); return null; }
        try {
            final long t0 = System.currentTimeMillis();
            byte[] nO = hex(o.getString("n"));
            byte[] nR = new byte[16];
            rnd.nextBytes(nR);
            final Tunel t = new Tunel((int) id, false);
            byte[] k = new byte[11 + 32];
            System.arraycopy("mirra-tunel".getBytes("UTF-8"), 0, k, 0, 11);
            System.arraycopy(nO, 0, k, 11, 16);
            System.arraycopy(nR, 0, k, 27, 16);
            t.definirChave(hmac(segredo, k));
            InetSocketAddress sa = t.stun("stun.cloudflare.com", 3478), sb = t.stun("stun.l.google.com", 19302);
            final boolean variavel = sa != null && sb != null && !sa.equals(sb);
            InetSocketAddress publico = sb != null ? sb : sa;
            List<String> cands = t.candidatos(publico);
            final java.util.ArrayList<String> candsPc = new java.util.ArrayList<>();
            JSONArray c = o.optJSONArray("c");
            for (int i = 0; c != null && i < c.length(); i++) candsPc.add(c.getString(i));
            JSONObject r = new JSONObject();
            r.put("t", "resposta");
            r.put("id", id);
            r.put("n", hexMaiusc(nR));
            r.put("c", new JSONArray(cands));
            r.put("ts", System.currentTimeMillis());
            r.put("nat", variavel ? "variavel" : "fixo");
            final boolean querRelay = o.optInt("r") == 1 && temWorker();
            final boolean tv = o.optInt("tv") == 1;
            final String natPc = o.optString("nat");
            MotorMain.log("internet: oferta do PC (" + candsPc + ", NAT " + natPc + (querRelay ? ", relay" : "") + (tv ? ", teste varredura" : "")
                + "), respondendo com " + cands + " (NAT " + (variavel ? "variável" : "fixo") + ")");
            if (querRelay) {
                Thread tr = new Thread(new Runnable() {
                    @Override public void run() {
                        RelayWs rw = RelayWs.abrir("celr", 5000);
                        if (rw != null) { t.usarRelay(rw); MotorMain.log("internet: relay do Worker ligado em " + (System.currentTimeMillis() - t0) + " ms"); }
                    }
                }, "Mirra-RelayAbre");
                tr.setDaemon(true);
                tr.start();
            }
            if (tv) t.soExtras = true; // teste: finge NAT que troca a porta (o socket principal não serve para o PC)
            if (variavel || tv) t.abrirExtras(candsPc, 20000);
            Thread th = new Thread(new Runnable() {
                @Override public void run() {
                    if (!t.furar(candsPc, 22000)) { t.fechar(); return; }
                    MotorMain.log("internet: túnel pronto em " + (System.currentTimeMillis() - t0) + " ms por " + Tunel.texto(t.par) + " (rtt " + Math.round(t.rttMs()) + " ms)");
                    adotar(t);
                }
            }, "Mirra-TunelFuro");
            th.setDaemon(true);
            th.start();
            return cifrar(r);
        } catch (Throwable e) { MotorMain.log("internet: oferta", e); return null; }
    }

    private static void adotar(final Tunel t) {
        final Map<Integer, Socket> fluxos = new ConcurrentHashMap<>();
        t.ouvinte = new Tunel.Ouvinte() {
            @Override public void recebeu(final int fluxo, int op, byte[] d, int off, int n) {
                if (op == Tunel.ABRE) {
                    int porta = n >= 2 ? ((d[off] & 0xff) << 8) | (d[off + 1] & 0xff) : 0;
                    if (porta != 47910 && porta != MotorMain.PORTA_MOTOR) { t.enviar(fluxo, Tunel.FECHA, d, 0, 0); return; }
                    try {
                        final Socket s = new Socket();
                        s.connect(new InetSocketAddress("127.0.0.1", porta), 3000);
                        s.setTcpNoDelay(true);
                        fluxos.put(fluxo, s);
                        Thread th = new Thread(new Runnable() {
                            @Override public void run() {
                                byte[] buf = new byte[Tunel.MAX_DADOS];
                                try {
                                    InputStream in = s.getInputStream();
                                    int k;
                                    while ((k = in.read(buf)) > 0) if (!t.enviar(fluxo, Tunel.BYTES, buf, 0, k)) break;
                                } catch (Throwable ignored) {}
                                if (fluxos.remove(fluxo) != null) t.enviar(fluxo, Tunel.FECHA, buf, 0, 0);
                                try { s.close(); } catch (Throwable ignored) {}
                            }
                        }, "Mirra-TunelFluxo");
                        th.setDaemon(true);
                        th.start();
                    } catch (Throwable e) { t.enviar(fluxo, Tunel.FECHA, d, 0, 0); }
                } else if (op == Tunel.BYTES) {
                    Socket s = fluxos.get(fluxo);
                    if (s == null) return;
                    try { s.getOutputStream().write(d, off, n); }
                    catch (Throwable e) { fluxos.remove(fluxo); t.enviar(fluxo, Tunel.FECHA, d, 0, 0); try { s.close(); } catch (Throwable ignored) {} }
                } else if (op == Tunel.FECHA) {
                    Socket s = fluxos.remove(fluxo);
                    if (s != null) try { s.shutdownOutput(); s.close(); } catch (Throwable ignored) {}
                }
            }
            @Override public void caiu() {
                for (Socket s : fluxos.values()) try { s.close(); } catch (Throwable ignored) {}
                fluxos.clear();
                synchronized (trava) { if (tunel == t) tunel = null; }
            }
        };
        if (t.morto) { t.ouvinte.caiu(); return; }
        Tunel velho;
        synchronized (trava) { velho = tunel; tunel = t; }
        if (velho != null) velho.fechar();
    }

    // ---------- WebSocket no Worker ----------
    private static synchronized void garantirWs() {
        if (lacoWs != null && lacoWs.isAlive()) return;
        if (!temWorker()) return;
        lacoWs = new Thread(new Runnable() { @Override public void run() { lacoWs(); } }, "Mirra-InternetWs");
        lacoWs.setDaemon(true);
        lacoWs.start();
    }

    private static void lacoWs() {
        long espera = 2000;
        String ultimoErro = "";
        while (temWorker()) {
            Socket s = null;
            try {
                String cfg = configWs();
                SSLSocket ss = conectarWs("cel", 15000);
                s = ss;
                final OutputStream out = ss.getOutputStream();
                InputStream in = ss.getInputStream();
                ws = s;
                // pareamento novo chegou enquanto conectava (parear não tinha socket para fechar): religa já com o novo
                if (!cfg.equals(configWs())) { espera = 0; throw new Exception("configuracao mudou ao conectar"); }
                ss.setSoTimeout(75000);
                MotorMain.log("internet: ligado ao worker");
                ultimoErro = "";
                espera = 2000;
                final Socket sAtual = s;
                Thread ping = new Thread(new Runnable() {
                    @Override public void run() {
                        try { while (ws == sAtual) { Thread.sleep(30000); enviarTexto(out, "ping"); } } catch (Throwable ignored) {}
                    }
                }, "Mirra-InternetPing");
                ping.setDaemon(true);
                ping.start();
                while (true) {
                    int b0 = in.read(), b1 = in.read();
                    if (b0 < 0 || b1 < 0) break;
                    int op = b0 & 0x0f;
                    long n = b1 & 0x7f;
                    if (n == 126) n = ((in.read() & 0xff) << 8) | (in.read() & 0xff);
                    else if (n == 127) { n = 0; for (int i = 0; i < 8; i++) n = (n << 8) | (in.read() & 0xff); }
                    if (n > 1 << 20) break;
                    byte[] p = new byte[(int) n];
                    int lidos = 0;
                    while (lidos < n) { int k = in.read(p, lidos, (int) n - lidos); if (k < 0) throw new Exception("fim"); lidos += k; }
                    if (op == 8) break;
                    if (op == 9) { enviarQuadro(out, 0xA, p, 0, p.length); continue; }
                    if (op != 1) continue;
                    final String msg = new String(p, "UTF-8");
                    if (msg.equals("pong")) continue;
                    Thread th = new Thread(new Runnable() {
                        @Override public void run() {
                            String r = atenderOferta(msg);
                            if (r != null) try { enviarTexto(out, r); } catch (Throwable ignored) {}
                        }
                    }, "Mirra-InternetOferta");
                    th.setDaemon(true);
                    th.start();
                }
                MotorMain.log("internet: worker desligou");
            } catch (Throwable t) {
                String e = String.valueOf(t.getMessage());
                if (!e.equals(ultimoErro)) MotorMain.log("internet: worker: " + t);
                ultimoErro = e;
            } finally {
                if (ws == s) ws = null;
                if (s != null) try { s.close(); } catch (Throwable ignored) {}
            }
            try { Thread.sleep(espera); } catch (InterruptedException e) { return; }
            espera = Math.max(2000, Math.min(espera * 2, 60000));
        }
    }

    /** WebSocket TLS em {url}/ws/{sala}/{lado} já aceito (101). */
    static SSLSocket conectarWs(String lado, int ms) throws Exception {
        URI u = new URI(url.trim());
        String host = u.getHost();
        int porta = u.getPort() > 0 ? u.getPort() : 443;
        String base = u.getRawPath() == null ? "" : u.getRawPath().replaceAll("/+$", "");
        Socket bruto = new Socket();
        try {
            bruto.connect(new InetSocketAddress(host, porta), ms);
            SSLSocket ss = (SSLSocket) ((SSLSocketFactory) SSLSocketFactory.getDefault()).createSocket(bruto, host, porta, true);
            ss.setSoTimeout(ms);
            ss.startHandshake();
            if (!HttpsURLConnection.getDefaultHostnameVerifier().verify(host, ss.getSession()))
                throw new Exception("certificado não é de " + host);
            byte[] kb = new byte[16];
            rnd.nextBytes(kb);
            String req = "GET " + base + "/ws/" + sala() + "/" + lado + " HTTP/1.1\r\nHost: " + host + "\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                + "Sec-WebSocket-Key: " + android.util.Base64.encodeToString(kb, android.util.Base64.NO_WRAP) + "\r\nSec-WebSocket-Version: 13\r\n"
                + "Authorization: Bearer " + chave + "\r\nUser-Agent: Mirra\r\n\r\n";
            OutputStream out = ss.getOutputStream();
            out.write(req.getBytes("UTF-8"));
            out.flush();
            String cab = lerCabecalho(ss.getInputStream());
            if (!cab.startsWith("HTTP/1.1 101")) throw new Exception("worker recusou: " + cab.split("\r\n")[0]);
            return ss;
        } catch (Throwable t) {
            try { bruto.close(); } catch (Throwable ignored) {}
            throw t instanceof Exception ? (Exception) t : new Exception(t);
        }
    }

    static String lerCabecalho(InputStream in) throws Exception {
        StringBuilder sb = new StringBuilder();
        int c;
        while ((c = in.read()) >= 0) {
            sb.append((char) c);
            if (sb.length() >= 4 && sb.substring(sb.length() - 4).equals("\r\n\r\n")) break;
            if (sb.length() > 16384) break;
        }
        return sb.toString();
    }

    private static void enviarTexto(OutputStream out, String s) throws Exception { byte[] b = s.getBytes("UTF-8"); enviarQuadro(out, 1, b, 0, b.length); }

    /** Quadro WebSocket do cliente (sempre mascarado), montado direto num byte[]. */
    static void enviarQuadro(OutputStream out, int op, byte[] p, int off, int len) throws Exception {
        int cab = len < 126 ? 2 : len < 65536 ? 4 : 10;
        byte[] b = new byte[cab + 4 + len];
        b[0] = (byte) (0x80 | op);
        if (len < 126) b[1] = (byte) (0x80 | len);
        else if (len < 65536) { b[1] = (byte) (0x80 | 126); b[2] = (byte) (len >> 8); b[3] = (byte) len; }
        else { b[1] = (byte) (0x80 | 127); for (int i = 0; i < 8; i++) b[2 + i] = (byte) ((long) len >> (8 * (7 - i))); }
        byte[] m = new byte[4];
        rnd.nextBytes(m);
        System.arraycopy(m, 0, b, cab, 4);
        for (int i = 0; i < len; i++) b[cab + 4 + i] = (byte) (p[off + i] ^ m[i & 3]);
        synchronized (out) { out.write(b); out.flush(); }
    }

}
