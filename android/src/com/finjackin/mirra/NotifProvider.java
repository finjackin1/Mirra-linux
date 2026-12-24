package com.finjackin.mirra;

import android.app.Notification;
import android.app.PendingIntent;
import android.content.ContentProvider;
import android.content.ContentValues;
import android.content.Intent;
import android.database.Cursor;
import android.net.Uri;
import android.os.Binder;
import android.os.Build;
import android.os.Bundle;
import android.os.Process;
import android.service.notification.StatusBarNotification;

/**
 * Só para o motor (shell, uid 2000): call("senha") devolve a senha da conexão de notificações;
 * call("pi", chaveB64, {idx}) devolve o PendingIntent do clique (idx -1) ou da ação idx, para o motor abri-lo
 * na tela virtual da janela do app no PC.
 */
public class NotifProvider extends ContentProvider {
    @Override public boolean onCreate() { return true; }

    @Override
    public Bundle call(String metodo, String arg, Bundle extras) {
        int uid = Binder.getCallingUid();
        if (uid != 2000 && uid != 0 && uid != Process.myUid()) throw new SecurityException("so o motor do Mirra");
        Bundle r = new Bundle();
        if ("senha".equals(metodo)) {
            garantirServico();
            r.putString("senha", Notificacoes.SENHA);
            r.putBoolean("ouvinte", Notificacoes.instancia != null);
            return r;
        }
        // Iniciar sozinho (AdbLocal): o motor pega a chave, manda o app testar e autoriza a chave nova no adbd
        if ("adbchave".equals(metodo)) {
            try { r.putString("chave", AdbLocal.chavePublica(getContext())); } catch (Throwable t) { r.putString("erro", String.valueOf(t)); }
            return r;
        }
        if ("adbteste".equals(metodo)) {
            String o = AdbLocal.shell(getContext(), "echo mirra-ok", 10000);
            r.putBoolean("ok", o != null && o.contains("mirra-ok"));
            r.putString("erro", AdbLocal.erro);
            return r;
        }
        if ("adbligar".equals(metodo)) {
            if ("1".equals(arg) || "0".equals(arg)) AdbLocal.ligar(getContext(), "1".equals(arg));
            r.putBoolean("ligado", AdbLocal.ligado(getContext()));
            return r;
        }
        if ("pi".equals(metodo)) {
            StatusBarNotification s = Notificacoes.acharNotificacao(Notificacoes.deB64(arg));
            if (s == null) { r.putString("erro", "notificacao sumiu"); return r; }
            Notification n = s.getNotification();
            int idx = extras != null ? extras.getInt("idx", -1) : -1;
            PendingIntent pi = null;
            if (idx < 0) pi = n.contentIntent;
            else if (n.actions != null && idx < n.actions.length && n.actions[idx] != null) pi = n.actions[idx].actionIntent;
            if (pi == null) { r.putString("erro", "sem acao"); return r; }
            r.putParcelable("pi", pi);
            r.putString("pkg", s.getPackageName());
            // Clique na notificação com "fechar ao tocar": some do celular como se tivesse sido tocada lá
            if (idx < 0 && (n.flags & Notification.FLAG_AUTO_CANCEL) != 0) {
                Notificacoes srv = Notificacoes.instancia;
                if (srv != null) try { srv.cancelNotification(s.getKey()); } catch (Throwable ignored) {}
            }
            return r;
        }
        return null;
    }

    private void garantirServico() {
        try {
            Intent serv = new Intent(getContext(), MirraService.class);
            if (Build.VERSION.SDK_INT >= 26) getContext().startForegroundService(serv); else getContext().startService(serv);
        } catch (Throwable ignored) {}
    }

    @Override public Cursor query(Uri uri, String[] p, String s, String[] a, String o) { return null; }
    @Override public String getType(Uri uri) { return null; }
    @Override public Uri insert(Uri uri, ContentValues v) { return null; }
    @Override public int delete(Uri uri, String s, String[] a) { return 0; }
    @Override public int update(Uri uri, ContentValues v, String s, String[] a) { return 0; }
}
