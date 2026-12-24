package com.finjackin.mirra.motor;

import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.Locale;

/** Samsung: quando a tela virtual de um app nasce, o sensor do "Levantar para ativar" dispara e a SystemUI acende a tela física (~0,2 s depois).
 *  Se ela estava apagada, manda dormir de novo só ela, uma vez (pedido 24/12). Desligar lift_to_wake na hora não adianta: já está armado.
 *  Ler o que houve: LOG 80 acende */
final class Acende {
    private static final int VIGIA_MS = 9000;
    private static final int JANELA_MS = 1000; // só o acender da própria abertura; depois disso é ele mexendo no celular

    static void vigiar(final String pkg) {
        final int antes = MotorMain.estadoTela(0); // 1 apagada, 2 acesa, 3/4 relógio na tela apagada (AOD)
        MotorMain.log("acende: abrindo " + pkg + ", tela fisica=" + antes);
        if (antes == 2) return; // já acesa: não há o que descobrir
        final long t0 = System.currentTimeMillis();
        Thread t = new Thread(new Runnable() {
            @Override public void run() {
                int st = antes; boolean acendeu = false;
                try {
                    while (System.currentTimeMillis() - t0 < VIGIA_MS) {
                        int n = MotorMain.estadoTela(0);
                        if (n != st) { MotorMain.log("acende: tela fisica " + st + " -> " + n + " em " + (System.currentTimeMillis() - t0) + " ms"); st = n; if (n == 2) { if (!acendeu && System.currentTimeMillis() - t0 < JANELA_MS) apagar(t0); acendeu = true; } }
                        Thread.sleep(System.currentTimeMillis() - t0 < JANELA_MS ? 5 : 30);
                    }
                    if (!acendeu) { MotorMain.log("acende: a tela fisica nao acendeu"); return; }
                    filtrar("dumpsys", MotorMain.rodar("dumpsys", "power"), "mWakefulness=|mLastWake|mLastSleep");
                    String desde = new SimpleDateFormat("MM-dd HH:mm:ss.SSS", Locale.US).format(new Date(t0 - 300));
                    filtrar("sistema", MotorMain.rodar("logcat", "-d", "-v", "time", "-b", "system,events", "-T", desde), "waking up|wakeup|wake_up|screen_toggled|power_screen|wakefulness|turnscreenon|turn_screen_on|group.?added|powergroup");
                } catch (Throwable e) { MotorMain.log("acende: falhou", e); }
            }
        }, "Mirra-Acende");
        t.setDaemon(true);
        t.start();
    }

    /** Dorme só o grupo da tela física (0). A tela virtual tem grupo próprio e segue acesa. */
    private static void apagar(long t0) {
        android.os.PowerManager pm = (android.os.PowerManager) MotorMain.sysCtx.getSystemService(android.content.Context.POWER_SERVICE);
        try {
            android.media.AudioManager am = (android.media.AudioManager) MotorMain.sysCtx.getSystemService(android.content.Context.AUDIO_SERVICE);
            if (am.getMode() != android.media.AudioManager.MODE_NORMAL) { MotorMain.log("acende: chamada em andamento, deixa a tela"); return; }
            android.os.PowerManager.class.getMethod("goToSleep", int.class, long.class, int.class, int.class).invoke(pm, 0, android.os.SystemClock.uptimeMillis(), 0, 0);
            MotorMain.log("acende: mandei apagar em " + (System.currentTimeMillis() - t0) + " ms");
        } catch (Throwable e) {
            StringBuilder sb = new StringBuilder();
            for (java.lang.reflect.Method m : android.os.PowerManager.class.getDeclaredMethods()) if (m.getName().toLowerCase().contains("sleep")) sb.append(m).append(" | ");
            MotorMain.log("acende: apagar falhou. Metodos: " + sb, e);
        }
    }

    private static void filtrar(String de, String texto, String trechos) {
        java.util.regex.Pattern p = java.util.regex.Pattern.compile(trechos, java.util.regex.Pattern.CASE_INSENSITIVE);
        int n = 0;
        for (String l : texto.split("\n")) {
            if (!p.matcher(l).find()) continue;
            l = l.trim(); MotorMain.log("acende: " + de + ": " + (l.length() > 260 ? l.substring(0, 260) : l));
            if (++n >= 45) break;
        }
        if (n == 0) MotorMain.log("acende: " + de + ": nada (" + texto.length() + " letras)");
    }
}
