#!/bin/bash
# Builds the iPad app with nothing but Xcode's command-line tools. Run on macOS.
# Output: ipad/out/iPadDisplay.ipa (sideload) and iPadDisplay.deb (jailbroken iPad, never expires)
set -euo pipefail
cd "$(dirname "$0")"
rm -rf out && mkdir -p out/Payload/iPadDisplay.app
app=out/Payload/iPadDisplay.app
sdk=$(xcrun --sdk iphoneos --show-sdk-path)
xcrun --sdk iphoneos clang -arch arm64 -isysroot "$sdk" -miphoneos-version-min=12.0 \
  -fobjc-arc -O2 -Wall -Wextra -Wno-unused-parameter -Werror=objc-method-access \
  -framework UIKit -framework Foundation -framework AVFoundation -framework VideoToolbox \
  -framework CoreMedia -framework CoreVideo -framework QuartzCore -framework CoreGraphics \
  Sources/*.m -o "$app/iPadDisplay"
xcrun strip -x "$app/iPadDisplay"
cp Info.plist "$app/"; cp Icon*.png "$app/"
plutil -convert binary1 "$app/Info.plist"
codesign -f -s - "$app"   # ad hoc; the sideloading tool re-signs it, a jailbroken iPad accepts it
(cd out && zip -qr iPadDisplay.ipa Payload)

root=out/deb
mkdir -p $root/Applications $root/DEBIAN
cp -R "$app" $root/Applications/
cat > $root/DEBIAN/control <<C
Package: local.ipaddisplay
Name: iPad Display
Version: 1.1
Architecture: iphoneos-arm
Description: Second display for a Windows PC
Maintainer: local
Section: Utilities
C
printf '#!/bin/sh\nuicache -p /Applications/iPadDisplay.app 2>/dev/null || uicache\nexit 0\n' > $root/DEBIAN/postinst
chmod 755 $root/DEBIAN/postinst
if command -v dpkg-deb >/dev/null; then dpkg-deb --root-owner-group -Zgzip -b $root out/iPadDisplay.deb; fi
xcrun vtool -show-build "$app/iPadDisplay"
ls -la out
