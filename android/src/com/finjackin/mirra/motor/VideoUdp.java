package com.finjackin.mirra.motor;

import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.SocketTimeoutException;
import java.nio.ByteBuffer;

/**
 * Vídeo por UDP com correção de erros (Wi-Fi direto; pelo cabo/adb continua TCP).
 * Com TCP, cada pacote perdido no Wi-Fi parava o vídeo ~250-350 ms (o celular só retransmite após RtoMin 200 ms).
 * Desenho igual ao Moonlight/Sunshine + WebRTC: cada quadro vira pedaços de 1372 bytes, em blocos de até 200,
 * com pedaços de paridade Reed-Solomon (Cauchy, GF(256)) — o PC remonta o quadro com qualquer k de k+m.
 * Se faltar mais que a paridade, o PC pede os pedaços que faltam (NACK, reenviados do cache dos últimos 128 quadros);
 * só em último caso pede quadro-chave.
 *
 * Pacote de vídeo (28 bytes de cabeçalho, big endian): tipo=1, flags (1 chave, 2 config), bloco u16, nBlocos u16,
 * quadro u32, k u16, m u16, idx u16, tamanho do quadro u32, pts u64; depois 1372 bytes do pedaço.
 * Do PC: tipo=2 olá (token u32 [+ hora u64 = pede eco de teste]), tipo=3 NACK (token, quadro u32, bloco u16
 * [0xFFFF = quadro todo], n u16, idx u16...), tipo=4 pedir quadro-chave (token), tipo=7 NACK pelo socket de resgate.
 *
 * Resgate (21/nov, medido): às vezes o Wi-Fi do celular segura ~250 ms os pacotes de UMA fila WMM (os da outra fila,
 * mandados na mesma hora, chegam em ~3 ms). Vídeo vai na fila comum (BE: com a de vídeo 0x88 travava ~3x mais) e um
 * 2º socket na fila de voz (VO, 0xB8) manda, depois de cada quadro, um anúncio (tipo 6: quadro u32, pacotes u16); se o
 * PC vê o anúncio e o quadro não chega, pede pelo tipo 7 e os pedaços voltam pela fila de voz, que não está presa.
 */
final class VideoUdp implements Runnable {
    static final int PEDACO = 1372, CAB = 28, MAXK = 200, CACHE = 128, LINHAS_TAREFA = 5;
    /** % de paridade. Em 4 testes a paridade não salvou nenhum bloco (o Wi-Fi não perde, trava): 10 (/data/local/tmp/mirra-fec muda). */
    static final int FEC = Math.max(0, Math.min(100, MotorMain.lerInteiro("/data/local/tmp/mirra-fec", 10)));

    // GF(256), polinômio 0x11D
    static final byte[][] MUL = new byte[256][256];
    static final int[] INV = new int[256];
    static {
        int[] exp = new int[512], log = new int[256];
        int x = 1;
        for (int i = 0; i < 255; i++) { exp[i] = x; log[x] = i; x <<= 1; if ((x & 0x100) != 0) x ^= 0x11D; }
        for (int i = 255; i < 512; i++) exp[i] = exp[i - 255];
        for (int a = 1; a < 256; a++) {
            INV[a] = exp[255 - log[a]];
            for (int b = 1; b < 256; b++) MUL[a][b] = (byte) exp[log[a] + log[b]];
        }
    }

    /**
     * Paridade em paralelo (22/nov, medido no TikTok): calcular a paridade de um quadro de 600 pacotes na própria thread
     * de envio levava ~60-100 ms ANTES do 1º pacote sair. Agora os dados saem na hora e a paridade de cada bloco é
     * calculada por 4 threads enquanto os dados são enviados; a ordem (bloco, idx) continua a mesma (o PC depende dela).
     */
    static final java.util.concurrent.ExecutorService PARIDADE = java.util.concurrent.Executors.newFixedThreadPool(4,
        new java.util.concurrent.ThreadFactory() {
            @Override public Thread newThread(Runnable r) { Thread t = new Thread(r, "mirra-fec"); t.setDaemon(true); return t; }
        });

    final DatagramSocket sock, sockR;
    final int token;
    final InetAddress pc;
    final String pkg;
    volatile InetSocketAddress destino;      // aprendido pelo olá do PC (passa pelo firewall do Windows)
    volatile boolean querChave;              // o laço do codificador pede PARAMETER_KEY_REQUEST_SYNC_FRAME
    volatile boolean fechado;
    private boolean jaMandouChave;           // começa (e recomeça) sempre por quadro-chave
    private byte[] config;
    private int quadro;
    private final java.util.ArrayDeque<Object[]> fila = new java.util.ArrayDeque<>(); // {dados, tamanho, pts, flags}
    private long bytesFila;
    private final byte[][][] cache = new byte[CACHE][][];
    private final int[] cacheNum = new int[CACHE];
    /** Eco de teste (só se o PC pedir): quadros enviados desde a última resposta (num, hora do envio). */
    private final java.util.ArrayDeque<long[]> enviados = new java.util.ArrayDeque<>();
    int reenviados, nacks, resgatados;

    /** Tudo cifrado (AES-256-GCM, chaves tiradas da ligação TCP que ofereceu este UDP). */
    final com.finjackin.mirra.Seguro.Udp cripto;

    VideoUdp(InetAddress pc, String pkg, com.finjackin.mirra.Seguro.Canal canal) throws Exception {
        this.pc = pc;
        this.pkg = pkg;
        sock = new DatagramSocket();
        try { sock.setSendBufferSize(4 << 20); } catch (Throwable ignored) {}
        try { sock.setTrafficClass(0); } catch (Throwable ignored) {}
        sock.setSoTimeout(500);
        sockR = new DatagramSocket();
        try { sockR.setReceiveBufferSize(16 << 10); } catch (Throwable ignored) {} // só recebe os olás (abrem o firewall do PC)
        try { sockR.setTrafficClass(0xB8); } catch (Throwable ignored) {}
        token = new java.security.SecureRandom().nextInt();
        cripto = new com.finjackin.mirra.Seguro.Udp(canal.chaveUdp("cel", token), canal.chaveUdp("pc", token));
        java.util.Arrays.fill(cacheNum, -1);
    }

    int porta() { return sock.getLocalPort(); }

    private void mandar(DatagramSocket s, byte[] p, int len, java.net.SocketAddress dst) throws Exception {
        byte[] c = cripto.selar(p, 0, len);
        s.send(new DatagramPacket(c, c.length, dst));
    }
    int portaResgate() { return sockR.getLocalPort(); }
    boolean ativo() { return destino != null && !fechado; }

    void fechar() {
        fechado = true;
        synchronized (this) { notifyAll(); }
        try { sock.close(); } catch (Throwable ignored) {}
        try { sockR.close(); } catch (Throwable ignored) {}
    }

    // ---------- Vazão ----------
    /**
     * (22/nov, medido com _ferramentas/temp/mirra-jato) O Wi-Fi celular->PC escoa só ~100-180 Mbps (com pausas de
     * 20-40 ms), mas o começo de uma rolagem rápida gera quadros de 300-600 KB seguidos (~290 Mbps) e o codificador
     * demora ~6 quadros para obedecer a taxa nova: os quadros se empilhavam na fila do kernel/driver e chegavam
     * 200-400 ms atrasados. Esta thread lê a fila do socket (ioctl SIOCOUTQ, em truesize: 2304 por pacote de 1400) e,
     * acima de ALTO, pausa a entrada do codificador (PARAMETER_KEY_SUSPEND: os quadros da tela virtual são descartados
     * ANTES de codificar, sem buraco no H.264); abaixo de BAIXO volta. /data/local/tmp/mirra-vazao = "alto,baixo" em KB (0 desliga).
     */
    volatile android.media.MediaCodec codec;
    int pausas;
    long pausadoUs, piorFila;
    private boolean pausado;
    private long inicioPausa;

    private void pausar(boolean sim) {
        android.media.MediaCodec c = codec;
        if (c == null) return;
        try {
            android.os.Bundle b = new android.os.Bundle();
            b.putInt(android.media.MediaCodec.PARAMETER_KEY_SUSPEND, sim ? 1 : 0);
            c.setParameters(b);
            pausado = sim;
            long agora = System.nanoTime() / 1000;
            if (sim) { pausas++; inicioPausa = agora; } else pausadoUs += agora - inicioPausa;
        } catch (Throwable t) { MotorMain.log("udp " + pkg + ": pausa do codificador falhou: " + t); codec = null; }
    }

    void lacoVazao() {
        long alto = 150_000, baixo = 40_000;
        try {
            String[] cfg = MotorMain.lerTexto("/data/local/tmp/mirra-vazao", "150,40").trim().split(",");
            alto = Long.parseLong(cfg[0].trim()) * 1000; baixo = Long.parseLong(cfg[1].trim()) * 1000;
        } catch (Throwable ignored) {}
        if (alto <= 0) return;
        android.os.ParcelFileDescriptor pfd;
        java.lang.reflect.Method ioctl;
        try {
            pfd = android.os.ParcelFileDescriptor.fromDatagramSocket(sock);
            ioctl = android.system.Os.class.getMethod("ioctlInt", java.io.FileDescriptor.class, int.class);
        } catch (Throwable t) { MotorMain.log("udp " + pkg + ": sem SIOCOUTQ: " + t); return; }
        try {
            while (!fechado) {
                long f;
                synchronized (this) { f = bytesFila; }
                f += ((Integer) ioctl.invoke(null, pfd.getFileDescriptor(), 0x5411)).longValue() * 1400 / 2304;
                piorFila = Math.max(piorFila, f);
                if (!pausado && f > alto) pausar(true);
                else if (pausado && f < baixo) pausar(false);
                Thread.sleep(1);
            }
        } catch (InterruptedException ignored) {
        } catch (Throwable t) { if (!fechado) MotorMain.log("udp " + pkg + ": SIOCOUTQ falhou: " + t); }
        if (pausado) pausar(false);
        try { pfd.close(); } catch (Throwable ignored) {}
    }

    // ---------- Fila de envio ----------
    synchronized void guardarConfig(byte[] d, int n) { config = java.util.Arrays.copyOf(d, n); }

    /** Há quanto tempo (µs) o quadro mais antigo da fila espera para sair (pts = hora da captura). 0 = fila vazia. */
    synchronized long atrasoUs() {
        for (Object[] q : fila) { long pts = (Long) q[2]; if (pts > 0) return System.nanoTime() / 1000 - pts; }
        return 0;
    }

    synchronized void descartar() { fila.clear(); bytesFila = 0; jaMandouChave = false; }

    /** Põe um quadro na fila de envio (copia os dados). Antes do 1º quadro-chave, descarta e pede um. */
    synchronized void enviar(byte[] d, int n, long pts, boolean chave) {
        if (!jaMandouChave && !chave) { querChave = true; return; }
        if (chave) {
            jaMandouChave = true;
            if (config != null) { fila.addLast(new Object[]{config, config.length, 0L, 2}); bytesFila += config.length; }
        }
        fila.addLast(new Object[]{java.util.Arrays.copyOf(d, n), n, pts, chave ? 1 : 0});
        bytesFila += n;
        notifyAll();
    }

    /** Thread de envio: FEC + pacotes. */
    void lacoEnvio() {
        try {
            while (true) {
                Object[] q;
                synchronized (this) {
                    while (!fechado && fila.isEmpty()) wait();
                    if (fechado) return;
                    q = fila.pollFirst();
                    bytesFila -= (Integer) q[1];
                }
                mandarQuadro((byte[]) q[0], (Integer) q[1], (Long) q[2], (Integer) q[3]);
            }
        } catch (Throwable t) {
            if (!fechado) MotorMain.log("udp " + pkg + ": envio parou", t);
        }
    }

    /** Paridade i = soma_j C[i][j]·dado_j, C[i][j] = 1/((k+i) xor j) (matriz de Cauchy: quaisquer k servem). */
    static void calcularParidade(byte[][] pk, int k, int i0, int i1) {
        for (int i = i0; i < i1; i++) {
            byte[] par = pk[k + i];
            for (int j = 0; j < k; j++) {
                byte[] linha = MUL[INV[(k + i) ^ j]];
                byte[] dj = pk[j];
                for (int x = CAB; x < CAB + PEDACO; x++) par[x] ^= linha[dj[x] & 0xFF];
            }
        }
    }

    private void mandarQuadro(byte[] d, int n, long pts, int flags) throws Exception {
        int num = quadro++;
        int D = Math.max(1, (n + PEDACO - 1) / PEDACO);
        int nb = (D + MAXK - 1) / MAXK;
        int kBase = (D + nb - 1) / nb;
        int total = 0;
        byte[][][] blocos = new byte[nb][][];
        int[] ks = new int[nb];
        java.util.concurrent.CountDownLatch[] prontos = new java.util.concurrent.CountDownLatch[nb];
        for (int b = 0; b < nb; b++) {
            int ini = b * kBase, k = Math.min(kBase, D - ini);
            int m = Math.min(255 - k, Math.max(2, (k * FEC + 99) / 100));
            final byte[][] pk = new byte[k + m][];
            for (int i = 0; i < k + m; i++) {
                byte[] p = new byte[CAB + PEDACO];
                ByteBuffer.wrap(p).put((byte) 1).put((byte) flags).putShort((short) b).putShort((short) nb).putInt(num)
                    .putShort((short) k).putShort((short) m).putShort((short) i).putInt(n).putLong(pts);
                if (i < k) {
                    int pos = (ini + i) * PEDACO, len = Math.min(PEDACO, n - pos);
                    if (len > 0) System.arraycopy(d, pos, p, CAB, len);
                }
                pk[i] = p;
            }
            final int fk = k;
            int tarefas = (m + LINHAS_TAREFA - 1) / LINHAS_TAREFA;
            final java.util.concurrent.CountDownLatch pronto = new java.util.concurrent.CountDownLatch(tarefas);
            for (int a = 0; a < tarefas; a++) {
                final int i0 = a * LINHAS_TAREFA, i1 = Math.min(m, i0 + LINHAS_TAREFA);
                PARIDADE.execute(new Runnable() {
                    @Override public void run() { try { calcularParidade(pk, fk, i0, i1); } finally { pronto.countDown(); } }
                });
            }
            prontos[b] = pronto;
            ks[b] = k;
            blocos[b] = pk;
            total += k + m;
        }
        byte[][] todos = new byte[total][];
        int t = 0;
        for (byte[][] pk : blocos) for (byte[] p : pk) todos[t++] = p;
        synchronized (cache) { cache[num % CACHE] = todos; cacheNum[num % CACHE] = num; }
        InetSocketAddress dst = destino;
        long t0 = System.nanoTime() / 1000;
        for (int b = 0; b < nb; b++) {
            byte[][] pk = blocos[b];
            for (int i = 0; i < ks[b]; i++) mandar(sock, pk[i], pk[i].length, dst);
            prontos[b].await();
            for (int i = ks[b]; i < pk.length; i++) mandar(sock, pk[i], pk[i].length, dst);
        }
        byte[] an = ByteBuffer.allocate(7).put((byte) 6).putInt(num).putShort((short) total).array();
        try { mandar(sockR, an, an.length, dst); } catch (Throwable ignored) {}
        synchronized (enviados) { if (enviados.size() < 64) enviados.addLast(new long[]{num, t0}); }
    }

    // ---------- Recepção ----------
    /** Eco de teste: tipo 5, token, hora do PC (u64), hora do celular (u64), n, n × (quadro u32, envio u64). */
    private void responderEco(byte[] buf, DatagramPacket dp) throws Exception {
        long[][] lista;
        synchronized (enviados) { lista = enviados.toArray(new long[0][]); enviados.clear(); }
        ByteBuffer r = ByteBuffer.allocate(22 + 12 * lista.length);
        r.put((byte) 5).put(buf, 1, 12).putLong(System.nanoTime() / 1000).put((byte) lista.length);
        for (long[] q : lista) r.putInt((int) q[0]).putLong(q[1]);
        mandar(sock, r.array(), r.capacity(), dp.getSocketAddress());
    }

    /** NACK: reenvia do cache os pedaços pedidos (tipo 7 = pela fila de resgate). */
    private void reenviar(ByteBuffer in, int len, boolean resgate) throws Exception {
        nacks++;
        DatagramSocket via = resgate ? sockR : sock;
        int num = in.getInt(5), bloco = in.getShort(9) & 0xFFFF, n = in.getShort(11) & 0xFFFF;
        byte[][] pk;
        synchronized (cache) { pk = cacheNum[num % CACHE] == num ? cache[num % CACHE] : null; }
        InetSocketAddress dst = destino;
        if (pk == null || dst == null) return;
        for (byte[] p : pk) {
            ByteBuffer c = ByteBuffer.wrap(p);
            if (bloco != 0xFFFF && (c.getShort(2) & 0xFFFF) != bloco) continue;
            int k = c.getShort(10) & 0xFFFF, i = c.getShort(14) & 0xFFFF;
            boolean pedido = false;
            if (bloco == 0xFFFF || n == 0) pedido = i < k; // tudo que é dado
            else for (int a = 0; a < n && 14 + 2 * a < len; a++) if ((in.getShort(13 + 2 * a) & 0xFFFF) == i) { pedido = true; break; }
            if (pedido) { mandar(via, p, p.length, dst); reenviados++; if (resgate) resgatados++; }
        }
    }

    /** Thread de recepção: olá, NACK e pedido de quadro-chave do PC. */
    @Override public void run() {
        byte[] cru = new byte[1600], buf = new byte[1600];
        ByteBuffer in = ByteBuffer.wrap(buf);
        DatagramPacket dp = new DatagramPacket(cru, cru.length);
        while (!fechado) {
            try {
                dp.setLength(cru.length);
                sock.receive(dp);
                if (!dp.getAddress().equals(pc)) continue;
                int len = cripto.abrir(cru, dp.getLength(), buf); // de fora do par (ou adulterado): -1
                if (len < 5 || in.getInt(1) != token) continue;
                int tipo = buf[0];
                if (tipo == 2) {
                    if (destino == null) {
                        destino = new InetSocketAddress(dp.getAddress(), dp.getPort());
                        querChave = true;
                        MotorMain.log("udp " + pkg + ": PC respondeu em " + destino + ", video passa para UDP");
                    }
                    if (len >= 13) responderEco(buf, dp);
                } else if (tipo == 4) querChave = true;
                else if ((tipo == 3 || tipo == 7) && len >= 13) reenviar(in, len, tipo == 7);
            } catch (SocketTimeoutException ignored) {
            } catch (Throwable t) {
                if (!fechado) MotorMain.log("udp " + pkg + ": recepcao", t);
                if (sock.isClosed()) return;
            }
        }
    }
}
