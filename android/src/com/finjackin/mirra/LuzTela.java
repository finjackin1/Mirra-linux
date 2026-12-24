package com.finjackin.mirra;

import android.app.Activity;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.graphics.Color;
import android.os.Build;
import android.os.Bundle;
import android.view.View;
import android.view.Window;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.view.WindowManager;

/**
 * "Flash" da câmera frontal da webcam (pedido dele 20/12): a tela inteira fica branca no brilho escolhido no PC e
 * ilumina o rosto. Aberta pelo motor (am start --ei nivel 10..100), fechada por broadcast LUZ_FECHAR.
 */
public final class LuzTela extends Activity {
    static final String FECHAR = "com.finjackin.mirra.LUZ_FECHAR";

    private final BroadcastReceiver fechar = new BroadcastReceiver() {
        @Override public void onReceive(Context c, Intent i) { finish(); }
    };

    @Override protected void onCreate(Bundle b) {
        super.onCreate(b);
        View v = new View(this);
        v.setBackgroundColor(Color.WHITE);
        setContentView(v);
        Window w = getWindow();
        w.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        if (Build.VERSION.SDK_INT >= 30) {
            WindowInsetsController ic = w.getInsetsController();
            if (ic != null) {
                ic.hide(WindowInsets.Type.statusBars() | WindowInsets.Type.navigationBars());
                ic.setSystemBarsBehavior(WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
            }
        }
        IntentFilter f = new IntentFilter(FECHAR);
        if (Build.VERSION.SDK_INT >= 33) registerReceiver(fechar, f, Context.RECEIVER_EXPORTED);
        else registerReceiver(fechar, f);
        aplicar(getIntent());
    }

    @Override protected void onNewIntent(Intent i) {
        super.onNewIntent(i);
        aplicar(i);
    }

    private void aplicar(Intent i) {
        int n = Math.max(1, Math.min(100, i.getIntExtra("nivel", 100)));
        WindowManager.LayoutParams lp = getWindow().getAttributes();
        lp.screenBrightness = n / 100f;
        getWindow().setAttributes(lp);
    }

    @Override protected void onDestroy() {
        try { unregisterReceiver(fechar); } catch (Throwable ignored) {}
        super.onDestroy();
    }
}
