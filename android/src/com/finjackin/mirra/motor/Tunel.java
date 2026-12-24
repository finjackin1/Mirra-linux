package com.finjackin.mirra.motor;

import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.Inet4Address;
import java.net.Inet6Address;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.NetworkInterface;
import java.nio.ByteBuffer;
import java.util.ArrayList;
import java.util.Enumeration;
import java.util.List;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.atomic.AtomicLong;

import javax.crypto.Cipher;
import javax.crypto.spec.GCMParameterSpec;
import javax.crypto.spec.SecretKeySpec;

/** Túnel UDP criptografado celular↔PC (internet 4G/5G), espelho do Tunel.cs do PC (aqui direção 1). 100% grátis.
 *  Socket principal + até 64 sockets extras (NAT que troca a porta a cada destino: o PC varre as portas até achar um
 *  deles) + relay pelo Worker da Cloudflare quando nada direto funciona (RelayWs; daqui só sai OLA por ele depois de
 *  1,5 s sem caminho direto; o que chega por ele é aceito sempre). O caminho guarda também o socket local que o abriu.
 *  Pacote: [0x9E][id u32][contador u64] + AES-256-GCM(plano) + etiqueta 16; nonce = [direção,0,0,0][contador];
 *  cabeçalho de 13 bytes autenticado. Plano: 1 OLA [hora u64] | 2 OLA_R [hora u64] |
 *  3 DADOS [seq u32][fluxo u16][op u8][bytes] | 4 ACK [próximo u32][n u8][n × (início u32, fim u32)] | 5 FIM.
 *  op: 1 ABRE [porta u16], 2 BYTES, 3 FECHA. Cada fluxo = uma ligação TCP local (127.0.0.1 aqui). */
final class Tunel {
    static final byte MAGICO = (byte) 0x9E;
    static final int JANELA = 4096, MASCARA = JANELA - 1, CAB = 13, TAG = 16;
    static final int MAX_DADOS = 1150;
    static final byte OLA = 1, OLA_R = 2, DADOS = 3, ACK = 4, FIM = 5;
    static final byte ABRE = 1, BYTES = 2, FECHA = 3;
    static final double MBPS = 80;
    /** "Endereço" do PC pelo relay do Worker. */
    static final InetSocketAddress RELAY = InetSocketAddress.createUnresolved("relay", 1);

    interface Ouvinte {
        void recebeu(int fluxo, int op, byte[] d, int off, int n);
        void caiu();
    }

    static long agora() { return System.nanoTime() / 1000; } // µs

    final DatagramSocket sock0;
    private volatile DatagramSocket sockPar;
    private final List<DatagramSocket> extras = new CopyOnWriteArrayList<>();
    /** Teste de varredura: pacotes do PC pelo socket principal são ignorados (finge NAT que troca a porta). */
    volatile boolean soExtras;
    final int id;
    final byte dirEnvio, dirRecebe;
    private Cipher cTx, cRx;
    private SecretKeySpec chave;
    private final AtomicLong cont = new AtomicLong();
    volatile InetSocketAddress par;
    private volatile long tDoPar, tUltimoRecebido, tUltimoOla, tOlaRelay, tOlaAlvos;
    private volatile boolean fechado;
    volatile boolean morto;
    volatile String motivo = "";
    volatile Ouvinte ouvinte;
    private final Object prontoT = new Object();
    private volatile List<InetSocketAddress> alvos = new ArrayList<>();
    private volatile RelayWs relay;
    private volatile boolean relayLiberado;
    private final byte[] planoRelay = new byte[4200];

    // envio confiável
    private final Object trava = new Object();
    private final byte[][] segs = new byte[JANELA][];
    private final long[] enviadoEm = new long[JANELA];
    private final int[] vezes = new int[JANELA];
    private int sndUna, sndNxt;
    private double srtt = 150, rttvar = 75; // ms
    private long reenviados;
    // recepção (várias threads: sockets e relay; uma por vez decifra e trata, para entregar em ordem)
    private final Object travaRx = new Object();
    private final Object travaProc = new Object();
    private final byte[] nonceRx = new byte[12];
    private final byte[][] rcv = new byte[JANELA][];
    private int rcvNxt, rcvMaior;
    // ritmo
    private final Object travaRitmo = new Object();
    private long proximoLivre;
    // STUN
    private volatile byte[] stunTx;
    private volatile InetSocketAddress stunRes;

    Tunel(int id, boolean souPc) throws Exception {
        this.id = id;
        dirEnvio = (byte) (souPc ? 0 : 1);
        dirRecebe = (byte) (souPc ? 1 : 0);
        sock0 = novoSocket(0, 4 << 20); // pilha dupla no Android (IPv4 e IPv6 no mesmo socket)
        sockPar = sock0;
        tUltimoRecebido = agora();
        iniciarRx(sock0, "Mirra-TunelRx");
    }

    private static DatagramSocket novoSocket(int porta, int bufRx) throws Exception {
        DatagramSocket s = new DatagramSocket(null);
        try {
            s.setReceiveBufferSize(bufRx);
            s.setSendBufferSize(1 << 20);
            s.bind(new InetSocketAddress(porta));
            return s;
        } catch (Exception e) { s.close(); throw e; }
    }

    private void iniciarRx(final DatagramSocket s, String nome) {
        Thread t = new Thread(new Runnable() { @Override public void run() { lacoRecepcao(s); } }, nome);
        t.setDaemon(true);
        t.start();
    }

    void definirChave(byte[] k) throws Exception {
        chave = new SecretKeySpec(k, "AES");
        cTx = Cipher.getInstance("AES/GCM/NoPadding");
        cRx = Cipher.getInstance("AES/GCM/NoPadding");
    }

    boolean pronto() { return par != null && !morto; }
    int porta() { return sock0.getLocalPort(); }
    double rttMs() { return srtt; }
    boolean peloRelay() { return par == RELAY; }

    static String texto(InetSocketAddress e) {
        if (e == null) return "?";
        if (e.isUnresolved()) return e.getHostString();
        InetAddress a = e.getAddress();
        String h = a.getHostAddress();
        int pct = h.indexOf('%');
        if (pct >= 0) h = h.substring(0, pct);
        return a instanceof Inet6Address ? "[" + h + "]:" + e.getPort() : h + ":" + e.getPort();
    }

    static InetSocketAddress ler(String c) {
        try {
            c = c.trim();
            String h; int p;
            if (c.startsWith("[")) {
                int f = c.indexOf("]:");
                h = c.substring(1, f);
                p = Integer.parseInt(c.substring(f + 2));
            } else {
                int f = c.lastIndexOf(':');
                h = c.substring(0, f);
                p = Integer.parseInt(c.substring(f + 1));
            }
            if (!h.matches("[0-9a-fA-F:.]+")) return null; // só endereço literal (nada de DNS)
            return new InetSocketAddress(InetAddress.getByName(h), p);
        } catch (Throwable t) { return null; }
    }

    /** IPv6 que serve para ligação direta: global de verdade (fora Teredo, 6to4, ULA, link-local e site-local). */
    static boolean v6Util(InetAddress a) {
        if (!(a instanceof Inet6Address) || a.isLinkLocalAddress() || a.isSiteLocalAddress() || a.isLoopbackAddress()) return false;
        byte[] b = a.getAddress();
        if ((b[0] & 0xFE) == 0xFC) return false;                                // ULA
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0) return false; // Teredo
        if (b[0] == 0x20 && b[1] == 0x02) return false;                         // 6to4
        return (b[0] & 0xE0) == 0x20;                                           // 2000::/3
    }

    /** IPv4 das redes ligadas e IPv6 globais do socket principal + o público visto pelo STUN. */
    List<String> candidatos(InetSocketAddress publico) {
        List<String> l = new ArrayList<>();
        int porta = porta();
        try {
            Enumeration<NetworkInterface> nis = NetworkInterface.getNetworkInterfaces();
            while (nis != null && nis.hasMoreElements()) {
                NetworkInterface ni = nis.nextElement();
                if (!ni.isUp() || ni.isLoopback()) continue;
                Enumeration<InetAddress> as = ni.getInetAddresses();
                while (as.hasMoreElements()) {
                    InetAddress a = as.nextElement();
                    if (a instanceof Inet4Address && !a.isLinkLocalAddress() && !a.isLoopbackAddress())
                        l.add(texto(new InetSocketAddress(a, porta)));
                    else if (v6Util(a))
                        l.add(texto(new InetSocketAddress(InetAddress.getByAddress(a.getAddress()), porta)));
                }
            }
        } catch (Throwable t) { MotorMain.log("tunel candidatos: " + t); }
        if (publico != null) {
            String p = texto(publico);
            l.remove(p);
            l.add(0, p);
        }
        return l.size() > 16 ? new ArrayList<>(l.subList(0, 16)) : l;
    }

    /** Endereço público IPv4 do socket principal visto por um servidor STUN. */
    InetSocketAddress stun(String host, int portaStun) {
        try {
            InetAddress ip = null;
            for (InetAddress a : InetAddress.getAllByName(host)) if (a instanceof Inet4Address) { ip = a; break; }
            if (ip == null) return null;
            byte[] tx = new byte[20];
            tx[1] = 1; // Binding Request
            ByteBuffer.wrap(tx).putInt(4, 0x2112A442);
            byte[] r = new byte[12];
            new java.security.SecureRandom().nextBytes(r);
            System.arraycopy(r, 0, tx, 8, 12);
            stunRes = null;
            stunTx = tx;
            for (int i = 0; i < 4; i++) {
                try { sock0.send(new DatagramPacket(tx, tx.length, ip, portaStun)); } catch (Throwable ignored) {}
                long fim = System.currentTimeMillis() + 400;
                synchronized (prontoT) {
                    while (stunRes == null && System.currentTimeMillis() < fim) prontoT.wait(Math.max(1, fim - System.currentTimeMillis()));
                }
                if (stunRes != null) return stunRes;
            }
        } catch (Throwable t) { MotorMain.log("tunel stun " + host + ": " + t); }
        return null;
    }

    private void respostaStun(byte[] b, int n) {
        byte[] tx = stunTx;
        if (tx == null || n < 20 || b[0] != 1 || b[1] != 1) return;
        for (int i = 8; i < 20; i++) if (b[i] != tx[i]) return;
        ByteBuffer bb = ByteBuffer.wrap(b, 0, n);
        int p = 20, fim = Math.min(n, 20 + (bb.getShort(2) & 0xffff));
        while (p + 4 <= fim) {
            int tipo = bb.getShort(p) & 0xffff, tam = bb.getShort(p + 2) & 0xffff;
            if (p + 4 + tam > fim) break;
            if ((tipo == 0x0020 || tipo == 0x8020) && tam >= 8 && b[p + 5] == 1) {
                int porta = (bb.getShort(p + 6) & 0xffff) ^ 0x2112;
                byte[] a = new byte[4];
                for (int i = 0; i < 4; i++) a[i] = (byte) (b[p + 8 + i] ^ b[4 + i]);
                try {
                    stunRes = new InetSocketAddress(InetAddress.getByAddress(a), porta);
                    synchronized (prontoT) { prontoT.notifyAll(); }
                } catch (Throwable ignored) {}
                return;
            }
            p += 4 + ((tam + 3) & ~3);
        }
    }

    /** Relay pelo Worker (pode chegar depois do furo começar). */
    void usarRelay(RelayWs r) {
        if (fechado || morto) { r.fechar(); return; }
        relay = r;
        r.ouvinte = new RelayWs.Ouvinte() {
            @Override public void recebeu(byte[] b, int off, int n) { processar(b, off, n, RELAY, null, planoRelay); }
        };
    }

    /** NAT daqui troca a porta a cada destino (ou teste): 64 sockets extras (porta principal +1..+64 se livre) mandam
     *  OLA para os IPv4 do PC a cada 1 s por até ms; o PC varre as portas até achar um deles. */
    void abrirExtras(List<String> candsPc, final int ms) {
        final List<InetSocketAddress> v4 = new ArrayList<>();
        for (String c : candsPc) { InetSocketAddress e = ler(c); if (e != null && e.getAddress() instanceof Inet4Address) v4.add(e); }
        if (v4.isEmpty()) return;
        int base = porta();
        for (int k = 1; k <= 64; k++) {
            DatagramSocket s = null;
            try { if (base + k <= 65535) s = novoSocket(base + k, 256 << 10); } catch (Throwable ignored) {}
            if (s == null) try { s = novoSocket(0, 256 << 10); } catch (Throwable t) { continue; }
            extras.add(s);
            iniciarRx(s, "Mirra-TunelRxX");
        }
        MotorMain.log("tunel: " + extras.size() + " sockets extras para " + v4);
        Thread t = new Thread(new Runnable() {
            @Override public void run() {
                long fim = System.currentTimeMillis() + ms;
                try {
                    while (!fechado && !morto && System.currentTimeMillis() < fim && (par == null || par == RELAY)) {
                        for (DatagramSocket s : extras) for (InetSocketAddress a : v4) ola(a, s);
                        Thread.sleep(1000);
                    }
                } catch (InterruptedException ignored) {}
                DatagramSocket usado = par == RELAY ? null : sockPar;
                int fechados = 0;
                for (DatagramSocket s : extras) if (s != usado) { extras.remove(s); s.close(); fechados++; }
                MotorMain.log("tunel: extras encerrados (" + fechados + " fechados, caminho " + texto(par) + ")");
            }
        }, "Mirra-TunelExtras");
        t.setDaemon(true);
        t.start();
    }

    /** Furo de NAT: OLA para todos os endereços do outro lado a cada 50 ms até alguém responder; depois de 1,5 s sem
     *  caminho direto também pelo relay (a cada 250 ms). */
    boolean furar(List<String> cands, int ms) {
        List<InetSocketAddress> l = new ArrayList<>();
        for (String c : cands) { InetSocketAddress e = ler(c); if (e != null) l.add(e); }
        alvos = l;
        Thread t = new Thread(new Runnable() { @Override public void run() { lacoTempo(); } }, "Mirra-TunelTempo");
        t.setDaemon(true);
        t.start();
        long inicio = agora(), fim = inicio + ms * 1000L, tRelay = 0;
        try {
            while (par == null && !morto && agora() < fim) {
                if (!relayLiberado && agora() - inicio > 1500000) relayLiberado = true;
                RelayWs r = relay;
                if (relayLiberado && r != null && r.ligado() && agora() - tRelay > 250000) { tRelay = agora(); ola(RELAY, null); }
                if (!soExtras) for (InetSocketAddress a : l) ola(a, null);
                synchronized (prontoT) { if (par == null) prontoT.wait(50); }
            }
        } catch (InterruptedException ignored) {}
        if (!pronto()) { matar("furo de NAT sem resposta"); return false; }
        relayLiberado = true; // daqui em diante o relay é reserva (só assume com o direto calado)
        return true;
    }

    private void ola(InetSocketAddress para, DatagramSocket via) {
        byte[] p = new byte[9];
        p[0] = OLA;
        ByteBuffer.wrap(p).putLong(1, agora());
        enviarPlano(p, p.length, para, via);
    }

    /** para null = caminho atual (pelo socket dele); via null com para explícito = socket principal. */
    private void enviarPlano(byte[] plano, int n, InetSocketAddress para, DatagramSocket via) {
        InetSocketAddress dest = para != null ? para : par;
        if (dest == null || chave == null || fechado) return;
        byte[] p = new byte[CAB + n + TAG];
        long c = cont.incrementAndGet();
        ByteBuffer bb = ByteBuffer.wrap(p);
        bb.put(MAGICO).putInt(id).putLong(c);
        byte[] nonce = new byte[12];
        nonce[0] = dirEnvio;
        ByteBuffer.wrap(nonce).putLong(4, c);
        try {
            synchronized (cTx) {
                cTx.init(Cipher.ENCRYPT_MODE, chave, new GCMParameterSpec(128, nonce));
                cTx.updateAAD(p, 0, CAB);
                cTx.doFinal(plano, 0, n, p, CAB);
            }
            if (dest == RELAY) { RelayWs r = relay; if (r != null) r.enviar(p); return; }
            DatagramSocket s = via != null ? via : para == null ? sockPar : sock0;
            s.send(new DatagramPacket(p, p.length, dest));
        } catch (Throwable ignored) {}
    }

    private void lacoRecepcao(DatagramSocket s) {
        byte[] buf = new byte[2048];
        byte[] plano = new byte[2048];
        DatagramPacket dp = new DatagramPacket(buf, buf.length);
        while (!fechado && !s.isClosed()) {
            try {
                dp.setLength(buf.length);
                s.receive(dp);
            } catch (Throwable t) { if (fechado || s.isClosed()) return; continue; }
            int n = dp.getLength();
            if (n >= 20 && (buf[0] & 0xff) < 2 && ByteBuffer.wrap(buf, 0, n).getInt(4) == 0x2112A442) { respostaStun(buf, n); continue; }
            if (soExtras && s == sock0) continue;
            processar(buf, 0, n, new InetSocketAddress(dp.getAddress(), dp.getPort()), s, plano);
        }
    }

    private void processar(byte[] b, int off, int n, InetSocketAddress ep, DatagramSocket via, byte[] plano) {
        if (chave == null || n < CAB + TAG + 1 || b[off] != MAGICO || ByteBuffer.wrap(b).getInt(off + 1) != id) return;
        if (n - CAB > plano.length) return;
        synchronized (travaProc) {
            int m;
            try {
                java.util.Arrays.fill(nonceRx, (byte) 0);
                nonceRx[0] = dirRecebe;
                System.arraycopy(b, off + 5, nonceRx, 4, 8);
                cRx.init(Cipher.DECRYPT_MODE, chave, new GCMParameterSpec(128, nonceRx));
                cRx.updateAAD(b, off, CAB);
                m = cRx.doFinal(b, off + CAB, n - CAB, plano, 0);
            } catch (Throwable t) { return; }
            tUltimoRecebido = agora();
            try { tratar(plano, m, ep, via); } catch (Throwable t) { MotorMain.log("tunel", t); }
        }
    }

    private void tratar(byte[] pl, int n, InetSocketAddress ep, DatagramSocket via) {
        switch (pl[0]) {
            case OLA:
                if (n < 9) return;
                byte[] r = new byte[9];
                r[0] = OLA_R;
                System.arraycopy(pl, 1, r, 1, 8);
                enviarPlano(r, 9, ep, via);
                adotar(ep, via);
                break;
            case OLA_R:
                if (n < 9) return;
                amostraRtt((agora() - ByteBuffer.wrap(pl).getLong(1)) / 1000.0);
                adotar(ep, via);
                break;
            case DADOS:
                if (n < 8) return;
                adotar(ep, via);
                receberDados(pl, n);
                break;
            case ACK:
                if (n < 6) return;
                adotar(ep, via);
                receberAck(pl, n);
                break;
            case FIM:
                matar("o outro lado fechou");
                break;
        }
    }

    /** Primeiro endereço que respondeu vira o caminho (com o socket local que recebeu). Direto aparecendo com o relay em
     *  uso troca na hora; relay só substitui o direto calado há 1,5 s; direto por outro direto só depois de 2 s calado. */
    private synchronized void adotar(InetSocketAddress ep, DatagramSocket via) {
        long a = agora();
        InetSocketAddress p = par;
        boolean viaRelay = ep == RELAY;
        if (p == null || p.equals(ep)) {
            if (p == null) {
                if (via != null) sockPar = via;
                par = ep;
                MotorMain.log("tunel: caminho " + texto(ep) + (via != null && via != sock0 ? " (socket extra " + via.getLocalPort() + ")" : ""));
                synchronized (prontoT) { prontoT.notifyAll(); }
            }
            tDoPar = a;
            return;
        }
        long calado = a - tDoPar;
        if ((p == RELAY && !viaRelay) || (viaRelay && calado > 1500000) || (!viaRelay && calado > 2000000)) {
            if (via != null) sockPar = via;
            par = ep;
            tDoPar = a;
            MotorMain.log("tunel: caminho mudou para " + texto(ep));
        }
    }

    private void amostraRtt(double ms) {
        if (ms <= 0 || ms > 5000) return;
        synchronized (trava) {
            rttvar = 0.75 * rttvar + 0.25 * Math.abs(srtt - ms);
            srtt = 0.875 * srtt + 0.125 * ms;
        }
    }

    /** Manda uma mensagem de um fluxo (espera se a janela de 4096 pacotes sem confirmação encher). */
    boolean enviar(int fluxo, byte op, byte[] d, int off, int n) {
        byte[] pl = new byte[8 + n];
        pl[0] = DADOS;
        ByteBuffer bb = ByteBuffer.wrap(pl);
        bb.putShort(5, (short) fluxo);
        pl[7] = op;
        if (n > 0) System.arraycopy(d, off, pl, 8, n);
        synchronized (trava) {
            try { while (sndNxt - sndUna >= JANELA - 1 && !morto) trava.wait(100); } catch (InterruptedException e) { return false; }
            if (morto) return false;
            int seq = sndNxt++;
            bb.putInt(1, seq);
            int i = seq & MASCARA;
            segs[i] = pl;
            enviadoEm[i] = agora();
            vezes[i] = 1;
        }
        ritmo(pl.length);
        enviarPlano(pl, pl.length, null, null);
        return true;
    }

    private void ritmo(int bytes) {
        long a = agora(), livre;
        synchronized (travaRitmo) { proximoLivre = Math.max(proximoLivre, a) + (long) (bytes * 8 / MBPS); livre = proximoLivre; }
        long espera = livre - a - 3000;
        if (espera > 0) try { Thread.sleep(espera / 1000 + 1); } catch (InterruptedException ignored) {}
    }

    private void receberDados(byte[] pl, int n) {
        int seq = ByteBuffer.wrap(pl).getInt(1);
        List<byte[]> entregar = null;
        byte[] ack;
        synchronized (travaRx) {
            if (seq - rcvNxt >= 0 && seq - rcvNxt < JANELA) {
                int i = seq & MASCARA;
                if (rcv[i] == null) rcv[i] = java.util.Arrays.copyOfRange(pl, 5, n);
                if (seq + 1 - rcvMaior > 0) rcvMaior = seq + 1;
                byte[] d;
                while ((d = rcv[rcvNxt & MASCARA]) != null) {
                    rcv[rcvNxt & MASCARA] = null;
                    if (entregar == null) entregar = new ArrayList<>();
                    entregar.add(d);
                    rcvNxt++;
                }
                if (rcvMaior - rcvNxt < 0) rcvMaior = rcvNxt;
            }
            ack = montarAck();
        }
        enviarPlano(ack, ack.length, null, null);
        Ouvinte o = ouvinte;
        if (entregar != null && o != null)
            for (byte[] d : entregar)
                o.recebeu(((d[0] & 0xff) << 8) | (d[1] & 0xff), d[2], d, 3, d.length - 3);
    }

    private byte[] montarAck() {
        List<int[]> faixas = new ArrayList<>();
        int s = rcvNxt + 1;
        while (rcvMaior - s > 0 && faixas.size() < 16) {
            while (rcvMaior - s > 0 && rcv[s & MASCARA] == null) s++;
            if (rcvMaior - s <= 0) break;
            int ini = s;
            while (rcvMaior - s > 0 && rcv[s & MASCARA] != null) s++;
            faixas.add(new int[] { ini, s });
        }
        byte[] a = new byte[6 + 8 * faixas.size()];
        ByteBuffer bb = ByteBuffer.wrap(a);
        a[0] = ACK;
        bb.putInt(1, rcvNxt);
        a[5] = (byte) faixas.size();
        for (int k = 0; k < faixas.size(); k++) {
            bb.putInt(6 + 8 * k, faixas.get(k)[0]);
            bb.putInt(10 + 8 * k, faixas.get(k)[1]);
        }
        return a;
    }

    private void liberar(int s, long a) {
        int i = s & MASCARA;
        if (segs[i] == null) return;
        if (vezes[i] == 1) {
            double ms = (a - enviadoEm[i]) / 1000.0;
            rttvar = 0.75 * rttvar + 0.25 * Math.abs(srtt - ms);
            srtt = 0.875 * srtt + 0.125 * ms;
        }
        segs[i] = null;
    }

    private void receberAck(byte[] pl, int n) {
        ByteBuffer bb = ByteBuffer.wrap(pl, 0, n);
        int prox = bb.getInt(1);
        int nf = pl[5] & 0xff;
        long a = agora();
        List<byte[]> reenviar = null;
        synchronized (trava) {
            if (prox - sndNxt > 0) return; // ACK de algo nunca enviado
            for (int s = sndUna; prox - s > 0; s++) liberar(s, a);
            int maior = prox;
            for (int k = 0; k < nf && 6 + 8 * k + 8 <= n; k++) {
                int ini = bb.getInt(6 + 8 * k), fim = bb.getInt(10 + 8 * k);
                if (ini - sndUna < 0) ini = sndUna;
                if (fim - sndNxt > 0) fim = sndNxt;
                for (int s = ini; fim - s > 0; s++) liberar(s, a);
                if (fim - maior > 0) maior = fim;
            }
            while (sndUna != sndNxt && segs[sndUna & MASCARA] == null) sndUna++;
            // Buraco: o outro lado já recebeu pacotes depois deste e ele está fora há mais que ~1 RTT = perdido
            long limite = (long) ((srtt * 1.25 + 3) * 1000);
            for (int s = sndUna; maior - s > 0; s++) {
                int i = s & MASCARA;
                byte[] sg = segs[i];
                if (sg != null && a - enviadoEm[i] > limite) {
                    enviadoEm[i] = a;
                    vezes[i]++;
                    if (reenviar == null) reenviar = new ArrayList<>();
                    reenviar.add(sg);
                }
            }
            trava.notifyAll();
        }
        if (reenviar != null) { reenviados += reenviar.size(); for (byte[] r : reenviar) enviarPlano(r, r.length, null, null); }
    }

    /** A cada 3 ms: reenvio por tempo, OLA a cada 1 s no caminho (NAT aberto + RTT), morto após 8 s calado. No relay:
     *  OLA para os endereços diretos a cada 2 s (volta ao direto quando abrir). Direto calado há 1,2 s com relay
     *  ligado: OLA pelo relay a cada 0,5 s (troca para ele se o direto morreu). */
    private void lacoTempo() {
        while (!fechado && !morto) {
            try { Thread.sleep(3); } catch (InterruptedException e) { return; }
            long a = agora();
            InetSocketAddress p = par;
            if (p == null) continue;
            List<byte[]> reenviar = null;
            synchronized (trava) {
                long rto = (long) (Math.max(20, Math.min(1000, srtt + 4 * rttvar)) * 1000);
                for (int s = sndUna; s != sndNxt; s++) {
                    int i = s & MASCARA;
                    byte[] sg = segs[i];
                    if (sg != null && a - enviadoEm[i] > rto << Math.min(vezes[i] - 1, 4)) {
                        enviadoEm[i] = a;
                        vezes[i]++;
                        if (reenviar == null) reenviar = new ArrayList<>();
                        reenviar.add(sg);
                    }
                }
            }
            if (reenviar != null) { reenviados += reenviar.size(); for (byte[] r : reenviar) enviarPlano(r, r.length, null, null); }
            if (a - tUltimoOla > 1000000) { tUltimoOla = a; ola(null, null); }
            if (p == RELAY && !soExtras && a - tOlaAlvos > 2000000) { tOlaAlvos = a; for (InetSocketAddress x : alvos) ola(x, null); }
            RelayWs r = relay;
            if (p != RELAY && relayLiberado && r != null && r.ligado() && a - tDoPar > 1200000 && a - tOlaRelay > 500000) { tOlaRelay = a; ola(RELAY, null); }
            if (a - tUltimoRecebido > 8000000) matar("8 s sem nada do outro lado");
        }
    }

    String resumo() {
        return "rtt " + Math.round(srtt) + " ms, " + reenviados + " pacotes reenviados, " + (sndNxt & 0xffffffffL) + " enviados, "
            + (rcvNxt & 0xffffffffL) + " recebidos" + (peloRelay() ? ", pelo relay" : "");
    }

    private void matar(String m) {
        synchronized (prontoT) { if (morto) return; morto = true; }
        motivo = m;
        synchronized (prontoT) { prontoT.notifyAll(); }
        synchronized (trava) { trava.notifyAll(); }
        MotorMain.log("tunel: caiu (" + m + "; " + resumo() + ")");
        RelayWs r = relay;
        if (r != null) r.fechar();
        Ouvinte o = ouvinte;
        if (o != null) try { o.caiu(); } catch (Throwable ignored) {}
    }

    void fechar() {
        if (fechado) return;
        if (pronto()) {
            byte[] f = { FIM };
            enviarPlano(f, 1, null, null);
            enviarPlano(f, 1, null, null);
            if (par == RELAY) try { Thread.sleep(30); } catch (InterruptedException ignored) {} // FIM pelo relay sai no próximo lote
        }
        matar("fechado aqui");
        fechado = true;
        try { sock0.close(); } catch (Throwable ignored) {}
        for (DatagramSocket s : extras) try { s.close(); } catch (Throwable ignored) {}
        extras.clear();
    }
}
