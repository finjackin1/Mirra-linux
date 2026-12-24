package com.finjackin.mirra.motor;

/** O sistema tirou a câmera da webcam (outro app ou o desbloqueio por rosto têm prioridade): espera ela ficar livre e liga
 *  de novo, sem brigar por ela. Fonte: developer.android.com CameraDevice.StateCallback.onDisconnected e
 *  CameraManager.AvailabilityCallback. Só decide; quem mexe na câmera é a Webcam. Tudo na thread da câmera. */
final class Religar {
    interface Camera {
        void abrir() throws Exception;
        void depois(Runnable r, long ms);
        void vigiar(boolean liga); // ao ligar, o sistema já diz se a câmera está livre
        long agora();
    }
    private final Camera cam;
    private boolean caida, livre, abrindo, marcado;
    private int falhas;
    private long ligadaEm;

    Religar(Camera cam) { this.cam = cam; }

    boolean caida() { return caida; }

    /** A câmera caiu, ou a tentativa de abrir não deu certo. */
    void caiu() {
        if (!caida) {
            caida = true; livre = false;
            falhas = ligadaEm != 0 && cam.agora() - ligadaEm < 5000 ? falhas + 1 : 0;
            abrindo = false;
            cam.vigiar(true);
        } else if (abrindo) { abrindo = false; falhas++; marcar(); }
    }

    void livre(boolean sim) {
        livre = sim;
        if (sim && caida) marcar();
    }

    void abriu() {
        ligadaEm = cam.agora();
        if (!caida) return;
        caida = false; abrindo = false;
        cam.vigiar(false);
    }

    void parar() { if (caida) cam.vigiar(false); caida = false; }

    private void marcar() {
        if (marcado) return;
        marcado = true;
        cam.depois(new Runnable() { @Override public void run() { tentar(); } }, Math.min(5000, 400 + 600L * falhas));
    }

    private void tentar() {
        marcado = false;
        if (!caida || !livre || abrindo) return;
        abrindo = true;
        try { cam.abrir(); } catch (Throwable t) { caiu(); }
    }
}
