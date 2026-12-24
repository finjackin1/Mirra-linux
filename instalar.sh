#!/usr/bin/env bash
# Instala o Mirra só para este usuário (~/.local). No pacote pronto, copia; no código-fonte, compila antes. Pode rodar de novo para atualizar. Não abre o programa.
set -euo pipefail
D="$(cd "$(dirname "$0")" && pwd)"; ID=io.github.finjackin1.Mirra
DADOS="${XDG_DATA_HOME:-$HOME/.local/share}"; LIB="$HOME/.local/lib/mirra"; mkdir -p "$HOME/.local/lib" "$HOME/.local/bin" "$DADOS/applications" "$DADOS/icons/hicolor/256x256/apps" "${XDG_CACHE_HOME:-$HOME/.cache}"
[ "$D" != "$(realpath -m "$LIB")" ] || { echo "Esta já é a pasta instalada."; exit 1; }
rm -rf "$LIB.novo"
if [ -e "$D/fonte" ]; then bash "$D/ferramentas/empacotar.sh" "$LIB.novo"; else cp -r "$D" "$LIB.novo"; fi
falta="$(ldd "$LIB.novo/libmirranativo.so" | grep 'not found' || true)"
if [ -n "$falta" ]; then rm -rf "$LIB.novo"; echo "Faltam peças do sistema:"; echo "$falta"; echo "Instale os programas da lista do README e atualize o sistema. Se continuar, compile do código-fonte."; exit 1; fi
F="$D/../_ferramentas/adb-linux/adb"; mkdir -p "$LIB.novo/adb"
if [ -x "$F" ]; then cp "$(dirname "$F")/"* "$LIB.novo/adb/"; elif A="$(command -v adb)"; then ln -s "$A" "$LIB.novo/adb/adb"; else echo "Aviso: sem o adb (pacote android-tools) não dá para parear pelo cabo. Instale e rode este instalador de novo."; fi
# troca a pasta do programa inteira (os ajustes ficam em outro lugar)
rm -rf "$LIB.velho"; [ -d "$LIB" ] && mv "$LIB" "$LIB.velho"; mv "$LIB.novo" "$LIB"; rm -rf "$LIB.velho"
ln -sf "$LIB/Mirra" "$HOME/.local/bin/mirra"
cp "$LIB/mirra.png" "$DADOS/icons/hicolor/256x256/apps/$ID.png"
cat > "$DADOS/applications/$ID.desktop" <<T
[Desktop Entry]
Type=Application
Name=Mirra
Comment=Seu celular no PC
Exec="$LIB/Mirra"
Icon=$ID
Categories=Utility;
StartupNotify=false
T
# primeira vez: traz o pareamento e os ajustes do Mirra do Windows, se ele estiver ao lado (só leitura lá; aqui só o dono lê)
C="$DADOS/mirra/usuario/config"; W="$D/../Mirra/dist/Mirra/usuario/config"
if [ ! -e "$C/pareamento.json" ] && [ -f "$W/pareamento.json" ]; then
  (umask 077; mkdir -p "$C"; for a in pareamento internet estado janela-app atalhos-nomes; do [ ! -f "$W/$a.json" ] || install -m600 "$W/$a.json" "$C/$a.json"; done)
  chmod 700 "$DADOS/mirra/usuario"; echo "Pareamento e ajustes trazidos do Mirra do Windows."
fi
command -v kbuildsycoca6 >/dev/null && kbuildsycoca6 >/dev/null 2>&1 || true
echo "Pronto: abra o Mirra pelo menu."
