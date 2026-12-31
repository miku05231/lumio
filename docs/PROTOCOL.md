# Lumio wire protocol, version 1

This file is the contract between the Windows and Android apps. Both sides implement both
roles: **host** (its screen is shown elsewhere) and **viewer** (shows and controls a host).
All integers are **big-endian** unless stated otherwise. All text is UTF-8. JSON keys are camelCase.
Unknown JSON keys and unknown message types are ignored, never an error.

| Port | Transport | Use |
|---|---|---|
| 47830 | UDP | discovery |
| 47831 | TCP, TLS 1.3 (1.2 allowed) | control, and file transfer on separate connections |
| 47832 | UDP | media: video, audio, realtime input |

If 47831 or 47832 is busy, the host takes a free port. Discovery and `started` carry the real ones.

## 1. Identity

Each installation creates one ECDSA P-256 key and a self-signed certificate, once, and keeps the
private key protected (DPAPI on Windows, app-private storage on Android).

- `fingerprint` = lower-case hex SHA-256 of the DER certificate.
- `deviceId` = `LM-XXXX-XXXX`: first 40 bits of the fingerprint bytes in Crockford base32
  (`0123456789ABCDEFGHJKMNPQRSTVWXYZ`), 8 characters.

The id is a label. Trust is always decided on the full fingerprint.

## 2. Discovery (UDP 47830)

One JSON object per datagram, at most 1200 bytes.

```json
{"m":"lumio","v":1,"t":"here","id":"LM-7K2M-9QXT","fp":"<fingerprint>","name":"DESKTOP","kind":"pc",
 "port":47831,"host":true,"mac":"aa:bb:cc:dd:ee:ff","os":"Windows 11","busy":false}
```

- `t`: `here` (announcement), `who` (query; any receiver answers with unicast `here`), `bye` (leaving).
- `kind`: `pc`, `laptop`, `phone`, `tablet`.
- `host`: the device accepts incoming sessions now.
- `here` goes out on start, on change and every 3 s, to 255.255.255.255 and the directed broadcast
  address of every active IPv4 interface. A viewer that opens its device page sends `who`.
- A device not heard from for 10 s is offline.
- Discovery is unauthenticated. It only fills lists; nothing is trusted because of it.

## 3. Control connection (TCP 47831)

TLS with **both** certificates required. Each side accepts any self-signed certificate at the TLS
layer, takes its fingerprint, and decides trust itself as below. A viewer that already knows a
device MUST close the connection when the fingerprint differs from the one it stored.

Frame: `u32 length` (of type + body, 1..16 MiB) | `u8 type` | body.

| type | body |
|---|---|
| 1 | JSON control message `{"t":"...", ...}` |
| 2 | binary clipboard/file data: `u32 transferId` `u64 offset` bytes |

### 3.1 Opening

1. Viewer: `hello` `{v,id,name,kind,os,appVersion,purpose}`; `purpose` = `session` or `file`.
2. Host: `welcome` `{v,id,name,kind,os,appVersion,trusted,displays,caps}`.
   `displays` and `caps` are empty when `trusted` is false.
3. If `trusted` is false the only messages allowed are the pairing ones. The host drops every other
   message, and closes the connection after 90 s without completed pairing.

### 3.2 Pairing (compare a code, like Bluetooth)

Nothing secret is typed. Both screens show the same six digits; the person at the host allows it.
The commitment stops a man in the middle from searching for matching digits.

1. Viewer picks 32 random bytes `Nv`, sends `pair` `{commit: base64(SHA256("lumio-commit" | Nv))}`.
2. Host picks 32 random bytes `Nh`, sends `pairNonce` `{nonce: base64(Nh)}`.
3. Viewer sends `pairReveal` `{nonce: base64(Nv)}`. Host checks the commitment; on mismatch it closes.
4. Both compute `SHA256("lumio-sas" | FPv | FPh | Nv | Nh)` with raw 32-byte fingerprints **as seen on
   the TLS connection**; the first 4 bytes as u32, modulo 1 000 000, zero padded, is the code.
5. Both show it. The host asks 允许 / 拒绝. The host replies `pairResult` `{ok, reason}`.
   On `ok` both store the peer's fingerprint and the connection continues as trusted; the host
   sends a fresh `welcome`.

One pairing at a time. After three refusals from one address the host ignores it for 60 s.

### 3.3 Session messages

Viewer to host:

| t | fields |
|---|---|
| `start` | `mode` (`mirror`,`extend`), `displayId?`, `width`,`height`,`fps`, `bitrateKbps` (0 = auto), width and height 0 = the size of the screen, `codecs` (ordered, from `h264`,`hevc`,`av1`), `audio`, `maxDatagram` |
| `stop` | |
| `idr` | `lastGood` frame index; asks for a key frame |
| `stats` | see 5, once per second |
| `set` | any of `bitrateKbps`,`fps`,`displayId`,`audio`,`autoBitrate` |
| `clip` | `kind` (`text`), `text` |
| `clipImage` | `transferId`,`size`,`mime` (`image/png`), followed by type 2 frames |
| `power` | `action`: `lock`,`sleep`,`restart`,`shutdown`,`taskManager`,`desktop` |
| `privacy` | `on` |
| `text` | `text`: committed text from an on-screen keyboard |
| `ping` | `id`, `us` |

Host to viewer:

| t | fields |
|---|---|
| `started` | `sessionId`,`udpPort`,`key` (base64, 16 bytes),`salt` (base64, 4 bytes),`codec`,`width`,`height`,`fps`,`bitrateKbps`,`displayId`,`fecPercent`,`audio` (`{rate:48000,channels:2,frameMs:10}` or null),`caps` |
| `config` | same media fields as `started`; sent when size, codec or display changes |
| `failed` | `code`,`message` (shown to the user as it is) |
| `ended` | `reason` |
| `displays` | list of `{id,name,width,height,hz,primary,virtual}` |
| `cursor` | `visible`,`id`,`hotX`,`hotY`,`width`,`height`,`png` (base64, only the first time an id is used) |
| `clip`,`clipImage`,`pong` | mirror of the above |
| `rumble` | `pad`,`low`,`high` (0..65535) |

`caps`: `{input, touch, pad, clipboard, files, privacy, extend, power, audio}` booleans.

The TCP connection stays open for the whole session; when it closes the session is over.
Both sides send `ping` every 2 s and give up after 8 s of silence.

### 3.4 Files

A `purpose: "file"` connection to a device that already trusts the sender:
`offer` `{transferId,name,size,index,count}` → `accept` `{transferId,offset}` or `refuse` → type 2 frames in order
→ `done` `{transferId,sha256}` → `ok`. `offset` allows resuming. The receiver strips every path part
from `name`, never overwrites (adds ` (2)`), writes to `*.part` and renames after the hash matches.

## 4. Media (UDP 47832)

### 4.1 Datagram

```
0        1        2..3      4..7      8 ..                      last 16
type(u8) dir(u8)  streamId  seq(u32)  AES-128-GCM ciphertext    tag
```

- `type`: 1 video, 2 audio, 3 input, 4 hello, 5 nack, 6 probe.
- `dir`: 0 host to viewer, 1 viewer to host.
- `streamId` (u16): low 16 bits of `sessionId`.
- `seq` counts per (dir, type) from 0. A session ends before a counter wraps.
- key from `started`; nonce (12 bytes) = `salt(4) | type | dir | 0 0 | seq(4)`; AAD = the 8 header bytes.
- The receiver drops datagrams that fail authentication and duplicates (sliding window of 4096 per type).
- A nonce is never reused for different content. A retransmission repeats the identical datagram.

The viewer sends `hello` (empty payload) every 100 ms until the first video packet, then every 1 s.
The host learns the viewer's address **only** from an authenticated datagram, and follows it when it
changes. No media is sent before that. Datagrams stay at or below `maxDatagram` (default 1400).

### 4.2 Video payload

```
 0 u32 frameIndex      from 0, +1 for each encoded frame
 4 u32 frameSize       bytes of the whole frame (Annex B, or AV1 OBUs)
 8 u32 captureUs       host clock, low 32 bits, when the picture was captured
12 u16 encodeUs10      capture-to-send time in units of 10 us (saturating)
14 u8  flags           1 key frame
15 u8  block           FEC block number
16 u8  blockCount
17 u8  shard           0..data-1 data, data..data+parity-1 parity
18 u8  dataShards
19 u8  parityShards
20 u16 shardSize       same for every shard of the frame
22 ..  shard bytes
```

A frame is cut into shards of `shardSize`; the last one is zero padded. Shards go into
`blockCount = ceil(totalShards / 160)` blocks as evenly as possible: the first `total % blockCount`
blocks hold one shard more. `data + parity <= 255`.

FEC is systematic Reed-Solomon over GF(2^8), polynomial 0x11D, with a **Cauchy** parity matrix:
row `r` (0..parity-1), column `c` (0..data-1), coefficient = `inv((255 - r) XOR c)`. The two index
sets never meet because `data + parity <= 255`. A parity byte is the XOR over `c` of
`coefficient * dataShard[c][i]`.
`parity = max(minParity, ceil(data * fecPercent / 100))`, `minParity` = 2 for frames of more than one
shard, 1 otherwise. `fecPercent` starts at 10 and moves between 5 and 40 with the reported loss.

Test vector: `docs/fec-vectors.json`, used by the unit tests of both apps.

### 4.3 Loss

- Missing shards while later datagrams of the same or a newer frame have arrived → `nack`:
  `u32 frameIndex`, `u8 block`, `u8 count`, `count * u8 shard`. At most two rounds per frame, the
  second after max(RTT * 1.5, 4 ms). The host keeps the datagrams of the last 250 ms.
- A frame is given up when it cannot finish within max(2 frame times, RTT * 3) after a newer
  frame is complete. The viewer then sends `idr` on the control connection (at most every 100 ms)
  and shows the last good picture until a key frame arrives. It never decodes a frame whose
  reference is missing.

### 4.4 Audio payload

`u32 captureUs` then one Opus packet: 48 kHz, stereo, 10 ms, in-band FEC on. The viewer keeps a
jitter buffer that starts at 30 ms and adapts between 20 and 120 ms, and hides gaps with Opus PLC.

### 4.5 Input payload (viewer to host)

One datagram carries one or more events, each `u8 kind` + fixed fields. Every datagram repeats the
events of the previous two **discrete** datagrams, so single losses do no harm; every discrete event
has a `u32 eventId` (+1 each) and the host applies each id once, in order (a gap is waited for at
most 20 ms). Kinds marked C are continuous: newest wins, not repeated, no id.

| kind | fields |
|---|---|
| 1 C pointer absolute | `u16 x`,`u16 y` (0..65535 over the picture) |
| 2 C pointer relative | `i16 dx`,`i16 dy` |
| 3 button | `u32 id`,`u8 button` (1 left, 2 right, 3 middle, 4 back, 5 forward),`u8 down`,`u16 x`,`u16 y` (65535,65535 = current position) |
| 4 wheel | `u32 id`,`i16 vertical`,`i16 horizontal` (120 = one notch) |
| 5 key | `u32 id`,`u16 windowsVirtualKey`,`u16 scanCode` (0 = derive; bit 15 = extended),`u8 down` |
| 6 touch | `u32 id`,`u8 pointer`,`u8 phase` (0 down, 1 move, 2 up, 3 cancel),`u16 x`,`u16 y`,`u16 pressure` |
| 7 C gamepad | `u8 pad`,`u16 buttons` (XInput bits),`u8 lt`,`u8 rt`,`i16 lx`,`i16 ly`,`i16 rx`,`i16 ry` (up and right are positive) |
| 8 system | `u32 id`,`u8 action` (1 back, 2 home, 3 recents, 4 notifications, 5 lock) for a phone host |
| 9 release all | `u32 id` |

A host releases every key, button and touch it holds when the session ends, when the viewer sends
`release all`, and when no datagram arrived for 1.5 s.
Relative pointer motion is accumulated between datagrams, so a lost one costs at most a few pixels.
Input is only accepted inside a trusted session.

## 5. Statistics

Viewer to host, once per second: `{"t":"stats","framesOk","framesLost","shardsLost","shardsTotal",
"recovered","decodeMs","queueMs","renderFps","rttMs"}`.

Rate control on the host. The bitrate in `start`, `set`, `started` and `config` is what goes over the network: FEC and 160 kbps of
sound are part of it, so the encoder gets `(bitrate - sound) * 100 / (100 + fecPercent)`. A bitrate that a person chose stays as it is.
When automatic, a report with lost packets but without a longer round trip only raises the protection. Pictures lost for good, or a
round trip that rises while the link is in use, lower the bitrate at once to 88 % of what arrived, or by a fifth when that says nothing
about the link. Then it climbs fast to a little below the rate that failed, probes slowly from there, and forgets that rate after
20 good reports. The floor is 2 Mbps. `queueMs` is the wait for the display and says nothing about the network. Both hosts follow
`docs/rate-vectors.json`.

Automatic maximum = `width * height * fps * bpp`, `bpp` = 0.10 for H.264, 0.07 for HEVC, 0.055 for AV1,
with `fps` above 60 counted at 60 %, limited to 5..120 Mbps.

End-to-end latency shown in the overlay = host capture-to-send (`encodeUs10`) + RTT / 2 + receive and
reassembly + decode + render wait, each measured, with the parts available separately.

## 6. Additions of the second round

All fields are optional; a peer that does not know them ignores them, and the default is the behaviour above.
The host announces support in `caps`: `watch`, `viewOnly`, `muteHost`, `lockOnEnd`.

- `start.role`: `control` (default) or `watch`. The first viewer controls. Up to three more trusted viewers may
  join with `watch`; a second `control` is answered with `failed` `busy`, whose message offers watching.
  All viewers share one capture and one encoder with the format of the controlling viewer; each has its own
  `sessionId`, key, salt, sequence numbers, FEC percentage and retransmission store. A joining viewer or an `idr`
  from any viewer causes one key frame for all, merged as usual. Automatic bitrate follows the controlling viewer; a
  watcher that cannot keep up loses pictures and never slows the others down. When the controlling viewer leaves,
  the watchers stay with the format they have, and the session of the host ends with the last viewer.
  Every kind of input, `clip`, `power`, `privacy`, `set` (except `audio`) from a watcher is ignored by the host.
- `set.cursorInPicture` (bool): the host paints its pointer into the picture instead of sending `cursor`; for viewers
  that send relative motion only.
- `set.viewOnly` (bool): the host ignores every input and clipboard message of this viewer until it is false
  again, and releases everything held at the moment it becomes true.
- `set.muteHost` (bool): the speakers of the host are silent while the stream keeps its sound. Undone at the end.
- `set.lockOnEnd` (bool): the host locks itself when this session ends for any reason, if power actions are allowed.
- Host to a viewer, after `start`: `waiting` `{message}` when a person has to agree to the cast first. `started` or
  `failed` follows within 60 seconds. A viewer that does not know it simply waits.
- Host to viewers: `viewers` `{count, controlling}` when the number changes.
