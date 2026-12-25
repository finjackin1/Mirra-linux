using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace Mirra.Linux;

/// <summary>Porta para a biblioteca nativa (Qt): janelas, páginas, vídeo, som e bandeja.</summary>
static unsafe partial class N
{
    const string L = "libmirranativo";
    public delegate void Aviso(int janela, int tipo, double a, double b, double c, double d, IntPtr s);
    public delegate void Reg(IntPtr s);
    public delegate void Tique(int id);
    public delegate void Som(int id, short* b, int quadros);

    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial int mq_iniciar(Aviso a, Reg r, string ui, string web, string argv0);
    [LibraryImport(L)] public static partial int mq_rodar();
    [LibraryImport(L)] public static partial void mq_rodar_interno();
    [LibraryImport(L)] public static partial void mq_sair_interno();
    [LibraryImport(L)] public static partial void mq_sair();
    [LibraryImport(L)] public static partial void mq_acordar();
    [LibraryImport(L)] public static partial int mq_na_interface();
    [LibraryImport(L)] public static partial void mq_relogio(int id, int ms, Tique f);
    [LibraryImport(L)] public static partial int mq_telas(double* o, int max);
    [LibraryImport(L)] public static partial void mq_tela_nome(int i, byte* o, int max);
    [LibraryImport(L)] public static partial int mq_escuro();
    [LibraryImport(L)] public static partial uint mq_destaque();
    [LibraryImport(L)] public static partial int mq_animacoes();
    [LibraryImport(L)] public static partial int mq_focado();
    [LibraryImport(L)] public static partial int mq_duplo_ms();
    [LibraryImport(L)] public static partial int mq_arrasto_px();
    [LibraryImport(L)] public static partial void mq_pedir_cursor(int id);

    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial int mq_jan_nova(int especie, string appId);
    [LibraryImport(L)] public static partial void mq_jan_fechar(int id);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial void mq_jan_titulo(int id, string t);
    [LibraryImport(L)] public static partial void mq_jan_icone(int id, byte* p, int n);
    [LibraryImport(L)] public static partial void mq_jan_fundo(int id, uint argb);
    [LibraryImport(L)] public static partial void mq_jan_canto(int id, double r);
    [LibraryImport(L)] public static partial void mq_jan_por(int id, double x, double y, double w, double h);
    [LibraryImport(L)] public static partial void mq_jan_tamanho(int id, double w, double h);
    [LibraryImport(L)] public static partial void mq_jan_dono(int id, int dono);
    [LibraryImport(L)] public static partial void mq_jan_mostrar(int id, int semAtivar);
    [LibraryImport(L)] public static partial void mq_jan_esconder(int id);
    [LibraryImport(L)] public static partial void mq_jan_ativar(int id);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial void mq_jan_ficha(string t);
    [LibraryImport(L)] public static partial void mq_jan_minimizar(int id, int sim);
    [LibraryImport(L)] public static partial void mq_jan_topo(int id, int sim);
    [LibraryImport(L)] public static partial void mq_jan_cheia(int id, int sim);
    [LibraryImport(L)] public static partial void mq_jan_mover(int id);
    [LibraryImport(L)] public static partial void mq_jan_redim(int id, int lados);
    [LibraryImport(L)] public static partial void mq_jan_cursor(int id, int forma);
    [LibraryImport(L)] public static partial void mq_jan_desce(int id, double d);
    [LibraryImport(L)] public static partial int mq_efeito_icone();
    [LibraryImport(L)] public static partial void mq_jan_vidro(int id, int sim);
    [LibraryImport(L)] public static partial double mq_jan_escala(int id);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial void mq_dica(int id, string t, double x, double y);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial int mq_jan_foto(int id, string arq);

    [LibraryImport(L)] public static partial void mq_web_nova(int id, uint fundo);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial void mq_web_abrir(int id, string url);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial void mq_web_js(int id, int ped, string js);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial void mq_web_msg(int id, string json);
    [LibraryImport(L)] public static partial void mq_web_fundo(int id, uint argb);
    [LibraryImport(L)] public static partial void mq_web_foco(int id);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial int mq_web_foto(int id, string arq);

    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial int mq_bandeja_nova(string nome, string itemMenu);
    [LibraryImport(L)] public static partial void mq_bandeja_icone(int id, byte* p, int n);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial void mq_bandeja_texto(int id, string t);
    [LibraryImport(L)] public static partial void mq_bandeja_fim(int id);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial int mq_atalho(string nome, string titulo, string teclas);

    [LibraryImport(L)] public static partial void mq_clip_iniciar();
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial void mq_clip_texto(string t);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial void mq_clip_imagem(byte* p, int n, string mime);
    [LibraryImport(L)] public static partial int mq_clip_tem();
    [LibraryImport(L)] public static partial byte* mq_clip_ler(int qual, int* n);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial IntPtr mq_escolher(int dono, string titulo, string inicio, int pasta);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial void mq_notif(string json);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial void mq_notif_tirar(string tag);
    [LibraryImport(L)] public static partial void mq_notif_fechar_id(uint id);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial void mq_abrir_url(string u);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial void mq_mpris_por(string json);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial void mq_mpris_tirar(string id);
    [LibraryImport(L)] public static partial void mq_players_iniciar();
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial void mq_players_cmd(string nome, string cmd, double arg, string faixa);

    [LibraryImport(L)] public static partial IntPtr mq_dec_novo(int placa);
    [LibraryImport(L)] public static partial int mq_dec_placa(IntPtr d);
    [LibraryImport(L)] public static partial void mq_dec_pressa(IntPtr d, int sim);
    [LibraryImport(L)] public static partial void mq_dec_limpar(IntPtr d, int liga);
    [LibraryImport(L)] public static partial int mq_dec_estudio(IntPtr d, int forca);
    [LibraryImport(L)] public static partial void mq_dec_rosto(IntPtr d, int tem, float x, float y, float w, float h);
    [LibraryImport(L)] public static partial void mq_dec_fim(IntPtr d);
    [LibraryImport(L)] public static partial int mq_dec_envia(IntPtr d, byte* nal, int n, long pts);
    [LibraryImport(L)] public static partial int mq_dec_medida(IntPtr d, int* w, int* h);
    [LibraryImport(L)] public static partial int mq_dec_quadro(IntPtr d, byte** y, byte** uv, int* py, int* puv, int* w, int* h);
    [LibraryImport(L)] public static partial IntPtr mq_gl_novo(int id);
    [LibraryImport(L)] public static partial int mq_gl_comecar(IntPtr g);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial IntPtr mq_gl_proc(string n);
    [LibraryImport(L)] public static partial int mq_gl_es(IntPtr g);
    [LibraryImport(L)] public static partial uint mq_gl_fbo(IntPtr g);
    [LibraryImport(L)] public static partial void mq_gl_tamanho(IntPtr g, int* w, int* h);
    [LibraryImport(L)] public static partial void mq_gl_limpa(IntPtr g, int w, int h);
    [LibraryImport(L)] public static partial int mq_gl_video(IntPtr g, IntPtr d, int rot, int x, int y, int w, int h, int altJan);
    [LibraryImport(L)] public static partial void mq_gl_mostrar(IntPtr g);
    [LibraryImport(L)] public static partial void mq_gl_soltar(IntPtr g);
    [LibraryImport(L)] public static partial void mq_gl_fim(IntPtr g);

    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial int mq_som_tocar(string nome, string icone, string appId, Som f);
    [LibraryImport(L)] public static partial int mq_som_microfone(Som f);
    [LibraryImport(L)] public static partial void mq_som_parar(int id);
    [LibraryImport(L)] public static partial int mq_som_pc(Som f, int soPid);
    [LibraryImport(L)] public static partial void mq_som_pc_parar();
    [LibraryImport(L)] public static partial int mq_cam_existe();
    [LibraryImport(L)] public static partial int mq_cam_ligar(int w, int h);
    [LibraryImport(L)] public static partial int mq_cam_usos();
    [LibraryImport(L)] public static partial int mq_cam_quadro(byte* y, byte* uv, int py, int puv, int w, int h);
    [LibraryImport(L)] public static partial void mq_cam_desligar();
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial IntPtr mq_grav_novo(string arq, int w, int h, int fps, int som);
    [LibraryImport(L)] public static partial void mq_grav_video(IntPtr g, byte* y, byte* uv, int py, int puv, long us);
    [LibraryImport(L)] public static partial void mq_grav_som(IntPtr g, short* s, int n);
    [LibraryImport(L)] public static partial int mq_grav_fim(IntPtr g);
}

/// <summary>Thread da interface: fila de tarefas e distribuição dos avisos do Qt.</summary>
static unsafe class Ui
{
    static readonly ConcurrentQueue<Action> fila = new();
    static int acordado;
    static N.Aviso? aviso; static N.Reg? reg; // guardados: o coletor não pode levar
    public static bool Ligada { get; private set; }
    public static bool Acabou;
    public static event Action? Tema, Telas;
    public static event Action<bool>? Clip;
    public static event Action<string>? Atalho;
    public static event Action<int, int, int>? Bandeja; // id, 1 esquerdo 2 menu 3 roda, valor
    public static event Action<int, int, string>? Notif;
    public static event Action<string, string>? MprisCmd;
    public static event Action<string>? PlayersPc;
    public static readonly Dictionary<int, Form> Janelas = [];
    static readonly Dictionary<int, Action<Point>> pedCursor = []; static int proxCursor = 1;

    sealed class Contexto : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? s) => Ui.Post(() => d(s));
        public override void Send(SendOrPostCallback d, object? s) => Invoke(() => d(s));
        public override SynchronizationContext CreateCopy() => this;
    }

    public static void Iniciar()
    {
        if (Ligada) return;
        Ligada = true;
        aviso = Chegou; reg = p => Base.Log(Marshal.PtrToStringUTF8(p) ?? "");
        N.mq_iniciar(aviso, reg, Base.Ui, Base.WebViewDir, Environment.ProcessPath ?? "mirra");
        SynchronizationContext.SetSynchronizationContext(new Contexto());
        N.mq_clip_iniciar();
    }

    public static bool Aqui => Ligada && N.mq_na_interface() != 0;
    public static void Post(Action a)
    {
        fila.Enqueue(a);
        if (Interlocked.Exchange(ref acordado, 1) == 0) N.mq_acordar();
    }
    public static void Invoke(Action a)
    {
        if (Aqui) { a(); return; }
        if (Acabou) return;
        using var p = new ManualResetEventSlim(); Exception? erro = null;
        Post(() => { try { a(); } catch (Exception e) { erro = e; } finally { p.Set(); } });
        p.Wait();
        if (erro != null) throw new InvalidOperationException(erro.Message, erro);
    }

    static void Rodar()
    {
        Interlocked.Exchange(ref acordado, 0);
        for (int n = fila.Count; n > 0 && fila.TryDequeue(out var a); n--)
            try { a(); } catch (Exception e) { Application.Erro(e); }
        if (!fila.IsEmpty && Interlocked.Exchange(ref acordado, 1) == 0) N.mq_acordar();
    }

    /// <summary>Tecla global que chegou como comando (Programa.cs, --atalho).</summary>
    public static void AtalhoDeFora(string id) => Post(() => Atalho?.Invoke(id));

    /// <summary>Pergunta a posição do mouse ao KWin ou à sonda (o Wayland só conta quando o mouse está em cima das nossas janelas).</summary>
    public static void ComCursor(Action depois)
    {
        int id = proxCursor++; bool foi = false;
        void Uma() { if (foi) return; foi = true; pedCursor.Remove(id); depois(); }
        pedCursor[id] = p => { Cursor.Marcar(p); Uma(); };
        N.mq_pedir_cursor(id);
        _ = Task.Delay(400).ContinueWith(_ => Post(Uma));
    }

    static void Chegou(int j, int tipo, double a, double b, double c, double d, IntPtr ps)
    {
        try
        {
            string S() => ps == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(ps) ?? "";
            if (tipo == 1) { Rodar(); return; }
            if (j != 0) { if (Janelas.TryGetValue(j, out var f)) f.Nativo(tipo, a, b, c, d, S()); return; }
            switch (tipo)
            {
                case 31: { string app = S(); foreach (var f in Janelas.Values.ToList()) if (f.AppId == app) f.PosicaoNativa(a, b, c, d); break; }
                case 35: { string app = S(); foreach (var f in Janelas.Values.ToList()) if (f.AppId == app) f.FimMover(); break; }
                case 50: Bandeja?.Invoke((int)a, (int)b, (int)c); break;
                case 51: Atalho?.Invoke(S()); break;
                case 52: Clip?.Invoke(a != 0); break;
                case 53: Tema?.Invoke(); Microsoft.Win32.SystemEvents.Mudou(); break;
                case 54: { string t = S(); if (t.Length > 0) Screen.AreaUtil(t, a, b, c, d); else Screen.Reler(); Telas?.Invoke(); break; }
                case 55: if (pedCursor.TryGetValue((int)Math.Round(a), out var pc)) pc(Screen.ParaFisico(b, c)); break;
                case 60: Notif?.Invoke((int)a, (int)b, S()); break;
                case 61: { var p = S().Split('\n', 2); MprisCmd?.Invoke(p[0], p.Length > 1 ? p[1] : ""); break; }
                case 62: PlayersPc?.Invoke(S()); break;
            }
        }
        catch (Exception e) { Application.Erro(e); }
    }
}
