using System.Diagnostics;
using Mirra.Linux;

namespace Mirra;

/// <summary>Câmera "Mirra" do Linux (v4l2loopback): aparece como webcam para qualquer programa. A primeira vez pede a senha
/// de administrador (como no Windows) para ligar o módulo do sistema; depois fica pronta sozinha.
/// Fonte: wiki.archlinux.org/title/V4l2loopback</summary>
static unsafe class CameraVirtual
{
    const uint FMT_NV12 = 1, FMT_BGRA = 2;
    const int LARG = 1920, ALT = 1080;
    static readonly object trava = new();
    static byte[] saida = []; static bool ligada; static long ultimoEnvio; static System.Threading.Timer? repete;
    static volatile int clientes;
    /// <summary>Congela a imagem (escolhendo rosto com a imagem inteira: a chamada continua vendo o último recorte).</summary>
    public static volatile bool Congelada;
    public static int Clientes => clientes;
    public static bool Registrada() => N.mq_cam_existe() != 0;

    /// <summary>Liga o módulo como administrador (o Plasma mostra o pedido de senha) e deixa ligado nas próximas vezes.</summary>
    public static bool Registrar()
    {
        const string script = """
            set -e
            if [ -d /sys/module/v4l2loopback ]; then
              if command -v v4l2loopback-ctl >/dev/null; then v4l2loopback-ctl add -n Mirra -x 1; else modprobe -r v4l2loopback; modprobe v4l2loopback devices=1 exclusive_caps=1 card_label=Mirra; fi
            else
              modprobe v4l2loopback devices=1 exclusive_caps=1 card_label=Mirra
            fi
            if ! grep -rqs v4l2loopback /etc/modprobe.d /etc/modules-load.d; then
              echo 'options v4l2loopback devices=1 exclusive_caps=1 card_label=Mirra' > /etc/modprobe.d/mirra-camera.conf
              echo v4l2loopback > /etc/modules-load.d/mirra-camera.conf
            fi
            """;
        try
        {
            var i = new ProcessStartInfo("pkexec") { UseShellExecute = false }; foreach (var a in new[] { "/bin/sh", "-c", script }) i.ArgumentList.Add(a);
            using var p = Process.Start(i); if (p == null) return false;
            if (!p.WaitForExit(120_000)) return false;
            Base.Log($"camera virtual: registro saiu com {p.ExitCode}");
        }
        catch (Exception e) { Base.Log("camera virtual: registro recusado: " + e.Message); return false; }
        for (int i = 0; i < 20 && !Registrada(); i++) Thread.Sleep(100); // o aparelho demora um pouco a aparecer
        return Registrada();
    }

    /// <summary>Liga a câmera "Mirra" (registra antes, se preciso). false = não deu.</summary>
    public static bool Ligar()
    {
        if (!Registrada() && !Registrar()) return false;
        lock (trava)
        {
            if (ligada) return true;
            for (int i = 0; N.mq_cam_ligar(LARG, ALT) == 0; i++) { if (i == 20) return false; Thread.Sleep(100); } // permissão do /dev/video sai logo depois de criado
            ligada = true; Converter([], 0, 0, LARG, ALT, FMT_NV12, ref saida); Mandar();
            repete = new(_ => { lock (trava) { if (!ligada) return; clientes = N.mq_cam_usos(); if (clientes > 0 && Environment.TickCount64 - ultimoEnvio > 200) Mandar(); } }, null, 200, 200);
            Base.Log("camera virtual: ligada"); return true;
        }
    }

    static void Mandar() { ultimoEnvio = Environment.TickCount64; fixed (byte* p = saida) N.mq_cam_quadro(p, p + LARG * ALT, LARG, LARG, LARG, ALT); }

    /// <summary>A janela da câmera fechou: a "Mirra" para de mandar imagem.</summary>
    public static void Desligar()
    {
        lock (trava) { if (!ligada) return; ligada = false; repete?.Dispose(); repete = null; clientes = 0; N.mq_cam_desligar(); }
        Base.Log("camera virtual: desligada");
    }

    /// <summary>Quadro NV12 decodificado (Y com 'pitch' por linha, UV logo após 'altTex' linhas).</summary>
    public static void Publicar(byte* dados, int pitch, int altTex, int larg, int alt)
    {
        if (Congelada || clientes == 0) return;
        larg &= ~1; alt &= ~1;
        lock (trava)
        {
            if (!ligada) return;
            if (larg == LARG && alt == ALT) { ultimoEnvio = Environment.TickCount64; N.mq_cam_quadro(dados, dados + (long)pitch * altTex, pitch, pitch, larg, alt); if (saida.Length > 0 && Quadros++ % 30 == 0) Junta(dados, pitch, altTex, larg, alt, ref saida); return; }
            Junta(dados, pitch, altTex, larg, alt, ref junto);
            Converter(junto, larg, alt, LARG, ALT, FMT_NV12, ref saida); Mandar();
        }
    }
    static byte[] junto = []; static int Quadros;
    static void Junta(byte* dados, int pitch, int altTex, int larg, int alt, ref byte[] o)
    {
        int n = larg * alt * 3 / 2; if (o.Length != n) o = new byte[n];
        fixed (byte* d = o)
        {
            for (int y = 0; y < alt; y++) Buffer.MemoryCopy(dados + (long)pitch * y, d + (long)larg * y, larg, larg);
            byte* uv = dados + (long)pitch * altTex;
            for (int y = 0; y < alt / 2; y++) Buffer.MemoryCopy(uv + (long)pitch * y, d + (long)larg * alt + (long)larg * y, larg, larg);
        }
    }

    /// <summary>NV12 W×H -> NV12 ou BGRA cw×ch (vizinho mais próximo; mesmo tamanho em NV12 = cópia). Sem quadro: preto.</summary>
    static int Converter(byte[] src, int W, int H, int cw, int ch, uint fmt, ref byte[] dst)
    {
        cw &= ~1; ch &= ~1;
        int n = fmt == FMT_BGRA ? cw * ch * 4 : cw * ch * 3 / 2;
        if (dst.Length < n) dst = new byte[n];
        if (W < 2 || H < 2 || src.Length < W * H * 3 / 2)
        {
            if (fmt == FMT_BGRA) { for (int i = 0; i < n; i += 4) { dst[i] = dst[i + 1] = dst[i + 2] = 0; dst[i + 3] = 255; } }
            else { Array.Fill(dst, (byte)16, 0, cw * ch); Array.Fill(dst, (byte)128, cw * ch, cw * ch / 2); }
            return n;
        }
        if (fmt != FMT_BGRA && cw == W && ch == H) { Buffer.BlockCopy(src, 0, dst, 0, n); return n; }
        // Formato diferente do pedido (prévia em retrato, app pede paisagem): a imagem inteira no meio, faixas pretas
        // em volta (sem esticar). Fora da imagem o índice fica -1 = preto.
        double esc = Math.Min(cw / (double)W, ch / (double)H);
        int iw = Math.Min(cw, (int)Math.Round(W * esc)) & ~1, ih = Math.Min(ch, (int)Math.Round(H * esc)) & ~1;
        if (Math.Abs(iw - cw) <= 2) iw = cw;
        if (Math.Abs(ih - ch) <= 2) ih = ch;
        int x0 = ((cw - iw) / 2) & ~1, y0 = ((ch - ih) / 2) & ~1;
        var cx = new int[cw];
        var ry = new int[ch];
        for (int i = 0; i < cw; i++) cx[i] = i < x0 || i >= x0 + iw ? -1 : Math.Min((int)((i - x0 + 0.5) * W / iw), W - 1);
        for (int j = 0; j < ch; j++) ry[j] = j < y0 || j >= y0 + ih ? -1 : Math.Min((int)((j - y0 + 0.5) * H / ih), H - 1);
        fixed (byte* s = src, d = dst)
        {
            byte* suv = s + (long)W * H;
            if (fmt != FMT_BGRA)
            {
                byte* duv = d + (long)cw * ch;
                for (int j = 0; j < ch; j++)
                {
                    byte* ld = d + (long)cw * j;
                    if (ry[j] < 0) { new Span<byte>(ld, cw).Fill(16); continue; }
                    byte* ls = s + (long)W * ry[j];
                    for (int i = 0; i < cw; i++) ld[i] = cx[i] < 0 ? (byte)16 : ls[cx[i]];
                }
                for (int j = 0; j < ch / 2; j++)
                {
                    byte* ld = duv + (long)cw * j;
                    if (ry[j * 2] < 0) { new Span<byte>(ld, cw).Fill(128); continue; }
                    byte* ls = suv + (long)W * (ry[j * 2] / 2);
                    for (int i = 0; i < cw / 2; i++)
                    {
                        int k = cx[i * 2];
                        if (k < 0) { ld[i * 2] = ld[i * 2 + 1] = 128; continue; }
                        k &= ~1; ld[i * 2] = ls[k]; ld[i * 2 + 1] = ls[k + 1];
                    }
                }
            }
            else
            {
                // BT.601 faixa limitada (o que o codificador do celular manda)
                for (int j = 0; j < ch; j++)
                {
                    byte* ld = d + (long)cw * 4 * j;
                    if (ry[j] < 0) { for (int i = 0; i < cw; i++) { ld[i * 4] = ld[i * 4 + 1] = ld[i * 4 + 2] = 0; ld[i * 4 + 3] = 255; } continue; }
                    byte* ly = s + (long)W * ry[j], luv = suv + (long)W * (ry[j] / 2);
                    for (int i = 0; i < cw; i++)
                    {
                        int x = cx[i], k = x & ~1;
                        if (x < 0) { ld[i * 4] = ld[i * 4 + 1] = ld[i * 4 + 2] = 0; ld[i * 4 + 3] = 255; continue; }
                        int yy = (ly[x] - 16) * 298, u = luv[k] - 128, v = luv[k + 1] - 128;
                        ld[i * 4] = Sat((yy + 516 * u + 128) >> 8);
                        ld[i * 4 + 1] = Sat((yy - 100 * u - 208 * v + 128) >> 8);
                        ld[i * 4 + 2] = Sat((yy + 409 * v + 128) >> 8);
                        ld[i * 4 + 3] = 255;
                    }
                }
            }
        }
        return n;
    }

    static byte Sat(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
}
