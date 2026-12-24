#!/bin/bash
# Compila só o motor do celular (android/bin/mirra-motor.jar). O Mirra manda o novo ao celular sozinho, pela rede.
# Uso: compilar-motor.sh [saida.jar]
set -e
P="$(cd "$(dirname "$0")/.." && pwd)"; . "$P/ferramentas/android-sdk.sh"; mkdir -p "$P/android/bin"
SAI="$(realpath -m "${1:-$P/android/bin/mirra-motor.jar}")"; T="$(mktemp -d)"; trap 'rm -rf "$T"' EXIT; mkdir "$T"/{stubs,classes,dex}
find "$P/android/stubs" -name '*.java' -print0 | sort -z | xargs -0 "$J/javac" -nowarn -source 8 -target 8 -bootclasspath "$A" -encoding UTF-8 -d "$T/stubs" 2>&1 | grep -v -i 'warning\|note:' || true
find "$P/android/src" -name '*.java' -print0 | sort -z | xargs -0 "$J/javac" -nowarn -source 8 -target 8 -bootclasspath "$A" -cp "$T/stubs:$(ls "$P"/android/libs/*.jar | paste -sd:)" -encoding UTF-8 -d "$T/classes" 2>"$T/erros" || { cat "$T/erros"; echo 'NAO COMPILOU: nada foi gerado'; exit 1; }  # jar pela metade no celular = motor morto, só volta pelo cabo
"$J/jar" cf "$T/in.jar" -C "$T/classes" .
"$J/java" -cp "$BT/lib/d8.jar" com.android.tools.r8.D8 --no-desugaring --min-api 26 --output "$T/dex" "$T/in.jar" 2>&1 | grep -v -i '^warning\|^  ' || true
python3 -I - "$T/dex/classes.dex" "$P/android/motor-recursos" "$SAI" <<'P'
import sys,zipfile,pathlib
d,r,s=sys.argv[1:]; r=pathlib.Path(r)
def poe(z,arq,nome): i=zipfile.ZipInfo(nome,(2026,1,1,0,0,0)); i.compress_type=zipfile.ZIP_DEFLATED; i.external_attr=0o644<<16; z.writestr(i,pathlib.Path(arq).read_bytes())  # datas fixas: mesmo código = mesmo arquivo
with zipfile.ZipFile(s,'w') as z:
    poe(z,d,'classes.dex')
    for a in sorted(r.rglob('*')):
        if a.is_file(): poe(z,a,a.relative_to(r).as_posix())
P
echo "motor: $SAI ($(stat -c %s "$SAI") bytes)"
