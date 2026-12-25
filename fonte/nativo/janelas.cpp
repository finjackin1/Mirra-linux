#include "janelas.h"
#include <QDBusConnection>
#include <QDBusConnectionInterface>
#include <QWebEngineProfile>
#include <QWebEngineScript>
#include <QWebEngineScriptCollection>
#include <QWebEngineSettings>
#include <QWebEngineUrlRequestJob>
#include <QWebEngineUrlSchemeHandler>
#include <LayerShellQt/window.h>
#include <KWindowEffects>
#include <KWindowShadow>
#include <wayland-client.h>
#include <QtGui/qguiapplication_platform.h>

static QHash<int, Janela *> todas; static int proxId = 1;
Janela *jan(int id) { return todas.value(id); } static void faixas();

// ---------------- pagina ----------------
class Servidor : public QWebEngineUrlSchemeHandler {
public:
    using QWebEngineUrlSchemeHandler::QWebEngineUrlSchemeHandler;
    void requestStarted(QWebEngineUrlRequestJob *job) override {
        QString raiz = QDir(pastaUi).canonicalPath(), arq = QFileInfo(raiz + job->requestUrl().path()).canonicalFilePath();
        if (arq.isEmpty() || !arq.startsWith(raiz + "/")) { job->fail(QWebEngineUrlRequestJob::UrlNotFound); return; }
        auto *f = new QFile(arq, job);
        if (!f->open(QIODevice::ReadOnly)) { job->fail(QWebEngineUrlRequestJob::RequestFailed); return; }
        QByteArray t = arq.endsWith(".html") ? "text/html" : arq.endsWith(".css") ? "text/css" : arq.endsWith(".js") ? "text/javascript"
            : arq.endsWith(".ttf") ? "font/ttf" : arq.endsWith(".woff2") ? "font/woff2" : arq.endsWith(".svg") ? "image/svg+xml" : "application/octet-stream";
        job->reply(t, f);
    }
};
static const char *PREFIXO = "\x01mirra:";
static const char *PONTE = R"JS((function(){
 if(window.top!==window) return;
 var ouv=[], wv={postMessage:function(m){console.log('\u0001mirra:'+JSON.stringify(m));},
  postMessageWithAdditionalObjects:function(m,o){console.log('\u0001mirra:'+JSON.stringify(m));},
  addEventListener:function(t,f){if(t==='message')ouv.push(f);},
  removeEventListener:function(t,f){ouv=ouv.filter(function(x){return x!==f;});}};
 window.chrome=window.chrome||{}; window.chrome.webview=wv;
 window.__mirra=function(d){var e={data:d};ouv.slice().forEach(function(f){try{f(e);}catch(x){console.error(x&&x.stack||x);}});};
 var s=document.createElement('link'); s.rel='stylesheet'; s.href='mirra://ui/linux.css';
 (function por(){ if(document.head) document.head.appendChild(s); else setTimeout(por,0); })();
})();)JS";
static QWebEngineProfile *perfil() {
    static QWebEngineProfile *p = nullptr;
    if (p) return p;
    p = new QWebEngineProfile("mirra", qApp);
    p->setPersistentStoragePath(pastaWeb); p->setCachePath(pastaWeb + "/cache");
    p->setHttpCacheType(QWebEngineProfile::NoCache);
    p->installUrlSchemeHandler("mirra", new Servidor(p));
    QWebEngineScript s; s.setName("mirra"); s.setInjectionPoint(QWebEngineScript::DocumentCreation); s.setWorldId(QWebEngineScript::MainWorld);
    s.setSourceCode(PONTE); p->scripts()->insert(s);
    return p;
}
void WebPagina::javaScriptConsoleMessage(JavaScriptConsoleMessageLevel n, const QString &m, int linha, const QString &fonte) {
    if (m.startsWith(QLatin1String(PREFIXO))) { aviso(j->id, EV_WEB_MSG, 0, 0, 0, 0, m.mid(7).toUtf8()); return; }
    if (n == ErrorMessageLevel) aviso(j->id, EV_WEB_ERRO, linha, 0, 0, 0, (m + " (" + fonte + ":" + QString::number(linha) + ")").toUtf8());
}
bool WebPagina::acceptNavigationRequest(const QUrl &u, NavigationType, bool) { return u.scheme() == "mirra" || u.scheme() == "about" || u.scheme() == "data" || u.scheme() == "blob"; }

// ---------------- moldura ----------------
Moldura::Moldura(Janela *j) : j(j) { }
// Regiao vazia = sem desfoque. Nunca chamar enableBlurBehind(false): onde o desfoque vem do ext_background_effect_v1 (COSMIC), o KWindowSystem
// (visto no 6.24, installBlur) apaga uma regiao nula e derruba o programa. Uma regiao fora da janela tem o mesmo efeito.
static void desfocar(QWindow *w, const QRegion &r) {
    static const char *LIGADO = "mirraDesfoque";
    if (r.isEmpty() && !w->property(LIGADO).toBool()) return;
    w->setProperty(LIGADO, !r.isEmpty());
    KWindowEffects::enableBlurBehind(w, true, r.isEmpty() ? QRegion(-2, -2, 1, 1) : r);
}
void Moldura::arrumar() {
    if (!j->web) return;
    j->web->setGeometry(0, qRound(j->desce), width(), height());
    if (j->especie == PAINEL && windowHandle() && isVisible() && j->visivel) {
        QRectF r(0, qMax(0.0, j->desce), width(), qMax(0.0, height() - qAbs(j->desce)));   // desce < 0: some para cima, atras da barra de cima
        if (j->vidro) {
            QPainterPath p; p.addRoundedRect(QRectF(0, j->desce, width(), height()), j->canto, j->canto);
            desfocar(windowHandle(), r.height() > 1 ? QRegion(p.toFillPolygon().toPolygon()) & rect() : QRegion());
        } else desfocar(windowHandle(), QRegion());
        windowHandle()->setMask(j->desce != 0 ? QRegion(r.toAlignedRect()) : QRegion());
    }
}
void Moldura::paintEvent(QPaintEvent *) {
    QPainter p(this);
    if (j->especie == PAINEL || j->especie == FILHA) { p.setCompositionMode(QPainter::CompositionMode_Source); p.fillRect(rect(), Qt::transparent); }
    else p.fillRect(rect(), fundo);
}
bool Moldura::event(QEvent *e) {
    switch (e->type()) {
    case QEvent::WindowActivate: aviso(j->id, EV_FOCO, 1); break;
    case QEvent::WindowDeactivate: aviso(j->id, EV_FOCO, 0); break;
    case QEvent::WindowStateChange: aviso(j->id, EV_ESTADO, isMinimized() ? 1 : isFullScreen() ? 2 : 0); break;
    case QEvent::DevicePixelRatioChange: aviso(j->id, EV_ESCALA, devicePixelRatioF()); break;
    case QEvent::Resize: aviso(j->id, EV_TAMANHO, width(), height(), devicePixelRatioF()); break;
    default: break;
    }
    return QWidget::event(e);
}
void Moldura::closeEvent(QCloseEvent *e) { e->ignore(); aviso(j->id, EV_FECHAR); }

// arquivos soltos na pagina: o navegador nao da o caminho, entao o Qt pega antes
class Solta : public QObject {
public:
    Janela *j; Solta(Janela *j, QObject *p) : QObject(p), j(j) {}
    QStringList cam;
    bool eventFilter(QObject *, QEvent *e) override {
        if (e->type() == QEvent::Drop) {
            auto *d = static_cast<QDropEvent *>(e); QJsonArray a;
            for (auto &u : d->mimeData()->urls()) if (u.isLocalFile()) a.append(u.toLocalFile());
            if (a.isEmpty()) return false;
            aviso(j->id, EV_WEB_ARQUIVOS, 0, 0, 0, 0, QJsonDocument(a).toJson(QJsonDocument::Compact));
            // a pagina ainda precisa saber que acabou o arrasto (some o aviso "solte aqui")
            QDragLeaveEvent sai; QCoreApplication::sendEvent(j->web->focusProxy() ? j->web->focusProxy() : j->web, &sai);
            d->acceptProposedAction(); return true;
        }
        if (e->type() == QEvent::ChildAdded) if (auto *w = qobject_cast<QWidget *>(static_cast<QChildEvent *>(e)->child())) w->installEventFilter(this);
        return false;
    }
};

// ---------------- janela do video ----------------
VideoJanela::VideoJanela(Janela *j) : j(j) {
    setSurfaceType(QSurface::OpenGLSurface); setFormat(QSurfaceFormat::defaultFormat());
    setFlags(Qt::Window | Qt::FramelessWindowHint);
}
static int botoes(Qt::MouseButton b) { return b == Qt::LeftButton ? 1 : b == Qt::RightButton ? 2 : b == Qt::MiddleButton ? 4 : b == Qt::BackButton ? 8 : b == Qt::ForwardButton ? 16 : 0; }
bool VideoJanela::event(QEvent *e) {
    switch (e->type()) {
    case QEvent::MouseButtonPress: case QEvent::MouseButtonDblClick: { auto *m = static_cast<QMouseEvent *>(e); aviso(j->id, EV_RATO_DESCE, m->position().x(), m->position().y(), botoes(m->button()), 0); return true; }
    case QEvent::MouseButtonRelease: { auto *m = static_cast<QMouseEvent *>(e); aviso(j->id, EV_RATO_SOBE, m->position().x(), m->position().y(), botoes(m->button()), 0); return true; }
    case QEvent::MouseMove: { auto *m = static_cast<QMouseEvent *>(e); int b = 0; for (auto q : {Qt::LeftButton, Qt::RightButton, Qt::MiddleButton}) if (m->buttons() & q) b |= botoes(q); aviso(j->id, EV_RATO_MOVE, m->position().x(), m->position().y(), b); return true; }
    case QEvent::Wheel: { auto *m = static_cast<QWheelEvent *>(e); auto d = m->angleDelta(); aviso(j->id, EV_RATO_RODA, m->position().x(), m->position().y(), d.y() ? d.y() : d.x(), int(m->modifiers())); return true; }
    case QEvent::Enter: { auto *m = static_cast<QEnterEvent *>(e); aviso(j->id, EV_RATO_ENTRA, m->position().x(), m->position().y()); break; }
    case QEvent::Leave: aviso(j->id, EV_RATO_SAI); break;
    case QEvent::KeyPress: case QEvent::KeyRelease: {
        auto *k = static_cast<QKeyEvent *>(e);
        aviso(j->id, e->type() == QEvent::KeyPress ? EV_TECLA_DESCE : EV_TECLA_SOBE, k->nativeScanCode(), k->key(), int(k->modifiers()), k->isAutoRepeat(), k->text().toUtf8());
        return true; }
    case QEvent::InputMethodQuery: { // acentos (tecla morta) e IME escrevem aqui
        auto *q = static_cast<QInputMethodQueryEvent *>(e);
        if (q->queries() & Qt::ImEnabled) q->setValue(Qt::ImEnabled, true);
        if (q->queries() & Qt::ImCursorRectangle) q->setValue(Qt::ImCursorRectangle, QRect(width() / 2, height() - 20, 1, 20));
        if (q->queries() & Qt::ImHints) q->setValue(Qt::ImHints, int(Qt::ImhNoPredictiveText));
        q->accept(); return true; }
    case QEvent::InputMethod: { auto *q = static_cast<QInputMethodEvent *>(e); if (!q->commitString().isEmpty()) aviso(j->id, EV_TEXTO, 0, 0, 0, 0, q->commitString().toUtf8()); q->accept(); return true; }
    case QEvent::Resize: { auto r = QWindow::event(e); aviso(j->id, EV_TAMANHO, width(), height(), devicePixelRatio()); return r; }
    case QEvent::DevicePixelRatioChange: aviso(j->id, EV_ESCALA, devicePixelRatio()); break;
    case QEvent::FocusIn: aviso(j->id, EV_FOCO, 1); break;
    case QEvent::FocusOut: aviso(j->id, EV_FOCO, 0); break;
    case QEvent::Expose: aviso(j->id, EV_EXPOSTA, isExposed()); break;
    case QEvent::WindowStateChange: aviso(j->id, EV_ESTADO, windowStates() & Qt::WindowMinimized ? 1 : windowStates() & Qt::WindowFullScreen ? 2 : 0); break;
    case QEvent::Close: static_cast<QCloseEvent *>(e)->ignore(); aviso(j->id, EV_FECHAR); return true;
    default: break;
    }
    return QWindow::event(e);
}

// ---------------- sombra igual a das janelas do Windows 11 ----------------
static KWindowShadowTile::Ptr azulejo(const QImage &i) { auto t = KWindowShadowTile::Ptr::create(); t->setImage(i); t->create(); return t; }
static void sombra(QWindow *w, double canto) {
    if (!w) return;
    delete w->findChild<KWindowShadow *>();
    const int M = 40, C = qMax(1, int(canto)), L = 2 * (M + C) + 1; const double dy = 8, op = .30;
    // sombra de um retangulo de cantos curvos: distancia ate a borda, caindo suave
    QImage im(L, L, QImage::Format_ARGB32_Premultiplied);
    for (int y = 0; y < L; y++) for (int x = 0; x < L; x++) {
        double px = x + .5 - L / 2.0, py = y + .5 - L / 2.0 - dy * .5, hx = L / 2.0 - M - C, hy = hx;
        double qx = qMax(qAbs(px) - hx, 0.0), qy = qMax(qAbs(py) - hy, 0.0), d = std::hypot(qx, qy) - C;
        double t = qBound(0.0, 1 - d / (M - dy), 1.0); int a = int(255 * op * t * t * t);
        im.setPixel(x, y, qRgba(0, 0, 0, a));
    }
    // o miolo (embaixo da janela) fica vazio: janela transparente nao pode escurecer
    { QPainter p(&im); p.setRenderHint(QPainter::Antialiasing); p.setCompositionMode(QPainter::CompositionMode_Clear); p.setPen(Qt::NoPen); p.setBrush(Qt::black); p.drawRoundedRect(QRectF(M, M, L - 2 * M, L - 2 * M), C, C); }
    int e = M + C; auto *s = new KWindowShadow(w);
    s->setTopLeftTile(azulejo(im.copy(0, 0, e, e))); s->setTopTile(azulejo(im.copy(e, 0, 1, M))); s->setTopRightTile(azulejo(im.copy(e + 1, 0, e, e)));
    s->setLeftTile(azulejo(im.copy(0, e, M, 1))); s->setRightTile(azulejo(im.copy(L - M, e, M, 1)));
    s->setBottomLeftTile(azulejo(im.copy(0, e + 1, e, e))); s->setBottomTile(azulejo(im.copy(e, L - M, 1, M))); s->setBottomRightTile(azulejo(im.copy(e + 1, e + 1, e, e)));
    s->setPadding(QMargins(M, M, M, M)); s->setWindow(w); s->create();
}

// ---------------- API ----------------
API int mq_jan_nova(int especie, const char *appId) {
    auto *j = new Janela; j->id = proxId++; j->especie = Especie(especie); j->appId = QString::fromUtf8(appId); todas[j->id] = j;
    QString antes = QGuiApplication::desktopFileName(); QGuiApplication::setDesktopFileName(j->appId);
    if (especie == VIDEO) { j->v = new VideoJanela(j); j->v->setProperty("mirraApp", j->appId); }
    else {
        j->w = new Moldura(j);
        if (especie == PAINEL) { j->w->setWindowFlags((temCamada() ? Qt::Window : Qt::Tool | Qt::WindowStaysOnTopHint) | Qt::FramelessWindowHint); j->w->setAttribute(Qt::WA_TranslucentBackground); j->canto = 8; }
        else if (especie == FILHA) { j->w->setWindowFlags(Qt::Window | Qt::FramelessWindowHint); j->w->setAttribute(Qt::WA_TranslucentBackground); }
        else j->w->setWindowFlags(Qt::Window | Qt::WindowTitleHint | Qt::WindowSystemMenuHint | Qt::WindowMinimizeButtonHint | Qt::WindowCloseButtonHint);
    }
    QGuiApplication::setDesktopFileName(antes);
    return j->id;
}
API void mq_jan_fechar(int id) {
    auto *j = todas.take(id); if (!j) return;
    kwinMandar({{"op", "esquecer"}, {"app", j->appId}});
    j->visivel = false; faixas();
    if (j->v) { j->v->hide(); j->v->deleteLater(); }
    if (j->w) { j->w->hide(); if (j->pagina) j->pagina->j = j; if (j->web) { j->web->setPage(nullptr); delete j->pagina; } j->w->deleteLater(); }
    // eventos atrasados do Qt ainda podem olhar para j
    QTimer::singleShot(5000, qApp, [j] { delete j; });
}
API void mq_jan_titulo(int id, const char *t) { if (auto *j = jan(id)) { j->titulo = QString::fromUtf8(t); if (j->v) j->v->setTitle(j->titulo); else j->w->setWindowTitle(j->titulo); } }
API void mq_jan_icone(int id, const uchar *png, int n) { if (auto *j = jan(id)) { QPixmap p; p.loadFromData(png, n); j->icone = QIcon(p); if (j->v) j->v->setIcon(j->icone); else j->w->setWindowIcon(j->icone); } }
API void mq_jan_fundo(int id, unsigned argb) { if (auto *j = jan(id); j && j->w) { j->w->fundo = QColor::fromRgba(argb); j->w->update(); } }
API void mq_jan_canto(int id, double r) { if (auto *j = jan(id)) j->canto = r; }

static LayerShellQt::Window *camada(Janela *j) {
    j->w->winId(); auto *l = LayerShellQt::Window::get(j->w->windowHandle());
    return l;
}
static QScreen *telaDe(const QPointF &p) { for (auto *s : qApp->screens()) if (QRectF(s->geometry()).contains(p)) return s; return qApp->primaryScreen(); }
static void porCamada(Janela *j) { // painel ancorado a direita da tela dele, embaixo ou em cima (o lado mais perto): crescer nao mexe na borda da barra
    if (!temCamada()) { if (ehX11()) j->w->move(j->alvo.topLeft().toPoint()); return; } // no GNOME (Wayland) quem escolhe o lugar e ele
    auto *l = camada(j); auto r = j->alvo; auto *s = telaDe(r.center()); auto g = QRectF(s->geometry());
    // sem o KWin a altura das barras e um palpite: a janela e presa a area livre de verdade (zona 0) e so a distancia ate ela sai daqui
    const bool livre = !kwinVivo() && areasSonda.contains(s->name()); if (livre) g = areasSonda[s->name()];
    const bool cima = r.top() - g.top() < g.bottom() - r.bottom();
    l->setScreen(s); l->setCloseOnDismissed(false);
    l->setLayer(LayerShellQt::Window::LayerTop); l->setExclusiveZone(livre ? 0 : -1); l->setScope("mirra");
    l->setAnchors(LayerShellQt::Window::Anchors((cima ? LayerShellQt::Window::AnchorTop : LayerShellQt::Window::AnchorBottom) | LayerShellQt::Window::AnchorRight));
    l->setMargins(QMargins(0, cima ? qRound(r.top() - g.top()) : 0, qRound(g.right() - r.right()), cima ? 0 : qRound(g.bottom() - r.bottom())));
    l->setKeyboardInteractivity(j->semAtivar ? LayerShellQt::Window::KeyboardInteractivityNone : LayerShellQt::Window::KeyboardInteractivityOnDemand);
    l->setActivateOnShow(!j->semAtivar);
}
// no X11 o programa mesmo poe a janela no lugar; no Wayland so o KWin (script)
static void mover(Janela *j, double x, double y, int w, int h) { if (ehX11()) { if (j->qw()) j->qw()->setPosition(qRound(x), qRound(y)); } else kwinMandar({{"op", "mover"}, {"app", j->appId}, {"x", x}, {"y", y}, {"w", w}, {"h", h}}); }
API void mq_jan_por(int id, double x, double y, double w, double h) {
    auto *j = jan(id); if (!j) return;
    bool mudou = QRectF(x, y, w, h).topLeft() != j->alvo.topLeft();
    j->alvo = QRectF(x, y, w, h); QSize t(qMax(1, qRound(w)), qMax(1, qRound(h)));
    if (j->cheia) return;
    switch (j->especie) {
    case VIDEO:
        if (j->v->size() != t) j->v->resize(t);
        if (mudou || !j->visivel) mover(j, x, y, t.width(), t.height());
        break;
    case PAINEL: porCamada(j); if (j->w->size() != t) j->w->resize(t); break;
    case FILHA: j->w->setGeometry(QRect(QPoint(qRound(x), qRound(y)), t)); break;
    case NORMAL: if (j->w->size() != t) j->w->setFixedSize(t); if (mudou || !j->visivel) mover(j, x, y, 0, 0); break;
    }
}
API void mq_jan_tamanho(int id, double w, double h) { if (auto *j = jan(id)) { QSize t(qRound(w), qRound(h)); if (j->v) j->v->resize(t); else if (j->especie == NORMAL) j->w->setFixedSize(t); else j->w->resize(t); } }
API void mq_jan_minimo(int id, double w, double h) { if (auto *j = jan(id); j && j->v) j->v->setMinimumSize(QSize(qRound(w), qRound(h))); }
API void mq_jan_dono(int id, int dono) { // folha presa dentro da janela do dono (subsurface): anda junto com ela
    auto *j = jan(id), *d = jan(dono); if (!j || !d || !d->qw()) return;
    j->dono = dono; j->w->winId(); j->w->windowHandle()->setParent(d->qw());
}
// Janela escondida continua "viva" para a pagina (como no WebView2): ela mede, desenha e abre ja no tamanho certo.
static void viva(Janela *j, bool sim) {
    if (!j->w || !j->web || j->w->testAttribute(Qt::WA_DontShowOnScreen) == sim) return;
    j->w->hide(); j->w->setAttribute(Qt::WA_DontShowOnScreen, sim);
    if (sim) { j->w->show(); j->w->arrumar(); }
}
// a imagem feita enquanto estava escondida nao pode sobrar por baixo da nova (o transparente somaria as duas)
static void limpar(Janela *j) { j->w->update(); for (auto *c : j->w->findChildren<QWidget *>()) c->update(); }
// Clicar na barra do KDE nao tira o foco de ninguem, entao o painel aberto nao sabia do clique. Enquanto ha painel com foco na tela,
// uma faixa invisivel cobre as barras de cada monitor: o clique ali vale como perder o foco. Esse clique nao chega na barra, como
// nos menus do KDE (KWin PopupInputFilter). O resto da tela ja tira o foco sozinho e o clique passa direto.
class Faixa : public QRasterWindow {
public:
    Faixa(QScreen *s, const QRect &r) { // r = dentro da tela
        setScreen(s); setFlags(Qt::FramelessWindowHint); QSurfaceFormat f; f.setAlphaBufferSize(8); setFormat(f); resize(r.size());
        auto *l = LayerShellQt::Window::get(this); l->setScreen(s); l->setLayer(LayerShellQt::Window::LayerOverlay); l->setExclusiveZone(-1); l->setScope("mirra-fora");
        l->setAnchors(LayerShellQt::Window::Anchors(LayerShellQt::Window::AnchorTop | LayerShellQt::Window::AnchorLeft)); l->setMargins(QMargins(r.x(), r.y(), 0, 0));
        l->setKeyboardInteractivity(LayerShellQt::Window::KeyboardInteractivityNone); l->setActivateOnShow(false); show();
    }
protected:
    void paintEvent(QPaintEvent *) override { QPainter p(this); p.setCompositionMode(QPainter::CompositionMode_Source); p.fillRect(QRect(QPoint(), size()), Qt::transparent); }
    void mousePressEvent(QMouseEvent *) override { for (auto *j : std::as_const(todas)) if (j->especie == PAINEL && j->visivel && !j->semAtivar) aviso(j->id, EV_FOCO, 0); }
};
void apertouFora() { for (auto *j : std::as_const(todas)) if (j->especie == PAINEL && j->visivel && !j->semAtivar) aviso(j->id, EV_FOCO, 0); }
static void faixas() {
    static QList<Faixa *> ha; bool quer = false;
    for (auto *j : std::as_const(todas)) quer |= j->especie == PAINEL && j->visivel && !j->semAtivar;
    // com o estilo Mac, a barra e a dock avisam o aperto (sinal local.BarraMac): o mesmo clique fecha o painel e ainda abre o que foi clicado
    if (quer && QDBusConnection::sessionBus().interface()->isServiceRegistered("local.CentralMac")) quer = false;
    if (!temCamada()) quer = false;
    if (quer == !ha.isEmpty()) return;
    for (auto *f : ha) { f->hide(); f->deleteLater(); }
    ha.clear(); if (!quer) return;
    for (auto *s : qApp->screens()) {
        QRect g = s->geometry(), u = areasUteis.value(s->name()).toRect() & g; if (u.isEmpty()) continue;
        for (const QRect &r : QRegion(g) - QRegion(u)) if (r.width() > 3 && r.height() > 3) ha << new Faixa(s, r.translated(-g.topLeft()));
    }
}
// ---------------- sonda: onde esta o mouse, sem o KWin ----------------
// O Wayland so diz onde o mouse esta a quem esta embaixo dele: uma janela transparente cobre cada tela por um instante, recebe a posicao
// e some (lida direto do Wayland: o COSMIC avisa a entrada sem fechar o quadro, e o Qt guardaria o aviso ate o mouse mexer). Outra igual, que respeita as barras, mede quanto espaco elas ocupam (o tamanho que o ambiente da a ela).
class Sonda : public QRasterWindow {
public:
    std::function<void()> mediu; bool medida = false;
    Sonda(QScreen *s, bool livre) {
        setScreen(s); setFlags(Qt::FramelessWindowHint | (livre ? Qt::WindowTransparentForInput : Qt::Widget)); QSurfaceFormat f; f.setAlphaBufferSize(8); setFormat(f);
        auto *l = LayerShellQt::Window::get(this); l->setScreen(s); l->setLayer(LayerShellQt::Window::LayerOverlay); l->setExclusiveZone(livre ? 0 : -1); l->setScope("mirra-sonda");
        l->setAnchors(LayerShellQt::Window::Anchors(LayerShellQt::Window::AnchorTop | LayerShellQt::Window::AnchorBottom | LayerShellQt::Window::AnchorLeft | LayerShellQt::Window::AnchorRight));
        l->setKeyboardInteractivity(LayerShellQt::Window::KeyboardInteractivityNone); l->setActivateOnShow(false);
    }
protected:
    void paintEvent(QPaintEvent *) override { QPainter p(this); p.setCompositionMode(QPainter::CompositionMode_Source); p.fillRect(QRect(QPoint(), size()), Qt::transparent); }
    void exposeEvent(QExposeEvent *e) override { QRasterWindow::exposeEvent(e); if (isExposed() && !medida) { medida = true; if (mediu) mediu(); } }
};
// ponteiro proprio, numa fila propria: diz em qual superficie do Mirra o mouse entrou e onde
struct Ponteiro {
    wl_display *d = nullptr; wl_event_queue *f = nullptr; wl_pointer *p = nullptr; wl_surface *em = nullptr; QPointF pos;
    Ponteiro() {
        auto *q = qApp->nativeInterface<QNativeInterface::QWaylandApplication>(); if (!q) return;
        d = q->display(); f = wl_display_create_queue(d); auto *w = static_cast<wl_display *>(wl_proxy_create_wrapper(d)); wl_proxy_set_queue(reinterpret_cast<wl_proxy *>(w), f);
        auto *r = wl_display_get_registry(w); wl_proxy_wrapper_destroy(w); wl_seat *assento = nullptr;
        static const wl_registry_listener LR = {[](void *s, wl_registry *r, uint32_t n, const char *i, uint32_t) { auto **a = static_cast<wl_seat **>(s);
            if (!*a && !qstrcmp(i, "wl_seat")) *a = static_cast<wl_seat *>(wl_registry_bind(r, n, &wl_seat_interface, 1)); }, [](void *, wl_registry *, uint32_t) {}};
        wl_registry_add_listener(r, &LR, &assento); wl_display_roundtrip_queue(d, f); if (!assento) return;
        p = wl_seat_get_pointer(assento);
        static const wl_pointer_listener LP = {
            .enter = [](void *s, wl_pointer *, uint32_t, wl_surface *u, wl_fixed_t x, wl_fixed_t y) { auto *t = static_cast<Ponteiro *>(s); t->em = u; t->pos = {wl_fixed_to_double(x), wl_fixed_to_double(y)}; },
            .leave = [](void *s, wl_pointer *, uint32_t, wl_surface *) { static_cast<Ponteiro *>(s)->em = nullptr; },
            .motion = [](void *s, wl_pointer *, uint32_t, wl_fixed_t x, wl_fixed_t y) { static_cast<Ponteiro *>(s)->pos = {wl_fixed_to_double(x), wl_fixed_to_double(y)}; },
            .button = [](void *, wl_pointer *, uint32_t, uint32_t, uint32_t, uint32_t) {}, .axis = [](void *, wl_pointer *, uint32_t, uint32_t, wl_fixed_t) {}, .frame = [](void *, wl_pointer *) {},
            .axis_source = [](void *, wl_pointer *, uint32_t) {}, .axis_stop = [](void *, wl_pointer *, uint32_t, uint32_t) {}, .axis_discrete = [](void *, wl_pointer *, uint32_t, int32_t) {},
            .axis_value120 = [](void *, wl_pointer *, uint32_t, int32_t) {}, .axis_relative_direction = [](void *, wl_pointer *, uint32_t, uint32_t) {}};
        wl_pointer_add_listener(p, &LP, this); wl_display_flush(d);
    }
    void ler() { if (p) wl_display_dispatch_queue_pending(d, f); }
};
void sondarCursor(int id) {
    if (!temCamada()) { auto p = QCursor::pos(); aviso(0, EV_CURSOR, id, p.x(), p.y()); return; }
    struct Vez { QList<Sonda *> todas; QHash<QScreen *, Sonda *> livres; QHash<wl_surface *, QScreen *> donas; QPointer<QScreen> tela; QPointF p; bool fim = false; };
    static Ponteiro *mouse = nullptr; if (!mouse) mouse = new Ponteiro;
    mouse->ler(); mouse->em = nullptr; // so vale a entrada na sonda de agora
    auto v = std::make_shared<Vez>();
    auto acabar = [v, id] {
        if (v->fim) return; v->fim = true;
        auto *s = v->tela.data();
        if (s) {
            QRectF g = s->geometry(); auto *l = v->livres.value(s); const double sobra = l && l->medida ? qMax(0.0, g.height() - l->height()) : 0, y = v->p.y();
            // so se sabe a soma das barras. Mouse na de cima: o icone fica no meio dela, entao a altura e o dobro; o que faltar e a de baixo
            double cima = 0; if (sobra > 3 && y < qMin(sobra, 64.0)) cima = qMin(sobra, qMax(y + 1, qMax(24.0, 2 * y)));
            if (cima > 0 && sobra - cima < 16) cima = sobra;
            QRectF u = g.adjusted(0, cima, 0, cima - sobra);
            if (areasSonda.value(s->name()) != u) { areasSonda[s->name()] = u; aviso(0, EV_TELAS, u.x(), u.y(), u.width(), u.height(), s->name().toUtf8()); }
            aviso(0, EV_CURSOR, id, g.x() + v->p.x(), g.y() + y);
        }
        // sem resposta: o C# segue sozinho no prazo dele, com a ultima posicao conhecida
        for (auto *j : v->todas) { j->mediu = nullptr; j->hide(); j->deleteLater(); }
    };
    auto ver = [v, acabar] {
        mouse->ler(); if (auto *s = v->donas.value(mouse->em)) { v->tela = s; v->p = mouse->pos; }
        else if (mouse->em && qApp->screens().size() == 1) { v->tela = qApp->primaryScreen(); v->p = mouse->pos; }
        if (!v->tela) return; auto *l = v->livres.value(v->tela.data()); if (l && l->medida) QTimer::singleShot(0, qApp, acabar); };
    for (auto *s : qApp->screens()) {
        auto *l = new Sonda(s, true), *c = new Sonda(s, false); v->todas << l << c; v->livres[s] = l;
        l->mediu = ver; l->resize(s->size()); c->resize(s->size()); l->show(); c->show();
        v->donas[reinterpret_cast<wl_surface *>(c->winId())] = s; // no Wayland o winId do Qt e a propria superficie
    }
    auto *t = new QTimer(qApp); QObject::connect(t, &QTimer::timeout, qApp, [v, ver, t] { if (v->fim) t->deleteLater(); else ver(); }); t->start(5);
    QTimer::singleShot(300, qApp, acabar);
}
API void mq_jan_mostrar(int id, int semAtivar) {
    auto *j = jan(id); if (!j) return;
    viva(j, false); j->visivel = true;
    j->semAtivar = semAtivar;
    QString antes = QGuiApplication::desktopFileName(); QGuiApplication::setDesktopFileName(j->appId);
    if (j->especie == PAINEL) porCamada(j);
    if (j->v) { j->cheia ? j->v->showFullScreen() : j->v->show(); if (!j->cheia) sombra(j->v, j->canto); }
    else { j->w->show(); limpar(j); if (j->especie == PAINEL) sombra(j->w->windowHandle(), j->canto); j->w->arrumar(); if (j->web && !semAtivar) j->web->setFocus(); }
    QGuiApplication::setDesktopFileName(antes); faixas();
}
API void mq_jan_esconder(int id) { if (auto *j = jan(id)) { j->visivel = false; if (j->v) j->v->hide(); else { j->w->hide(); viva(j, true); } faixas(); } }
API void mq_jan_ativar(int id) {
    auto *j = jan(id); if (!j || !j->visivel) return;
    if (j->especie == PAINEL) { if (j->w->windowHandle()) j->w->windowHandle()->requestActivate(); return; }
    if (j->especie == FILHA) { if (j->web) j->web->setFocus(); return; }
    if (j->qw()->windowStates() & Qt::WindowMinimized) j->v ? j->v->showNormal() : j->w->showNormal();
    j->qw()->requestActivate(); j->qw()->raise();
    kwinMandar({{"op", "ativar"}, {"app", j->appId}});
}
API void mq_jan_ficha(const char *t) { qputenv("XDG_ACTIVATION_TOKEN", t); } // permissao de foco passada por quem foi clicado
API void mq_jan_minimizar(int id, int sim) { if (auto *j = jan(id)) { if (j->v) sim ? j->v->showMinimized() : j->v->showNormal(); else sim ? j->w->showMinimized() : j->w->showNormal(); } }
API void mq_jan_topo(int id, int sim) { if (auto *j = jan(id)) { j->porCima = sim; if (j->especie != PAINEL && ehX11() && j->qw()) j->qw()->setFlag(Qt::WindowStaysOnTopHint, sim); else if (j->especie != PAINEL) kwinMandar({{"op", "topo"}, {"app", j->appId}, {"v", sim != 0}}); } }
API void mq_jan_cheia(int id, int sim) { if (auto *j = jan(id); j && j->v) { j->cheia = sim; if (!j->visivel) return; if (sim) { j->v->setMinimumSize({}); j->v->showFullScreen(); } else { j->v->showNormal(); j->v->resize(j->alvo.size().toSize()); } } }
API void mq_jan_mover(int id) { if (auto *j = jan(id); j && j->qw()) j->qw()->startSystemMove(); }
API void mq_jan_redim(int id, int lados) { if (auto *j = jan(id); j && j->qw()) j->qw()->startSystemResize(Qt::Edges(lados)); }
API void mq_jan_cursor(int id, int forma) {
    static const Qt::CursorShape f[] = {Qt::ArrowCursor, Qt::PointingHandCursor, Qt::SizeAllCursor, Qt::SizeVerCursor, Qt::SizeHorCursor, Qt::SizeFDiagCursor, Qt::SizeBDiagCursor, Qt::BlankCursor};
    if (auto *j = jan(id); j && forma >= 0 && forma < 8) { if (j->v) j->v->setCursor(f[forma]); else j->w->setCursor(f[forma]); }
}
API void mq_jan_desce(int id, double d) { if (auto *j = jan(id); j && j->w && j->desce != d) { j->desce = d; j->w->arrumar(); } }
API void mq_jan_vidro(int id, int sim) { if (auto *j = jan(id); j && j->w) { j->vidro = sim; j->w->arrumar(); } }
API double mq_jan_escala(int id) { auto *j = jan(id); return !j ? 1 : j->v ? j->v->devicePixelRatio() : j->w->devicePixelRatioF(); }
API void mq_dica(int id, const char *t, double x, double y) { // dica de tela dentro da janela do video
    static QLabel *l = nullptr; auto *j = jan(id); QString s = QString::fromUtf8(t);
    if (s.isEmpty() || !j || !j->v) { if (l) l->hide(); return; }
    if (!l) { l = new QLabel; l->setWindowFlags(Qt::ToolTip | Qt::FramelessWindowHint); l->setAttribute(Qt::WA_ShowWithoutActivating); l->setMargin(6); l->setForegroundRole(QPalette::ToolTipText); l->setBackgroundRole(QPalette::ToolTipBase); l->setAutoFillBackground(true); }
    l->hide(); l->setText(s); l->adjustSize(); l->winId(); l->windowHandle()->setTransientParent(j->v);
    l->move(j->v->position() + QPoint(qRound(x), qRound(y))); l->show();
}
// teste: imagem da janela com pagina
API int mq_jan_foto(int id, const char *arq) { auto *j = jan(id); return j && j->w && j->w->grab().save(QString::fromUtf8(arq)); }

// ---- web ----
API void mq_web_nova(int id, unsigned fundo) {
    auto *j = jan(id); if (!j || !j->w || j->web) return;
    j->web = new QWebEngineView(j->w); j->pagina = new WebPagina(perfil(), j, j->web); j->web->setPage(j->pagina);
    j->webFundo = QColor::fromRgba(fundo); j->pagina->setBackgroundColor(j->especie == PAINEL || j->especie == FILHA ? Qt::transparent : j->webFundo);
    j->web->setContextMenuPolicy(Qt::NoContextMenu);
    auto *s = j->pagina->settings();
    s->setAttribute(QWebEngineSettings::ShowScrollBars, true); s->setAttribute(QWebEngineSettings::ScrollAnimatorEnabled, true);
    s->setAttribute(QWebEngineSettings::LocalContentCanAccessRemoteUrls, false); s->setAttribute(QWebEngineSettings::JavascriptCanAccessClipboard, false);
    QObject::connect(j->pagina, &QWebEnginePage::loadFinished, qApp, [j](bool ok) { aviso(j->id, EV_WEB_PRONTA, ok); });
    QObject::connect(j->pagina, &QWebEnginePage::renderProcessTerminated, qApp, [j](auto st, int c) { aviso(j->id, EV_WEB_ERRO, -1, c, 0, 0, "pagina caiu"); if (st) j->pagina->triggerAction(QWebEnginePage::Reload); });
    auto *so = new Solta(j, j->web); j->web->installEventFilter(so); for (auto *c : j->web->findChildren<QWidget *>()) c->installEventFilter(so);
    j->w->arrumar(); j->web->show(); if (!j->visivel) viva(j, true);
}
API void mq_web_abrir(int id, const char *url) { if (auto *j = jan(id); j && j->pagina) j->pagina->load(QUrl(QString::fromUtf8(url).replace("https://mirra.local/", "mirra://ui/"))); }
API void mq_web_js(int id, int ped, const char *js) {
    if (auto *j = jan(id); j && j->pagina) j->pagina->runJavaScript("JSON.stringify((0,eval)(" + QString::fromUtf8(QJsonDocument(QJsonArray{QString::fromUtf8(js)}).toJson(QJsonDocument::Compact)).chopped(1).mid(1) + "))", 0,
        [id, ped](const QVariant &v) { aviso(id, EV_WEB_JS, ped, 0, 0, 0, v.isValid() && !v.isNull() ? v.toString().toUtf8() : QByteArray("null")); });
    else aviso(id, EV_WEB_JS, ped, 0, 0, 0, "null");
}
API void mq_web_msg(int id, const char *json) { if (auto *j = jan(id); j && j->pagina) j->pagina->runJavaScript("window.__mirra&&window.__mirra(" + QString::fromUtf8(json) + ")"); }
API void mq_web_fundo(int id, unsigned argb) { if (auto *j = jan(id)) { j->webFundo = QColor::fromRgba(argb); if (j->pagina) j->pagina->setBackgroundColor(j->especie == PAINEL || j->especie == FILHA ? Qt::transparent : j->webFundo); } }
API void mq_web_foco(int id) { if (auto *j = jan(id); j && j->web) j->web->setFocus(); }
API int mq_web_foto(int id, const char *arq) { auto *j = jan(id); return j && j->web && j->web->grab().save(QString::fromUtf8(arq)); }
