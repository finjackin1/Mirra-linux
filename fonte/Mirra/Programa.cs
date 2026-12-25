using System.Text;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using static Mirra.Linux.Win32;

namespace Mirra;

static class Programa
{
    public static readonly EventWaitHandle SinalMostrar = new(false, EventResetMode.AutoReset);
    static string NomeCanoAbrir => Path.Combine(Base.Corrida, "mirra-abrir");
    static readonly object travaPedidos = new();
    static readonly List<string> pedidosAbrir = [];
    static Action<string>? aoPedirAbrir;

    /// <summary>Janela principal recebe aqui os apps pedidos pelos atalhos (inclusive os que chegaram antes dela existir).</summary>
    public static void DefinirAoPedirAbrir(Action<string> acao)
    {
        string[] fila;
        lock (travaPedidos) { aoPedirAbrir = acao; fila = [.. pedidosAbrir]; pedidosAbrir.Clear(); }
        foreach (var p in fila) acao(p);
    }

    static void PedirAbrir(string pkg)
    {
        Action<string>? a;
        lock (travaPedidos) { a = aoPedirAbrir; if (a == null) pedidosAbrir.Add(pkg); }
        a?.Invoke(pkg);
    }

    /// <summary>Atalhos esperando a janela do app abrir (o atalho puxa a janela para frente; ver Frente).</summary>
    static readonly Dictionary<string, List<Action<IntPtr>>> esperandoJanela = [];

    /// <summary>Janela do app apareceu (ou já estava aberta): avisa os atalhos que pediram esse pacote.</summary>
    public static void JanelaAberta(string pkg, IntPtr h)
    {
        List<Action<IntPtr>>? l;
        lock (travaPedidos) { if (!esperandoJanela.Remove(pkg, out l)) return; }
        foreach (var a in l) { try { a(h); } catch { } }
    }

    /// <summary>Cano nomeado: cada atalho "Mirra.exe --abrir pkg" aberto com o Mirra já rodando manda o pacote por aqui
    /// e recebe de volta o número da janela, para trazê-la ao primeiro plano (só ele tem permissão do Windows para isso).</summary>
    static void OuvirCanoAbrir()
    {
        new Thread(() =>
        {
            while (true)
            {
                System.IO.Pipes.NamedPipeServerStream? cano = null;
                try
                {
                    cano = new System.IO.Pipes.NamedPipeServerStream(NomeCanoAbrir, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.NamedPipeServerStream.MaxAllowedServerInstances);
                    cano.WaitForConnection();
                    var c = cano; cano = null;
                    _ = Task.Run(() => AtenderCano(c));
                }
                catch (Exception e) { cano?.Dispose(); Base.Log("cano abrir: " + e.Message); Thread.Sleep(1000); }
            }
        }) { IsBackground = true, Name = "Mirra-CanoAbrir" }.Start();
    }

    static async Task AtenderCano(System.IO.Pipes.NamedPipeServerStream cano)
    {
        using (cano)
        {
            try
            {
                var sr = new StreamReader(cano, Encoding.UTF8);
                var pedido = (await sr.ReadLineAsync())?.Split('\t'); // pacote (vazio = mostrar o Mirra) + ficha de ativação do clique
                string pkg = pedido?[0].Trim() ?? "";
                if (pedido is { Length: > 2 } && pedido[2].Length > 0) { Mirra.Linux.Ui.AtalhoDeFora(pedido[2]); await cano.WriteAsync("0\n"u8.ToArray()); return; }
                if (pedido is { Length: > 1 } && pedido[1].Length is > 0 and < 300) Mirra.Linux.Ui.Post(() => Mirra.Linux.N.mq_jan_ficha(pedido[1]));
                if (pkg.Length == 0) { SinalMostrar.Set(); await cano.WriteAsync("0\n"u8.ToArray()); return; }
                if (!AtalhosMenu.PacoteOk(pkg)) return;
                var pronto = new TaskCompletionSource<IntPtr>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (travaPedidos)
                {
                    if (!esperandoJanela.TryGetValue(pkg, out var l)) esperandoJanela[pkg] = l = [];
                    l.Add(h => pronto.TrySetResult(h));
                }
                PedirAbrir(pkg);
                var fim = await Task.WhenAny(pronto.Task, Task.Delay(20000));
                IntPtr hj = fim == pronto.Task ? pronto.Task.Result : IntPtr.Zero;
                var b = Encoding.UTF8.GetBytes(hj.ToInt64() + "\n");
                await cano.WriteAsync(b);
                await cano.FlushAsync();
            }
            catch (Exception e) { Base.Log("cano abrir: " + e.Message); }
        }
    }


    // --testar-janela <ip> <pasta>: JanelaApp real fora da tela, ligada ao motor; só rola (sem cliques) com mensagens do Windows.
    // Com <pacote> (3º argumento): abre esse app e só observa por 30 s (j0..j9.png + tamanho da janela), para testar
    // a rotação girando a tela virtual por adb enquanto roda.
    // Com <modo> (4º argumento: rolar | deslizar | assistir): abre o app, espera 6 s, mexe por ~10 s e fecha.
    // O som do app vem para o PC e é jogado fora (não toca no celular nem no PC).
    static int TestarJanela(string ip, string pasta, string? pacote = null, string? modo = null)
    {
        Directory.CreateDirectory(pasta);
        // ip "rede:<ip>" = túnel com a oferta pelo Wi-Fi (comando TUNEL); "worker:<ip>" = túnel com sinalização pelo Worker.
        // O <ip> só serve para parear (mandar o segredo ao motor); depois tudo passa pelo túnel (127.0.0.3).
        // "relay:<ip>" = como worker, mas só pelo relay do Worker (sem furo direto).
        // "varrer:<ip>" = como worker, sem relay, fingindo NAT que troca a porta (varredura de portas até um socket extra do celular).
        if (ip.StartsWith("rede:") || ip.StartsWith("worker:") || ip.StartsWith("relay:") || ip.StartsWith("varrer:"))
        {
            bool pelaRede = ip.StartsWith("rede:");
            string real = ip[(ip.IndexOf(':') + 1)..];
            Internet.RelayForcado = ip.StartsWith("relay:");
            if (ip.StartsWith("varrer:")) Internet.VarrerIp = System.Net.IPAddress.Parse(real);
            Internet.Iniciar();
            if (pelaRede) Internet.Sinalizar = Internet.SinalizarPelaRede(real);
            var info = new StringBuilder();
            bool par = Task.Run(() => Internet.ParearAsync(real)).GetAwaiter().GetResult();
            info.AppendLine($"pareou={par} worker={Internet.TemWorker} sala={Internet.Sala}");
            if (!pelaRede) Thread.Sleep(3000); // motor liga no Worker depois do INTERNET
            var rel = System.Diagnostics.Stopwatch.StartNew();
            bool ok = Task.Run(() => Internet.GarantirAsync(Internet.VarrerIp != null ? 30000 : 20000)).GetAwaiter().GetResult();
            info.AppendLine($"tunel={ok} em {rel.ElapsedMilliseconds} ms");
            File.WriteAllText(Path.Combine(pasta, "internet.txt"), info.ToString());
            if (!ok) return 2;
            ip = Internet.HostLocal;
        }
        JanelaApp.DescartarSom = true;
        JanelaApp.CsvRitmo = Path.Combine(pasta, "ritmo.csv");
        VideoUdp.CsvUdp = Path.Combine(pasta, "udp.csv");
        Application.EnableVisualStyles();
        var ponte = new PonteAndroid();
        ponte.DefinirAlvo(ip);
        var jan = new JanelaApp(ponte, pacote ?? "com.whatsapp", pacote ?? "WhatsApp", null, teste: true, conectarFora: true);
        var log = new StringBuilder();
        IntPtr Pt(int x, int y) => (IntPtr)((y << 16) | (x & 0xFFFF));
        void Clique(int x, int y)
        {
            PostMessage(jan.HandlePainel, 0x201, (IntPtr)1, Pt(x, y));
            PostMessage(jan.HandlePainel, 0x202, IntPtr.Zero, Pt(x, y));
        }
        void Roda(int x, int y, int delta)
        {
            var p = new Point(x, y); ClientToScreen(jan.HandlePainel, ref p);
            PostMessage(jan.HandlePainel, 0x20A, (IntPtr)(delta << 16), Pt(p.X, p.Y));
        }
        if (modo == "foto") // webcam com os ajustes dele por 11 s e uma foto, na pasta de fotos de sempre
        {
            jan.CamZoom = 60; jan.CamAuto = true; jan.CamLimite = false; jan.CamRetrato = true; jan.CamPosX = -11; jan.CamPosY = 13; jan.PrepararCamera();
            jan.Shown += async (_, _) => { await Task.Delay(8500); jan.TirarFoto(); await Task.Delay(2500); jan.Close(); };
            Application.Run(jan);
            return 0;
        }
        jan.Shown += async (_, _) =>
        {
            try
            {
                if (pacote != null && modo == "telacheia")
                {   // Tela cheia (fora da tela): espera o app deitar (girar por adb), 2 cliques do meio liga, 2 desliga
                    void CliqueMeio(int x, int y) { PostMessage(jan.HandlePainel, 0x207, (IntPtr)0x10, Pt(x, y)); PostMessage(jan.HandlePainel, 0x208, IntPtr.Zero, Pt(x, y)); }
                    async Task DuploMeio() { var t = jan.TamanhoPainel; CliqueMeio(t.Width / 2, t.Height / 2); await Task.Delay(80); CliqueMeio(t.Width / 2, t.Height / 2); }
                    await Task.Delay(4000);
                    for (int i = 0; i < 60 && !jan.DeitadaAgora; i++) await Task.Delay(500);
                    await Task.Delay(2000);
                    jan.SalvarQuadro(Path.Combine(pasta, "t0-normal.png")); log.AppendLine($"normal deitada={jan.DeitadaAgora} quadros={jan.Quadros} {jan.InfoTela}");
                    await DuploMeio(); await Task.Delay(500); log.AppendLine($"apos 2 cliques: {jan.InfoTela}");
                    await Task.Delay(4000);
                    jan.SalvarQuadro(Path.Combine(pasta, "t1-cheia.png")); log.AppendLine($"cheia quadros={jan.Quadros} {jan.InfoTela}");
                    { var t = jan.TamanhoPainel; Clique((int)(t.Width * 0.234), (int)(t.Height * 0.593)); } // "7" da calculadora deitada em tela cheia
                    await Task.Delay(3000);
                    jan.SalvarQuadro(Path.Combine(pasta, "t2-cheia.png")); log.AppendLine($"cheia+3s quadros={jan.Quadros} {jan.InfoTela}");
                    await DuploMeio(); await Task.Delay(4000);
                    jan.SalvarQuadro(Path.Combine(pasta, "t3-saiu.png")); log.AppendLine($"saiu quadros={jan.Quadros} {jan.InfoTela}");
                    File.WriteAllText(Path.Combine(pasta, "janela.txt"), log.ToString());
                    jan.Close();
                    return;
                }
                if (pacote != null && modo == "queda")
                {   // Queda simulada: 6 s normal, fecha o socket da ligação, mede o tempo até retomar e se o vídeo continua
                    await Task.Delay(6000);
                    jan.SalvarQuadro(Path.Combine(pasta, "j0.png"));
                    int q0 = jan.Quadros; log.AppendLine($"antes quadros={q0} token={jan.TemToken}");
                    for (int rodada = 1; rodada <= 2; rodada++)
                    {
                        var rel = System.Diagnostics.Stopwatch.StartNew();
                        int r0 = jan.Retomadas, qa = jan.Quadros;
                        jan.SimularQueda();
                        while (jan.Retomadas == r0 && rel.ElapsedMilliseconds < 50_000 && !jan.IsDisposed) await Task.Delay(50);
                        long tRet = rel.ElapsedMilliseconds;
                        while (jan.Quadros == qa && rel.ElapsedMilliseconds < 55_000 && !jan.IsDisposed) await Task.Delay(20);
                        log.AppendLine($"queda {rodada}: retomou={jan.Retomadas > r0} em {jan.UltimaRetomadaMs} ms (visto {tRet} ms), 1º quadro novo {rel.ElapsedMilliseconds} ms");
                        if (jan.IsDisposed) { log.AppendLine("janela fechou"); break; }
                        int qb = jan.Quadros; await Task.Delay(5000);
                        log.AppendLine($"  5 s depois: +{jan.Quadros - qb} quadros");
                        jan.SalvarQuadro(Path.Combine(pasta, $"j{rodada}.png"));
                    }
                    File.WriteAllText(Path.Combine(pasta, "janela.txt"), log.ToString());
                    if (!jan.IsDisposed) jan.Close();
                    return;
                }
                if (pacote != null && modo != null)
                {
                    await Task.Delay(6000);
                    var t = jan.TamanhoPainel; int pw = t.Width, ph = t.Height;
                    jan.SalvarQuadro(Path.Combine(pasta, "j0.png")); log.AppendLine($"inicio quadros={jan.Quadros} painel={pw}x{ph}");
                    if (modo == "rolar") // rodinha: desce e sobe (~6 s)
                        for (int i = 0; i < 200; i++) { Roda(pw / 2, ph / 2, i < 100 ? -120 : 120); await Task.Delay(30); }
                    else if (modo == "deslizar") // dedo: 5 deslizadas para cima (próximo vídeo/rolar o feed), uma a cada 2 s
                        for (int i = 0; i < 5; i++)
                        {
                            int x = pw / 2, y0 = ph * 3 / 4, y1 = ph / 4, passos = 10;
                            PostMessage(jan.HandlePainel, 0x201, (IntPtr)1, Pt(x, y0));
                            for (int k = 1; k <= passos; k++) { await Task.Delay(16); PostMessage(jan.HandlePainel, 0x200, (IntPtr)1, Pt(x, y0 + (y1 - y0) * k / passos)); }
                            PostMessage(jan.HandlePainel, 0x202, IntPtr.Zero, Pt(x, y1));
                            await Task.Delay(2000);
                        }
                    else await Task.Delay(10000); // assistir: só olha (vídeo tocando)
                    await Task.Delay(1500); jan.SalvarQuadro(Path.Combine(pasta, "j1.png")); log.AppendLine($"fim quadros={jan.Quadros}");
                    File.WriteAllText(Path.Combine(pasta, "janela.txt"), log.ToString());
                    jan.Close();
                    return;
                }
                if (pacote != null)
                {
                    // Cortina de abertura (ícone no centro) logo no começo
                    await Task.Delay(400);
                    jan.SalvarQuadro(Path.Combine(pasta, "cortina.png"));
                    for (int i = 0; i < 10; i++)
                    {
                        await Task.Delay(3000);
                        jan.SalvarQuadro(Path.Combine(pasta, $"j{i}.png"));
                        // Calculadora: toque no "7" (posição relativa da tela deitada) para conferir o toque depois de girar
                        if (i == 4 && pacote.Contains("calculator")) { var t = jan.TamanhoPainel; Clique((int)(t.Width * 0.245), (int)(t.Height * 0.593)); }
                        log.AppendLine($"t={3 * (i + 1)}s quadros={jan.Quadros} janela={jan.ClientSize.Width}x{jan.ClientSize.Height} painel={jan.TamanhoPainel.Width}x{jan.TamanhoPainel.Height}");
                    }
                    File.WriteAllText(Path.Combine(pasta, "janela.txt"), log.ToString());
                    jan.Close();
                    return;
                }
                var c = jan.ClientSize; int w = c.Width, h = c.Height;
                await Task.Delay(6000); jan.SalvarQuadro(Path.Combine(pasta, "j0.png")); log.AppendLine($"inicio quadros={jan.Quadros} janela={w}x{h} painel={jan.TamanhoPainel.Width}x{jan.TamanhoPainel.Height}");
                // Rolagem contínua por ~6 s (desce e sobe): mede o ritmo do vídeo com a tela mexendo o tempo todo
                for (int i = 0; i < 200; i++) { Roda(w / 2, h / 2, i < 100 ? -120 : 120); await Task.Delay(30); }
                await Task.Delay(1500); jan.SalvarQuadro(Path.Combine(pasta, "j1.png")); log.AppendLine($"rolou quadros={jan.Quadros}");
                // sem cliques: um clique de teste já abriu link no celular dele
            }
            catch (Exception e) { log.AppendLine("erro " + e); }
            File.WriteAllText(Path.Combine(pasta, "janela.txt"), log.ToString());
            jan.Close();
        };
        Application.Run(jan);
        return 0;
    }

    // --testar-central <pasta>: Central do botão direito fora da tela, com dados de exemplo; grava uma imagem por aba.
    /// <summary>Teste da criptografia contra um servidor (o Seguro.java rodando no PC): aperto de mão, eco de
    /// registros pequenos e grandes, UDP cifrado nos dois sentidos. Resultado em <paramref name="saida"/>.</summary>
    static int TestarSeguro(string host, int porta, string saida)
    {
        var r = new StringBuilder();
        try
        {
            Task.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                using var cli = await PonteAndroid.ConectarOuFalharAsync(host, porta, cts.Token);
                r.AppendLine("aperto: ok, celular " + cli.Fluxo.CelId);
                var st = cli.GetStream();
                var sr = new StreamReader(st, Encoding.UTF8);
                await st.WriteAsync(Encoding.UTF8.GetBytes("ECO olá mundo\n"), cts.Token);
                r.AppendLine("eco curto: " + await sr.ReadLineAsync(cts.Token));
                string grande = new('x', 300_000);
                await st.WriteAsync(Encoding.UTF8.GetBytes("ECO " + grande + "\n"), cts.Token);
                string? volta = await sr.ReadLineAsync(cts.Token);
                r.AppendLine("eco grande: " + (volta == "ECO " + grande ? "igual (300 KB)" : "DIFERENTE " + volta?.Length));
                // UDP: o servidor diz a porta e o token; manda um pacote cifrado e espera a resposta cifrada
                await st.WriteAsync(Encoding.UTF8.GetBytes("UDP\n"), cts.Token);
                var p = (await sr.ReadLineAsync(cts.Token))!.Split(' ');
                uint tok = uint.Parse(p[1]);
                using var u = new UdpSeguro(cli.Fluxo.ChaveUdp("pc", tok), cli.Fluxo.ChaveUdp("cel", tok));
                using var sock = new System.Net.Sockets.UdpClient(0);
                byte[] msg = Encoding.UTF8.GetBytes("pacote do pc");
                await sock.SendAsync(u.Selar(msg), new System.Net.IPEndPoint(System.Net.IPAddress.Parse(host), int.Parse(p[0])), cts.Token);
                var res = await sock.ReceiveAsync(cts.Token);
                var dst = new byte[2048];
                int n = u.Abrir(res.Buffer, dst);
                r.AppendLine("udp: " + (n < 0 ? "NÃO ABRIU" : Encoding.UTF8.GetString(dst, 0, n)));
                // adulterado: tem que ser recusado
                var ruim = u.Selar(msg); ruim[^1] ^= 1;
                r.AppendLine("udp adulterado recusado: " + (new UdpSeguro(cli.Fluxo.ChaveUdp("cel", tok), cli.Fluxo.ChaveUdp("pc", tok)).Abrir(ruim, dst) < 0));
            }).GetAwaiter().GetResult();
        }
        catch (Exception e) { r.AppendLine("ERRO: " + e.GetType().Name + ": " + e.Message); }
        File.WriteAllText(saida, r.ToString());
        File.WriteAllBytes(saida + ".qr.png", Pareamento.NovoQr()); // para conferir a leitura com o ZXing
        return 0;
    }

    static int TestarCentral(string pasta)
    {
        ApplicationConfiguration.Initialize();
        const string exemplo = """{"tipo":"estado","conectado":true,"conectando":false,"nome":"Galaxy S26 Ultra","bat":72,"carregando":true,"temp":31,"mod":{"notif":true,"notifAviso":true,"midia":false},"players":[{"id":"1","app":"Spotify","ti":"Blinding Lights","ar":"The Weeknd","dur":200000,"pos":64000,"st":2}],"artes":{},"via":"cabo","cel":{"t":{"wifi":true,"dados":false,"bt":true,"som":0,"dnd":false,"lanterna":false,"rotacao":true,"aviao":false,"economia":false,"hotspot":false,"acordado":false},"rede":"Casa-5G","bts":2,"brilho":62,"volume":40,"arm":"100 GB","ram":"4,8 GB","sinal":"Vivo"},"abertos":[{"id":"a","nome":"WhatsApp"}],"celulares":[{"id":"x1","nome":"Galaxy S26 Ultra","atual":true},{"id":"x2","nome":"Galaxy A55","atual":false}],"recentes":[{"id":"b","nome":"Instagram"},{"id":"c","nome":"Chrome"}]}""";
        // MIRRA_TEMA=claro|escuro força o tema nas fotos (sem isso, segue o Windows)
        string? forcado = Environment.GetEnvironmentVariable("MIRRA_TEMA");
        System.Text.Json.Nodes.JsonObject Estado()
        {
            var o = System.Text.Json.Nodes.JsonNode.Parse(exemplo)!.AsObject();
            var t = Janela.TemaWindows();
            if (forcado != null) t["claro"] = forcado == "claro";
            o["tema"] = t;
            return o;
        }
        if (Environment.GetEnvironmentVariable("MIRRA_AJUSTES") is { } pag) // teste: só a janela de Ajustes, 6 s
        {
            var aj = new JanelaAjustes(Estado, _ => { });
            Mirra.Linux.Ui.Post(async () => { try { await aj.MostrarAsync(pag == "" ? null : pag); await Task.Delay(6000); } catch (Exception e) { Base.Log("testar-ajustes: " + e); } Application.ExitThread(); });
            Application.Run();
            return 0;
        }
        using var central = new PainelCentral(Estado, _ => { });
        if (Environment.GetEnvironmentVariable("MIRRA_ABRIR") != null) // teste: abre de verdade onde está o mouse, com os dados de exemplo, 8 s
        {
            Mirra.Linux.Ui.Post(async () => { try { await central.PrepararAsync(); await Task.Delay(1500); Mirra.Linux.Ui.ComCursor(central.Alternar); await Task.Delay(8000); central.Esconder(); await Task.Delay(1000); } catch (Exception e) { Base.Log("testar-abrir: " + e); } Application.ExitThread(); });
            Application.Run();
            return 0;
        }
        int rc = 1;
        using var dono = new Control();
        _ = dono.Handle;
        dono.BeginInvoke(async () =>
        {
            try { rc = await central.CapturarAsync(pasta) ? 0 : 1; }
            catch (Exception e) { Base.Log("testar-central: " + e); }
            Application.ExitThread();
        });
        Application.Run();
        return rc;
    }

    [STAThread]
    static int Main(string[] args)
    {
        int iJan = Array.IndexOf(args, "--testar-janela");
        if (iJan >= 0 && iJan + 2 < args.Length) return TestarJanela(args[iJan + 1], args[iJan + 2], iJan + 3 < args.Length ? args[iJan + 3] : null, iJan + 4 < args.Length ? args[iJan + 4] : null);

        int iMol = Array.IndexOf(args, "--testar-moldura"); // pacote quadro.h264 saida.txt: mover/redimensionar sem celular
        if (iMol >= 0 && iMol + 3 < args.Length) return JanelaApp.TestarMoldura(args[iMol + 1], args[iMol + 2], args[iMol + 3]);

        int iAuto = Array.IndexOf(args, "--autoteste");
        if (iAuto >= 0)
        {
            string pastaFotos = iAuto + 1 < args.Length ? args[iAuto + 1] : Path.Combine(Base.Relatorios, "autoteste");
            Base.IniciarLog("autoteste");
            int rc = RodarAutoteste(pastaFotos);
            Base.FecharLog();
            return rc;
        }

        int iIcone = Array.IndexOf(args, "--testar-icone");
        if (iIcone >= 0 && iIcone + 1 < args.Length) return IconeBandeja.Testar(args[iIcone + 1]);

        int iCentral = Array.IndexOf(args, "--testar-central");
        if (iCentral >= 0 && iCentral + 1 < args.Length) return TestarCentral(args[iCentral + 1]);

        if (args.Contains("--testar-qr")) return LeitorQr.Testar(); // leitura de QR da webcam com quadro gerado
        int iGrav = Array.IndexOf(args, "--testar-gravador"); // arq.mp4 [som]: gravação da webcam com quadros gerados
        if (iGrav >= 0 && iGrav + 1 < args.Length) return GravadorMp4.Testar(args[iGrav + 1], args.Length > iGrav + 2 && args[iGrav + 2] == "som");
        int iBarra = Array.IndexOf(args, "--testar-barra-camera"); // png "cenario" [fundo.jpg]: controles da webcam numa imagem
        if (iBarra >= 0 && iBarra + 1 < args.Length)
            return JanelaApp.TestarBarra(args[iBarra + 1], args.Length > iBarra + 2 ? args[iBarra + 2] : "",
                args.Length > iBarra + 3 ? args[iBarra + 3] : null);

        int iCtl = Array.IndexOf(args, "--controle"); // teste sem janela: --controle ip "COMANDO args" arquivo -> resposta do motor no arquivo
        if (iCtl >= 0 && iCtl + 3 < args.Length)
        {
            var ponte = new PonteAndroid();
            ponte.DefinirAlvo(args[iCtl + 1]);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string? r = ponte.ControleAsync(args[iCtl + 2], 30000).GetAwaiter().GetResult();
            File.WriteAllText(args[iCtl + 3], sw.ElapsedMilliseconds + " ms\n" + r?.Replace((char)0x2028, '\n'));
            return r == null ? 1 : 0;
        }

        int iRec = Array.IndexOf(args, "--testar-recebidos"); // ip pasta segundos: guarda na pasta o que o celular mandar
        if (iRec >= 0 && iRec + 3 < args.Length)
        {
            var ponte = new PonteAndroid(); ponte.DefinirAlvo(args[iRec + 1]);
            using var rec = new Recebidos(ponte, () => true, args[iRec + 2]);
            rec.Guardou += a => { using var f = File.OpenRead(a); Console.WriteLine($"{Convert.ToHexString(System.Security.Cryptography.MD5.HashData(f))} {f.Length} {Path.GetFileName(a)}"); };
            Thread.Sleep(int.Parse(args[iRec + 3]) * 1000);
            return 0;
        }

        int iSeg = Array.IndexOf(args, "--testar-seguro");
        if (iSeg >= 0 && iSeg + 3 < args.Length) return TestarSeguro(args[iSeg + 1], int.Parse(args[iSeg + 2]), args[iSeg + 3]);

        int iSomPc = Array.IndexOf(args, "--testar-sompc"); // sem celular: captura com o PC mudo -> pico no arquivo
        if (iSomPc >= 0 && iSomPc + 1 < args.Length) return SomPcCel.Testar(args[iSomPc + 1]);

        bool bandeja = args.Contains("--bandeja");
        int iAbrir = Array.IndexOf(args, "--abrir");
        string? pkgAbrir = iAbrir >= 0 && iAbrir + 1 < args.Length ? args[iAbrir + 1].Trim() : null;
        if (!AtalhosMenu.PacoteOk(pkgAbrir)) pkgAbrir = null;
        int iAt = Array.IndexOf(args, "--atalho"); // tecla global nos ambientes que rodam um comando (AtalhosSistema)
        string idAtalho = iAt >= 0 && iAt + 1 < args.Length ? args[iAt + 1].Trim() : "";
        FileStream trava;
        try { trava = new FileStream(Path.Combine(Base.Corrida, "mirra.trava"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException)
        {   // já aberto (talvez só na bandeja): pede à cópia aberta que mostre a janela, com a permissão do clique de agora
            for (int t = 0; t < 3; t++)
            {
                try
                {
                    using var cano = new System.IO.Pipes.NamedPipeClientStream(".", NomeCanoAbrir, System.IO.Pipes.PipeDirection.InOut);
                    cano.Connect(3000);
                    cano.Write(Encoding.UTF8.GetBytes($"{pkgAbrir}\t{Environment.GetEnvironmentVariable("XDG_ACTIVATION_TOKEN")}\t{idAtalho}\n"));
                    cano.Flush();
                    new StreamReader(cano, Encoding.UTF8).ReadLineAsync().Wait(22000);
                    return 0;
                }
                catch { Thread.Sleep(500); }
            }
            return 1;
        }
        using var _trava = trava;
        if (idAtalho != "") return 0; // o Mirra está fechado: a tecla não faz nada
        if (pkgAbrir != null) { bandeja = true; PedirAbrir(pkgAbrir); }
        OuvirCanoAbrir();

        Base.IniciarLog(bandeja ? "bandeja" : "normal");
        try
        {
            ApplicationConfiguration.Initialize();
            Toasts.Iniciar(true);
            Application.ThreadException += (_, e) => Base.Log("erro thread: " + e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Base.Log("erro fatal: " + e.ExceptionObject);
            Internet.Iniciar(); // modo internet: portas 127.0.0.3 + segredo/Worker de usuario\config\internet.json
            Application.Run(new Janela(bandeja));
            Internet.Encerrar();
            Base.FecharLog();
            return 0;
        }
        catch (Exception e)
        {
            Base.Log("falha fatal na abertura: " + e);
            Base.FecharLog();
            return 1;
        }
    }

    /// <summary>Autoteste fora da tela (-32000): JanelaApp (vídeo pela placa) + Central pintando o estado de exemplo sem erro de script.</summary>
    static int RodarAutoteste(string pastaSaida)
    {
        Directory.CreateDirectory(pastaSaida);
        ApplicationConfiguration.Initialize();
        int codigo = 1;
        var form = new Form
        {
            FormBorderStyle = FormBorderStyle.None,
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-32000, -32000),
            ClientSize = new Size(380, 700),
            ShowInTaskbar = false
        };
        var web = new WebView2 { Dock = DockStyle.Fill };
        form.Controls.Add(web);

        form.Shown += async (_, _) =>
        {
            var sb = new StringBuilder();
            try
            {
                // 1. JanelaApp fora da tela: decodificador H.264 do Media Foundation + Direct3D (cortina com o ícone)
                using var janApp = new JanelaApp(new PonteAndroid(), "whats", "WhatsApp", null, teste: true);
                janApp.Show();
                bool decOk = janApp.VideoAtivo;
                janApp.SalvarQuadro(Path.Combine(pastaSaida, "janela-nativa-app.png"));
                janApp.Close();
                sb.AppendLine($"janela_app_video_gpu: {(decOk ? "ok" : "falhou")}");

                // 2. Central: pinta o estado de exemplo e confere erros de script e a altura do painel
                var env = await CoreWebView2Environment.CreateAsync(null, Base.WebViewDir);
                await web.EnsureCoreWebView2Async(env);
                var cw = web.CoreWebView2;
                cw.SetVirtualHostNameToFolderMapping("mirra.local", Base.Ui, CoreWebView2HostResourceAccessKind.Allow);
                var tcs = new TaskCompletionSource<bool>();
                cw.NavigationCompleted += (_, e) => tcs.TrySetResult(e.IsSuccess);
                cw.Navigate("https://mirra.local/central.html");
                bool carregou = await tcs.Task;
                for (int i = 0; i < 40 && await cw.ExecuteScriptAsync("innerHeight") is "0" or "null"; i++) await Task.Delay(50); // a página recebe o tamanho logo depois de carregar
                const string exemplo = """{"tipo":"estado","conectado":true,"conectando":false,"nome":"Galaxy S26 Ultra","bat":72,"carregando":true,"temp":31,"mod":{"notif":true,"notifAviso":true,"midia":false},"players":[{"id":"1","app":"Spotify","ti":"Blinding Lights","ar":"The Weeknd","dur":200000,"pos":64000,"st":2}],"artes":{},"via":"cabo","cel":{"t":{"wifi":true,"dados":false,"bt":true,"som":0,"dnd":false,"lanterna":false,"rotacao":true,"aviao":false,"economia":false,"hotspot":false,"acordado":false},"rede":"Casa-5G","bts":2,"brilho":62,"volume":40,"arm":"100 GB","ram":"4,8 GB","sinal":"Vivo"},"abertos":[{"id":"a","nome":"WhatsApp"}],"celulares":[{"id":"x1","nome":"Galaxy S26 Ultra","atual":true},{"id":"x2","nome":"Galaxy A55","atual":false}],"recentes":[{"id":"b","nome":"Instagram"},{"id":"c","nome":"Chrome"}]}""";
                string r = await cw.ExecuteScriptAsync("(()=>{let erros=[];window.addEventListener('error',e=>erros.push(e.message));try{pintar(" + exemplo + ")}catch(e){erros.push(String(e))}const p=document.querySelector('.painel');return erros.join(' | ')+'#'+(p?Math.round(p.getBoundingClientRect().height):0)})()");
                r = System.Text.Json.JsonSerializer.Deserialize<string>(r) ?? "#0";
                int h = int.TryParse(r[(r.LastIndexOf('#') + 1)..], out var hh) ? hh : 0;
                string erros = r[..r.LastIndexOf('#')];
                using (var fs = File.Create(Path.Combine(pastaSaida, "central.png"))) await cw.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
                sb.AppendLine($"central: {(carregou ? "carregou" : "não carregou")}, altura {h}, erros: {(erros == "" ? "nenhum" : erros)}");
                codigo = decOk && carregou && h > 100 && erros == "" ? 0 : 1;
                sb.AppendLine($"resultado: {(codigo == 0 ? "PASSOU" : "FALHOU")}");
            }
            catch (Exception e)
            {
                sb.AppendLine("erro: " + e.Message);
                Base.Log("autoteste erro: " + e);
            }
            File.WriteAllText(Path.Combine(pastaSaida, "resultado.txt"), sb.ToString(), Encoding.UTF8);
            Base.Log("autoteste concluido: codigo=" + codigo);
            form.Close();
        };

        Application.Run(form);
        return codigo;
    }
}
