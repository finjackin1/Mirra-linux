package com.finjackin.mirra;

import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.LinearGradient;
import android.graphics.Matrix;
import android.graphics.RectF;
import android.graphics.Shader;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.PorterDuff;
import android.graphics.PorterDuffXfermode;
import android.graphics.Rect;
import android.graphics.Typeface;
import android.os.BatteryManager;
import android.os.PowerManager;
import android.util.Base64;

import java.io.ByteArrayOutputStream;
import java.util.Locale;

/**
 * Bateria da barra de status do One UI 8 desenhada pelo próprio celular, para o PC mostrar igual.
 * Cópia de SamsungBatteryMeterDrawable.draw() (SystemUI One UI 8, com.android.systemui.battery):
 * cápsula h=16dp (w 24/26/30/36dp), cheio branco, vazio #99FFFFFF, 5..15% faixa #F73328 de 15%,
 * número recortado (DST_OUT) em "sec" (OneUISans) 700 a 0,78*h, ícones vetoriais 9dp recortados,
 * alpha da view 0,93 (tema escuro) / 0,7 (tema claro: preto e #66000000).
 */
public final class BateriaIcone {
    private BateriaIcone() {}

    // vetores 9x9 do SystemUI (stat_sys_battery_charging / _protection / _warning / stat_sys_power_saving_mode)
    static final String RAIO = "M7.1225,3.8069L3.2436,8.3778C2.9203,8.6657 2.6059,8.3854 2.6956,8.148L4.1969,4.8537C4.2246,4.7779 4.1691,4.6984 4.0895,4.6984L2.2195,4.6984C1.8811,4.6984 1.6576,4.3448 1.8041,4.0393L3.3648,0.7626C3.4405,0.6023 3.6034,0.5 3.7802,0.5L5.2815,0.5C5.6287,0.5 5.851,0.8687 5.6893,1.1755L4.7941,2.8688C4.7524,2.9445 4.808,3.038 4.8951,3.038L6.7803,3.038C7.1793,3.038 7.3889,3.5102 7.1225,3.8069Z";
    static final String PROTECAO = "M6.3753,7.5047C7.453,6.6517 8,5.6235 8,4.4473L8,1.9883C8.0013,1.7754 7.8306,1.6101 7.6613,1.5827C6.7117,1.4479 5.6369,0.9273 4.8066,0.5634C4.6127,0.4789 4.3873,0.4789 4.1934,0.5634C3.3632,0.9269 2.2888,1.4479 1.3388,1.5827C1.0633,1.622 0.9973,1.7906 1.0001,1.9883L1.0001,4.4473C1.0001,5.6235 1.547,6.6517 2.6247,7.5047C3.2552,8.003 3.9278,8.3193 4.3152,8.4661C4.434,8.5113 4.5661,8.5113 4.6849,8.4661C5.0723,8.3193 5.7454,8.003 6.3753,7.5047Z";
    static final String AVISO = "M 4.5 0.416 C 4.997 0.416 5.4 0.819 5.4 1.316 L 5.4 4.76 C 5.4 5.257 4.997 5.66 4.5 5.66 C 4.003 5.66 3.6 5.257 3.6 4.76 L 3.6 1.316 C 3.6 0.819 4.003 0.416 4.5 0.416 Z M 4.5 8.584 C 5.158 8.584 5.692 8.05 5.692 7.392 C 5.692 6.734 5.158 6.2 4.5 6.2 C 3.842 6.2 3.308 6.734 3.308 7.392 C 3.308 8.05 3.842 8.584 4.5 8.584 Z";
    static final String ECONOMIA = "M5.1674,1.0288C3.3314,1.0288 1.842,2.5349 1.842,4.3917C1.842,4.8916 1.9675,5.3539 2.1592,5.7713C2.4601,5.6283 2.7201,5.4391 3.0118,5.2028L4.5923,3.8997C4.6461,3.8551 4.688,3.8226 4.7175,3.8026C4.9313,3.661 5.219,3.7131 5.3663,3.9221C5.5213,4.1308 5.4845,4.4217 5.2852,4.5856L3.8034,5.8162C3.1841,6.3307 2.6531,6.7108 1.8642,6.9122C1.5619,7.0166 1.2521,7.0763 0.9426,7.0763C0.6992,7.0763 0.5,7.2777 0.5,7.5238C0.5,7.7698 0.6992,7.9712 0.9426,7.9712C1.7536,7.9712 2.5498,7.6879 3.2871,7.1734C3.8253,7.5459 4.4742,7.7698 5.1747,7.7698C7.0106,7.7698 8.5,6.2634 8.5,4.4066L8.5,1.0437L5.1674,1.0288Z";

    /** Estado como o SystemUI vê (BatteryControllerImpl + SamsungBatteryState). */
    public static final class Estado {
        public int nivel = -1;
        public boolean ligado, carregando, economia, protecao, rapido; // rapido: Samsung charge_type 1 (2 = lento, 0 = nenhum) ou hvc
        public int status, saude = 2, temp;
        public boolean mostraRaio() { return ligado && status != 5 && status != 3 && status != 4; }
        /** SamsungBatteryMeterDrawable.draw: status 4 (não carrega) com saúde 3 quente, 6 falha, 7 fria ou 8 limite de calor = pisca 1 s aceso / 1 s apagado. */
        public boolean pisca() { return status == 4 && (saude == 3 || saude == 6 || saude == 7 || saude == 8); }
        public String chave() { return nivel + "," + (ligado ? 1 : 0) + (carregando ? 1 : 0) + (economia ? 1 : 0) + (protecao ? 1 : 0) + (rapido ? 1 : 0) + "," + status + (pisca() ? ",p" : ""); }
    }

    public static Estado ler(Context ctx) {
        Estado e = new Estado();
        try {
            Intent i = ctx.registerReceiver(null, new IntentFilter(Intent.ACTION_BATTERY_CHANGED));
            if (i != null) {
                int lv = i.getIntExtra(BatteryManager.EXTRA_LEVEL, -1), sc = i.getIntExtra(BatteryManager.EXTRA_SCALE, 100);
                if (lv >= 0 && sc > 0) e.nivel = Math.round(lv * 100f / sc);
                e.status = i.getIntExtra(BatteryManager.EXTRA_STATUS, 1);
                e.saude = i.getIntExtra(BatteryManager.EXTRA_HEALTH, 2);
                e.temp = i.getIntExtra(BatteryManager.EXTRA_TEMPERATURE, 0) / 10;
                e.ligado = i.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0) != 0;
                e.carregando = e.status == BatteryManager.BATTERY_STATUS_CHARGING || e.status == BatteryManager.BATTERY_STATUS_FULL;
                // isBatteryProtectionWorking: extra "protection" != 0 ou misc_event com o bit "protegido pelo máximo"
                e.protecao = i.getIntExtra("protection", 0) != 0 || (i.getIntExtra("misc_event", 0) & 16777216) != 0;
                int ct = i.getIntExtra("charge_type", 0); e.rapido = e.ligado && ((ct != 0 && ct != 2) || i.getBooleanExtra("hvc", false));
            }
        } catch (Throwable x) { erroLer = String.valueOf(x); }
        if (e.nivel < 0) lerDumpsys(e); // motor (shell): o contexto do sistema não devolve o intent fixo da bateria
        try {
            PowerManager pm = (PowerManager) ctx.getSystemService(Context.POWER_SERVICE);
            e.economia = pm != null && pm.isPowerSaveMode();
        } catch (Throwable x) { erroLer += " economia: " + x; }
        return e;
    }

    public static String erroLer = "";

    /** "dumpsys battery": estado atual + a última linha "Sending ACTION_BATTERY_CHANGED" (traz protection e misc da Samsung). */
    static void lerDumpsys(Estado e) {
        try {
            Process p = Runtime.getRuntime().exec(new String[]{"dumpsys", "battery"});
            java.io.BufferedReader br = new java.io.BufferedReader(new java.io.InputStreamReader(p.getInputStream()));
            int lv = -1, sc = 100; String ultimo = null;
            for (String l; (l = br.readLine()) != null; ) {
                String t = l.trim();
                if (t.startsWith("level:")) { if (lv < 0) lv = Integer.parseInt(t.substring(6).trim()); }
                else if (t.startsWith("scale:")) sc = Integer.parseInt(t.substring(6).trim());
                else if (t.startsWith("status:")) e.status = Integer.parseInt(t.substring(7).trim());
                else if (t.startsWith("health:")) e.saude = Integer.parseInt(t.substring(7).trim());
                else if (t.startsWith("temperature:")) e.temp = Integer.parseInt(t.substring(12).trim()) / 10;
                else if (t.matches("(AC|USB|Wireless|Dock) powered: true")) e.ligado = true;
                else if (t.contains("Sending ACTION_BATTERY_CHANGED")) ultimo = t;
            }
            p.waitFor();
            if (lv >= 0 && sc > 0) e.nivel = Math.round(lv * 100f / sc);
            e.carregando = e.status == BatteryManager.BATTERY_STATUS_CHARGING || e.status == BatteryManager.BATTERY_STATUS_FULL;
            if (ultimo != null) {
                java.util.regex.Matcher m = java.util.regex.Pattern.compile("protection:(\\d+)").matcher(ultimo);
                java.util.regex.Matcher mi = java.util.regex.Pattern.compile("misc:0x([0-9a-fA-F]+)").matcher(ultimo);
                int prot = m.find() ? Integer.parseInt(m.group(1)) : 0;
                long misc = mi.find() ? Long.parseLong(mi.group(1), 16) : 0;
                e.protecao = prot != 0 || (misc & 16777216L) != 0;
                java.util.regex.Matcher ctm = java.util.regex.Pattern.compile("charge_type:(\\d+)").matcher(ultimo);
                int ct = ctm.find() ? Integer.parseInt(ctm.group(1)) : 0;
                e.rapido = e.ligado && ((ct != 0 && ct != 2) || ultimo.contains("hvc:true"));
            }
        } catch (Throwable x) { erroLer += " dumpsys: " + x; }
    }

    /** PNG em base64 do estado atual cabendo em maxW x maxH px (maior tamanho que cabe). claro = ícones pretos. */
    public static String png(Context ctx, int maxW, int maxH, boolean claro) { return png(ctx, maxW, maxH, claro, false); }

    /** semIcones = só a cápsula com o número (bandeja do Windows: 24 px de largura, sem o raio o número fica maior). */
    public static String png(Context ctx, int maxW, int maxH, boolean claro, boolean semIcones) {
        Bitmap b = desenhar(ler(ctx), maxW, maxH, claro, semIcones);
        if (b == null) return "";
        ByteArrayOutputStream bo = new ByteArrayOutputStream();
        b.compress(Bitmap.CompressFormat.PNG, 100, bo);
        return Base64.encodeToString(bo.toByteArray(), Base64.NO_WRAP);
    }

    static int px(float dp, float u) { int r = (int) (dp * u + 0.5f); return r == 0 && dp > 0 ? 1 : r; }

    public static Bitmap desenhar(Estado e, int maxW, int maxH, boolean claro) { return desenhar(e, maxW, maxH, claro, false); }

    public static Bitmap desenhar(Estado e, int maxW, int maxH, boolean claro, boolean semIcones) {
        if (e.nivel < 0) return null;
        int nivel = Math.max(0, Math.min(100, e.nivel));
        boolean raio = e.mostraRaio();
        boolean prot = !raio && e.protecao;
        boolean icone = raio || prot || (e.economia && nivel > 4);
        boolean aviso = nivel <= 4 && !icone;
        if (semIcones) { icone = false; raio = false; prot = false; }
        float wdp = nivel == 100 ? (icone ? 36 : 26) : (icone && nivel >= 10 ? 30 : 24);
        float u = Math.min(maxH / 16f, maxW / wdp);
        while (u > 0.1f && (px(16, u) > maxH || px(wdp, u) > maxW)) u -= 0.001f;
        int H = px(16, u), W = px(wdp, u);
        int fg = claro ? 0xFF000000 : 0xFFFFFFFF, fundo = claro ? 0x66000000 : 0x99FFFFFF;
        float raioCanto = H * 0.5f;

        Bitmap bmp = Bitmap.createBitmap(W, H, Bitmap.Config.ARGB_8888);
        Canvas c = new Canvas(bmp);
        Paint rr = new Paint(); rr.setAntiAlias(true); rr.setColor(-1);
        c.drawRoundRect(0, 0, W, H, raioCanto, raioCanto, rr);

        Paint pFundo = new Paint(); pFundo.setAntiAlias(true); pFundo.setColor(fundo);
        pFundo.setXfermode(new PorterDuffXfermode(PorterDuff.Mode.SRC_IN));
        int cheio = (int) (W * (nivel >= 96 ? 1f : nivel <= 4 ? 0f : nivel / 100f));
        boolean faixa = nivel > 4 && nivel < 16;
        if (faixa) c.drawRect(W * 0.15f, 0, W, H, pFundo); else c.drawRect(cheio, 0, W, H, pFundo);

        Paint pNivel = new Paint(); pNivel.setAntiAlias(true); pNivel.setDither(true); pNivel.setStrokeWidth(0);
        pNivel.setStyle(Paint.Style.FILL_AND_STROKE);
        pNivel.setXfermode(new PorterDuffXfermode(PorterDuff.Mode.SRC_IN));
        // pedido 14/12: a Central acompanha as cores da bateria (as mesmas da bandeja aprovada): carregando lento = verde,
        // rápido = azul, 5..15% sem carregar = vermelho (o resto do desenho continua o do One UI)
        boolean carregandoCor = e.ligado && e.carregando;
        int corCarga = e.rapido ? (claro ? 0xFF0063C4 : 0xFF9CC8FF) : (claro ? 0xFF0F7B0F : 0xFFA6E3A1);
        pNivel.setColor(faixa && !e.carregando ? 0xFFF73328 : carregandoCor ? corCarga : fg);
        if (faixa) c.drawRect(0, 0, W * 0.15f, H, pNivel); else c.drawRect(0, 0, cheio, H, pNivel);

        Typeface tf = fonte();
        Paint pTexto = new Paint(); pTexto.setAntiAlias(true); pTexto.setTextAlign(Paint.Align.CENTER);
        pTexto.setXfermode(new PorterDuffXfermode(PorterDuff.Mode.DST_OUT));
        pTexto.setTypeface(tf); pTexto.setTextSize(0.78f * H);
        String txt = String.valueOf(nivel);
        Rect tb = new Rect(); pTexto.setTextLocale(Locale.getDefault()); pTexto.getTextBounds(txt, 0, txt.length(), tb);
        float largTexto = pTexto.measureText(txt);
        float base = (tb.height() / 2f + H / 2f) - tb.bottom - (tb.bottom != 0 ? 0f : 1f);
        int add = px(2, u), gap = px(1, u), icW = px(9, u), icH = px(9, u);
        float ox = (icone || aviso) ? W / 2f + add + gap + tb.left : W / 2f;
        String num = android.icu.text.NumberFormat.getInstance(Locale.getDefault()).format(nivel);
        c.drawText(num, ox, base, pTexto);

        if (icone || aviso) {
            String d = aviso ? AVISO : raio ? RAIO : prot ? PROTECAO : ECONOMIA;
            Bitmap ib = Bitmap.createBitmap(icW, icH, Bitmap.Config.ARGB_8888);
            Canvas ic = new Canvas(ib);
            Path p = caminho(d);
            if (aviso) p.setFillType(Path.FillType.EVEN_ODD);
            Matrix m = new Matrix(); m.setScale(icW / 9f, icH / 9f); p.transform(m);
            Paint pi = new Paint(); pi.setAntiAlias(true); pi.setColor(aviso ? 0xFFF73328 : 0xFF000000);
            ic.drawPath(p, pi);
            int x0 = (W - icW - gap - add - (int) largTexto) / 2, y0 = (H - icH) / 2;
            if (aviso) { Paint pa = new Paint(1); c.drawBitmap(ib, x0, y0, pa); }
            else c.drawBitmap(ib, x0, y0, pTexto);
        }
        // alpha da view (status_bar_battery_dark/light_mode_alpha) já aplicado no PNG
        Bitmap saida = Bitmap.createBitmap(W, H, Bitmap.Config.ARGB_8888);
        Paint pa = new Paint(); pa.setAlpha(Math.round(255 * (claro ? 0.7f : 0.93f)));
        new Canvas(saida).drawBitmap(bmp, 0, 0, pa);
        bmp.recycle();
        return saida;
    }
    /**
     * Bandeja do Windows (quadrado t x t; 16-24 px na prática). 12/12: raio + número juntos no quadrado ficou ilegível (ele
     * reprovou). Agora: só a cápsula, larga e alta (0,75 t), número recortado grande e grosso. Carregando = cheio verde
     * (cor de "carregando" do Windows 11). O raio vem em quadro próprio (soRaio: cápsula verde cheia com o raio recortado),
     * que o PC mostra de tempos em tempos e na animação de ligar o carregador.
     * quadros > 1 = faixa: 0-40% o raio entra crescendo (0 -> 1,15 -> 1); 40-100% o cheio cresce da esquerda até o nível
     * com a curva do selo do One UI (PathInterpolator 0.22,0.25,0,1).
     */
    public static String pngBandeja(Context ctx, int t, boolean claro, int quadros, boolean soRaio) {
        Estado e = ler(ctx);
        if (e.nivel < 0) return "";
        quadros = soRaio ? 1 : Math.max(1, Math.min(48, quadros));
        Bitmap faixa = Bitmap.createBitmap(t * quadros, t, Bitmap.Config.ARGB_8888);
        Canvas cf = new Canvas(faixa);
        for (int i = 0; i < quadros; i++) {
            Bitmap q;
            if (soRaio) q = bandejaRaio(t, claro, 1f, e.rapido);
            else if (quadros == 1) q = bandeja(e, t, claro, 1f);
            else {
                float p = i / (float) (quadros - 1);
                q = p < 0.4f ? bandejaRaio(t, claro, p / 0.4f, e.rapido) : bandeja(e, t, claro, (p - 0.4f) / 0.6f);
            }
            cf.drawBitmap(q, i * t, 0, null);
            q.recycle();
        }
        ByteArrayOutputStream bo = new ByteArrayOutputStream();
        faixa.compress(Bitmap.CompressFormat.PNG, 100, bo);
        faixa.recycle();
        return Base64.encodeToString(bo.toByteArray(), Base64.NO_WRAP);
    }

    /** Curva cúbica (0,0)-(x1,y1)-(x2,y2)-(1,1), igual ao PathInterpolator: acha o t de x por bisseção. */
    static float curva(float x, float x1, float y1, float x2, float y2) {
        if (x <= 0) return 0; if (x >= 1) return 1;
        float a = 0, b = 1, s = x;
        for (int i = 0; i < 30; i++) {
            s = (a + b) / 2;
            float m = 1 - s, bx = 3 * m * m * s * x1 + 3 * m * s * s * x2 + s * s * s;
            if (bx < x) a = s; else b = s;
        }
        float m = 1 - s;
        return 3 * m * m * s * y1 + 3 * m * s * s * y2 + s * s * s;
    }

    // verde do cheio carregando (2ª versão, aprovada nos prints dele); só o número e o raio ficam brancos ao carregar
    static int verde(boolean claro) { return claro ? 0xFF0F7B0F : 0xFF6CCB5F; }
    // carregamento rápido (Samsung: charge_type 1 / hvc): azul do One UI
    static int azul(boolean claro) { return claro ? 0xFF0072DE : 0xFF3E91FF; }


    static Bitmap opacidade(Bitmap bmp, boolean claro) {
        if (!claro) return bmp;
        Bitmap saida = Bitmap.createBitmap(bmp.getWidth(), bmp.getHeight(), Bitmap.Config.ARGB_8888);
        Paint pa = new Paint(); pa.setAlpha(Math.round(255 * 0.85f));
        new Canvas(saida).drawBitmap(bmp, 0, 0, pa);
        bmp.recycle();
        return saida;
    }

    static Bitmap bandeja(Estado e, int t, boolean claro, float p) {
        int nivel = Math.max(0, Math.min(100, e.nivel));
        boolean carregando = e.mostraRaio();
        int W = t, H = Math.max(8, Math.round(t * 0.75f)), y0 = (t - H) / 2;
        // cápsula de 21:19 (cheio branco / pastel carregando, vazio cinza-claro); a pilha da referência (pilha()) foi reprovada 13/12
        int fg = carregando ? (e.rapido ? (claro ? 0xFF0063C4 : 0xFF9CC8FF) : (claro ? 0xFF0F7B0F : 0xFFA6E3A1)) : claro ? 0xFF000000 : 0xFFFFFFFF;
        int fundo = claro ? 0x99000000 : 0x99FFFFFF;

        Bitmap bmp = Bitmap.createBitmap(t, t, Bitmap.Config.ARGB_8888);
        Canvas c = new Canvas(bmp);
        Paint rr = new Paint(); rr.setAntiAlias(true); rr.setColor(-1);
        c.drawRoundRect(0, y0, W, y0 + H, H * 0.5f, H * 0.5f, rr);

        float ease = curva(p, 0.22f, 0.25f, 0f, 1f);
        float nv = nivel * ease;
        boolean faixaVermelha = nivel > 4 && nivel < 16 && !carregando;
        int cheio = Math.round(W * (nv >= 96 ? 1f : nv <= 4 ? 0f : nv / 100f));
        if (faixaVermelha) cheio = Math.round(W * 0.15f * ease);
        Paint pFundo = new Paint(); pFundo.setAntiAlias(true); pFundo.setColor(fundo);
        pFundo.setXfermode(new PorterDuffXfermode(PorterDuff.Mode.SRC_IN));
        c.drawRect(cheio, y0, W, y0 + H, pFundo);
        Paint pNivel = new Paint(); pNivel.setAntiAlias(true);
        pNivel.setXfermode(new PorterDuffXfermode(PorterDuff.Mode.SRC_IN));
        pNivel.setColor(faixaVermelha ? 0xFFF73328 : fg);
        c.drawRect(0, y0, cheio, y0 + H, pNivel);

        // número BRANCO sólido + borda preta grossa, como o raio (13/12: furo e miolo da cor da bateria reprovados)
        // barra escura deixava o número preto (print dele 13/12). Borda +25% (0,625 px em 24). Camada à parte = miolo não fura.
        Path num = numero(nivel, t);
        // números -15%, -25%, +15% = 0,733x, encolhidos em volta do próprio centro (pedidos 13/12)
        final float ESC = 0.85f * 0.75f * 1.15f * 1.1f * 1.05f; // +10%, +5% (0,847x)
        RectF cx = new RectF(); num.computeBounds(cx, true);
        // centro exato da tinta no centro da cápsula (antes ficava meio pixel à esquerda) e 0,5 px (em 24) mais para baixo
        Matrix enc = new Matrix(); enc.setScale(ESC, ESC, cx.centerX(), cx.centerY());
        enc.postTranslate(W / 2f - cx.centerX(), y0 + H / 2f + t / 48f - cx.centerY()); num.transform(enc);
        // borda +25%, +25%, +50%, +50% = 3,515625x a original (1,76 px no ícone de 24)
        float traco = ESC * Math.max(1f, 2f * t / 24f), fina = Math.max(1.32f, 2.63671875f * t / 48f); // -25% (2,64x a original, 1,32 px em 24)
        Paint pt = new Paint(); pt.setAntiAlias(true); pt.setStyle(Paint.Style.STROKE);
        pt.setStrokeCap(Paint.Cap.ROUND); pt.setStrokeJoin(Paint.Join.ROUND);
        pt.setStrokeWidth(traco + 2 * fina); pt.setColor(0xFF000000); c.drawPath(num, pt);
        pt.setStrokeWidth(traco); pt.setColor(0xFFFFFFFF); c.drawPath(num, pt); // miolo branco sólido, como o raio
        bordaBranca(c, W, y0, H, t);
        return opacidade(bmp, claro);
    }

    /**
     * Corpo da pilha da imagem de referência dele (13/12), medido nela em pixels (caixa 500 x 295): contorno escuro
     * translúcido, aro claro, filete escuro, miolo cheio com degradê; polo à direita. cor: 0 branco, 1 azul, 2 verde, 3 vermelho.
     * Devolve a escala (px do ícone por px da referência); o desenho fica centrado na vertical.
     */
    static float pilha(Canvas c, int t, int cor) {
        float k = t / 500f, oy = (t - 295f * k) / 2f;
        c.save(); c.translate(0, oy); c.scale(k, k);
        Paint p = new Paint(); p.setAntiAlias(true);
        // polo
        p.setColor(0xA82A2A2A); c.drawRoundRect(new RectF(420, 80, 500, 215), 26, 26, p);
        p.setShader(new LinearGradient(430, 0, 488, 0, 0xFFD8D9DE, 0xFFF2F2F2, Shader.TileMode.CLAMP));
        c.drawRoundRect(new RectF(420, 92, 488, 203), 16, 16, p); p.setShader(null);
        // contorno, aro, filete e miolo
        p.setColor(0xA82A2A2A); c.drawRoundRect(new RectF(0, 0, 450, 295), 62, 62, p);
        p.setShader(new LinearGradient(0, 12, 0, 283, 0xFFF4F4F5, 0xFFE8E8EA, Shader.TileMode.CLAMP));
        c.drawRoundRect(new RectF(12, 12, 438, 283), 50, 50, p); p.setShader(null);
        int[][] cores = { {0xFF1D1D1D, 0xFFFDFDFD, 0xFFC4C8D2}, {0xFF03142A, 0xFF0AA2FD, 0xFF005DF0},
                          {0xFF112206, 0xFF74F82A, 0xFF4CA80C}, {0xFF2A0606, 0xFFFF6A5E, 0xFFD3261C} };
        int[] cc = cores[cor];
        p.setColor(cc[0]); c.drawRoundRect(new RectF(32, 32, 418, 263), 32, 32, p);
        p.setShader(new LinearGradient(0, 44, 0, 251, cc[1], cc[2], Shader.TileMode.CLAMP));
        c.drawRoundRect(new RectF(44, 44, 406, 251), 21, 21, p);
        c.restore();
        return k;
    }

    // Dígitos da bandeja: linha central do traço (2 px) numa caixa 7x12 ("1": 4x12), unidade = 1 px no ícone de 24.
    // Retas em x 1/6 e y 1/6/11 (bordas do traço caem em pixel inteiro); cantos e curvas em Bézier.
    static final String[] DIG = {
        "M3.5 1 C4.9 1 6 2.1 6 3.5 L6 8.5 C6 9.9 4.9 11 3.5 11 C2.1 11 1 9.9 1 8.5 L1 3.5 C1 2.1 2.1 1 3.5 1 Z",
        "M0.8 3.2 C1.9 2.7 2.6 2 3 1 L3 11",
        "M1 3.6 C1 2.1 2.1 1 3.5 1 C4.9 1 6 2.1 6 3.5 C6 5 5 6 3.8 6.9 C2.4 7.9 1 9.2 1 11 L6 11",
        "M1.1 3 C1.5 1.8 2.4 1 3.5 1 C4.9 1 5.9 2 5.9 3.4 C5.9 4.9 4.8 6 3.4 6 L2.8 6 M3.4 6 C4.9 6 6 7.1 6 8.5 C6 9.9 4.9 11 3.5 11 C2.3 11 1.4 10.3 1 9.1",
        "M5 11 L5 1 C3.7 3.3 2.3 5.6 1 7.6 L1 8 L6 8",
        "M6 1 L1 1 L1 5.6 C1.7 5.2 2.6 5 3.5 5 C5 5 6 6.2 6 7.9 C6 9.7 4.9 11 3.5 11 C2.3 11 1.5 10.4 1 9.3",
        "M5.6 1.6 C5 1.2 4.3 1 3.5 1 C2.1 1 1 2.3 1 4.2 L1 8.5 C1 9.9 2.1 11 3.5 11 C4.9 11 6 9.9 6 8.5 L6 8 C6 6.6 4.9 5.6 3.5 5.6 C2.1 5.6 1 6.6 1 8",
        "M1 1 L6 1 C4.4 3.9 3.4 7.2 3.2 11",
        "M3.5 6 C2.2 6 1.3 5 1.3 3.5 C1.3 2.1 2.2 1 3.5 1 C4.8 1 5.7 2.1 5.7 3.5 C5.7 5 4.8 6 3.5 6 C2.1 6 1 7.1 1 8.5 C1 9.9 2.1 11 3.5 11 C4.9 11 6 9.9 6 8.5 C6 7.1 4.9 6 3.5 6 Z",
        "M1.4 10.4 C2 10.8 2.7 11 3.5 11 C4.9 11 6 9.7 6 7.8 L6 3.5 C6 2.1 4.9 1 3.5 1 C2.1 1 1 2.1 1 3.5 L1 4 C1 5.4 2.1 6.4 3.5 6.4 C4.9 6.4 6 5.4 6 4",
    };

    /** Número inteiro na grade de 24 (centrado em pixel inteiro, topo 3 px abaixo da cápsula), escalado para t. */
    static Path numero(int nivel, int t) {
        String s = Integer.toString(nivel);
        float gap = s.length() >= 3 ? 1.5f : 3f, larg = gap * (s.length() - 1); // folga para as bordas finas não se encostarem
        for (int i = 0; i < s.length(); i++) larg += s.charAt(i) == '1' ? 4 : 7;
        float x = (float) Math.floor((24 - larg) / 2f), y = 6; // cápsula de 24: y0 3 + margem 3; dígitos 12 = linhas 6..17
        Path p = new Path();
        for (int i = 0; i < s.length(); i++) {
            int d = s.charAt(i) - '0';
            String[] tk = DIG[d].split(" ");
            float cx = 0, cy = 0;
            for (int j = 0; j < tk.length; ) {
                char op = tk[j].charAt(0); tk[j] = tk[j].substring(1);
                if (op == 'M') { cx = Float.parseFloat(tk[j]); cy = Float.parseFloat(tk[j + 1]); p.moveTo(x + cx, y + cy); j += 2; }
                else if (op == 'L') { cx = Float.parseFloat(tk[j]); cy = Float.parseFloat(tk[j + 1]); p.lineTo(x + cx, y + cy); j += 2; }
                else if (op == 'C') {
                    float[] a = new float[6];
                    for (int q = 0; q < 6; q++) a[q] = Float.parseFloat(tk[j + q]);
                    p.cubicTo(x + a[0], y + a[1], x + a[2], y + a[3], x + a[4], y + a[5]); j += 6;
                }
                else { p.close(); j += 1; }
            }
            x += (d == 1 ? 4 : 7) + gap;
        }
        if (t != 24) { Matrix m = new Matrix(); m.setScale(t / 24f, t / 24f); p.transform(m); }
        return p;
    }

    /** Espessura da borda preta do número e do raio: meio pixel em 16 px. */
    static float contornoFino(int t) { return Math.max(0.5f, t / 32f); }

    /** Borda branca fina em volta da cápsula (pedido dele 12/12). */
    static void bordaBranca(Canvas c, int W, int y0, int H, int t) {
        float b = Math.max(1, t / 40); // 1 pixel inteiro até 39 px (o ícone dele tem 24)
        Paint pb = new Paint(); pb.setAntiAlias(true); pb.setStyle(Paint.Style.STROKE); pb.setStrokeWidth(b); pb.setColor(0xFFFFFFFF);
        c.drawRoundRect(b / 2, y0 + b / 2, W - b / 2, y0 + H - b / 2, H * 0.5f - b / 2, H * 0.5f - b / 2, pb);
    }

    /** Quadro do raio: cápsula verde cheia com o raio recortado no meio; s = progresso da entrada (0..1, com passe 1,15). */
    static Bitmap bandejaRaio(int t, boolean claro, float s, boolean rapido) {
        int W = t, H = Math.max(8, Math.round(t * 0.75f)), y0 = (t - H) / 2;
        Bitmap bmp = Bitmap.createBitmap(t, t, Bitmap.Config.ARGB_8888);
        Canvas c = new Canvas(bmp);
        Paint rr = new Paint(); rr.setAntiAlias(true); rr.setColor(rapido ? azul(claro) : verde(claro));
        c.drawRoundRect(0, y0, W, y0 + H, H * 0.5f, H * 0.5f, rr);
        float esc = s < 0.6f ? 1.15f * curva(s / 0.6f, 0.22f, 0.25f, 0f, 1f) : 1.15f - 0.15f * ((s - 0.6f) / 0.4f);
        float lado = H * 0.9f * esc;
        if (lado > 1) {
            Path pr = caminho(RAIO);
            // caixa útil do raio dentro dos 9x9: x 1,75..7,25, y 0,5..8,5 (centro 4,5)
            Matrix m = new Matrix(); m.setTranslate(-4.5f, -4.5f); m.postScale(lado / 8f, lado / 8f); m.postTranslate(W / 2f, y0 + H / 2f);
            pr.transform(m);
            Paint corte = new Paint(); corte.setAntiAlias(true); corte.setStyle(Paint.Style.FILL_AND_STROKE);
            corte.setStrokeJoin(Paint.Join.ROUND); corte.setStrokeWidth(Math.max(0.4f, t / 40f));
            corte.setColor(0xFFFFFFFF); // raio branco por cima do verde
            Paint borda = new Paint(corte); borda.setStyle(Paint.Style.STROKE); borda.setColor(0xFF000000);
            borda.setStrokeWidth(corte.getStrokeWidth() + 2 * contornoFino(t));
            c.drawPath(pr, borda); // borda preta bem fina por baixo
            c.drawPath(pr, corte);
        }
        bordaBranca(c, W, y0, H, t);
        return opacidade(bmp, claro);
    }



    // Selo de carregando (SamsungBatteryStatusChip + BatteryEvent do SystemUI One UI 8): contêiner 78x22 (na mesma unidade da
    // cápsula: dimens status_bar_battery_chip_* x escala da barra), fundo com scaleX final 0,97 do lado da bateria, raio 11,
    // raio de 12 (stat_sys_battery_charging) + número "sec" 700 a 15 cor #010102 (escuro) / #FAFAFF (claro) com sombra #33000000
    // (raio 1, dy 1), conteúdo centrado no contêiner. Onda: res/raw/indicator_color_gradient_normal.json (BatteryEvent sempre
    // passa tipo 0) tocada pela Lottie do próprio SystemUI, FIT_XY na largura nivel% x 78, direto sobre o fundo, blur 10 -> 0 em 1 s.
    public static final float CHIP_W = 78f, CHIP_H = 22f;

    /** Raio + número do selo (fundo transparente), contêiner inteiro: W = 78u, H = 22u. */
    public static Bitmap chipConteudo(int nivel, float u, boolean claro) {
        int W = Math.round(CHIP_W * u), H = Math.round(CHIP_H * u);
        Bitmap b = Bitmap.createBitmap(W, H, Bitmap.Config.ARGB_8888);
        Canvas c = new Canvas(b);
        int cor = claro ? 0xFFFAFAFF : 0xFF010102;
        Paint pt = new Paint(); pt.setAntiAlias(true); pt.setTextAlign(Paint.Align.CENTER); pt.setColor(cor);
        pt.setTypeface(fonte()); pt.setTextSize(15f * u); pt.setTextLocale(Locale.getDefault());
        String txt = String.valueOf(nivel);
        String num = android.icu.text.NumberFormat.getInstance(Locale.getDefault()).format(nivel);
        Rect tb = new Rect(); pt.getTextBounds(txt, 0, txt.length(), tb);
        float largTexto = Math.round(pt.measureText(txt)), ic = (int) (12f * u);
        float x0 = (W - ic - largTexto) / 2f;
        Path p = caminho(RAIO);
        Matrix m = new Matrix(); m.setScale(ic / 9f, ic / 9f); m.postTranslate(Math.round(x0), Math.round((H - ic) / 2f)); p.transform(m);
        Paint pi = new Paint(); pi.setAntiAlias(true); pi.setColor(cor);
        c.drawPath(p, pi);
        float base = ((tb.height() / 2f) + (H / 2f)) - tb.bottom, cx = Math.round(x0) + ic + largTexto / 2f;
        pt.setShadowLayer(1f, 0f, 1f, 0x33000000);
        c.drawText(num, cx, base, pt);
        pt.setShadowLayer(0, 0, 0, 0);
        c.drawText(num, cx, base, pt);
        return b;
    }

    public static String erroOnda = "";

    /**
     * Quadros da onda (Lottie do SystemUI, semitransparente: fica sobre o fundo do selo), largura cheia do contêiner (o PC estica para nivel%), em grade de
     * 8 colunas, WebP. quadros a 60 por segundo a partir do início (o blur do começo já vai junto).
     */
    public static byte[] onda(float u, int quadros) {
        try {
            String apk = "/system_ext/priv-app/SystemUI/SystemUI.apk";
            ClassLoader cl = new dalvik.system.PathClassLoader(apk, ClassLoader.getSystemClassLoader());
            java.util.zip.ZipFile z = new java.util.zip.ZipFile(apk);
            java.io.InputStream in = z.getInputStream(z.getEntry("res/raw/indicator_color_gradient_normal.json"));
            Class<?> f = cl.loadClass("com.airbnb.lottie.LottieCompositionFactory");
            Object res = f.getMethod("fromJsonInputStreamSync", java.io.InputStream.class, String.class).invoke(null, in, "mirra-onda");
            z.close();
            Object comp = res.getClass().getField("value").get(res);
            if (comp == null) { erroOnda = String.valueOf(res.getClass().getField("exception").get(res)); return null; }
            Class<?> dc = cl.loadClass("com.airbnb.lottie.LottieDrawable");
            Object d = dc.getConstructor().newInstance();
            dc.getMethod("setComposition", cl.loadClass("com.airbnb.lottie.LottieComposition")).invoke(d, comp);
            Class<?> kp = cl.loadClass("com.airbnb.lottie.model.KeyPath");
            Object chave = kp.getConstructor(String[].class).newInstance((Object) new String[]{"**", "wave", "Rectangle 1", "Fill 1"});
            Object blur = cl.loadClass("com.airbnb.lottie.LottieProperty").getField("BLUR_RADIUS").get(null);
            Class<?> vc = cl.loadClass("com.airbnb.lottie.value.LottieValueCallback");
            java.lang.reflect.Method add = dc.getMethod("addValueCallback", kp, Object.class, vc), quadro = dc.getMethod("setFrame", int.class);
            java.lang.reflect.Constructor<?> valor = vc.getConstructor(Object.class);
            int W = Math.round(CHIP_W * u), H = Math.round(CHIP_H * u), col = 8, lin = (quadros + col - 1) / col;
            android.graphics.drawable.Drawable dr = (android.graphics.drawable.Drawable) d;
            dr.setBounds(0, 0, W, H);
            Bitmap grade = Bitmap.createBitmap(W * col, H * lin, Bitmap.Config.ARGB_8888);
            Canvas c = new Canvas(grade);
            android.view.animation.PathInterpolator curva = new android.view.animation.PathInterpolator(0.33f, 0f, 0.67f, 1f);
            for (int i = 0; i < quadros; i++) {
                float bl = 10f * (1f - curva.getInterpolation(Math.min(1f, i / 60f)));
                add.invoke(d, chave, blur, valor.newInstance(Float.valueOf(bl)));
                quadro.invoke(d, i % 301);
                c.save(); c.translate((i % col) * W, (i / col) * H); c.clipRect(0, 0, W, H);
                dr.draw(c);
                c.restore();
            }
            ByteArrayOutputStream bo = new ByteArrayOutputStream();
            grade.compress(Bitmap.CompressFormat.WEBP_LOSSY, 90, bo);
            grade.recycle();
            return bo.toByteArray();
        } catch (Throwable x) { erroOnda = String.valueOf(x); return null; }
    }

    /**
     * "sec" 700 = /system/fonts/OneUISans-VF.ttf com wght 700 (fonts_additional.xml). No motor (app_process) as fontes do
     * sistema não estão carregadas (o shell não lê /system/etc/font_fallback.xml) e sem fonte padrão o HWUI aborta o processo:
     * abre o arquivo direto com o mesmo eixo e o põe como padrão.
     */
    static Typeface fonteCache;
    public static String erroFonte = "";
    static Object padraoTypeface() {
        try { java.lang.reflect.Field fd = Typeface.class.getDeclaredField("sDefaultTypeface"); fd.setAccessible(true); return fd.get(null); }
        catch (Throwable x) { return Typeface.DEFAULT; }
    }
    static Typeface fonte() {
        if (fonteCache != null) return fonteCache;
        Typeface t = null;
        if (padraoTypeface() != null) {
            try { Typeface b = Typeface.create("sec", Typeface.NORMAL); if (b != null) t = Typeface.create(b, 700, false); } catch (Throwable x) { erroFonte = "sec: " + x; }
            if (t != null) return fonteCache = t;
        }
        try {
            android.graphics.fonts.Font fo = new android.graphics.fonts.Font.Builder(new java.io.File("/system/fonts/OneUISans-VF.ttf"))
                .setFontVariationSettings("'wght' 700").setWeight(700).build();
            android.graphics.fonts.FontFamily fam = new android.graphics.fonts.FontFamily.Builder(fo).build();
            if (padraoTypeface() != null) t = new Typeface.CustomFallbackBuilder(fam).build();
            else {
                // sem padrão o CustomFallbackBuilder quebra: cria o Typeface nativo só com esta família (fallback 0)
                java.lang.reflect.Method nc = Typeface.class.getDeclaredMethod("nativeCreateFromArray", long[].class, long.class, int.class, int.class);
                nc.setAccessible(true);
                java.lang.reflect.Method np = android.graphics.fonts.FontFamily.class.getDeclaredMethod("getNativePtr");
                np.setAccessible(true);
                long ni = (Long) nc.invoke(null, new long[]{(Long) np.invoke(fam)}, 0L, 700, 0);
                java.lang.reflect.Constructor<Typeface> k = Typeface.class.getDeclaredConstructor(long.class);
                k.setAccessible(true);
                t = k.newInstance(ni);
            }
            if (padraoTypeface() == null) {
                java.lang.reflect.Method m = Typeface.class.getDeclaredMethod("setDefault", Typeface.class);
                m.setAccessible(true);
                m.invoke(null, t);
            }
        } catch (Throwable x) { erroFonte += " arquivo: " + x; }
        return fonteCache = t;
    }

    /** Só M/L/C/Z absolutos (é o que os 4 vetores usam). */
    static Path caminho(String d) {
        Path p = new Path();
        String[] t = d.replace(",", " ").replaceAll("([MLCZ])", " $1 ").trim().split("\\s+");
        int i = 0; char cmd = 'M';
        while (i < t.length) {
            String s = t[i];
            if (s.length() == 1 && "MLCZ".indexOf(s.charAt(0)) >= 0) { cmd = s.charAt(0); i++; if (cmd == 'Z') { p.close(); } continue; }
            float a = Float.parseFloat(t[i]), b = Float.parseFloat(t[i + 1]);
            if (cmd == 'M') { p.moveTo(a, b); i += 2; cmd = 'L'; }
            else if (cmd == 'L') { p.lineTo(a, b); i += 2; }
            else { p.cubicTo(a, b, Float.parseFloat(t[i + 2]), Float.parseFloat(t[i + 3]), Float.parseFloat(t[i + 4]), Float.parseFloat(t[i + 5])); i += 6; }
        }
        return p;
    }
}
