using System.Drawing.Imaging;
using System.Text;
using System.Text.Json;

namespace Mirra;

/// <summary>
/// Integração com o menu do Plasma: uma pasta "Apps do celular" com um atalho por app do celular, para achar o app pela
/// pesquisa. A pasta espelha o celular: app que não existe mais lá é apagado. Cada atalho tem o mesmo nome da janela do app
/// (senão a barra de tarefas não sabe qual ícone usar).
/// </summary>
static class AtalhosMenu
{
    public const string NomePasta = "Apps do celular";
    public const string IdMirra = "io.github.finjackin1.Mirra";
    public static string IdDoApp(string pkg) => "mirra-app-" + pkg;

    static string Dados => Path.Combine(Base.DadosXdg, "applications");
    static string ArqMenu => Path.Combine(Base.ConfigXdg, "menus", "applications-merged", "mirra-celular.menu");
    static string ArqPasta => Path.Combine(Base.DadosXdg, "desktop-directories", "mirra-celular.directory");
    /// <summary>Imagem do app para o menu, a barra de tarefas e o mixer.</summary>
    public static string PngDoApp(string pkg) => Path.Combine(PastaIcones, ArquivoSeguro(pkg) + ".app.png");
    static string PastaIcones => Base.Pasta("icones");
    static string ArquivoRegistro => Path.Combine(Base.Config, "atalhos.json");
    static string ArquivoNomes => Path.Combine(Base.Config, "atalhos-nomes.json");
    public static string IconeDoApp(string pkg) => Path.Combine(PastaIcones, ArquivoSeguro(pkg) + ".ico");

    static readonly object trava = new();

    /// <summary>Deixa a pasta igual à lista do celular. Devolve quantos atalhos ficaram.</summary>
    public static int Sincronizar(IReadOnlyList<AppCelular> apps)
    {
        lock (trava)
        {
            string exe = Environment.ProcessPath ?? Path.Combine(Base.Raiz, "Mirra");
            Directory.CreateDirectory(Dados);
            var antigo = LerRegistro();
            var novo = new Dictionary<string, string>(); // arquivo .desktop -> assinatura
            int criados = 0, apagados = 0;
            GravarPasta();

            foreach (var a in apps.OrderBy(x => x.nome, StringComparer.CurrentCultureIgnoreCase))
            {
                if (!PacoteOk(a.id)) continue;
                string arq = IdDoApp(a.id) + ".desktop", lnk = Path.Combine(Dados, arq), ico = IconeDoApp(a.id), png = PngDoApp(a.id);
                string assin = Hash($"{exe}|{a.id}|{a.nome}|{a.icone ?? ""}|l1");
                novo[arq] = assin;
                if (File.Exists(lnk) && antigo.TryGetValue(arq, out var velha) && velha == assin && File.Exists(ico) && File.Exists(png)) continue;
                try
                {
                    SalvarIcone(a, ico, png);
                    string nome = Linha(string.IsNullOrWhiteSpace(a.nome) ? a.id : a.nome);
                    GravarAtalho(lnk, $"[Desktop Entry]\nType=Application\nName={nome}\nComment={nome} (celular, pelo Mirra)\nExec={Exec(exe)} --abrir {a.id}\nIcon={Linha(png)}\nCategories=X-MirraCelular;\nStartupWMClass={IdDoApp(a.id)}\nX-GNOME-UsesNotifications=true\n");
                    criados++;
                }
                catch (Exception e) { Base.Log($"atalho {a.id}: {e.Message}"); novo.Remove(arq); }
            }

            // Atalho nosso que não é app do celular agora sai
            foreach (var f in Nossos()) if (!novo.ContainsKey(Path.GetFileName(f))) try { File.Delete(f); apagados++; } catch (Exception e) { Base.Log($"apagar atalho {f}: {e.Message}"); }
            // Ícones de apps que saíram
            var icones = apps.SelectMany(x => new[] { IconeDoApp(x.id), PngDoApp(x.id) }).ToHashSet();
            foreach (var f in Directory.EnumerateFiles(PastaIcones, "*.ico").Concat(Directory.EnumerateFiles(PastaIcones, "*.app.png")).ToList())
                if (!icones.Contains(f)) try { File.Delete(f); } catch { }

            SalvarRegistro(novo);
            try { File.WriteAllText(ArquivoNomes, JsonSerializer.Serialize(apps.Where(x => !string.IsNullOrWhiteSpace(x.id)).GroupBy(x => x.id).ToDictionary(g => g.Key, g => g.First().nome))); } catch { }
            if (criados > 0 || apagados > 0) Base.Log($"menu: {novo.Count} apps ({criados} criados/atualizados, {apagados} removidos)");
            return novo.Count;
        }
    }

    static IEnumerable<string> Nossos() => Directory.Exists(Dados) ? Directory.EnumerateFiles(Dados, "mirra-app-*.desktop").ToList() : [];
    /// <summary>O nome do pacote vai para uma linha de comando: só letras, números, ponto e _.</summary>
    public static bool PacoteOk(string? p) => p is { Length: > 0 and < 200 } && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_');
    static string Linha(string s) => new string([.. s.Where(c => !char.IsControl(c))]).Trim().Replace("\\", "\\\\");
    /// <summary>Caminho entre aspas, no formato da linha Exec (freedesktop Desktop Entry, "The Exec key").</summary>
    public static string Exec(string s) => "\"" + string.Concat(s.Select(c => c is '"' or '`' or '$' ? "\\\\" + c : c == '\\' ? "\\\\\\\\" : c == '%' ? "%%" : c.ToString())) + "\"";
    static void GravarAtalho(string arq, string texto) { string t = arq + ".tmp"; File.WriteAllText(t, texto); File.Move(t, arq, true); }

    static void GravarPasta()
    {
        try
        {
            void Por(string arq, string t) { Directory.CreateDirectory(Path.GetDirectoryName(arq)!); if (!File.Exists(arq) || File.ReadAllText(arq) != t) File.WriteAllText(arq, t); }
            Por(ArqPasta, $"[Desktop Entry]\nType=Directory\nName={NomePasta}\nIcon=smartphone\n");
            Por(ArqMenu, "<!DOCTYPE Menu PUBLIC \"-//freedesktop//DTD Menu 1.0//EN\" \"http://www.freedesktop.org/standards/menu-spec/1.0/menu.dtd\">\n<Menu><Name>Applications</Name><Menu><Name>MirraCelular</Name><Directory>mirra-celular.directory</Directory><Include><Category>X-MirraCelular</Category></Include></Menu></Menu>\n");
        }
        catch (Exception e) { Base.Log("menu: pasta: " + e.Message); }
    }

    /// <summary>Nome do app salvo na última sincronização (para abrir pelo atalho antes da lista do celular chegar).</summary>
    public static string? NomeDoAtalho(string pkg)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ArquivoNomes))?.GetValueOrDefault(pkg); }
        catch { return null; }
    }

    public static int Contar() { try { return Nossos().Count(); } catch { return 0; } }

    static string ArquivoSeguro(string nome)
    {
        var sb = new StringBuilder();
        foreach (char c in nome.Trim())
            sb.Append(Path.GetInvalidFileNameChars().Contains(c) || char.IsControl(c) ? ' ' : c);
        string s = sb.ToString().Trim().TrimEnd('.');
        if (s.Length > 80) s = s[..80].Trim();
        string[] reservados = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "LPT1", "LPT2", "LPT3"];
        if (s.Length == 0 || reservados.Contains(s.ToUpperInvariant())) s = "_" + s;
        return s;
    }

    static string Hash(string s) => Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(s)));

    static Dictionary<string, string> LerRegistro()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ArquivoRegistro)) is { } d ? new(d, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase); }
        catch { return new(StringComparer.OrdinalIgnoreCase); }
    }

    static void SalvarRegistro(Dictionary<string, string> d)
    {
        try { File.WriteAllText(ArquivoRegistro, JsonSerializer.Serialize(d)); } catch { }
    }

    /// <summary>.ico com várias resoluções (cada uma em PNG, aceito desde o Vista).</summary>
    static void SalvarIcone(AppCelular a, string destino, string png)
    {
        using Bitmap orig = CarregarImagem(a) ?? DesenharLetra(a);
        orig.Save(png, ImageFormat.Png);
        int[] tamanhos = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
        var pngs = new List<(int t, byte[] d)>();
        foreach (int t in tamanhos)
        {
            if (t > Math.Max(orig.Width, 48) * 2) continue; // não inventa resolução demais
            using var b = new Bitmap(t, t, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(b))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                g.DrawImage(orig, new Rectangle(0, 0, t, t));
            }
            using var ms = new MemoryStream();
            b.Save(ms, ImageFormat.Png);
            pngs.Add((t, ms.ToArray()));
        }
        using var fs = new MemoryStream();
        using (var w = new BinaryWriter(fs, Encoding.ASCII, true))
        {
            w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)pngs.Count);
            int ofs = 6 + 16 * pngs.Count;
            foreach (var (t, d) in pngs)
            {
                w.Write((byte)(t >= 256 ? 0 : t)); w.Write((byte)(t >= 256 ? 0 : t));
                w.Write((byte)0); w.Write((byte)0); w.Write((ushort)1); w.Write((ushort)32);
                w.Write(d.Length); w.Write(ofs);
                ofs += d.Length;
            }
            foreach (var (_, d) in pngs) w.Write(d);
        }
        string tmp = destino + ".tmp";
        File.WriteAllBytes(tmp, fs.ToArray());
        File.Move(tmp, destino, true);
    }

    static Bitmap? CarregarImagem(AppCelular a)
    {
        if (string.IsNullOrEmpty(a.icone)) return null;
        try
        {
            using var ms = new MemoryStream(Convert.FromBase64String(a.icone));
            using var img = Image.FromStream(ms);
            return new Bitmap(img);
        }
        catch { return null; }
    }

    static Bitmap DesenharLetra(AppCelular a)
    {
        var b = new Bitmap(128, 128, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(b);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        Color cor;
        try { cor = ColorTranslator.FromHtml(a.cor); } catch { cor = Color.FromArgb(56, 189, 248); }
        using (var p = new SolidBrush(cor)) g.FillEllipse(p, 4, 4, 120, 120);
        using var f = new Font("Segoe UI Semibold", 56f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(string.IsNullOrEmpty(a.sig) ? "A" : a.sig, f, Brushes.White, new RectangleF(0, 2, 128, 128), sf);
        return b;
    }

    // A janela do app já nasce com o nome do atalho (JanelaApp.AppId): nada a marcar depois.
    public static void MarcarJanela(IntPtr hwnd, string pkg, string nome) { }
    public static void DesmarcarJanela(IntPtr hwnd) { }
}
