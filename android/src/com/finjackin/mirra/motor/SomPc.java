package com.finjackin.mirra.motor;

import android.content.Context;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioTrack;
import android.os.Build;

import java.io.DataInputStream;
import java.io.InputStream;
import java.io.OutputStream;

/** Som do PC no celular ("SOMPC"): o PC manda PCM 48 kHz 16 bit estéreo cru, tocado num AudioTrack de baixa latência.
 *  Começa a tocar com 60 ms juntos; se a fila passar de 150 ms (relógios do PC e do celular andam diferente, Wi-Fi
 *  soltou um monte de uma vez), descarta o que chega até voltar, para o atraso não crescer. */
final class SomPc {
    private static final int BYTES_Q = 4, INICIO = 48000 * 60 / 1000, MAXIMO = 48000 * 150 / 1000;
    private static AudioTrack atual; // só um por vez: uma ligação nova derruba a anterior

    static void tocar(InputStream in, OutputStream out) throws Exception {
        int min = AudioTrack.getMinBufferSize(48000, AudioFormat.CHANNEL_OUT_STEREO, AudioFormat.ENCODING_PCM_16BIT);
        AudioTrack.Builder b = new AudioTrack.Builder()
            .setAudioAttributes(new AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA)
                .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).build())
            .setAudioFormat(new AudioFormat.Builder().setSampleRate(48000).setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
                .setEncoding(AudioFormat.ENCODING_PCM_16BIT).build())
            .setTransferMode(AudioTrack.MODE_STREAM)
            .setBufferSizeInBytes(Math.max(min * 2, MAXIMO * 2 * BYTES_Q))
            .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY);
        // mesmo cuidado da gravação: com o pacote do processo ("android") o AudioFlinger pode recusar o uid 2000
        if (Build.VERSION.SDK_INT >= 34) try {
            AudioTrack.Builder.class.getMethod("setContext", Context.class).invoke(b, MotorMain.contextoShell());
        } catch (Throwable t) { MotorMain.log("sompc: setContext: " + t); }
        AudioTrack t = b.build();
        synchronized (SomPc.class) {
            if (atual != null) try { atual.pause(); atual.flush(); } catch (Throwable ignored) {}
            atual = t;
        }
        MotorMain.log("sompc: tocando (buffer " + t.getBufferSizeInFrames() + " quadros, min " + min / BYTES_Q + ")");
        out.write("OK\n".getBytes("UTF-8"));
        out.flush();
        DataInputStream d = new DataInputStream(in);
        byte[] buf = new byte[48000 * BYTES_Q / 100]; // 10 ms
        long escritos = 0, descartados = 0;
        boolean tocando = false;
        try {
            while (true) {
                d.readFully(buf);
                synchronized (SomPc.class) { if (atual != t) break; }
                if (tocando) {
                    long fila = escritos - (t.getPlaybackHeadPosition() & 0xffffffffL);
                    if (fila > MAXIMO) { descartados++; continue; }
                }
                // tudo ou nada: escrita pela metade cortava o pedaço no meio (estalo/repetição)
                int w = t.write(buf, 0, buf.length, AudioTrack.WRITE_BLOCKING);
                if (w > 0) escritos += w / BYTES_Q;
                if (!tocando && escritos >= INICIO) { t.play(); tocando = true; }
            }
        } catch (java.io.EOFException fim) {
        } finally {
            synchronized (SomPc.class) { if (atual == t) atual = null; }
            try { t.pause(); t.flush(); } catch (Throwable ignored) {}
            try { t.release(); } catch (Throwable ignored) {}
            MotorMain.log("sompc: parou (" + escritos / 48 + " ms tocados, " + descartados + " pedaços de 10 ms descartados)");
        }
    }
}
