// Efeito "Estudio" da camera (24/12, pedido: "melhora a imagem, iluminacao, tira o granulado"), depois da limpeza, na placa.
// Separa a imagem em luz (base, filtro guiado rapido: He e Sun, arxiv.org/abs/1505.00996), volume e detalhe fino; mexe na luz sem
// achatar o detalhe e sem levantar o granulado (mesma ideia de Eilertsen 2015, tone mapping de video que conhece o ruido).
#pragma once
static const char *ESTUDIO = R"(
layout(location=20) uniform vec4 lz;  // x: curva das sombras, y: forca (0..1), z: ruido que sobrou (0..1), w: rosto presente (0..1)
layout(location=21) uniform vec4 ro;  // rosto: centro e meio tamanho (0..1 da imagem)
float faixa(float Y){ return (Y*255.0-16.0)/219.0; }
// luz nova de um ponto: base b, luz do rosto l
float tom(float b,float l){ b=clamp(b,0.0,1.0); float t=pow(b,lz.x)*mix(1.0,1.018*b/(b+.018),smoothstep(1.0,.7,lz.x)); t=1.0-pow(1.0-t,1.0+.34*l*lz.w); t*=1.0-.07*(1.0-l)*lz.w; /* preto continua preto */ float s=t*t*(3.0-2.0*t); return mix(t,s,.24); }
float razao(float b,float l){ return clamp((tom(b,l)+.02)/(max(b,0.0)+.02),.6,2.8); }
)";
static const char *S_EPEQ = R"(layout(binding=0) uniform sampler2D y; layout(binding=1) uniform sampler2D c; layout(binding=0) writeonly uniform image2D o;
void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy),m=textureSize(y,0)-1,mc=textureSize(c,0)-1; vec4 s=vec4(0); for(int j=0;j<4;j++) for(int i=0;i<4;i++){ float v=faixa(texelFetch(y,min(p*8+ivec2(i,j)*2,m),0).x); s+=vec4(v,v*v,texelFetch(c,min(p*4+ivec2(i,j),mc),0).xy); } imageStore(o,p,s/16.0); })";
// coeficientes do filtro guiado; z = pele
static const char *S_ECOEF = R"(layout(binding=0) uniform sampler2D q; layout(binding=0) writeonly uniform image2D o;
void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy),m=textureSize(q,0)-1; vec2 s=vec2(0); for(int j=-4;j<=4;j++) for(int i=-4;i<=4;i++) s+=texelFetch(q,clamp(p+ivec2(i,j),ivec2(0),m),0).xy; s/=81.0; float v=max(0.0,s.y-s.x*s.x),a=v/(v+.006);
 vec4 e=texelFetch(q,p,0); vec2 d=(e.zw*255.0-vec2(109,150))/vec2(17,15); float pele=smoothstep(1.7,.6,length(d))*smoothstep(.08,.2,e.x);
 vec2 u=((vec2(p)+.5)/vec2(m+1)-ro.xy)/max(ro.zw,vec2(1e-3)); pele*=mix(.5,smoothstep(2.6,1.3,length(u)),lz.w); imageStore(o,p,vec4(a,(1.0-a)*s.x,pele,0)); })";
// media dos coeficientes; w = luz de frente para o rosto (larga e macia, vinda um pouco de cima)
static const char *S_EMED = R"(layout(binding=0) uniform sampler2D q; layout(binding=0) writeonly uniform image2D o;
void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy),m=textureSize(q,0)-1; vec2 s=vec2(0); float k=0.0,w=0.0; for(int j=-4;j<=4;j++) for(int i=-4;i<=4;i++){ vec4 e=texelFetch(q,clamp(p+ivec2(i,j),ivec2(0),m),0); s+=e.xy; float g=exp(-float(i*i+j*j)*.35); k+=e.z*g; w+=g; }
 vec2 u=((vec2(p)+.5)/vec2(m+1)-ro.xy)/max(ro.zw,vec2(1e-3)); u.y=u.y>0.0?u.y*.62:u.y+.15; imageStore(o,p,vec4(s/81.0,k/w,exp(-dot(u,u)*.12)*(.35+.65*k/w))); })"; // fora da pele a luz e fraca e larga: sem clarao na parede
static const char *S_ELUZ = R"(layout(binding=0) uniform sampler2D y; layout(binding=1) uniform sampler2D ab; layout(binding=0) writeonly uniform image2D o;
void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy),m=textureSize(y,0)-1; vec4 e=texture(ab,(vec2(p)+.5)/vec2(m+1)); float v=faixa(texelFetch(y,p,0).x),b=clamp(e.x*v+e.y,0.0,1.0);
 float s=0.0,w=0.0; for(int j=-3;j<=3;j++) for(int i=-3;i<=3;i++){ float z=faixa(texelFetch(y,clamp(p+ivec2(i,j)*2,ivec2(0),m),0).x),d=(z-v)/.045,g=exp(-d*d*.5-float(i*i+j*j)*.14); s+=z*g; w+=g; } float l=s/w; // sem o detalhe fino
 float r=razao(b,e.w),vol=l-b,fino=v-l,n=lz.z*max(1.0,r); fino*=mix(.25,1.0,smoothstep(.4*n,2.2*n,abs(fino)*r)); // o que esta no nivel do ruido nao sobe junto com a luz
 fino=clamp(fino*mix(1.4,.8,e.z),-.09,.09); vol=vol*mix(1.18,.88,e.z);
 float t=tom(b,e.w)+(vol+fino)*pow(r,.75); if(t>.92) t=.92+.08*(1.0-exp(-(t-.92)/.08)); if(t<.02) t=.02*exp((t-.02)/.02); t=mix(v,t,lz.y);
 float gr=fract(52.9829189*fract(dot(vec2(p),vec2(.06711056,.00583715))))-.5; imageStore(o,p,vec4((clamp(t,-.07,1.09)*219.0+16.0+gr*.9*lz.y)/255.0)); })"; // o pontilhado de meio nivel evita faixas no degrade
static const char *S_ECOR = R"(layout(binding=0) uniform sampler2D c; layout(binding=1) uniform sampler2D ab; layout(binding=2) uniform sampler2D q; layout(binding=0) writeonly uniform image2D o;
void main(){ ivec2 p=ivec2(gl_GlobalInvocationID.xy); vec2 u=(vec2(p)+.5)/vec2(textureSize(c,0)); vec4 e=texture(ab,u); float b=clamp(e.x*texture(q,u).x+e.y,0.0,1.0); vec2 v=texelFetch(c,p,0).xy*255.0-128.0; float s=length(v)/112.0;
 float g=pow(razao(b,e.w),.92)*(1.0+mix(.14,.0,e.z)*smoothstep(.6,.1,s)); g=min(g,2.3); g*=1.0-.25*smoothstep(.85,1.0,tom(b,e.w)); imageStore(o,p,vec4((v*mix(1.0,g,lz.y)+128.0)/255.0,0,0)); })";
