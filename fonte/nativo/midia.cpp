// Players: os do celular viram players do Linux (MPRIS) e os do Linux sao lidos para o celular.
#include "nucleo.h"
#include <QtDBus>

static const char *RAIZ = "org.mpris.MediaPlayer2", *TOCA = "org.mpris.MediaPlayer2.Player", *PROPS = "org.freedesktop.DBus.Properties", *CAM = "/org/mpris/MediaPlayer2";

class PlayerCel : public QDBusVirtualObject {
public:
    QString id, serv; QDBusConnection con; QJsonObject o; qint64 quando = 0;
    PlayerCel(const QString &id, int n) : id(id), con(QDBusConnection::connectToBus(QDBusConnection::SessionBus, "mirra-mpris-" + QString::number(n))) {
        serv = QString("%1.mirra.p%2_%3").arg(RAIZ).arg(QCoreApplication::applicationPid()).arg(n);
        con.registerVirtualObject(CAM, this); con.registerService(serv);
    }
    ~PlayerCel() { con.unregisterService(serv); con.unregisterObject(CAM); }
    qlonglong pos() const { double p = o["pos"].toDouble(); if (o["st"].toInt() == 2) p += (QDateTime::currentMSecsSinceEpoch() - quando) * o["vel"].toDouble(1); double d = o["dur"].toDouble(); if (d > 0) p = qMin(p, d); return qlonglong(p * 1000); }
    QVariantMap meta() const {
        QVariantMap m; m["mpris:trackid"] = QVariant::fromValue(QDBusObjectPath("/io/github/finjackin1/Mirra/faixa"));
        if (o["dur"].toDouble() > 0) m["mpris:length"] = qlonglong(o["dur"].toDouble() * 1000);
        m["xesam:title"] = o["ti"].toString(); if (!o["ar"].toString().isEmpty()) m["xesam:artist"] = QStringList{o["ar"].toString()};
        if (!o["al"].toString().isEmpty()) m["xesam:album"] = o["al"].toString(); if (!o["arte"].toString().isEmpty()) m["mpris:artUrl"] = QUrl::fromLocalFile(o["arte"].toString()).toString();
        return m;
    }
    QVariantMap raiz() const { return {{"CanQuit", o["fechar"].toBool()}, {"CanRaise", true}, {"HasTrackList", false}, {"Identity", o["app"].toString()}, {"DesktopEntry", o["desktop"].toString()}, {"SupportedUriSchemes", QStringList()}, {"SupportedMimeTypes", QStringList()}}; }
    QVariantMap toca() const {
        return {{"PlaybackStatus", o["st"].toInt() == 2 ? "Playing" : "Paused"}, {"Rate", o["vel"].toDouble(1)}, {"Metadata", meta()}, {"Volume", 1.0}, {"Position", pos()}, {"MinimumRate", 1.0}, {"MaximumRate", 1.0},
                {"CanGoNext", o["prox"].toBool()}, {"CanGoPrevious", o["ant"].toBool()}, {"CanPlay", true}, {"CanPause", true}, {"CanSeek", o["seek"].toBool()}, {"CanControl", true}};
    }
    void por(const QJsonObject &n) {
        auto a = toca(); auto r0 = raiz(); qlonglong esperado = pos(); bool novo = quando == 0; o = n; quando = QDateTime::currentMSecsSinceEpoch();
        auto d = toca(); QVariantMap m; for (auto i = d.begin(); i != d.end(); ++i) if (i.key() != "Position" && (novo || a[i.key()] != i.value())) m[i.key()] = i.value();
        auto s = QDBusMessage::createSignal(CAM, PROPS, "PropertiesChanged"); s << TOCA << m << QStringList(); if (!m.isEmpty()) con.send(s);
        if (r0 != raiz()) { auto q = QDBusMessage::createSignal(CAM, PROPS, "PropertiesChanged"); q << RAIZ << raiz() << QStringList(); con.send(q); }
        if (qAbs(pos() - esperado) > 1500000) { auto k = QDBusMessage::createSignal(CAM, TOCA, "Seeked"); k << pos(); con.send(k); }
    }
    void cmd(const QString &c) { aviso(0, EV_MPRIS_CMD, 0, 0, 0, 0, (id + "\n" + c).toUtf8()); }
    QString introspect(const QString &) const override {
        return R"(<interface name="org.mpris.MediaPlayer2"><method name="Raise"/><method name="Quit"/><property name="CanQuit" type="b" access="read"/><property name="CanRaise" type="b" access="read"/><property name="HasTrackList" type="b" access="read"/><property name="Identity" type="s" access="read"/><property name="DesktopEntry" type="s" access="read"/><property name="SupportedUriSchemes" type="as" access="read"/><property name="SupportedMimeTypes" type="as" access="read"/></interface>
<interface name="org.mpris.MediaPlayer2.Player"><method name="Next"/><method name="Previous"/><method name="Pause"/><method name="PlayPause"/><method name="Stop"/><method name="Play"/><method name="Seek"><arg direction="in" type="x"/></method><method name="SetPosition"><arg direction="in" type="o"/><arg direction="in" type="x"/></method><signal name="Seeked"><arg type="x"/></signal>
<property name="PlaybackStatus" type="s" access="read"/><property name="Rate" type="d" access="readwrite"/><property name="Metadata" type="a{sv}" access="read"/><property name="Volume" type="d" access="readwrite"/><property name="Position" type="x" access="read"/><property name="MinimumRate" type="d" access="read"/><property name="MaximumRate" type="d" access="read"/><property name="CanGoNext" type="b" access="read"/><property name="CanGoPrevious" type="b" access="read"/><property name="CanPlay" type="b" access="read"/><property name="CanPause" type="b" access="read"/><property name="CanSeek" type="b" access="read"/><property name="CanControl" type="b" access="read"/></interface>)";
    }
    bool handleMessage(const QDBusMessage &m, const QDBusConnection &c) override {
        auto a = m.arguments(); QString i = m.interface(), n = m.member();
        if (i == PROPS) {
            if (n == "GetAll" && a.size() == 1) { c.send(m.createReply(QVariant(a[0].toString() == RAIZ ? raiz() : toca()))); return true; }
            if (n == "Get" && a.size() == 2) { auto t = a[0].toString() == RAIZ ? raiz() : toca(); if (!t.contains(a[1].toString())) return false; c.send(m.createReply(QVariant::fromValue(QDBusVariant(t[a[1].toString()])))); return true; }
            if (n == "Set") { c.send(m.createReply()); return true; }
            return false;
        }
        if (i == RAIZ || i == TOCA || i.isEmpty()) {
            if (n == "Raise") cmd("abrir"); else if (n == "Quit") cmd("fechar"); else if (n == "Next") cmd("prox"); else if (n == "Previous") cmd("ant"); else if (n == "Play") cmd("play"); else if (n == "Pause" || n == "Stop") cmd("pause");
            else if (n == "PlayPause") cmd(o["st"].toInt() == 2 ? "pause" : "play");
            else if (n == "Seek" && a.size() == 1) cmd("seek " + QString::number(qMax(0LL, (pos() + a[0].toLongLong()) / 1000)));
            else if (n == "SetPosition" && a.size() == 2) cmd("seek " + QString::number(qMax(0LL, a[1].toLongLong() / 1000)));
            else return false;
            c.send(m.createReply()); return true;
        }
        return false;
    }
};
static QHash<QString, PlayerCel *> doCel; static int seq = 1;
API void mq_mpris_por(const char *json) { auto o = QJsonDocument::fromJson(json).object(); naInterface([o] { auto id = o["id"].toString(); auto *&p = doCel[id]; if (!p) p = new PlayerCel(id, seq++); p->por(o); }); }
API void mq_mpris_tirar(const char *id) { QString i = QString::fromUtf8(id); naInterface([i] { delete doCel.take(i); }); }

// ---- players do PC ----
class Leitor : public QObject {
    Q_OBJECT
public:
    struct P { QString dono; QVariantMap raiz, toca; uint pid = 0; qint64 quando = 0; };
    QMap<QString, P> l; QTimer junta, ritmo;
    void iniciar() {
        auto b = QDBusConnection::sessionBus();
        b.connect("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameOwnerChanged", this, SLOT(dono(QString, QString, QString)));
        b.connect("", CAM, PROPS, "PropertiesChanged", this, SLOT(mudou(QDBusMessage)));
        b.connect("", CAM, TOCA, "Seeked", this, SLOT(mudou(QDBusMessage)));
        junta.setSingleShot(true); junta.setInterval(60); connect(&junta, &QTimer::timeout, this, &Leitor::contar);
        ritmo.setInterval(5000); connect(&ritmo, &QTimer::timeout, this, [this] { for (auto &n : l.keys()) if (l[n].toca["PlaybackStatus"].toString() == "Playing") ler(n); }); ritmo.start();
        for (auto &n : b.interface()->registeredServiceNames().value()) if (serve(n)) novo(n);
    }
    static bool serve(const QString &n) { return n.startsWith("org.mpris.MediaPlayer2.") && !n.startsWith("org.mpris.MediaPlayer2.mirra.") && !n.startsWith("org.mpris.MediaPlayer2.playerctld"); }
    void novo(const QString &n) { auto r = QDBusConnection::sessionBus().interface()->serviceOwner(n); P p; p.dono = r.value(); p.pid = QDBusConnection::sessionBus().interface()->servicePid(n).value(); l[n] = p; ler(n); }
    static QVariantMap mapa(const QVariant &v) { if (v.canConvert<QDBusArgument>()) return qdbus_cast<QVariantMap>(v.value<QDBusArgument>()); return v.toMap(); }
    void ler(const QString &n) {
        for (auto *i : {RAIZ, TOCA}) {
            auto m = QDBusMessage::createMethodCall(n, CAM, PROPS, "GetAll"); m << i; bool r = i == RAIZ;
            auto *w = new QDBusPendingCallWatcher(QDBusConnection::sessionBus().asyncCall(m, 3000), this);
            connect(w, &QDBusPendingCallWatcher::finished, this, [=, this](QDBusPendingCallWatcher *w) { QDBusPendingReply<QVariantMap> q = *w; w->deleteLater(); if (q.isError() || !l.contains(n)) return; auto &p = l[n]; if (r) p.raiz = q.value(); else { p.toca = q.value(); p.quando = QDateTime::currentMSecsSinceEpoch(); } junta.start(); });
        }
    }
    void contar() {
        QJsonArray a;
        for (auto i = l.begin(); i != l.end(); ++i) {
            auto &p = i.value(); if (p.toca.isEmpty()) continue; auto &t = p.toca; auto m = mapa(t["Metadata"]); QString ar = m["xesam:artist"].toStringList().join(", ");
            QJsonObject o{{"nome", i.key()}, {"pid", int(p.pid)}, {"app", p.raiz["Identity"].toString()}, {"desktop", p.raiz["DesktopEntry"].toString()}, {"ti", m["xesam:title"].toString()}, {"ar", ar}, {"al", m["xesam:album"].toString()},
                {"arte", m["mpris:artUrl"].toString()}, {"dur", m["mpris:length"].toDouble() / 1000}, {"pos", t["Position"].toDouble() / 1000}, {"quando", double(p.quando)}, {"vel", t.value("Rate", 1.0).toDouble()}, {"st", t["PlaybackStatus"].toString()},
                {"prev", t["CanGoPrevious"].toBool()}, {"next", t["CanGoNext"].toBool()}, {"seek", t["CanSeek"].toBool()}, {"faixa", m["mpris:trackid"].canConvert<QDBusObjectPath>() ? m["mpris:trackid"].value<QDBusObjectPath>().path() : m["mpris:trackid"].toString()}};
            if (t.contains("Shuffle")) o["aleat"] = t["Shuffle"].toBool();
            a.append(o);
        }
        aviso(0, EV_MPRIS_PC, 0, 0, 0, 0, QJsonDocument(a).toJson(QJsonDocument::Compact));
    }
public slots:
    void dono(const QString &n, const QString &, const QString &d) { if (!serve(n)) return; if (d.isEmpty()) { l.remove(n); junta.start(); } else novo(n); }
    void mudou(const QDBusMessage &m) { for (auto i = l.begin(); i != l.end(); ++i) if (i->dono == m.service()) { ler(i.key()); return; } }
};
static Leitor *leitor = nullptr;
API void mq_players_iniciar() { naInterface([] { if (!leitor) { leitor = new Leitor; leitor->iniciar(); } else leitor->contar(); }); }
API void mq_players_cmd(const char *nome, const char *cmd, double arg, const char *faixa) {
    QString n = QString::fromUtf8(nome), c = QString::fromUtf8(cmd), f = QString::fromUtf8(faixa);
    naInterface([=] {
        if (c == "Shuffle") { auto m = QDBusMessage::createMethodCall(n, CAM, PROPS, "Set"); m << TOCA << "Shuffle" << QVariant::fromValue(QDBusVariant(arg != 0)); QDBusConnection::sessionBus().asyncCall(m); return; }
        auto m = QDBusMessage::createMethodCall(n, CAM, TOCA, c);
        if (c == "Seek") m << qlonglong(arg * 1000);
        if (c == "SetPosition") m << QVariant::fromValue(QDBusObjectPath(f)) << qlonglong(arg * 1000);
        QDBusConnection::sessionBus().asyncCall(m);
    });
}
#include "midia.moc"
