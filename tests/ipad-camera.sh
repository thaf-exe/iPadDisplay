#!/bin/bash
# Measures the real iPad's cameras while the display is busy, over USB. Quit iPad Display on the PC
# first and leave the iPad app open.
# ipad-camera.sh <scratch dir> <off | camera,width,height,fps,Mbit/s>...
S=$1; shift; root=$(cd "$(dirname "$0")/.." && pwd -W); BIN="${HOSTBIN:-$root/dist}"
mkdir -p "$S/cam"; export IPADDISPLAY_HOME="$S/cam"; L="$S/cam/log.txt"
[ -f "$S/cam/settings.json" ] || echo '{"Wifi":false}' > "$S/cam/settings.json"
for c in "$@"; do
  rm -f "$L"; spec=; [ "$c" != off ] && spec="$c,$S/cam/$(echo "$c" | tr , _).h264"
  IPADDISPLAY_CAMERA="$spec" "$BIN/iPadDisplay.exe" --seconds 17 </dev/null &
  d=; for i in $(seq 60); do d=$(grep -oE '\\\\\.\\DISPLAY[0-9]+ at' "$L" 2>/dev/null | cut -d' ' -f1); [ -n "$d" ] && break; sleep 0.1; done
  [ -n "$d" ] && "$root/tests/TestWindow/bin/Release/net10.0-windows/TestWindow.exe" "$d" "$S/cam/touch.txt" 14 "${CONTENT:-scroll}" </dev/null
  wait
  echo "== $c"; grep -E 'fps,|amera' "$L" 2>/dev/null | cut -d' ' -f2- || echo "  no connection"
done
