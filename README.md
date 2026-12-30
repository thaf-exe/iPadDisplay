# iPad Display

Use an old iPad as a touch-enabled second monitor and webcam for a Windows PC, over USB or Wi-Fi.

Built for the first-generation iPad Air on iOS 12, which most current second-display apps no longer
support. Windows sees a real extra monitor. The PC's GPU encodes it, the iPad decodes it in
hardware, and touches go back as real Windows multi-touch.

- **Sharp:** the iPad's native 2048x1536 at about 60 frames per second
- **Light:** close to no CPU or GPU use while the picture is still
- **Webcam too:** the front and back cameras appear in Windows apps, and run only while an app uses them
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
picture uses next to nothing. A camera adds under 1% of the CPU. It runs at 30 fps beside the display
without slowing it down, and a picture leaves the iPad about 50 ms after it is taken.

## Requirements

**PC**

- Windows 11 (the only version tested), with an NVIDIA or Intel GPU
- [Parsec Virtual Display Driver 0.45](https://builds.parsec.app/vdd/parsec-vdd-0.45.0.0.exe). The Parsec app is not needed.
- Apple Mobile Device Support for USB, which is installed with iTunes from Apple's website

**iPad**

- A 64-bit iPad on iOS 12 or later. Only the first-generation iPad Air on iOS 12.5.7 has been tested.

## Setup

### 1. Windows app

Download `iPadDisplay-windows.zip` from [Releases](https://github.com/thaf-exe/iPadDisplay/releases),
unzip it to a folder you will keep, and run `iPadDisplay.exe`. Windows may warn that the publisher is
unknown, because the program is not signed. It lives in the system tray.

In its tray menu, choose **Install resolution and cameras (admin)** once. This adds 2048x1536 and
1024x768 to the display driver's list and installs the camera component in
`C:\Program Files\iPad Display`. Without it, the display runs at 1920x1080 and there are no cameras.

### 2. iPad app

Take one of these from the same release:

| File | For | Expires |
|---|---|---|
| `iPadDisplay.ipa` | Any iPad, installed with [Sideloadly](https://sideloadly.io) and an Apple ID | After 7 days with a free Apple ID; sign it again to renew |
| `iPadDisplay.deb` | Jailbroken iPads (not tested yet) | Never |

After sideloading, trust your Apple ID on the iPad under **Settings > General > Device Management**.

### 3. Connect

1. Plug in the cable, tap **Trust** if asked, and open **PC Display** on the iPad.
2. In Windows display settings, set the new monitor's scale to 200% and drag it to where the iPad
   stands. Windows remembers both.
3. To let Windows have four- and five-finger gestures, turn them off on the iPad under
   **Settings > General > Multitasking & Dock**.

The first cable connection also pairs the two for Wi-Fi. After that, opening the app on the same
network is enough.

### 4. Use the cameras

Choose **iPad Front** or **iPad Back** as the camera in any app. The first time, the iPad asks for
permission. A red **Camera on** badge shows on the iPad while a camera runs. The back camera offers
1080p, the front one 720p, and the iPad can run only one of them at a time.

The front camera is mirrored. If a video call app mirrors your own view as well, text looks right to
you but reversed to others; turn off **Mirror front camera** in the tray menu.

## Settings

The tray menu has resolution, graphics chip, Wi-Fi, cameras and start with Windows. **Automatic** uses the
Intel GPU, which reacts faster to single changes such as taps and typing, and falls back to NVIDIA if
Intel's encoder is not available.

`%APPDATA%\iPadDisplay\settings.json` also holds the bit rates: `UsbMbps`, `WifiMbps` and `CameraMbps`. Restart the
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
| No iPad cameras in the list | Connect the iPad, and check the tray menu for **Install resolution and cameras** |
| The camera stays dark | Allow it on the iPad under **Settings > Privacy > Camera > PC Display** |
| The iPad app no longer opens | Its signature has expired; install it again with Sideloadly |

## Known limits

- Touch does not reach programs running as administrator. Windows blocks it.
- No sound and no iPad microphone; the PC keeps using its own.
- Windows has no single default camera. Pick the iPad once in each app.
- The iPad app must stay on screen. Leaving it disconnects the display, and Windows removes the
  monitor after about ten seconds.

## Uninstall

Quit the app, run `iPadDisplay.exe --uninstall`, and delete its folder. That removes the cameras, the
extra resolutions and the startup entry. Settings stay in `%APPDATA%\iPadDisplay`, and the Parsec
driver has its own uninstaller.

## How it works

| Folder | Contents |
|---|---|
| `host/` | Windows tray app (C#): virtual monitor, capture, encoding, touch injection, camera decoding |
| `camera/` | Windows camera component (C++): hands the iPad's pictures to apps |
| `ipad/` | iPad app (Objective-C, no dependencies): decoding, display, touch, cameras |
| `tests/` | A stand-in iPad, a test window and a stand-in video-call app |

What keeps the delay low:

- Frames stay on the GPU from capture to encoder, and go straight from the iPad's decoder to a system video layer.
- The mouse pointer is sent separately, so moving it does not re-encode the screen.
- At most two frames are in flight, so a slow moment skips frames and never builds up lag.
- A new touch is confirmed to Windows after 8 ms; left alone, Windows sits on it for about 40.
- Frame size is limited, and a still picture is sharpened only until it stops improving.

The wire format is described in [PROTOCOL.md](PROTOCOL.md).

### Building

GitHub Actions builds everything, so no Mac is needed: fork the repository, enable Actions, and run
**iPad app** and **Windows app**. Pushing a tag such as `v1.1.0` publishes a release.

On a PC with the [.NET 10 SDK](https://dotnet.microsoft.com/download):

```
bash camera/build.sh <folder with clang++>    # optional; without it there are no cameras
dotnet build host -c Release -o dist
```

On a Mac with Xcode, `bash ipad/build.sh` builds the iPad app.

### Testing without an iPad

Needs Node.js and Git Bash. The tests attach a virtual monitor, so the screens blink.

```
dotnet build host -c Release -o dist
dotnet build tests/TestWindow -c Release
bash tests/loopback.sh <scratch folder> usb 10
bash tests/loopback.sh <scratch folder> wifi 10    # after one usb run, which pairs
```

`tests/edge.sh` breaks things on purpose: frozen or misbehaving iPads, damaged settings, and a display
that is moved, resized, rotated or switched off. `tests/camera.sh` follows the camera path from
a stand-in iPad to a stand-in app. `tests/ipad-tune.sh` and `tests/ipad-camera.sh` measure a real iPad.

## Credits

- [Parsec](https://parsec.app) for the virtual display driver
- [nomi-san/parsec-vdd](https://github.com/nomi-san/parsec-vdd) for documenting how to control it
- [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) for the DirectX bindings
- [VCamSample](https://github.com/smourier/VCamSample), which shows what Windows expects of a virtual camera

This project is not affiliated with Apple or Parsec.

## License

[MIT](LICENSE)
