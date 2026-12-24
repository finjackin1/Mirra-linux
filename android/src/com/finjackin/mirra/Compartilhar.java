package com.finjackin.mirra;

import android.app.Activity;
import android.app.ProgressDialog;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Intent;
import android.net.Uri;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.widget.Toast;

import java.util.ArrayList;
import java.util.LinkedHashSet;
import java.util.List;

/**
 * "Compartilhar > Mirra": põe os arquivos na fila do PC (Envios) e some. Os arquivos são ABERTOS aqui: a permissão de leitura
 * que o outro app deu vale enquanto esta tela existe; o arquivo já aberto continua valendo depois.
 */
public class Compartilhar extends Activity {
    private final Handler ui = new Handler(Looper.getMainLooper());
    private ProgressDialog espera;

    @Override
    protected void onCreate(Bundle b) {
        super.onCreate(b);
        if (b != null) { finish(); return; } // recriada pelo sistema: já foi
        final List<Uri> uris = enderecos(getIntent());
        if (uris.isEmpty()) { texto(); finish(); return; }
        final Runnable demora = new Runnable() {
            @Override public void run() { if (!isFinishing()) espera = ProgressDialog.show(Compartilhar.this, null, "Preparando…", true, false); }
        };
        ui.postDelayed(demora, 600); // só aparece se demorar (ex.: foto que ainda está na nuvem)
        new Thread(new Runnable() {
            @Override public void run() {
                final List<Envios.Item> itens = new ArrayList<>();
                for (Uri u : uris) { Envios.Item i = Envios.abrir(getApplicationContext(), u); if (i != null) itens.add(i); }
                final int falhas = uris.size() - itens.size();
                ui.post(new Runnable() {
                    @Override public void run() {
                        ui.removeCallbacks(demora);
                        if (espera != null) try { espera.dismiss(); } catch (Throwable ignored) {}
                        if (!itens.isEmpty()) {
                            try { startForegroundService(new Intent(Compartilhar.this, MirraService.class)); } catch (Throwable ignored) {}
                            Envios.enfileirar(getApplicationContext(), itens);
                        }
                        String m = itens.isEmpty() ? "Não deu para ler o arquivo"
                            : !Envios.pcLigado() ? "Vai assim que o PC conectar"
                            : itens.size() == 1 ? "Enviando para o PC" : "Enviando " + itens.size() + " arquivos para o PC";
                        if (!itens.isEmpty() && falhas > 0) m += " (" + falhas + " não abriu)";
                        Toast.makeText(getApplicationContext(), m, Toast.LENGTH_SHORT).show();
                        finish();
                    }
                });
            }
        }, "Mirra-Compartilhar").start();
    }

    @SuppressWarnings("deprecation")
    private static List<Uri> enderecos(Intent it) {
        LinkedHashSet<Uri> l = new LinkedHashSet<>();
        try {
            if (Intent.ACTION_SEND_MULTIPLE.equals(it.getAction())) {
                ArrayList<Uri> v = it.getParcelableArrayListExtra(Intent.EXTRA_STREAM);
                if (v != null) l.addAll(v);
            } else {
                Uri u = it.getParcelableExtra(Intent.EXTRA_STREAM);
                if (u != null) l.add(u);
            }
            ClipData c = it.getClipData();
            if (l.isEmpty() && c != null) for (int i = 0; i < c.getItemCount(); i++) l.add(c.getItemAt(i).getUri());
        } catch (Throwable ignored) {}
        l.remove(null);
        return new ArrayList<>(l);
    }

    /** Só texto ou link: vai pela área de transferência, que o Mirra já leva ao PC. */
    private void texto() {
        CharSequence t = getIntent().getCharSequenceExtra(Intent.EXTRA_TEXT);
        if (t == null || t.length() == 0) { Toast.makeText(getApplicationContext(), "Nada para enviar", Toast.LENGTH_SHORT).show(); return; }
        ((ClipboardManager) getSystemService(CLIPBOARD_SERVICE)).setPrimaryClip(ClipData.newPlainText("Mirra", t));
        Toast.makeText(getApplicationContext(), "Copiado: é só colar no PC", Toast.LENGTH_SHORT).show();
    }
}
