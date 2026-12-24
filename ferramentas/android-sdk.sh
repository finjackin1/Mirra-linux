# Acha o Java e o SDK do Android (JAVA_HOME e ANDROID_HOME, ou as ferramentas ao lado do projeto). Carregado pelos compilar-*.sh.
R="$(cd "$P/.." && pwd)"
if [ -n "${ANDROID_HOME:-}" ]; then SDK="$ANDROID_HOME"; else SDK="$R/FCC/dist/FCC/ferramentas/android-sdk"; fi
if [ -n "${JAVA_HOME:-}" ]; then J="$JAVA_HOME/bin"; elif [ -x "$R/_ferramentas/jdk-linux/bin/javac" ]; then J="$R/_ferramentas/jdk-linux/bin"; else J="$(dirname "$(command -v javac || echo /x/javac)")"; fi
A="$SDK/platforms/android-34/android.jar"; BT="$SDK/build-tools"
[ -e "$BT/lib/d8.jar" ] || BT="$(ls -d "$BT"/*/ 2>/dev/null | sort -V | tail -1)"; BT="${BT%/}"
[ -x "$J/javac" ] || { echo "Falta o Java (JDK 17 ou mais novo): defina JAVA_HOME"; exit 1; }
[ -e "$A" ] && [ -e "$BT/lib/d8.jar" ] || { echo "Falta o SDK do Android (platforms;android-34 e build-tools): defina ANDROID_HOME"; exit 1; }
