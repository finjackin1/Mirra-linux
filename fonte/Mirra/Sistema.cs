using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Mirra.Linux;

namespace Mirra;

/// <summary>Marca de voz (DSCP EF) nos pacotes que saem do PC: o Wi-Fi (WMM) manda na fila de voz.</summary>
static class Qos
{
    public static void Voz(Socket s, string quem)
    {
        try { s.SetRawSocketOption(0 /*IPPROTO_IP*/, 1 /*IP_TOS*/, BitConverter.GetBytes(0xB8)); Base.Log($"qos {quem}: voz"); }
        catch (Exception e) { Base.Log($"qos {quem}: {e.Message}"); }
    }
    /// <summary>Confirma cada pacote na hora (mesmo papel do SIO_TCP_SET_ACK_FREQUENCY = 1 do Windows).</summary>
    public static void AckRapido(Socket s) { try { s.SetRawSocketOption(6 /*IPPROTO_TCP*/, 12 /*TCP_QUICKACK*/, BitConverter.GetBytes(1)); } catch { } }
}

/// <summary>No Windows desliga a busca de redes durante a transmissão; aqui o NetworkManager não deixa um programa comum fazer isso.</summary>
static class WifiStreaming { public static void Ligar() { } public static void Desligar() { } }

/// <summary>Menu do clique direito: quem desenha é o Plasma; aqui já chega o "Sair do Mirra" escolhido.</summary>
static class BandejaMenu { public static void Mostrar(NotifyIcon icone, Control dono, Action sair) => sair(); }

/// <summary>Roda do mouse sobre o ícone da bandeja: para cima = conectar, para baixo = desconectar.</summary>
sealed class RodaBandeja : IDisposable
{
    long ultimo;
    public RodaBandeja(NotifyIcon icone, Control ui, Action<bool> aoRodar) => icone.Roda += cima =>
    {
        long agora = Environment.TickCount64;
        if (agora - ultimo <= 800) return; // uma volta da roda manda vários avisos
        ultimo = agora; aoRodar(cima);
    };
    public bool Area(out Rectangle r) { r = default; return false; }
    public string Motivo() => "no Linux quem sabe é o painel";
    public void Dispose() { }
}

/// <summary>Traz uma janela para a frente. No Wayland só vale com a permissão do clique (ficha de ativação), que chega pelo atalho,
/// pela bandeja ou pela notificação.</summary>
static class Frente
{
    public static void Trazer(Form f)
    {
        try
        {
            if (f.IsDisposed || !f.IsHandleCreated) return;
            if (f.WindowState == FormWindowState.Minimized) f.WindowState = FormWindowState.Normal;
            f.Activate();
        }
        catch (Exception e) { Base.Log("frente: " + e.Message); }
    }
}

/// <summary>Atalho de teclado global (Alt+Shift+M) que abre/fecha a Central, registrado no ambiente (KGlobalAccel no Plasma; AtalhosSistema nos outros).</summary>
sealed class AtalhoGlobal : IDisposable
{
    public const uint ModPadrao = 1 | 4, VkPadrao = 0x4D;
    public const string NomePadrao = "Alt+Shift+M";
    public uint Mod { get; private set; } = ModPadrao;
    public uint Vk { get; private set; } = VkPadrao;
    public string Nome { get; private set; } = NomePadrao;
    readonly Action acao;
    bool registrado;

    public AtalhoGlobal(Action acao, string id = "central", string titulo = "Abrir a Central do Mirra") { this.acao = acao; this.id = id; this.titulo = titulo; Ui.Atalho += Apertou; }
    void Apertou(string n) { if (n == id) Ui.ComCursor(() => { try { acao(); } catch (Exception e) { Base.Log("atalho: " + e.Message); } }); }
    /// <summary>Este ambiente não deixa programas criarem atalhos (o comando --atalho continua valendo).</summary>
    public static bool SemSuporte => Mirra.Linux.AtalhosSistema.SemSuporte;
    readonly string id, titulo; // cada atalho com o seu nome no Plasma (nome igual = um apaga o outro)
    bool Por(string t) => Mirra.Linux.AtalhosSistema.Vale ? Mirra.Linux.AtalhosSistema.Por(id, titulo, t) : N.mq_atalho(id, titulo, t) != 0;

    public void Ligar(bool ligar)
    {
        if (ligar == registrado) return;
        if (ligar)
        {
            string t = Teclas.Qt(Mod, Vk);
            registrado = t != "" && Por(t);
            Base.Log("atalho: " + Nome + (registrado ? " ligado" : SemSuporte ? " sem suporte neste ambiente" : " ocupado por outro programa"));
        }
        else { Por(""); registrado = false; Base.Log("atalho: desligado"); }
    }

    /// <summary>Troca a combinação. Se a nova estiver ocupada, volta à anterior e devolve false.</summary>
    public bool Trocar(uint mod, uint vk, string nome, bool ligada)
    {
        uint m0 = Mod, v0 = Vk; string n0 = Nome; bool estava = registrado;
        if (registrado) { Por(""); registrado = false; }
        Mod = mod; Vk = vk; Nome = nome;
        if (!ligada) return true;
        Ligar(true);
        if (registrado) return true;
        Mod = m0; Vk = v0; Nome = n0;
        if (estava) Ligar(true);
        return false;
    }
    public void Dispose() { Ui.Atalho -= Apertou; if (registrado) Por(""); registrado = false; }
}

/// <summary>Thread própria com fila; o que vem depois de um await volta para ela.</summary>
sealed class FilaPropria : SynchronizationContext
{
    readonly System.Collections.Concurrent.BlockingCollection<Action> fila = new();
    public FilaPropria(string nome) => new Thread(() =>
    {
        SetSynchronizationContext(this);
        foreach (var a in fila.GetConsumingEnumerable()) try { a(); } catch (Exception e) { Base.Log(nome + ": " + e.Message); }
    }) { IsBackground = true, Name = nome }.Start();
    public void Na(Action a) { try { fila.Add(a); } catch { } }
    public override void Post(SendOrPostCallback d, object? s) => Na(() => d(s));
    public void Fim() => fila.CompleteAdding();
}

/// <summary>Volumes e mudo pelo servidor de som (pactl, que fala com o PipeWire).</summary>
static class SomLinux
{
    static string Pactl(params string[] a)
    {
        var i = new ProcessStartInfo("pactl") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        i.Environment["LC_ALL"] = "C.UTF-8"; foreach (var x in a) i.ArgumentList.Add(x);
        using var p = Process.Start(i)!; _ = p.StandardError.ReadToEndAsync(); string s = p.StandardOutput.ReadToEnd();
        if (!p.WaitForExit(4000)) { p.Kill(); throw new TimeoutException("pactl"); }
        if (p.ExitCode != 0) throw new InvalidOperationException("pactl " + a[0] + " saiu com " + p.ExitCode);
        return s;
    }
    public record Saida(string Id, string Nome, bool Mudo);
    static string? Prop(JsonElement e, string k) => e.TryGetProperty("properties", out var p) && p.TryGetProperty(k, out var v) ? v.GetString() : null;

    /// <summary>Saídas de verdade (caixa, fone, monitor, Bluetooth); as virtuais ficam de fora.</summary>
    public static List<Saida> Ativas()
    {
        using var d = JsonDocument.Parse(Pactl("-f", "json", "list", "sinks")); var r = new List<Saida>();
        foreach (var e in d.RootElement.EnumerateArray())
            if (Prop(e, "device.api") != null || Prop(e, "device.bus") != null) r.Add(new(e.GetProperty("name").GetString()!, e.GetProperty("description").GetString() ?? "?", e.GetProperty("mute").GetBoolean()));
        return r;
    }
    public static bool Mudo(string id, bool mudo) { Pactl("set-sink-mute", id, mudo ? "1" : "0"); return Ativas().Find(s => s.Id == id)?.Mudo ?? mudo; }

    static int Pai(int pid) { try { var s = File.ReadAllText($"/proc/{pid}/stat"); return int.Parse(s[(s.LastIndexOf(')') + 2)..].Split(' ')[1]); } catch { return 0; } }
    static bool Descende(int pid, int de) { for (int i = 0; pid > 1 && i < 12; i++, pid = Pai(pid)) if (pid == de) return true; return false; }
    static List<(int Idx, int Vol)> Fluxos(int pid)
    {
        var r = new List<(int, int)>(); if (pid <= 1) return r;
        using var d = JsonDocument.Parse(Pactl("-f", "json", "list", "sink-inputs"));
        foreach (var e in d.RootElement.EnumerateArray())
        {
            if (!int.TryParse(Prop(e, "application.process.id"), out int q) || !Descende(q, pid)) continue; // navegador: quem toca é um processo filho
            int v = 0; if (e.TryGetProperty("volume", out var vs)) foreach (var c in vs.EnumerateObject()) v = Math.Max(v, int.Parse(c.Value.GetProperty("value_percent").GetString()!.TrimEnd('%', ' ')));
            r.Add((e.GetProperty("index").GetInt32(), v));
        }
        return r;
    }
    /// <summary>Volume 0-100 do app no mixer, ou null se ele não está tocando nada.</summary>
    public static int? Ler(int pid) { try { var f = Fluxos(pid); return f.Count == 0 ? null : Math.Min(100, f.Max(x => x.Vol)); } catch (Exception e) { Base.Log("volume do app: " + e.Message); return null; } }
    public static bool Mudar(int pid, int vol) { try { var f = Fluxos(pid); foreach (var (i, _) in f) Pactl("set-sink-input-volume", i.ToString(), Math.Clamp(vol, 0, 100) + "%"); return f.Count > 0; } catch (Exception e) { Base.Log("volume do app: " + e.Message); return false; } }
}

/// <summary>
/// Grava a webcam em MP4 (H.264 + AAC). Vídeo: quadros NV12 da prévia (thread do vídeo), com o tempo de chegada.
/// Som (opcional): microfone padrão do PC.
/// </summary>
sealed unsafe class GravadorMp4 : IDisposable
{
    readonly object trava = new();
    IntPtr g; readonly int w, h; int mic; readonly N.Som? chega;
    readonly Stopwatch relogio = Stopwatch.StartNew();
    long ultimoV = -1; bool fechado;
    public string Arquivo { get; }
    public bool ComSom => mic != 0;

    public GravadorMp4(string arquivo, int w, int h, int fps, bool som)
    {
        Arquivo = arquivo; this.w = w; this.h = h;
        g = N.mq_grav_novo(arquivo, w, h, fps, som ? 1 : 0);
        if (g == IntPtr.Zero) throw new InvalidOperationException("não abriu o gravador");
        relogio.Restart();
        if (!som) return;
        chega = (_, b, n) => { lock (trava) if (!fechado) N.mq_grav_som(g, b, n); };
        mic = N.mq_som_microfone(chega);
        if (mic == 0) Base.Log("gravar: sem som");
    }

    /// <summary>Thread do vídeo: um quadro NV12 (pitch qualquer) com o tempo desde o começo.</summary>
    public void Quadro(byte* dados, int pitch, int altTex, int larg, int alt)
    {
        if (larg != w || alt != h) return;
        lock (trava)
        {
            if (fechado) return;
            long t = relogio.ElapsedTicks * 1_000_000L / Stopwatch.Frequency;
            if (ultimoV >= 0 && t - ultimoV < 10_000) return; // mais de 100 por segundo: pula
            ultimoV = t;
            N.mq_grav_video(g, dados, dados + (long)pitch * altTex, pitch, pitch, t);
        }
    }

    /// <summary>Fecha o arquivo. true = arquivo pronto.</summary>
    public bool Terminar()
    {
        if (mic != 0) { N.mq_som_parar(mic); mic = 0; } // fora da trava: espera a thread do som
        lock (trava) { if (fechado) return false; fechado = true; bool ok = N.mq_grav_fim(g) != 0; g = IntPtr.Zero; return ok; }
    }
    public void Dispose() { if (g != IntPtr.Zero) Terminar(); }

    /// <summary>Teste sem celular (--testar-gravador arq.mp4 [som]): 2 s de quadros 1920x1080 gerados.</summary>
    internal static int Testar(string arq, bool som)
    {
        const int W = 1920, H = 1080; var q = new byte[W * H * 3 / 2]; Array.Fill(q, (byte)128);
        using var g = new GravadorMp4(arq, W, H, 30, som);
        for (int i = 0; i < 60; i++)
        {
            for (int y = 0; y < H; y++) for (int x = 0; x < W; x += 4) q[y * W + x] = (byte)((x + i * 16) & 255);
            fixed (byte* d = q) g.Quadro(d, W, H, W, H);
            Thread.Sleep(33);
        }
        bool ok = g.Terminar(); Console.WriteLine($"som={g.ComSom} terminou={ok} tamanho={new FileInfo(arq).Length}"); return ok ? 0 : 1;
    }
}
