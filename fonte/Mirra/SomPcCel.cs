using System.Runtime.InteropServices;
using Mirra.Linux;
using System.Threading.Channels;

namespace Mirra;

/// <summary>Som do PC no celular: captura tudo o que o Windows toca, menos o próprio Mirra (senão o som do celular que
/// toca no PC voltaria ao celular), e manda PCM 48 kHz 16 bit estéreo ao motor ("SOMPC"). Enquanto ligado, as caixas do
/// PC ficam mudas (a captura por processo pega o som antes do mudo da saída) e voltam como estavam ao desligar.</summary>
sealed class SomPcCel : IDisposable
{
    readonly PonteAndroid ponte;
    readonly Func<bool> motorPronto, ligado, soCelular;
    readonly CancellationTokenSource cts = new();
    CancellationTokenSource? ctsConexao;
    static readonly string marcaMudo = Path.Combine(Base.Config, "sompc-mudo");

    public SomPcCel(PonteAndroid ponte, Func<bool> motorPronto, Func<bool> ligado, Func<bool> soCelular)
    {
        this.ponte = ponte; this.motorPronto = motorPronto; this.ligado = ligado; this.soCelular = soCelular;
        if (File.Exists(marcaMudo)) Desmutar(); // Mirra caiu com o PC mudo: devolve o som
        _ = Task.Run(LaçoAsync);
    }

    /// <summary>Chamado na hora em que ele mexe no botão ou no clique direito: cala/devolve o som do PC já, sem esperar
    /// o laço conectar ao celular (antes levava até ~1,5 s).</summary>
    public void Reavaliar()
    {
        if (!ligado()) { try { ctsConexao?.Cancel(); } catch { } _ = Task.Run(() => { if (File.Exists(marcaMudo)) Desmutar(); }); }
        else _ = Task.Run(() => { if (soCelular()) Mutar(); else if (File.Exists(marcaMudo)) Desmutar(); });
    }
    public void Cortar() { try { ctsConexao?.Cancel(); } catch { } }

    async Task LaçoAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            try
            {
                if (!motorPronto() || !ligado()) { await Task.Delay(400, cts.Token); continue; }
                using var cli = await ponte.ConectarMotorAsync(3000);
                if (cli == null) { await Task.Delay(3000, cts.Token); continue; }
                using var c = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                ctsConexao = c;
                var st = cli.GetStream();
                await st.WriteAsync("SOMPC\n"u8.ToArray(), c.Token);
                string? r = await LerLinhaAsync(st, c.Token).WaitAsync(TimeSpan.FromSeconds(6), c.Token);
                if (r != "OK") { Base.Log("som pc->cel: celular respondeu " + (r ?? "nada")); await Task.Delay(10000, cts.Token); continue; }
                // 10 ms por pedaço; até 200 ms na fila (rede travou: joga fora o mais velho em vez de atrasar)
                var fila = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(20) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
                Qos.Voz(cli.Client, "som pc->cel"); // marca de voz: o Wi-Fi (WMM) põe na fila mais rápida, se o Windows deixar
                int roteador = AcharRoteador();
                using var cap = new CapturaSemMirra(b => fila.Writer.TryWrite(b), roteador);
                WifiStreaming.Ligar(); // placa Wi-Fi do PC sem varredura/economia enquanto o som corre
                Base.Log($"som pc->cel: ligado ({(soCelular() ? "só no celular" : "celular e PC")}, " +
                    (roteador == 0 ? "tudo menos o Mirra" : "só a saída do roteador " + NomeProc(roteador)) + ")");
                long olhou = 0, olhouRot = Environment.TickCount64;
                try
                {
                    while (!c.IsCancellationRequested && ligado() && motorPronto())
                    {
                        // só no celular: cala todas as saídas e cala de novo se a tecla de volume desfizer o mudo
                        if (Environment.TickCount64 - olhou >= 1000) { olhou = Environment.TickCount64; if (soCelular()) Mutar(); else if (File.Exists(marcaMudo)) Desmutar(); }
                        // roteador abriu/fechou: recomeça a captura do jeito certo (senão volta o eco ou some o som)
                        if (Environment.TickCount64 - olhouRot >= 5000)
                        {
                            olhouRot = Environment.TickCount64;
                            int agora = AcharRoteador();
                            if (agora != roteador) { Base.Log("som pc->cel: roteador mudou, recomeçando"); break; }
                        }
                        using var espera = CancellationTokenSource.CreateLinkedTokenSource(c.Token);
                        espera.CancelAfter(1000); // olha a chave e o motor a cada 1 s mesmo sem som
                        byte[] b;
                        try { b = await fila.Reader.ReadAsync(espera.Token); }
                        catch (OperationCanceledException) when (!c.IsCancellationRequested) { continue; }
                        await st.WriteAsync(b, c.Token);
                    }
                }
                finally { WifiStreaming.Desligar(); if (File.Exists(marcaMudo) && !(ligado() && soCelular())) Desmutar(); }
                Base.Log("som pc->cel: desligado");
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { break; }
            catch (Exception e) { Base.Log("som pc->cel: " + e.Message); try { await Task.Delay(3000, cts.Token); } catch { break; } }
            finally { ctsConexao = null; }
        }
    }

    static async Task<string?> LerLinhaAsync(Stream st, CancellationToken ct)
    {
        var sb = new System.Text.StringBuilder();
        var um = new byte[1];
        while (await st.ReadAsync(um, ct) == 1) { if (um[0] == '\n') return sb.ToString().Trim(); sb.Append((char)um[0]); }
        return null;
    }

    /// <summary>Cala todas as saídas de som ativas (não só a padrão: um app pode tocar em outra). Guarda no arquivo
    /// quais fomos nós que calamos, para devolver só essas (e devolver mesmo se o Mirra cair).</summary>
    static bool Mutar() => NoMta(MutarAqui);
    static void Desmutar() => NoMta(() => { DesmutarAqui(); return true; });

    // o som do Windows (COM) só aceita a thread MTA; o Cancel() da Central pode rodar o fim do laço na thread da tela
    // um por vez: o botão (Reavaliar) e o laço podem calar/devolver ao mesmo tempo e brigar pela marca
    static readonly object travaMudo = new();
    static bool NoMta(Func<bool> f) { lock (travaMudo) return f(); }

    // o eco do "roteador de som" do Windows não existe aqui: a captura pega cada app direto, antes de qualquer efeito
    static int AcharRoteador() => 0;

    static string NomeProc(int pid) { try { return System.Diagnostics.Process.GetProcessById(pid).ProcessName; } catch { return pid.ToString(); } }

    static bool MutarAqui()
    {
        try
        {
            var nossas = new HashSet<string>(File.Exists(marcaMudo) ? File.ReadAllLines(marcaMudo) : []);
            bool mudou = false;

            foreach (var sa in SomLinux.Ativas())
            {
                // cabo virtual não vai às caixas; calar ele pode calar o que o roteador lê (e o celular)
                if (sa.Mudo) continue; // já muda: ou é nossa, ou ele calou antes (não mexe)
                nossas.Add(sa.Id); mudou = true;
                File.WriteAllLines(marcaMudo, nossas);
                Base.Log($"som pc->cel: calou \"{sa.Nome}\" (mudo agora: {SomLinux.Mudo(sa.Id, true)})");
            }
            return mudou;
        }
        catch (Exception e) { Base.Log("som pc->cel: mudo: " + e); return false; }
    }

    static void DesmutarAqui()
    {
        try
        {
            var nossas = File.Exists(marcaMudo) ? File.ReadAllLines(marcaMudo) : [];
            var falhou = new List<string>();
            foreach (var id in nossas)
            {
                if (id.Length < 4) continue; // marca antiga ("1"): era a padrão
                try { if (SomLinux.Mudo(id, false)) throw new Exception("continuou mudo"); }
                catch (Exception e) { falhou.Add(id); Base.Log("som pc->cel: desmudo " + id + ": " + e.Message); }
            }
            // só devolvemos as que nós calamos (as que ele já tinha calado ficam como estavam); a que falhou fica na
            // marca e é tentada de novo na próxima vez que o Mirra abrir
            if (falhou.Count == 0) File.Delete(marcaMudo); else File.WriteAllLines(marcaMudo, falhou);
        }
        catch (Exception e) { Base.Log("som pc->cel: desmudo: " + e); }
    }

    // saindo do Mirra: devolve o som do PC já (o laço pode não chegar ao finally antes do processo acabar)
    public void Dispose() { cts.Cancel(); if (File.Exists(marcaMudo)) Desmutar(); }

    /// <summary>Teste sem celular: escuta por N segundos o que o PC toca (sem mexer no volume) e grava o pico em arquivo.</summary>
    public static int Testar(string arquivo, int segundos = 3)
    {
        long amostras = 0; int pico = 0;
        using (new CapturaSemMirra(b =>
        {
            for (int i = 0; i + 1 < b.Length; i += 2) { int v = Math.Abs((int)BitConverter.ToInt16(b, i)); if (v > pico) pico = v; }
            Interlocked.Add(ref amostras, b.Length / 4);
        })) Thread.Sleep(segundos * 1000);
        File.WriteAllText(arquivo, $"quadros={amostras} pico={pico}");
        return 0;
    }

    /// <summary>Tudo o que os programas tocam, menos o próprio Mirra (PipeWire).</summary>
    sealed unsafe class CapturaSemMirra : IDisposable
    {
        readonly N.Som chega;
        public CapturaSemMirra(Action<byte[]> aoDados, int soDeste = 0)
        {
            chega = (_, p, n) => { if (n <= 0) return; var b = new byte[n * 4]; Marshal.Copy((IntPtr)p, b, 0, b.Length); aoDados(b); };
            if (N.mq_som_pc(chega, soDeste) == 0) throw new InvalidOperationException("PipeWire não deixou escutar");
        }
        public void Dispose() => N.mq_som_pc_parar();
    }
}
