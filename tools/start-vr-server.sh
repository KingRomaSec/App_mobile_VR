#!/bin/sh
# Compile (si besoin) et démarre sur le téléphone le service "écran virtuel" qui permet
# d'afficher les autres applications dans le casque VR.
# À relancer après chaque redémarrage du téléphone (téléphone branché en USB, débogage USB activé).
set -e
cd "$(dirname "$0")/.."

PKG=com.DefaultCompany.App_mobile_VR
ANDROID="${UNITY_ANDROID:-$HOME/Unity/Hub/Editor/6000.6.8f1/Editor/Data/PlaybackEngines/AndroidPlayer}"
JAR=Builds/vrserver.jar
SRC=VRServer/src/com/vrkiosk/server/Main.java

if [ ! -f "$JAR" ] || [ "$SRC" -nt "$JAR" ]; then
    echo "Compilation du service..."
    PLATFORM=$(ls -d "$ANDROID"/SDK/platforms/android-3[4-9] | sort | tail -1)
    D8=$(ls "$ANDROID"/SDK/build-tools/*/d8 | sort | tail -1)
    OUT=$(mktemp -d)
    "$ANDROID/OpenJDK/bin/javac" -nowarn -cp "$PLATFORM/android.jar" -d "$OUT" "$SRC"
    mkdir -p Builds
    JAVA_HOME="$ANDROID/OpenJDK" PATH="$ANDROID/OpenJDK/bin:$PATH" \
        "$D8" --lib "$PLATFORM/android.jar" --output "$JAR" $(find "$OUT" -name '*.class')
    rm -rf "$OUT"
fi

TOKEN=$(head -c 24 /dev/urandom | od -An -tx1 | tr -d ' \n')
FILES=/sdcard/Android/data/$PKG/files

adb push "$JAR" /data/local/tmp/vrserver.jar >/dev/null
adb shell "pkill -f "[c]om.vrkiosk.server.Main"; true; mkdir -p $FILES && printf %s $TOKEN > $FILES/vrserver.token"
adb shell "CLASSPATH=/data/local/tmp/vrserver.jar nohup setsid app_process / com.vrkiosk.server.Main $TOKEN >/data/local/tmp/vrserver.log 2>&1 &"
sleep 2
adb shell "cat /data/local/tmp/vrserver.log"
echo "Service démarré. Relancez l'application VR sur le téléphone."
