#!/bin/sh
# Abre o APK num emulador e confere se o app continua aberto (pega o "abre e fecha"). Mostra o log do Android se cair.
set -u
adb install -r ScreenFlow-Android.apk || exit 1
adb logcat -c
adb shell am start -W -n com.morfy3d.screenflow/com.morfy3d.screenflow.MainActivity
sleep 25
adb exec-out screencap -p > smoke.png || true
adb logcat -d > logcat.txt || true
grep -E "AndroidRuntime|monodroid|mono-rt|DOTNET|FATAL|Exception|screenflow" logcat.txt | tail -150
if adb shell pidof com.morfy3d.screenflow > /dev/null; then echo "OK: o app continua aberto"; else echo "FALHA: o app fechou"; exit 1; fi
