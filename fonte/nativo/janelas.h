#pragma once
#include "nucleo.h"
#include <QWebEngineView>
#include <QWebEnginePage>

struct Janela;
class VideoJanela : public QWindow {
public:
    explicit VideoJanela(Janela *j);
    Janela *j;
protected:
    bool event(QEvent *e) override;
};
class WebPagina : public QWebEnginePage {
public:
    WebPagina(QWebEngineProfile *p, Janela *j, QObject *pai) : QWebEnginePage(p, pai), j(j) {}
    Janela *j;
protected:
    void javaScriptConsoleMessage(JavaScriptConsoleMessageLevel n, const QString &m, int linha, const QString &fonte) override;
    bool acceptNavigationRequest(const QUrl &u, NavigationType, bool) override;
};
class Moldura : public QWidget { // janela que hospeda uma pagina
public:
    explicit Moldura(Janela *j);
    Janela *j;
    QColor fundo = QColor(0x20, 0x20, 0x20);
    void arrumar();
protected:
    bool event(QEvent *e) override;
    void resizeEvent(QResizeEvent *) override { arrumar(); }
    void paintEvent(QPaintEvent *) override;
    void closeEvent(QCloseEvent *e) override;
};
enum Especie { NORMAL = 0, PAINEL = 1, VIDEO = 2, FILHA = 3 };
struct Janela {
    int id = 0; Especie especie = NORMAL;
    QString appId, titulo; QIcon icone;
    VideoJanela *v = nullptr; Moldura *w = nullptr;
    QWebEngineView *web = nullptr; WebPagina *pagina = nullptr;
    QColor webFundo = QColor(0x20, 0x20, 0x20);
    int dono = 0;
    QRectF alvo;            // posicao pedida (coordenadas do Wayland)
    double desce = 0;       // painel: quanto o conteudo esta descido (animacao de abrir/fechar)
    bool vidro = false; double canto = 0;
    bool semAtivar = false, visivel = false, porCima = false, cheia = false;
    QWindow *qw() const { return v ? v : (w ? w->windowHandle() : nullptr); }
};
Janela *jan(int id);
