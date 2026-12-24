package android.media;

/** Só para compilar (API de sistema escondida do android.jar público). Não vai para o .dex: no celular vale a classe real. */
public final class AudioFocusInfo {
    public AudioAttributes getAttributes() { throw new RuntimeException("stub"); }
    public int getClientUid() { throw new RuntimeException("stub"); }
    public String getClientId() { throw new RuntimeException("stub"); }
    public String getPackageName() { throw new RuntimeException("stub"); }
    public int getGainRequest() { throw new RuntimeException("stub"); }
    public int getLossReceived() { throw new RuntimeException("stub"); }
    public int getFlags() { throw new RuntimeException("stub"); }
}
