// Som pelo PipeWire: um fluxo por app do celular, captura do som do PC (menos o do Mirra) e microfone.
#include "nucleo.h"
#include <pipewire/pipewire.h>
#include <spa/param/audio/format-utils.h>
#include <spa/param/props.h>

static pw_thread_loop *laco; static pw_context *ctx; static pw_core *core; static std::once_flag uma;
static bool ligar() {
    std::call_once(uma, [] {
        pw_init(nullptr, nullptr); laco = pw_thread_loop_new("mirra-som", nullptr); ctx = pw_context_new(pw_thread_loop_get_loop(laco), nullptr, 0);
        if (pw_thread_loop_start(laco) < 0) return; pw_thread_loop_lock(laco); core = pw_context_connect(ctx, nullptr, 0); pw_thread_loop_unlock(laco);
    });
    return core;
}
struct Trava { Trava() { pw_thread_loop_lock(laco); } ~Trava() { pw_thread_loop_unlock(laco); } };
using EncheFn = void (*)(int id, short *b, int quadros); using ChegaFn = void (*)(int id, const short *b, int quadros);
struct Fluxo { int id; pw_stream *s = nullptr; spa_hook h{}; EncheFn enche = nullptr; ChegaFn chega = nullptr; };
static QHash<int, Fluxo *> fluxos; static std::atomic<int> pid_{1};

static void processa(void *u) {
    auto *f = (Fluxo *)u; auto *b = pw_stream_dequeue_buffer(f->s); if (!b) return; auto &d = b->buffer->datas[0];
    if (d.data) {
        if (f->enche) { int q = d.maxsize / 4; if (b->requested) q = qMin<int>(q, b->requested); f->enche(f->id, (short *)d.data, q); d.chunk->offset = 0; d.chunk->stride = 4; d.chunk->size = q * 4; }
        else if (d.chunk->size) f->chega(f->id, (const short *)((char *)d.data + d.chunk->offset), d.chunk->size / 4);
    }
    pw_stream_queue_buffer(f->s, b);
}
static const pw_stream_events EV = [] { pw_stream_events e{}; e.version = PW_VERSION_STREAM_EVENTS; e.process = processa; return e; }();
static const spa_pod *formato(spa_pod_builder *b) { spa_audio_info_raw i{}; i.format = SPA_AUDIO_FORMAT_S16_LE; i.rate = 48000; i.channels = 2; i.position[0] = SPA_AUDIO_CHANNEL_FL; i.position[1] = SPA_AUDIO_CHANNEL_FR; return spa_format_audio_raw_build(b, SPA_PARAM_EnumFormat, &i); }
static Fluxo *criar(pw_properties *p, pw_direction dir, int flags, EncheFn e, ChegaFn c) {
    auto *f = new Fluxo; f->id = pid_++; f->enche = e; f->chega = c; f->s = pw_stream_new(core, "mirra", p); pw_stream_add_listener(f->s, &f->h, &EV, f);
    uint8_t m[1024]; spa_pod_builder b; spa_pod_builder_init(&b, m, sizeof m); const spa_pod *q[1] = {formato(&b)};
    if (pw_stream_connect(f->s, dir, PW_ID_ANY, pw_stream_flags(PW_STREAM_FLAG_MAP_BUFFERS | flags), q, 1) < 0) { pw_stream_destroy(f->s); delete f; return nullptr; }
    fluxos[f->id] = f; return f;
}
API int mq_som_tocar(const char *nome, const char *icone, const char *appId, EncheFn e) { // id do fluxo, 0 = sem som
    if (!ligar()) return 0; Trava t;
    auto *p = pw_properties_new(PW_KEY_MEDIA_TYPE, "Audio", PW_KEY_MEDIA_CATEGORY, "Playback", PW_KEY_MEDIA_ROLE, "Music", PW_KEY_APP_NAME, nome, PW_KEY_NODE_NAME, appId, PW_KEY_NODE_DESCRIPTION, nome, PW_KEY_MEDIA_NAME, nome,
        PW_KEY_APP_ICON_NAME, icone, PW_KEY_APP_ID, appId, PW_KEY_NODE_LATENCY, "480/48000", nullptr);
    auto *f = criar(p, PW_DIRECTION_OUTPUT, PW_STREAM_FLAG_AUTOCONNECT, e, nullptr); return f ? f->id : 0;
}
API int mq_som_microfone(ChegaFn c) {
    if (!ligar()) return 0; Trava t;
    auto *p = pw_properties_new(PW_KEY_MEDIA_TYPE, "Audio", PW_KEY_MEDIA_CATEGORY, "Capture", PW_KEY_MEDIA_ROLE, "Camera", PW_KEY_APP_NAME, "Mirra", PW_KEY_NODE_NAME, "mirra-microfone", PW_KEY_NODE_LATENCY, "960/48000", nullptr);
    auto *f = criar(p, PW_DIRECTION_INPUT, PW_STREAM_FLAG_AUTOCONNECT, nullptr, c); return f ? f->id : 0;
}
API void mq_som_parar(int id) { if (!core) return; Trava t; if (auto *f = fluxos.take(id)) { spa_hook_remove(&f->h); pw_stream_destroy(f->s); delete f; } }

// ---- som do PC: liga cada app que toca na nossa entrada, menos o proprio Mirra ----
struct No { bool saida = false, nossa = false; uint32_t cliente = 0; QMap<QString, uint32_t> portas; };
struct Captura {
    Fluxo *f = nullptr; pw_registry *r = nullptr; spa_hook h{}; QHash<uint32_t, No> nos; QHash<uint32_t, int> pidCliente; QHash<uint32_t, uint32_t> portaDoNo; QHash<quint64, pw_proxy *> ligas; uint32_t nosso = 0; QMap<QString, uint32_t> entradas; int soPid = 0;
};
static Captura *cap;
static void ligaTudo() {
    if (!cap->entradas.contains("FL") || !cap->entradas.contains("FR")) return;
    for (auto i = cap->nos.begin(); i != cap->nos.end(); ++i) {
        if (!i->saida || i->nossa) continue; int pid = cap->pidCliente.value(i->cliente, -1);
        if (cap->soPid ? pid != cap->soPid : pid == QCoreApplication::applicationPid()) continue;
        for (auto p = i->portas.begin(); p != i->portas.end(); ++p) {
            QStringList para; if (p.key() == "FL" || p.key() == "FR") para << p.key(); else if (p.key() == "MONO" || i->portas.size() == 1) para << "FL" << "FR"; else if (p.key().contains('L')) para << "FL"; else if (p.key().contains('R')) para << "FR"; else para << "FL" << "FR";
            for (auto &c : para) {
                uint32_t e = cap->entradas[c]; quint64 k = quint64(p.value()) << 32 | e; if (cap->ligas.contains(k)) continue;
                auto *pr = pw_properties_new(nullptr, nullptr); pw_properties_setf(pr, PW_KEY_LINK_OUTPUT_NODE, "%u", i.key()); pw_properties_setf(pr, PW_KEY_LINK_OUTPUT_PORT, "%u", p.value()); pw_properties_setf(pr, PW_KEY_LINK_INPUT_NODE, "%u", cap->nosso); pw_properties_setf(pr, PW_KEY_LINK_INPUT_PORT, "%u", e); pw_properties_set(pr, PW_KEY_OBJECT_LINGER, "false");
                cap->ligas[k] = (pw_proxy *)pw_core_create_object(core, "link-factory", PW_TYPE_INTERFACE_Link, PW_VERSION_LINK, &pr->dict, 0); pw_properties_free(pr);
            }
        }
    }
}
static uint32_t meuNo() { uint32_t n = pw_stream_get_node_id(cap->f->s); return n == PW_ID_ANY ? 0 : n; } // ainda sem numero = 0
static void global(void *, uint32_t id, uint32_t, const char *tipo, uint32_t, const spa_dict *p) {
    if (!cap || !p) return; auto v = [&](const char *k) { return QString::fromUtf8(spa_dict_lookup(p, k)); };
    if (!strcmp(tipo, PW_TYPE_INTERFACE_Client)) { bool ok; int q = v(PW_KEY_SEC_PID).toInt(&ok); int a = v(PW_KEY_APP_PROCESS_ID).toInt(); cap->pidCliente[id] = a ? a : ok ? q : -1; }
    else if (!strcmp(tipo, PW_TYPE_INTERFACE_Node)) { No n; n.saida = v(PW_KEY_MEDIA_CLASS) == "Stream/Output/Audio" && v("node.link-group").isEmpty(); n.cliente = v(PW_KEY_CLIENT_ID).toUInt(); n.nossa = v(PW_KEY_NODE_NAME).startsWith("mirra"); cap->nos[id] = n; }
    else if (!strcmp(tipo, PW_TYPE_INTERFACE_Port)) {
        uint32_t no = v(PW_KEY_NODE_ID).toUInt(); QString canal = v(PW_KEY_AUDIO_CHANNEL); bool sai = v(PW_KEY_PORT_DIRECTION) == "out"; if (canal.isEmpty()) canal = v(PW_KEY_PORT_NAME).section('_', -1); if (v("port.monitor") == "true") return;
        cap->portaDoNo[id] = no; if (sai) { if (cap->nos.contains(no)) cap->nos[no].portas[canal] = id; } else if (no == cap->nosso) cap->entradas[canal] = id;
    } else return;
    if (cap->nosso == 0) cap->nosso = meuNo(); ligaTudo();
}
static void sumiu(void *, uint32_t id) {
    if (!cap) return; cap->nos.remove(id); cap->pidCliente.remove(id);
    if (cap->portaDoNo.contains(id)) { uint32_t no = cap->portaDoNo.take(id); if (cap->nos.contains(no)) { auto &m = cap->nos[no].portas; for (auto k : m.keys()) if (m[k] == id) m.remove(k); }
        for (auto k : cap->ligas.keys()) if (uint32_t(k >> 32) == id || uint32_t(k) == id) { if (auto *l = cap->ligas.take(k)) pw_proxy_destroy(l); } }
}
static const pw_registry_events REV = [] { pw_registry_events e{}; e.version = PW_VERSION_REGISTRY_EVENTS; e.global = global; e.global_remove = sumiu; return e; }();
static void soltaCaptura() { if (!cap) return; for (auto *l : cap->ligas) if (l) pw_proxy_destroy(l); spa_hook_remove(&cap->h); pw_proxy_destroy((pw_proxy *)cap->r); fluxos.remove(cap->f->id); spa_hook_remove(&cap->f->h); pw_stream_destroy(cap->f->s); delete cap->f; delete cap; cap = nullptr; }
static void estado(void *, pw_stream_state, pw_stream_state novo, const char *) { // o numero do no so existe depois de ligado: rele o registro
    if (cap && cap->nosso == 0 && novo >= PW_STREAM_STATE_PAUSED) { cap->nosso = meuNo(); if (cap->r) { spa_hook_remove(&cap->h); pw_proxy_destroy((pw_proxy *)cap->r); } cap->r = pw_core_get_registry(core, PW_VERSION_REGISTRY, 0); cap->h = {}; pw_registry_add_listener(cap->r, &cap->h, &REV, nullptr); }
}
static const pw_stream_events EVC = [] { pw_stream_events e{}; e.version = PW_VERSION_STREAM_EVENTS; e.process = processa; e.state_changed = estado; return e; }();
API int mq_som_pc(ChegaFn c, int soPid) {
    if (!ligar()) return 0; Trava t; soltaCaptura(); cap = new Captura; cap->soPid = soPid; auto *f = cap->f = new Fluxo; f->id = pid_++; f->chega = c;
    auto *p = pw_properties_new(PW_KEY_MEDIA_TYPE, "Audio", PW_KEY_MEDIA_CATEGORY, "Capture", PW_KEY_MEDIA_ROLE, "Music", PW_KEY_APP_NAME, "Mirra", PW_KEY_NODE_NAME, "mirra-som-do-pc", PW_KEY_NODE_LATENCY, "480/48000", PW_KEY_NODE_AUTOCONNECT, "false", PW_KEY_NODE_ALWAYS_PROCESS, "true", PW_KEY_MEDIA_CLASS, "Stream/Input/Audio/Mirra", nullptr);
    f->s = pw_stream_new(core, "mirra-pc", p); pw_stream_add_listener(f->s, &f->h, &EVC, f); fluxos[f->id] = f;
    cap->r = pw_core_get_registry(core, PW_VERSION_REGISTRY, 0); pw_registry_add_listener(cap->r, &cap->h, &REV, nullptr);
    uint8_t m[1024]; spa_pod_builder b; spa_pod_builder_init(&b, m, sizeof m); const spa_pod *q[1] = {formato(&b)};
    if (pw_stream_connect(f->s, PW_DIRECTION_INPUT, PW_ID_ANY, PW_STREAM_FLAG_MAP_BUFFERS, q, 1) < 0) { soltaCaptura(); return 0; }
    return f->id;
}
API void mq_som_pc_parar() { if (!core) return; Trava t; soltaCaptura(); }
