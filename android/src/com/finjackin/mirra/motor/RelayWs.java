package com.finjackin.mirra.motor;

import java.io.InputStream;
import java.io.OutputStream;
import java.net.Socket;

/** Relay grátis pelo Worker da Cloudflare (par do RelayWs.cs): WebSocket em /ws/{sala}/celr; o Durable Object repassa
 *  as mensagens binárias para o /pcr do PC. Os pacotes do túnel (já cifrados) vão em lotes [tamanho u16][pacote]... a
 *  cada 15 ms ou 48 KB (poucas mensagens = cabe no plano grátis). "ping" a cada 30 s. A cota do dia é contada só no PC. */
final class RelayWs {
    interface Ouvinte { void recebeu(byte[] b, int off, int n); }

    static final int LOTE = 48 * 1024, MAX = 64 * 1024;
    private final Socket s;
    private final OutputStream out;
    private final InputStream in;
    private final Object trava = new Object();
    private byte[] lote = new byte[MAX], livre = new byte[MAX];
    private int nLote;
    private volatile boolean fechado;
    volatile Ouvinte ouvinte;

    private RelayWs(Socket s) throws Exception {
        this.s = s;
        out = s.getOutputStream();
        in = s.getInputStream();
    }

    static RelayWs abrir(String lado, int ms) {
        try {
            final RelayWs r = new RelayWs(Internet.conectarWs(lado, ms));
            r.s.setSoTimeout(75000);
            Thread tx = new Thread(new Runnable() { @Override public void run() { r.lacoEnvio(); } }, "Mirra-RelayTx");
            tx.setDaemon(true);
            tx.start();
            Thread rx = new Thread(new Runnable() { @Override public void run() { r.lacoRecepcao(); } }, "Mirra-RelayRx");
            rx.setDaemon(true);
            rx.start();
            return r;
        } catch (Throwable t) { MotorMain.log("relay: " + t); return null; }
    }

    boolean ligado() { return !fechado; }

    /** Põe um pacote no lote (descarta se estiver cheio: a entrega confiável do túnel reenvia). */
    void enviar(byte[] p) {
        if (fechado || p.length > 4096) return;
        synchronized (trava) {
            if (nLote + 2 + p.length > MAX) return;
            lote[nLote] = (byte) (p.length >> 8);
            lote[nLote + 1] = (byte) p.length;
            System.arraycopy(p, 0, lote, nLote + 2, p.length);
            nLote += 2 + p.length;
            if (nLote >= LOTE) trava.notifyAll();
        }
    }

    private void lacoEnvio() {
        long tPing = System.currentTimeMillis();
        try {
            while (!fechado) {
                byte[] b; int n;
                synchronized (trava) {
                    if (nLote < LOTE) trava.wait(15);
                    b = lote; n = nLote; lote = livre; livre = b; nLote = 0;
                }
                if (n > 0) Internet.enviarQuadro(out, 2, b, 0, n);
                if (System.currentTimeMillis() - tPing > 30000) {
                    tPing = System.currentTimeMillis();
                    byte[] ping = "ping".getBytes("UTF-8");
                    Internet.enviarQuadro(out, 1, ping, 0, ping.length);
                }
            }
        } catch (Throwable t) { if (!fechado) MotorMain.log("relay: envio: " + t); }
        fechar();
    }

    private void lerTudo(byte[] p, int off, int n) throws Exception {
        while (n > 0) {
            int k = in.read(p, off, n);
            if (k < 0) throw new Exception("fim");
            off += k; n -= k;
        }
    }

    private void lacoRecepcao() {
        byte[] buf = new byte[1 << 20];
        byte[] cab = new byte[8];
        int nMsg = 0, opMsg = 0;
        try {
            while (!fechado) {
                lerTudo(cab, 0, 2);
                boolean fim = (cab[0] & 0x80) != 0;
                int op = cab[0] & 0x0f;
                long n = cab[1] & 0x7f;
                if (n == 126) { lerTudo(cab, 0, 2); n = ((cab[0] & 0xff) << 8) | (cab[1] & 0xff); }
                else if (n == 127) { lerTudo(cab, 0, 8); n = 0; for (int i = 0; i < 8; i++) n = (n << 8) | (cab[i] & 0xff); }
                if (op >= 8) { // controle
                    if (n > 125) throw new Exception("controle grande");
                    byte[] c = new byte[(int) n];
                    lerTudo(c, 0, c.length);
                    if (op == 8) throw new Exception("worker fechou");
                    if (op == 9) Internet.enviarQuadro(out, 0xA, c, 0, c.length);
                    continue;
                }
                if (op != 0) { opMsg = op; nMsg = 0; }
                if (nMsg + n > buf.length) throw new Exception("mensagem grande demais");
                lerTudo(buf, nMsg, (int) n);
                nMsg += (int) n;
                if (!fim) continue;
                if (opMsg == 2) {
                    Ouvinte o = ouvinte;
                    for (int p = 0; p + 2 <= nMsg; ) {
                        int t = ((buf[p] & 0xff) << 8) | (buf[p + 1] & 0xff);
                        if (p + 2 + t > nMsg) break;
                        if (o != null) try { o.recebeu(buf, p + 2, t); } catch (Throwable ignored) {}
                        p += 2 + t;
                    }
                }
                nMsg = 0;
            }
        } catch (Throwable t) { if (!fechado) MotorMain.log("relay: " + t.getMessage()); }
        fechar();
    }

    void fechar() {
        if (fechado) return;
        fechado = true;
        synchronized (trava) { trava.notifyAll(); }
        try { s.close(); } catch (Throwable ignored) {}
    }
}
