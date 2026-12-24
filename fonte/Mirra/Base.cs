using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text;
using System.Text.Json;

namespace Mirra;

static class Base
{
    public static readonly string Raiz = AppContext.BaseDirectory;
    public static string Ui => Path.Combine(Raiz, "ui");
    public static string Android => Path.Combine(Raiz, "android");
    static string Xdg(string v, params string[] p) => Environment.GetEnvironmentVariable(v) is { Length: > 0 } d && Path.IsPathRooted(d) ? d : Path.Combine([Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), .. p]);
    public static string DadosXdg => Xdg("XDG_DATA_HOME", ".local", "share");
    public static string ConfigXdg => Xdg("XDG_CONFIG_HOME", ".config");
    /// <summary>Pasta só do usuário (0700) para canos e travas entre as cópias do Mirra.</summary>
    public static string Corrida { get { var d = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"); return !string.IsNullOrEmpty(d) && Directory.Exists(d) ? d : Usuario; } }
    /// <summary>Tudo do usuário: ajustes, pareamento, relatórios. Fechada para os outros usuários do PC.</summary>
    public static readonly string Usuario = CriarUsuario();
    static string CriarUsuario()
    {
        var p = Path.Combine(DadosXdg, "mirra", "usuario"); const UnixFileMode so = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(p, so); File.SetUnixFileMode(p, so); return p;
    }
    public static string Config => Pasta("config");
    public static string Relatorios => Pasta("relatorios");
    public static string WebViewDir => Pasta("webview");

    static readonly object travaLog = new();
    static bool sessaoIniciada;

    public static string Pasta(string sub)
    {
        var p = Path.Combine(Usuario, sub);
        Directory.CreateDirectory(p);
        return p;
    }

    /// <summary>Padrão bat-e-log: mantém as 4 últimas execuções completas e resume as anteriores em 1 linha cada no topo.</summary>
    public static void IniciarLog(string modo = "normal")
    {
        lock (travaLog)
        {
            if (sessaoIniciada) return;
            sessaoIniciada = true;
            try
            {
                var arq = Path.Combine(Relatorios, "mirra.log");
                var cab = $"=== ABERTURA {DateTime.Now:yyyy-MM-dd HH:mm:ss} | v{typeof(Base).Assembly.GetName().Version?.ToString(3)} | modo={modo} ===";
                if (!File.Exists(arq))
                {
                    File.WriteAllText(arq, cab + Environment.NewLine, Encoding.UTF8);
                    return;
                }
                var texto = File.ReadAllText(arq, Encoding.UTF8);
                var partes = texto.Split("=== ABERTURA ", StringSplitOptions.RemoveEmptyEntries);
                var resumos = new List<string>();
                var blocos = new List<string>();
                foreach (var p in partes)
                {
                    if (!p.Contains("===") && p.TrimStart().StartsWith("["))
                    {
                        foreach (var l in p.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                            if (l.Trim().StartsWith("[")) resumos.Add(l.Trim());
                    }
                    else
                    {
                        blocos.Add("=== ABERTURA " + p.TrimEnd());
                    }
                }
                while (blocos.Count >= 4)
                {
                    var ant = blocos[0];
                    blocos.RemoveAt(0);
                    var l1 = ant.Split('\n')[0].Replace("=== ABERTURA ", "").Replace(" ===", "").Trim();
                    bool erro = ant.Contains("erro", StringComparison.OrdinalIgnoreCase) || ant.Contains("falha", StringComparison.OrdinalIgnoreCase);
                    resumos.Add($"[{l1} | {(erro ? "com erro" : "ok")}]");
                }
                if (resumos.Count > 200) resumos = resumos.Skip(resumos.Count - 200).ToList();
                var sb = new StringBuilder();
                foreach (var r in resumos) sb.AppendLine(r);
                foreach (var b in blocos) sb.AppendLine(b);
                sb.AppendLine(cab);
                File.WriteAllText(arq, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }
    }

    public static void Log(string msg)
    {
        lock (travaLog)
        {
            try
            {
                if (!sessaoIniciada) IniciarLog();
                var arq = Path.Combine(Relatorios, "mirra.log");
                File.AppendAllText(arq, $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}", Encoding.UTF8);
            }
            catch { }
        }
    }

    public static void FecharLog() => Log("=== FECHAMENTO " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===");

    static string ArqEstado => Path.Combine(Config, "estado.json");

    public static Dictionary<string, JsonElement> LerEstado()
    {
        try
        {
            if (File.Exists(ArqEstado))
                return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(ArqEstado, Encoding.UTF8)) ?? [];
        }
        catch { }
        return [];
    }

    public static void SalvarEstado(Dictionary<string, JsonElement> est)
    {
        try
        {
            File.WriteAllText(ArqEstado, JsonSerializer.Serialize(est, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        }
        catch (Exception e) { Log("salvar estado: " + e.Message); }
    }

    /// <summary>Abre o Mirra na bandeja ao entrar no Plasma ("mais rápido" = na primeira leva de programas).</summary>
    public static void AplicarInicioWindows(bool iniciar, bool maisRapido)
    {
        try
        {
            string arq = Path.Combine(ConfigXdg, "autostart", AtalhosMenu.IdMirra + ".desktop");
            if (!iniciar) File.Delete(arq);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(arq)!);
                File.WriteAllText(arq, $"[Desktop Entry]\nType=Application\nName=Mirra\nExec={AtalhosMenu.Exec(Environment.ProcessPath!)} --bandeja\nIcon={AtalhosMenu.IdMirra}\nX-KDE-autostart-phase={(maisRapido ? 1 : 2)}\n");
            }
            Log($"inicio com o sistema: {(iniciar ? maisRapido ? "ligado (mais rápido)" : "ligado" : "desligado")}");
        }
        catch (Exception e) { Log("inicio com o sistema: " + e.Message); }
    }

    public static Icon CriarIconeMarca(int tam = 32)
    {
        using var bmp = new Bitmap(tam, tam);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var fundo = new SolidBrush(Color.FromArgb(13, 15, 20));
            using var acento = new SolidBrush(Color.FromArgb(56, 189, 248));
            using var borda = new Pen(Color.FromArgb(56, 189, 248), Math.Max(1.5f, tam / 16f));
            int m = Math.Max(2, tam / 10);
            g.FillEllipse(fundo, m, m, tam - 2 * m, tam - 2 * m);
            g.DrawEllipse(borda, m, m, tam - 2 * m, tam - 2 * m);
            int c = tam / 3;
            g.FillEllipse(acento, (tam - c) / 2, (tam - c) / 2, c, c);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    public static Icon? IconeDeBase64(string? b64)
    {
        if (string.IsNullOrWhiteSpace(b64) || b64 == "-") return null;
        try
        {
            byte[] bytes = Convert.FromBase64String(b64);
            using var ms = new MemoryStream(bytes);
            using var bmp = new Bitmap(ms);
            return Icon.FromHandle(bmp.GetHicon());
        }
        catch { return null; }
    }
}
