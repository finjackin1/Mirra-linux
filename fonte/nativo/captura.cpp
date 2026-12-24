// Camera virtual (v4l2loopback) e gravacao em MP4.
#include "nucleo.h"
#include <fcntl.h>
#include <poll.h>
#include <sys/ioctl.h>
#include <unistd.h>
#include <linux/videodev2.h>
extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/audio_fifo.h>
#include <libavutil/opt.h>
#include <libswresample/swresample.h>
}
#ifndef V4L2_EVENT_PRI_CLIENT_USAGE
#define V4L2_EVENT_PRI_CLIENT_USAGE (V4L2_EVENT_PRIVATE_START + 0x08E00000 + 1)
#endif
static int cam = -1, cw, ch, usos = 0; static bool contaUsos = false; static QMutex tc; static QByteArray yuyv;
static QString acharCam() { for (auto &n : QDir("/sys/class/video4linux").entryList(QDir::Dirs | QDir::NoDotAndDotDot)) { QFile f("/sys/class/video4linux/" + n + "/name"); if (f.open(QIODevice::ReadOnly) && f.readAll().trimmed() == "Mirra") return "/dev/" + n; } return {}; }
API int mq_cam_existe() { return !acharCam().isEmpty(); }
API int mq_cam_ligar(int w, int h) {
    QMutexLocker l(&tc); QString d = acharCam(); if (d.isEmpty()) return 0;
    if (cam >= 0 && cw == w && ch == h) return 1; if (cam >= 0) { close(cam); cam = -1; }
    cam = open(d.toUtf8().constData(), O_RDWR | O_NONBLOCK | O_CLOEXEC); if (cam < 0) return 0;
    v4l2_format f{}; f.type = V4L2_BUF_TYPE_VIDEO_OUTPUT; f.fmt.pix.width = w; f.fmt.pix.height = h; f.fmt.pix.pixelformat = V4L2_PIX_FMT_YUYV; f.fmt.pix.field = V4L2_FIELD_NONE; f.fmt.pix.bytesperline = w * 2; f.fmt.pix.sizeimage = w * h * 2; f.fmt.pix.colorspace = V4L2_COLORSPACE_REC709;
    if (ioctl(cam, VIDIOC_S_FMT, &f) < 0) { registro("camera virtual: formato recusado"); close(cam); cam = -1; return 0; }
    v4l2_streamparm p{}; p.type = V4L2_BUF_TYPE_VIDEO_OUTPUT; p.parm.output.timeperframe = {1, 30}; ioctl(cam, VIDIOC_S_PARM, &p);
    cw = w; ch = h; v4l2_event_subscription s{}; s.type = V4L2_EVENT_PRI_CLIENT_USAGE; s.flags = V4L2_EVENT_SUB_FL_SEND_INITIAL; contaUsos = ioctl(cam, VIDIOC_SUBSCRIBE_EVENT, &s) >= 0; usos = 0; return 1;
}
API int mq_cam_usos() { QMutexLocker l(&tc); if (cam < 0) return 0; if (!contaUsos) return 1; pollfd p{cam, POLLPRI, 0}; while (poll(&p, 1, 0) > 0 && (p.revents & POLLPRI)) { v4l2_event e{}; if (ioctl(cam, VIDIOC_DQEVENT, &e) < 0) break; if (e.type == V4L2_EVENT_PRI_CLIENT_USAGE) { __u32 n; memcpy(&n, &e.u, sizeof n); usos = n; } } return usos; }
API int mq_cam_quadro(const uchar *y, const uchar *uv, int py, int puv, int w, int h) {
    QMutexLocker l(&tc); if (cam < 0 || w != cw || h != ch) return 0; yuyv.resize(w * h * 2);
    for (int j = 0; j < h; j++) { auto *o = (uchar *)yuyv.data() + j * w * 2; auto *a = y + j * py; auto *c = uv + (j / 2) * puv; for (int i = 0; i + 1 < w; i += 2) { o[0] = a[i]; o[1] = c[i]; o[2] = a[i + 1]; o[3] = c[i + 1]; o += 4; } }
    return write(cam, yuyv.constData(), yuyv.size()) == yuyv.size();
}
API void mq_cam_desligar() { QMutexLocker l(&tc); if (cam >= 0) { close(cam); cam = -1; } }

// ---- gravacao ----
struct Grav { AVFormatContext *f = nullptr; AVCodecContext *v = nullptr, *a = nullptr; AVStream *sv = nullptr, *sa = nullptr; AVFrame *q = nullptr, *qa = nullptr; AVAudioFifo *fila = nullptr; SwrContext *sw = nullptr; QMutex m; qint64 ultimo = -1, amostras = 0; bool aberto = false; };
static bool manda(Grav *g, AVCodecContext *c, AVStream *s, AVFrame *q) { if (avcodec_send_frame(c, q) < 0) return false; auto *p = av_packet_alloc(); while (avcodec_receive_packet(c, p) >= 0) { av_packet_rescale_ts(p, c->time_base, s->time_base); p->stream_index = s->index; av_interleaved_write_frame(g->f, p); } av_packet_free(&p); return true; }
static void soltar(Grav *g) { avcodec_free_context(&g->v); avcodec_free_context(&g->a); av_frame_free(&g->q); av_frame_free(&g->qa); if (g->fila) av_audio_fifo_free(g->fila); swr_free(&g->sw); if (g->f) { if (g->f->pb) avio_closep(&g->f->pb); avformat_free_context(g->f); } delete g; }
API void *mq_grav_novo(const char *arq, int w, int h, int fps, int som) {
    auto *g = new Grav; auto ruim = [&](const char *m) { registro(QString("gravar: ") + m); soltar(g); return (void *)nullptr; };
    if (avformat_alloc_output_context2(&g->f, nullptr, "mp4", arq) < 0) return ruim("formato");
    auto *c = avcodec_find_encoder_by_name("libx264"); if (!c) c = avcodec_find_encoder(AV_CODEC_ID_H264); if (!c) return ruim("sem codificador H.264");
    g->v = avcodec_alloc_context3(c); g->v->width = w; g->v->height = h; g->v->pix_fmt = AV_PIX_FMT_NV12; g->v->time_base = {1, 90000}; g->v->framerate = {fps, 1}; g->v->bit_rate = qMin(40000000, w * h * 6); g->v->gop_size = fps * 2; g->v->max_b_frames = 0;
    g->v->color_range = AVCOL_RANGE_MPEG; g->v->colorspace = AVCOL_SPC_BT709; g->v->color_primaries = AVCOL_PRI_BT709; g->v->color_trc = AVCOL_TRC_BT709; if (g->f->oformat->flags & AVFMT_GLOBALHEADER) g->v->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
    av_opt_set(g->v->priv_data, "preset", "veryfast", 0); if (avcodec_open2(g->v, c, nullptr) < 0) return ruim("abrir H.264");
    g->sv = avformat_new_stream(g->f, nullptr); g->sv->time_base = g->v->time_base; avcodec_parameters_from_context(g->sv->codecpar, g->v);
    if (som) { auto *k = avcodec_find_encoder(AV_CODEC_ID_AAC); g->a = avcodec_alloc_context3(k); g->a->sample_rate = 48000; g->a->sample_fmt = AV_SAMPLE_FMT_FLTP; av_channel_layout_default(&g->a->ch_layout, 2); g->a->bit_rate = 192000; g->a->time_base = {1, 48000}; if (g->f->oformat->flags & AVFMT_GLOBALHEADER) g->a->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
        if (avcodec_open2(g->a, k, nullptr) < 0) return ruim("abrir AAC"); g->sa = avformat_new_stream(g->f, nullptr); g->sa->time_base = g->a->time_base; avcodec_parameters_from_context(g->sa->codecpar, g->a); g->fila = av_audio_fifo_alloc(AV_SAMPLE_FMT_FLTP, 2, 48000);
        AVChannelLayout e = AV_CHANNEL_LAYOUT_STEREO; swr_alloc_set_opts2(&g->sw, &e, AV_SAMPLE_FMT_FLTP, 48000, &e, AV_SAMPLE_FMT_S16, 48000, 0, nullptr); swr_init(g->sw);
        g->qa = av_frame_alloc(); g->qa->nb_samples = g->a->frame_size; g->qa->format = AV_SAMPLE_FMT_FLTP; g->qa->sample_rate = 48000; av_channel_layout_default(&g->qa->ch_layout, 2); av_frame_get_buffer(g->qa, 0); }
    g->q = av_frame_alloc(); g->q->format = AV_PIX_FMT_NV12; g->q->width = w; g->q->height = h; g->q->color_range = AVCOL_RANGE_MPEG; g->q->colorspace = AVCOL_SPC_BT709; av_frame_get_buffer(g->q, 0);
    if (avio_open(&g->f->pb, arq, AVIO_FLAG_WRITE) < 0) return ruim("criar arquivo"); if (avformat_write_header(g->f, nullptr) < 0) return ruim("cabecalho"); g->aberto = true; return g;
}
API void mq_grav_video(Grav *g, const uchar *y, const uchar *uv, int py, int puv, qint64 us) {
    QMutexLocker l(&g->m); qint64 t = us * 9 / 100; if (t <= g->ultimo) return; g->ultimo = t; av_frame_make_writable(g->q);
    for (int j = 0; j < g->q->height; j++) memcpy(g->q->data[0] + j * g->q->linesize[0], y + j * py, g->q->width); for (int j = 0; j < g->q->height / 2; j++) memcpy(g->q->data[1] + j * g->q->linesize[1], uv + j * puv, g->q->width);
    g->q->pts = t; g->q->pict_type = AV_PICTURE_TYPE_NONE; manda(g, g->v, g->sv, g->q);
}
API void mq_grav_som(Grav *g, const short *s, int n) {
    QMutexLocker l(&g->m); if (!g->a) return; auto *t = av_frame_alloc(); t->nb_samples = n; t->format = AV_SAMPLE_FMT_FLTP; av_channel_layout_default(&t->ch_layout, 2); av_frame_get_buffer(t, 0); const uint8_t *e[1] = {(const uint8_t *)s};
    int m = swr_convert(g->sw, t->data, n, e, n); if (m > 0) av_audio_fifo_write(g->fila, (void **)t->data, m); av_frame_free(&t);
    while (av_audio_fifo_size(g->fila) >= g->a->frame_size) { av_frame_make_writable(g->qa); av_audio_fifo_read(g->fila, (void **)g->qa->data, g->a->frame_size); g->qa->pts = g->amostras; g->amostras += g->a->frame_size; manda(g, g->a, g->sa, g->qa); }
}
API int mq_grav_fim(Grav *g) { { QMutexLocker l(&g->m); manda(g, g->v, g->sv, nullptr); if (g->a) manda(g, g->a, g->sa, nullptr); } bool ok = g->ultimo >= 0 && av_write_trailer(g->f) >= 0; soltar(g); return ok; }
