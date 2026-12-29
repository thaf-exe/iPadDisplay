# iPad Display

Turns a first-generation iPad Air (iOS 12) into a touch-enabled second monitor for a Windows PC,
over USB or Wi-Fi.

- `host/`: Windows tray app. Creates the virtual monitor, captures and encodes it on the GPU, injects touch.
- `ipad/`: iPad app. Decodes in hardware into a system video layer and sends touches back.
- `tests/`: a stand-in iPad and a test window, for checking the host without a device.
- `PROTOCOL.md`: what the two say to each other.

## 1. Windows

Needs the .NET 10 SDK, the [Parsec Virtual Display Driver](https://builds.parsec.app/vdd/parsec-vdd-0.45.0.0.exe)
(the Parsec app is not required) and Apple Mobile Device Support for USB.

    dotnet build host -c Release -o dist

Run `dist\iPadDisplay.exe` (quit it before rebuilding). In its tray menu choose
**Enable native iPad resolution (admin)** once. This adds 2048x1536 and 1024x768 to the driver's
list in `HKLM\SOFTWARE\Parsec\vdd`. Without it the display runs at 1920x1080.

## 2. iPad app

Push the repository to GitHub. The **iPad app** workflow builds it; download the `iPadDisplay`
artifact from the finished run. It holds:

- `iPadDisplay.ipa`: install over USB with [Sideloadly](https://sideloadly.io) and an Apple ID.
  With a free Apple ID it must be re-signed every 7 days.
- `iPadDisplay.deb`: for a jailbroken iPad. Does not expire.

## 3. Use

1. Connect the cable, tap **Trust** if asked, and open **PC Display** on the iPad. The first cable
   connection also pairs the two for Wi-Fi.
2. Without the cable, open the app on the same Wi-Fi network. Plugging in switches to USB by itself.
3. In Windows display settings, drag the new monitor to where the iPad stands and set its scale to
   200%. Windows remembers both.

Four- and five-finger gestures belong to iOS; turn them off under
Settings > General > Multitasking & Dock to send them to Windows.

## Tuning

`%APPDATA%\iPadDisplay\settings.json` holds `UsbMbps` and `WifiMbps`; restart the app after editing.
`log.txt` beside it reports frame rate and delay every five seconds. If *iPad decode* stays above
about 16 ms at 2048x1536, the iPad cannot keep up at that size, so choose a smaller resolution.

## Testing without an iPad

    dotnet build host -c Release -o dist
    dotnet build tests/TestWindow -c Release
    bash tests/loopback.sh <scratch folder> usb 10
    bash tests/loopback.sh <scratch folder> wifi 10    # after one usb run, which pairs
