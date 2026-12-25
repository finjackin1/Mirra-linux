#pragma once
#include <QtCore>
#include <QtGui>
#include <QtWidgets>
#define API extern "C" __attribute__((visibility("default")))

// Avisos para o C#: janela (0 = nenhuma), tipo, quatro numeros e um texto UTF-8.
enum Aviso {
    EV_TAREFA = 1,      // rodar as tarefas postas na fila da interface
    EV_RATO_DESCE = 10, EV_RATO_SOBE, EV_RATO_MOVE, EV_RATO_RODA, EV_RATO_ENTRA, EV_RATO_SAI,
    EV_TECLA_DESCE = 20, EV_TECLA_SOBE, EV_TEXTO,
    EV_TAMANHO = 30, EV_POSICAO, EV_FOCO, EV_FECHAR, EV_ESCALA, EV_FIM_REDIM, EV_ESTADO, EV_EXPOSTA,
    EV_WEB_MSG = 40, EV_WEB_PRONTA, EV_WEB_JS, EV_WEB_ARQUIVOS, EV_WEB_ERRO,
    EV_BANDEJA = 50, EV_ATALHO, EV_CLIP, EV_TEMA, EV_TELAS, EV_CURSOR,
    EV_NOTIF = 60, EV_MPRIS_CMD, EV_MPRIS_PC,
};
using AvisoFn = void (*)(int janela, int tipo, double a, double b, double c, double d, const char *s);
extern AvisoFn avisar;
inline void aviso(int j, int t, double a = 0, double b = 0, double c = 0, double d = 0, const QByteArray &s = {}) { if (avisar) avisar(j, t, a, b, c, d, s.constData()); }
extern QHash<QString, QRectF> areasUteis; // monitor -> area sem as barras (vem do KWin)
extern QHash<QString, QRectF> areasSonda; // o mesmo, estimado pela sonda onde nao ha KWin (janelas.cpp)
bool ehX11();
bool temCamada(); // Wayland com zwlr_layer_shell_v1 (KDE, COSMIC, Sway...; o GNOME nao tem)
void sondarCursor(int id);
void registro(const QString &s);
// Roda na thread da interface (na hora se ja estiver nela)
template <class F> void naInterface(F f) {
    if (QThread::currentThread() == qApp->thread()) f();
    else QMetaObject::invokeMethod(qApp, f, Qt::QueuedConnection);
}
extern QString pastaUi, pastaWeb;

// Ponte com o KWin (posicao, foco e "sempre por cima", que o Wayland nao deixa o programa fazer sozinho)
void kwinIniciar();
void kwinEncerrar();
void kwinMandar(const QJsonObject &o);
bool kwinVivo();
