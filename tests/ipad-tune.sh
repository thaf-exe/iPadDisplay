#!/bin/bash
# Compares the iPad's decoder modes on the real device over USB. Quit iPad Display on the PC
# first and leave the iPad app open. Takes about a minute.
# ipad-tune.sh <scratch dir> <width> <height> <fps> [modes]
S=$1; w=$2; h=$3; fps=$4; modes=${5:-0 1 2 3 4}; root=$(cd "$(dirname "$0")/.." && pwd -W)
mkdir -p "$S/tune"; export IPADDISPLAY_HOME="$S/tune"
[ -f "$S/tune/settings.json" ] || echo '{}' > "$S/tune/settings.json"
for m in $modes; do
  node -e 'const f=process.argv[1],fs=require("fs"),s=JSON.parse(fs.readFileSync(f));Object.assign(s,{Width:+process.argv[2],Height:+process.argv[3],IpadDecoder:+process.argv[4],Wifi:false});s.HostId??=require("crypto").randomBytes(16).toString("base64");fs.writeFileSync(f,JSON.stringify(s))' "$S/tune/settings.json" $w $h $m
  rm -f "$S/tune/log.txt"
  "$root/dist/iPadDisplay.exe" --seconds 16 </dev/null &
  d=; for i in $(seq 40); do d=$(grep -oE '\\\\\.\\DISPLAY[0-9]+ at' "$S/tune/log.txt" 2>/dev/null | cut -d' ' -f1); [ -n "$d" ] && break; sleep 0.1; done
  [ -n "$d" ] && "$root/tests/TestWindow/bin/Release/net10.0-windows/TestWindow.exe" "$d" "$S/tune/touch.txt" 13 $fps </dev/null
  wait
  echo "mode $m ${w}x$h:"; grep fps, "$S/tune/log.txt" | tail -2 | cut -d" " -f2-
done
