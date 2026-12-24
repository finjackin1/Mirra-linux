using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Mirra;

/// <summary>
/// Celulares pareados com este PC (usuario\config\pareamento.json). Cada um tem a própria chave de 32 bytes,
/// que só existe aqui e no celular: entra pelo QR code (lido pelo app Mirra do celular) ou pelo cabo/depuração (adb).
/// Vários pareados, um conectado por vez (Escolhido). Os celulares nunca falam entre si, só com o PC.
/// </summary>
static class Pareamento
{
    public sealed record Celular(string Id, string Nome, byte[] Chave, string? Ip);

    static readonly object trava = new();
    static string Arquivo => Path.Combine(Base.Config, "pareamento.json");
    static string pcId = "";
    static List<Celular> celulares = [];
    static string? escolhido;
    static bool carregado;
    // QR code aberto na tela: chave ainda sem celular (vale 10 min)
    static readonly List<(byte[] k, long ate)> pendentes = [];

    /// <summary>Lista mudou (pareou, removeu, trocou de celular); pode vir de qualquer thread.</summary>
    public static event Action? Mudou;
    /// <summary>Um celular acabou de ser pareado (id, "QR code" ou "cabo").</summary>
    public static event Action<string, string>? Pareou;

    static void Carregar()
    {
        if (carregado) return;
        carregado = true;
        try
        {
            if (File.Exists(Arquivo) && JsonNode.Parse(File.ReadAllText(Arquivo)) is JsonObject o)
            {
                pcId = o["pc"]?.GetValue<string>() ?? "";
                escolhido = o["escolhido"]?.GetValue<string>();
                if (o["celulares"] is JsonArray a)
                    foreach (var c in a.OfType<JsonObject>())
                    {
                        var k = Convert.FromHexString(c["chave"]?.GetValue<string>() ?? "");
                        if (k.Length == 32) celulares.Add(new Celular(c["id"]!.GetValue<string>(), c["nome"]?.GetValue<string>() ?? "Celular", k, c["ip"]?.GetValue<string>()));
                    }
            }
        }
        catch (Exception e) { Base.Log("pareamento: arquivo ilegível: " + e.Message); }
        if (pcId.Length != 32) { pcId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(); Salvar(); }
    }

    static void Salvar()
    {
        var a = new JsonArray();
        foreach (var c in celulares)
            a.Add(new JsonObject { ["id"] = c.Id, ["nome"] = c.Nome, ["chave"] = Convert.ToHexString(c.Chave).ToLowerInvariant(), ["ip"] = c.Ip });
        var o = new JsonObject { ["pc"] = pcId, ["escolhido"] = escolhido, ["celulares"] = a };
        try
        {
            Directory.CreateDirectory(Base.Config);
            string tmp = Arquivo + ".tmp";
            File.WriteAllText(tmp, o.ToJsonString());
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); // chaves: só o dono lê
            File.Move(tmp, Arquivo, true);
        }
        catch (Exception e) { Base.Log("pareamento: não salvou: " + e.Message); }
    }

    static void Avisar() { try { Mudou?.Invoke(); } catch (Exception e) { Base.Log("pareamento: " + e.Message); } }

    public static string PcId { get { lock (trava) { Carregar(); return pcId; } } }
    public static string NomePc => Environment.MachineName;

    public static List<Celular> Lista { get { lock (trava) { Carregar(); return [.. celulares]; } } }

    public static string? Escolhido { get { lock (trava) { Carregar(); return escolhido; } } }

    public static void Escolher(string? id)
    {
        lock (trava) { Carregar(); if (escolhido == id) return; escolhido = id; Salvar(); }
        Base.Log("pareamento: celular escolhido " + (id ?? "nenhum"));
        Avisar();
    }

    public static Celular? De(string? id) { lock (trava) { Carregar(); return celulares.FirstOrDefault(c => c.Id == id); } }

    /// <summary>Chaves que podem ser deste celular: a dele (se pareado) e as dos QR codes abertos.</summary>
    public static List<(byte[] k, bool pendente)> Candidatas(string celId)
    {
        lock (trava)
        {
            Carregar();
            var l = new List<(byte[], bool)>();
            if (celulares.FirstOrDefault(c => c.Id == celId) is { } c) l.Add((c.Chave, false));
            long agora = Environment.TickCount64;
            pendentes.RemoveAll(p => p.ate < agora);
            foreach (var p in pendentes) l.Add((p.k, true));
            return l;
        }
    }

    /// <summary>O celular provou ter a chave de um QR code aberto: passa a ser pareado.</summary>
    public static void Confirmar(string celId, byte[] k)
    {
        lock (trava)
        {
            Carregar();
            pendentes.RemoveAll(p => CryptographicOperations.FixedTimeEquals(p.k, k));
            Guardar(celId, k);
            escolhido ??= celId;
            Salvar();
        }
        Base.Log("pareamento: celular " + celId[..8] + " pareado pelo QR code");
        Avisar();
        try { Pareou?.Invoke(celId, "QR code"); } catch (Exception e) { Base.Log("pareamento: " + e.Message); }
    }

    static void Guardar(string celId, byte[] k)
    {
        int i = celulares.FindIndex(c => c.Id == celId);
        if (i >= 0) celulares[i] = celulares[i] with { Chave = k };
        else celulares.Add(new Celular(celId, "Celular", k, null));
    }

    /// <summary>Pareado pelo cabo/depuração: a chave foi gravada no celular pelo adb.</summary>
    public static void SalvarDoCabo(string celId, byte[] k, string? nome)
    {
        lock (trava)
        {
            Carregar();
            Guardar(celId, k);
            if (nome != null) Renomear(celId, nome);
            escolhido ??= celId;
            Salvar();
        }
        Base.Log("pareamento: celular " + celId[..8] + " pareado pelo cabo");
        Avisar();
        try { Pareou?.Invoke(celId, "cabo"); } catch (Exception e) { Base.Log("pareamento: " + e.Message); }
    }

    static void Renomear(string id, string nome)
    {
        int i = celulares.FindIndex(c => c.Id == id);
        if (i >= 0 && celulares[i].Nome != nome) celulares[i] = celulares[i] with { Nome = nome };
    }

    /// <summary>Nome (modelo) e último IP do celular conectado.</summary>
    public static void Anotar(string id, string? nome, string? ip)
    {
        bool mudou = false;
        lock (trava)
        {
            Carregar();
            int i = celulares.FindIndex(c => c.Id == id);
            if (i < 0) return;
            var c = celulares[i];
            var n = c with { Nome = nome ?? c.Nome, Ip = ip ?? c.Ip };
            if (n != c) { celulares[i] = n; mudou = true; Salvar(); }
        }
        if (mudou) Avisar();
    }

    public static void Remover(string id)
    {
        lock (trava)
        {
            Carregar();
            celulares.RemoveAll(c => c.Id == id);
            if (escolhido == id) escolhido = celulares.FirstOrDefault()?.Id;
            Salvar();
        }
        Base.Log("pareamento: celular " + id[..Math.Min(8, id.Length)] + " removido");
        Avisar();
    }

    /// <summary>QR code novo para parear um celular: chave sorteada agora (vale 10 min). Devolve o PNG.</summary>
    public static byte[] NovoQr()
    {
        var k = RandomNumberGenerator.GetBytes(32);
        lock (trava)
        {
            Carregar();
            long agora = Environment.TickCount64;
            pendentes.RemoveAll(p => p.ate < agora);
            pendentes.Add((k, agora + 10 * 60_000));
        }
        static string B64u(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string texto = $"MIRRA1;{PcId};{B64u(k)};{B64u(Encoding.UTF8.GetBytes(NomePc))}";
        using var gerador = new QRCoder.QRCodeGenerator();
        using var dados = gerador.CreateQrCode(texto, QRCoder.QRCodeGenerator.ECCLevel.M);
        return new QRCoder.PngByteQRCode(dados).GetGraphic(8, [15, 23, 42], [255, 255, 255], true);
    }

    /// <summary>Fechou a tela do QR sem parear: a chave dele deixa de valer.</summary>
    public static void CancelarQr() { lock (trava) pendentes.Clear(); }

}
