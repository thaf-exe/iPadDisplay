# Wire protocol, version 1

The iPad listens on TCP 7700 and the PC connects: directly over Wi-Fi, or through Apple's USB
service (`127.0.0.1:27015` on the PC), which delivers the connection to the iPad as loopback.
All integers are little-endian unless noted.

**Discovery (Wi-Fi).** The PC sends UDP `IPDD?` to port 7700. The iPad answers `IPDD!` + device id (16).

**Message.** `length:i32 | type:u8 | payload`. Once a Wi-Fi link is authenticated:
`length:i32 | iv(16) | AES-256-CBC(type | payload) | HMAC-SHA256(seq:u64 | iv | ciphertext)[0..16]`,
with separate keys and counters for each direction.

**Handshake**

| Step | Type | Payload |
|---|---|---|
| iPad | 01 Hello | `IPDD`, version u8, panel width u16, height u16, device id (16), nonceD (32) |
| PC, USB | 02 Pair | host id (16), key (32). The link is ready. |
| PC, Wi-Fi | 03 Auth | host id (16), nonceH (32), H("host") |
| iPad, Wi-Fi | 04 AuthOk | H("ipad"). Encryption starts after this. |

`H(label) = HMAC-SHA256(key, label | nonceD | nonceH)`. Session keys use the labels
`h2d-enc`, `h2d-mac`, `d2h-enc` and `d2h-mac`. The key only ever crosses the USB cable.

**PC to iPad**

| Type | Payload |
|---|---|
| 10 Codec | width u16, height u16, SPS length u16, PPS length u16, SPS, PPS |
| 11 Video | frame u32, key u8, H.264 NAL units with 4-byte big-endian lengths |
| 12 CursorPos | x i16, y i16 (top-left of the image, desktop pixels), visible u8 |
| 13 CursorShape | width u16, height u16, premultiplied BGRA |
| 14 Ping | empty, every second |
| 15 Config | decoder mode u8: 0 real-time, 1 not real-time, 2 system default, 3 real-time with playback hint, 4 synchronous |
| 16 Camera | which u8 (0 off, 1 front, 2 back), width u16, height u16, frames per second u8, bits per second u32 |
| 17 CameraKeyframe | empty |

**iPad to PC**

| Type | Payload |
|---|---|
| 80 Ack | frame u32, decode time in microseconds u32. At most two frames are ever unacknowledged. |
| 81 Touch | count u8, then per finger: slot u8, phase u8 (0 down, 1 move, 2 up), x u16, y u16 (0..65535 of the desktop) |
| 82 KeyframeRequest, 83 Pong | empty |
| 84 CameraFormat | which u8, width u16, height u16, SPS length u16, PPS length u16, SPS, PPS |
| 85 CameraFrame | key u8, age of the picture when sent in microseconds u32, H.264 NAL units with 4-byte big-endian lengths |
| 86 CameraStatus | which u8, status u8 (0 off, 1 on, 2 permission denied, 3 failed) |
