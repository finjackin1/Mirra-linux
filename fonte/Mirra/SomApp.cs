using System.Runtime.InteropServices;
using Mirra.Linux;

namespace Mirra;

/// <summary>Som do app no PC (PCM 48 kHz 16-bit estéreo, PipeWire) com reserva adaptativa contra oscilação do Wi-Fi
/// (ReservaSom, 40-200 ms). Cada janela = um item próprio no mixer do Plasma, com nome e ícone do app.</summary>
sealed unsafe class SomApp : IDisposable
{
    readonly ReservaSom reserva = new();
    readonly N.Som enche; int id; byte[] tmp = [];

    public SomApp(string pkg, string nome, string? icone)
    {
        enche = Encher;
        try
        {
            string png = AtalhosMenu.PngDoApp(pkg);
            id = N.mq_som_tocar(nome, File.Exists(png) ? png : "io.github.finjackin1.Mirra", AtalhosMenu.IdDoApp(pkg), enche);
            Base.Log(id != 0 ? $"som app {pkg}: item proprio \"{nome}\"" : "som app: sem PipeWire");
        }
        catch (Exception e) { Base.Log("som app: " + e.Message); }
    }

    void Encher(int _, short* b, int quadros)
    {
        int n = quadros * 4; if (tmp.Length < n) tmp = new byte[n * 2];
        reserva.Read(tmp, 0, n); Marshal.Copy(tmp, 0, (IntPtr)b, n);
    }

    public void EscreverPcm(byte[] pcm, int tam)
    {
        try { if (tam > 0) reserva.Escrever(pcm, tam); }
        catch { }
    }

    public void Dispose() { if (id != 0) { N.mq_som_parar(id); id = 0; } }

    /// <summary>Reserva adaptativa: começa em 40 ms (atraso mínimo); cada vez que esvazia (Wi-Fi oscilou) sobe 20 ms,
    /// até 200 ms; a cada 10 s sem esvaziar desce 10 ms. Excesso acima do alvo é tirado aos poucos tocando ~1% mais
    /// rápido (inaudível), sem jogar som fora; só acima de alvo + 250 ms descarta de uma vez.</summary>
    sealed class ReservaSom
    {
        const int BYTES_MS = 48000 * 4 / 1000;  // 192 bytes por ms
        const int ALVO_MIN = 40 * BYTES_MS, ALVO_MAX = 200 * BYTES_MS, PASSO_SOBE = 20 * BYTES_MS, PASSO_DESCE = 10 * BYTES_MS;
        readonly Anel anel = new(2000 * BYTES_MS);
        readonly object trava = new();
        readonly System.Diagnostics.Stopwatch semFalha = System.Diagnostics.Stopwatch.StartNew();
        readonly System.Diagnostics.Stopwatch desdeFalha = new();
        int alvo = ALVO_MIN;
        bool enchendo = true;
        byte[] temp = new byte[8192];

        public void Escrever(byte[] pcm, int tam)
        {
            lock (trava)
            {
                int limite = alvo + 250 * BYTES_MS;
                if (anel.Count + tam > limite) anel.Advance(Math.Min(anel.Count, (anel.Count + tam - alvo) & ~3));
                anel.Write(pcm, 0, tam);
            }
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            lock (trava)
            {
                count &= ~3;
                if (semFalha.ElapsedMilliseconds > 10_000 && alvo > ALVO_MIN)
                {
                    alvo = Math.Max(ALVO_MIN, alvo - PASSO_DESCE);
                    semFalha.Restart();
                }
                if (enchendo && anel.Count >= alvo)
                {
                    enchendo = false;
                    // Voltou logo (< 0,5 s): foi oscilação do Wi-Fi -> reserva maior. Pausa longa (app parou o som) não conta.
                    if (desdeFalha.IsRunning && desdeFalha.ElapsedMilliseconds < 500) { alvo = Math.Min(ALVO_MAX, alvo + PASSO_SOBE); semFalha.Restart(); }
                    desdeFalha.Reset();
                }
                int n = 0;
                if (!enchendo)
                {
                    int excesso = anel.Count - count - alvo;
                    int extra = excesso > 10 * BYTES_MS ? Math.Min(excesso, count / 100) & ~3 : 0;
                    if (extra >= 4 && anel.Count >= count + extra)
                    {   // ~1% mais rápido: lê count+extra e reamostra para count (vizinho mais próximo, quadro estéreo inteiro)
                        int lidos = count + extra;
                        if (temp.Length < lidos) temp = new byte[lidos * 2];
                        anel.Read(temp, 0, lidos);
                        int qOut = count / 4, qIn = lidos / 4;
                        for (int i = 0; i < qOut; i++)
                            Buffer.BlockCopy(temp, (int)((long)i * qIn / qOut) * 4, buffer, offset + i * 4, 4);
                        return count;
                    }
                    n = anel.Read(buffer, offset, Math.Min(count, anel.Count & ~3));
                    if (n < count)
                    {   // esvaziou: junta de novo antes de voltar a tocar (e mede quanto demorou)
                        enchendo = true;
                        desdeFalha.Restart();
                    }
                }
                if (n < count) Array.Clear(buffer, offset + n, count - n);
                return count;
            }
        }
    }

    sealed class Anel(int tam)
    {
        readonly byte[] b = new byte[tam]; int ini;
        public int Count { get; private set; }
        public void Advance(int n) { n = Math.Min(n, Count); ini = (ini + n) % b.Length; Count -= n; }
        public void Write(byte[] d, int o, int n)
        {
            n = Math.Min(n, b.Length - Count); int f = (ini + Count) % b.Length, a = Math.Min(n, b.Length - f);
            Buffer.BlockCopy(d, o, b, f, a); Buffer.BlockCopy(d, o + a, b, 0, n - a); Count += n;
        }
        public int Read(byte[] d, int o, int n)
        {
            n = Math.Min(n, Count); int a = Math.Min(n, b.Length - ini);
            Buffer.BlockCopy(b, ini, d, o, a); Buffer.BlockCopy(b, 0, d, o + a, n - a); Advance(n); return n;
        }
    }
}
