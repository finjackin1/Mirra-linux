#include "nucleo.h"
#include <QtDBus>
#include <QWebEngineUrlScheme>
#include <QtWebEngineWidgets>
#include <signal.h>
#include <wayland-client.h>
#include <QtGui/qguiapplication_platform.h>

AvisoFn avisar = nullptr;
QString pastaUi, pastaWeb;
static void (*regFn)(const char *) = nullptr; static void areasX11();
void registro(const QString &s) { if (regFn) regFn(s.toUtf8().constData()); else fprintf(stderr, "%s\n", qPrintable(s)); }

static void filtroMsg(QtMsgType t, const QMessageLogContext &, const QString &m) {
    if (t == QtDebugMsg || t == QtInfoMsg) return;
    if (qEnvironmentVariableIsSet("MIRRA_QT_LOG")) fprintf(stderr, "qt: %s\n", qPrintable(m));
}

API int mq_iniciar(AvisoFn fn, void (*reg)(const char *), const char *ui, const char *web, const char *argv0) {
    avisar = fn; regFn = reg; pastaUi = QString::fromUtf8(ui); pastaWeb = QString::fromUtf8(web);
    static int argc = 1; static QByteArray a0 = argv0; static char *argv[] = {a0.data(), nullptr};
    qInstallMessageHandler(filtroMsg);
    QWebEngineUrlScheme esq("mirra");
    esq.setSyntax(QWebEngineUrlScheme::Syntax::Host);
    esq.setFlags(QWebEngineUrlScheme::SecureScheme | QWebEngineUrlScheme::CorsEnabled | QWebEngineUrlScheme::FetchApiAllowed);
    QWebEngineUrlScheme::registerScheme(esq);
    QCoreApplication::setAttribute(Qt::AA_ShareOpenGLContexts);
    QGuiApplication::setHighDpiScaleFactorRoundingPolicy(Qt::HighDpiScaleFactorRoundingPolicy::PassThrough);
    QSurfaceFormat f; f.setAlphaBufferSize(8); f.setRedBufferSize(8); f.setGreenBufferSize(8); f.setBlueBufferSize(8);
    f.setStencilBufferSize(8); f.setDepthBufferSize(0); f.setSwapInterval(0);
    QSurfaceFormat::setDefaultFormat(f);
    auto *app = new QApplication(argc, argv);
    app->setApplicationName("Mirra"); app->setApplicationDisplayName("");
    app->setDesktopFileName("io.github.finjackin1.Mirra");
    app->setQuitOnLastWindowClosed(false);
    auto telas = [] { aviso(0, EV_TELAS); areasX11(); };
    auto ligar = [telas](QScreen *s) { QObject::connect(s, &QScreen::geometryChanged, qApp, telas); QObject::connect(s, &QScreen::availableGeometryChanged, qApp, telas); };
    for (auto *s : app->screens()) ligar(s);
    QObject::connect(app, &QGuiApplication::screenAdded, app, [=](QScreen *s) { ligar(s); telas(); });
    QObject::connect(app, &QGuiApplication::screenRemoved, app, telas);
    QObject::connect(app->styleHints(), &QStyleHints::colorSchemeChanged, app, [] { aviso(0, EV_TEMA); });
    struct Pal : QObject { bool eventFilter(QObject *o, QEvent *e) override { if (e->type() == QEvent::ApplicationPaletteChange && o == qApp) aviso(0, EV_TEMA); return false; } };
    app->installEventFilter(new Pal);
    kwinIniciar(); areasX11();
    return 1;
}
API int mq_rodar() { return qApp->exec(); }
// Laco dentro de laco (dialogos): roda ate mq_sair_interno
static QVector<QEventLoop *> lacos;
API void mq_rodar_interno() { QEventLoop l; lacos.append(&l); l.exec(); lacos.removeOne(&l); }
API void mq_sair_interno() { if (!lacos.isEmpty()) lacos.last()->quit(); }
API void mq_sair() { naInterface([] { kwinEncerrar(); qApp->quit(); }); }
API void mq_acordar() { if (qApp) QMetaObject::invokeMethod(qApp, [] { aviso(0, EV_TAREFA); }, Qt::QueuedConnection); }
API int mq_na_interface() { return qApp && QThread::currentThread() == qApp->thread(); }

// ---- relogios (System.Windows.Forms.Timer) ----
static QHash<int, QTimer *> relogios;
API void mq_relogio(int id, int ms, void (*fn)(int)) { // ms < 0 = parar
    auto *t = relogios.value(id);
    if (ms < 0) { if (t) { t->stop(); relogios.remove(id); t->deleteLater(); } return; }
    if (!t) { t = new QTimer(qApp); t->setTimerType(Qt::PreciseTimer); relogios[id] = t; QObject::connect(t, &QTimer::timeout, [=] { fn(id); }); }
    t->start(ms);
}

// ---- telas ----
QHash<QString, QRectF> areasUteis, areasSonda;
bool ehX11() { static const bool v = QGuiApplication::platformName() == "xcb"; return v; }
bool temCamada() {
    static const bool v = [] {
        auto *q = qApp->nativeInterface<QNativeInterface::QWaylandApplication>(); if (!q || !q->display() || qEnvironmentVariableIsSet("MIRRA_SEM_CAMADA")) return false;
        bool tem = false; auto *d = q->display(); auto *f = wl_display_create_queue(d); auto *w = static_cast<wl_display *>(wl_proxy_create_wrapper(d));
        wl_proxy_set_queue(reinterpret_cast<wl_proxy *>(w), f); auto *r = wl_display_get_registry(w); wl_proxy_wrapper_destroy(w);
        static const wl_registry_listener L = {[](void *p, wl_registry *, uint32_t, const char *i, uint32_t) { if (!qstrcmp(i, "zwlr_layer_shell_v1")) *static_cast<bool *>(p) = true; }, [](void *, wl_registry *, uint32_t) {}};
        wl_registry_add_listener(r, &L, &tem); wl_display_roundtrip_queue(d, f); wl_registry_destroy(r); wl_event_queue_destroy(f); return tem;
    }();
    return v;
}
static void areasX11() { if (ehX11()) for (auto *s : qApp->screens()) { QRectF a = s->availableGeometry(); aviso(0, EV_TELAS, a.x(), a.y(), a.width(), a.height(), s->name().toUtf8()); } }
API int mq_telas(double *o, int max) { // por tela: x y w h escala principal
    auto l = qApp->screens(); int n = 0;
    for (auto *s : l) {
        if (n >= max) break;
        auto g = s->geometry(); auto *p = o + n * 6;
        p[0] = g.x(); p[1] = g.y(); p[2] = g.width(); p[3] = g.height(); p[4] = s->devicePixelRatio(); p[5] = s == qApp->primaryScreen();
        n++;
    }
    return n;
}
API void mq_tela_nome(int i, char *o, int max) { auto l = qApp->screens(); qstrncpy(o, i < l.size() ? l[i]->name().toUtf8().constData() : "", max); }

// ---- tema ----
API int mq_escuro() { return qApp->palette().color(QPalette::Window).lightness() < 128; }
API unsigned mq_destaque() { return qApp->palette().color(QPalette::Highlight).rgb(); }
API int mq_focado() { return QGuiApplication::focusWindow() != nullptr; }
API int mq_animacoes() { return qApp->style()->styleHint(QStyle::SH_Widget_Animation_Duration) > 0; }
// efeito do KWin que faz a janela sair do icone da barra (pasta CachyOS, local.doicone)
API int mq_efeito_icone() {
    if (!mq_animacoes() || QStandardPaths::locate(QStandardPaths::GenericDataLocation, "kwin/effects/local.doicone/metadata.json").isEmpty()) return 0;
    return QSettings(QStandardPaths::writableLocation(QStandardPaths::GenericConfigLocation) + "/kwinrc", QSettings::IniFormat).value("Plugins/local.doiconeEnabled").toBool();
}
API int mq_duplo_ms() { return qApp->styleHints()->mouseDoubleClickInterval(); }
API int mq_arrasto_px() { return qApp->styleHints()->startDragDistance(); }

// ================= KWin =================
static const char *SERV = "io.github.finjackin1.Mirra";
void apertouFora();
class PonteKwin : public QObject, protected QDBusContext {
    Q_OBJECT
    Q_CLASSINFO("D-Bus Interface", "io.github.finjackin1.Mirra.KWin")
public:
    QQueue<QString> fila; QDBusMessage espera; bool temEspera = false; QTimer folga; qint64 visto = 0;
    PonteKwin() { QDBusConnection::sessionBus().connect({}, "/", "local.BarraMac", "Apertou", this, SLOT(apertou())); folga.setSingleShot(true); folga.setInterval(15000); connect(&folga, &QTimer::timeout, this, [this] { if (temEspera) responder("{}"); }); }
    void responder(const QString &s) { temEspera = false; folga.stop(); QDBusConnection::sessionBus().send(espera.createReply(s)); }
    void mandar(const QString &s) { if (temEspera) responder(s); else { fila.enqueue(s); if (fila.size() > 200) fila.dequeue(); } }
    // so o KWin pode falar aqui: sem isto qualquer programa da sessao mexeria nas posicoes
    bool doKwin() { static QString dono; auto r = message().service(); if (r == dono) return true;
        auto k = QDBusConnection::sessionBus().interface()->serviceOwner("org.kde.KWin"); if (k.isValid() && k.value() == r) { dono = r; return true; } return false; }
public slots:
    Q_NOREPLY void apertou() { apertouFora(); }
    QString proximo() {
        if (!doKwin()) return "{}";
        visto = QDateTime::currentMSecsSinceEpoch();
        if (!fila.isEmpty()) return fila.dequeue();
        if (temEspera) responder("{}");
        setDelayedReply(true); espera = message(); temEspera = true; folga.start(); return {};
    }
    void geometria(const QString &app, double x, double y, double w, double h) { if (doKwin()) aviso(0, EV_POSICAO, x, y, w, h, app.toUtf8()); }
    void fimMover(const QString &app) { if (doKwin()) aviso(0, EV_FIM_REDIM, 0, 0, 0, 0, app.toUtf8()); }
    void cursor(double id, double x, double y) { if (doKwin()) aviso(0, EV_CURSOR, id, x, y); }
    void area(const QString &tela, double x, double y, double w, double h) { if (!doKwin()) return; areasUteis[tela] = QRectF(x, y, w, h); aviso(0, EV_TELAS, x, y, w, h, tela.toUtf8()); }
};
static PonteKwin *pk = nullptr; static QString arqScript; static QString nomeScript;
static const char *SCRIPT = R"JS(
var S="%SERV%", P="/KWin", I="io.github.finjackin1.Mirra.KWin", PID=%PID%, pend={}, ligadas={}, naBarra={}, fora=%FORA%;
function nome(w){ return String(w.desktopFileName||w.resourceClass||""); }
function minha(w){ return w && w.pid===PID && !w.specialWindow && !w.popupWindow; }
function geo(w){ var g=w.frameGeometry; callDBus(S,P,I,"geometria",nome(w),g.x+0.0001,g.y+0.0001,g.width+0.0001,g.height+0.0001); }
function por(w,g){ var a=w.frameGeometry; var b=Object.assign({}, a, {x:g.x,y:g.y,width:g.w>0?g.w:a.width,height:g.h>0?g.h:a.height}); w.frameGeometry=b; }
function ligar(w){
  if(!minha(w)||ligadas[w.internalId]) return; ligadas[w.internalId]=1;
  var n=nome(w), p=pend[n];
  if(p){ if(p.pos) por(w,p.pos); if(p.topo!==undefined) w.keepAbove=p.topo; if(p.ativar) workspace.activeWindow=w; delete pend[n]; }
  if(w.normalWindow&&!w.skipTaskbar){ naBarra[w.internalId]=1; w.skipTaskbar=fora; } // a Central ja nasce fora: nao mexer
  geo(w);
  w.frameGeometryChanged.connect(function(){ geo(w); });
  w.interactiveMoveResizeFinished.connect(function(){ callDBus(S,P,I,"fimMover",nome(w)); });
}
function achar(n){ var l=workspace.windowList(); for(var i=0;i<l.length;i++) if(minha(l[i])&&nome(l[i])===n) return l[i]; return null; }
// so manda o que mudou. No inicio do PC o Mirra chega antes da barra: por isso tambem se confere quando uma barra aparece e a cada clique
var uteis={};
function areas(){ var ts=workspace.screens; for(var i=0;i<ts.length;i++){ var a=workspace.clientArea(KWin.MaximizeArea,ts[i],workspace.currentDesktop), k=[a.x,a.y,a.width,a.height].join(); if(uteis[ts[i].name]===k) continue; uteis[ts[i].name]=k; callDBus(S,P,I,"area",ts[i].name,a.x+0.0001,a.y+0.0001,a.width+0.0001,a.height+0.0001); } }
function executar(o){
  if(o.op==="cursor"){ areas(); var c=workspace.cursorPos; callDBus(S,P,I,"cursor",o.id+0.0001,c.x+0.0001,c.y+0.0001); return; }
  if(o.op==="areas"){ areas(); return; }
  if(o.op==="barra"){ fora=o.v; workspace.windowList().forEach(function(w){ if(naBarra[w.internalId]) w.skipTaskbar=fora; }); return; }
  if(!o.app) return;
  var w=achar(o.app);
  if(!w){ var p=pend[o.app]=pend[o.app]||{}; if(o.op==="mover") p.pos=o; if(o.op==="topo") p.topo=o.v; if(o.op==="ativar") p.ativar=true; if(o.op==="esquecer") delete pend[o.app]; return; }
  if(o.op==="mover") por(w,o);
  else if(o.op==="topo") w.keepAbove=o.v;
  else if(o.op==="ativar"){ if(w.minimized) w.minimized=false; workspace.activeWindow=w; }
}
function puxar(){ callDBus(S,P,I,"proximo",function(s){ try{ executar(JSON.parse(s)); }catch(e){ print("mirra: "+e); } puxar(); }); }
function barra(w){ if(w&&w.dock){ w.frameGeometryChanged.connect(areas); areas(); } }
workspace.windowAdded.connect(function(w){ ligar(w); barra(w); });
workspace.windowRemoved.connect(function(w){ if(w){ if(w.dock) areas(); delete ligadas[w.internalId]; delete naBarra[w.internalId]; } });
workspace.windowList().forEach(function(w){ ligar(w); barra(w); });
workspace.screensChanged.connect(areas);
areas(); puxar();
)JS";
// Icone a vista ao lado do relogio = as janelas do Mirra ficam fora da barra e o acesso e pelo icone (a Central lista as abertas).
// Icone dentro da setinha = voltam para a barra. A bandeja do KDE guarda o que esta na setinha em hiddenItems, pelo Id do icone.
static bool iconeAVista() {
    QFile f(QStandardPaths::writableLocation(QStandardPaths::GenericConfigLocation) + "/plasma-org.kde.plasma.desktop-appletsrc");
    if (!f.open(QIODevice::ReadOnly)) return false;
    bool tem = false;
    for (const QString &l : QString::fromUtf8(f.readAll()).split('\n')) {
        tem |= l == "plugin=org.kde.plasma.systemtray";
        if (l.startsWith("hiddenItems=") && l.mid(12).split(',').contains("Mirra_mirra")) return false;
    }
    return tem;
}
static void vigiarBandeja(bool agora) {
    static bool fora; fora = agora;
    static const QString arq = QStandardPaths::writableLocation(QStandardPaths::GenericConfigLocation) + "/plasma-org.kde.plasma.desktop-appletsrc";
    auto *v = new QFileSystemWatcher({arq}, pk); auto *t = new QTimer(pk); t->setSingleShot(true); t->setInterval(300);
    QObject::connect(v, &QFileSystemWatcher::fileChanged, t, qOverload<>(&QTimer::start));
    QObject::connect(t, &QTimer::timeout, pk, [v] {
        if (!v->files().contains(arq) && !v->addPath(arq)) return; // o KDE troca o arquivo inteiro ao salvar: vigiar o novo
        bool n = iconeAVista(); if (n != fora) { fora = n; kwinMandar({{"op", "barra"}, {"v", n}}); }
    });
}
void kwinIniciar() {
    auto b = QDBusConnection::sessionBus();
    if (!b.isConnected()) { registro("kwin: sem D-Bus"); return; }
    pk = new PonteKwin;
    // nome proprio por processo: duas instancias de teste nao se misturam
    QString serv = QString("%1.p%2").arg(SERV).arg(QCoreApplication::applicationPid());
    b.registerService(serv); b.registerObject("/KWin", pk, QDBusConnection::ExportAllSlots);
    if (!b.interface()->isServiceRegistered("org.kde.KWin").value()) { registro("kwin: outro gerenciador de janelas; posicao e foco ficam com ele"); return; }
    nomeScript = "mirra-" + QString::number(QCoreApplication::applicationPid());
    arqScript = QDir(qEnvironmentVariable("XDG_RUNTIME_DIR", QDir::tempPath())).filePath(nomeScript + ".js");
    QFile f(arqScript); if (!f.open(QIODevice::WriteOnly)) return;
    bool fora = iconeAVista(); vigiarBandeja(fora);
    f.write(QString(SCRIPT).replace("%FORA%", fora ? "true" : "false").replace("%SERV%", serv).replace("%PID%", QString::number(QCoreApplication::applicationPid())).toUtf8()); f.close();
    QDBusInterface s("org.kde.KWin", "/Scripting", "org.kde.kwin.Scripting", b);
    QDBusReply<int> r = s.call("loadScript", arqScript, nomeScript);
    if (!r.isValid() || r.value() < 0) { registro("kwin: script recusado: " + r.error().message()); return; }
    s.asyncCall("start"); // e nao /Scripting/ScriptN: o KWin repete o numero depois que algum script sai
}
void kwinEncerrar() {
    if (nomeScript.isEmpty()) return;
    QDBusInterface s("org.kde.KWin", "/Scripting", "org.kde.kwin.Scripting", QDBusConnection::sessionBus());
    s.call("unloadScript", nomeScript); QFile::remove(arqScript); nomeScript.clear();
}
void kwinMandar(const QJsonObject &o) { if (pk) pk->mandar(QString::fromUtf8(QJsonDocument(o).toJson(QJsonDocument::Compact))); }
bool kwinVivo() { return pk && (pk->temEspera || QDateTime::currentMSecsSinceEpoch() - pk->visto < 20000); }
API void mq_pedir_cursor(int id) { naInterface([=] { if (!kwinVivo()) { sondarCursor(id); return; } kwinMandar({{"op", "cursor"}, {"id", id}}); }); }
#include "nucleo.moc"
