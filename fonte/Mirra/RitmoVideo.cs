using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Mirra;

/// <summary>
/// Ritmo do vídeo (buffer de oscilação adaptativo). Antes cada quadro aparecia na hora em que chegava e, numa rajada
/// do Wi-Fi, só o mais novo era mostrado: a imagem parava e depois pulava (travadas o tempo todo). Agora cada quadro
/// aparece no ritmo em que o celular o gerou (pts), atrasado por uma folga pequena que cobre as oscilações da rede:
/// sobe na hora quando os quadros começam a chegar atrasados e desce devagar (10 ms/s) quando a rede melhora
/// (mesma ideia dos buffers de oscilação do WebRTC/NetEQ e do "frame pacing" do Moonlight). Só quadros que chegam
/// atrasados além da folga máxima ainda são pulados (para não acumular atraso).
/// </summary>
sealed class RitmoVideo
{
    const double FOLGA_MIN_US = 3_000, FOLGA_MAX_US = 125_000, MARGEM_US = 2_000;
    const double RESERVA_US = 35_000;        // escolha dele (22/nov): +35 ms fixos cobrem os 1ºs quadros grandes de uma rolagem (Wi-Fi duplo)
    const double DESCIDA_US_POR_S = 10_000;   // folga desce no máximo 10 ms por segundo
    const double SUBIDA_BASE_POR_S = 1_000;   // base sobe 1 ms/s (relógios diferentes e rede que ficou mais lenta)
    const long JANELA_US = 3_000_000;         // folga = 98% dos atrasos dos últimos 3 s
    static readonly double UsPorTick = 1e6 / Stopwatch.Frequency;

    double baseUs = double.NaN;               // menor (chegada - pts) já visto: o quadro que chegou "mais rápido"
    double folgaUs = 8_000;
    long ultimoUs;
    readonly Queue<(long t, double atraso)> atrasos = new();
    double[] ordem = new double[512];

    // Estatística (log a cada 30 s)
    public int Quadros, Atrasados, Pulados;
    public double MaiorAtrasoMs;
    long ultimaChegadaUs, ultimoPtsUs; public double MaiorBuracoMs, MaiorIntervaloPtsMs;

    /// <summary>Ligação trocada (cabo/Wi-Fi): o atraso da rede mudou, a base é medida de novo.</summary>
    public volatile bool Recomecar;

    public static long AgoraUs() => (long)(Stopwatch.GetTimestamp() * UsPorTick);
    public double FolgaMs => folgaUs / 1000;

    /// <summary>Registra a chegada do quadro e devolve quando ele deve aparecer (µs no relógio do PC).</summary>
    public long Horario(long ptsUs, long chegadaUs)
    {
        Quadros++;
        if (ultimaChegadaUs != 0) MaiorBuracoMs = Math.Max(MaiorBuracoMs, (chegadaUs - ultimaChegadaUs) / 1000.0);
        ultimaChegadaUs = chegadaUs;
        if (ultimoPtsUs != 0) MaiorIntervaloPtsMs = Math.Max(MaiorIntervaloPtsMs, (ptsUs - ultimoPtsUs) / 1000.0);
        ultimoPtsUs = ptsUs;

        double d = chegadaUs - ptsUs;
        double dt = double.IsNaN(baseUs) ? 0 : Math.Max(0, chegadaUs - ultimoUs);
        if (Recomecar || double.IsNaN(baseUs) || Math.Abs(d - baseUs) > 2_000_000) { Recomecar = false; baseUs = d; atrasos.Clear(); } // começo, ligação nova ou relógio do celular pulou
        else baseUs = Math.Min(d, baseUs + dt * SUBIDA_BASE_POR_S / 1e6);
        ultimoUs = chegadaUs;

        double atraso = d - baseUs;
        atrasos.Enqueue((chegadaUs, atraso));
        while (atrasos.Count > 0 && atrasos.Peek().t < chegadaUs - JANELA_US) atrasos.Dequeue();
        int n = atrasos.Count;
        if (ordem.Length < n) ordem = new double[n * 2];
        int i = 0;
        foreach (var a in atrasos) ordem[i++] = a.atraso;
        Array.Sort(ordem, 0, n);
        double p98 = ordem[Math.Min(n - 1, (int)(n * 0.98))];
        double alvo = Math.Clamp(p98 + MARGEM_US + RESERVA_US, FOLGA_MIN_US, FOLGA_MAX_US);
        if (alvo > folgaUs) folgaUs = alvo;
        else folgaUs = Math.Max(alvo, folgaUs - dt * DESCIDA_US_POR_S / 1e6);

        long horario = (long)(ptsUs + baseUs + folgaUs);
        if (chegadaUs > horario) { Atrasados++; MaiorAtrasoMs = Math.Max(MaiorAtrasoMs, (chegadaUs - horario) / 1000.0); }
        return horario;
    }

    /// <summary>Quando um quadro ainda na fila deveria aparecer (sem registrar).</summary>
    public long Previsto(long ptsUs) => double.IsNaN(baseUs) ? 0 : (long)(ptsUs + baseUs + folgaUs);

    public void ZerarEstatistica() { Quadros = Atrasados = Pulados = 0; MaiorAtrasoMs = MaiorBuracoMs = MaiorIntervaloPtsMs = 0; }
}

/// <summary>Espera precisa (nanosleep; Thread.Sleep só conta milissegundos inteiros).</summary>
sealed class EsperaPrecisa : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] struct Tempo { public long S, Ns; }
    [DllImport("libc")] static extern int nanosleep(in Tempo t, IntPtr resto);

    /// <summary>Espera até o instante (µs de RitmoVideo.AgoraUs), no máximo maxMs.</summary>
    public void Ate(long instanteUs, int maxMs)
    {
        long falta = Math.Min(instanteUs - RitmoVideo.AgoraUs(), maxMs * 1000L);
        if (falta <= 300) return;
        nanosleep(new Tempo { S = falta / 1_000_000, Ns = falta % 1_000_000 * 1000 }, IntPtr.Zero);
    }
    public void Dispose() { }
}
