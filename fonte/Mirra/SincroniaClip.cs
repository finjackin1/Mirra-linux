using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Mirra;

/// <summary>
/// Área de transferência PC ↔ celular pelo canal CLIP do motor, nos dois sentidos:
/// linha "T &lt;base64 utf-8&gt;" = texto, "I &lt;mime&gt; &lt;base64&gt;" = imagem (PNG/JPEG, até 12 MB).
/// PC: aviso de mudança da área de transferência do Plasma, sem ficar consultando.
/// Criar e usar na thread da interface.
/// </summary>
sealed class SincroniaClip : IDisposable
{
    const int MAX_CLIP = 512 * 1024;
    const int MAX_IMG = 12 * 1024 * 1024;
    readonly PonteAndroid ponte;
    readonly Func<bool> motorPronto;
    readonly Control ui;
    readonly CancellationTokenSource cts = new();
    readonly SemaphoreSlim travaEnvio = new(1, 1);
    volatile Stream? canal;
    volatile CancellationTokenSource? ctsConexao;

    /// <summary>Pessoa desconectou pelo ícone: derruba o canal aberto.</summary>
    public void Cortar() { try { ctsConexao?.Cancel(); } catch { } }
    volatile string? ultimo; // último texto trocado nos dois sentidos (evita eco)
    volatile string? ultimaImg; // sha1 da última imagem trocada
    long msColocou; // quando nós mesmos mudamos a área do PC (a mudança volta como WM_CLIPBOARDUPDATE)

    public SincroniaClip(PonteAndroid ponte, Control ui, Func<bool> motorPronto)
    {
        this.ponte = ponte;
        this.ui = ui;
        this.motorPronto = motorPronto;
        Mirra.Linux.Ui.Clip += AoMudar;
        _ = Task.Run(LaçoAsync);
    }

    void AoMudar(bool nosso) { if (!nosso) AoMudarNoPc(); }

    void AoMudarNoPc()
    {
        if (Environment.TickCount64 - Interlocked.Read(ref msColocou) < 400) return; // eco do que veio do celular
        for (int i = 0; i < 4; i++)
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    string txt = Clipboard.GetText();
                    if (string.IsNullOrEmpty(txt) || txt.Length > MAX_CLIP || txt == ultimo) return;
                    ultimo = txt;
                    _ = EnviarAsync("T " + Convert.ToBase64String(Encoding.UTF8.GetBytes(txt)));
                    Base.Log(canal != null ? $"clip: PC -> celular ({txt.Length} car.)" : "clip: texto copiado no PC, mas o canal com o celular está fechado");
                    return;
                }
                byte[]? png = LerImagemPng();
                if (png == null) return;
                if (png.Length > MAX_IMG) { Base.Log($"clip: imagem do PC grande demais ({png.Length / 1024} KB), não enviada"); return; }
                string h = Convert.ToHexString(SHA1.HashData(png));
                if (h == ultimaImg) return;
                ultimaImg = h;
                _ = EnviarAsync("I image/png " + Convert.ToBase64String(png));
                Base.Log($"clip: imagem PC -> celular ({png.Length / 1024} KB)");
                return;
            }
            catch (ExternalException) { Thread.Sleep(15); } // outro programa ainda está com a área aberta
        }
    }

    /// <summary>Imagem da área do PC em PNG: usa o formato "PNG" se o programa pôs (mantém transparência), senão o bitmap.</summary>
    static byte[]? LerImagemPng() => Clipboard.ContainsImage() ? Clipboard.Png() : null;

    async Task EnviarAsync(string linha)
    {
        var st = canal;
        if (st == null) return;
        byte[] msg = Encoding.ASCII.GetBytes(linha + "\n");
        await travaEnvio.WaitAsync();
        try
        {
            using var t = new CancellationTokenSource(30000); // imagem grande no Wi-Fi
            await st.WriteAsync(msg, t.Token);
        }
        catch (Exception e) { Base.Log($"clip: envio falhou: {e.Message}"); }
        finally { travaEnvio.Release(); }
    }

    async Task LaçoAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            try
            {
                if (!motorPronto()) { await Task.Delay(2000, cts.Token); continue; }
                using var cli = await ponte.ConectarMotorAsync(3000);
                if (cli == null) { await Task.Delay(3000, cts.Token); continue; }
                using var c = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                ctsConexao = c;
                var st = cli.GetStream();
                await st.WriteAsync(Encoding.ASCII.GetBytes("CLIP\n"), c.Token);
                canal = st;
                Base.Log("clip: canal aberto");
                using var leitor = new StreamReader(st, new UTF8Encoding(false));
                while (!c.IsCancellationRequested)
                {
                    string? l = await leitor.ReadLineAsync(c.Token);
                    if (l == null) break;
                    if (l.StartsWith("I "))
                    {
                        int esp = l.IndexOf(' ', 2);
                        if (esp < 0) continue;
                        byte[] img;
                        try { img = Convert.FromBase64String(l[(esp + 1)..]); } catch { continue; }
                        if (img.Length == 0 || img.Length > MAX_IMG) continue;
                        string h = Convert.ToHexString(SHA1.HashData(img));
                        if (h == ultimaImg) continue;
                        ultimaImg = h;
                        string mime = l[2..esp];
                        try { ui.BeginInvoke(() => ColocarImagemNoPc(img, mime)); } catch { }
                        continue;
                    }
                    if (!l.StartsWith("T ")) continue;
                    string txt;
                    try { txt = Encoding.UTF8.GetString(Convert.FromBase64String(l[2..])); } catch { continue; }
                    if (txt.Length == 0 || txt.Length > MAX_CLIP || txt == ultimo) continue;
                    ultimo = txt;
                    try { ui.BeginInvoke(() => ColocarNoPc(txt)); } catch { }
                    Base.Log($"clip: celular -> PC ({txt.Length} car.)");
                }
                canal = null;
                Base.Log("clip: canal fechado");
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { break; }
            catch (Exception e) { canal = null; Base.Log($"clip: {e.Message}"); }
            finally { ctsConexao = null; }
            try { await Task.Delay(2000, cts.Token); } catch { break; }
        }
    }

    void ColocarImagemNoPc(byte[] dados, string mime)
    {
        try
        {
            using (var ms = new MemoryStream(dados)) using (Image.FromStream(ms)) { } // só imagem de verdade
            if (mime is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif")) mime = "image/png";
            Interlocked.Exchange(ref msColocou, Environment.TickCount64);
            Clipboard.Por(dados, mime);
            Base.Log($"clip: imagem celular -> PC ({mime}, {dados.Length / 1024} KB)");
        }
        catch (Exception e) { Base.Log($"clip: imagem do celular inválida ({mime}): {e.Message}"); }
    }

    void ColocarNoPc(string txt) { Interlocked.Exchange(ref msColocou, Environment.TickCount64); Clipboard.SetText(txt); }

    public void Dispose() { cts.Cancel(); Mirra.Linux.Ui.Clip -= AoMudar; }
}
