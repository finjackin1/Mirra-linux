// Bandeja, atalhos globais, area de transferencia, notificacoes e dialogos de arquivo.
#include "janelas.h"
#include <KStatusNotifierItem>
#include <KGlobalAccel>
#include <KSystemClipboard>
#include <QtDBus>
#include <LayerShellQt/window.h>

// ---- bandeja ----
static QHash<int, KStatusNotifierItem *> bandejas; static int proxB = 1;
static QIcon icone(const uchar *p, int n) { QPixmap x; if (p) x.loadFromData(p, n); return QIcon(x); }
API int mq_bandeja_nova(const char *nome, const char *itemMenu) {
    int id = proxB++; auto *k = new KStatusNotifierItem(QString::fromUtf8(nome), qApp); bandejas[id] = k;
    k->setStandardActionsEnabled(false); k->setCategory(KStatusNotifierItem::Communications); k->setStatus(KStatusNotifierItem::Active);
    QString it = QString::fromUtf8(itemMenu);
    if (!it.isEmpty()) { auto *m = new QMenu; m->addAction(it, [id] { aviso(0, EV_BANDEJA, id, 2); }); k->setContextMenu(m); }
    QObject::connect(k, &KStatusNotifierItem::activateRequested, qApp, [id](bool, const QPoint &p) { aviso(0, EV_BANDEJA, id, 1, p.x(), p.y()); });
    QObject::connect(k, &KStatusNotifierItem::scrollRequested, qApp, [id](int d, Qt::Orientation o) { if (o == Qt::Vertical) aviso(0, EV_BANDEJA, id, 3, d); });
    return id;
}
API void mq_bandeja_icone(int id, const uchar *p, int n) { if (auto *k = bandejas.value(id)) { auto i = icone(p, n); k->setIconByPixmap(i); k->setToolTipIconByPixmap(i); } }
API void mq_bandeja_texto(int id, const char *t) { if (auto *k = bandejas.value(id)) { auto s = QString::fromUtf8(t); k->setTitle("Mirra"); k->setToolTipTitle(s); } }
API void mq_bandeja_fim(int id) { if (auto *k = bandejas.take(id)) delete k; }

// ---- atalhos globais ----
static QHash<QString, QAction *> acoes;
API int mq_atalho(const char *nome, const char *titulo, const char *teclas) { // teclas vazio = desligar; 0 = ocupado
    QString n = QString::fromUtf8(nome); auto *a = acoes.value(n);
    if (!*teclas) { if (a) { KGlobalAccel::self()->removeAllShortcuts(a); acoes.remove(n); delete a; } return 1; }
    QKeySequence s = QKeySequence::fromString(QString::fromUtf8(teclas), QKeySequence::PortableText);
    if (s.isEmpty()) return 0;
    if (!a) {
        a = new QAction(qApp); a->setObjectName(n); a->setText(QString::fromUtf8(titulo)); a->setProperty("componentName", "io.github.finjackin1.Mirra"); a->setProperty("componentDisplayName", "Mirra"); acoes[n] = a;
        QObject::connect(a, &QAction::triggered, qApp, [n] { aviso(0, EV_ATALHO, 0, 0, 0, 0, n.toUtf8()); });
    }
    KGlobalAccel::self()->setShortcut(a, {s}, KGlobalAccel::NoAutoloading);
    if (KGlobalAccel::self()->shortcut(a).contains(s)) return 1;
    KGlobalAccel::self()->removeAllShortcuts(a); acoes.remove(n); delete a; return 0;
}

// ---- area de transferencia (funciona sem a janela estar em foco) ----
static KSystemClipboard *cb() {
    static KSystemClipboard *c = nullptr;
    if (!c) { c = KSystemClipboard::instance(); QObject::connect(c, &KSystemClipboard::changed, qApp, [](QClipboard::Mode m) { if (m == QClipboard::Clipboard) { auto *d = cb()->mimeData(m); aviso(0, EV_CLIP, d && d->hasFormat("application/x-mirra")); } }); }
    return c;
}
API void mq_clip_iniciar() { cb(); }
API void mq_clip_texto(const char *t) { auto *m = new QMimeData; m->setText(QString::fromUtf8(t)); m->setData("application/x-mirra", "1"); cb()->setMimeData(m, QClipboard::Clipboard); }
API void mq_clip_imagem(const uchar *png, int n, const char *mime) {
    QByteArray b((const char *)png, n); auto *m = new QMimeData; m->setData(mime, b);
    if (qstrcmp(mime, "image/png")) { QImage i; if (i.loadFromData(b)) { QByteArray o; QBuffer f(&o); f.open(QIODevice::WriteOnly); i.save(&f, "PNG"); m->setData("image/png", o); } }
    m->setData("application/x-mirra", "1"); cb()->setMimeData(m, QClipboard::Clipboard);
}
// o que tem: 1 texto, 2 imagem, 4 arquivos
API int mq_clip_tem() { auto *d = cb()->mimeData(QClipboard::Clipboard); if (!d) return 0; int r = 0; if (d->hasUrls()) for (auto &u : d->urls()) if (u.isLocalFile()) r |= 4; if (d->hasText()) r |= 1;
    for (auto &f : d->formats()) if (f.startsWith("image/")) r |= 2; if (d->hasImage()) r |= 2; return r; }
static QByteArray guardado;
API const char *mq_clip_ler(int qual, int *n) {
    guardado.clear(); auto *d = cb()->mimeData(QClipboard::Clipboard); *n = 0; if (!d) return nullptr;
    if (qual == 1) guardado = d->text().toUtf8();
    else if (qual == 4) { QStringList l; for (auto &u : d->urls()) if (u.isLocalFile()) l << u.toLocalFile(); guardado = l.join('\n').toUtf8(); }
    else {
        if (d->hasFormat("image/png")) guardado = d->data("image/png");
        if (guardado.isEmpty()) { QImage i = qvariant_cast<QImage>(d->imageData()); if (i.isNull()) for (auto &f : d->formats()) if (f.startsWith("image/") && i.loadFromData(d->data(f))) break;
            if (!i.isNull()) { QBuffer f(&guardado); f.open(QIODevice::WriteOnly); i.save(&f, "PNG"); } }
    }
    *n = guardado.size(); return guardado.constData();
}

// ---- dialogos de arquivo ----
API const char *mq_escolher(int dono, const char *titulo, const char *inicio, int pasta) {
    auto *j = jan(dono); LayerShellQt::Window *l = nullptr;
    if (temCamada() && j && j->especie == PAINEL && j->w->windowHandle()) { l = LayerShellQt::Window::get(j->w->windowHandle()); l->setLayer(LayerShellQt::Window::LayerBottom); } // senao a Central cobre o dialogo
    QStringList r; QString t = QString::fromUtf8(titulo), i = QString::fromUtf8(inicio);
    if (pasta) { auto d = QFileDialog::getExistingDirectory(nullptr, t, i); if (!d.isEmpty()) r << d; } else r = QFileDialog::getOpenFileNames(nullptr, t, i);
    if (l) l->setLayer(LayerShellQt::Window::LayerTop);
    static QByteArray s; s = r.join('\n').toUtf8(); return s.constData();
}

// ---- notificacoes ----
class Notif : public QObject {
    Q_OBJECT
public:
    QHash<QString, uint> ids; QHash<uint, QString> tags; QHash<QString, QByteArray> dados; uint calado = 0; QTimer solta; int popupsCalados = 0;
    QDBusInterface *d;
    Notif() {
        auto b = QDBusConnection::sessionBus(); const char *S = "org.freedesktop.Notifications", *P = "/org/freedesktop/Notifications";
        d = new QDBusInterface(S, P, S, b, this);
        b.connect(S, P, S, "NotificationClosed", this, SLOT(fechou(uint, uint)));
        b.connect(S, P, S, "ActionInvoked", this, SLOT(clicou(uint, QString)));
        b.connect(S, P, S, "NotificationReplied", this, SLOT(respondeu(uint, QString)));
        b.connect(S, P, S, "ActivationToken", this, SLOT(ficha(uint, QString)));
        solta.setSingleShot(true); solta.setInterval(1500);
        connect(&solta, &QTimer::timeout, this, [this] { if (calado) d->asyncCall("UnInhibit", calado); calado = 0; });
    }
    void calar() { // entra so no historico, sem balao (como SuppressPopup do Windows)
        if (!calado) { QDBusReply<uint> r = d->call("Inhibit", "io.github.finjackin1.Mirra", "Mirra", QVariantMap()); if (r.isValid()) calado = r.value(); }
        solta.start();
    }
    void mostrar(const QJsonObject &o) {
        QString tag = o["tag"].toString(); QVariantMap h; QStringList ac;
        for (auto a : o["acoes"].toArray()) { ac << a[0].toString() << a[1].toString(); }
        QString resp = o["resposta"].toString();
        if (!resp.isEmpty()) { ac << "inline-reply" << resp; h["x-kde-reply-placeholder-text"] = o["dica"].toString(); h["x-kde-reply-submit-button-text"] = resp; }
        h["desktop-entry"] = o["desktop"].toString(); if (o.contains("origem")) h["x-kde-origin-name"] = o["origem"].toString();
        h["urgency"] = QVariant::fromValue(uchar(o["chamada"].toBool() ? 2 : 1));
        if (o["silencio"].toBool()) h["suppress-sound"] = true;
        if (!o["imagem"].toString().isEmpty()) h["image-path"] = o["imagem"].toString();
        if (!o["foto"].toString().isEmpty()) h["x-kde-urls"] = QStringList{QUrl::fromLocalFile(o["foto"].toString()).toString()};
        if (o["chamada"].toBool()) { h["category"] = "call.incoming"; }
        if (o["passageira"].toBool()) h["transient"] = true;
        if (o["semPopup"].toBool()) calar();
        QDBusReply<uint> r = d->call("Notify", o["app"].toString(), ids.value(tag, 0), o["icone"].toString(), o["titulo"].toString(), o["corpo"].toString(), ac, h, o["tempo"].toInt(-1));
        if (!r.isValid()) { registro("notif: " + r.error().message()); return; }
        uint v = ids.value(tag); if (v && v != r.value()) tags.remove(v);
        ids[tag] = r.value(); tags[r.value()] = tag;
        aviso(0, EV_NOTIF, 1, r.value(), 0, 0, tag.toUtf8());
    }
    void remover(const QString &tag) { if (uint i = ids.take(tag)) { tags.remove(i); d->asyncCall("CloseNotification", i); } }
public slots:
    void fechou(uint id, uint motivo) { auto t = tags.value(id); if (t.isEmpty()) return; if (motivo != 1) { tags.remove(id); ids.remove(t); } aviso(0, EV_NOTIF, 2, motivo, 0, 0, t.toUtf8()); }
    void clicou(uint id, const QString &a) { auto t = tags.value(id); if (!t.isEmpty() && a != "inline-reply") aviso(0, EV_NOTIF, 3, 0, 0, 0, (t + "\n" + a).toUtf8()); }
    void respondeu(uint id, const QString &s) { auto t = tags.value(id); if (!t.isEmpty()) aviso(0, EV_NOTIF, 4, 0, 0, 0, (t + "\n" + s).toUtf8()); }
    void ficha(uint id, const QString &s) { if (tags.contains(id)) qputenv("XDG_ACTIVATION_TOKEN", s.toUtf8()); }
};
static Notif *nt() { static Notif *n = new Notif; return n; }
API void mq_notif(const char *json) { QJsonObject o = QJsonDocument::fromJson(json).object(); naInterface([o] { nt()->mostrar(o); }); }
API void mq_notif_tirar(const char *tag) { QString t = QString::fromUtf8(tag); naInterface([t] { nt()->remover(t); }); }
API void mq_notif_fechar_id(unsigned id) { naInterface([id] { nt()->d->asyncCall("CloseNotification", id); }); }
API void mq_abrir_url(const char *u) { QString s = QString::fromUtf8(u); naInterface([s] { QUrl x(s); QDesktopServices::openUrl(x.scheme().size() > 1 ? x : QUrl::fromLocalFile(s)); }); }
#include "sistema.moc"
