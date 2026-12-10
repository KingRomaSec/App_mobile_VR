#!/bin/sh
# Service "écran virtuel" : affiche les autres applications dans le casque VR.
#
#   ./tools/start-vr-server.sh build   compile le service dans Assets/StreamingAssets/vrserver.bin
#                                      (embarqué dans l'APK : à refaire si VRServer/ change, avant de recompiler l'APK)
#   ./tools/start-vr-server.sh         active ADB par réseau (port 5555) sur le téléphone branché en USB.
#                                      L'application VR démarre ensuite le service toute seule, y compris
#                                      après un débranchement du câble. À refaire après un redémarrage du téléphone.
set -e
cd "$(dirname "$0")/.."

ANDROID="${UNITY_ANDROID:-$HOME/Unity/Hub/Editor/6000.6.8f1/Editor/Data/PlaybackEngines/AndroidPlayer}"
JAR=Assets/StreamingAssets/vrserver.bin
SRC=VRServer/src/com/vrkiosk/server/Main.java

if [ "$1" = "build" ] || [ ! -f "$JAR" ]; then
    echo "Compilation du service..."
    PLATFORM=$(ls -d "$ANDROID"/SDK/platforms/android-3[4-9] | sort | tail -1)
    D8=$(ls "$ANDROID"/SDK/build-tools/*/d8 | sort | tail -1)
    OUT=$(mktemp -d)
    "$ANDROID/OpenJDK/bin/javac" -nowarn -cp "$PLATFORM/android.jar" -d "$OUT/classes" "$SRC"
    JAVA_HOME="$ANDROID/OpenJDK" PATH="$ANDROID/OpenJDK/bin:$PATH" \
        "$D8" --lib "$PLATFORM/android.jar" --output "$OUT/vrserver.jar" $(find "$OUT/classes" -name '*.class')
    mv "$OUT/vrserver.jar" "$JAR"
    rm -rf "$OUT"
    echo "Service compilé : $JAR"
    [ "$1" = "build" ] && exit 0
fi

adb tcpip 5555
echo "ADB par réseau activé (port 5555). Ouvrez l'application VR : au premier lancement, acceptez"
echo "« Autoriser le débogage ? » sur le téléphone en cochant « Toujours autoriser »."
