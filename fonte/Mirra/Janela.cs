using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mirra;

sealed partial class Janela : Form
{
    readonly PonteAndroid ponte = new();
    readonly NotifyIcon bandeja = new() { Text = "Mirra" };
    readonly System.Windows.Forms.Timer relogio = new() { Interval = 3000 };
    readonly System.Windows.Forms.Timer relogioBateria = new() { Interval = 1000 };
    bool conferindoBat;
    readonly Dictionary<string, JanelaApp> janelasApps = new(StringComparer.OrdinalIgnoreCase);

    Dictionary<string, JsonElement> estadoSalvo;
    bool pronto, sair, verificando, motorPronto;
    int atalhosN;
    bool desligado, conectando; // desligado = a pessoa desconectou pelo ícone; vale até reconectar ou reabrir o Mirra
    Icon? iconeBateria;
    (int nivel, bool carregando, int tam, EstiloBateria estilo, bool escuro) desenhado;
    string desenhadoCel = "";
    readonly Dictionary<string, byte[]> batDesenhos = new();
    readonly HashSet<string> batPedindo = new();
    RodaBandeja? rodaBandeja;
    AtalhoGlobal? atalho;
    SincroniaClip? clip;
    Notificacoes? notif;
    Recebidos? recebidos;
    Midia? midia;
    SomPcCel? somPc;
    readonly List<(string pkg, DateTime quando, string? k, int i)> pedidosAbrir = [];
    string? ipSalvo;
    IDisposable? fimSessao;

    protected override bool ShowWithoutActivation => true;

    public Janela(bool iniciarNaBandeja = false)
    {
        estadoSalvo = Base.LerEstado();
        // Reaplica o início com o Windows a cada abertura (conserta registro que falhou antes ou pasta que mudou de lugar)
        { bool w = OpcBool("win"), r = OpcBool("rap"); if (w) _ = Task.Run(() => Base.AplicarInicioWindows(w, r)); }
        // 12/12: os ajustes moraram para a Central (botão Mirra/engrenagem); esta janela só hospeda o motor e nunca aparece
        _ = iniciarNaBandeja;
        Opacity = 0; ShowInTaskbar = false;
        if (estadoSalvo.TryGetValue("ip", out var ipEl) && ipEl.ValueKind == JsonValueKind.String)
            ponte.IpCelular = ipSalvo = ipEl.GetString();

        Text = "Mirra";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-32000, -32000);
        Size = new Size(1, 1);
        Icon = Base.CriarIconeMarca(32);

        bandeja.Icon = Icon;
        central = new PainelCentral(EstadoCentral, ComandoCentral) { Reler = RelerCelular, QuerAcrilico = OpcBool("acrilico", true) };
        central.Abriu = () => RitmoVigia(true);
        central.Escondeu = () => RitmoVigia(false);
        ajustes = new JanelaAjustes(EstadoCentral, ComandoCentral);
        central.Ajustes = ajustes;
        // a Central é preparada escondida logo depois de abrir: o 1º clique já mostra no tamanho certo, sem esperar
        var preparo = new System.Windows.Forms.Timer { Interval = 1500 };
        preparo.Tick += async (_, _) =>
        {
            preparo.Dispose();
            try { await central.PrepararAsync(); } catch (Exception x) { Base.Log("central: preparar: " + x.Message); }
            try { await ajustes.PrepararAsync(); } catch (Exception x) { Base.Log("ajustes: preparar: " + x.Message); }
            JanelaApp.Enxugar(15_000);
        };
        preparo.Start();
        Pareamento.Pareou += AoParear;
        Pareamento.Mudou += () => { try { BeginInvoke(() => central?.Atualizar()); } catch { } };
        // Clique esquerdo: abre a Central. Direito: menu com "Sair do Mirra". Conectar/desconectar = roda do mouse sobre o ícone.
        bandeja.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) central?.Alternar();
            else if (e.Button == MouseButtons.Right) BandejaMenu.Mostrar(bandeja, this, () => { Base.Log("bandeja: sair pelo menu"); SairDeVez(); });
        };
        atalho = new AtalhoGlobal(() => central?.Alternar());
        if (TeclaSalva() is var (tm, tv, tn)) atalho.Trocar(tm, tv, tn, false);
        atalho.Ligar(OpcBool("atalho", true));
        atalhoEspelho = new AtalhoGlobal(() => AlternarEspelho(), "espelhar", "Espelhar a tela do celular");
        atalhoEspelho.Trocar(1 | 4, 0x45, "Alt+Shift+E", true); // Alt+Shift+E abre/fecha o espelhamento
        bandeja.Visible = true;
        rodaBandeja = new RodaBandeja(bandeja, this, async cima =>
        {
            Base.Log("bandeja: roda " + (cima ? "para cima (conectar)" : "para baixo (desconectar)"));
            if (cima && !motorPronto) await AlternarConexaoAsync();
            else if (!cima && motorPronto) await AlternarConexaoAsync();
        });
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, _) => { try { BeginInvoke(() => { AtualizarIcone(ultimaInfo); central?.RenovarAcrilico(OpcBool("acrilico", true)); }); } catch { } };

        relogio.Tick += async (_, _) => await AtualizarStatusCelularAsync(false);
        // bateria: confere a cada 1 s só o INFO do app; mudou o estado (ligou, rápido/lento...) = ícone novo na hora
        relogioBateria.Tick += async (_, _) =>
        {
            if (conferindoBat || verificando || desligado || !motorPronto || ultimaInfo is not { BatChave: not "" } u) return;
            conferindoBat = true;
            InfoCelular? i;
            try { i = await ponte.InfoRapidaAsync(u); }
            finally { conferindoBat = false; }
            if (i != null && i.BatChave != "" && !desligado && motorPronto && ultimaInfo is { } agora && i.BatChave != agora.BatChave && i.CelId == agora.CelId)
                AtualizarIcone(i);
        };
        relogioBateria.Start();
        ponte.AppsMudaram += () => { try { BeginInvoke(SincronizarAtalhos); } catch { } };
        Load += async (_, _) =>
        {
            OuvirSegundaAbertura();
            Programa.DefinirAoPedirAbrir(pkg => { try { BeginInvoke(() => AbrirAppPorAtalho(pkg)); } catch { } });
            BeginInvoke(Hide); // depois do Show do Application.Run
            // PC desligando / fim da sessão: sai direito (avisos, players e som voltam ao normal)
            fimSessao = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM,
                s => { s.Cancel = true; try { BeginInvoke(SairDeVez); } catch { } });
            await IniciarServicosAsync();
            Base.Log(rodaBandeja != null && rodaBandeja.Area(out var ar) ? $"bandeja: ícone na tela em {ar}" : "bandeja: não achei a área do ícone: " + rodaBandeja?.Motivo());
        };
    }

    /// <summary>Segundo clique duplo no Mirra.exe sinaliza aqui: mostra a janela em vez de não fazer nada.</summary>
    void OuvirSegundaAbertura()
    {
        var sinal = Programa.SinalMostrar;
        if (sinal == null) return;
        new Thread(() =>
        {
            while (sinal.WaitOne())
            {
                if (sair || IsDisposed) return;
                try { BeginInvoke(() => { Base.Log("segunda abertura: abrindo a central"); if (central is { Visivel: false }) central.Alternar(); }); } catch { return; }
            }
        }) { IsBackground = true, Name = "Mirra-SegundaAbertura" }.Start();
    }

    /// <summary>Liga os serviços (a página escondida antiga saiu: só gastava um navegador inteiro).</summary>
    async Task IniciarServicosAsync()
    {
        pronto = true;
        clip ??= new SincroniaClip(ponte, this, () => motorPronto && ModBool("notifClip", true));
        if (notif == null)
        {
            notif = new Notificacoes(ponte, () => motorPronto, () => ModBool("notif", true), () => ModBool("notifAviso", true));
            // Cliques que chegaram antes (Windows abriu o Mirra pelo clique) ficam na fila do ativador até aqui
            AtivadorToast.DefinirAoAtivar(a => { try { BeginInvoke(() => Ativado(a)); } catch { } });
        }
        recebidos ??= new Recebidos(ponte, () => motorPronto);
        if (midia == null)
        {
            midia = new Midia(ponte, () => motorPronto, () => ModBool("midia", true) || ModBool("midiaPc", true),
                celNoPc: () => ModBool("midia", true), pcNoCel: () => ModBool("midiaPc", true));
            LigarPlayersNaCentral(midia);
        }
        somPc ??= new SomPcCel(ponte, () => motorPronto, () => ModBool("somPc", false), () => !OpcBool("somPcJunto"));
        atalhosN = AtalhosMenu.Contar();
        await AtualizarStatusCelularAsync(true);
        relogio.Start();
        _ = central!.IniciarAsync(); // já deixa a página pronta para o primeiro clique
    }

    async Task AlternarConexaoAsync()
    {
        if (!pronto || conectando) return;
        if (motorPronto) { Desconectar(); return; }
        conectando = true;
        desligado = false;
        central?.Atualizar();
        Base.Log("conectando pelo ícone da bandeja");
        bandeja.Text = "Mirra · conectando…";
        try
        {
            while (verificando) await Task.Delay(100);
            await AtualizarStatusCelularAsync(true);
        }
        finally { conectando = false; central?.Atualizar(); }
        if (!motorPronto && !desligado && !sair)
        {
            bandeja.Text = "Mirra";
            bandeja.ShowBalloonTip(6000, "Mirra", "Não achei o celular. Confira o Wi-Fi ou o cabo e clique de novo.", ToolTipIcon.Warning);
        }
    }

    void Desconectar()
    {
        Base.Log("desconectado pelo ícone da bandeja");
        desligado = true;
        motorPronto = false;
        autoCel = null;
        pedidosAbrir.Clear();
        foreach (var j in janelasApps.Values.ToList())
        {
            try { j.Close(); } catch { }
        }
        clip?.Cortar();
        notif?.Cortar();
        midia?.Cortar();
        recebidos?.Cortar();
        somPc?.Cortar();
        AtualizarIcone(null);
    }

    bool avisouCheia, avisouBaixa;

    /// <summary>"Avisar no PC" da Central: aviso do Windows uma vez ao chegar em 100% carregando e uma vez ao cair abaixo de 15%.</summary>
    void AvisarBateria(InfoCelular? info)
    {
        if (info == null || !motorPronto || info.Bateria <= 0) return;
        int b = info.Bateria;
        if (b < 100 || !info.Carregando) avisouCheia = false;
        if (b >= 15 || info.Carregando) avisouBaixa = false;
        if (!ModBool("avisosBat", true)) return;
        if (b >= 100 && info.Carregando && !avisouCheia)
        {
            avisouCheia = true;
            bandeja.ShowBalloonTip(8000, "Mirra", $"{info.Nome}: bateria carregada (100%). Pode tirar do carregador.", ToolTipIcon.Info);
        }
        else if (b < 15 && !info.Carregando && !avisouBaixa)
        {
            avisouBaixa = true;
            bandeja.ShowBalloonTip(8000, "Mirra", $"{info.Nome}: bateria baixa ({b}%). Coloque para carregar.", ToolTipIcon.Warning);
        }
    }

    /// <summary>Única indicação de conexão: bateria do celular quando conectado, ícone normal quando não.</summary>
    void AtualizarIcone(InfoCelular? info)
    {
        ultimaInfo = info;
        VerSelo(info);
        central?.Atualizar();
        AvisarBateria(info);
        if (info == null || !motorPronto)
        {
            Piscar(false, 0);
            bandejaLigadoAntes = null;
            RaioBandeja(null, 0, "");
            bandeja.Text = "Mirra";
            if (iconeBateria == null) return;
            bandeja.Icon = Icon;
            IconeBandeja.Liberar(iconeBateria);
            iconeBateria = null;
            desenhado = default;
            return;
        }
        RenovarTelaLigada();
        bandeja.Text = $"{info.Nome}: {info.Bateria}%{(info.Carregando ? " (carregando)" : "")}"; // o número fica na dica, como a bateria do Windows
        var estilo = IconeBandeja.EstiloDe(info.Marca, info.Modelo);
        if (estilo == EstiloBateria.Samsung)
        {
            // Samsung: a própria bateria do One UI, desenhada pelo celular no tamanho da bandeja
            int t = IconeBandeja.Tamanho(DeviceDpi);
            bool claroBarra = !IconeBandeja.BarraEscura();
            // bandeja: modo próprio do celular (cápsula maior, número grosso, raio verde ao carregar; pedido 12/12 22h)
            bool lig = info.BatChave != "" && Ligado(info.BatChave);
            if (lig && bandejaLigadoAntes == false) TocarAnimBandeja(t, claroBarra);
            bandejaLigadoAntes = lig;
            int alta = t * 8; // celular desenha 8x maior; DoPng reduz para t (pedido 12/12: resolução alta)
            var png = BateriaDoCelular(ChaveBateria(info), alta, alta, claroBarra, () => AtualizarIcone(ultimaInfo), "bandeja 1");
            string k = $"{ChaveBateria(info)}|{t}|{claroBarra}";
            // raio pedido junto com a bateria (antes só depois dela chegar = cor nova atrasava)
            var raio = lig ? BateriaDoCelular(ChaveBateria(info), alta, alta, claroBarra, () => AtualizarIcone(ultimaInfo), "bandeja raio") : null;
            if (png != null)
            {
                Piscar(info.BatChave.EndsWith(",p"), t);
                RaioBandeja(raio, t, k);
                if (iconeBateria != null && desenhadoCel == k) return;
                var ant = iconeBateria;
                iconeBateria = IconeBandeja.DoPng(png, t);
                if (!apagadoPisca && timerAnim == null) bandeja.Icon = iconeBateria;
                IconeBandeja.Liberar(ant);
                desenhadoCel = k;
                desenhado = default;
                return;
            }
            if (iconeBateria != null) return; // mantém o atual até o desenho chegar
        }
        var novo = (nivel: info.Bateria, carregando: info.Carregando, tam: IconeBandeja.Tamanho(DeviceDpi), estilo, escuro: IconeBandeja.BarraEscura());
        if (iconeBateria != null && novo == desenhado && desenhadoCel == "") return;
        desenhadoCel = "";
        var anterior = iconeBateria;
        iconeBateria = IconeBandeja.Bateria(novo.nivel, novo.carregando, novo.tam, novo.estilo, novo.escuro);
        bandeja.Icon = iconeBateria;
        IconeBandeja.Liberar(anterior);
        desenhado = novo;
    }

    // Ligou o carregador: animação de ~1 s na bandeja (24 quadros desenhados pelo celular, 42 ms cada), depois volta ao ícone fixo.
    const int QuadrosAnimBandeja = 24;
    bool? bandejaLigadoAntes;
    System.Windows.Forms.Timer? timerAnim;

    void TocarAnimBandeja(int t, bool claro)
    {
        if (timerAnim != null) return;
        _ = Task.Run(async () =>
        {
            var r = await ponte.BateriaAsync(t, t, claro, $"bandeja {QuadrosAnimBandeja}");
            try
            {
                BeginInvoke(() =>
                {
                    var q = r == null ? null : IconeBandeja.Quadros(r.Value.png, t);
                    if (q == null || timerAnim != null || iconeBateria == null) { if (q != null) foreach (var i in q) IconeBandeja.Liberar(i); return; }
                    int n = 0;
                    timerAnim = new System.Windows.Forms.Timer { Interval = 42 };
                    timerAnim.Tick += (_, _) =>
                    {
                        if (n < q.Length && ultimaInfo != null) { bandeja.Icon = q[n++]; return; }
                        timerAnim!.Dispose(); timerAnim = null;
                        bandeja.Icon = iconeBateria ?? Icon;
                        foreach (var i in q) IconeBandeja.Liberar(i);
                    };
                    timerAnim.Start();
                });
            }
            catch { }
        });
    }

    // Carregando: o raio entra no lugar do número por 1,2 s a cada 6 s (raio e número juntos não cabem no ícone de 16-24 px).
    System.Windows.Forms.Timer? timerRaio;
    Icon? iconeRaio;
    string raioK = "";
    int raioTique;

    void RaioBandeja(byte[]? png, int t, string k)
    {
        if (png == null)
        {
            if (timerRaio == null) return;
            timerRaio.Dispose(); timerRaio = null;
            IconeBandeja.Liberar(iconeRaio); iconeRaio = null; raioK = "";
            if (iconeBateria != null && timerAnim == null && !apagadoPisca) bandeja.Icon = iconeBateria;
            return;
        }
        if (raioK != k) { var ant = iconeRaio; iconeRaio = IconeBandeja.DoPng(png, t); raioK = k; IconeBandeja.Liberar(ant); }
        if (timerRaio != null) return;
        raioTique = 0;
        timerRaio = new System.Windows.Forms.Timer { Interval = 600 };
        timerRaio.Tick += (_, _) =>
        {
            if (timerAnim != null || apagadoPisca || iconeBateria == null || iconeRaio == null) return;
            int f = ++raioTique % 10; // 10 x 600 ms = 6 s; tiques 8 e 9 = raio
            bandeja.Icon = f >= 8 ? iconeRaio : iconeBateria;
        };
        timerRaio.Start();
    }

    // Calor/frio sem carregar (SamsungBatteryMeterDrawable.flagBlinkingNeeded): a bateria some e volta a cada 1000 ms.
    System.Windows.Forms.Timer? timerPisca;
    Icon? iconeVazio;
    bool apagadoPisca;

    void Piscar(bool quer, int tam)
    {
        if (!quer)
        {
            if (timerPisca == null) return;
            timerPisca.Dispose(); timerPisca = null;
            if (apagadoPisca && iconeBateria != null) bandeja.Icon = iconeBateria;
            apagadoPisca = false;
            return;
        }
        if (timerPisca != null) return;
        if (iconeVazio == null || iconeVazio.Width != tam) { IconeBandeja.Liberar(iconeVazio); using var b = new Bitmap(tam, tam); iconeVazio = Icon.FromHandle(b.GetHicon()); }
        timerPisca = new System.Windows.Forms.Timer { Interval = 1000 };
        timerPisca.Tick += (_, _) =>
        {
            if (iconeBateria == null || iconeVazio == null) return;
            apagadoPisca = !apagadoPisca;
            bandeja.Icon = apagadoPisca ? iconeVazio : iconeBateria;
        };
        timerPisca.Start();
    }

    /// <summary>
    /// Estado da bateria para saber quando pedir outro desenho. App do celular antigo (sem "batk" no INFO; o app só se atualiza
    /// pelo cabo): nível + carregando, e de 20 em 20 s pede de novo para pegar economia/proteção.
    /// </summary>
    static string ChaveBateria(InfoCelular info) =>
        info.BatChave != "" ? info.BatChave : $"{info.Bateria},{(info.Carregando ? 1 : 0)},t{Environment.TickCount64 / 20000}";

    /// <summary>
    /// Bateria desenhada pelo celular (motor "BATERIA"), guardada por estado+tamanho. Sem desenho ainda: pede em segundo plano,
    /// devolve null e chama pronto() quando chegar.
    /// </summary>
    byte[]? BateriaDoCelular(string chave, int w, int h, bool claro, Action pronto, string modo = "")
    {
        string k = $"{chave}|{w}|{h}|{claro}|{modo}";
        if (batDesenhos.TryGetValue(k, out var b)) return b;
        if (batPedindo.Add(k))
            _ = Task.Run(async () =>
            {
                var r = await ponte.BateriaAsync(w, h, claro, modo);
                try
                {
                    BeginInvoke(() =>
                    {
                        batPedindo.Remove(k);
                        if (r == null) { Base.Log($"bateria do celular: sem desenho ({w}x{h})"); return; }
                        if (batDesenhos.Count == 0) Base.Log($"bateria do celular: desenho {r.Value.chave} {w}x{h} ({r.Value.png.Length} B)");
                        if (batDesenhos.Count > 40) batDesenhos.Clear();
                        batDesenhos[k] = r.Value.png;
                        if (r.Value.chave.Contains(',')) batDesenhos[$"{r.Value.chave}|{w}|{h}|{claro}|{modo}"] = r.Value.png;
                        pronto();
                    });
                }
                catch { }
            });
        return null;
    }

    async Task AtualizarStatusCelularAsync(bool tentarSubirMotor)
    {
        if (!pronto || verificando || desligado) return;
        verificando = true;
        InfoCelular info;
        try { info = await ponte.VerificarAsync(tentarSubirMotor); }
        finally { verificando = false; }
        if (ponte.IpCelular != ipSalvo && ponte.IpCelular != null)
        {
            ipSalvo = ponte.IpCelular;
            estadoSalvo["ip"] = JsonSerializer.SerializeToElement(ipSalvo);
            Base.SalvarEstado(estadoSalvo);
        }
        if (desligado) return; // desconectou enquanto a consulta estava no ar
        motorPronto = info.Conectado && info.MotorAtivo;
        if (motorPronto && autoCel == null) _ = LerAutoinicioAsync();
        if (motorPronto) { if (estadoCel == null) RelerCelular(); else Vigiar(); } // botões sempre em dia: a Central abre já certa
        else PararVigia();
        AtualizarIcone(info);
        if (!info.Conectado)
        {
            AtenderPedidosAbrir();
            return;
        }
        {
AtenderPedidosAbrir();
            if (motorPronto) _ = ponte.ConferirMudancasAsync();
        }
    }

    bool ModBool(string chave, bool padrao)
    {
        if (estadoSalvo.TryGetValue("mod", out var m) && m.ValueKind == JsonValueKind.Object && m.TryGetProperty(chave, out var v))
        {
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
        }
        return padrao;
    }

    /// <summary>Clique numa notificação do Windows (corpo, botão ou resposta).</summary>
    void Ativado(Ativacao a)
    {
        if (a.Pkg == Recebidos.Pkg) { recebidos?.Clicado(a); return; }
        if (notif == null) { Base.Log("notif: clique antes do módulo existir"); return; }
        switch (a.Acao)
        {
            case "resp":
                notif.Responder(a.Chave, a.Indice, a.Texto ?? "");
                break;
            case "acao":
                notif.Acao(a.Chave, a.Indice);
                break;
            case "abrir":
                notif.MarcarAtivada(a.Chave);
                AbrirAppPorAtalho(a.Pkg, a.Chave, a.Indice);
                break;
            case "app": AbrirAppPorAtalho(a.Pkg); break; // "mostrar o programa" no player do Plasma
        }
    }

    int sincronizando;

    /// <summary>Pasta "Apps do celular" no Menu Iniciar igual à lista do celular (sempre, pedido dele 21/nov).</summary>
    void SincronizarAtalhos()
    {
        if (Interlocked.Exchange(ref sincronizando, 1) == 1) return;
        var apps = ponte.Apps.ToList();
        _ = Task.Run(() =>
        {
            int n = 0;
            try { n = apps.Count > 0 ? AtalhosMenu.Sincronizar(apps) : AtalhosMenu.Contar(); }
            catch (Exception e) { Base.Log("sincronizar atalhos: " + e.Message); }
            finally { Volatile.Write(ref sincronizando, 0); }
            try { BeginInvoke(() => atalhosN = n); } catch { }
        });
    }

    /// <summary>Atalho do Menu Iniciar clicado: abre o app em janela própria assim que o celular e o motor estiverem prontos.</summary>
    void AbrirAppPorAtalho(string pkg, string? k = null, int i = -1)
    {
        Base.Log("atalho pediu: " + pkg + (k != null ? " (notificação)" : ""));
        if (janelasApps.TryGetValue(pkg, out var j) && !j.IsDisposed)
        {
            if (k != null) j.AbrirNotificacao(k, i);
            AbrirJanelaDoApp(pkg, j.Text); // já aberta: só traz para frente
            return;
        }
        pedidosAbrir.RemoveAll(p => p.pkg == pkg);
        pedidosAbrir.Add((pkg, DateTime.UtcNow, k, i));
        desligado = false; // pedir um app reconecta
        if (motorPronto) AtenderPedidosAbrir();
        else _ = AtualizarStatusCelularAsync(true);
    }

    void AtenderPedidosAbrir()
    {
        if (pedidosAbrir.Count == 0) return;
        foreach (var (pkg, quando, k, i) in pedidosAbrir.ToList())
        {
            double seg = (DateTime.UtcNow - quando).TotalSeconds;
            string? nomeApp = ponte.Apps.FirstOrDefault(a => a.id == pkg)?.nome ?? AtalhosMenu.NomeDoAtalho(pkg);
            if (motorPronto && (nomeApp != null || seg > 6))
            {
                pedidosAbrir.RemoveAll(p => p.pkg == pkg);
                AbrirJanelaDoApp(pkg, nomeApp ?? pkg, k, i);
            }
            else if (seg > 15)
            {
                pedidosAbrir.RemoveAll(p => p.pkg == pkg);
                string nome = AtalhosMenu.NomeDoAtalho(pkg) ?? pkg;
                bandeja.ShowBalloonTip(6000, "Mirra", motorPronto
                    ? $"Não deu para abrir {nome}."
                    : $"Não deu para abrir {nome}: o celular não está conectado ao Mirra. Confira o Wi-Fi ou o cabo e tente de novo.", ToolTipIcon.Warning);
                Base.Log($"atalho {pkg}: desistiu (motor={motorPronto})");
            }
        }
        if (pedidosAbrir.Count > 0 && !relogioRapido)
        {
            // Enquanto espera o celular, confere a cada 1 s em vez de 3 s
            relogioRapido = true;
            relogio.Interval = 1000;
        }
        else if (pedidosAbrir.Count == 0 && relogioRapido)
        {
            relogioRapido = false;
            relogio.Interval = 3000;
        }
    }
    bool relogioRapido;

    const string ID_ESPELHO = "@tela";
    AtalhoGlobal? atalhoEspelho;

    /// <summary>Espelhamento da tela inteira do celular (botão Espelhar da Central, Alt+Shift+E): abre ou, se já aberto, fecha.</summary>
    internal void AlternarEspelho()
    {
        if (janelasApps.TryGetValue(ID_ESPELHO, out var j) && !j.IsDisposed) { Base.Log("espelho: fechar"); j.Close(); return; }
        if (!motorPronto)
        {
            bandeja.ShowBalloonTip(6000, "Mirra", "Não deu para espelhar: o celular não está conectado ao Mirra.", ToolTipIcon.Warning);
            return;
        }
        central?.Esconder();
        AbrirJanelaDoApp(ID_ESPELHO, "Tela do celular");
    }

    const string ID_CAMERA = "@camera";

    /// <summary>Webcam (botão Câmera da Central): abre a prévia e a câmera "Mirra" do Windows; se já aberta, fecha.</summary>
    internal void AlternarCamera()
    {
        if (janelasApps.TryGetValue(ID_CAMERA, out var j) && !j.IsDisposed) { Base.Log("webcam: fechar"); j.Close(); return; }
        if (!motorPronto)
        {
            bandeja.ShowBalloonTip(6000, "Mirra", "Não deu para abrir a câmera: o celular não está conectado ao Mirra.", ToolTipIcon.Warning);
            return;
        }
        central?.Esconder();
        AbrirJanelaDoApp(ID_CAMERA, "Câmera do celular");
    }

    int OpcInt(string chave, int padrao) =>
        estadoSalvo.TryGetValue("opc", out var o) && o.ValueKind == JsonValueKind.Object && o.TryGetProperty(chave, out var v)
            && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : padrao;

    /// <summary>Opção da webcam mudou (menu da Central ou da prévia): salva e, com a prévia aberta, manda na hora.</summary>
    void CameraOpcMudou(string chave, int valor, bool daJanela)
    {
        var opc = estadoSalvo.TryGetValue("opc", out var o) && o.ValueKind == JsonValueKind.Object ? JsonObject.Create(o)! : new JsonObject();
        opc[chave] = chave is "camAuto" or "camLimite" or "camTraseira" or "camRetrato" or "camQr"
            ? JsonValue.Create(valor != 0) : JsonValue.Create(valor);
        estadoSalvo["opc"] = JsonSerializer.SerializeToElement(opc);
        Base.SalvarEstado(estadoSalvo);
        if (daJanela || !janelasApps.TryGetValue(ID_CAMERA, out var j) || j.IsDisposed) return;
        j.MudarOpcaoCamera(chave, valor);
    }

    /// <summary>Opções do menu do botão Espelhar (clique direito na Central), em bits para o motor.</summary>
    int BitsEspelho() => (OpcBool("espSom") ? 1 : 0) | (OpcBool("espApaga", true) ? 4 : 0) | (OpcBool("espBloq", true) ? 8 : 0);

    /// <summary>Opção do espelho mudou: "sempre por cima" vale na hora; som e apagar reabrem o espelho se estiver aberto.</summary>
    void EspelhoOpcMudou(string chave)
    {
        if (!janelasApps.TryGetValue(ID_ESPELHO, out var j) || j.IsDisposed) return;
        if (chave == "espTopo") { j.TopMost = OpcBool("espTopo"); return; }
        if (chave == "espBloq") return; // só vale ao fechar; o motor recebe na próxima abertura
        reabrindoEspelho = true;
        try { j.Close(); } finally { reabrindoEspelho = false; }
        AbrirJanelaDoApp(ID_ESPELHO, "Tela do celular");
    }
    bool reabrindoEspelho;

    void AbrirJanelaDoApp(string id, string nome, string? notifK = null, int notifI = -1)
    {
        if (janelasApps.TryGetValue(id, out var existente) && !existente.IsDisposed)
        {
            Frente.Trazer(existente);
            Programa.JanelaAberta(id, existente.Handle);
            return;
        }
        string? icB64 = ponte.Apps.FirstOrDefault(a => a.id == id)?.icone;
        var jan = new JanelaApp(ponte, id, nome, icB64) { NotifChave = notifK, NotifIdx = notifI, ModoEspelho = BitsEspelho() };
        if (id == ID_ESPELHO) jan.TopMost = OpcBool("espTopo");
        if (id == ID_CAMERA)
        {
            jan.CamZoom = OpcInt("camZoom", 50); jan.CamAuto = OpcBool("camAuto", true);
            jan.CamLimite = OpcBool("camLimite", true); jan.CamTraseira = OpcBool("camTraseira");
            jan.CamZoomL = OpcInt("camZoomL", 0); jan.CamPosX = OpcInt("camPosX", 0); jan.CamPosY = OpcInt("camPosY", 0);
            jan.CamGiro = 0; jan.CamEspelho = OpcInt("camEspelhoJan", 1); jan.CamRetrato = OpcBool("camRetrato"); jan.CamQr = OpcBool("camQr", true);
            jan.CamOpcaoMudou = (k, v) => CameraOpcMudou(k, v, true);
            jan.CamOpcLer = OpcInt;
            jan.PrepararCamera();
        }
        janelasApps[id] = jan;
        if (id != ID_ESPELHO && id != ID_CAMERA) GuardarRecente(id);
        jan.FormClosed += (_, _) =>
        {
            janelasApps.Remove(id);
            // espelho fechado de verdade (não reaberto por troca de opção) com "bloquear ao fechar": bloqueia o celular
            if (id == ID_ESPELHO && !reabrindoEspelho && OpcBool("espBloq", true) && motorPronto) _ = AjustarAsync("tela", "0");
        };
        jan.Show();
        Frente.Trazer(jan);
        Programa.JanelaAberta(id, jan.Handle);
        Base.Log($"janela propria aberta: {nome} ({id})");
    }

    void SairDeVez()
    {
        sair = true;
        relogio.Stop();
        foreach (var j in janelasApps.Values.ToList())
        {
            try { j.Close(); } catch { }
        }
        rodaBandeja?.Dispose();
        atalho?.Dispose();
        atalhoEspelho?.Dispose();
        bandeja.Visible = false;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!sair && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        rodaBandeja?.Dispose();
        atalho?.Dispose();
        atalhoEspelho?.Dispose();
        bandeja.Visible = false;
        relogio.Stop();
        clip?.Dispose();
        notif?.Dispose();
        recebidos?.Dispose();
        central?.Dispose();
        ajustes?.Dispose();
        midia?.Dispose();
        somPc?.Dispose();
        base.OnFormClosing(e);
    }
}
