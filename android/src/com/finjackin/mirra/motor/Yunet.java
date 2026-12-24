package com.finjackin.mirra.motor;

import java.io.DataInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.util.ArrayList;

/**
 * Detector de rostos YuNet (OpenCV Zoo, face_detection_yunet_2023mar, MIT; 75 mil parâmetros), em Java puro, sem
 * biblioteca nativa. Pega rosto de frente e de lado (o android.media.FaceDetector só pegava de frente).
 * Rede: ShuffleNet-like (conv 1x1 + depthwise 3x3 + ReLU), FPN e cabeças em passos 8/16/32. Pesos em yunet.bin
 * (ferramentas/yunet_pesos.py, ordem dos Conv do ONNX). Entrada BGR 0..255 sem normalizar, preenchida com zero até
 * múltiplo de 32 (direita/baixo); saída decodificada como no FaceDetectorYN do OpenCV (face_detect.cpp, postProcess).
 * Sem dependência do Android: compila e testa no PC (comparado com o onnxruntime).
 */
final class Yunet {
    private final float[][] w = new float[53][], b = new float[53][];

    Yunet(InputStream in) throws IOException {
        DataInputStream d = new DataInputStream(in);
        for (int i = 0; i < 53; i++) { w[i] = ler(d); b[i] = ler(d); }
    }

    static Yunet doRecurso() throws IOException {
        InputStream in = Yunet.class.getResourceAsStream("yunet.bin");
        if (in == null) throw new IOException("yunet.bin não está no jar");
        try { return new Yunet(in); } finally { in.close(); }
    }

    private static float[] ler(DataInputStream d) throws IOException {
        byte[] t = new byte[4];
        d.readFully(t);
        int n = ByteBuffer.wrap(t).order(ByteOrder.LITTLE_ENDIAN).getInt();
        byte[] raw = new byte[n * 4];
        d.readFully(raw);
        float[] f = new float[n];
        ByteBuffer.wrap(raw).order(ByteOrder.LITTLE_ENDIAN).asFloatBuffer().get(f);
        return f;
    }

    /** Saídas brutas (para teste): por passo 8/16/32: cls, obj (já com sigmoide), bbox (4 por célula, HWC). */
    float[][] cls = new float[3][], obj = new float[3][], box = new float[3][], kps = new float[3][];
    int[] colunas = new int[3], linhas = new int[3];
    int padW, padH;

    /** Roda a rede numa imagem BGR planar (3 x h x w, 0..255) já do tamanho padW x padH (múltiplos de 32). */
    void rodar(float[] bgr, int pw, int ph) {
        padW = pw; padH = ph;
        int W = pw / 2, H = ph / 2;
        float[] x = conv3x3s2(bgr, pw, ph, 0);                      // 16 x H x W
        x = dp(x, W, H, 1);                                          // model0.conv2
        x = pool(x, 16, W, H); W /= 2; H /= 2;
        x = dp(x, W, H, 3); x = dp(x, W, H, 5);                      // model1 -> 32
        x = dp(x, W, H, 7); x = dp(x, W, H, 9);                      // model2 -> 64
        x = pool(x, 64, W, H); W /= 2; H /= 2;
        x = dp(x, W, H, 11); float[] f8 = dp(x, W, H, 13);           // passo 8
        int W8 = W, H8 = H;
        x = pool(f8, 64, W, H); W /= 2; H /= 2;
        x = dp(x, W, H, 15); float[] f16 = dp(x, W, H, 17);          // passo 16
        int W16 = W, H16 = H;
        x = pool(f16, 64, W, H); W /= 2; H /= 2;
        x = dp(x, W, H, 19); float[] f32 = dp(x, W, H, 21);          // passo 32
        int W32 = W, H32 = H;
        float[] p32 = dp(f32, W32, H32, 23);
        float[] p16 = dp(somaSobe(f16, p32, W16, H16), W16, H16, 25);
        float[] p8 = dp(somaSobe(f8, p16, W8, H8), W8, H8, 27);
        float[][] p = {p8, p16, p32};
        int[] ws = {W8, W16, W32}, hs = {H8, H16, H32};
        for (int k = 0; k < 3; k++) {
            int n = ws[k] * hs[k];
            colunas[k] = ws[k]; linhas[k] = hs[k];
            cls[k] = sigmoide(cabeca(p[k], ws[k], hs[k], 29 + k * 2));
            box[k] = paraHwc(cabeca(p[k], ws[k], hs[k], 35 + k * 2), 4, n);
            obj[k] = sigmoide(cabeca(p[k], ws[k], hs[k], 41 + k * 2));
            kps[k] = paraHwc(cabeca(p[k], ws[k], hs[k], 47 + k * 2), 10, n); // 5 pontos (x, y) por célula
        }
    }

    /**
     * Acha rostos numa imagem ARGB (w x h). Devolve caixas normalizadas 0..1: {cx, cy, largura, altura, nota}.
     * limiar = nota mínima (OpenCV usa 0.9 no exemplo; mais baixo pega mais rosto de lado e mais engano).
     */
    ArrayList<float[]> achar(int[] argb, int iw, int ih, float limiar) {
        int pw = (iw + 31) / 32 * 32, ph = (ih + 31) / 32 * 32, pl = pw * ph;
        float[] bgr = new float[3 * pl];
        for (int y = 0; y < ih; y++) for (int xx = 0; xx < iw; xx++) {
            int c = argb[y * iw + xx], o = y * pw + xx;
            bgr[o] = c & 255; bgr[pl + o] = (c >> 8) & 255; bgr[2 * pl + o] = (c >> 16) & 255;
        }
        rodar(bgr, pw, ph);
        ArrayList<float[]> cand = new ArrayList<>();
        int[] passos = {8, 16, 32};
        for (int k = 0; k < 3; k++) {
            int s = passos[k], cols = colunas[k];
            float[] cl = cls[k], ob = obj[k], bx = box[k];
            for (int i = 0; i < cl.length; i++) {
                float nota = (float) Math.sqrt(Math.min(1f, Math.max(0f, cl[i])) * Math.min(1f, Math.max(0f, ob[i])));
                if (nota < limiar) continue;
                int r = i / cols, c = i % cols;
                float cx = (c + bx[i * 4]) * s, cy = (r + bx[i * 4 + 1]) * s;
                float bw = (float) Math.exp(bx[i * 4 + 2]) * s, bh = (float) Math.exp(bx[i * 4 + 3]) * s;
                cand.add(new float[]{cx / iw, cy / ih, bw / iw, bh / ih, nota, escala(kps[k], i, c, r, s, cx, cy, bw, bh) / ih});
            }
        }
        // NMS (IoU 0.3, como o exemplo do OpenCV)
        java.util.Collections.sort(cand, new java.util.Comparator<float[]>() {
            @Override public int compare(float[] a, float[] z) { return Float.compare(z[4], a[4]); }
        });
        ArrayList<float[]> fica = new ArrayList<>();
        for (float[] c : cand) {
            boolean ok = true;
            for (float[] f : fica) if (iou(c, f) > 0.3f) { ok = false; break; }
            if (ok) fica.add(c);
        }
        return fica;
    }

    /**
     * Tamanho do rosto que não muda com o ângulo, em pixels, na escala da altura da caixa de um rosto de frente.
     * Pontos do YuNet (ordem do OpenCV): olho direito, olho esquerdo, nariz, canto direito e esquerdo da boca;
     * decodificados como no FaceDetectorYN: (deslocamento + coluna/linha) * passo.
     * Virar o rosto para o lado encurta só a distância entre os olhos; para cima/baixo, só a de olhos à boca:
     * o maior dos dois segue a distância da câmera. Pontos fora da caixa (detecção ruim) = altura da caixa.
     */
    private static float escala(float[] kp, int i, int c, int r, int s, float cx, float cy, float bw, float bh) {
        float[] x = new float[5], y = new float[5];
        for (int n = 0; n < 5; n++) { x[n] = (kp[i * 10 + 2 * n] + c) * s; y[n] = (kp[i * 10 + 2 * n + 1] + r) * s; }
        for (int n = 0; n < 5; n++)
            if (Math.abs(x[n] - cx) > bw * 0.6f || Math.abs(y[n] - cy) > bh * 0.6f) return bh;
        float olhos = (float) Math.hypot(x[0] - x[1], y[0] - y[1]);
        float olhoX = (x[0] + x[1]) / 2, olhoY = (y[0] + y[1]) / 2, bocaX = (x[3] + x[4]) / 2, bocaY = (y[3] + y[4]) / 2;
        float olhoBoca = (float) Math.hypot(bocaX - olhoX, bocaY - olhoY);
        if (olhoBoca < 1e-3f || olhos < 1e-3f) return bh;
        // rosto médio de frente: caixa ≈ 2,6 × olhos (como o FaceDetector abaixo) e olhos→boca ≈ 1,1 × olhos
        return Math.max(olhos * 2.6f, olhoBoca * 2.35f);
    }

    private static float iou(float[] a, float[] z) {
        float x0 = Math.max(a[0] - a[2] / 2, z[0] - z[2] / 2), x1 = Math.min(a[0] + a[2] / 2, z[0] + z[2] / 2);
        float y0 = Math.max(a[1] - a[3] / 2, z[1] - z[3] / 2), y1 = Math.min(a[1] + a[3] / 2, z[1] + z[3] / 2);
        float in = Math.max(0, x1 - x0) * Math.max(0, y1 - y0);
        return in / (a[2] * a[3] + z[2] * z[3] - in + 1e-9f);
    }

    // ---- camadas (CHW) ----

    /** Contas divididas entre 4 núcleos (canais de saída separados: resultado igual ao de um só). */
    private interface Faixa { void fazer(int de, int ate); }
    private static final int NUCLEOS = Math.max(1, Math.min(4, Runtime.getRuntime().availableProcessors() - 2));
    private static final java.util.concurrent.ExecutorService TIME = java.util.concurrent.Executors.newFixedThreadPool(Math.max(1, NUCLEOS - 1),
        new java.util.concurrent.ThreadFactory() {
            @Override public Thread newThread(Runnable r) { Thread t = new Thread(r, "Mirra-Rostos-Conta"); t.setDaemon(true); return t; }
        });

    private static void dividir(int total, long contas, final Faixa f) {
        int k = contas < 60_000 ? 1 : Math.min(NUCLEOS, total); // conta pequena: repartir custa mais que fazer
        if (k <= 1) { f.fazer(0, total); return; }
        java.util.concurrent.Future<?>[] fs = new java.util.concurrent.Future<?>[k - 1];
        for (int i = 1; i < k; i++) {
            final int de = total * i / k, ate = total * (i + 1) / k;
            fs[i - 1] = TIME.submit(new Runnable() { @Override public void run() { f.fazer(de, ate); } });
        }
        f.fazer(0, total / k);
        try { for (java.util.concurrent.Future<?> x : fs) x.get(); }
        catch (Exception e) { throw new IllegalStateException(e); }
    }

    /** Conv 3x3, passo 2, borda 1, 3 -> 16, ReLU. */
    private float[] conv3x3s2(final float[] in, final int iw, final int ih, int k) {
        final int ow = iw / 2, oh = ih / 2, co = b[k].length, ip = iw * ih, op = ow * oh;
        final float[] out = new float[co * op], wk = w[k], bk = b[k];
        dividir(co, 27L * co * op, new Faixa() { @Override public void fazer(int de, int ate) {
            for (int o = de; o < ate; o++) {
                int ob = o * op;
                for (int p = 0; p < op; p++) out[ob + p] = bk[o];
                for (int i = 0; i < 3; i++) for (int dy = 0; dy < 3; dy++) {
                    int wb = ((o * 3 + i) * 3 + dy) * 3;
                    float w0 = wk[wb], w1 = wk[wb + 1], w2 = wk[wb + 2];
                    for (int y = 0; y < oh; y++) {
                        int yy = y * 2 - 1 + dy;
                        if (yy < 0 || yy >= ih) continue;
                        int lin = i * ip + yy * iw, l = ob + y * ow;
                        out[l] += w1 * in[lin] + w2 * in[lin + 1];
                        for (int x = 1, q = lin + 1; x < ow; x++, q += 2) out[l + x] += w0 * in[q] + w1 * in[q + 1] + w2 * in[q + 2];
                    }
                }
                for (int p = ob; p < ob + op; p++) if (out[p] < 0) out[p] = 0;
            }
        } });
        return out;
    }

    /** Conv 1x1 (pesos k) seguida de depthwise 3x3 (pesos k+1) e ReLU. */
    private float[] dp(float[] in, int ww, int hh, int k) {
        return dw(c1x1(in, ww * hh, k), ww, hh, k + 1, true);
    }

    /** Cabeça: 1x1 (k) + 3x3 por canal (k+1), sem ReLU. */
    private float[] cabeca(float[] in, int ww, int hh, int k) {
        return dw(c1x1(in, ww * hh, k), ww, hh, k + 1, false);
    }

    private float[] c1x1(final float[] in, final int n, int k) {
        final float[] wk = w[k], bk = b[k];
        final int co = bk.length, ci = wk.length / co;
        final float[] out = new float[co * n];
        dividir(co, (long) co * ci * n, new Faixa() { @Override public void fazer(int de, int ate) {
            for (int o = de; o < ate; o++) {
                int ob = o * n;
                float bo = bk[o];
                for (int p = 0; p < n; p++) out[ob + p] = bo;
                int i = 0;
                for (; i + 3 < ci; i += 4) { // 4 entradas por passada: menos idas à memória
                    int q = o * ci + i, i0 = i * n, i1 = i0 + n, i2 = i1 + n, i3 = i2 + n;
                    float w0 = wk[q], w1 = wk[q + 1], w2 = wk[q + 2], w3 = wk[q + 3];
                    for (int p = 0; p < n; p++) out[ob + p] += w0 * in[i0 + p] + w1 * in[i1 + p] + w2 * in[i2 + p] + w3 * in[i3 + p];
                }
                for (; i < ci; i++) {
                    float wv = wk[o * ci + i];
                    int ib = i * n;
                    for (int p = 0; p < n; p++) out[ob + p] += wv * in[ib + p];
                }
            }
        } });
        return out;
    }

    private float[] dw(final float[] in, final int ww, final int hh, int k, final boolean relu) {
        final float[] wk = w[k], bk = b[k];
        final int c = bk.length, n = ww * hh;
        final float[] out = new float[c * n];
        dividir(c, 9L * c * n, new Faixa() { @Override public void fazer(int de, int ate) {
            for (int ch = de; ch < ate; ch++) {
                int base = ch * n;
                for (int p = 0; p < n; p++) out[base + p] = bk[ch];
                for (int dy = -1; dy <= 1; dy++) {
                    int wb = ch * 9 + (dy + 1) * 3;
                    float w0 = wk[wb], w1 = wk[wb + 1], w2 = wk[wb + 2];
                    for (int y = Math.max(0, -dy); y < Math.min(hh, hh - dy); y++) {
                        int l = base + y * ww, q = l + dy * ww, f = ww - 1;
                        out[l] += w1 * in[q] + w2 * in[q + 1];
                        for (int x = 1; x < f; x++) out[l + x] += w0 * in[q + x - 1] + w1 * in[q + x] + w2 * in[q + x + 1];
                        out[l + f] += w0 * in[q + f - 1] + w1 * in[q + f];
                    }
                }
                if (relu) for (int p = base; p < base + n; p++) if (out[p] < 0) out[p] = 0;
            }
        } });
        return out;
    }

    private static float[] pool(float[] in, int c, int ww, int hh) {
        int ow = ww / 2, oh = hh / 2;
        float[] out = new float[c * ow * oh];
        for (int ch = 0; ch < c; ch++) for (int y = 0; y < oh; y++) for (int x = 0; x < ow; x++) {
            int i = ch * ww * hh + y * 2 * ww + x * 2;
            out[(ch * oh + y) * ow + x] = Math.max(Math.max(in[i], in[i + 1]), Math.max(in[i + ww], in[i + ww + 1]));
        }
        return out;
    }

    /** a (64 x hh x ww) + vizinho mais próximo de m (64 x hh/2 x ww/2). */
    private static float[] somaSobe(float[] a, float[] m, int ww, int hh) {
        int mw = ww / 2, mh = hh / 2, n = ww * hh;
        float[] out = new float[a.length];
        for (int ch = 0; ch < 64; ch++) for (int y = 0; y < hh; y++) for (int x = 0; x < ww; x++)
            out[ch * n + y * ww + x] = a[ch * n + y * ww + x] + m[(ch * mh + y / 2) * mw + x / 2];
        return out;
    }

    private static float[] sigmoide(float[] v) {
        for (int i = 0; i < v.length; i++) v[i] = (float) (1 / (1 + Math.exp(-v[i])));
        return v;
    }

    private static float[] paraHwc(float[] v, int c, int n) {
        float[] o = new float[v.length];
        for (int ch = 0; ch < c; ch++) for (int p = 0; p < n; p++) o[p * c + ch] = v[ch * n + p];
        return o;
    }
}
