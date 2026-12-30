# iPad Display

Use an old iPad as a touch-enabled second monitor for a Windows PC, over USB or Wi-Fi.

Built for the first-generation iPad Air on iOS 12, which most current second-display apps no longer
support. Windows sees a real extra monitor. The PC's GPU encodes it, the iPad decodes it in
hardware, and touches go back as real Windows multi-touch.

- **Sharp:** the iPad's native 2048x1536 at about 60 frames per second
- **Light:** close to no CPU or GPU use while the picture is still
- **USB first:** switches to the cable when it is plugged in, and to Wi-Fi when it is not
- **Private:** Wi-Fi is encrypted, with a key exchanged once over the cable. There are no accounts or servers.

## Performance

Measured at 2048x1536 on an i9-14900HX with Intel UHD Graphics:

| Stage | Time |
|---|---|
| A tap arriving at the PC until the changed picture leaves it, including the app's own redraw | about 34 ms |
| Encoding, part of the above | 8 to 11 ms |
| Sending over USB and decoding on a first-generation iPad Air | about 20 ms |

Constant 60 fps motion uses about 1% of the CPU and a quarter of the Intel GPU's video engine. A still
picture uses next to nothing.

## Requirements

**PC**

- Windows 11 (the only version tested), with an NVIDIA or Intel GPU
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [Parsec Virtual Display Driver 0.45](https://builds.parsec.app/vdd/parsec-vdd-0.45.0.0.exe). The Parsec app is not needed.
- Apple Mobile Device Support for USB, which is installed with iTunes from Apple's website

**iPad**

- A 64-bit iPad on iOS 12 or later. Only the first-generation iPad Air on iOS 12.5.7 has been tested.

## Setup

### 1. Windows app

```
dotnet build host -c Release -o dist
```

Run `dist\iPadDisplay.exe`; it lives in the system tray. In its menu, choose **Enable native iPad
resolution (admin)** once. This adds 2048x1536 and 1024x768 to the driver's list under
`HKLM\SOFTWARE\Parsec\vdd` and restarts the driver. Without it, the display runs at 1920x1080.

### 2. iPad app

No Mac is needed: GitHub Actions builds the app. Fork this repository, run the **iPad app** workflow
from the **Actions** tab, and download the `iPadDisplay` artifact from the finished run. It contains:

| File | For | Expires |
|---|---|---|
| `iPadDisplay.ipa` | Any iPad, installed with [Sideloadly](https://sideloadly.io) and an Apple ID | After 7 days with a free Apple ID; sign it again to renew |
| `iPadDisplay.deb` | Jailbroken iPads (not tested yet) | Never |

After sideloading, trust your Apple ID on the iPad under **Settings > General > Device Management**.

With a Mac and Xcode, `bash ipad/build.sh` builds the same files.

### 3. Connect

1. Plug in the cable, tap **Trust** if asked, and open **PC Display** on the iPad.
2. In Windows display settings, set the new monitor's scale to 200% and drag it to where the iPad
   stands. Windows remembers both.
3. To let Windows have four- and five-finger gestures, turn them off on the iPad under
   **Settings > General > Multitasking & Dock**.

The first cable connection also pairs the two for Wi-Fi. After that, opening the app on the same
network is enough.

## Settings

The tray menu has resolution, graphics chip, Wi-Fi and start with Windows. **Automatic** uses the
Intel GPU, which reacts faster to single changes such as taps and typing, and falls back to NVIDIA if
Intel's encoder is not available.

`%APPDATA%\iPadDisplay\settings.json` also holds the bit rates, `UsbMbps` and `WifiMbps`. Restart the
app after editing it.

## Troubleshooting

`log.txt`, in the same folder and in the tray menu, records connections, and frame rate and delay
every five seconds.

| Problem | Try |
|---|---|
| Stuck on "Waiting for your PC" | Unlock the iPad, keep the app on screen, and check that the Apple Mobile Device Service is running |
| Everything is tiny | Set the monitor's scale to 200% in Windows |
| Low frame rate | If *iPad decode* in the log stays above about 16 ms, choose 1024x768 |
| Stutter on Wi-Fi | Use a 5 GHz network, or the cable |
| The iPad app no longer opens | Its signature has expired; install it again with Sideloadly |

## Known limits

- Touch does not reach programs running as administrator. Windows blocks it.
- No sound; the PC keeps playing it.
- The iPad app must stay on screen. Leaving it disconnects the display, and Windows removes the
  monitor after about ten seconds.

## How it works

| Folder | Contents |
|---|---|
| `host/` | Windows tray app (C#): virtual monitor, capture, encoding, touch injection |
| `ipad/` | iPad app (Objective-C, no dependencies): decoding, display, touch |
| `tests/` | A stand-in iPad and a test window |

What keeps the delay low:

- Frames stay on the GPU from capture to encoder, and go straight from the iPad's decoder to a system video layer.
- The mouse pointer is sent separately, so moving it does not re-encode the screen.
- At most two frames are in flight, so a slow moment skips frames and never builds up lag.
- A new touch is confirmed to Windows after 8 ms; left alone, Windows sits on it for about 40.
- Frame size is limited, and a still picture is sharpened only until it stops improving.

The wire format is described in [PROTOCOL.md](PROTOCOL.md).

### Testing without an iPad

Needs Node.js and Git Bash. The tests attach a virtual monitor, so the screens blink.

```
dotnet build host -c Release -o dist
dotnet build tests/TestWindow -c Release
bash tests/loopback.sh <scratch folder> usb 10
bash tests/loopback.sh <scratch folder> wifi 10    # after one usb run, which pairs
```

`tests/edge.sh` breaks things on purpose: frozen or misbehaving iPads, damaged settings, and a display
that is moved, resized, rotated or switched off. `tests/ipad-tune.sh` compares decoder modes on a real iPad.

## Credits

- [Parsec](https://parsec.app) for the virtual display driver
- [nomi-san/parsec-vdd](https://github.com/nomi-san/parsec-vdd) for documenting how to control it
- [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) for the DirectX bindings

This project is not affiliated with Apple or Parsec.
