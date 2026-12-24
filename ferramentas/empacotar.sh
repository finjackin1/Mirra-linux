#!/usr/bin/env bash
# Compila tudo limpo e monta a pasta pronta para usar. Uso: empacotar.sh [pasta]  (padrão: dist/Mirra)
set -euo pipefail
P="$(cd "$(dirname "$0")/.." && pwd)"; SAI="$(realpath -m "${1:-$P/dist/Mirra}")"
DN="${DOTNET:-$P/../_ferramentas/dotnet-linux/dotnet}"; [ -x "$DN" ] || DN="$(command -v dotnet)" || { echo "Falta o SDK do .NET 10"; exit 1; }
for a in Mirra.apk mirra-motor.jar; do [ -e "$P/android/bin/$a" ] || { echo "Falta android/bin/$a: rode ferramentas/compilar-app.sh e ferramentas/compilar-motor.sh, ou copie a pasta android do pacote pronto para android/bin"; exit 1; }; done
mkdir -p "${XDG_CACHE_HOME:-$HOME/.cache}"; O="$(mktemp -d "${XDG_CACHE_HOME:-$HOME/.cache}/mirra-obra.XXXXXX")"; trap 'rm -rf "$O"' EXIT
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
parte1() { cmake -S "$P/fonte/nativo" -B "$O/nativo" -G Ninja -DCMAKE_BUILD_TYPE=Release && ninja -C "$O/nativo"; }
parte2() { "$DN" build "$P/fonte/Mirra/Mirra.csproj" -c Release -o "$O/saida" -p:BaseIntermediateOutputPath="$O/obj/" "-p:PathMap=$P=/mirra%2C$O=/obra"; }
echo "Compilando..."
parte1 >"$O/log1" 2>&1 & A=$!; parte2 >"$O/log2" 2>&1 & B=$!
wait $A || { tail -30 "$O/log1"; exit 1; }; wait $B || { tail -30 "$O/log2"; exit 1; }
S="$O/saida"; cp "$O/nativo/libmirranativo.so" "$S/"; cp -r "$P/fonte/ui" "$S/ui"; mkdir "$S/android"; cp "$P/android/bin/Mirra.apk" "$P/android/bin/mirra-motor.jar" "$S/android/"
cp "$P/fonte/Mirra/mirra.png" "$P/THIRD-PARTY-NOTICES.txt" "$P/instalar.sh" "$S/"; cp "$P/LICENSE" "$S/LICENSE.txt"; cp "$P/android/motor-recursos/LEIA-ME-YUNET.txt" "$S/android/"
N="${NUGET_PACKAGES:-$HOME/.nuget/packages}/skiasharp.nativeassets.linux.nodependencies/3.119.4/THIRD-PARTY-NOTICES.txt"; [ -e "$N" ] && cp "$N" "$S/SkiaSharp-THIRD-PARTY-NOTICES.txt"
rm -f "$S/createdump"; find "$S" -name '*.pdb' -delete; chmod +x "$S/Mirra" "$S/instalar.sh"
for a in Mirra Mirra.dll libmirranativo.so libSkiaSharp.so ui/central.html android/Mirra.apk; do [ -e "$S/$a" ] || { echo "faltando: $a"; exit 1; }; done
mkdir -p "$(dirname "$SAI")"; rm -rf "$SAI.novo"; cp -r "$S" "$SAI.novo"; rm -rf "$SAI"; mv "$SAI.novo" "$SAI"; echo "pronto: $SAI ($(du -sh "$SAI" | cut -f1))"
