package com.finjackin.mirra;

import android.content.Context;
import android.net.nsd.NsdManager;
import android.net.nsd.NsdServiceInfo;

import java.net.InetAddress;
import java.net.NetworkInterface;
import java.util.ArrayDeque;
import java.util.Collections;

/**
 * Porta da Depuração sem fio deste celular (muda a cada vez que liga). O PC nem sempre acha pelo mDNS dele, então o app
 * procura o próprio anúncio "_adb-tls-connect._tcp" (como o Shizuku) e manda a porta no INFO ("adbtls"); o PC faz
 * "adb connect ip:porta" com a chave já autorizada pelo cabo e sobe o motor.
 */
final class AdbPorta {
    static volatile int porta;
    private static NsdManager nsd;
    private static final ArrayDeque<NsdServiceInfo> fila = new ArrayDeque<>();
    private static boolean resolvendo;

    static synchronized void iniciar(Context ctx) {
        if (nsd != null) return;
        try {
            nsd = (NsdManager) ctx.getApplicationContext().getSystemService(Context.NSD_SERVICE);
            nsd.discoverServices("_adb-tls-connect._tcp", NsdManager.PROTOCOL_DNS_SD, new NsdManager.DiscoveryListener() {
                @Override public void onServiceFound(NsdServiceInfo s) { resolver(s); }
                @Override public void onServiceLost(NsdServiceInfo s) { porta = 0; } // volta quando anunciar de novo
                @Override public void onDiscoveryStarted(String t) {}
                @Override public void onDiscoveryStopped(String t) {}
                @Override public void onStartDiscoveryFailed(String t, int e) { synchronized (AdbPorta.class) { nsd = null; } }
                @Override public void onStopDiscoveryFailed(String t, int e) {}
            });
        } catch (Throwable t) { nsd = null; }
    }

    /** O NsdManager resolve um por vez: o resto espera na fila. */
    private static synchronized void resolver(NsdServiceInfo s) {
        if (s != null) fila.add(s);
        if (resolvendo || fila.isEmpty() || nsd == null) return;
        resolvendo = true;
        try {
            nsd.resolveService(fila.poll(), new NsdManager.ResolveListener() {
                @Override public void onServiceResolved(NsdServiceInfo r) {
                    if (r.getHost() != null && meu(r.getHost())) porta = r.getPort();
                    proximo();
                }
                @Override public void onResolveFailed(NsdServiceInfo r, int e) { proximo(); }
            });
        } catch (Throwable t) { resolvendo = false; }
    }

    private static void proximo() {
        synchronized (AdbPorta.class) { resolvendo = false; }
        resolver(null);
    }

    /** Anúncio deste celular (outros celulares da rede também anunciam). */
    private static boolean meu(InetAddress a) {
        try {
            if (a.isLoopbackAddress()) return true;
            for (NetworkInterface ni : Collections.list(NetworkInterface.getNetworkInterfaces()))
                for (InetAddress x : Collections.list(ni.getInetAddresses()))
                    if (x.equals(a)) return true;
        } catch (Throwable ignored) {}
        return false;
    }
}
