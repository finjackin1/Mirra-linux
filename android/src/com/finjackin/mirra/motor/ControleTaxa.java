package com.finjackin.mirra.motor;

import android.media.MediaCodec;

/**
 * Controle próprio da taxa do codificador (igual ao DynamicBitrateAdjuster do WebRTC para codificadores de hardware
 * que estouram a taxa). Medido no c2.qti.avc.encoder (bancada _ferramentas\temp\mirra-enc, 21/nov): em CBR 24 Mbps,
 * rolagem rápida (>= 80 px por quadro, além do alcance da busca de movimento) gera quadros de 150-800 KB seguidos,
 * 80-120 Mbps por 0,25-0,5 s; nem vbvdelay, peak-bitrate, boost-margin, max-pts-gap nem QP mínimo seguram.
 * Balde furado de 33 ms (/data/local/tmp/mirra-balde, 0 desliga): enche com os bytes que saem, esvazia na taxa alvo;
 * acima da metade, baixa a taxa do codificador na hora (até 15%); vazio, volta ao alvo. Resultado na bancada: p95
 * 143 -> 80 KB, sequência de quadros grandes cai de ~15 para ~6 (os primeiros de uma rolagem rápida continuam grandes).
 * 12/12: com vídeo (anime no Tomato) o balde de 33 ms era agressivo demais: em 10 Mbps cabe ~41 KB, um quadro médio
 * já tem ~21 KB e uma troca de cena 300-500 KB, então a taxa caía a 15% a toda hora (3003 mudanças em 4122 quadros)
 * e a imagem virava blocos. Agora segue a escala do DynamicBitrateAdjuster do WebRTC (limiar = 1 s de dados, passos
 * pequenos): balde de 1 s, piso 50%, sobe no máximo a cada 250 ms. Os picos de rolagem que enchem a fila do Wi-Fi
 * ficam com a pausa do codificador do VideoUdp (SIOCOUTQ), que veio depois deste balde.
 * Também mede o tempo de cada quadro dentro do codificador (pts = captura da tela virtual, mesmo relógio do nanoTime).
 */
final class ControleTaxa {
    static final int BALDE_MS = MotorMain.lerInteiro("/data/local/tmp/mirra-balde", 1000);
    private final MediaCodec codec;
    private final int alvo;
    private final double balde;
    private double nivel;
    private long tAnt, tMuda, ptsAnt, piorUs;
    private int atual, mudancas, quadros, lentos33, lentos50;
    private final StringBuilder lentos = new StringBuilder();

    ControleTaxa(MediaCodec codec, int alvo) {
        this.codec = codec;
        this.alvo = alvo;
        this.atual = alvo;
        this.balde = alvo / 8.0 * BALDE_MS / 1000.0;
    }

    /** Chamado a cada quadro que sai do codificador (thread do codificador; não para SPS/PPS). */
    void quadro(long ptsUs, int tam) {
        long t = System.nanoTime();
        long lat = t / 1000 - ptsUs;
        if (lat >= 0 && lat <= 5_000_000) { // relógio diferente: ignora
            quadros++;
            if (lat > 33_000) lentos33++;
            if (lat > 50_000) lentos50++;
            piorUs = Math.max(piorUs, lat);
            if (lat > 33_000 && lentos.length() < 6000)
                lentos.append(' ').append(lat / 1000).append("ms/").append(tam / 1000).append("KB/+").append((ptsUs - ptsAnt) / 1000);
            ptsAnt = ptsUs;
        }
        if (balde <= 0) return;
        if (tAnt != 0) nivel = Math.max(0, nivel - alvo / 8.0 * (t - tAnt) / 1e9);
        tAnt = t;
        nivel += tam;
        int novo = (int) (alvo * Math.max(0.5, Math.min(1.0, 1.0 - (nivel - balde * 0.5) / balde)));
        // Desce na hora; sobe no máximo a cada 250 ms; ignora variação < 10%
        if (Math.abs(novo - atual) > alvo * 0.1 && (novo < atual || t - tMuda > 250_000_000L)) {
            try {
                android.os.Bundle b = new android.os.Bundle();
                b.putInt(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, novo);
                codec.setParameters(b);
                atual = novo;
                tMuda = t;
                mudancas++;
            } catch (Throwable ignored) {}
        }
    }

    String resumo() {
        return "controle de taxa mudou " + mudancas + " vezes; codificador: " + quadros + " quadros, " + lentos33
            + " sairam >33 ms apos a captura, " + lentos50 + " >50 ms, pior " + piorUs / 1000 + " ms;" + lentos;
    }
}
