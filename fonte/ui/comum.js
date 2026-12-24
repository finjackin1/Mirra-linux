'use strict';
/* Mirra Central: estado, ícones, peças e comportamento comuns das 3 propostas.
   Cada proposta (A/B/C) só decide o LAYOUT: chama iniciar({nome,w,h,corpo}) e usa os geradores abaixo. */

const IC={
  wifi:'<path d="M4 9a13 13 0 0 1 16 0M7 12.5a8.5 8.5 0 0 1 10 0M10.5 16a3.5 3.5 0 0 1 3 0"/><circle cx="12" cy="19" r="1"/>',
  dados:'<path d="M8 20V5M8 5L5 8M8 5l3 3M16 4v15M16 19l-3-3M16 19l3-3"/>',
  bt:'<path d="M7 7l10 10-5 4V3l5 4L7 17"/>',
  som:'<path d="M4 10v4h3.5L12 18V6L7.5 10z"/><path d="M15.5 9.5a3.5 3.5 0 0 1 0 5M18 7a7 7 0 0 1 0 10"/>',
  vibrar:'<rect x="8" y="4" width="8" height="16" rx="2"/><path d="M4 8v8M20 8v8M1.8 10.5v3M22.2 10.5v3"/>',
  mudo:'<path d="M4 10v4h3.5L12 18V6L7.5 10z"/><path d="M16 9.5l5 5M21 9.5l-5 5"/>',
  dnd:'<path d="M20 14.5A8 8 0 0 1 9.5 4a8 8 0 1 0 10.5 10.5z"/>',
  lanterna:'<path d="M8 3h8l-1 5H9z"/><path d="M9 8l-1 3v9a1.5 1.5 0 0 0 1.5 1.5h5A1.5 1.5 0 0 0 16 20v-9l-1-3"/><path d="M12 13v3"/>',
  rotacao:'<rect x="8" y="6" width="8" height="12" rx="1.5"/><path d="M4.5 10a8 8 0 0 1 3.5-5M4.5 5.5V10H9M19.5 14a8 8 0 0 1-3.5 5M19.5 18.5V14H15"/>',
  aviao:'<path d="M21 15l-8-4.5V5a1 1 0 0 0-2 0v5.5L3 15v2l8-2v3.5L9 20v1.5l3-.8 3 .8V20l-2-1.5V15l8 2z"/>',
  economia:'<rect x="3" y="7" width="16" height="10" rx="2.5"/><path d="M21 10.5v3M11 10v4M9 12h4"/>',
  hotspot:'<circle cx="12" cy="12" r="1.5"/><path d="M8.5 8.5a5 5 0 0 0 0 7M15.5 8.5a5 5 0 0 1 0 7M5.5 5.5a9 9 0 0 0 0 13M18.5 5.5a9 9 0 0 1 0 13"/>',
  acordado:'<path d="M2.5 12S6 5.5 12 5.5 21.5 12 21.5 12 18 18.5 12 18.5 2.5 12 2.5 12z"/><circle cx="12" cy="12" r="3"/>',
  brilho:'<circle cx="12" cy="12" r="4"/><path d="M12 3v2M12 19v2M3 12h2M19 12h2M5.6 5.6l1.4 1.4M17 17l1.4 1.4M18.4 5.6L17 7M7 17l-1.4 1.4"/>',
  armaz:'<path d="M4 9h16v9a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2zM4 9l2-5h12l2 5"/><path d="M8 15h.01M12 15h4"/>',
  ram:'<rect x="3" y="7" width="18" height="9" rx="1.5"/><path d="M7 16v3M11 16v3M15 16v3M7 7V4M11 7V4M15 7V4"/>',
  temp:'<path d="M10 14.5V5a2 2 0 0 1 4 0v9.5a4 4 0 1 1-4 0z"/>',
  sinal:'<path d="M5 19v-3M10 19v-6M15 19v-9M20 19V5"/>',
  tocar:'<path d="M6 16V11a6 6 0 1 1 12 0v5l1.5 1.5h-15z"/><path d="M10 20h4"/>',
  bloquear:'<rect x="5" y="11" width="14" height="9" rx="2"/><path d="M8 11V8a4 4 0 0 1 8 0v3"/>',
  print:'<path d="M4 8V6a2 2 0 0 1 2-2h2M16 4h2a2 2 0 0 1 2 2v2M20 16v2a2 2 0 0 1-2 2h-2M8 20H6a2 2 0 0 1-2-2v-2"/><rect x="8.5" y="8.5" width="7" height="7" rx="1.5"/>',
  enviar:'<path d="M12 16V4M7 9l5-5 5 5"/><path d="M5 15v3a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2v-3"/>',
  x:'<path d="M6 6l12 12M18 6L6 18"/>',
  ajustes:'<path d="M4 7h9M17 7h3M4 17h3M11 17h9"/><circle cx="15" cy="7" r="2"/><circle cx="9" cy="17" r="2"/>',
  dir:'<path d="M9 6l6 6-6 6"/>', esq:'<path d="M15 6l-6 6 6 6"/>', baixo:'<path d="M6 9l6 6 6-6"/>',
  check:'<path d="M5 12.5l4.5 4.5L19 7.5"/>',
  notif:'<path d="M6 16V11a6 6 0 1 1 12 0v5l1.5 1.5h-15z"/><path d="M10 20h4"/>',
  nota:'<path d="M9 18V5.5l10-2v12.5"/><circle cx="6.5" cy="18" r="2.5"/><circle cx="16.5" cy="16" r="2.5"/>',
  espelhar:'<rect x="2.5" y="4.5" width="14" height="10" rx="1.5"/><path d="M6 18.5h7M9.5 14.5v4"/><rect x="15.5" y="8" width="6" height="11.5" rx="1.5"/>',
  cam:'<rect x="3" y="6" width="18" height="13" rx="2.5"/><circle cx="12" cy="12.5" r="3.5"/><path d="M8 6l1.5-2h5L16 6"/>',
  mic:'<rect x="9" y="3" width="6" height="11" rx="3"/><path d="M5.5 11a6.5 6.5 0 0 0 13 0M12 17.5V21"/>',
  ligacao:'<path d="M5 4h4l2 5-2.5 1.5a11 11 0 0 0 5 5L15 13l5 2v4a2 2 0 0 1-2 2A15 15 0 0 1 3 6a2 2 0 0 1 2-2z"/>',
  sms:'<path d="M4 5h16v11H9l-5 4z"/>',
  pc:'<rect x="3" y="4.5" width="18" height="12" rx="2"/><path d="M8 20h8M12 16.5V20"/>',
  cel:'<rect x="6" y="3" width="12" height="18" rx="2.5"/><path d="M10 18h4"/>',
  protege:'<path d="M12 3l7 3v5.5c0 4.5-3 8-7 9.5-4-1.5-7-5-7-9.5V6z"/><path d="M9 12l2.2 2.2L15.5 10"/>',
  seta:'<path d="M5 12h14M13 6l6 6-6 6"/>',
  fone:'<path d="M4 15v-3a8 8 0 0 1 16 0v3"/><rect x="3" y="14" width="4" height="6" rx="1.5"/><rect x="17" y="14" width="4" height="6" rx="1.5"/>',
  rel:'<rect x="7" y="6.5" width="10" height="11" rx="3"/><path d="M9 6.5L10 3h4l1 3.5M9 17.5L10 21h4l1-3.5"/>',
  caixa:'<rect x="6" y="3" width="12" height="18" rx="3"/><circle cx="12" cy="14.5" r="3"/><circle cx="12" cy="7.5" r="1"/>',
  carro:'<path d="M4 15v-3l2-5h12l2 5v3zM4 15v3M20 15v3"/><circle cx="8" cy="13.5" r=".6"/><circle cx="16" cy="13.5" r=".6"/>',
  cadeado:'<rect x="6" y="11" width="12" height="8" rx="2"/><path d="M9 11V9a3 3 0 0 1 6 0v2"/>',
  aviso:'<path d="M12 4l9 16H3z"/><path d="M12 10v4M12 17h.01"/>',
  gira:'<path d="M12 3a9 9 0 1 0 9 9"/>',
  apps:'<rect x="4" y="4" width="6.5" height="6.5" rx="1.5"/><rect x="13.5" y="4" width="6.5" height="6.5" rx="1.5"/><rect x="4" y="13.5" width="6.5" height="6.5" rx="1.5"/><rect x="13.5" y="13.5" width="6.5" height="6.5" rx="1.5"/>',
  desconectado:'<rect x="6" y="3" width="12" height="18" rx="2.5"/><path d="M10 18h4M3 3l18 18"/>'
};
const ICC={
  raio:'<path d="M13 2L5 13.5h6L10 22l8-11.5h-6z"/>',
  play:'<path d="M8 5.2v13.6a1 1 0 0 0 1.53.85l10.9-6.8a1 1 0 0 0 0-1.7L9.53 4.35A1 1 0 0 0 8 5.2z"/>',
  pause:'<rect x="6" y="4.5" width="4" height="15" rx="1.2"/><rect x="14" y="4.5" width="4" height="15" rx="1.2"/>',
  ant:'<path d="M6 5.5a1 1 0 0 1 2 0v13a1 1 0 0 1-2 0zM18.5 6.1v11.8a1 1 0 0 1-1.55.83l-8.4-5.9a1 1 0 0 1 0-1.66l8.4-5.9a1 1 0 0 1 1.55.83z"/>',
  prox:'<path d="M18 5.5a1 1 0 0 0-2 0v13a1 1 0 0 0 2 0zM5.5 6.1v11.8a1 1 0 0 0 1.55.83l8.4-5.9a1 1 0 0 0 0-1.66l-8.4-5.9A1 1 0 0 0 5.5 6.1z"/>'
};
/* Ícones do Windows 11: fonte Segoe Fluent Icons (vem com o Windows). Códigos da tabela oficial da Microsoft
   (learn.microsoft.com/windows/apps/design/style/segoe-fluent-icons-font). Sem equivalente: fica o desenho em SVG. */
const GLIFO={wifi:'e701',dados:'ec05',bt:'e702',som:'e767',vibrar:'e877',mudo:'e74f',dnd:'e708',lanterna:'e754',rotacao:'e755',
  aviao:'e709',economia:'e8be',hotspot:'ec44',acordado:'e890',brilho:'e706',armaz:'eda2',ram:'e9f5',sinal:'e870',tocar:'ea8f',
  bloquear:'e72e',print:'f407',enviar:'e898',x:'e711',ajustes:'e713',dir:'e76c',esq:'e72b',baixo:'e70d',check:'e73e',
  notif:'e7e7',nota:'ec4f',espelhar:'f117',cam:'e8b8',mic:'e720',ligacao:'e717',sms:'e8bd',pc:'e7f4',cel:'e8ea',protege:'ea18',
  seta:'e72a',fone:'e7f6',rel:'e917',caixa:'e7f5',carro:'e804',cadeado:'e72e',aviso:'e7ba',apps:'e71d',
  play:'e768',pause:'e769',ant:'e892',prox:'e893',qr:'ed14',mais:'e710'};
const glifo=(n,s,cl='')=>`<i class="g ic${cl}" style="--s:${s}px" aria-hidden="true">&#x${GLIFO[n]};</i>`;
const ic=(n,s=20)=>GLIFO[n]?glifo(n,s):`<svg class="ic" width="${s}" height="${s}" viewBox="0 0 24 24" aria-hidden="true">${IC[n]||''}</svg>`;
const icf=(n,s=20)=>GLIFO[n]?glifo(n,s,' cheio'):`<svg class="ic cheio" width="${s}" height="${s}" viewBox="0 0 24 24" aria-hidden="true">${ICC[n]||''}</svg>`;
/* bateria do Windows (Battery0..10 / BatteryCharging0..9) com a cor de estado das baterias coloridas do Windows 11 */
function bateriaWin(nivel,carregando,economia){
  const d=Math.max(0,Math.min(10,Math.round(nivel/10)));
  const cod=carregando?(d>=9?'e83e':(0xe85a+d).toString(16)):(d===10?'e83f':(0xe850+d).toString(16));
  const cl=carregando?' ok':nivel<15?' critico':economia?' atencao':'';
  return `<i class="g${cl}" aria-hidden="true">&#x${cod};</i>`;
}
/* bateria com o número dentro (como o iOS 16.1: o preenchimento segue a carga, número alto e grosso;
   o número troca de cor onde passa por cima do preenchimento, para ler em qualquer nível) */
let bnId=0;
function bateriaNum(nivel,carregando,economia){
  const u=++bnId;
  const n=Math.max(0,Math.min(100,Math.round(nivel))),fw=(25*n/100).toFixed(2);
  const cl=carregando?' ok':n<15?' critico':economia?' atencao':'';
  const t=`<text x="12.5" y="9.9" text-anchor="middle">${n}</text>`;
  return `<svg class="batn${cl}${carregando?' carr':''}" viewBox="0 0 ${carregando?35:28} 13" aria-hidden="true">
<defs><clipPath id="bn-corpo${u}"><rect width="25" height="13" rx="4"/></clipPath><clipPath id="bn-cheio${u}"><rect width="${fw}" height="13"/></clipPath><clipPath id="bn-vazio${u}"><rect x="${fw}" width="25" height="13"/></clipPath></defs>
<rect class="bn-fundo" width="25" height="13" rx="4"/><rect class="bn-ponta" x="26" y="4.5" width="1.6" height="4" rx=".8"/>
<rect class="bn-f" width="${fw}" height="13" clip-path="url(#bn-corpo${u})"/>
<g class="bn-t1" clip-path="url(#bn-vazio${u})">${t}</g><g class="bn-t2" clip-path="url(#bn-cheio${u})">${t}</g>
${carregando?'<path class="bn-raio" d="M32.6 1.5 29.4 7h2.3l-.9 4.5 3.4-5.9h-2.3z"/>':''}</svg>`;
}
const D=(t,d)=>`data-d="${t}${d?'|'+d:''}"`;
const esc=t=>String(t??'').replace(/[&<>"]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));

/* ===== estado do protótipo ===== */
const MODOS=['Normal','Vibrar','Silencioso'];
const APPCOR={WhatsApp:'#25D366',Instagram:'#E1306C',Spotify:'#1DB954',Chrome:'#4285F4',YouTube:'#FF0000',Gmail:'#EA4335',Telegram:'#2AABEE',Maps:'#34A853'};
const S={
  conectado:true,conectando:false,bat:87,carregando:false,via:'wifi',nome:'Galaxy S26 Ultra',temp:31,
  rede:'Casa-5G',
  t:{wifi:1,dados:0,bt:1,som:0,dnd:0,lanterna:0,rotacao:1,aviao:0,economia:0,hotspot:0,acordado:0},
  brilho:62,volume:40,
  m:{notif:1,players:1,espelhar:0,somCelPc:0,webcam:0,mic:0,ligacoes:0,sms:1,playerPcCel:1,somPcCel:0,protegerBat:0,avisosBat:1},
  tocando:false,
  apps:['WhatsApp','Spotify'],
  recentes:['Instagram','Chrome','YouTube','Gmail','Telegram'],
  player:{app:'Spotify',ti:'Blinding Lights',ar:'The Weeknd',dur:200,pos:64,st:1},
  redes:[{n:'Casa-5G',s:3,l:1},{n:'Casa-2G',s:2,l:1},{n:'Padaria Free',s:1,l:0},{n:'Vizinho 301',s:2,l:1}],
  bts:[{n:'Galaxy Buds3 Pro',c:1,b:'82%',i:'fone'},{n:'Relógio Watch8',c:1,b:'64%',i:'rel'},{n:'JBL Flip 6',c:0,i:'caixa'},{n:'Carro',c:0,i:'carro'}]
};
const TILES={
  wifi:{n:'Wi-Fi',i:'wifi',seta:'redes',sub:()=>S.t.wifi?S.rede:'Desligado',d:'Liga ou desliga o Wi-Fi do celular'},
  dados:{n:'Dados móveis',i:'dados',sub:()=>S.t.dados?'Vivo 5G':'Desligado',d:'Liga ou desliga a internet móvel'},
  bt:{n:'Bluetooth',i:'bt',seta:'aparelhos',sub:()=>S.t.bt?S.bts.filter(x=>x.c).length+' conectados':'Desligado',d:'Liga ou desliga o Bluetooth do celular'},
  som:{n:'Som',i:()=>['som','vibrar','mudo'][S.t.som],cycle:3,on:()=>S.t.som!==0,sub:()=>MODOS[S.t.som],d:'Cada clique alterna: som, vibrar, silencioso'},
  dnd:{n:'Não perturbe',i:'dnd',sub:()=>S.t.dnd?'Ligado':'Desligado',d:'Silencia chamadas e avisos'},
  lanterna:{n:'Lanterna',i:'lanterna',seta:'lanterna',sub:()=>S.t.lanterna?(S.lanternaMax>1&&S.lanternaNivel?'Nível '+S.lanternaNivel:'Acesa'):'Apagada',d:'Acende a lanterna do celular'},
  rotacao:{n:'Girar tela',i:'rotacao',sub:()=>S.t.rotacao?'Automática':'Retrato',d:'Gira a tela junto com o celular'},
  aviao:{n:'Modo avião',i:'aviao',sub:()=>S.t.aviao?'Ligado':'Desligado',d:'Corta Wi-Fi, dados e Bluetooth'},
  economia:{n:'Economia de bateria',i:'economia',seta:'economia',sub:()=>S.t.economia?'Ligada':'Desligada',d:'Reduz o desempenho para durar mais'},
  hotspot:{n:'Ponto de acesso',i:'hotspot',sub:()=>S.t.hotspot?'O PC se conecta sozinho':'Desligado',d:'Liga o roteador do celular e conecta o PC nele'},
  acordado:{n:'Manter acordado',nc:'Tela ligada',i:'acordado',sub:()=>S.t.acordado?'Tela não apaga':'Desligado',d:'A tela do celular não apaga enquanto o Mirra estiver conectado'}
};
const ROWS={
  notif:{n:'Notificações no PC',d:'Avisos do celular no PC',i:'notif',t:'Mostra e responde os avisos do celular no canto da tela'},
  players:{n:'Players do celular no PC',d:'Aparecem no controle de mídia',i:'nota',t:'Cada player do celular vira um player do PC'},
  espelhar:{n:'Espelhar a tela',d:'Abre a tela do celular numa janela',i:'espelhar',t:'Mostra a tela inteira do celular no PC (os apps em janela continuam)'},
  somCelPc:{n:'Só o áudio do celular no PC',d:'Sem mostrar a tela',i:'som',t:'O som do celular sai nas caixas do PC'},
  webcam:{n:'Câmera como webcam',d:'Aparece como câmera no PC',i:'cam',t:'Usa a câmera do celular nos programas do PC'},
  mic:{n:'Microfone do celular no PC',d:'Aparece como microfone no PC',i:'mic',t:'Usa o microfone do celular nos programas do PC'},
  ligacoes:{n:'Ligações no PC',d:'Atender e discar pelo PC',i:'ligacao',t:'Atende e faz ligações usando o microfone e as caixas do PC'},
  sms:{n:'SMS no PC',d:'Ler e responder mensagens',i:'sms',t:'Mostra e responde SMS pelo PC'},
  playerPcCel:{n:'Player do PC no celular',d:'Card de mídia do Android',i:'nota',t:'O player principal do PC aparece como card de mídia no celular'},
  somPcCel:{n:'Áudio do PC no celular',d:'O som do PC toca no celular',i:'som',t:'O som do PC sai no alto-falante ou no fone do celular'},
  protegerBat:{n:'Proteger a bateria',d:'Para de carregar em 80%',i:'protege',t:'Evita desgaste: o celular para de carregar em 80%'},
  avisosBat:{n:'Avisar no PC',d:'Bateria em 100% e abaixo de 15%',i:'aviso',t:'Aviso no PC quando carregar tudo ou ficar quase sem bateria'}
};
const INFO={
  arm:{n:'Armazenamento',i:'armaz',txt:'412 de 512 GB',p:80,av:1,t:'Espaço usado no celular'},
  ram:{n:'Memória RAM',i:'ram',txt:'7,2 de 12 GB',p:60,t:'Memória em uso no celular'},
  temp:{n:'Temperatura da bateria',i:'temp',txt:()=>S.temp+' °C',t:'Temperatura da bateria do celular'},
  sinal:{n:'Sinal',i:'sinal',txt:'Vivo 5G · ótimo',t:'Sinal da rede móvel'}
};
const ACOES={
  espelhar:{n:'Espelhar',i:'espelhar',t:'Espelhar a tela do celular|A tela inteira numa janela do PC (Alt+Shift+E). Clique direito: opções'},
  achar:{n:'Achar celular',alt:'Parar de tocar',i:'tocar',t:'Tocar o celular para achar|Toca alto, mesmo no silencioso'},
  trava:{n:'Bloquear',i:'bloquear',t:'Bloquear a tela do celular'},
  print:{n:'Capturar tela',i:'print',t:'Print do celular|Copia a tela do celular para a área de transferência do PC'},
  arquivo:{n:'Enviar arquivo',i:'enviar',t:'Enviar arquivo ao celular|Escolha ou solte um arquivo'}
};

/* ===== ícone da bandeja (número recortado; ver GOSTOS 12/out) ===== */
let _mk=0;
function iconeBandeja(e,px=20){
  const id='m'+(++_mk);
  if(!e.conectado){
    return `<svg class="marca" width="${px}" height="${px}" viewBox="0 0 32 32"><defs><mask id="${id}"><rect width="32" height="32" fill="#fff"/><text x="16" y="22.4" text-anchor="middle" font-family="Segoe UI,sans-serif" font-weight="800" font-size="17" fill="#000">M</text></mask></defs><rect x="3" y="3" width="26" height="26" rx="7" fill="#38BDF8" mask="url(#${id})"/></svg>`;
  }
  const b=Math.max(1,Math.min(100,Math.round(e.bat)));
  const cor=e.carregando?'#34D399':b<15?'#F87171':'#F1F5F9';
  const txt=String(b),fs=txt.length>=3?9.4:13.5;
  const w=25*b/100;
  const raio=e.carregando?`<path transform="translate(17.2 0.4) scale(.55)" d="M13 2L5 13.5h6L10 22l8-11.5h-6z" fill="${cor}"/>`:'';
  return `<svg width="${px}" height="${px}" viewBox="0 0 32 32"><defs><mask id="${id}"><rect width="32" height="32" fill="#fff"/><text x="14.5" y="24.6" text-anchor="middle" font-family="Segoe UI,sans-serif" font-weight="800" font-size="${fs}" fill="#000">${txt}</text></mask><clipPath id="${id}c"><rect x="2" y="13" width="25" height="14" rx="3.5"/></clipPath></defs><g mask="url(#${id})"><rect x="2" y="13" width="25" height="14" rx="3.5" fill="${cor}" opacity=".5"/><rect x="2" y="13" width="${w}" height="14" fill="${cor}" clip-path="url(#${id}c)"/><rect x="28" y="17" width="2.6" height="6" rx="1" fill="${cor}" opacity="${b>=99?1:.5}"/>${raio}</g></svg>`;
}

/* ===== geradores de peças ===== */
function tileHTML(id,v){
  const T=TILES[id];
  const SD={redes:['Abre a lista de redes Wi-Fi','a lista'],aparelhos:['Abre a lista de aparelhos Bluetooth','a lista'],lanterna:['Abre os níveis da lanterna','os níveis'],economia:['Abre os limites extras da economia','os limites extras']}[T.seta]||['',''];
  const seta=T.seta?`<button class="seta" data-seta="${T.seta}" ${D(T.n+': escolher',SD[0])} aria-label="Escolher ${T.n}">${ic('dir',16)}</button>`:'';
  const ico='<span class="tl-ic"></span>';
  const corpo=v==='q'?`${ico}<span class="tl-n corta">${T.nc||T.n}</span><i class="tl-s"></i>`
    :v==='pq'?ico
    :v==='gr'?`${ico}<span class="tl-tx"><b>${T.n}</b><i class="tl-s"></i></span>`
    :`${ico}<span class="tl-tx"><b>${T.n}</b><i class="tl-s"></i></span>`;
  return `<div class="tl ${v}" role="switch" tabindex="0" aria-label="${T.n}" data-k="t" data-id="${id}" data-tile="${id}" ${D(T.n,T.d+(T.seta?" · segure para ver "+SD[1]:""))}>${corpo}${seta}</div>`;
}
function sliderHTML(id,v){
  const n=id==='brilho'?'Brilho do celular':'Volume do celular';
  return `<div class="sl ${v}" role="slider" tabindex="0" aria-label="${n}" aria-valuemin="0" aria-valuemax="100" data-k="sl" data-id="${id}" ${D(n,'Arraste, ou use as setas do teclado')}><span class="sl-i">${ic(id==='brilho'?'brilho':'som',v==='fino'?20:22)}</span><span class="sl-tr"><span class="sl-f"></span><span class="sl-b"></span></span><span class="sl-v"></span></div>`;
}
function infoHTML(id,v){
  const I=INFO[id];
  const barra=I.p!=null?`<div class="bar${I.av?' av':''}"><i style="--p:${I.p}"></i></div>`:'';
  if(v==='so'||I.p==null) return `<div class="inf so" ${D(I.n,I.t)}>${ic(I.i,16)}<span>${I.n.replace('Temperatura da bateria','Bateria').replace('Memória RAM','RAM')}</span><span class="v" data-k="info" data-id="${id}">${typeof I.txt==='function'?I.txt():I.txt}</span></div>`;
  return `<div class="inf" ${D(I.n,I.t)}><div class="l1">${ic(I.i,16)}<span>${I.n}</span><span class="v">${I.txt}</span></div>${barra}</div>`;
}
function linhaHTML(id){
  const R=ROWS[id];
  return `<div class="linha lc" role="switch" tabindex="0" aria-label="${R.n}" data-k="m" data-id="${id}" data-chave="${id}" ${D(R.n,R.t)}><div class="esq">${ic(R.i,18).replace(/class="(g )?ic"/,'class="$1ic ic-l"')}<div class="tx"><div class="tit-l corta">${R.n}</div><div class="sub-l corta">${R.d}</div></div></div><span class="chave"></span></div>`;
}
function acaoHTML(id){
  const A=ACOES[id];
  return `<button class="ac" data-acao="${id}" ${D(...A.t.split('|'))} aria-label="${A.n}">${ic(A.i,20)}<span class="ac-n">${A.n}</span></button>`;
}
function playerHTML(v=''){
  return `<div class="pl ${v}" data-pl-card><div class="fundo"></div><div class="vel"></div><div class="cont">
    <button class="fechar" data-pl="fechar" ${D('Fechar o player','Para o player e some até tocar de novo')} aria-label="Fechar o player">${ic('x',14)}</button>
    <div class="topo"><div class="capa"></div><div class="info"><div class="app corta" data-k="pl-app"></div><div class="ti corta" data-k="pl-ti"></div><div class="ar corta" data-k="pl-ar"></div></div></div>
    <div class="tempo"><span data-k="pl-t0">0:00</span><div class="tr" data-pl-tr ${D('Posição','Arraste para mudar')}><div class="f"><div class="c" data-k="pl-c"></div></div></div><span data-k="pl-t1">0:00</span></div>
    <div class="ctl"><button class="bt" data-pl="ant" ${D('Anterior')} aria-label="Anterior">${icf('ant')}</button><button class="bt pp" data-pl="pp" ${D('Tocar ou pausar')} aria-label="Tocar ou pausar"><span data-k="pl-pp"></span></button><button class="bt" data-pl="prox" ${D('Próxima')} aria-label="Próxima">${icf('prox')}</button></div></div></div>`;
}
function cabHTML(){
  return `<div class="cab-c"><div class="nm"><div class="bat" data-k="cab-bat"></div><b class="corta" data-k="cab-nome"></b><span class="corta" data-k="cab-sub"></span></div><button class="ibtn" data-acao="ajustes" ${D('Ajustes do Mirra','Abre a janela de ajustes')} aria-label="Ajustes do Mirra">${ic('ajustes',20)}</button></div>`;
}
function abertosHTML(){return `<div class="abertos" data-lista="abertos"></div><div class="vazio" data-vazio="abertos">Nenhum app aberto.</div>`;}
function recentesHTML(){return `<div data-lista="recentes"></div>`;}
function soltaHTML(){return `<button class="solta" data-acao="arquivo" ${D('Enviar arquivo ao celular','Escolha ou solte um arquivo aqui')}>${ic('enviar',22)}<div><b>Enviar arquivo ao celular</b><span>Escolha ou solte um arquivo aqui</span></div></button>`;}

/* ===== sincronização (só muda o que mudou; nunca redesenha a tela) ===== */
const def=(el,k,v)=>{if(el.dataset[k]!==String(v)){el.dataset[k]=String(v);return true}return false};
const txt=(el,v)=>{if(el&&el.textContent!==v)el.textContent=v};
function tileOn(id){const T=TILES[id];return T.on?T.on():!!S.t[id]}
function pintarTudo(){
  const raiz=document.getElementById('desk');
  raiz.querySelectorAll('[data-k]').forEach(el=>{
    const k=el.dataset.k,id=el.dataset.id;
    if(k==='t'){
      const T=TILES[id],on=tileOn(id);
      el.classList.toggle('on',on);el.setAttribute('aria-checked',on);
      const ico=el.querySelector('.tl-ic'),n=typeof T.i==='function'?T.i():T.i;
      const sz=el.classList.contains('q')?24:el.classList.contains('pq')?24:20;
      if(def(ico,'i',n+sz))ico.innerHTML=ic(n,sz);
      const s=el.querySelector('.tl-s');if(s)txt(s,T.sub());
    }else if(k==='m'){
      const on=!!S.m[id];el.classList.toggle('on',on);el.setAttribute('aria-checked',on);
      const c=el.querySelector('.chave');if(c)c.classList.toggle('on',on);
    }else if(k==='sl'){
      const v=S[id];el.style.setProperty('--p',v);el.setAttribute('aria-valuenow',v);txt(el.querySelector('.sl-v'),v+'%');
    }else if(k==='info'){
      const x=INFO[id].txt;txt(el,typeof x==='function'?x():x);
    }else if(k==='cab-bat'){
      const h=iconeBandeja(S,30);if(def(el,'h',h))el.innerHTML=h;
    }else if(k==='cab-nome'){txt(el,S.nome);
    }else if(k==='cab-sub'){
      const baixa=S.bat<15&&!S.carregando;
      const h=`${S.bat}%${S.carregando?' · <em>carregando</em>':baixa?' · <em class="baixa">bateria baixa</em>':''} · ${S.temp} °C`;
      if(el.dataset.h!==h){el.dataset.h=h;el.innerHTML=h}
    }else if(k==='chave-t'){
      el.classList.toggle('on',!!S.t[id]);el.setAttribute('aria-checked',!!S.t[id]);
    }
  });
  pintarPlayer();
  pintarApps();
  // ações
  raiz.querySelectorAll('[data-acao="achar"]').forEach(b=>{b.classList.toggle('on',S.tocando);txt(b.querySelector('.ac-n'),S.tocando?ACOES.achar.alt:ACOES.achar.n)});
  // cortina
  const c=document.querySelector('.cortina');
  if(c){
    c.classList.toggle('on',!S.conectado);
    const b=c.querySelector('[data-conectar]');
    b.innerHTML=S.conectando?`<span class="gira">${ic('gira',16)}</span>Conectando…`:'Conectar';
    b.disabled=S.conectando;
  }
  // bandeja
  const bj=document.getElementById('bandeja');
  const h=iconeBandeja(S,20)+(S.conectando?'c':'');
  if(def(bj,'h',h)){bj.innerHTML=iconeBandeja(S,20);bj.firstChild.classList.add('novo')}
  bj.classList.toggle('espera',S.conectando);
  const n=S.apps.length;
  bj.dataset.d=S.conectado?`Mirra|${S.bat}%${S.carregando?' · carregando':''}${n?' · '+n+(n>1?' apps abertos':' app aberto'):''}`
    :S.conectando?'Mirra|Conectando…':'Mirra|Desconectado. Clique para conectar';
  bj.setAttribute('aria-label',bj.dataset.d.replace('|',': '));
  // faixa de ícones e barra de simulação
  const bs=document.querySelector('[data-sim-bat]');if(bs){txt(document.querySelector('[data-sim-bat-v]'),S.bat+'%')}
  document.querySelectorAll('[data-sim-con]').forEach(b=>b.classList.toggle('sel',(b.dataset.simCon==='1')===S.conectado));
  document.querySelectorAll('[data-sim-via]').forEach(b=>b.classList.toggle('sel',b.dataset.simVia===S.via));
  const car=document.querySelector('[data-sim-car]');if(car)car.classList.toggle('on',S.carregando);
}

function fmt(s){s=Math.max(0,Math.floor(s));return Math.floor(s/60)+':'+String(s%60).padStart(2,'0')}
function pintarPlayer(){
  document.querySelectorAll('[data-pl-card]').forEach(card=>{
    const P=S.player;
    if(!P){if(!card.classList.contains('sai')){card.classList.add('sai');setTimeout(()=>{card.style.display='none'},200)}return}
    card.style.display='';card.classList.remove('sai');
    const q=s=>card.querySelector(`[data-k="${s}"]`);
    txt(q('pl-app'),P.app);txt(q('pl-ti'),P.ti);txt(q('pl-ar'),P.ar);
    txt(q('pl-t0'),fmt(P.pos));txt(q('pl-t1'),fmt(P.dur));
    q('pl-c').style.setProperty('--p',100*P.pos/P.dur);
    const pp=q('pl-pp'),h=icf(P.st===1?'pause':'play',20);
    if(def(pp,'h',h))pp.innerHTML=h;
    card.style.setProperty('--capa','linear-gradient(135deg,#1DB954,#0b3d2a 55%,#0d1b2a)');
  });
}
// P.st: 1 = tocando, 0 = pausado
function pintarApps(){
  document.querySelectorAll('[data-lista="abertos"]').forEach(cont=>{
    sincLista(cont,S.apps,a=>{
      const el=document.createElement('div');
      el.className='app-pil aberto';el.dataset.key=a;el.setAttribute('data-d',`${a}|Aberto numa janela do PC`);
      el.innerHTML=`<span class="app-ic" style="background:${APPCOR[a]||'#64748B'}">${a[0]}<span class="vivo"></span></span><span>${a}</span><button class="pil-x" data-fecha-app="${a}" ${D('Fechar '+a,'Fecha a janela e o app no celular')} aria-label="Fechar ${a}">${ic('x',14)}</button>`;
      return el;
    });
  });
  document.querySelectorAll('[data-vazio="abertos"]').forEach(v=>{v.style.display=S.apps.length?'none':''});
  document.querySelectorAll('[data-lista="recentes"]').forEach(cont=>{
    sincLista(cont,S.recentes.filter(a=>!S.apps.includes(a)),a=>{
      const el=document.createElement('button');
      el.className='rec';el.dataset.key=a;el.dataset.abreApp=a;el.setAttribute('data-d',`${a}|Abrir numa janela do PC`);
      el.innerHTML=`<span class="app-ic" style="background:${APPCOR[a]||'#64748B'}">${a[0]}</span><span class="t">${a}</span><span class="q">Abrir</span>`;
      return el;
    });
  });
}
function sincLista(cont,chaves,criar){
  const atuais=[...cont.children].filter(e=>e.dataset.key&&!e.classList.contains('sai'));
  const set=new Set(chaves);
  atuais.forEach(e=>{if(!set.has(e.dataset.key)){e.classList.add('sai');setTimeout(()=>e.remove(),190)}});
  chaves.forEach(k=>{if(!atuais.some(e=>e.dataset.key===k)){const el=criar(k);if(cont.dataset.pronto)el.classList.add('novo');cont.appendChild(el)}});
  cont.dataset.pronto='1';
}

/* ===== comportamento ===== */
let CFG=null,painel=null;
function toast(msg,icone='check'){
  if(!painel)return;
  painel.querySelectorAll('.avisinho').forEach(x=>x.remove());
  const t=document.createElement('div');t.className='avisinho';t.innerHTML=ic(icone,16)+esc(msg);painel.appendChild(t);
  setTimeout(()=>{t.classList.add('sai');setTimeout(()=>t.remove(),190)},2000);
}
function risco(id,novo){
  const t=S.t,via=S.via;
  if(id==='wifi'&&!novo&&via==='wifi')return t.dados
    ?{t:'Desligar o Wi-Fi?',m:'O Mirra continua pela internet móvel (4G/5G) e passa a gastar dados do seu plano.',b:'Desligar o Wi-Fi',novoVia:'internet'}
    :{t:'Desligar o Wi-Fi?',m:'Os dados móveis estão desligados: o celular fica sem internet e o Mirra perde a conexão. Para voltar, use o cabo.',b:'Desligar mesmo',perde:1};
  if(id==='dados'&&!novo&&via==='internet')return{t:'Desligar os dados móveis?',m:'O Mirra está conectado só pela internet móvel. Se desligar, perde a conexão e só volta pelo cabo ou pelo Wi-Fi.',b:'Desligar mesmo',perde:1};
  if(id==='aviao'&&novo&&via!=='cabo')return{t:'Ligar o modo avião?',m:'O modo avião corta Wi-Fi e dados: o Mirra perde a conexão. Só volta pelo cabo.',b:'Ligar mesmo',perde:1};
  return null;
}
function aplicar(id,r){
  if(TILES[id].cycle){S.t[id]=(S.t[id]+1)%TILES[id].cycle;pintarTudo();return}
  const novo=!S.t[id];S.t[id]=novo?1:0;
  if(id==='aviao'){if(novo){S.t.wifi=0;S.t.dados=0;S.t.bt=0;S.t.hotspot=0}else{S.t.wifi=1;S.t.dados=1}}
  if(id==='wifi'&&novo&&S.t.aviao)S.t.aviao=0;
  if(r&&r.novoVia)S.via=r.novoVia;
  if(r&&r.perde)desconectar(true);
  pintarTudo();
}
function alternar(id){
  const novo=TILES[id].cycle?true:!S.t[id];
  const r=risco(id,novo);
  if(r){guarda(r,()=>aplicar(id,r));return}
  aplicar(id);
}
function guarda(r,ok){
  const v=document.createElement('div');v.className='guarda-v';
  const g=document.createElement('div');g.className='guarda';g.setAttribute('role','alertdialog');
  g.innerHTML=`<h4>${ic('aviso',18)}${r.t}</h4><p>${r.m}</p><div class="bs"><button class="btn" data-g="n">Cancelar</button><button class="btn ${r.perde?'perigo':'pri'}" data-g="s">${r.b}</button></div>`;
  painel.append(v,g);
  const fim=()=>{v.remove();g.remove()};
  v.onclick=fim;g.querySelector('[data-g=n]').onclick=fim;g.querySelector('[data-g=s]').onclick=()=>{fim();ok()};
  g.querySelector('[data-g=n]').focus();
}
function conectar(){
  if(S.conectando)return;
  S.conectando=true;pintarTudo();
  setTimeout(()=>{S.conectando=false;S.conectado=true;S.via=S.t.aviao?'cabo':S.t.wifi?'wifi':S.t.dados?'internet':'cabo';pintarTudo()},900);
}
function desconectar(perdeu){
  S.conectado=false;S.conectando=false;S.tocando=false;S.apps=[];pintarTudo();
  if(perdeu)toast('Conexão perdida','aviso');
}
function ligaBandeja(){if(S.conectado||S.conectando)desconectar();else conectar()}

function abrirSub(tipo){
  if(!painel||painel.querySelector('.sub'))return;
  const s=document.createElement('div');s.className='sub';
  const wifi=tipo==='redes';
  s.innerHTML=`<div class="sub-cab"><button class="ibtn" data-sub-volta ${D('Voltar')} aria-label="Voltar">${ic('esq',20)}</button><span class="sub-t">${wifi?'Wi-Fi':'Bluetooth'}</span><span class="chave" role="switch" tabindex="0" data-k="chave-t" data-id="${wifi?'wifi':'bt'}" data-chave-t="${wifi?'wifi':'bt'}" ${D(wifi?'Wi-Fi':'Bluetooth','Liga ou desliga')}></span></div><div class="sub-lista"></div><div class="sub-rod">${wifi?'Redes salvas no celular. Escolher uma troca a rede do celular.':'Aparelhos já pareados com o celular.'}</div>`;
  painel.appendChild(s);
  s.dataset.tipo=tipo;
  desenharSub(s);pintarTudo();
  s.querySelector('[data-sub-volta]').focus();
}
function desenharSub(s){
  const wifi=s.dataset.tipo==='redes',L=s.querySelector('.sub-lista');
  const liga=wifi?S.t.wifi:S.t.bt;
  if(!liga){L.innerHTML=`<div class="sub-msg">${wifi?'Wi-Fi':'Bluetooth'} desligado.</div>`;return}
  if(wifi){
    L.innerHTML=S.redes.map((r,i)=>`<button class="item-l${r.n===S.rede?' on':''}" data-rede="${i}" ${D(r.n,r.n===S.rede?'Conectado':'Conectar a esta rede')}><span class="ii">${ic('wifi',18)}</span><span class="it"><b>${r.n}</b><span>${r.n===S.rede?'Conectado':r.l?'Salva':'Aberta'}</span></span>${r.l?`<span class="cad">${ic('cadeado',14)}</span>`:''}</button>`).join('');
  }else{
    L.innerHTML=S.bts.map((b,i)=>`<button class="item-l${b.c?' on':''}" data-bt="${i}" ${D(b.n,b.c?'Clique para desconectar':'Clique para conectar')}><span class="ii">${ic(b.i,18)}</span><span class="it"><b>${b.n}</b><span>${b.c?'Conectado'+(b.b?' · bateria '+b.b:''):'Pareado'}</span></span></button>`).join('');
  }
}
function fechaSub(){
  const s=painel&&painel.querySelector('.sub');if(!s||s.classList.contains('sai'))return false;
  s.classList.add('sai');setTimeout(()=>s.remove(),170);return true;
}
function girar(btn,fn){
  const sp=btn.querySelector('.ii');const velho=sp.innerHTML;
  sp.innerHTML=`<span class="gira">${ic('gira',18)}</span>`;
  setTimeout(()=>{fn();const s=btn.closest('.sub');if(s)desenharSub(s);pintarTudo()},650);
}

function acao(id){
  if(id==='achar'){S.tocando=!S.tocando;pintarTudo();toast(S.tocando?'O celular está tocando':'Parou de tocar','tocar');return}
  if(id==='trava'){toast('Tela do celular bloqueada','bloquear');return}
  if(id==='print'){toast('Print copiado para a área de transferência','print');return}
  if(id==='arquivo'){toast('Escolha ou solte um arquivo (protótipo)','enviar');return}
  if(id==='ajustes'){toast('Abre a janela de ajustes do Mirra','ajustes')}
}
function ctrlPlayer(a){
  const P=S.player;if(!P&&a!=='nada')return;
  if(a==='fechar'){S.player=null;pintarTudo();return}
  if(a==='pp'){P.st=P.st===1?0:1;pintarTudo();return}
  if(a==='ant'){P.pos=0;pintarTudo();return}
  if(a==='prox'){P.ti=P.ti==='Blinding Lights'?'Save Your Tears':'Blinding Lights';P.pos=0;P.dur=P.ti==='Blinding Lights'?200:215;pintarTudo()}
}

/* ===== área de trabalho + painel ===== */
function montarDesk(){
  const d=document.getElementById('desk');
  d.insertAdjacentHTML('beforeend',`
  <div id="demo"><b>${CFG.nome}</b><span class="sep"></span><span>Simular</span>
    <div class="seg"><button data-sim-con="1">Conectado</button><button data-sim-con="0">Desconectado</button></div>
    <label style="display:flex;align-items:center;gap:6px">Bateria <input type="range" min="1" max="100" value="${S.bat}" data-sim-bat aria-label="Bateria do celular"><span class="val" data-sim-bat-v></span></label>
    <label style="display:flex;align-items:center;gap:6px;cursor:pointer">Carregando <span class="chave" role="switch" tabindex="0" data-sim-car></span></label>
    <span class="sep"></span><span>Caminho</span>
    <div class="seg"><button data-sim-via="cabo">Cabo</button><button data-sim-via="wifi">Wi-Fi</button><button data-sim-via="internet">Internet</button></div>
    <button class="btn" data-sim-player>Tocar música</button></div>
  <div id="icones"><div class="t">Ícone na bandeja</div><div class="l"></div><div style="margin-top:10px;line-height:15px;color:var(--t3)">Na bandeja (canto de baixo):<br><b style="color:var(--t2);font-weight:600">clique</b> = conecta ou desconecta<br><b style="color:var(--t2);font-weight:600">botão direito</b> = abre a Central</div></div>
  <div id="tarefas"><div class="centro"><i></i><i></i><i></i><i></i></div>
    <div class="dir"><span class="fake">${ic('baixo',14).replace('M6 9l6 6 6-6','M6 15l6-6 6 6')}</span><button id="bandeja" aria-haspopup="menu" aria-label="Mirra"></button><span class="fake">${ic('wifi',16)}</span><span class="fake">${ic('som',16)}</span><span class="relogio">14:32<br>02/12/2026</span></div></div>`);
  const est=[['Desconectado',{conectado:false}],['Conectado',{conectado:true,bat:87}],['Carregando',{conectado:true,bat:87,carregando:true}],['Quase vazia',{conectado:true,bat:12}]];
  d.querySelector('#icones .l').innerHTML=est.map(([n,e])=>`<div><span class="f">${iconeBandeja(e,38)}</span>${n}</div>`).join('');
  const bj=document.getElementById('bandeja');
  bj.addEventListener('click',ligaBandeja);
  bj.addEventListener('contextmenu',e=>{e.preventDefault();alternarPainel()});
  bj.addEventListener('keydown',e=>{if(e.key==='ContextMenu'||(e.shiftKey&&e.key==='F10')){e.preventDefault();alternarPainel()}});
  d.querySelectorAll('[data-sim-con]').forEach(b=>b.onclick=()=>{b.dataset.simCon==='1'?conectar():desconectar()});
  d.querySelectorAll('[data-sim-via]').forEach(b=>b.onclick=()=>{S.via=b.dataset.simVia;pintarTudo()});
  d.querySelector('[data-sim-bat]').oninput=e=>{S.bat=+e.target.value;pintarTudo()};
  const car=d.querySelector('[data-sim-car]');car.onclick=()=>{S.carregando=!S.carregando;pintarTudo()};
  car.onkeydown=e=>{if(e.key===' '||e.key==='Enter'){e.preventDefault();car.click()}};
  d.querySelector('[data-sim-player]').onclick=()=>{S.player={app:'Spotify',ti:'Blinding Lights',ar:'The Weeknd',dur:200,pos:0,st:1};pintarTudo()};
}
function abrirPainel(){
  if(painel)return;
  const d=document.getElementById('desk');
  painel=document.createElement('div');painel.className='painel';
  painel.style.setProperty('--w',CFG.w+'px');painel.style.setProperty('--h',CFG.h+'px');
  painel.setAttribute('role','dialog');painel.setAttribute('aria-label','Central do Mirra');
  painel.innerHTML=CFG.corpo()+`<div class="cortina"><div class="big">${ic('desconectado',26)}</div><b>Celular desconectado</b><p>Conecte para ver e mudar as coisas do celular.</p><button class="btn pri" data-conectar>Conectar</button></div>`;
  d.appendChild(painel);
  document.getElementById('bandeja').classList.add('aberta');
  ligarPainel(painel);
  pintarTudo();CFG.aoAbrir&&CFG.aoAbrir(painel);
}
function fecharPainel(){
  if(!painel)return;
  const p=painel;painel=null;
  document.getElementById('bandeja').classList.remove('aberta');
  p.classList.add('sai');setTimeout(()=>p.remove(),130);
}
function alternarPainel(){painel?fecharPainel():abrirPainel()}

function ligarPainel(p){
  p.addEventListener('click',e=>{
    const t=e.target;let el;
    if(el=t.closest('[data-sub-volta]')){fechaSub();return}
    if(el=t.closest('[data-chave-t]')){const id=el.dataset.chaveT;const novo=!S.t[id];const r=risco(id,novo);const sub=el.closest('.sub');const depois=()=>{aplicar(id,r);if(sub)desenharSub(sub)};r?guarda(r,depois):depois();return}
    if(el=t.closest('[data-rede]')){const r=S.redes[+el.dataset.rede];if(r.n!==S.rede)girar(el,()=>{S.rede=r.n});return}
    if(el=t.closest('[data-bt]')){const b=S.bts[+el.dataset.bt];girar(el,()=>{b.c=b.c?0:1});return}
    if(el=t.closest('[data-seta]')){abrirSub(el.dataset.seta);return}
    if(el=t.closest('[data-tile]')){alternar(el.dataset.tile);return}
    if(el=t.closest('[data-chave]')){const id=el.dataset.chave;S.m[id]^=1;pintarTudo();if(id==='protegerBat'&&S.m[id])toast('Vai parar de carregar em 80%','protege');return}
    if(el=t.closest('[data-acao]')){acao(el.dataset.acao);return}
    if(el=t.closest('[data-pl]')){ctrlPlayer(el.dataset.pl);return}
    if(el=t.closest('[data-fecha-app]')){S.apps=S.apps.filter(a=>a!==el.dataset.fechaApp);pintarTudo();return}
    if(el=t.closest('[data-abre-app]')){S.apps.push(el.dataset.abreApp);pintarTudo();return}
    if(el=t.closest('[data-conectar]')){conectar();return}
    CFG.clique&&CFG.clique(e,p);
  });
  p.addEventListener('keydown',e=>{
    const el=e.target;
    if((e.key==='Enter'||e.key===' ')&&el.matches('[role=switch]')&&!el.matches('button')){e.preventDefault();el.click()}
    if(el.matches('.sl')&&['ArrowLeft','ArrowRight','ArrowUp','ArrowDown'].includes(e.key)){
      e.preventDefault();const id=el.dataset.id;S[id]=Math.max(0,Math.min(100,S[id]+(e.key==='ArrowLeft'||e.key==='ArrowDown'?-5:5)));pintarTudo();
    }
  });
  // deslizadores e barra do player (arrastar)
  p.addEventListener('pointerdown',e=>{
    const sl=e.target.closest('.sl'),tr=e.target.closest('[data-pl-tr]');
    if(sl){
      const el=sl.querySelector('.sl-tr'),vert=sl.classList.contains('vert');
      const set=ev=>{const r=el.getBoundingClientRect();const f=vert?1-(ev.clientY-r.top)/r.height:(ev.clientX-r.left)/r.width;S[sl.dataset.id]=Math.round(Math.max(0,Math.min(1,f))*100);pintarTudo()};
      sl.setPointerCapture(e.pointerId);sl.classList.add('arr');set(e);
      const mv=ev=>set(ev),up=()=>{sl.classList.remove('arr');sl.removeEventListener('pointermove',mv);sl.removeEventListener('pointerup',up)};
      sl.addEventListener('pointermove',mv);sl.addEventListener('pointerup',up);
    }else if(tr&&S.player){
      const f=tr.querySelector('.f');
      const set=ev=>{const r=f.getBoundingClientRect();S.player.pos=Math.max(0,Math.min(1,(ev.clientX-r.left)/r.width))*S.player.dur;pintarTudo()};
      tr.setPointerCapture(e.pointerId);set(e);
      const mv=ev=>set(ev),up=()=>{tr.removeEventListener('pointermove',mv);tr.removeEventListener('pointerup',up)};
      tr.addEventListener('pointermove',mv);tr.addEventListener('pointerup',up);
    }
  });
  p.addEventListener('dragover',e=>{const z=e.target.closest('.solta');if(z){e.preventDefault();z.classList.add('sobre')}});
  p.addEventListener('dragleave',e=>{const z=e.target.closest('.solta');if(z)z.classList.remove('sobre')});
  p.addEventListener('drop',e=>{const z=e.target.closest('.solta');if(z){e.preventDefault();z.classList.remove('sobre');toast('Arquivo enviado ao celular (protótipo)','enviar')}});
}

function iniciar(cfg){
  CFG=cfg;montarDesk();pintarTudo();
  document.addEventListener('mousedown',e=>{
    document.body.classList.remove('tec');
    if(painel&&!e.target.closest('.painel')&&!e.target.closest('#bandeja')&&!e.target.closest('#demo')&&!e.target.closest('#dica'))fecharPainel();
  });
  document.addEventListener('keydown',e=>{
    if(e.key==='Tab')document.body.classList.add('tec');
    if(e.key==='Escape'&&painel){
      const g=painel.querySelector('.guarda');
      if(g){painel.querySelector('.guarda-v').remove();g.remove()}
      else if(!fechaSub())fecharPainel();
    }
  });
  setInterval(()=>{if(S.player&&S.player.st===1){S.player.pos+=1;if(S.player.pos>=S.player.dur){S.player.pos=0}pintarPlayer()}},1000);
  // dica ao passar o mouse (todo elemento tem uma)
  const dica=document.createElement('div');dica.id='dica';document.body.appendChild(dica);
  let dt;
  document.addEventListener('mouseover',e=>{
    const el=e.target.closest('[data-d]');clearTimeout(dt);
    if(!el){dica.classList.remove('vis');return}
    dt=setTimeout(()=>{
      const [t,d]=el.dataset.d.split('|');
      dica.innerHTML=`<b>${t}</b>${d?`<span>${d}</span>`:''}`;
      const r=el.getBoundingClientRect();dica.classList.add('vis');
      const w=dica.offsetWidth,h=dica.offsetHeight;
      dica.style.left=Math.min(innerWidth-w-8,Math.max(8,r.left+r.width/2-w/2))+'px';
      dica.style.top=(r.top-h-8<8?r.bottom+8:r.top-h-8)+'px';
    },380);
  });
  document.addEventListener('mousedown',()=>{clearTimeout(dt);dica.classList.remove('vis')});
  // atalhos de URL para conferir estados (?abrir=1&con=0&bat=12&car=1&sub=redes&g=wifi&rola=400&aba=1)
  const q=new URLSearchParams(location.search);
  if(q.has('bat'))S.bat=+q.get('bat');
  if(q.get('car')==='1')S.carregando=true;
  if(q.get('con')==='0'){S.conectado=false;S.apps=[]}
  if(q.get('via'))S.via=q.get('via');
  if(q.get('player')==='0')S.player=null;
  if(q.has('abrir')){
    abrirPainel();
    if(q.get('sub'))abrirSub(q.get('sub'));
    if(q.get('g'))alternar(q.get('g'));
    if(q.get('rola'))setTimeout(()=>{const r=painel.querySelector('.pcorpo');if(r)r.scrollTop=+q.get('rola')},50);
    if(q.get('aba')&&CFG.aba)CFG.aba(+q.get('aba'));
    pintarTudo();
  }
}
