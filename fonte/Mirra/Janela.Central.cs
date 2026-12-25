using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mirra;

/// <summary>O que a Central (botão direito na bandeja) mostra e faz.</summary>
sealed partial class Janela
{
    PainelCentral? central;
    JanelaAjustes? ajustes;
    InfoCelular? ultimaInfo;
    List<PlayerCel> players = [];
    readonly Dictionary<string, byte[]> artesCentral = [];
    readonly HashSet<string> artesEnviadas = [];

    JsonNode? estadoCel;
    bool lendoCel;

    // Mudança pedida e ainda não vista no celular: o painel mostra o valor novo até o celular confirmar
    // (ou até o prazo), para o botão não voltar ao estado velho no meio do caminho.
    readonly Dictionary<string, (bool tile, JsonNode valor, long ate)> pendentes = [];

    static (bool tile, string chave)? CaminhoAjuste(string id) => id switch
    {
        "wifi" or "dados" or "bt" or "aviao" or "dnd" or "economia" or "protbat" or "acordado" or "rotacao" or "som" or "lanterna" or "hotspot" => (true, id),
        "brilho" or "volume" => (false, id),
        "lanterna-nivel" => (false, "lanternaNivel"),
        "achar" => (false, "tocando"),
        "tela" => (false, "tela"),
        _ => null,
    };

    // "eco.hz" = opção da sub-tela Economia (fica em cel.eco)
    static JsonNode? Ler(JsonNode? cel, bool tile, string chave) =>
        chave.StartsWith("eco.") ? cel?["eco"]?[chave[4..]] : tile ? cel?["t"]?[chave] : cel?[chave];

    static bool Igual(JsonNode? real, JsonNode esperado, string chave) =>
        chave is "brilho" or "volume"
            ? real is JsonValue r && r.TryGetValue(out int a) && Math.Abs(a - esperado.GetValue<int>()) <= 7
            : JsonNode.DeepEquals(real, esperado);

    void ConferirPendentes()
    {
        long agora = Environment.TickCount64;
        foreach (var (k, p) in pendentes.ToList())
            if (agora > p.ate || Igual(Ler(estadoCel, p.tile, k), p.valor, k)) pendentes.Remove(k);
    }

    async void RelerCelular()
    {
        Vigiar(); // ao abrir a Central (e se a ligação ao vivo cair, de novo a cada 2 s)
        if (lendoCel || !motorPronto) return;
        lendoCel = true;
        try
        {
            if (await ponte.ControleAsync("ESTADO") is { } l && l.StartsWith('{')) estadoCel = JsonNode.Parse(l);
            ConferirPendentes();
            central?.Atualizar();
        }
        catch (Exception e) { Base.Log("central: estado do celular: " + e.Message); }
        finally { lendoCel = false; }
    }

    /* ---------- ao vivo: uma ligação "VIGIAR" enquanto a Central está aberta ----------
       O celular manda os botões, o brilho e o volume a cada mudança (olha a cada 120 ms); o arrasto dos
       deslizadores vai pela mesma ligação, sem abrir uma conexão cifrada por valor. */
    TcpSeguro? vigia;
    readonly SemaphoreSlim vigiaEscreve = new(1, 1);
    bool vigiando, vigiaFalhou;

    async void Vigiar()
    {
        // fica ligada o tempo todo com o celular conectado (o celular só lê uns ajustes a cada 120 ms): assim a Central
        // e os Ajustes já abrem com os botões certos, sem esperar uma leitura nova
        if (vigiando || !motorPronto) return;
        vigiando = true;
        TcpSeguro? cli = null;
        try
        {
            cli = await ponte.ConectarMotorAsync(4000);
            if (cli == null) return;
            await cli.Fluxo.WriteAsync(System.Text.Encoding.UTF8.GetBytes($"VIGIAR\nRITMO {Ritmo}\n"));
            vigia = cli;
            using var sr = new StreamReader(cli.Fluxo, System.Text.Encoding.UTF8);
            vigiaFalhou = false;
            while (motorPronto)
            {
                // o celular manda pelo menos a cada 3 s; 6 s calado = ligação morta
                string? l = await sr.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(6));
                if (l == null) break;
                if (l.StartsWith('{') && JsonNode.Parse(l) is JsonObject v) Mesclar(v);
            }
        }
        catch (Exception e) when (e is not ObjectDisposedException) { if (!vigiaFalhou) Base.Log("central: ao vivo: " + e.Message); vigiaFalhou = true; }
        catch (ObjectDisposedException) { }
        finally
        {
            vigia = null;
            try { cli?.Dispose(); } catch { }
            vigiando = false;
        }
    }

    void PararVigia() { try { vigia?.Dispose(); } catch { } }

    // Ritmo da leitura ao vivo no celular: 120 ms com a Central aberta; fechada, 2 s (os botões ficam quase em dia e o
    // celular gasta ~16x menos; ao abrir, a primeira leitura vem na hora)
    bool centralAberta;
    int Ritmo => centralAberta ? 120 : 2000;

    async void RitmoVigia(bool aberta)
    {
        centralAberta = aberta;
        if (vigia is not { } g) return;
        await vigiaEscreve.WaitAsync();
        try { await g.Fluxo.WriteAsync(System.Text.Encoding.UTF8.GetBytes($"RITMO {Ritmo}\n")); }
        catch { }
        finally { vigiaEscreve.Release(); }
    }

    /// <summary>Junta a leitura ao vivo no último ESTADO completo (que traz o resto: rede, aparelhos, memória...).</summary>
    void Mesclar(JsonObject v)
    {
        if (estadoCel is not JsonObject c) return;
        foreach (var (k, n) in v)
        {
            if (k == "t" && n is JsonObject t)
            {
                if (c["t"] is not JsonObject ct) c["t"] = ct = new JsonObject();
                foreach (var (tk, tn) in t) ct[tk] = tn?.DeepClone();
            }
            else c[k] = n?.DeepClone();
        }
        ConferirPendentes();
        central?.Atualizar();
    }

    /// <summary>Deslizador sendo arrastado: manda ao celular só o valor mais recente, um comando por vez.</summary>
    readonly Dictionary<string, string> vivoQuer = [], vivoFoi = [];
    readonly Dictionary<string, Task> vivoLaco = [];
    void AjusteVivo(string id, string valor)
    {
        if (id is not ("brilho" or "volume")) return;
        vivoQuer[id] = valor;
        if (CaminhoAjuste(id) is (bool tile, string chave))
            pendentes[chave] = (tile, JsonValue.Create(int.TryParse(valor, out int n) ? n : 0), Environment.TickCount64 + 10000);
        if (vivoLaco.TryGetValue(id, out var t) && !t.IsCompleted) return;
        vivoLaco[id] = LacoVivoAsync(id);
    }
    async Task LacoVivoAsync(string id)
    {
        while (vivoQuer.TryGetValue(id, out var v) && (!vivoFoi.TryGetValue(id, out var f) || f != v))
        {
            vivoFoi[id] = v;
            if (vigia is { } g)
            {
                await vigiaEscreve.WaitAsync();
                try { await g.Fluxo.WriteAsync(System.Text.Encoding.UTF8.GetBytes($"AJUSTE {id} {v}\n")); continue; }
                catch { } // ligação ao vivo caiu: vai pelo caminho normal
                finally { vigiaEscreve.Release(); }
            }
            await ponte.ControleAsync($"AJUSTE {id} {v}", 3000);
        }
    }

    async Task AjustarAsync(string id, string valor)
    {
        // o valor final espera o último valor "ao vivo" chegar, para não chegar antes dele
        if (vivoLaco.TryGetValue(id, out var vivo)) { vivoQuer[id] = valor; await vivo; vivoLaco.Remove(id); vivoQuer.Remove(id); vivoFoi.Remove(id); }
        if (CaminhoAjuste(id) is (bool tile, string chave))
        {
            JsonNode novo = chave is "som" or "brilho" or "volume" or "lanternaNivel" ? JsonValue.Create(int.TryParse(valor, out int n) ? n : 0) : JsonValue.Create(valor == "1");
            pendentes[chave] = (tile, novo, Environment.TickCount64 + 10000);
            if (chave == "lanternaNivel") pendentes["lanterna"] = (true, JsonValue.Create(true), Environment.TickCount64 + 10000); // escolher o nível acende
            central?.Atualizar();
        }
        if (id == "eco-opc" && valor.Split(' ') is [var ek, var ev])
        {
            // segura o interruptor até o celular confirmar (senão a leitura ao vivo o volta ao velho); a Samsung muda
            // a outra junto: CPU 70% exige Suavidade padrão
            long ate = Environment.TickCount64 + 10000;
            pendentes["eco." + ek] = (false, JsonValue.Create(ev == "1"), ate);
            if (ek == "cpu" && ev == "1") pendentes["eco.hz"] = (false, JsonValue.Create(true), ate);
            if (ek == "hz" && ev == "0") pendentes["eco.cpu"] = (false, JsonValue.Create(false), ate);
            central?.Atualizar();
        }
        if (id == "acordado")
        {
            if (valor != "1") telaAte = 0;
            estadoSalvo["telaLigada"] = JsonSerializer.SerializeToElement(valor == "1");
            Base.SalvarEstado(estadoSalvo);
            renovouTela = Environment.TickCount64;
        }
        var resp = await ponte.ControleAsync($"AJUSTE {id} {valor}", 12000);
        if (resp != "OK")
        {
            Base.Log($"ajuste {id} {(id == "rede-nova" ? "(senha)" : valor)}: {resp ?? "sem resposta"}");
            if (CaminhoAjuste(id) is (_, string c)) pendentes.Remove(c);
            if (id == "eco-opc") foreach (var k in pendentes.Keys.Where(k => k.StartsWith("eco.")).ToList()) pendentes.Remove(k);
            // motor antigo no celular não conhece as opções novas: só atualiza pelo cabo (ADB)
            bool velho = resp == "ERRO IllegalArgumentException" && id is "dnd-tempo" or "rede-nova" or "esquecer" or "abrir" or "bt-soltar" or "rotacao-fixa" or "lanterna-nivel" or "eco-opc";
            AvisoCentral(velho ? "Ligue o cabo USB uma vez para atualizar o celular" : "O celular não aceitou", "aviso");
            RelerCelular();
            return;
        }
        // relê até o celular mostrar o valor novo (o Wi-Fi e o ponto de acesso levam alguns segundos)
        for (int i = 0; i < 12 && (CaminhoAjuste(id) is (_, string ch) ? pendentes.ContainsKey(ch) : id == "eco-opc" && pendentes.Keys.Any(k => k.StartsWith("eco."))); i++)
        {
            await Task.Delay(i == 0 ? 250 : 800);
            RelerCelular();
        }
    }

    /// <summary>"Tela ligada": o motor segura a tela acesa por 90 s; renovado enquanto o PC estiver conectado.</summary>
    long renovouTela, telaAte; // telaAte: fim do "Tela acesa por X" do clique direito (0 = enquanto conectado)
    void RenovarTelaLigada()
    {
        if (!motorPronto || !(estadoSalvo.TryGetValue("telaLigada", out var t) && t.ValueKind == JsonValueKind.True)) return;
        if (telaAte > 0 && Environment.TickCount64 > telaAte) { telaAte = 0; _ = AjustarAsync("acordado", "0"); return; }
        if (Environment.TickCount64 - renovouTela < 30000) return;
        renovouTela = Environment.TickCount64;
        _ = ponte.ControleAsync("AJUSTE acordado 1");
    }

    void AvisoCentral(string texto, string icone = "check") => central?.Enviar(new JsonObject { ["tipo"] = "aviso", ["texto"] = texto, ["icone"] = icone });

    async Task EnviarArquivosAsync(IReadOnlyList<string> caminhos)
    {
        if (caminhos.Count == 0) return;
        AvisoCentral("Enviando…", "enviar");
        int ok = 0;
        foreach (var c in caminhos)
            if (File.Exists(c) && await ponte.EnviarArquivoAsync(c)) ok++;
        AvisoCentral(ok == caminhos.Count ? "Enviado para Download" : "Não deu para enviar", ok == caminhos.Count ? "check" : "aviso");
    }

    void LigarPlayersNaCentral(Midia m) => m.Mudou += l =>
    {
        // roda na thread da Midia: copia as capas agora (o dicionário dela só muda lá)
        var capas = new Dictionary<string, byte[]>();
        foreach (var p in l)
            if (m.Arte(p.Art) is byte[] a) capas[p.Art!] = a;
        try
        {
            BeginInvoke(() =>
            {
                players = l;
                foreach (var (h, b) in capas) artesCentral[h] = b;
                central?.Atualizar();
            });
        }
        catch { }
    };

    /// <summary>Tema e cor de destaque do Windows para a Central seguir o sistema (painéis da barra seguem SystemUsesLightTheme).</summary>
    internal static JsonObject TemaWindows()
    {
        // o Plasma tem uma cor de destaque só: os tons claros e escuros saem dela
        uint u = Mirra.Linux.N.mq_destaque(); int r = (int)(u >> 16) & 255, g = (int)(u >> 8) & 255, b = (int)u & 255;
        string Tom(int alvo, double q) { int M(int c) => (int)Math.Round(c + (alvo - c) * q); return $"#{M(r):X2}{M(g):X2}{M(b):X2}"; }
        return new JsonObject
        {
            ["claro"] = !IconeBandeja.BarraEscura(),
            ["l2"] = Tom(255, .30),
            ["l3"] = Tom(255, .55),
            ["d1"] = Tom(0, .30),
            ["d2"] = Tom(0, .50),
        };
    }

    /// <summary>Samsung: bateria do One UI desenhada pelo celular para o cabeçalho da Central (AltBatCentral px de altura na escala do Windows).</summary>
    const int AltBatCentral = 18;
    string? BateriaCentral(bool conectado)
    {
        var info = ultimaInfo;
        if (!conectado || info == null || IconeBandeja.EstiloDe(info.Marca, info.Modelo) != EstiloBateria.Samsung) return null;
        int h = (int)Math.Round(AltBatCentral * IconeBandeja.DpiBarra(DeviceDpi) / 96.0);
        bool claro = !IconeBandeja.BarraEscura();
        var png = BateriaDoCelular(ChaveBateria(info), h * 3, h, claro, () => central?.Atualizar());
        PedirOnda(h / 16f);
        return png == null ? null : "data:image/png;base64," + Convert.ToBase64String(png);
    }

    // Selo de carregando do One UI (SamsungBatteryStatusChip): ao ligar o carregador com a Central aberta. A onda (Lottie do
    // SystemUI desenhada pelo celular) vem uma vez por tamanho; raio + número vêm na hora, no nível atual.
    const int QuadrosOnda = 216; // 3,6 s a 60 por segundo: aparece + 3000 ms + some
    bool? ligadoAntes;
    long chipId;
    JsonObject? chipAtual;
    string? ondaUrl;
    float ondaU;
    bool pedindoOnda;

    long chipAte;

    static bool Ligado(string chave) { var p = chave.Split(','); return p.Length > 1 && p[1].Length > 0 && p[1][0] == '1'; }

    void PedirOnda(float u)
    {
        if (pedindoOnda || (ondaUrl != null && Math.Abs(ondaU - u) < 0.01f)) return;
        pedindoOnda = true;
        _ = Task.Run(async () =>
        {
            var w = await ponte.OndaAsync(u, QuadrosOnda);
            try
            {
                BeginInvoke(() =>
                {
                    pedindoOnda = false;
                    if (w == null) return;
                    ondaUrl = "data:image/webp;base64," + Convert.ToBase64String(w);
                    ondaU = u;
                    Base.Log($"selo: onda {u:0.##} ({w.Length / 1024} KB)");
                });
            }
            catch { }
        });
    }

    /// <summary>Chamado a cada INFO: carregador ligado agora (antes não) com a Central aberta = toca o selo.</summary>
    void VerSelo(InfoCelular? info)
    {
        if (info == null || info.BatChave == "" || IconeBandeja.EstiloDe(info.Marca, info.Modelo) != EstiloBateria.Samsung) { ligadoAntes = null; return; }
        bool lig = Ligado(info.BatChave), antes = ligadoAntes ?? lig;
        ligadoAntes = lig;
        if (!lig || antes || central == null || !central.Visivel) return;
        int h = (int)Math.Round(AltBatCentral * IconeBandeja.DpiBarra(DeviceDpi) / 96.0);
        float u = h / 16f;
        bool claro = !IconeBandeja.BarraEscura();
        _ = Task.Run(async () =>
        {
            var r = await ponte.ChipAsync(u, claro);
            try
            {
                BeginInvoke(() =>
                {
                    if (r == null) return;
                    int nivel = int.TryParse(r.Value.chave.Split(',')[0], out var n) ? n : info.Bateria;
                    chipAtual = new JsonObject
                    {
                        ["id"] = ++chipId, ["png"] = "data:image/png;base64," + Convert.ToBase64String(r.Value.png), ["onda"] = ondaUrl,
                        ["u"] = u, ["nivel"] = nivel, ["claro"] = claro, ["quadros"] = QuadrosOnda,
                    };
                    chipAte = Environment.TickCount64 + 4000;
                    central?.Atualizar();
                });
            }
            catch { }
        });
    }

    JsonObject EstadoCentral()
    {
        bool conectado = motorPronto && ultimaInfo != null;
        var novas = new JsonObject();
        var tocando = new JsonArray();
        foreach (var p in conectado ? players : [])
        {
            if (p.Art != null && artesCentral.TryGetValue(p.Art, out var b) && artesEnviadas.Add(p.Art))
            {
                string mime = b.Length > 2 && b[0] == 0xFF && b[1] == 0xD8 ? "image/jpeg" : b.Length > 11 && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' ? "image/webp" : "image/png";
                novas[p.Art] = $"data:{mime};base64,{Convert.ToBase64String(b)}";
            }
            tocando.Add(new JsonObject { ["id"] = p.Id, ["app"] = p.App, ["ti"] = p.Ti, ["ar"] = p.Ar, ["art"] = p.Art, ["dur"] = p.Dur, ["pos"] = p.PosAgora, ["st"] = p.St });
        }

        JsonObject App(string id, string? nome = null)
        {
            var a = ponte.Apps.FirstOrDefault(x => x.id == id);
            return new JsonObject { ["id"] = id, ["nome"] = a?.nome ?? nome ?? AtalhosMenu.NomeDoAtalho(id) ?? id, ["icone"] = a?.icone };
        }
        var abertos = janelasApps.Where(x => !x.Value.IsDisposed).ToList();

        return new JsonObject
        {
            ["tipo"] = "estado",
            ["tema"] = TemaWindows(),
            ["acrilico"] = PainelCentral.Acrilico,
            ["conectado"] = conectado,
            ["conectando"] = conectando,
            ["nome"] = ultimaInfo?.Nome ?? "Mirra",
            ["bat"] = ultimaInfo?.Bateria ?? 0,
            ["carregando"] = ultimaInfo?.Carregando ?? false,
            ["batPng"] = BateriaCentral(conectado),
            ["batDpr"] = IconeBandeja.DpiBarra(DeviceDpi) / 96.0,
            ["batPisca"] = ultimaInfo?.BatChave.EndsWith(",p") == true,
            ["chip"] = Environment.TickCount64 < chipAte ? chipAtual?.DeepClone() : null, // a página toca uma vez por id
            ["temp"] = ultimaInfo?.Temp ?? 0,
            // ajustes do Mirra (página Mirra da Central; a janela antiga não abre mais)
            ["opc"] = new JsonObject { ["win"] = OpcBool("win"), ["rap"] = OpcBool("rap"), ["atalho"] = OpcBool("atalho", true), ["auto"] = autoCel == true, ["acrilico"] = OpcBool("acrilico", true),
                ["espApaga"] = OpcBool("espApaga", true), ["espBloq"] = OpcBool("espBloq", true), ["espSom"] = OpcBool("espSom"), ["espTopo"] = OpcBool("espTopo"), ["somPcJunto"] = OpcBool("somPcJunto"),
                ["camZoom"] = OpcInt("camZoom", 50), ["camAuto"] = OpcBool("camAuto", true), ["camLimite"] = OpcBool("camLimite", true), ["camTraseira"] = OpcBool("camTraseira") },
            ["tecla"] = atalho?.Nome ?? AtalhoGlobal.NomePadrao,
            ["versao"] = typeof(Janela).Assembly.GetName().Version?.ToString(3) ?? "",
            ["atalhos"] = atalhosN,
            ["ip"] = ponte.IpCelular ?? "",
            ["motor"] = motorPronto,
            ["mod"] = new JsonObject { ["notifClip"] = ModBool("notifClip", true), ["notif"] = ModBool("notif", true), ["notifAviso"] = ModBool("notifAviso", true), ["midia"] = ModBool("midia", true), ["midiaPc"] = ModBool("midiaPc", true), ["somPc"] = ModBool("somPc", false), ["avisosBat"] = ModBool("avisosBat", true) },
            ["players"] = tocando,
            ["artes"] = novas,
            ["abertos"] = new JsonArray(abertos.Select(x => (JsonNode)App(x.Key, x.Value.Text)).ToArray()),
            ["cel"] = conectado ? ComPendentes() : null,
            // só para os avisos de risco (desligar Wi-Fi etc.); nunca é mostrado
            ["via"] = ultimaInfo?.Via is { } v ? v.Contains("Cabo") ? "cabo" : v.Contains("Wi-Fi") ? "wifi" : "internet" : "",
            ["celulares"] = new JsonArray(Pareamento.Lista.Select(c => (JsonNode)new JsonObject { ["id"] = c.Id, ["nome"] = c.Nome, ["atual"] = c.Id == Pareamento.Escolhido }).ToArray()),
            ["naoPareado"] = !conectado && (DateTime.UtcNow - ponte.NaoPareado).TotalSeconds < 15,
            // ordem dos botões rápidos que ele montou pelo lápis (null = a padrão da página)
            ["ordem"] = estadoSalvo.TryGetValue("ordem", out var ord) && ord.ValueKind == JsonValueKind.Array ? JsonNode.Parse(ord.GetRawText()) : null,
            ["recentes"] = new JsonArray(Recentes().Where(id => abertos.All(x => x.Key != id)).Select(id => (JsonNode)App(id)).ToArray()),
        };
    }

    JsonNode? ComPendentes()
    {
        if (estadoCel?.DeepClone() is not JsonObject c) return null;
        foreach (var (k, p) in pendentes)
        {
            if (k.StartsWith("eco.")) { if (c["eco"] is JsonObject e) e[k[4..]] = p.valor.DeepClone(); continue; }
            var alvo = p.tile ? c["t"] as JsonObject : c;
            if (alvo != null) alvo[k] = p.valor.DeepClone();
        }
        return c;
    }

    /// <summary>Um celular por vez: solta o atual (fecha as janelas dele) e conecta no escolhido.</summary>
    async Task TrocarCelularAsync(string id)
    {
        if (Pareamento.De(id) is not { } c) return;
        if (Pareamento.Escolhido == id && motorPronto) return;
        if (motorPronto) Desconectar();
        Pareamento.Escolher(id);
        ponte.IpCelular = c.Ip;
        AvisoCentral("Conectando no " + c.Nome, "gira");
        await AlternarConexaoAsync();
    }

    /// <summary>Pareou (QR code ou cabo): fecha a tela do QR e conecta se ainda não estiver.</summary>
    void AoParear(string id, string via)
    {
        try
        {
            BeginInvoke(async () =>
            {
                central?.Enviar(new JsonObject { ["tipo"] = "pareado", ["texto"] = "Celular pareado" });
                central?.Atualizar();
                if (!motorPronto && !conectando) await AlternarConexaoAsync();
            });
        }
        catch { }
    }

    List<string> Recentes() =>
        estadoSalvo.TryGetValue("recentes", out var r) && r.ValueKind == JsonValueKind.Array
            ? r.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList()
            : [];

    void GuardarRecente(string id)
    {
        var l = Recentes();
        l.Remove(id);
        l.Insert(0, id);
        estadoSalvo["recentes"] = JsonSerializer.SerializeToElement(l.Take(8));
        Base.SalvarEstado(estadoSalvo);
    }

    /// <summary>Resposta de endereço/pareamento: vai para a Central (que repassa aos Ajustes).</summary>
    void ResponderTelas(string tipo, bool ok, string msg)
    {
        central?.Enviar(new JsonObject { ["tipo"] = tipo, ["ok"] = ok, ["msg"] = msg });
    }

    void AtivarMotor()
    {
        desligado = false;
        _ = Task.Run(async () =>
        {
            bool ok = await ponte.SubirMotorAsync();
            BeginInvoke(async () =>
            {
                if (!ok)
                {
                    // sem código: os Ajustes abrem (se ainda não estão) na página do motor e mostram o aviso lá
                    if (ajustes != null && !ajustes.Visivel) await ajustes.MostrarAsync("motor");
                    central?.Enviar(new JsonObject { ["tipo"] = "pedir-pareamento", ["ip"] = ponte.IpCelular });
                }
                await AtualizarStatusCelularAsync(false);
                central?.Atualizar();
            });
        });
    }

    void UsarEndereco(string ip)
    {
        desligado = false;
        _ = Task.Run(async () =>
        {
            bool ok = await ponte.UsarEnderecoAsync(ip);
            BeginInvoke(async () =>
            {
                ResponderTelas("endereco-res", ok, ok ? "" : "O app Mirra não respondeu nesse endereço. Confira o número na tela do app no celular.");
                if (ok) await AtualizarStatusCelularAsync(false);
                central?.Atualizar();
            });
        });
    }

    void ParearMotor(string end, string cod)
    {
        desligado = false;
        _ = Task.Run(async () =>
        {
            var (ok, msg) = await ponte.ParearAsync(end, cod);
            BeginInvoke(async () =>
            {
                ResponderTelas("parear-res", ok, msg);
                await AtualizarStatusCelularAsync(false);
                central?.Atualizar();
            });
        });
    }

    /// <summary>Combinação do atalho da Central escolhida pelo usuário ({mod, vk, nome} no estado salvo).</summary>
    (uint, uint, string)? TeclaSalva()
    {
        try
        {
            if (estadoSalvo.TryGetValue("tecla", out var t) && t.ValueKind == JsonValueKind.Object
                && t.GetProperty("mod").GetUInt32() is var m && t.GetProperty("vk").GetUInt32() is var v && v is > 0 and < 256)
                return (m, v, t.GetProperty("nome").GetString() ?? "");
        }
        catch { }
        return null;
    }

    // "Iniciar sozinho no celular": estado vem do próprio celular (motor "AUTOINICIO ?"); só muda quando ele clica
    bool? autoCel;

    async Task LerAutoinicioAsync()
    {
        string? r = await ponte.ControleAsync("AUTOINICIO ?", 5000);
        if (r == null || !r.StartsWith("OK")) return;
        autoCel = r.EndsWith("ligado") && !r.EndsWith("desligado");
        central?.Atualizar();
    }

    async Task MudarAutoinicioAsync(bool on)
    {
        if (!motorPronto) { Base.Log("autoinício: celular desconectado"); central?.Atualizar(); return; }
        string? r = await ponte.ControleAsync("AUTOINICIO " + (on ? "1" : "0"), 30000);
        Base.Log("autoinício: " + (r ?? "sem resposta"));
        autoCel = null;
        await LerAutoinicioAsync();
    }

    bool OpcBool(string chave, bool padrao = false) =>
        estadoSalvo.TryGetValue("opc", out var o) && o.ValueKind == JsonValueKind.Object && o.TryGetProperty(chave, out var v)
            && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.ValueKind == JsonValueKind.True : padrao;

    async void ComandoCentral(JsonElement r)
    {
        try
        {
            string S(string c) => r.TryGetProperty(c, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            switch (S("tipo"))
            {
                case "opc":
                {
                    string chave = S("chave");
                    if (chave == "auto") { _ = MudarAutoinicioAsync(r.GetProperty("valor").GetBoolean()); break; }
                    if (chave is "camZoom" or "camAuto" or "camLimite" or "camTraseira")
                    {
                        var val = r.GetProperty("valor");
                        int n = val.ValueKind == JsonValueKind.Number ? val.GetInt32() : val.ValueKind == JsonValueKind.True ? 1 : 0;
                        CameraOpcMudou(chave, n, false);
                        central?.Atualizar();
                        break;
                    }
                    if (chave is not ("win" or "rap" or "atalho" or "acrilico" or "espApaga" or "espBloq" or "espSom" or "espTopo" or "somPcJunto")) return;
                    var opc = estadoSalvo.TryGetValue("opc", out var o) && o.ValueKind == JsonValueKind.Object ? JsonObject.Create(o)! : new JsonObject();
                    opc[chave] = r.GetProperty("valor").GetBoolean();
                    estadoSalvo["opc"] = JsonSerializer.SerializeToElement(opc);
                    Base.SalvarEstado(estadoSalvo);
                    if (chave == "atalho") { atalho?.Ligar(OpcBool("atalho", true)); break; }
                    if (chave == "acrilico") { central?.RenovarAcrilico(OpcBool("acrilico", true)); central?.Atualizar(); break; }
                    if (chave.StartsWith("esp")) { EspelhoOpcMudou(chave); central?.Atualizar(); break; }
                    if (chave == "somPcJunto") { somPc?.Reavaliar(); central?.Atualizar(); break; } // cala/devolve na hora
                    bool win = OpcBool("win"), rap = OpcBool("rap");
                    _ = Task.Run(() => Base.AplicarInicioWindows(win, rap)); // schtasks demora: fora da tela
                    break;
                }
                case "atalho-gravando": // enquanto grava a combinação nova, a atual não abre a Central
                    if (r.TryGetProperty("on", out var gv) && gv.ValueKind == JsonValueKind.True) atalho?.Ligar(false);
                    else atalho?.Ligar(OpcBool("atalho", true));
                    break;
                case "atalho-tecla":
                {
                    if (atalho == null) break;
                    uint m = r.GetProperty("mod").GetUInt32(), v = r.GetProperty("vk").GetUInt32();
                    string nome = S("nome");
                    if (v is 0 or > 255 || nome.Length is 0 or > 40) break;
                    bool lig = OpcBool("atalho", true);
                    bool ok = atalho.Trocar(m, v, nome, true);
                    if (ok)
                    {
                        estadoSalvo["tecla"] = JsonSerializer.SerializeToElement(new { mod = m, vk = v, nome });
                        Base.SalvarEstado(estadoSalvo);
                        if (!lig) atalho.Ligar(false);
                    }
                    else if (!lig) atalho.Ligar(false);
                    ajustes?.Enviar(new JsonObject { ["tipo"] = "tecla-res", ["ok"] = ok, ["sem"] = AtalhoGlobal.SemSuporte, ["nome"] = nome });
                    ajustes?.Atualizar(true);
                    central?.Atualizar();
                    break;
                }
                case "ativar-motor":
                    AtivarMotor();
                    break;
                case "endereco":
                    UsarEndereco(S("ip"));
                    break;
                case "parear":
                    ParearMotor(S("end"), S("cod"));
                    break;
                case "espelhar":
                    AlternarEspelho();
                    break;
                case "camera":
                    AlternarCamera();
                    break;
                case "sair":
                    SairDeVez();
                    return;
                case "ordem":
                {
                    if (!r.TryGetProperty("ordem", out var o) || o.ValueKind != JsonValueKind.Array) return;
                    var ids = o.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "")
                        .Where(s => s.Length is > 0 and <= 20 && s.All(char.IsAsciiLetterLower)).Distinct().Take(40).ToList();
                    estadoSalvo["ordem"] = JsonSerializer.SerializeToElement(ids);
                    Base.SalvarEstado(estadoSalvo);
                    return;
                }
                case "conexao":
                    await AlternarConexaoAsync();
                    break;
                case "chave":
                {
                    string chave = S("chave");
                    if (chave is not ("notif" or "notifAviso" or "notifClip" or "midia" or "midiaPc" or "somPc" or "avisosBat")) return;
                    var mod = estadoSalvo.TryGetValue("mod", out var m) && m.ValueKind == JsonValueKind.Object ? JsonObject.Create(m)! : new JsonObject();
                    mod[chave] = r.GetProperty("valor").GetBoolean();
                    estadoSalvo["mod"] = JsonSerializer.SerializeToElement(mod);
                    Base.SalvarEstado(estadoSalvo);
                    notif?.Reavaliar();
                    midia?.Reavaliar();
                    somPc?.Reavaliar();
                    if (chave == "somPc") central?.Atualizar();
                    if (chave == "notifClip" && !ModBool("notifClip", true)) clip?.Cortar();
                    break;
                }
                case "abrir-app":
                    central?.Esconder();
                    AbrirAppPorAtalho(S("id"));
                    return;
                case "fechar-app":
                    if (janelasApps.TryGetValue(S("id"), out var j)) j.Close();
                    break;
                case "ajuste-vivo":
                    AjusteVivo(S("id"), S("valor"));
                    break;
                case "ajuste":
                    await AjustarAsync(S("id"), S("valor"));
                    return;
                case "lista":
                {
                    string qual = S("qual") == "redes" ? "redes" : "aparelhos";
                    // redes: a 1ª resposta é a busca anterior do celular; a nova busca leva uns segundos, então pede de novo
                    for (int i = 0; i < (qual == "redes" ? 2 : 1); i++)
                    {
                        if (i > 0) await Task.Delay(4000);
                        var l = await ponte.ControleAsync(qual.ToUpperInvariant());
                        central?.Enviar(new JsonObject { ["tipo"] = "lista", ["qual"] = qual, ["itens"] = l != null && l.StartsWith('[') ? JsonNode.Parse(l) : new JsonArray() });
                    }
                    break;
                }
                case "copiar":
                    if (S("texto") is { Length: > 0 } tx) { Clipboard.SetText(tx); AvisoCentral(S("aviso") is { Length: > 0 } av ? av : "Copiado"); }
                    break;
                case "senha-ap":
                {
                    var l = await ponte.ControleAsync("SENHAAP");
                    string? senha = null;
                    try { if (l != null && l.StartsWith('{')) senha = JsonNode.Parse(l)?["s"]?.GetValue<string>(); } catch { }
                    if (!string.IsNullOrEmpty(senha)) { Clipboard.SetText(senha); AvisoCentral("Senha do ponto de acesso copiada"); }
                    else { Base.Log("senha-ap: " + (l ?? "sem resposta")); AvisoCentral(l == null ? "Ligue o cabo USB uma vez para atualizar o celular" : "O celular não deixou ler a senha", "aviso"); }
                    break;
                }
                case "tela-tempo":
                {
                    int min = int.TryParse(S("min"), out int m) ? m : 0;
                    await AjustarAsync("acordado", "1");
                    telaAte = min > 0 ? Environment.TickCount64 + min * 60000L : 0;
                    AvisoCentral(min > 0 ? $"Tela acesa por {(min >= 60 ? min / 60 + " h" : min + " min")}" : "Tela acesa enquanto conectado", "acordado");
                    return;
                }
                case "print-salvar":
                {
                    if (await ponte.PrintAsync() is { } png)
                    {
                        string pasta = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Mirra");
                        Directory.CreateDirectory(pasta);
                        string arq = Path.Combine(pasta, $"Print {DateTime.Now:yyyy-MM-dd HH.mm.ss}.png");
                        await File.WriteAllBytesAsync(arq, png);
                        AvisoCentral("Print salvo em Imagens\\Mirra", "print");
                    }
                    else AvisoCentral("Não deu para tirar o print", "aviso");
                    break;
                }
                case "enviar-copiado":
                {
                    if (Clipboard.ContainsFileDropList())
                        await EnviarArquivosAsync(Clipboard.GetFileDropList().Cast<string>().ToList());
                    else if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } img)
                    {
                        string arq = Path.Combine(Path.GetTempPath(), $"Mirra {DateTime.Now:yyyy-MM-dd HH.mm.ss}.png");
                        try { img.Save(arq, System.Drawing.Imaging.ImageFormat.Png); await EnviarArquivosAsync([arq]); }
                        finally { try { File.Delete(arq); } catch { } }
                    }
                    else AvisoCentral("Copie um arquivo ou uma imagem antes", "aviso");
                    break;
                }
                case "print":
                {
                    if (await ponte.PrintAsync() is { } png)
                    {
                        using var img = Image.FromStream(new MemoryStream(png));
                        Clipboard.SetImage(img);
                        AvisoCentral("Print copiado", "print");
                    }
                    else AvisoCentral("Não deu para tirar o print", "aviso");
                    break;
                }
                case "escolher-arquivo":
                    if (central != null) await EnviarArquivosAsync(central.EscolherArquivos());
                    break;
                case "arquivos":
                    await EnviarArquivosAsync(r.GetProperty("caminhos").EnumerateArray().Select(x => x.GetString() ?? "").ToList());
                    break;
                case "qr":
                    central?.Enviar(new JsonObject { ["tipo"] = "qr", ["png"] = "data:image/png;base64," + Convert.ToBase64String(Pareamento.NovoQr()) });
                    if (!motorPronto && !conectando) { desligado = false; _ = AtualizarStatusCelularAsync(false); }
                    return;
                case "qr-fechar":
                    Pareamento.CancelarQr();
                    return;
                case "escolher-celular":
                    await TrocarCelularAsync(S("id"));
                    break;
                case "remover-celular":
                {
                    string id = S("id");
                    bool eraEste = ultimaInfo?.CelId == id && motorPronto;
                    Pareamento.Remover(id);
                    if (eraEste) Desconectar();
                    if (eraEste && Pareamento.Escolhido != null) await TrocarCelularAsync(Pareamento.Escolhido);
                    AvisoCentral("Celular removido");
                    break;
                }
                case "player":
                    midia?.Comando(S("id"), S("a"), S("arg") is { Length: > 0 } arg ? arg : null);
                    break;
            }
            central?.Atualizar();
        }
        catch (Exception e) { Base.Log("central: comando: " + e.Message); }
    }
}
