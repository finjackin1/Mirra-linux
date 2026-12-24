#pragma once
struct Limpeza;
// Tudo na mesma thread de cada vez; se a placa nao servir, limpeza_quadro devolve false e a imagem fica como veio.
Limpeza *limpeza_nova();
void limpeza_fim(Limpeza *);
void limpeza_ajuste(Limpeza *, float forca, float nitidez);
void limpeza_quadros(Limpeza *, int quantos); // quantos quadros anteriores somar (menos = mais leve)
void limpeza_medida(Limpeza *, float *ruido, float *grao);
void limpeza_estudio(Limpeza *, float forca); // 0 = desligado; liga e desliga aos poucos
void limpeza_rosto(Limpeza *, const float *xywh); // 0..1 da imagem; nullptr = ninguem
bool limpeza_quadro(Limpeza *, unsigned char *y, int passoY, unsigned char *uv, int passoUV, int w, int h); // NV12, no lugar
