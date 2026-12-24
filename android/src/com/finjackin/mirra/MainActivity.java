package com.finjackin.mirra;

import android.app.Activity;
import android.content.Intent;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.net.wifi.WifiInfo;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.provider.Settings;
import android.view.View;
import android.widget.Button;
import android.util.TypedValue;
import android.view.Gravity;
import android.widget.LinearLayout;
import android.widget.TextView;

import java.net.Socket;

public class MainActivity extends Activity {
    private TextView txtEstadoMotor;
    private TextView txtRede;
    private final Handler handler = new Handler(Looper.getMainLooper());
    private boolean ativo = false;

    private final Runnable atualizar = new Runnable() {
        @Override
        public void run() {
            if (!ativo) return;
            new Thread(new Runnable() {
                @Override
                public void run() {
                    final boolean motorOk = testarMotor();
                    final String ip = obterIp();
                    handler.post(new Runnable() {
                        @Override
                        public void run() {
                            if (txtEstadoMotor != null) {
                                txtEstadoMotor.setText(motorOk
                                    ? "Motor de janelas: Ativo (porta 47911)"
                                    : "Motor de janelas: Aguardando ativação pelo PC");
                                txtEstadoMotor.setTextColor(motorOk ? Color.parseColor("#34D399") : Color.parseColor("#FBBF24"));
                            }
                            if (txtRede != null) {
                                txtRede.setText("Endereço no Wi-Fi: " + ip + ":47910");
                            }
                        }
                    });
                }
            }).start();
            handler.postDelayed(this, 2500);
        }
    };

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        Intent serv = new Intent(this, MirraService.class);
        if (Build.VERSION.SDK_INT >= 26) startForegroundService(serv); else startService(serv);
        if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission("android.permission.POST_NOTIFICATIONS") != android.content.pm.PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[]{"android.permission.POST_NOTIFICATIONS"}, 1);
        }

        int pad = dp(20);
        LinearLayout raiz = new LinearLayout(this);
        raiz.setOrientation(LinearLayout.VERTICAL);
        raiz.setBackgroundColor(Color.parseColor("#0D0F14"));
        raiz.setPadding(pad, dp(36), pad, pad);

        TextView titulo = new TextView(this);
        titulo.setText("Mirra");
        titulo.setTextColor(Color.parseColor("#38BDF8"));
        titulo.setTextSize(TypedValue.COMPLEX_UNIT_SP, 26);
        titulo.setTypeface(Typeface.DEFAULT_BOLD);
        raiz.addView(titulo);

        TextView sub = new TextView(this);
        sub.setText(Build.MODEL + " · Android " + Build.VERSION.RELEASE);
        sub.setTextColor(Color.parseColor("#94A3B8"));
        sub.setTextSize(TypedValue.COMPLEX_UNIT_SP, 14);
        sub.setPadding(0, dp(4), 0, dp(20));
        raiz.addView(sub);

        LinearLayout card = criarCartao();
        TextView tServ = new TextView(this);
        tServ.setText("Serviço Mirra: Ativo (porta 47910)");
        tServ.setTextColor(Color.parseColor("#34D399"));
        tServ.setTextSize(TypedValue.COMPLEX_UNIT_SP, 15);
        tServ.setTypeface(Typeface.DEFAULT_BOLD);
        card.addView(tServ);

        txtEstadoMotor = new TextView(this);
        txtEstadoMotor.setText("Verificando motor de janelas…");
        txtEstadoMotor.setTextColor(Color.parseColor("#FBBF24"));
        txtEstadoMotor.setTextSize(TypedValue.COMPLEX_UNIT_SP, 14);
        txtEstadoMotor.setPadding(0, dp(8), 0, dp(8));
        card.addView(txtEstadoMotor);

        txtRede = new TextView(this);
        txtRede.setText("Endereço no Wi-Fi: " + obterIp() + ":47910");
        txtRede.setTextColor(Color.parseColor("#F1F5F9"));
        txtRede.setTextSize(TypedValue.COMPLEX_UNIT_SP, 14);
        txtRede.setTypeface(Typeface.MONOSPACE);
        card.addView(txtRede);

        raiz.addView(card);

        // PCs pareados: só eles conversam com este celular (cada um com a própria chave)
        LinearLayout cardPcs = criarCartao();
        LinearLayout.LayoutParams lpP = new LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        lpP.topMargin = dp(12);
        cardPcs.setLayoutParams(lpP);
        TextView tPcs = new TextView(this);
        tPcs.setText("PCs pareados");
        tPcs.setTextColor(Color.parseColor("#F1F5F9"));
        tPcs.setTextSize(TypedValue.COMPLEX_UNIT_SP, 15);
        tPcs.setTypeface(Typeface.DEFAULT_BOLD);
        cardPcs.addView(tPcs);
        listaPcs = new LinearLayout(this);
        listaPcs.setOrientation(LinearLayout.VERTICAL);
        cardPcs.addView(listaPcs);
        Button bQr = botao("Parear com um PC (ler QR code)");
        bQr.setOnClickListener(new View.OnClickListener() {
            @Override public void onClick(View v) { startActivity(new Intent(MainActivity.this, LerQr.class)); }
        });
        cardPcs.addView(bQr);
        raiz.addView(cardPcs);

        LinearLayout card2 = criarCartao();
        LinearLayout.LayoutParams lp2 = new LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        lp2.topMargin = dp(12);
        card2.setLayoutParams(lp2);

        TextView dica = new TextView(this);
        dica.setText("Abra o Mirra no PC na mesma rede Wi-Fi: ele acha este celular sozinho.\n\n"
            + "Para abrir apps em janela própria, o PC precisa ativar o motor uma vez a cada reinício do celular:\n"
            + "1. Opções do desenvolvedor → Depuração sem fio → Ligar\n"
            + "2. Toque em \"Parear dispositivo com código de pareamento\"\n"
            + "3. Digite no Mirra do PC o endereço e o código que aparecerem");
        dica.setTextColor(Color.parseColor("#94A3B8"));
        dica.setTextSize(TypedValue.COMPLEX_UNIT_SP, 13);
        card2.addView(dica);

        Button bDev = new Button(this);
        bDev.setText("Abrir Opções do desenvolvedor");
        bDev.setAllCaps(false);
        bDev.setTextColor(Color.parseColor("#0D0F14"));
        GradientDrawable gb = new GradientDrawable();
        gb.setColor(Color.parseColor("#38BDF8"));
        gb.setCornerRadius(dp(8));
        bDev.setBackground(gb);
        LinearLayout.LayoutParams lpb = new LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.MATCH_PARENT, dp(44));
        lpb.topMargin = dp(14);
        bDev.setLayoutParams(lpb);
        bDev.setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                try {
                    startActivity(new Intent(Settings.ACTION_APPLICATION_DEVELOPMENT_SETTINGS));
                } catch (Throwable t) {
                    startActivity(new Intent(Settings.ACTION_SETTINGS));
                }
            }
        });
        card2.addView(bDev);
        raiz.addView(card2);

        setContentView(raiz);
    }

    @Override
    protected void onResume() {
        super.onResume();
        ativo = true;
        handler.post(atualizar);
        mostrarPcs();
    }

    private LinearLayout listaPcs;

    private void mostrarPcs() {
        if (listaPcs == null) return;
        listaPcs.removeAllViews();
        java.util.List<String[]> l = Pareamento.lista(this);
        if (l.isEmpty()) {
            TextView v = new TextView(this);
            v.setText("Nenhum ainda. No Mirra do PC, use \"Adicionar celular\" e leia o QR code aqui (ou ligue o cabo USB uma vez).");
            v.setTextColor(Color.parseColor("#94A3B8"));
            v.setTextSize(TypedValue.COMPLEX_UNIT_SP, 13);
            v.setPadding(0, dp(8), 0, 0);
            listaPcs.addView(v);
            return;
        }
        for (final String[] pc : l) {
            LinearLayout linha = new LinearLayout(this);
            linha.setOrientation(LinearLayout.HORIZONTAL);
            linha.setGravity(Gravity.CENTER_VERTICAL);
            linha.setPadding(0, dp(8), 0, 0);
            TextView n = new TextView(this);
            n.setText(pc[1]);
            n.setTextColor(Color.parseColor("#F1F5F9"));
            n.setTextSize(TypedValue.COMPLEX_UNIT_SP, 14);
            linha.addView(n, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1));
            TextView rem = new TextView(this);
            rem.setText("Remover");
            rem.setTextColor(Color.parseColor("#F87171"));
            rem.setTextSize(TypedValue.COMPLEX_UNIT_SP, 14);
            rem.setPadding(dp(12), dp(6), 0, dp(6));
            rem.setOnClickListener(new View.OnClickListener() {
                @Override public void onClick(View v) {
                    new android.app.AlertDialog.Builder(MainActivity.this)
                        .setTitle("Remover " + pc[1] + "?")
                        .setMessage("Esse PC não vai mais conseguir se conectar a este celular até parear de novo.")
                        .setPositiveButton("Remover", new android.content.DialogInterface.OnClickListener() {
                            @Override public void onClick(android.content.DialogInterface d, int w) { Pareamento.remover(MainActivity.this, pc[0]); mostrarPcs(); }
                        })
                        .setNegativeButton("Cancelar", null)
                        .show();
                }
            });
            linha.addView(rem);
            listaPcs.addView(linha);
        }
    }

    private Button botao(String texto) {
        Button b = new Button(this);
        b.setText(texto);
        b.setAllCaps(false);
        b.setTextColor(Color.parseColor("#0D0F14"));
        GradientDrawable g = new GradientDrawable();
        g.setColor(Color.parseColor("#38BDF8"));
        g.setCornerRadius(dp(8));
        b.setBackground(g);
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, dp(44));
        lp.topMargin = dp(14);
        b.setLayoutParams(lp);
        return b;
    }

    @Override
    protected void onPause() {
        ativo = false;
        handler.removeCallbacks(atualizar);
        super.onPause();
    }

    private LinearLayout criarCartao() {
        LinearLayout c = new LinearLayout(this);
        c.setOrientation(LinearLayout.VERTICAL);
        int p = dp(16);
        c.setPadding(p, p, p, p);
        GradientDrawable gd = new GradientDrawable();
        gd.setColor(Color.parseColor("#141821"));
        gd.setCornerRadius(dp(12));
        gd.setStroke(dp(1), Color.parseColor("#262E40"));
        c.setBackground(gd);
        return c;
    }

    private int dp(int v) {
        return Math.round(TypedValue.applyDimension(
            TypedValue.COMPLEX_UNIT_DIP, v, getResources().getDisplayMetrics()));
    }

    private static boolean testarMotor() {
        Socket s = null;
        try {
            s = new Socket("127.0.0.1", 47911);
            s.setSoTimeout(400);
            s.getOutputStream().write("PING\n".getBytes("UTF-8"));
            return true;
        } catch (Throwable t) {
            return false;
        } finally {
            if (s != null) try { s.close(); } catch (Throwable ignored) {}
        }
    }

    private String obterIp() {
        try {
            WifiManager wm = (WifiManager) getApplicationContext().getSystemService(WIFI_SERVICE);
            if (wm != null) {
                WifiInfo wi = wm.getConnectionInfo();
                int ip = wi != null ? wi.getIpAddress() : 0;
                if (ip != 0) {
                    return (ip & 0xff) + "." + ((ip >> 8) & 0xff) + "." + ((ip >> 16) & 0xff) + "." + ((ip >> 24) & 0xff);
                }
            }
        } catch (Throwable ignored) {}
        return "USB / 127.0.0.1";
    }
}
