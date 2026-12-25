// Video H.264 -> placa (VAAPI, ou processador se nao der) -> OpenGL. O desenho por cima (Skia) e feito no C#.
#include "janelas.h"
#include "limpeza.h"
#include "rosto.h"
#include <chrono>
#include <QOpenGLContext>
#include <QOpenGLExtraFunctions>
extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/hwcontext.h>
#include <libavutil/imgutils.h>
#include <libavutil/pixdesc.h>
#include <libavutil/hwcontext_drm.h>
#include <libavutil/hwcontext_vaapi.h>
#include <libswscale/swscale.h>
}
#include <EGL/egl.h>
#include <EGL/eglext.h>
#include <va/va.h>
struct Dec {
    AVCodecContext *c = nullptr; AVBufferRef *hw = nullptr; AVPacket *pk = av_packet_alloc(); AVFrame *f = av_frame_alloc(), *nv = av_frame_alloc(); SwsContext *sw = nullptr;
    qint64 ger = 0; bool placa = false; int erros = 0; QByteArray buf; Limpeza *lim = nullptr; int limN = 0; bool leve = false, pressa = false; double limMs = 0; Rosto rosto; bool noRosto = false, temRo = false; float est = 0, ro[4] = {};
    AVFrame *gp = av_frame_alloc(); bool direto = true; // gp = quadro que ficou na placa (sem passar pela memoria); direto = false: a placa nao deixou, volta a copiar
};
static AVPixelFormat escolhe(AVCodecContext *c, const AVPixelFormat *l) { for (auto *p = l; *p != AV_PIX_FMT_NONE; p++) if (*p == AV_PIX_FMT_VAAPI && c->hw_device_ctx) return *p; for (auto *p = l; *p != AV_PIX_FMT_NONE; p++) if (*p != AV_PIX_FMT_VAAPI && !(av_pix_fmt_desc_get(*p)->flags & AV_PIX_FMT_FLAG_HWACCEL)) return *p; return l[0]; }
static bool abrir(Dec *d, bool placa) {
    if (d->c) avcodec_free_context(&d->c);
    auto *k = avcodec_find_decoder(AV_CODEC_ID_H264); if (!k) return false;
    d->c = avcodec_alloc_context3(k); d->c->flags |= AV_CODEC_FLAG_LOW_DELAY; d->c->flags2 |= AV_CODEC_FLAG2_FAST; d->c->get_format = escolhe; d->c->max_b_frames = 0; d->c->has_b_frames = 0;
    d->c->thread_type = FF_THREAD_SLICE; d->c->thread_count = placa ? 1 : qMin(4, QThread::idealThreadCount());
    if (placa && !d->hw && av_hwdevice_ctx_create(&d->hw, AV_HWDEVICE_TYPE_VAAPI, nullptr, nullptr, 0) < 0) d->hw = nullptr;
    d->placa = placa && d->hw; if (d->placa) { d->c->hw_device_ctx = av_buffer_ref(d->hw); d->c->extra_hw_frames = 7; }
    return avcodec_open2(d->c, k, nullptr) >= 0;
}
API void *mq_dec_novo(int placa) { av_log_set_level(AV_LOG_FATAL); auto *d = new Dec; if (!abrir(d, placa)) { delete d; return nullptr; } return d; }
API int mq_dec_placa(Dec *d) { return d->placa; }
// camera: tira o granulado de cada quadro antes de mostrar/mandar para a camera virtual
API void mq_dec_limpar(Dec *d, int liga) { if (liga && !d->lim) { d->lim = limpeza_nova(); d->limN = 0; d->limMs = 0; d->leve = false; } else if (!liga && d->lim) { limpeza_fim(d->lim); d->lim = nullptr; d->noRosto = false; } }
// camera: efeito Realce (forca 0..100, 0 = desligado). 0 = a limpeza nao esta ligada (placa lenta), entao nao ha efeito
API int mq_dec_estudio(Dec *d, int forca) { if (!d->lim) return 0; d->est = forca / 100.f; limpeza_estudio(d->lim, d->est); return 1; }
API void mq_dec_rosto(Dec *d, int tem, float x, float y, float w, float h) { if (!d->lim) return; float r[4] = {x, y, w, h}; d->temRo = tem; if (tem) std::copy(r, r + 4, d->ro); limpeza_rosto(d->lim, tem ? r : nullptr); }
API void mq_dec_pressa(Dec *d, int sim) { d->pressa = sim; } // quadro atrasado, que nem vai aparecer: so decodifica, para alcancar
static void limpar(Dec *d) {
    if (av_frame_make_writable(d->nv) < 0) return; auto t = std::chrono::steady_clock::now();
    if (!limpeza_quadro(d->lim, d->nv->data[0], d->nv->linesize[0], d->nv->data[1], d->nv->linesize[1], d->nv->width, d->nv->height)) { registro("limpeza da imagem: a placa nao serve, desligada"); mq_dec_limpar(d, 0); return; }
    const double gasto = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t).count(); d->limN++; if (d->limN > 10) d->limMs += (gasto - d->limMs) * .05;
    // Realce no rosto; com ele a limpeza soma menos quadros: tira o mesmo granulado e pesa menos na placa
    const bool usa = rosto_quadro(&d->rosto, d->nv->data[0], d->nv->linesize[0], d->nv->width, d->nv->height, d->est > 0 && d->temRo ? d->ro : nullptr, d->est);
    if (usa != d->noRosto) { d->noRosto = usa; limpeza_quadros(d->lim, d->leve ? 3 : usa ? 4 : 7); }
    if (d->limN == 90) { float r, g; limpeza_medida(d->lim, &r, &g); registro(QString("limpeza da imagem: %1 ms por quadro, granulado %2, tamanho %3").arg(d->limMs, 0, 'f', 1).arg(r, 0, 'f', 1).arg(g, 0, 'f', 1)); }
    if (!d->leve && d->limN > 40 && d->limMs > 19) { d->leve = true; d->limN = 11; d->limMs = 12; limpeza_quadros(d->lim, 3); registro("limpeza da imagem: placa ocupada, somando menos quadros"); }
    if (d->limN > 60 && d->limMs > 24) { registro(QString("limpeza da imagem: placa lenta (%1 ms), desligada").arg(d->limMs, 0, 'f', 1)); mq_dec_limpar(d, 0); }
}
API void mq_dec_fim(Dec *d) { if (d->lim) limpeza_fim(d->lim); avcodec_free_context(&d->c); av_buffer_unref(&d->hw); av_packet_free(&d->pk); av_frame_free(&d->f); av_frame_free(&d->nv); av_frame_free(&d->gp); sws_freeContext(d->sw); delete d; }
static bool copiar(Dec *d, AVFrame *o) { // quadro da placa/processador -> NV12 na memoria (d->nv)
    AVFrame *t = nullptr;
    if (o->format == AV_PIX_FMT_VAAPI) { t = av_frame_alloc(); if (av_hwframe_transfer_data(t, o, 0) < 0) { av_frame_free(&t); return false; } av_frame_copy_props(t, o); t->width = o->width; t->height = o->height; o = t; }
    if (o->format != AV_PIX_FMT_NV12) {
        auto *n = av_frame_alloc(); n->format = AV_PIX_FMT_NV12; n->width = o->width; n->height = o->height; av_frame_copy_props(n, o);
        if (av_frame_get_buffer(n, 0) < 0) { av_frame_free(&n); av_frame_free(&t); return false; }
        d->sw = sws_getCachedContext(d->sw, o->width, o->height, AVPixelFormat(o->format), n->width, n->height, AV_PIX_FMT_NV12, SWS_POINT, nullptr, nullptr, nullptr);
        sws_scale(d->sw, o->data, o->linesize, 0, o->height, n->data, n->linesize); av_frame_free(&t); t = n; o = n;
    }
    av_frame_unref(d->nv); if (t) { av_frame_move_ref(d->nv, t); av_frame_free(&t); } else av_frame_ref(d->nv, o);
    return true;
}
static bool guardar(Dec *d) {
    av_frame_unref(d->gp);
    if (d->f->format == AV_PIX_FMT_VAAPI && d->direto && !d->lim) { if (av_frame_ref(d->gp, d->f) < 0) return false; }
    else { if (!copiar(d, d->f)) return false; if (d->lim && !d->pressa) limpar(d); }
    d->ger++; return true;
}
static bool naMemoria(Dec *d) { if (!d->gp->buf[0]) return true; if (!copiar(d, d->gp)) return false; av_frame_unref(d->gp); return true; }
// devolve: 1 quadro novo, 0 nada, -1 recusado
API int mq_dec_envia(Dec *d, const uchar *nal, int n, qint64 pts) {
    d->buf.resize(n + AV_INPUT_BUFFER_PADDING_SIZE); memcpy(d->buf.data(), nal, n); memset(d->buf.data() + n, 0, AV_INPUT_BUFFER_PADDING_SIZE);
    int novo = 0, r = 0;
    for (int tent = 0; tent < 3; tent++) {
        d->pk->data = (uint8_t *)d->buf.data(); d->pk->size = n; d->pk->pts = d->pk->dts = pts;
        r = avcodec_send_packet(d->c, d->pk);
        while (avcodec_receive_frame(d->c, d->f) >= 0) { if (guardar(d)) novo = 1; av_frame_unref(d->f); }
        if (r != AVERROR(EAGAIN)) break;
    }
    if (r < 0 && r != AVERROR(EAGAIN)) { if (d->placa && ++d->erros > 3) { registro("video: placa recusou, usando o processador"); abrir(d, false); } return novo ? 1 : -1; }
    if (novo) d->erros = 0;
    return novo;
}
API int mq_dec_quadro(Dec *d, uchar **y, uchar **uv, int *passoY, int *passoUV, int *w, int *h) { if (!d->ger || !naMemoria(d)) return 0; *y = d->nv->data[0]; *uv = d->nv->data[1]; *passoY = d->nv->linesize[0]; *passoUV = d->nv->linesize[1]; *w = d->nv->width; *h = d->nv->height; return 1; }
API int mq_dec_medida(Dec *d, int *w, int *h) { if (!d->ger) return 0; auto *q = d->gp->buf[0] ? d->gp : d->nv; *w = q->width; *h = q->height; return 1; }

// ---- OpenGL (cada janela tem a sua thread de desenho; tudo daqui roda nela) ----
struct Gl {
    QWindow *w; QOpenGLContext *c; QOpenGLExtraFunctions *f; GLuint prog = 0, tex[2] = {0, 0}, vao = 0, vbo = 0; qint64 ger = -1; int tw = 0, th = 0; Dec *de = nullptr; GLint uRot, uCor, uFaixa, uCorte, uFim;
    GLuint texP[2] = {0, 0}; AVFrame *preso[2] = {av_frame_alloc(), av_frame_alloc()}; float corte[2] = {1, 1}; bool naPlaca = false, falou = false; // texP = janela para o quadro da placa; preso = os 2 ultimos mostrados, para o decodificador nao escrever por cima
};
static const char *VS = "in vec2 p; out vec2 t; uniform int rot; uniform vec2 corte; void main(){ gl_Position=vec4(p*2.0-1.0,0.0,1.0); vec2 q=vec2(rot>3?1.0-p.x:p.x,1.0-p.y); int r=rot>3?rot-4:rot;"
    " if(r==1) q=vec2(1.0-q.y,q.x); else if(r==2) q=1.0-q; else if(r==3) q=vec2(q.y,1.0-q.x); t=q*corte; }";
static const char *FS = "in vec2 t; out vec4 o; uniform sampler2D ty,tuv; uniform int cor,faixa; uniform vec2 fim; vec2 dentro(vec2 p, ivec2 n){ vec2 m=0.5/vec2(n); return clamp(p,m,fim-m); } void main(){ float y=texture(ty,dentro(t,textureSize(ty,0))).r; vec2 c=texture(tuv,dentro(t,textureSize(tuv,0))).rg-vec2(128.0/255.0);"
    " if(faixa==0){ y=(y-16.0/255.0)*(255.0/219.0); c*=255.0/224.0; }"
    " vec3 r= cor==0 ? vec3(y+1.5748*c.y, y-0.1873*c.x-0.4681*c.y, y+1.8556*c.x) : vec3(y+1.402*c.y, y-0.3441*c.x-0.7141*c.y, y+1.772*c.x); o=vec4(clamp(r,0.0,1.0),1.0); }";
API void *mq_gl_novo(int id) {
    auto *j = jan(id); if (!j || !j->v) return nullptr;
    auto *g = new Gl; g->w = j->v; g->c = new QOpenGLContext; g->c->setFormat(j->v->requestedFormat());
    if (!g->c->create()) { registro("video: sem OpenGL"); delete g->c; delete g; return nullptr; }
    return g;
}
API int mq_gl_comecar(Gl *g) {
    if (!g->w->handle() || !g->c->makeCurrent(g->w)) return 0;
    if (!g->prog) {
        g->f = g->c->extraFunctions(); g->f->initializeOpenGLFunctions(); auto *f = g->f; QByteArray v = g->c->isOpenGLES() ? "#version 300 es\nprecision highp float;\n" : "#version 140\n";
        auto sh = [&](GLenum t, const char *s) { GLuint i = f->glCreateShader(t); QByteArray b = v + s; const char *q = b.constData(); f->glShaderSource(i, 1, &q, nullptr); f->glCompileShader(i); GLint ok; f->glGetShaderiv(i, GL_COMPILE_STATUS, &ok); if (!ok) { char l[500]; f->glGetShaderInfoLog(i, 500, nullptr, l); registro(QString("video: shader: ") + l); } return i; };
        g->prog = f->glCreateProgram(); f->glAttachShader(g->prog, sh(GL_VERTEX_SHADER, VS)); f->glAttachShader(g->prog, sh(GL_FRAGMENT_SHADER, FS)); f->glBindAttribLocation(g->prog, 0, "p"); f->glLinkProgram(g->prog);
        g->uRot = f->glGetUniformLocation(g->prog, "rot"); g->uCor = f->glGetUniformLocation(g->prog, "cor"); g->uFaixa = f->glGetUniformLocation(g->prog, "faixa"); g->uCorte = f->glGetUniformLocation(g->prog, "corte"); g->uFim = f->glGetUniformLocation(g->prog, "fim");
        f->glUseProgram(g->prog); f->glUniform1i(f->glGetUniformLocation(g->prog, "ty"), 0); f->glUniform1i(f->glGetUniformLocation(g->prog, "tuv"), 1);
        f->glGenTextures(2, g->tex); f->glGenTextures(2, g->texP);
        for (auto x : g->texP) { f->glBindTexture(GL_TEXTURE_2D, x); for (auto p : {GL_TEXTURE_MIN_FILTER, GL_TEXTURE_MAG_FILTER}) f->glTexParameteri(GL_TEXTURE_2D, p, GL_LINEAR); for (auto p : {GL_TEXTURE_WRAP_S, GL_TEXTURE_WRAP_T}) f->glTexParameteri(GL_TEXTURE_2D, p, GL_CLAMP_TO_EDGE); }
        f->glGenVertexArrays(1, &g->vao); f->glGenBuffers(1, &g->vbo); f->glBindVertexArray(g->vao); f->glBindBuffer(GL_ARRAY_BUFFER, g->vbo);
        const float q[] = {0, 0, 1, 0, 0, 1, 1, 1}; f->glBufferData(GL_ARRAY_BUFFER, sizeof q, q, GL_STATIC_DRAW); f->glVertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 0, nullptr); f->glEnableVertexAttribArray(0);
        f->glBindVertexArray(0); f->glBindBuffer(GL_ARRAY_BUFFER, 0);
        registro(QString("video: OpenGL ") + (const char *)f->glGetString(GL_RENDERER));
    }
    return 1;
}
// No X11 o Qt usa GLX, que devolve um endereco falso para os nomes "egl...": o Skia chamava e caia. Sem EGL ligado, nenhum desses existe
API void *mq_gl_proc(const char *n) { auto *c = QOpenGLContext::currentContext(); return c && (qstrncmp(n, "egl", 3) || eglGetCurrentDisplay() != EGL_NO_DISPLAY) ? (void *)c->getProcAddress(n) : nullptr; }
API int mq_gl_es(Gl *g) { return g->c->isOpenGLES(); }
API unsigned mq_gl_fbo(Gl *g) { return g->c->defaultFramebufferObject(); }
API void mq_gl_tamanho(Gl *g, int *w, int *h) { double e = g->w->devicePixelRatio(); *w = qMax(1, qRound(g->w->width() * e)); *h = qMax(1, qRound(g->w->height() * e)); }
API void mq_gl_limpa(Gl *g, int w, int h) { auto *f = g->f; f->glBindFramebuffer(GL_FRAMEBUFFER, g->c->defaultFramebufferObject()); f->glDisable(GL_SCISSOR_TEST); f->glColorMask(1, 1, 1, 1); f->glViewport(0, 0, w, h); f->glClearColor(0, 0, 0, 0); f->glClearStencil(0); f->glClear(GL_COLOR_BUFFER_BIT | GL_STENCIL_BUFFER_BIT); }
// O quadro da placa vira textura direto (dma-buf -> EGL), sem ir e voltar pela memoria
static bool ligarDireto(Gl *g, AVFrame *q) {
    static auto cria = (PFNEGLCREATEIMAGEKHRPROC)eglGetProcAddress("eglCreateImageKHR"); static auto solta = (PFNEGLDESTROYIMAGEKHRPROC)eglGetProcAddress("eglDestroyImageKHR");
    static auto alvo = (void (*)(GLenum, void *))eglGetProcAddress("glEGLImageTargetTexture2DOES");
    EGLDisplay dp = eglGetCurrentDisplay(); if (!cria || !solta || !alvo || dp == EGL_NO_DISPLAY || !q->hw_frames_ctx) return false;
    auto *fc = (AVHWFramesContext *)q->hw_frames_ctx->data; if (fc->sw_format != AV_PIX_FMT_NV12) return false;
    vaSyncSurface(((AVVAAPIDeviceContext *)fc->device_ctx->hwctx)->display, (VASurfaceID)(uintptr_t)q->data[3]);
    auto *m = av_frame_alloc(); m->format = AV_PIX_FMT_DRM_PRIME; bool ok = av_hwframe_map(m, q, AV_HWFRAME_MAP_READ) >= 0;
    auto *ds = ok ? (AVDRMFrameDescriptor *)m->data[0] : nullptr; ok = ds && ds->nb_layers == 2; while (g->f->glGetError() != GL_NO_ERROR) {}
    for (int i = 0; ok && i < 2; i++) {
        auto &l = ds->layers[i]; if (l.nb_planes != 1) { ok = false; break; } auto &pl = l.planes[0]; auto &ob = ds->objects[pl.object_index];
        EGLint a[] = {EGL_WIDTH, i ? (fc->width + 1) / 2 : fc->width, EGL_HEIGHT, i ? (fc->height + 1) / 2 : fc->height, EGL_LINUX_DRM_FOURCC_EXT, EGLint(l.format), EGL_DMA_BUF_PLANE0_FD_EXT, ob.fd,
            EGL_DMA_BUF_PLANE0_OFFSET_EXT, EGLint(pl.offset), EGL_DMA_BUF_PLANE0_PITCH_EXT, EGLint(pl.pitch), EGL_NONE, 0, EGL_NONE, 0, EGL_NONE};
        if (ob.format_modifier != ((1ULL << 56) - 1)) { a[12] = EGL_DMA_BUF_PLANE0_MODIFIER_LO_EXT; a[13] = EGLint(ob.format_modifier & 0xffffffff); a[14] = EGL_DMA_BUF_PLANE0_MODIFIER_HI_EXT; a[15] = EGLint(ob.format_modifier >> 32); }
        EGLImageKHR im = cria(dp, EGL_NO_CONTEXT, EGL_LINUX_DMA_BUF_EXT, nullptr, a); if (!im) { ok = false; break; }
        g->f->glBindTexture(GL_TEXTURE_2D, g->texP[i]); alvo(GL_TEXTURE_2D, im); ok = g->f->glGetError() == GL_NO_ERROR; solta(dp, im);
    }
    av_frame_free(&m); if (!ok) return false;
    std::swap(g->preso[0], g->preso[1]); av_frame_unref(g->preso[0]); av_frame_ref(g->preso[0], q);
    g->corte[0] = float(q->width) / fc->width; g->corte[1] = float(q->height) / fc->height; return true;
}
// x,y,w,h em pixels, com o zero em cima; altJan = altura do quadro inteiro
API int mq_gl_video(Gl *g, Dec *d, int rot, int x, int y, int w, int h, int altJan) {
    if (!d || !d->ger) return 0; auto *f = g->f;
    f->glActiveTexture(GL_TEXTURE0); bool novo = g->ger != d->ger || g->de != d;
    if (novo && d->gp->buf[0]) {
        if (ligarDireto(g, d->gp)) { if (!g->falou) { g->falou = true; registro("video: quadro direto da placa"); } g->naPlaca = true; g->ger = d->ger; g->de = d; novo = false; }
        else { d->direto = false; registro("video: a placa nao entrega o quadro direto, copiando"); }
    }
    if (d->gp->buf[0] && (novo || !g->naPlaca) && !naMemoria(d)) return 0;
    AVFrame *q = d->gp->buf[0] ? d->gp : d->nv;
    if (novo) {
        g->naPlaca = false; g->corte[0] = g->corte[1] = 1; for (auto *p : g->preso) av_frame_unref(p);
        bool novoTam = g->tw != q->width || g->th != q->height; int cw = (q->width + 1) / 2, ch = (q->height + 1) / 2;
        f->glBindBuffer(GL_PIXEL_UNPACK_BUFFER, 0); f->glPixelStorei(GL_UNPACK_ALIGNMENT, 1); f->glPixelStorei(GL_UNPACK_SKIP_PIXELS, 0); f->glPixelStorei(GL_UNPACK_SKIP_ROWS, 0);
        for (int i = 0; i < 2; i++) {
            f->glBindTexture(GL_TEXTURE_2D, g->tex[i]); f->glPixelStorei(GL_UNPACK_ROW_LENGTH, i ? q->linesize[1] / 2 : q->linesize[0]);
            if (novoTam) { f->glTexImage2D(GL_TEXTURE_2D, 0, i ? GL_RG8 : GL_R8, i ? cw : q->width, i ? ch : q->height, 0, i ? GL_RG : GL_RED, GL_UNSIGNED_BYTE, q->data[i]);
                for (auto p : {GL_TEXTURE_MIN_FILTER, GL_TEXTURE_MAG_FILTER}) f->glTexParameteri(GL_TEXTURE_2D, p, GL_LINEAR); for (auto p : {GL_TEXTURE_WRAP_S, GL_TEXTURE_WRAP_T}) f->glTexParameteri(GL_TEXTURE_2D, p, GL_CLAMP_TO_EDGE); }
            else f->glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, i ? cw : q->width, i ? ch : q->height, i ? GL_RG : GL_RED, GL_UNSIGNED_BYTE, q->data[i]);
        }
        f->glPixelStorei(GL_UNPACK_ROW_LENGTH, 0); f->glPixelStorei(GL_UNPACK_ALIGNMENT, 4); g->ger = d->ger; g->de = d; g->tw = q->width; g->th = q->height;
    }
    f->glBindFramebuffer(GL_FRAMEBUFFER, g->c->defaultFramebufferObject()); f->glViewport(x, altJan - y - h, w, h); f->glDisable(GL_BLEND); f->glDisable(GL_SCISSOR_TEST); f->glDisable(GL_STENCIL_TEST); f->glDisable(GL_DEPTH_TEST); f->glDisable(GL_CULL_FACE); f->glColorMask(1, 1, 1, 1);
    f->glUseProgram(g->prog); f->glUniform1i(g->uRot, rot & 7); f->glUniform1i(g->uCor, q->colorspace == AVCOL_SPC_BT470BG || q->colorspace == AVCOL_SPC_SMPTE170M); f->glUniform1i(g->uFaixa, q->color_range == AVCOL_RANGE_JPEG); f->glUniform2f(g->uCorte, g->corte[0], g->corte[1]); f->glUniform2f(g->uFim, g->corte[0], g->corte[1]);
    GLuint *tx = g->naPlaca ? g->texP : g->tex;
    f->glActiveTexture(GL_TEXTURE1); f->glBindTexture(GL_TEXTURE_2D, tx[1]); f->glBindSampler(1, 0); f->glActiveTexture(GL_TEXTURE0); f->glBindTexture(GL_TEXTURE_2D, tx[0]); f->glBindSampler(0, 0);
    f->glBindVertexArray(g->vao); f->glDrawArrays(GL_TRIANGLE_STRIP, 0, 4); f->glBindVertexArray(0); f->glUseProgram(0); return 1;
}
API void mq_gl_mostrar(Gl *g) { g->c->swapBuffers(g->w); }
API void mq_gl_soltar(Gl *g) { g->c->doneCurrent(); }
API void mq_gl_fim(Gl *g) { // a janela pode ja ter ido embora
    if (g->c->makeCurrent(g->w)) { if (g->prog) { g->f->glDeleteTextures(2, g->tex); g->f->glDeleteTextures(2, g->texP); g->f->glDeleteProgram(g->prog); g->f->glDeleteBuffers(1, &g->vbo); g->f->glDeleteVertexArrays(1, &g->vao); } g->c->doneCurrent(); }
    for (auto *&p : g->preso) av_frame_free(&p);
    delete g->c; delete g;
}
