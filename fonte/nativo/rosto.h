#pragma once
#include <vector>
// Realce no rosto (NV12 na memoria, depois da limpeza): tira granulado e serrilhado do zoom e mantem o detalhe que a camera captou
struct Rosto {
    float a = 0, r[4] = {}, chao = -1; bool tem = false; int s = 0; // forca de agora, rosto suavizado, granulado da pele lisa, pixels por ponto da base
    std::vector<float> g, b, d, o, t, lz, en, am, lin, r1, fx, mx; std::vector<int> ix; // reaproveitados a cada quadro
};
bool rosto_quadro(Rosto *R, unsigned char *Y, int py, int w, int h, const float *xywh, float forca); // xywh: rosto (0..1) ou nullptr; false = nada a fazer
