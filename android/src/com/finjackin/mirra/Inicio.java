package com.finjackin.mirra;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.os.Build;

/** Celular ligou (ou o Mirra foi atualizado): sobe o serviço sozinho, sem abrir o app. */
public class Inicio extends BroadcastReceiver {
    @Override
    public void onReceive(Context ctx, Intent intent) {
        try {
            Intent serv = new Intent(ctx, MirraService.class);
            serv.putExtra("boot", Intent.ACTION_BOOT_COMPLETED.equals(intent.getAction())
                || "android.intent.action.LOCKED_BOOT_COMPLETED".equals(intent.getAction()));
            if (Build.VERSION.SDK_INT >= 26) ctx.startForegroundService(serv); else ctx.startService(serv);
        } catch (Throwable ignored) {}
    }
}
