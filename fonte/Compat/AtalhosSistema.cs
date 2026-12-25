using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mirra.Linux;

/// <summary>Atalhos globais fora do KDE: o próprio ambiente guarda a tecla e roda "Mirra --atalho ID" (Programa.cs manda para a cópia aberta).
/// COSMIC: arquivo de atalhos do usuário. GNOME: atalhos personalizados (gsettings). No X11 e no KDE vale o KGlobalAccel (mq_atalho).</summary>
static partial class AtalhosSistema
{
    static readonly string[] Ambiente = (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "").Split(':');
    static readonly bool Cosmic = Ambiente.Contains("COSMIC"), Gnome = Ambiente.Intersect(["GNOME", "Unity", "Budgie"]).Any();
    /// <summary>O KGlobalAccel não alcança o teclado aqui.</summary>
    public static readonly bool Vale = !Ambiente.Contains("KDE") && (Cosmic || Gnome || Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 });
    public static readonly bool SemSuporte = Vale && !Cosmic && !Gnome;
    static string Comando(string id) => $"'{Environment.ProcessPath!.Replace("'", "'\\''")}' --atalho {id}";

    /// <summary>teclas = formato do Qt ("Alt+Shift+M"); vazio = tirar. False = ocupado ou sem suporte.</summary>
    public static bool Por(string id, string titulo, string teclas)
    {
        try
        {
            if (Cosmic) return PorCosmic(id, titulo, teclas);
            if (Gnome) return PorGnome(id, titulo, teclas);
            if (teclas != "") Base.Log($"atalho: este ambiente não deixa programas criarem atalhos. Crie {teclas} nas configurações dele com o comando: {Comando(id)}");
        }
        catch (Exception e) { Base.Log($"atalho {id}: {e.Message}"); }
        return teclas == "";
    }

    static (HashSet<string> Mods, string[] Nomes) Ler(string t)
    {
        var mods = new HashSet<string>();
        while (Regex.Match(t, "^(Ctrl|Alt|Shift|Meta)\\+(?=.)") is { Success: true } m) { mods.Add(m.Groups[1].Value); t = t[m.Length..]; }
        // com teclado internacional a mesma tecla é um acento "morto": valem os dois nomes
        string[] n = t switch
        {
            "Space" => ["space"], "Esc" => ["Escape"], "Backspace" => ["BackSpace"], "PgUp" => ["Page_Up"], "PgDown" => ["Page_Down"], "Ins" => ["Insert"], "Del" => ["Delete"],
            ";" => ["semicolon"], "=" => ["equal"], "," => ["comma"], "-" => ["minus"], "." => ["period"], "/" => ["slash"], "`" => ["grave", "dead_grave"], "[" => ["bracketleft"],
            "\\" => ["backslash"], "]" => ["bracketright"], "'" => ["apostrophe", "dead_acute"], "Num+*" => ["KP_Multiply"], "Num++" => ["KP_Add"], "Num+-" => ["KP_Subtract"],
            "Num+." => ["KP_Decimal"], "Num+/" => ["KP_Divide"], _ => [t.StartsWith("Num+") ? "KP_" + t[4..] : t.Length == 1 ? t.ToLowerInvariant() : t],
        };
        return (mods, n);
    }

    // ---- COSMIC
    const string Pasta = "cosmic/com.system76.CosmicSettings.Shortcuts/v1";
    static string Config => Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } c ? c : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");

    /// <summary>As entradas de um mapa RON, cada uma como estava escrita.</summary>
    static List<string> Separar(string texto)
    {
        var t = texto.Trim(); var l = new List<string>(); if (t == "") return l;
        if (t[0] != '{' || t[^1] != '}') throw new FormatException("não entendi o arquivo de atalhos do COSMIC");
        int ini = 1, nivel = 0; bool aspas = false, pula = false;
        for (int i = 1; i < t.Length - 1; i++)
        {
            char c = t[i];
            if (pula) pula = false;
            else if (aspas) { pula = c == '\\'; aspas = c != '"'; }
            else if (c == '"') aspas = true;
            else if (c is '(' or '[' or '{') nivel++;
            else if (c is ')' or ']' or '}') nivel--;
            else if (c == ',' && nivel == 0) { l.Add(t[ini..i].Trim()); ini = i + 1; }
        }
        if (nivel != 0 || aspas) throw new FormatException("não entendi o arquivo de atalhos do COSMIC");
        l.Add(t[ini..^1].Trim()); l.RemoveAll(x => x == ""); return l;
    }

    static List<string> LerArq(string a) => File.Exists(a) ? Separar(File.ReadAllText(a)) : [];
    [GeneratedRegex(@"modifiers:\s*\[(.*?)\]", RegexOptions.Singleline)] private static partial Regex RMods();
    [GeneratedRegex("\\bkey:\\s*(?:Some\\()?\"([^\"]+)\"")] private static partial Regex RTecla();
    static string? Combo(string e)
    {
        var m = RMods().Match(e); var k = RTecla().Match(e);
        return m.Success && k.Success ? string.Join("+", Regex.Matches(m.Groups[1].Value, @"\w+").Select(x => x.Value).Order(StringComparer.Ordinal)) + "|" + k.Groups[1].Value.ToLowerInvariant() : null;
    }

    static bool PorCosmic(string id, string titulo, string teclas)
    {
        string arq = Path.Combine(Config, Pasta, "custom"), padrao = "/usr/share/" + Pasta + "/defaults";
        using var trava = Trava();
        var tem = LerArq(arq); var outros = tem.Where(e => !Regex.IsMatch(e, $"/Mirra'? --atalho {id}\"")).ToList();
        var novos = new List<string>(outros);
        if (teclas != "")
        {
            var (mods, nomes) = Ler(teclas);
            var ms = new[] { ("Meta", "Super"), ("Ctrl", "Ctrl"), ("Alt", "Alt"), ("Shift", "Shift") }.Where(x => mods.Contains(x.Item1)).Select(x => x.Item2).ToList();
            var soltos = outros.Where(e => Regex.IsMatch(e, @":\s*Disable\s*$")).Select(Combo).ToHashSet();
            var ocup = outros.Concat(LerArq(padrao)).Select(Combo).Where(c => c != null && !soltos.Contains(c)).ToHashSet();
            if (nomes.Any(n => ocup.Contains(string.Join("+", ms.Order(StringComparer.Ordinal)) + "|" + n.ToLowerInvariant()))) return false;
            foreach (var n in nomes) novos.Add($"(modifiers: [{string.Join(", ", ms)}], key: \"{n}\", description: Some({Txt("Mirra: " + titulo)})): Spawn({Txt(Comando(id))})");
        }
        if (!novos.SequenceEqual(tem))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(arq)!);
            File.WriteAllText(arq + ".mirra", "{\n" + string.Concat(novos.Select(e => $"    {e},\n")) + "}\n"); File.Move(arq + ".mirra", arq, true);
        }
        return true;
    }
    static string Txt(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>FAH, FHub e Mirra mudam o mesmo arquivo, muitas vezes juntos, ao entrar na sessão (FileShare.None = flock).</summary>
    static FileStream Trava()
    {
        string a = Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? Path.GetTempPath(), "atalhos-cosmic.lock");
        for (int i = 0; ; i++) try { return new FileStream(a, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); } catch (IOException) when (i < 100) { Thread.Sleep(20); }
    }

    // ---- GNOME
    const string Esq = "org.gnome.settings-daemon.plugins.media-keys", Caminho = "/org/gnome/settings-daemon/plugins/media-keys/custom-keybindings/";
    static string Gs(params string[] a)
    {
        var i = new ProcessStartInfo("gsettings") { RedirectStandardOutput = true, RedirectStandardError = true }; foreach (var x in a) i.ArgumentList.Add(x);
        using var p = Process.Start(i)!; string o = p.StandardOutput.ReadToEnd(), e = p.StandardError.ReadToEnd(); p.WaitForExit();
        return p.ExitCode == 0 ? o.Trim() : throw new InvalidOperationException("gsettings: " + e.Trim());
    }
    static string Gv(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    static bool PorGnome(string id, string titulo, string teclas)
    {
        string meu = $"{Caminho}mirra-{id}/", um = Esq + ".custom-keybinding:";
        var tem = Regex.Matches(Gs("get", Esq, "custom-keybindings"), "'([^']+)'").Select(m => m.Groups[1].Value).ToList();
        var novos = tem.Where(p => p != meu).ToList();
        if (teclas != "")
        {
            var (mods, nomes) = Ler(teclas);
            string b = string.Concat(new[] { ("Meta", "<Super>"), ("Ctrl", "<Control>"), ("Alt", "<Alt>"), ("Shift", "<Shift>") }.Where(x => mods.Contains(x.Item1)).Select(x => x.Item2)) + nomes[0];
            if (novos.Any(p => Gs("get", um + p, "binding").Trim('\'').Equals(b, StringComparison.OrdinalIgnoreCase))) return false;
            Gs("set", um + meu, "name", Gv("Mirra: " + titulo)); Gs("set", um + meu, "command", Gv(Comando(id))); Gs("set", um + meu, "binding", Gv(b));
            novos.Add(meu);
        }
        if (!novos.SequenceEqual(tem)) Gs("set", Esq, "custom-keybindings", "[" + string.Join(", ", novos.Select(p => $"'{p}'")) + "]");
        return true;
    }
}
