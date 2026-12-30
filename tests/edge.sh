#!/bin/bash
# Breaks things on purpose. edge.sh <scratch dir> <case>...
# Cases: static garbage silent noack stall badjson badvalues move mode big rotate detach
S=$1; shift; root=$(cd "$(dirname "$0")/.." && pwd -W); BIN="${HOSTBIN:-$root/dist}"; TW="$root/tests/TestWindow/bin/Release/net10.0-windows/TestWindow.exe"
export IPADDISPLAY_HOME="$S/edge" IPADDISPLAY_CONNECT=usb:127.0.0.1:7701; mkdir -p "$S/edge"; L="$S/edge/log.txt"
start(){ secs=$1; shift; rm -f "$L"; node "$root/tests/fake-ipad.js" --out "$S/edge.h264" --keys "$S/k2.json" --seconds $((secs+1)) "$@" </dev/null >"$S/fake.txt" 2>&1 & sleep .4
  "$BIN/iPadDisplay.exe" --seconds $secs </dev/null 2>"$S/err.txt" & }
name(){ d=; for i in $(seq 60); do d=$(grep -oE '\\\\\.\\DISPLAY[0-9]+ at' "$L" 2>/dev/null | tail -1 | cut -d' ' -f1); [ -n "$d" ] && break; sleep .1; done; }
streaming(){ for i in $(seq 80); do grep -q Streaming "$L" 2>/dev/null && break; sleep .1; done; }
report(){ wait; echo "== $1"; cut -c14-165 "$L" | grep -vE '^\]|fps,' ; grep -hE '"(video|lastVideo|firstPictureMs|connections|badRecords)"' "$S/fake.txt" | tr -d '\n'; echo; [ -s "$S/err.txt" ] && head -5 "$S/err.txt"; }
pid(){ powershell -NoProfile -Command "(Get-Process iPadDisplay | ? { \$_.Path -like '*$(basename "$BIN")*' } | sort StartTime | select -Last 1).Id" </dev/null | tr -d '\r'; }
for c in "$@"; do case $c in
  garbage) start 7 --garbage; report $c;;
  silent) start 9 --silent; report $c;;
  noack) start 13 --no-ack; name; sleep 1; "$TW" "$d" "$S/t.txt" 9 60 </dev/null & report $c;;
  stall) start 16 --stall 3000; name; sleep 1; "$TW" "$d" "$S/t.txt" 13 scroll </dev/null & report $c;;
  badjson) echo '{ "Width": 20' > "$S/edge/settings.json"; start 6; report $c; ls "$S/edge";;
  badvalues) echo '{"HostId":null,"Devices":null,"Width":-5,"Height":99999,"UsbMbps":-1,"WifiMbps":999999,"Gpu":"Voodoo","Hz":0}' > "$S/edge/settings.json"; start 6; report $c;;
  move) start 15 --touch --touch-after 9000; streaming; name; sleep 1; "$TW" display "$d" move 2560 -1536; cat "$(cygpath -m "$TEMP")/displaytool.txt"; echo; sleep 2; "$TW" "$d" "$S/t.txt" 9 60 </dev/null; report $c; grep -E 'bounds| (down) ' "$S/t.txt";;
  mode) start 11; streaming; name; sleep 1; "$TW" display "$d" mode 1920 1080; sleep 2; "$TW" display "$d" mode 1280 720; report $c;;
  big) start 11; streaming; name; sleep 1; "$TW" display "$d" mode 3840 2160; sleep 1; "$TW" "$d" "$S/t.txt" 5 60 </dev/null; report $c;;
  rotate) start 13 --touch --touch-after 8500; streaming; name; sleep 1; "$TW" display "$d" rotate 1; sleep 2; "$TW" "$d" "$S/t.txt" 7 60 </dev/null; report $c; grep -E 'bounds| (down) ' "$S/t.txt";;
  detach) start 17; streaming; name; sleep 1; "$TW" display "$d" detach; report $c;;
  static) start 5; report $c;;
esac; done
