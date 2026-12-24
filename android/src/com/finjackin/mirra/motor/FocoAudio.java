package com.finjackin.mirra.motor;

import android.content.Context;
import android.media.AudioAttributes;
import android.media.AudioFocusInfo;
import android.media.AudioManager;
import android.media.audiopolicy.AudioPolicy;
import android.os.HandlerThread;
import android.os.Looper;

import java.lang.reflect.Method;
import java.util.ArrayList;
import java.util.HashMap;

/**
 * Foco de áudio em duas zonas: PC (apps abertos em janela do Mirra com som no PC) e celular (o resto).
 *
 * O Android tem UM foco de áudio por aparelho: um app de vídeo aberto no celular pede foco e o app que está na janela
 * do PC perde e pausa. Enquanto houver app com som no PC, o motor registra uma política de foco externa (a mesma API
 * de sistema que o Android Automotive usa para zonas de áudio: AudioPolicy com setIsAudioFocusPolicy) e decide no
 * lugar do sistema: todo pedido é aceito, e as perdas só vão para quem está na mesma zona. Toque de chamada e
 * ligação valem para as duas zonas. Dentro de cada zona segue a regra do próprio aparelho (com "multi audio focus"
 * ligado, como no Samsung, pedidos GAIN convivem; só os temporários tiram o foco dos outros).
 *
 * Limites (do AOSP): quem já tinha foco antes do registro fica fora do nosso controle até pedir de novo; se o motor
 * morrer o sistema desfaz a política sozinho (morte do binder) e volta a regra normal.
 */
final class FocoAudio {
    private static final int CELULAR = 0, PC = 1;
    private static final Object trava = new Object();
    private static final HashMap<Integer, Integer> uidsPc = new HashMap<>(); // uid -> sessões com som no PC
    @SuppressWarnings("unchecked")
    private static final ArrayList<Item>[] pilhas = new ArrayList[]{new ArrayList<Item>(), new ArrayList<Item>()};
    private static Object politica; // android.media.audiopolicy.AudioPolicy
    private static HandlerThread fio;
    private static AudioManager am;
    private static Method mResultado, mDespachar;
    private static boolean multiFoco;

    private static final class Item {
        final AudioFocusInfo afi;
        int perda; // 0 = com foco; -2/-3 = perda temporária (perda definitiva sai da pilha)
        Item(AudioFocusInfo afi) { this.afi = afi; }
    }

    /** Sessão com som no PC começou (regra de som por UID registrada). */
    static void entrar(int uid) {
        synchronized (trava) {
            Integer n = uidsPc.get(uid);
            uidsPc.put(uid, n == null ? 1 : n + 1);
            if (politica == null) registrar();
            // Se esse app estava na zona do celular, passa para a do PC (sem avisar ninguém)
            for (int i = pilhas[CELULAR].size() - 1; i >= 0; i--) {
                Item it = pilhas[CELULAR].get(i);
                if (it.afi.getClientUid() == uid && !global(it.afi)) { pilhas[CELULAR].remove(i); pilhas[PC].add(0, it); }
            }
        }
    }

    /** Sessão com som no PC acabou: o app volta para a zona do celular; sem nenhuma, a política sai. */
    static void sair(int uid) {
        synchronized (trava) {
            Integer n = uidsPc.get(uid);
            if (n == null) return;
            if (n > 1) { uidsPc.put(uid, n - 1); return; }
            uidsPc.remove(uid);
            for (int i = pilhas[PC].size() - 1; i >= 0; i--) {
                Item it = pilhas[PC].get(i);
                if (it.afi.getClientUid() == uid && !global(it.afi)) { pilhas[PC].remove(i); pilhas[CELULAR].add(0, it); }
            }
            if (uidsPc.isEmpty()) desregistrar();
        }
    }

    private static void registrar() {
        try {
            Context ctx = MotorMain.contextoShell();
            am = (AudioManager) ctx.getSystemService(Context.AUDIO_SERVICE);
            mResultado = AudioManager.class.getMethod("setFocusRequestResult", AudioFocusInfo.class, int.class, AudioPolicy.class);
            mDespachar = AudioManager.class.getMethod("dispatchAudioFocusChange", AudioFocusInfo.class, int.class, AudioPolicy.class);
            try { multiFoco = "1".equals(MotorMain.rodar("settings", "get", "system", "multi_audio_focus_enabled").trim()); }
            catch (Throwable t) { multiFoco = false; }
            fio = new HandlerThread("Mirra-Foco", android.os.Process.THREAD_PRIORITY_URGENT_AUDIO);
            fio.start();
            Class<?> cPolB = Class.forName("android.media.audiopolicy.AudioPolicy$Builder");
            Object pb = cPolB.getConstructor(Context.class).newInstance(ctx);
            cPolB.getMethod("setLooper", Looper.class).invoke(pb, fio.getLooper());
            cPolB.getMethod("setAudioPolicyFocusListener", AudioPolicy.AudioPolicyFocusListener.class).invoke(pb, new Ouvinte());
            cPolB.getMethod("setIsAudioFocusPolicy", boolean.class).invoke(pb, true);
            Object pol = cPolB.getMethod("build").invoke(pb);
            Method reg = AudioManager.class.getDeclaredMethod("registerAudioPolicyStatic", AudioPolicy.class);
            reg.setAccessible(true);
            int r = (Integer) reg.invoke(null, pol);
            if (r != 0) { MotorMain.log("foco: registro recusado " + r); encerrarFio(); return; }
            politica = pol;
            pilhas[CELULAR].clear();
            pilhas[PC].clear();
            MotorMain.log("foco: politica de 2 zonas ativa (multiFoco=" + multiFoco + ")");
        } catch (Throwable t) {
            MotorMain.log("foco: falhou ao registrar", t);
            encerrarFio();
        }
    }

    private static void desregistrar() {
        Object pol = politica;
        politica = null;
        pilhas[CELULAR].clear();
        pilhas[PC].clear();
        if (pol != null) {
            try {
                Method m = AudioManager.class.getDeclaredMethod("unregisterAudioPolicyAsyncStatic", AudioPolicy.class);
                m.setAccessible(true);
                m.invoke(null, pol);
                MotorMain.log("foco: politica removida");
            } catch (Throwable t) { MotorMain.log("foco: falhou ao remover", t); }
        }
        encerrarFio();
    }

    private static void encerrarFio() {
        if (fio != null) { fio.quitSafely(); fio = null; }
    }

    /** Toque de chamada e ligação valem para as duas zonas (o Android usa este id para eles). */
    private static boolean global(AudioFocusInfo afi) {
        if ("AudioFocus_For_Phone_Ring_And_Calls".equals(afi.getClientId())) return true;
        int uso = afi.getAttributes() != null ? afi.getAttributes().getUsage() : 0;
        return uso == AudioAttributes.USAGE_VOICE_COMMUNICATION || uso == AudioAttributes.USAGE_NOTIFICATION_RINGTONE;
    }

    private static int perdaPara(int ganho) {
        if (ganho == AudioManager.AUDIOFOCUS_GAIN) return AudioManager.AUDIOFOCUS_LOSS;
        if (ganho == AudioManager.AUDIOFOCUS_GAIN_TRANSIENT_MAY_DUCK) return AudioManager.AUDIOFOCUS_LOSS_TRANSIENT_CAN_DUCK;
        return AudioManager.AUDIOFOCUS_LOSS_TRANSIENT;
    }

    /** Perda nova somada à que o app já recebeu (só avisa se piorar). */
    private static int somar(int atual, int nova) {
        if (nova == AudioManager.AUDIOFOCUS_LOSS) return nova;
        if (nova == AudioManager.AUDIOFOCUS_LOSS_TRANSIENT)
            return (atual == 0 || atual == AudioManager.AUDIOFOCUS_LOSS_TRANSIENT_CAN_DUCK) ? nova : atual;
        return atual == 0 ? nova : atual;
    }

    private static void despachar(Item it, int mudanca) {
        try {
            mDespachar.invoke(am, it.afi, mudanca, politica);
            MotorMain.log("foco: " + it.afi.getPackageName() + " <- " + mudanca);
        } catch (Throwable t) { MotorMain.log("foco: despachar falhou", t); }
    }

    private static void pedido(AudioFocusInfo afi) {
        synchronized (trava) {
            if (politica == null) return;
            // 1º responde (o app fica esperando até 200 ms pela resposta da política)
            try { mResultado.invoke(am, afi, AudioManager.AUDIOFOCUS_REQUEST_GRANTED, politica); }
            catch (Throwable t) { MotorMain.log("foco: resposta falhou", t); }
            boolean glob = global(afi);
            int zona = uidsPc.containsKey(afi.getClientUid()) ? PC : CELULAR;
            int ganho = afi.getGainRequest();
            int perda = perdaPara(ganho);
            boolean convive = multiFoco && ganho == AudioManager.AUDIOFOCUS_GAIN && !glob;
            Item novo = new Item(afi);
            for (int z = 0; z < 2; z++) {
                if (!glob && z != zona) continue;
                ArrayList<Item> p = pilhas[z];
                tirar(p, afi.getClientId());
                if (!convive) {
                    for (int i = p.size() - 1; i >= 0; i--) {
                        Item it = p.get(i);
                        int nova = somar(it.perda, perda);
                        if (nova == it.perda) continue;
                        it.perda = nova;
                        if (nova == AudioManager.AUDIOFOCUS_LOSS) p.remove(i);
                        despachar(it, nova);
                    }
                }
                p.add(novo);
            }
            if (zona == PC || glob) MotorMain.log("foco: " + afi.getPackageName() + " pediu " + ganho + (glob ? " (ambas as zonas)" : " (zona PC)"));
        }
    }

    private static void abandono(AudioFocusInfo afi) {
        synchronized (trava) {
            if (politica == null) return;
            for (int z = 0; z < 2; z++) {
                ArrayList<Item> p = pilhas[z];
                int idx = tirar(p, afi.getClientId());
                if (idx < 0 || idx != p.size()) continue; // não era o topo: ninguém ganha nada
                // O topo saiu: quem tinha perdido temporariamente recebe o foco de volta (com multi foco, todos os GAIN
                // que conviviam até o primeiro pedido temporário).
                for (int i = p.size() - 1; i >= 0; i--) {
                    Item it = p.get(i);
                    if (it.perda != 0) { it.perda = 0; despachar(it, AudioManager.AUDIOFOCUS_GAIN); }
                    if (!multiFoco || it.afi.getGainRequest() != AudioManager.AUDIOFOCUS_GAIN) break;
                }
            }
        }
    }

    /** Tira da pilha o pedido desse cliente; devolve a posição (ou -1). */
    private static int tirar(ArrayList<Item> p, String id) {
        for (int i = 0; i < p.size(); i++) {
            if (id.equals(p.get(i).afi.getClientId())) { p.remove(i); return i; }
        }
        return -1;
    }

    private static final class Ouvinte extends AudioPolicy.AudioPolicyFocusListener {
        @Override public void onAudioFocusRequest(AudioFocusInfo afi, int requestResult) {
            try { pedido(afi); } catch (Throwable t) { MotorMain.log("foco: pedido falhou", t); }
        }
        @Override public void onAudioFocusAbandon(AudioFocusInfo afi) {
            try { abandono(afi); } catch (Throwable t) { MotorMain.log("foco: abandono falhou", t); }
        }
    }
}
