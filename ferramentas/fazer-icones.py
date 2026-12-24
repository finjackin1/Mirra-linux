# Monta ui/fontes/icones.ttf: desenhos do Fluent UI System Icons (Microsoft, MIT) nos codigos da Segoe Fluent Icons.
# uso: python fazer-icones.py <pasta com FluentSystemIcons-*.ttf/json> <saida.ttf>
import json, sys
from fontTools.ttLib import TTFont
from fontTools.fontBuilder import FontBuilder
from fontTools.pens.ttGlyphPen import TTGlyphPen
from fontTools.pens.transformPen import TransformPen
from fontTools.pens.boundsPen import BoundsPen
from fontTools.pens.cu2quPen import Cu2QuPen
M = {0xe701:'wifi_1',0xec05:'arrow_sort',0xe702:'bluetooth',0xe767:'speaker_2',0xe877:'phone_vibrate',0xe74f:'speaker_mute',0xe708:'weather_moon',0xe754:'flashlight',0xe755:'phone_screen_time arrow_rotate_clockwise',
0xe709:'airplane',0xe8be:'battery_saver leaf_one',0xec44:'live',0xe890:'eye',0xe706:'brightness_high',0xeda2:'hard_drive',0xe9f5:'developer_board',0xe870:'cellular_data_1',0xea8f:'alert',0xe72e:'lock_closed',0xf407:'screenshot',
0xe898:'arrow_upload',0xe711:'dismiss',0xe713:'settings',0xe76c:'chevron_right',0xe76b:'chevron_left',0xe72b:'arrow_left',0xe70d:'chevron_down',0xe73e:'checkmark',0xe7e7:'alert_on alert',0xec4f:'music_note_1',0xf117:'phone_desktop',
0xe8b8:'camera',0xe720:'mic',0xe717:'call',0xe8bd:'chat',0xe7f4:'desktop',0xe8ea:'phone',0xea18:'shield',0xe72a:'arrow_right',0xe7f6:'headphones',0xe917:'smartwatch',0xe7f5:'speaker_box speaker_0',0xe804:'vehicle_car',
0xe7ba:'warning',0xe71d:'apps_list apps',0xe768:'play',0xe769:'pause',0xe892:'previous',0xe893:'next',0xed14:'qr_code',0xe710:'add',0xe721:'search',0xe70f:'edit',0xe712:'more_horizontal',0xe765:'keyboard',0xe77f:'clipboard_paste',
0xe7e8:'power',0xe7fc:'games xbox_controller',0xe8c8:'copy',0xe90f:'wrench',0xe928:'fingerprint',0xe930:'checkmark_circle',0xe945:'flash',0xe946:'info',0xe968:'network_check router globe',0xea39:'error_circle',
0xe753:'cloud',0xe781:'lightbulb_filament',0xe790:'color',0xe793:'brightness_low weather_sunny',0xe799:'crop',0xe7ad:'arrow_rotate_clockwise',0xe80a:'grid',0xe89e:'arrow_sync',0xe8a7:'open',0xe8ab:'arrow_swap',0xe8d4:'person_circle scan_person',
0xe916:'timer',0xe91b:'image',0xe9ca:'weather_snowflake',0xe9d2:'data_area data_histogram',0xe9d9:'pulse',0xe9e9:'options',0xea80:'lightbulb',0xf272:'scan_dash center_horizontal scan'}
for i in range(11): M[0xe850+i if i<10 else 0xe83f] = f'battery_{i}'
for i in range(9): M[0xe85a+i] = 'battery_charge'
M[0xe83e] = 'battery_charge'
F = TTFont(sys.argv[1]+'/FluentSystemIcons-Regular.ttf'); J = json.load(open(sys.argv[1]+'/FluentSystemIcons-Regular.json'))
gs, cm, U = F.getGlyphSet(), F.getBestCmap(), F['head'].unitsPerEm; E = 2048
glifos, mapa, larg = {'.notdef': TTGlyphPen(None).glyph()}, {}, {'.notdef': (E, 0)}
for cod, nomes in sorted(M.items()):
    c = next((J[k] for n in nomes.split() for t in (20, 16, 24) if (k := f'ic_fluent_{n}_{t}_regular') in J), None)
    if c is None: print('falta', hex(cod), nomes); continue
    b = BoundsPen(gs); gs[cm[c]].draw(b); x0, y0, x1, y1 = b.bounds
    e = min(E / U * 1.16, E * .98 / max(x1-x0, y1-y0)); n = f'u{cod:04x}'; p = TTGlyphPen(None)
    # centrado no quadrado pela caixa original (o desenho mantem a folga que a Microsoft deu)
    adv = F['hmtx'][cm[c]][0]; cy = (F['hhea'].ascent + F['hhea'].descent) / 2
    gs[cm[c]].draw(TransformPen(Cu2QuPen(p, 1.0, reverse_direction=False), (e, 0, 0, e, E/2 - adv/2*e, E/2 - cy*e)))
    glifos[n] = p.glyph(); mapa[cod] = n; larg[n] = (E, 0)
f = FontBuilder(E, isTTF=True); f.setupGlyphOrder(list(glifos)); f.setupCharacterMap(mapa); f.setupGlyf(glifos)
f.setupHorizontalMetrics({n: (E, f.font['glyf'][n].xMin if hasattr(f.font['glyf'][n], 'xMin') else 0) for n in glifos}); f.setupHorizontalHeader(ascent=E, descent=0)
f.setupNameTable({'familyName': 'Mirra Icones', 'styleName': 'Regular'}); f.setupOS2(sTypoAscender=E, sTypoDescender=0, usWinAscent=E, usWinDescent=0); f.setupPost(); f.save(sys.argv[2])
print(len(mapa), 'icones')
