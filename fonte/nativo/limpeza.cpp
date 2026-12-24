// Limpeza da imagem da camera ao vivo, na placa de video (OpenGL compute, contexto proprio sem janela).
// 1) mede o ruido por faixa de brilho; 2) alinha os 7 quadros anteriores (originais, cada um remexido uma vez so) com o de
// agora e soma: o igual fica, o granulado se anula e o detalhe real aparece; 3) tira o que sobrou comparando
// pedacos parecidos (NLM) e limpa os contornos; 4) so com a imagem limpa desfaz o desfoque da ampliacao (nitidez em cima de resto
// de ruido vira "farinha"). Ajustado com gravacao da camera real, nao com ruido inventado.
#define GL_GLEXT_PROTOTYPES
#include "limpeza.h"
#include "estudio.h"
#include <EGL/egl.h>
#include <EGL/eglext.h>
#include <GL/gl.h>
#include <GL/glext.h>
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>
#ifndef EGL_PLATFORM_SURFACELESS_MESA
#define EGL_PLATFORM_SURFACELESS_MESA 0x31DD
#endif
static const char *COMUM = R"(#version 430
layout(local_size_x=8,local_size_y=8) in;
#define CASA 1.35   // quanto a diferenca pode passar do ruido e ainda ser "o mesmo pedaco"
#define PISO 0.03   // ruido que a soma de quadros nunca tira (o video comprimido repete parte dele)
#define CORTE 0.35  // diferenca (0..255) que a nitidez ignora
#define BORDA 4.0
#define FINO 1.3    // quanto do detalhe fino duvidoso e tratado como ruido
layout(location=0) uniform float sig[8]; // ruido por brilho (0..255)
layout(location=8) uniform vec4 par;     // x: ruido que passa para meio tamanho, y: idem para 1/4, z: ruido da cor, w: forca do efeito
float ruido(float y){ float p=clamp(y/32.0-0.5,0.0,7.0); int i=min(int(p),6); return mix(sig[i],sig[i+1],p-float(i)); }
vec4 cub(float f){ float g=f*f,k=g*f; return vec4(-.5*k+g-.5*f,1.5*k-2.5*g+1.0,-1.5*k+2.0*g+.5*f,.5*k-.5*g); }
vec4 cubica(sampler2D t,vec2 p){ ivec2 m=textureSize(t,0)-1; vec2 b=floor(p-.5); vec2 f=p-.5-b; vec4 cx=cub(f.x),cy=cub(f.y); vec4 s=vec4(0);
 for(int j=0;j<4;j++){ vec4 l=vec4(0); for(int i=0;i<4;i++) l+=cx[i]*texelFetch(t,clamp(ivec2(b)+ivec2(i-1,j-1),ivec2(0),m),0); s+=cy[j]*l; } return s; }
)";
static const char *S_LER = R"(layout(binding=0) uniform sampler2D a; layout(binding=0) writeonly uniform image2D o;
void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy); imageStore(o,p,texelFetch(a,p,0)*255.0); })";
static const char *S_METADE = R"(layout(binding=0) uniform sampler2D a; layout(binding=0) writeonly uniform image2D o;
void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy),m=textureSize(a,0)-1; imageStore(o,p,.25*(texelFetch(a,min(2*p,m),0)+texelFetch(a,min(2*p+ivec2(1,0),m),0)+texelFetch(a,min(2*p+ivec2(0,1),m),0)+texelFetch(a,min(2*p+1,m),0))); })";
// blocos de 4 em 4, janela de 12x12
static const char *S_MOV = R"(layout(binding=0) uniform sampler2D a; layout(binding=1) uniform sampler2D b; layout(binding=2) uniform sampler2D c; layout(binding=0) writeonly uniform image2D o;
layout(location=9) uniform int topo; layout(location=10) uniform int fim; layout(location=11) uniform float pena;
ivec2 m,q; float A[36]; float best; ivec2 mv;
float sad(ivec2 d){ float s=0.0; int k=0; for(int j=-5;j<=5;j+=2) for(int i=-5;i<=5;i+=2) s+=abs(A[k++]-texelFetch(b,clamp(q+d+ivec2(i,j),ivec2(0),m),0).x); return s; }
void tenta(ivec2 d,float p){ float s=sad(d)+p; if(s<best){ best=s; mv=d; } }
void main(){ m=textureSize(a,0)-1; ivec2 g=ivec2(gl_GlobalInvocationID.xy); q=g*4+2; int k=0; for(int j=-5;j<=5;j+=2) for(int i=-5;i<=5;i+=2) A[k++]=texelFetch(a,clamp(q+ivec2(i,j),ivec2(0),m),0).x;
 mv=ivec2(0); best=sad(mv)-pena*3.0;
 if(topo==1){ for(int j=-6;j<=6;j++) for(int i=-6;i<=6;i++) tenta(ivec2(i,j),pena*.2*float(abs(i)+abs(j))); }
 else if(topo==0){ ivec2 cm=textureSize(c,0)-1; for(int j=-1;j<=1;j++) for(int i=-1;i<=1;i++) tenta(ivec2(round(texelFetch(c,clamp(g/2+ivec2(i,j),ivec2(0),cm),0).xy*2.0)),0.0); }
 for(int t=0;t<3;t++){ ivec2 v=mv; for(int j=-1;j<=1;j++) for(int i=-1;i<=1;i++) if(i!=0||j!=0) tenta(v+ivec2(i,j),pena*.2); if(mv==v) break; }
 vec2 r=vec2(mv); if(fim==1&&mv!=ivec2(0)){ float z=sad(mv),e=sad(mv-ivec2(1,0)),d=sad(mv+ivec2(1,0)),u=sad(mv-ivec2(0,1)),w=sad(mv+ivec2(0,1)); if(e+d-2.0*z>.01) r.x+=clamp(.5*(e-d)/(e+d-2.0*z),-.5,.5); if(u+w-2.0*z>.01) r.y+=clamp(.5*(u-w)/(u+w-2.0*z),-.5,.5); }
 imageStore(o,g,vec4(r,best/36.0,0)); })";
// traz um quadro antigo (original, nunca remexido) para a posicao de agora
static const char *S_TRAZ = R"(layout(binding=0) uniform sampler2D ac; layout(binding=1) uniform sampler2D mv; layout(binding=2) uniform sampler2D acc; layout(binding=0) writeonly uniform image2D o; layout(binding=1) writeonly uniform image2D oc;
vec2 anda(vec2 p){ ivec2 m=textureSize(mv,0)-1; vec2 g=p/4.0-.5; ivec2 b=ivec2(floor(g)); vec2 f=g-vec2(b); vec2 v[4]; for(int i=0;i<4;i++) v[i]=texelFetch(mv,clamp(b+ivec2(i&1,i>>1),ivec2(0),m),0).xy;
 vec2 mi=min(min(v[0],v[1]),min(v[2],v[3])),ma=max(max(v[0],v[1]),max(v[2],v[3])); if(any(greaterThan(ma-mi,vec2(2.0)))) return v[(f.x>.5?1:0)+(f.y>.5?2:0)]; return mix(mix(v[0],v[1],f.x),mix(v[2],v[3],f.x),f.y); }
void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy); vec2 T=vec2(textureSize(ac,0)); vec2 q=vec2(p)+.5+anda(vec2(p)+.5); float n=(q.x<0.0||q.y<0.0||q.x>T.x||q.y>T.y)?0.0:1.0;
 imageStore(o,p,vec4(cubica(ac,q).x,n,0,0)); if((p.x&1)==0&&(p.y&1)==0){ vec2 c=vec2(p)+1.0; imageStore(oc,p/2,cubica(acc,(c+anda(c))*.5)); } })";
// soma um quadro alinhado, so onde ele e mesmo igual ao de agora: x = soma, y = peso somado, z = peso deste quadro
static const char *S_SOMA = R"(layout(binding=0) uniform sampler2D y; layout(binding=1) uniform sampler2D ya; layout(binding=2) uniform sampler2D so; layout(binding=0) writeonly uniform image2D o; layout(location=9) uniform float grao;
void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy),m=textureSize(y,0)-1; float s=0.0,q=0.0,w=0.0; for(int j=-2;j<=2;j++) for(int i=-2;i<=2;i++){ ivec2 z=clamp(p+ivec2(i,j),ivec2(0),m); float d=texelFetch(y,z,0).x-texelFetch(ya,z,0).x,g=exp(-float(i*i+j*j)*.15); s+=d*g; q+=d*d*g; w+=g; } s/=w; q/=w;
 vec2 b=texelFetch(ya,p,0).xy; float sg=max(ruido(b.x),.4),v=2.0*sg*sg+.4,lim=sg*(.35+.35*grao)+.4; float k=min(1.0-(abs(s)-lim)/lim,1.0-(q/v-CASA)/1.2); k=clamp(k,0.0,1.0)*b.y; vec2 a=texelFetch(so,p,0).xy; imageStore(o,p,vec4(a.x+k*b.x,a.y+k,k,0)); })";
static const char *S_SOMAC = R"(layout(binding=0) uniform sampler2D c; layout(binding=1) uniform sampler2D ca; layout(binding=2) uniform sampler2D pe; layout(binding=3) uniform sampler2D so; layout(binding=0) writeonly uniform image2D o;
void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy),m=textureSize(c,0)-1; vec2 s=vec2(0); for(int j=-1;j<=1;j++) for(int i=-1;i<=1;i++){ ivec2 z=clamp(p+ivec2(i,j),ivec2(0),m); s+=texelFetch(c,z,0).xy-texelFetch(ca,z,0).xy; } s=abs(s)/9.0; float l=par.z*.9+.7; float k=.25*(texelFetch(pe,2*p,0).z+texelFetch(pe,2*p+ivec2(1,0),0).z+texelFetch(pe,2*p+ivec2(0,1),0).z+texelFetch(pe,2*p+1,0).z)*(1.0-clamp((max(s.x,s.y)-l)/l,0.0,1.0)); vec3 a=texelFetch(so,p,0).xyz; imageStore(o,p,vec4(a.xy+k*texelFetch(ca,p,0).xy,a.z+k,0)); })";
static const char *S_COMECA = R"(layout(binding=0) uniform sampler2D a; layout(binding=0) writeonly uniform image2D o; layout(location=9) uniform int cor; void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy); vec4 v=texelFetch(a,p,0); imageStore(o,p,cor==1?vec4(v.xy,1,0):vec4(v.x,1,1,0)); })";
static const char *S_DIVIDE = R"(layout(binding=0) uniform sampler2D a; layout(binding=0) writeonly uniform image2D o; layout(location=9) uniform int cor; void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy); vec4 v=texelFetch(a,p,0); imageStore(o,p,cor==1?vec4(v.xy/v.z,0,0):vec4(v.x/v.y,v.y,0,0)); })";
// junta brilho (meio tamanho) e cor: x = brilho, yz = cor, w = quantos quadros
static const char *S_JUNTA = R"(layout(binding=0) uniform sampler2D ac; layout(binding=1) uniform sampler2D acc; layout(binding=0) writeonly uniform image2D o;
void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy); vec2 s=vec2(0); for(int i=0;i<4;i++) s+=texelFetch(ac,2*p+ivec2(i&1,i>>1),0).xy; imageStore(o,p,vec4(s.x*.25,texelFetch(acc,p,0).xy,s.y*.25)); })";
// a = nivel, d = correcao que veio do nivel mais grosso (limpo - sujo)
static const char *S_NLM = R"(layout(binding=0) uniform sampler2D a; layout(binding=1) uniform sampler2D g0; layout(binding=2) uniform sampler2D g1; layout(binding=0) writeonly uniform image2D o; layout(location=9) uniform float esc; layout(location=10) uniform int raio; layout(location=11) uniform float escC; layout(location=12) uniform int temG;
vec4 ler(ivec2 p,ivec2 m){ return texelFetch(a,clamp(p,ivec2(0),m),0); }
void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy),m=textureSize(a,0)-1; vec4 c=ler(p,m); float n=max(c.w,1.0),sg=ruido(c.x)*esc,sc=par.z*escC; float v=sg*sg*(1.0/n+PISO)*par.w+.02, vc=sc*sc*(1.0/n+.08)*par.w+.02;
 vec3 P[9]; for(int k=0;k<9;k++) P[k]=ler(p+ivec2(k%3-1,k/3-1),m).xyz; vec3 s=vec3(0); vec2 w=vec2(0);
 for(int j=-raio;j<=raio;j++) for(int i=-raio;i<=raio;i++){ if(i==0&&j==0) continue; float d=0.0,dc=0.0; for(int k=0;k<9;k++){ vec3 e=P[k]-ler(p+ivec2(i,j)+ivec2(k%3-1,k/3-1),m).xyz; float z=k==4?2.0:1.0; d+=z*e.x*e.x; dc+=z*dot(e.yz,e.yz); } d/=10.0; dc/=20.0;
  float x=d/(2.0*v)*.5, xc=dc/(2.0*vc)*.4; float r=float(i*i+j*j)/float(raio*raio+1); float wy=exp(-x-xc*.5-r*.8), wc=exp(-x*.35-xc-r*.5); vec3 q=ler(p+ivec2(i,j),m).xyz; s+=q*vec3(wy,wc,wc); w+=vec2(wy,wc); }
 vec3 mi=vec2(1e9,0).xxx,ma=-mi; for(int k=0;k<9;k++) if(k!=4){ mi=min(mi,P[k]); ma=max(ma,P[k]); } vec3 lm=4.0*sqrt(vec3(v,vc,vc)); // ponto solto, sem vizinho igual: e ruido
 vec3 e0=c.xyz; e0+=clamp(clamp(e0,mi,ma)-e0,-lm,lm); s+=e0*.5; w+=.5; vec3 r=s/w.xyy; if(temG==1){ vec2 u=(vec2(p)+.5)*.5; vec3 e=(cubica(g1,u)-cubica(g0,u)).xyz; r+=e; } imageStore(o,p,vec4(r,c.w)); })";
// junta: base limpa + detalhe fino que passa do ruido. y = ruido que ainda sobrou neste ponto
static const char *S_FIM = R"(layout(binding=0) uniform sampler2D ac; layout(binding=1) uniform sampler2D j; layout(binding=2) uniform sampler2D l; layout(binding=0) writeonly uniform image2D o; layout(binding=1) writeonly uniform image2D oc;
float faixa(ivec2 p){ return texelFetch(ac,clamp(p,ivec2(0),textureSize(ac,0)-1),0).x-texture(j,(vec2(p)+.5)/vec2(textureSize(ac,0))).x; }
void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy); vec2 u=(vec2(p)+.5)*.5; vec2 a=texelFetch(ac,p,0).xy; float L=cubica(l,u).x;
 float e=0.0,w=0.0; for(int y=-2;y<=2;y++) for(int x=-2;x<=2;x++){ float f=faixa(p+ivec2(x,y)),g=exp(-float(x*x+y*y)*.25); e+=f*f*g; w+=g; } e/=w; float sg=ruido(L),n=max(a.y,1.0),vf=sg*sg*max(.06,1.0-par.x*par.x)*(1.0/n+PISO)*FINO*par.w; float g=max(0.0,e-vf)/(max(0.0,e-vf)+vf+.01);
 float fino=(a.x-cubica(j,u).x)*g; imageStore(o,p,vec4(L+fino,sg*sg*(1.0/n+PISO),0,0)); if((p.x&1)==0&&(p.y&1)==0) imageStore(oc,p/2,vec4(clamp(texelFetch(l,p/2,0).yz/255.0,0.0,1.0),0,0)); })";
// tira o pozinho que sobra colado nos contornos: media so de pedacos iguais ao longo da borda (NLM pequeno, tamanho cheio)
static const char *S_BORDA = R"(layout(binding=0) uniform sampler2D x0; layout(binding=0) writeonly uniform image2D o;
void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy),m=textureSize(x0,0)-1; vec2 c=texelFetch(x0,p,0).xy; float v=c.y*BORDA+.05; float P[9]; for(int k=0;k<9;k++) P[k]=texelFetch(x0,clamp(p+ivec2(k%3-1,k/3-1),ivec2(0),m),0).x; float s=0.0,w=0.0,mx=0.0;
 for(int j=-3;j<=3;j++) for(int i=-3;i<=3;i++){ if(i==0&&j==0) continue; float d=0.0; for(int k=0;k<9;k++){ float e=P[k]-texelFetch(x0,clamp(p+ivec2(i+k%3-1,j+k/3-1),ivec2(0),m),0).x; d+=e*e; } float g=exp(-max(0.0,d/(18.0*v)-.5)); s+=g*texelFetch(x0,clamp(p+ivec2(i,j),ivec2(0),m),0).x; w+=g; mx=max(mx,g); }
 mx=max(mx,.02); imageStore(o,p,vec4((s+mx*c.x)/(w+mx),c.y,0,0)); })";
// desfaz o desfoque da lente e da ampliacao (Van Cittert): acha a imagem que, desfocada de novo, da a que chegou.
// Diferente de "aumentar a nitidez": nao engrossa contorno, e nao age onde so ha ruido. Sem halo: preso ao claro/escuro em volta
static const char *S_FOCO = R"(layout(binding=0) uniform sampler2D x0; layout(binding=1) uniform sampler2D es; layout(binding=0) writeonly uniform image2D o; layout(location=9) uniform vec3 f; // desfoque, passo, folga
void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy),m=textureSize(x0,0)-1; vec2 c=texelFetch(x0,p,0).xy; float s=0.0,w=0.0,q=0.0,md=0.0,mi=1e9,ma=-1e9; for(int j=-3;j<=3;j++) for(int i=-3;i<=3;i++){ ivec2 z=clamp(p+ivec2(i,j),ivec2(0),m); float g=exp(-float(i*i+j*j)/(2.0*f.x*f.x)); s+=texelFetch(es,z,0).x*g; w+=g; if(abs(i)<=2&&abs(j)<=2){ float v=texelFetch(x0,z,0).x; md+=v; q+=v*v; if(abs(i)<=1&&abs(j)<=1){ mi=min(mi,v); ma=max(ma,v); } } }
 md/=25.0; q=max(0.0,q/25.0-md*md); float g=q/(q+c.y*2.0+.05); float dd=c.x-s/w; dd=sign(dd)*max(0.0,abs(dd)-CORTE); float e=texelFetch(es,p,0).x+f.y*g*dd; float fo=f.z*(ma-mi)+.5; imageStore(o,p,vec4(clamp(e,mi-fo,ma+fo),c.y,0,0)); })";
// devolve a textura real (pele, cabelo, tecido) que a limpeza tirou: o que ficou igual em varios quadros somados. Sem isso vira "cera"
static const char *S_SAI = R"(layout(binding=0) uniform sampler2D x; layout(binding=1) uniform sampler2D ac; layout(binding=2) uniform sampler2D xb; layout(binding=0) writeonly uniform image2D o; layout(location=9) uniform float volta;
void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy); vec2 a=texelFetch(ac,p,0).xy; float d=a.x-texelFetch(xb,p,0).x; imageStore(o,p,vec4(clamp((texelFetch(x,p,0).x+volta*clamp(a.y/5.0,.35,1.0)*d)/255.0,0.0,1.0))); })";
// por ladrilho de 16: brilho, tremor (contra o acumulado), variacao no lugar, quanto disso sobra em 1/2 e 1/4, e o da cor
static const char *S_MEDE = R"(layout(binding=0) uniform sampler2D y; layout(binding=1) uniform sampler2D ya; layout(binding=2) uniform sampler2D c; layout(binding=3) uniform sampler2D ca; layout(std430,binding=0) buffer B{ float r[]; };
void main(){ ivec2 g=ivec2(gl_GlobalInvocationID.xy),N=textureSize(y,0)/32; if(any(greaterThanEqual(g,N))) return; ivec2 o=g*32+8; float D[256],E[256]; float md=0.0,me=0.0,my=0.0,gx=0.0,gy=0.0,n=0.0;
 for(int k=0;k<256;k++){ ivec2 z=o+ivec2(k&15,k>>4); float a=texelFetch(y,z,0).x; vec2 b=texelFetch(ya,z,0).xy; D[k]=a-b.x; E[k]=a; md+=D[k]; my+=a; n+=b.y; gx+=a*(float(k&15)-7.5); gy+=a*(float(k>>4)-7.5); } md/=256.0; my/=256.0; n/=256.0; gx/=5440.0; gy/=5440.0;
 float vd=0.0,ve=0.0,v2=0.0,v4=0.0; for(int k=0;k<256;k++){ D[k]-=md; E[k]-=my+gx*(float(k&15)-7.5)+gy*(float(k>>4)-7.5); vd+=D[k]*D[k]; ve+=E[k]*E[k]; }
 for(int j=0;j<16;j+=2) for(int i=0;i<16;i+=2){ int k=j*16+i; float s=(D[k]+D[k+1]+D[k+16]+D[k+17])*.25; v2+=s*s; } for(int j=0;j<16;j+=4) for(int i=0;i<16;i+=4){ float s=0.0; for(int v=0;v<4;v++) for(int u=0;u<4;u++) s+=D[(j+v)*16+i+u]; s/=16.0; v4+=s*s; }
 vec2 mc=vec2(0),qc=vec2(0); for(int k=0;k<64;k++){ ivec2 z=o/2+ivec2(k&7,k>>3); vec2 d=texelFetch(c,z,0).xy-texelFetch(ca,z,0).xy; mc+=d; qc+=d*d; } mc/=64.0; qc=qc/64.0-mc*mc;
 int i=(g.y*N.x+g.x)*8; r[i]=my; r[i+1]=vd/256.0; r[i+2]=ve/256.0; r[i+3]=v2/64.0; r[i+4]=v4/16.0; r[i+5]=(qc.x+qc.y)*.5; r[i+6]=n; r[i+7]=1.0; })";

static const float DESF0 = .55f, DESF1 = .55f, FOLGA = .35f, VOLTA = .9f, NITIDEZ = .4f; static const int VEZES = 4, QUADROS = 7;
struct Tex { GLuint id = 0; int w = 0, h = 0; };
struct Limpeza {
    EGLDisplay d = EGL_NO_DISPLAY; EGLContext c = EGL_NO_CONTEXT; bool ruim = false; std::string placa; int w = 0, h = 0; long n = 0; float forca = 1, nitidez = 1;
    GLuint pLer = 0, pMet = 0, pMov = 0, pTraz = 0, pSoma = 0, pSomaC = 0, pJunta = 0, pNlm = 0, pFim = 0, pFoco = 0, pSai = 0, pBorda = 0, pCom = 0, pDiv = 0, pMede = 0, ssbo = 0, pbo = 0;
    struct Q { Tex y, cor, a[4]; } q[QUADROS + 1]; Tex eY, eC, so[2], soc[2], ac, acc, ya, ca, mv[4], j, j2, l2, l1, x0, xb, ex[2], sY, sC;
    Tex eE, eP, eA, eB, eS, eK; GLuint pEp = 0, pEc = 0, pEm = 0, pEl = 0, pEk = 0; float estAlvo = 0, est = 0, curva = 1, ro[4] = {.5f, .45f, .1f, .2f}, roA[4] = {.5f, .45f, .1f, .2f}, temR = 0; bool rosto = false, estNovo = true;
    float sig[8] = {1, 1, 1, 1, 1, 1, 1, 1}, r1 = .7f, r2 = .4f, sc = 1, grao = 1.5f, alisa = .3f; int usar = QUADROS;
};
static void cria(Tex &t, int w, int h, GLenum f) { if (t.id) glDeleteTextures(1, &t.id); t.w = std::max(1, w); t.h = std::max(1, h); glGenTextures(1, &t.id); glBindTexture(GL_TEXTURE_2D, t.id); glTexStorage2D(GL_TEXTURE_2D, 1, f, t.w, t.h); for (auto p : {GL_TEXTURE_MIN_FILTER, GL_TEXTURE_MAG_FILTER}) glTexParameteri(GL_TEXTURE_2D, p, GL_LINEAR); for (auto p : {GL_TEXTURE_WRAP_S, GL_TEXTURE_WRAP_T}) glTexParameteri(GL_TEXTURE_2D, p, GL_CLAMP_TO_EDGE); }
static GLuint prog(Limpeza *L, const char *nome, const char *s) {
    GLuint k = glCreateShader(GL_COMPUTE_SHADER), p = glCreateProgram(); const char *f[] = {COMUM, s}; glShaderSource(k, 2, f, nullptr); glCompileShader(k); glAttachShader(p, k); glLinkProgram(p); glDeleteShader(k); GLint ok = 0; glGetProgramiv(p, GL_LINK_STATUS, &ok);
    if (!ok) { char l[1500] = ""; glGetShaderInfoLog(k, 1500, nullptr, l); if (!*l) glGetProgramInfoLog(p, 1500, nullptr, l); fprintf(stderr, "limpeza: %s: %s\n", nome, l); L->ruim = true; } return p;
}
static float pct(std::vector<float> &v, double q) { auto k = v.begin() + long((v.size() - 1) * q); std::nth_element(v.begin(), k, v.end()); return *k; }
// curva das sombras pelo brilho medio dos ladrilhos (o do rosto, quando ha um); anda devagar para a imagem nao pulsar
static void medirLuz(Limpeza *L, const float *r, int nx, int ny) {
    std::vector<float> t; double s = 0, p = 0; for (int j = 0; j < ny; j++) for (int i = 0; i < nx; i++) { const float *k = r + (j * nx + i) * 8; if (k[7] < .5f) continue; float v = std::clamp((k[0] - 16) / 219, .01f, .99f); t.push_back(v);
        float dx = ((i + .5f) / nx - L->ro[0]) / L->ro[2], dy = ((j + .5f) / ny - L->ro[1]) / L->ro[3], g = std::exp(-(dx * dx + dy * dy)); s += g * v; p += g; }
    if (t.size() < 40) return; float geral = pct(t, .5), g1 = std::log(.42f) / std::log(std::clamp(geral, .05f, .9f)), g2 = p > .5 ? std::log(.50f) / std::log(std::clamp(float(s / p), .05f, .9f)) : g1;
    float g = std::clamp(g1 + (g2 - g1) * .75f * L->temR, .47f, 1.04f); L->curva += (g - L->curva) * (L->estNovo ? 1.f : .05f); L->estNovo = false;
}
static void estudio(Limpeza *L);
static bool ligar(Limpeza *L) {
    if (L->ruim) return false; if (L->c != EGL_NO_CONTEXT) { if (eglMakeCurrent(L->d, EGL_NO_SURFACE, EGL_NO_SURFACE, L->c)) return true; L->ruim = true; return false; }
    L->ruim = true; L->d = eglGetPlatformDisplay(EGL_PLATFORM_SURFACELESS_MESA, EGL_DEFAULT_DISPLAY, nullptr); if (L->d == EGL_NO_DISPLAY || !eglInitialize(L->d, nullptr, nullptr)) return false; EGLenum antes = eglQueryAPI(); eglBindAPI(EGL_OPENGL_API);
    const EGLint at[] = {EGL_CONTEXT_MAJOR_VERSION, 4, EGL_CONTEXT_MINOR_VERSION, 3, EGL_CONTEXT_OPENGL_PROFILE_MASK, EGL_CONTEXT_OPENGL_CORE_PROFILE_BIT, EGL_NONE}; L->c = eglCreateContext(L->d, EGL_NO_CONFIG_KHR, EGL_NO_CONTEXT, at); if (L->c == EGL_NO_CONTEXT || !eglMakeCurrent(L->d, EGL_NO_SURFACE, EGL_NO_SURFACE, L->c)) { eglBindAPI(antes); return false; }
    L->placa = (const char *)glGetString(GL_RENDERER); if (L->placa.find("llvmpipe") != std::string::npos || L->placa.find("softpipe") != std::string::npos) return false; // sem placa de verdade ficaria lento
    L->ruim = false; L->pLer = prog(L, "ler", S_LER); L->pMet = prog(L, "metade", S_METADE); L->pMov = prog(L, "mov", S_MOV); L->pTraz = prog(L, "traz", S_TRAZ); L->pSoma = prog(L, "soma", S_SOMA); L->pSomaC = prog(L, "somac", S_SOMAC); L->pJunta = prog(L, "junta", S_JUNTA); L->pNlm = prog(L, "nlm", S_NLM); L->pFim = prog(L, "fim", S_FIM); L->pFoco = prog(L, "foco", S_FOCO); L->pSai = prog(L, "sai", S_SAI); L->pBorda = prog(L, "borda", S_BORDA); L->pCom = prog(L, "comeca", S_COMECA); L->pDiv = prog(L, "divide", S_DIVIDE); L->pMede = prog(L, "mede", S_MEDE); return !L->ruim;
}
static void roda(Limpeza *L, GLuint p, std::initializer_list<Tex *> ent, std::initializer_list<std::pair<Tex *, GLenum>> sai, int gw = 0, int gh = 0) { // uniformes extras: glProgramUniform antes
    glUseProgram(p); glUniform1fv(0, 8, L->sig); glUniform4f(8, L->r1, L->r2, L->sc, L->alisa); int i = 0; for (auto *t : ent) { glActiveTexture(GL_TEXTURE0 + i); glBindTexture(GL_TEXTURE_2D, t ? t->id : 0); i++; } i = 0; for (auto &s : sai) { glBindImageTexture(i++, s.first->id, 0, GL_FALSE, 0, GL_WRITE_ONLY, s.second); if (!gw) { gw = s.first->w; gh = s.first->h; } }
    glDispatchCompute((gw + 7) / 8, (gh + 7) / 8, 1); glMemoryBarrier(GL_TEXTURE_FETCH_BARRIER_BIT | GL_SHADER_IMAGE_ACCESS_BARRIER_BIT | GL_SHADER_STORAGE_BARRIER_BIT);
}
static void aprender(Limpeza *L, const float *r, int q) {
    std::vector<float> t[8], e[8], tt, ee, a1, a2, sc; for (int i = 0; i < q; i++, r += 8) { if (r[7] < .5f || r[0] < 18 || r[0] > 233) continue; int b = std::clamp(int(r[0] / 32), 0, 7); float k = 1 + 1 / std::max(1.f, r[6]); float d = std::sqrt(r[1] / k), s = std::sqrt(r[2]); t[b].push_back(d); e[b].push_back(s); tt.push_back(d); ee.push_back(s); if (r[1] > .05f) { a1.push_back(std::sqrt(r[3] / r[1])); a2.push_back(std::sqrt(r[4] / r[1])); } sc.push_back(std::sqrt(r[5] / k)); }
    if (tt.size() < 40) return; float f = L->n < 8 ? .5f : .06f; auto est = [&](std::vector<float> &x, std::vector<float> &z) { float d = pct(x, .4), s = pct(z, .12); return std::max(1.25f * d, std::min(s, 2.f * d)); }; // o video comprimido repete parte do ruido: o tremor sozinho mede de menos
    float g = est(tt, ee), novo[8]; for (int b = 0; b < 8; b++) { float m = t[b].size() / (t[b].size() + 12.f); novo[b] = t[b].size() > 4 ? m * est(t[b], e[b]) + (1 - m) * g : g; } for (int b = 0; b < 8; b++) L->sig[b] += (std::clamp(novo[b], .1f, 25.f) - L->sig[b]) * f;
    L->sc += (1.35f * pct(sc, .45) - L->sc) * f; if (a1.size() > 20) { L->r1 += (std::clamp(pct(a1, .5) * 1.05f, .5f, 1.f) - L->r1) * f; L->r2 += (std::clamp(pct(a2, .5) * 1.1f, .25f, .95f) - L->r2) * f; } L->grao = std::clamp(4 * L->r2, 1.f, 4.f);
}
Limpeza *limpeza_nova() { return new Limpeza; }
void limpeza_ajuste(Limpeza *L, float f, float n) { L->forca = f; L->nitidez = n; }
void limpeza_estudio(Limpeza *L, float f) { L->estAlvo = std::clamp(f, 0.f, 1.f); }
void limpeza_rosto(Limpeza *L, const float *r) { L->rosto = r != nullptr; if (r) { L->roA[0] = r[0] + r[2] / 2; L->roA[1] = r[1] + r[3] / 2; L->roA[2] = std::max(.02f, r[2] / 2); L->roA[3] = std::max(.03f, r[3] / 2); if (L->temR < .02f) std::copy(L->roA, L->roA + 4, L->ro); } }
static void estudio(Limpeza *L) {
    int w = L->w, h = L->h; const GLenum F = GL_RGBA16F;
    if (!L->pEp) { auto pr = [&](const char *n, const char *s) { return prog(L, n, (std::string(ESTUDIO) + s).c_str()); }; L->pEp = pr("epeq", S_EPEQ); L->pEc = pr("ecoef", S_ECOEF); L->pEm = pr("emed", S_EMED); L->pEl = pr("eluz", S_ELUZ); L->pEk = pr("ecor", S_ECOR); }
    if (L->eP.w != w / 8 || L->eP.h != h / 8 || L->eS.w != w) { for (Tex *t : {&L->eP, &L->eA, &L->eB}) cria(*t, w / 8, h / 8, F); for (Tex *t : {&L->eA, &L->eB, &L->eP}) { glBindTexture(GL_TEXTURE_2D, t->id); for (auto p : {GL_TEXTURE_MIN_FILTER, GL_TEXTURE_MAG_FILTER}) glTexParameteri(GL_TEXTURE_2D, p, GL_LINEAR); for (auto p : {GL_TEXTURE_WRAP_S, GL_TEXTURE_WRAP_T}) glTexParameteri(GL_TEXTURE_2D, p, GL_CLAMP_TO_EDGE); }
        cria(L->eS, w, h, GL_R8); cria(L->eK, w / 2, h / 2, GL_RG8); }
    for (int i = 0; i < 4; i++) L->ro[i] += (L->roA[i] - L->ro[i]) * .18f; L->temR += ((L->rosto ? 1.f : 0.f) - L->temR) * .07f;
    float sm = 0; for (float x : L->sig) sm += x / 8;
    for (GLuint p : {L->pEp, L->pEc, L->pEm, L->pEl, L->pEk}) { glProgramUniform4f(p, 20, L->curva, L->est, std::clamp(sm * .55f, .5f, 5.f) / 219, L->temR); glProgramUniform4fv(p, 21, 1, L->ro); }
    roda(L, L->pEp, {&L->eE, &L->sC}, {{&L->eP, F}}); roda(L, L->pEc, {&L->eP}, {{&L->eA, F}}); roda(L, L->pEm, {&L->eA}, {{&L->eB, F}});
    roda(L, L->pEl, {&L->eE, &L->eB}, {{&L->eS, GL_R8}}); roda(L, L->pEk, {&L->sC, &L->eB, &L->eP}, {{&L->eK, GL_RG8}});
}
void limpeza_quadros(Limpeza *L, int q) { L->usar = std::clamp(q, 1, QUADROS); }
void limpeza_medida(Limpeza *L, float *r, float *g) { float s = 0; for (float x : L->sig) s += x / 8; *r = s; *g = L->grao; }
static void soltar(Limpeza *L) { eglMakeCurrent(L->d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT); }
void limpeza_fim(Limpeza *L) { if (L->c != EGL_NO_CONTEXT) { soltar(L); eglDestroyContext(L->d, L->c); } delete L; } // o display e do processo inteiro: nao encerrar
bool limpeza_quadro(Limpeza *L, unsigned char *Y, int py, unsigned char *UV, int pc, int w, int h) {
    if (w < 128 || h < 128 || (w & 1) || (h & 1) || !ligar(L)) return false; int cw = w / 2, ch = h / 2; bool nova = w != L->w || h != L->h;
    if (nova) { L->w = w; L->h = h; L->n = 0; const GLenum F = GL_RGBA16F; cria(L->eY, w, h, GL_R8); cria(L->eC, cw, ch, GL_RG8); cria(L->sY, w, h, GL_R8); cria(L->sC, cw, ch, GL_RG8); for (Tex *t : {&L->so[0], &L->so[1], &L->ac, &L->ya, &L->x0, &L->xb, &L->ex[0], &L->ex[1]}) cria(*t, w, h, F); for (Tex *t : {&L->soc[0], &L->soc[1], &L->acc, &L->ca, &L->j, &L->l1}) cria(*t, cw, ch, F); cria(L->j2, cw / 2, ch / 2, F); cria(L->l2, cw / 2, ch / 2, F);
        for (auto &q : L->q) { cria(q.y, w, h, GL_R16F); cria(q.cor, cw, ch, GL_RG16F); for (int k = 1; k < 4; k++) cria(q.a[k], w >> k, h >> k, GL_R16F); } for (int k = 0; k < 4; k++) cria(L->mv[k], ((w >> k) + 3) / 4, ((h >> k) + 3) / 4, F);
        if (!L->ssbo) { glGenBuffers(1, &L->ssbo); glGenBuffers(1, &L->pbo); } glBindBuffer(GL_SHADER_STORAGE_BUFFER, L->ssbo); glBufferData(GL_SHADER_STORAGE_BUFFER, (w / 32) * (h / 32) * 32, nullptr, GL_DYNAMIC_READ); glBindBuffer(GL_PIXEL_PACK_BUFFER, L->pbo); glBufferData(GL_PIXEL_PACK_BUFFER, size_t(w) * h * 3 / 2, nullptr, GL_STREAM_READ); glBindBuffer(GL_PIXEL_PACK_BUFFER, 0); }
    glPixelStorei(GL_UNPACK_ALIGNMENT, 1); glPixelStorei(GL_PACK_ALIGNMENT, 1); glActiveTexture(GL_TEXTURE0); glPixelStorei(GL_UNPACK_ROW_LENGTH, py); glBindTexture(GL_TEXTURE_2D, L->eY.id); glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, w, h, GL_RED, GL_UNSIGNED_BYTE, Y); glPixelStorei(GL_UNPACK_ROW_LENGTH, pc / 2); glBindTexture(GL_TEXTURE_2D, L->eC.id); glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, cw, ch, GL_RG, GL_UNSIGNED_BYTE, UV); glPixelStorei(GL_UNPACK_ROW_LENGTH, 0);
    const GLenum F = GL_RGBA16F; auto &A = L->q[L->n % (QUADROS + 1)]; roda(L, L->pLer, {&L->eY}, {{&A.y, GL_R16F}}); roda(L, L->pLer, {&L->eC}, {{&A.cor, GL_RG16F}});
    float sm = 0; for (float x : L->sig) sm += x / 8;
    float pior = std::clamp((sm - 1.3f) / 1.1f, 0.f, 1.f); L->alisa = L->forca * (3.f + 3.f * pior); // ajustado na camera real dele: com menos que isso sobram pontinhos nas bordas (farinha)
    { Tex *p = &A.y; for (int k = 1; k < 4; k++) { roda(L, L->pMet, {p}, {{&A.a[k], GL_R16F}}); p = &A.a[k]; } }
    glProgramUniform1i(L->pCom, 9, 0); roda(L, L->pCom, {&A.y}, {{&L->so[0], F}}); glProgramUniform1i(L->pCom, 9, 1); roda(L, L->pCom, {&A.cor}, {{&L->soc[0], F}}); int v = 0; glProgramUniform1f(L->pSoma, 9, L->grao);
    for (int g = 1; g <= L->usar && g <= L->n; g++) {
        auto &B = L->q[(L->n - g) % (QUADROS + 1)];
        for (int k = 3; k >= 0; k--) { glProgramUniform1i(L->pMov, 9, k == 3); glProgramUniform1i(L->pMov, 10, k == 0); glProgramUniform1f(L->pMov, 11, 36 * (.05f + .10f * sm * (k == 0 ? 1 : k == 1 ? L->r1 : L->r2))); roda(L, L->pMov, {k ? &A.a[k] : &A.y, k ? &B.a[k] : &B.y, k < 3 ? &L->mv[k + 1] : nullptr}, {{&L->mv[k], F}}); }
        roda(L, L->pTraz, {&B.y, &L->mv[0], &B.cor}, {{&L->ya, F}, {&L->ca, F}});
        if (g == 1) { glBindBufferBase(GL_SHADER_STORAGE_BUFFER, 0, L->ssbo); roda(L, L->pMede, {&A.y, &L->ya, &A.cor, &L->ca}, {}, w / 32, h / 32); }
        roda(L, L->pSoma, {&A.y, &L->ya, &L->so[v]}, {{&L->so[v ^ 1], F}}); roda(L, L->pSomaC, {&A.cor, &L->ca, &L->so[v ^ 1], &L->soc[v]}, {{&L->soc[v ^ 1], F}}); v ^= 1;
    }
    glProgramUniform1i(L->pDiv, 9, 0); roda(L, L->pDiv, {&L->so[v]}, {{&L->ac, F}}); glProgramUniform1i(L->pDiv, 9, 1); roda(L, L->pDiv, {&L->soc[v]}, {{&L->acc, F}});
    roda(L, L->pJunta, {&L->ac, &L->acc}, {{&L->j, F}}); roda(L, L->pMet, {&L->j}, {{&L->j2, F}});
    auto nlm = [&](Tex &e, Tex &s, float esc, float ec, int raio, bool g) { glProgramUniform1f(L->pNlm, 9, esc); glProgramUniform1i(L->pNlm, 10, raio); glProgramUniform1f(L->pNlm, 11, ec); glProgramUniform1i(L->pNlm, 12, g); roda(L, L->pNlm, {&e, &L->j2, &L->l2}, {{&s, F}}); };
    nlm(L->j2, L->l2, L->r2, .8f, 4, false); nlm(L->j, L->l1, L->r1, 1, 5, true);
    roda(L, L->pFim, {&L->ac, &L->j, &L->l1}, {{&L->x0, F}, {&L->sC, GL_RG8}});
    roda(L, L->pBorda, {&L->x0}, {{&L->xb, F}});
    float mole = std::clamp((L->grao - 1.2f) / 1.6f, 0.f, 1.f), desf = DESF0 + DESF1 * mole; Tex *x = &L->xb; // granulado grande = imagem ampliada = mais desfocada
    if (L->nitidez > 0) for (int i = 0; i < VEZES; i++) { glProgramUniform3f(L->pFoco, 9, desf, NITIDEZ * L->nitidez * (1.f - .3f * pior), FOLGA); roda(L, L->pFoco, {&L->xb, x}, {{&L->ex[i & 1], F}}); x = &L->ex[i & 1]; }
    glProgramUniform1f(L->pSai, 9, VOLTA - .45f * std::clamp((sm - 2.2f) / 2.5f, 0.f, 1.f)); bool comE = L->est > 0 || L->estAlvo > 0; if (!comE) L->estNovo = true;
    L->est += std::clamp(L->estAlvo - L->est, -.12f, .12f); // liga e desliga em ~0,25 s
    if (comE) { if (L->eE.w != w || L->eE.h != h) cria(L->eE, w, h, GL_R16F); roda(L, L->pSai, {x, &L->ac, &L->xb}, {{&L->eE, GL_R16F}}); estudio(L); if (L->ruim) { soltar(L); return false; } }
    else roda(L, L->pSai, {x, &L->ac, &L->xb}, {{&L->sY, GL_R8}}); // muito granulado: devolve menos
    glMemoryBarrier(GL_ALL_BARRIER_BITS); glBindBuffer(GL_PIXEL_PACK_BUFFER, L->pbo); glActiveTexture(GL_TEXTURE0); glBindTexture(GL_TEXTURE_2D, comE ? L->eS.id : L->sY.id); glGetTexImage(GL_TEXTURE_2D, 0, GL_RED, GL_UNSIGNED_BYTE, nullptr); glBindTexture(GL_TEXTURE_2D, comE ? L->eK.id : L->sC.id); glGetTexImage(GL_TEXTURE_2D, 0, GL_RG, GL_UNSIGNED_BYTE, (void *)(size_t(w) * h));
    auto *m = (const unsigned char *)glMapBufferRange(GL_PIXEL_PACK_BUFFER, 0, size_t(w) * h * 3 / 2, GL_MAP_READ_BIT); bool ok = m && glGetError() == GL_NO_ERROR;
    if (ok) { for (int i = 0; i < h; i++) memcpy(Y + size_t(i) * py, m + size_t(i) * w, w); for (int i = 0; i < ch; i++) memcpy(UV + size_t(i) * pc, m + size_t(w) * h + size_t(i) * w, w); } if (m) glUnmapBuffer(GL_PIXEL_PACK_BUFFER); glBindBuffer(GL_PIXEL_PACK_BUFFER, 0);
    if (ok && L->n) { int q = (w / 32) * (h / 32); std::vector<float> r(size_t(q) * 8); glBindBuffer(GL_SHADER_STORAGE_BUFFER, L->ssbo); glGetBufferSubData(GL_SHADER_STORAGE_BUFFER, 0, q * 32, r.data()); aprender(L, r.data(), q); if (comE) medirLuz(L, r.data(), w / 32, h / 32); }
    L->n++; if (!ok) L->ruim = true; soltar(L); return ok;
}
