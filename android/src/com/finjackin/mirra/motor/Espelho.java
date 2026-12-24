package com.finjackin.mirra.motor;

import android.hardware.display.VirtualDisplay;
import android.os.Build;
import android.os.IBinder;
import android.view.Surface;

import java.lang.reflect.Method;

/**
 * Espelhamento da tela inteira do celular (tela física, displayId 0). Igual ao scrcpy (fontes: Genymobile/scrcpy
 * server/.../video/ScreenCapture.java, wrappers/DisplayManager.java, wrappers/SurfaceControl.java,
 * wrappers/DisplayControl.java, device/Device.java#setDisplayPower):
 * - tela espelho: método estático oculto DisplayManager.createVirtualDisplay(nome, w, h, displayIdEspelhado, surface);
 * - apagar a tela física sem desligar a imagem: SurfaceControl.setDisplayPowerMode(token, 0 = OFF / 2 = NORMAL) em cada
 *   tela física; tokens por SurfaceControl.getPhysicalDisplayIds/Token ou, no Android 14+ sem eles,
 *   com.android.server.display.DisplayControl (services.jar via ClassLoaderFactory + libandroid_servers).
 *   O botão de ligar do celular acende de novo (o sistema volta ao modo normal).
 */
final class Espelho {
    private Espelho() {}

    static VirtualDisplay criar(String nome, int w, int h, Surface surface) throws Exception {
        Method m = android.hardware.display.DisplayManager.class.getMethod("createVirtualDisplay",
                String.class, int.class, int.class, int.class, Surface.class);
        return (VirtualDisplay) m.invoke(null, nome, w, h, 0, surface);
    }

    /** {largura, altura, rotação} lógicas da tela física agora. */
    static int[] telaFisica() {
        try {
            android.hardware.display.DisplayManager dm = (android.hardware.display.DisplayManager)
                    MotorMain.sysCtx.getSystemService(android.content.Context.DISPLAY_SERVICE);
            android.view.Display d = dm.getDisplay(0);
            android.graphics.Point p = new android.graphics.Point();
            d.getRealSize(p);
            return new int[]{p.x, p.y, d.getRotation()};
        } catch (Throwable t) { return null; }
    }

    private static Class<?> classeDisplayControl;

    private static Class<?> displayControl() throws Exception {
        if (classeDisplayControl != null) return classeDisplayControl;
        Class<?> fab = Class.forName("com.android.internal.os.ClassLoaderFactory");
        Method criar = fab.getDeclaredMethod("createClassLoader", String.class, String.class, String.class,
                ClassLoader.class, int.class, boolean.class, String.class);
        String cp = android.system.Os.getenv("SYSTEMSERVERCLASSPATH");
        ClassLoader cl = (ClassLoader) criar.invoke(null, cp, null, null, ClassLoader.getSystemClassLoader(), 0, true, null);
        Class<?> c = cl.loadClass("com.android.server.display.DisplayControl");
        Method carregar = Runtime.class.getDeclaredMethod("loadLibrary0", Class.class, String.class);
        carregar.setAccessible(true);
        carregar.invoke(Runtime.getRuntime(), c, "android_servers");
        classeDisplayControl = c;
        return c;
    }

    /** Liga (true) ou apaga (false) o painel de todas as telas físicas; a imagem continua sendo gerada. */
    static boolean ligarTelaFisica(boolean ligada) {
        int modo = ligada ? 2 : 0;
        try {
            Class<?> sc = Class.forName("android.view.SurfaceControl");
            Method power = sc.getMethod("setDisplayPowerMode", IBinder.class, int.class);
            Class<?> fonte = sc;
            Method ids;
            try { ids = sc.getMethod("getPhysicalDisplayIds"); }
            catch (NoSuchMethodException e) {
                if (Build.VERSION.SDK_INT < 34) throw e;
                fonte = displayControl();
                ids = fonte.getMethod("getPhysicalDisplayIds");
            }
            Method token = fonte.getMethod("getPhysicalDisplayToken", long.class);
            long[] lista = (long[]) ids.invoke(null);
            boolean ok = lista != null && lista.length > 0;
            if (lista != null) for (long id : lista) {
                IBinder t = (IBinder) token.invoke(null, id);
                if (t == null) { ok = false; continue; }
                power.invoke(null, t, modo);
            }
            MotorMain.log("espelho: tela fisica " + (ligada ? "acesa" : "apagada") + " (" + (lista == null ? 0 : lista.length) + " telas, " + (fonte == sc ? "SurfaceControl" : "DisplayControl") + ")");
            return ok;
        } catch (Throwable t) {
            MotorMain.log("espelho: nao deu para " + (ligada ? "acender" : "apagar") + " a tela fisica", t);
            return false;
        }
    }
}
