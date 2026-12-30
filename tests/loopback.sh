#!/bin/bash
# End-to-end check without an iPad: host -> stand-in iPad, with a test window on the virtual display.
# loopback.sh <scratch dir> <usb|wifi> <seconds> [still | react | scroll | fps] ; extra stand-in options in $FAKE_ARGS
S=$1; mode=$2; secs=$3; root=$(cd "$(dirname "$0")/.." && pwd -W)
mkdir -p "$S/home"; rm -f "$S/home/log.txt" "$S/touch.txt"
node "$root/tests/fake-ipad.js" --out "$S/a.h264" --keys "$S/k.json" --seconds $((secs+2)) $( [ $mode = wifi ] && echo --wifi ) $FAKE_ARGS </dev/null >"$S/fake.txt" 2>&1 &
sleep 0.4
IPADDISPLAY_HOME="$S/home" IPADDISPLAY_CONNECT=$mode:127.0.0.1:7701 "${HOSTBIN:-$root/dist}/iPadDisplay.exe" --seconds $secs </dev/null &
for i in $(seq 40); do d=$(grep -oE '\\\\\.\\DISPLAY[0-9]+ at' "$S/home/log.txt" 2>/dev/null | cut -d' ' -f1); [ -n "$d" ] && break; sleep 0.1; done
[ -n "$d" ] && { sleep 0.5; "$root/tests/TestWindow/bin/Release/net10.0-windows/TestWindow.exe" "$d" "$S/touch.txt" $((secs-4)) $4 </dev/null; }
wait
cat "$S/home/log.txt" "$S/fake.txt"; [ -f "$S/touch.txt" ] && cat "$S/touch.txt"
