#!/bin/bash
# Checks the camera path without an iPad or an installation: stand-in iPad -> host -> component -> app.
# camera.sh <scratch dir> <camera-app.exe> <video.h264> <1 front | 2 back> <width> <height> <seconds>
S=$1; app=$2; video=$3; cam=$4; w=$5; h=$6; secs=$7; root=$(cd "$(dirname "$0")/.." && pwd -W); BIN="${HOSTBIN:-$root/dist}"
export IPADDISPLAY_HOME="$S/camtest" IPADDISPLAY_CONNECT=usb:127.0.0.1:7701; mkdir -p "$S/camtest"; rm -f "$S/camtest/log.txt"
# The component's channel is fixed, so the test uses a copy that names the test channel instead.
node -e 'const fs=require("fs"),b=fs.readFileSync(process.argv[1]),a=Buffer.from("iPadDisplay.camera","utf16le"),i=b.indexOf(a);if(i<0)process.exit(1);Buffer.from("iPadDisplay.tester","utf16le").copy(b,i);fs.writeFileSync(process.argv[2],b)' "$BIN/iPadCamera.dll" "$S/camtest/iPadCamera.dll" || exit 1
node "$root/tests/fake-ipad.js" --keys "$S/camtest/key.json" --camera "$video" --camera-width $w --camera-height $h --seconds $((secs+8)) $FAKE_ARGS </dev/null >"$S/fake.txt" 2>&1 & sleep .4
"$BIN/iPadDisplay.exe" --seconds $((secs+7)) </dev/null & sleep 4
"$app" "$S/camtest/iPadCamera.dll" $cam $w $secs "$S/camtest/last.nv12" </dev/null
wait; cut -d' ' -f2- "$S/camtest/log.txt" | grep -v fps,
