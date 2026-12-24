// Ideia: base lisa + luz e forma da camera + textura da camera so onde ela passa do granulado, medido na pele lisa (vale em qualquer zoom).
// Ja teve uma rede neural (Real-ESRGAN) no lugar da base: medido em 24/12, a imagem sai igual sem ela e custa 1/4. Nao recolocar sem medir.
#include "rosto.h"
#include <algorithm>
#include <cmath>
#include <initializer_list>
static const int W = 96, H = 128; // pontos da base na cabeca
// desfoque separavel no lugar; k = meio e um lado do filtro
static void borra(float *v, float *t, int l, int a, std::initializer_list<float> k) {
    const int r = int(k.size()) - 1; const float *c = k.begin();
    for (int j = 0; j < a; j++) {
        const float *e = v + size_t(j) * l; float *s = t + size_t(j) * l; for (int i = 0; i < l; i++) s[i] = e[i] * c[0];
        for (int q = 1; q <= r; q++) { for (int i = r; i < l - r; i++) s[i] += c[q] * (e[i - q] + e[i + q]); for (int i = 0; i < r; i++) { s[i] += c[q] * (e[std::max(i - q, 0)] + e[i + q]); s[l - 1 - i] += c[q] * (e[l - 1 - i - q] + e[std::min(l - 1 - i + q, l - 1)]); } }
    }
    for (int j = 0; j < a; j++) {
        const float *e = t + size_t(j) * l; float *s = v + size_t(j) * l; for (int i = 0; i < l; i++) s[i] = e[i] * c[0];
        for (int q = 1; q <= r; q++) { const float *u = t + size_t(std::max(j - q, 0)) * l, *b = t + size_t(std::min(j + q, a - 1)) * l; for (int i = 0; i < l; i++) s[i] += c[q] * (u[i] + b[i]); }
    }
}
bool rosto_quadro(Rosto *R, unsigned char *Y, int py, int w, int h, const float *xywh, float forca) {
    if (xywh) { for (int i = 0; i < 4; i++) R->r[i] += (R->tem ? .45f : 1.f) * (xywh[i] - R->r[i]); R->tem = true; }
    R->a += std::clamp((xywh ? forca : 0) - R->a, -.08f, .08f); if (R->a <= .004f) { R->a = 0; R->s = 0; R->chao = -1; if (!xywh) R->tem = false; return false; }
    // cabeca inteira: o rosto medido vai da testa ao queixo
    float rw = R->r[2] * w * 1.5f, rh = R->r[3] * h * 1.4f, cx = (R->r[0] + R->r[2] / 2) * w, cy = (R->r[1] + R->r[3] * .46f) * h, q = std::max(rw / W, rh / H);
    if (!R->s || q > R->s + .1f || q < R->s - 1.15f) R->s = std::clamp(int(std::ceil(q)), 1, 24); // com folga: trocar de tamanho toda hora cintila
    const int s = R->s, L = W * s, A = H * s, x0 = int(std::lround((cx - L / 2.f) / s)) * s, y0 = int(std::lround((cy - A / 2.f) / s)) * s; // presa na grade: imagem parada = conta igual
    const int i0 = std::max(0, -x0), i1 = std::min(L, w - x0), j0 = std::max(0, -y0), j1 = std::min(A, h - y0), l = (i1 - i0) & ~3, a = (j1 - j0) & ~3; if (l < 32 || a < 32) return false;
    R->g.resize(size_t(W) * H); for (int j = 0; j < H; j++) for (int i = 0; i < W; i++) {
        int soma = 0; const int px = x0 + i * s, pyy = y0 + j * s; const bool dentro = px >= 0 && px + s <= w;
        for (int b = 0; b < s; b++) { const unsigned char *y = Y + size_t(std::clamp(pyy + b, 0, h - 1)) * py; if (dentro) for (int c = 0; c < s; c++) soma += y[px + c]; else for (int c = 0; c < s; c++) soma += y[std::clamp(px + c, 0, w - 1)]; }
        R->g[size_t(j) * W + i] = soma / float(s * s);
    }
    const size_t N = size_t(l) * a; for (auto *v : {&R->b, &R->d, &R->o, &R->t}) v->resize(N); float *base = R->b.data(), *d = R->d.data(), *sai = R->o.data(), *t = R->t.data();
    auto orig = [&](int j) { return Y + size_t(y0 + j0 + j) * py + x0 + i0; }; auto lado = [](float v) { v *= v; return v * v; };
    R->ix.resize(l); R->fx.resize(l); R->mx.resize(l); R->lin.resize(W); R->r1.resize(l); int *ix = R->ix.data(); float *fx = R->fx.data(), *mx = R->mx.data(), *lin = R->lin.data(), *r1 = R->r1.data();
    for (int i = 0; i < l; i++) { float p = std::clamp((i + i0 + .5f) / s - .5f, 0.f, W - 1.001f); ix[i] = int(p); fx[i] = p - ix[i]; mx[i] = lado((i + i0 + .5f) / L * 2 - 1); }
    for (int j = 0; j < a; j++) { // base lisa e o que a camera tem alem dela
        float p = std::clamp((j + j0 + .5f) / s - .5f, 0.f, H - 1.001f); int k = int(p); float fy = p - k; const float *u = &R->g[size_t(k) * W], *b = u + W; float *q = base + size_t(j) * l, *e = d + size_t(j) * l; const unsigned char *y = orig(j);
        for (int i = 0; i < W; i++) lin[i] = u[i] + (b[i] - u[i]) * fy;
        for (int i = 0; i < l; i++) { int c = ix[i]; q[i] = lin[c] + (lin[c + 1] - lin[c]) * fx[i]; } for (int i = 0; i < l; i++) e[i] = y[i] - q[i];
    }
    borra(d, t, l, a, {.594f, .203f}); // o mais fino que 0,7 ponto e serrilhado do zoom: fica fora
    const int ql = l / 4, qa = a / 4; std::vector<float> &lz = R->lz, &en = R->en, &am = R->am; for (auto *v : {&lz, &en}) v->resize(size_t(ql) * qa);
    auto quarto = [&](std::vector<float> &v, auto f) { for (int j = 0; j < qa; j++) { float *q = &v[size_t(j) * ql]; std::fill(q, q + ql, 0.f); for (int b = 0; b < 4; b++) { const float *e = d + size_t(j * 4 + b) * l; for (int i = 0; i < ql; i++) q[i] += (f(e[i * 4]) + f(e[i * 4 + 1]) + f(e[i * 4 + 2]) + f(e[i * 4 + 3])) / 16; } } };
    auto cheio = [&](const std::vector<float> &v, int j, float *s) {
        float p = std::clamp((j + .5f) / 4 - .5f, 0.f, qa - 1.001f); int k = int(p); float fy = p - k; const float *u = &v[size_t(k) * ql], *b = u + ql; auto em = [&](int c) { c = std::clamp(c, 0, ql - 1); return u[c] + (b[c] - u[c]) * fy; };
        float x = em(-1), y = em(0); for (int i = 0; i < 2; i++) s[i] = y; for (int c = 0; c < ql; c++) { x = y; y = em(c + 1); float *z = s + c * 4 + 2; const int n = c == ql - 1 ? 2 : 4; for (int i = 0; i < n; i++) z[i] = x + (y - x) * (.125f + .25f * i); }
    };
    quarto(lz, [](float v) { return v; }); borra(lz.data(), t, ql, qa, {.5f, .25f}); // luz e forma: sempre as da camera
    for (int j = 0; j < a; j++) { float *e = d + size_t(j) * l, *q = base + size_t(j) * l; cheio(lz, j, r1); for (int i = 0; i < l; i++) { e[i] -= r1[i]; q[i] += r1[i]; } }
    quarto(en, [](float v) { return v * v; }); borra(en.data(), t, ql, qa, {.7f, .15f});
    am.clear(); for (int j = qa / 4; j < qa * 3 / 4; j += 2) for (int i = ql / 4; i < ql * 3 / 4; i += 2) am.push_back(en[size_t(j) * ql + i]); auto m30 = am.begin() + am.size() * 3 / 10; std::nth_element(am.begin(), m30, am.end());
    R->chao = R->chao < 0 ? *m30 : R->chao + .1f * (*m30 - R->chao); for (auto &v : en) v = .3f + .7f * std::clamp(1 - 3 * R->chao / std::max(v, 1e-3f), 0.f, 1.f);
    for (int j = 0; j < a; j++) { float *e = d + size_t(j) * l, *q = base + size_t(j) * l; cheio(en, j, r1); for (int i = 0; i < l; i++) { q[i] += r1[i] * e[i]; e[i] = r1[i]; } }
    std::copy(base, base + N, sai); borra(sai, t, l, a, {.2515f, .2069f, .1152f, .0434f, .0088f}); // nitidez so onde ha detalhe
    for (int j = 0; j < a; j++) { const float *q = base + size_t(j) * l, *e = d + size_t(j) * l, *z = sai + size_t(j) * l; unsigned char *y = orig(j); const float my = lado((j + j0 + .5f) / A * 2 - 1), f = R->a;
        for (int i = 0; i < l; i++) { float m = std::clamp((1.f - std::sqrt(mx[i] + my)) * 2, 0.f, 1.f); m *= m * (3 - 2 * m); float n = q[i] + .6f * e[i] * (q[i] - z[i]); y[i] = (unsigned char)std::clamp(y[i] + f * m * (n - y[i]) + .5f, 0.f, 255.f); } }
    return true;
}
