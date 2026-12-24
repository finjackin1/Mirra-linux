#!/bin/bash
# Compila o app do celular (Mirra.apk). Se o SDK só tiver o aapt2 e o zipalign do Windows, usa o wine.
# Chave de assinatura: MIRRA_CHAVE, ou a do projeto; sem nenhuma, cria uma sua (o Android não instala por cima de um app assinado com outra chave).
# Uso: compilar-app.sh [saida.apk]
set -e
P="$(cd "$(dirname "$0")/.." && pwd)"; . "$P/ferramentas/android-sdk.sh"; mkdir -p "$P/android/bin"
K="${MIRRA_CHAVE:-$R/_ferramentas/chaves/mirra-release.keystore}"; [ -e "$K" ] || K="${XDG_DATA_HOME:-$HOME/.local/share}/mirra-chave/mirra.keystore"
[ -e "$K" ] || { mkdir -p "$(dirname "$K")"; "$J/keytool" -genkeypair -keystore "$K" -storepass android -keypass android -alias mirra -keyalg RSA -keysize 2048 -validity 10000 -dname CN=Mirra; chmod 600 "$K"; echo "chave nova: $K"; }
SAI="$(realpath -m "${1:-$P/android/bin/Mirra.apk}")"; T="$(mktemp -d)"; trap '[ -d "$T/wine" ] && { wineserver -k 2>/dev/null; sleep .3; }; rm -rf "$T"' EXIT; mkdir "$T"/{stubs,classes,dex}
export WINEPREFIX="$T/wine" WINEDEBUG=-all WINEDLLOVERRIDES="mscoree,mshtml=;winemenubuilder.exe=d"; w() { local n; for n in 1 2 3; do timeout -k 2 25 wine "$@" >"$T/log" 2>&1 </dev/null && return 0; wineserver -k || true; done; tr -d '\r' <"$T/log"; return 1; }
if [ -x "$BT/aapt2" ]; then w() { local a=("$@") i; for i in "${!a[@]}"; do a[$i]="${a[$i]#Z:}"; done; "${a[0]%.exe}" "${a[@]:1}"; }; fi
# ambiente do wine novo a cada vez: guardado no disco NTFS ele estraga e trava
find "$P/android/stubs" -name '*.java' -print0 | sort -z | xargs -0 "$J/javac" -nowarn -source 8 -target 8 -bootclasspath "$A" -encoding UTF-8 -d "$T/stubs" 2>&1 | grep -v -i 'warning\|note:' || true
find "$P/android/src" -name '*.java' -print0 | sort -z | xargs -0 "$J/javac" -nowarn -source 8 -target 8 -bootclasspath "$A" -cp "$T/stubs:$(ls "$P"/android/libs/*.jar | paste -sd:)" -encoding UTF-8 -d "$T/classes" 2>"$T/erros" || { cat "$T/erros"; echo 'NAO COMPILOU: nada foi gerado'; exit 1; }  # jar pela metade no celular = motor morto, só volta pelo cabo
[ -f "$T/classes/com/finjackin/mirra/MainActivity.class" ]
"$J/jar" cf "$T/in.jar" -C "$T/classes" .
"$J/java" -cp "$BT/lib/d8.jar" com.android.tools.r8.D8 --no-desugaring --min-api 26 --output "$T/dex" "$T/in.jar" "$P"/android/libs/*.jar 2>&1 | grep -i '^error' || true
w "$BT/aapt2.exe" compile --dir "Z:$P/android/res" -o "Z:$T/res.zip"
w "$BT/aapt2.exe" link -o "Z:$T/a.apk" -I "Z:$A" --manifest "Z:$P/android/AndroidManifest.xml" "Z:$T/res.zip"
python3 -I - "$T/a.apk" "$T"/dex/classes*.dex <<'P'
import sys,zipfile,os
with zipfile.ZipFile(sys.argv[1],'a',zipfile.ZIP_DEFLATED) as z:
    for d in sys.argv[2:]:
        i=zipfile.ZipInfo(os.path.basename(d),(2026,1,1,0,0,0)); i.compress_type=zipfile.ZIP_DEFLATED; z.writestr(i,open(d,'rb').read())  # datas fixas: mesmo código = mesmo app
P
w "$BT/zipalign.exe" -f -p 4 "Z:$T/a.apk" "Z:$T/b.apk"
"$J/java" -jar "$BT/lib/apksigner.jar" sign --ks "$K" --ks-pass pass:android --key-pass pass:android --v4-signing-enabled false --out "$T/c.apk" "$T/b.apk"
"$J/java" -jar "$BT/lib/apksigner.jar" verify "$T/c.apk"
cp "$T/c.apk" "$SAI"; echo "app: $SAI ($(stat -c %s "$SAI") bytes)"
