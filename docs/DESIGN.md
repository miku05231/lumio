# Lumio 流光 · visual and motion design

One idea carries both apps: **a screen is a sheet of light that can be picked up and put down somewhere
else.** Devices are drawn as small lit screens. Connecting does not open a page: the screen that was
touched grows until it is the remote desktop, and shrinks back to its place when the session ends.
Spend the boldness there. Everything around it stays quiet.

## Colour

Teal is the only brand colour. Coral means "live or needs you" and appears nowhere else.
No purple or blue gradients, no floating colour blobs, no glow as decoration. One light is real: the picture of this
computer's own screen, reduced to a few soft patches, falls on the panel around it.

| token | light | dark | use |
|---|---|---|---|
| `bg` | `#EEF3F2` | `#0C1314` | window |
| `surface` | `#FFFFFF` | `#141D1F` | panels |
| `surfaceHigh` | `#F7FAF9` | `#1B2628` | raised, hover |
| `line` | `#14302D` at 10 % | `#DFF5F2` at 9 % | hairlines |
| `ink` | `#10201F` | `#E9F3F2` | text |
| `inkSoft` | `#4C605E` | `#9DB1AF` | secondary text |
| `inkFaint` | `#71827F` | `#738785` | hints, never body text |
| `teal` | `#0B8F87` | `#39C5BB` | brand, primary action, selection |
| `tealWash` | `#0B8F87` at 10 % | `#39C5BB` at 14 % | selected background |
| `onTeal` | `#FFFFFF` | `#04211F` | text on teal |
| `coral` | `#D63C5E` | `#FF6B88` | live session, stop, refuse |
| `amber` | `#A96A00` | `#F2B84B` | warnings, weak network |

Text contrast is at least 4.5:1 in both themes.

## Type

Windows: `Segoe UI Variable Display` / `Text`, Chinese falls to `Microsoft YaHei UI`. Android: system font.
Sizes 28 / 20 / 15 / 13 / 12, weights 600 for headings and 400 for text. Numbers that change (fps, ms,
Mbps, progress, codes) use tabular figures so they never wobble. Chinese copy, plain verbs:
"连接", "允许", "断开". No exclamation marks, no slogans, no emoji.

## Shape and depth

Radius says what a thing is: screens 14, panels 12, controls 8, pills only for the in-session dock.
Spacing in steps of 4; panels breathe with 20 to 24. One soft shadow level for things that float
(dock, dialog, pairing sheet). Hairlines separate, not boxes in boxes.

## Motion

What is clicked happens at once; a motion only accompanies it. This tempo is from 2027-01-01; the first one had felt slow.

| name | Windows (Period) | Android (stiffness) | there after | use |
|---|---|---|---|---|
| `press` | 20 ms | 2500 | about 90 ms | buttons, screens; scale 0.97, 0.94 when smaller than 72 |
| `settle` | 25 ms | 1600 | about 120 ms | pages, panels, sheets, marks, notices |
| `morph` | 40 ms | 625 | about 190 ms | device screen to session and back |
| `fade` | 80 ms in, 60 ms out | the same | | everything that appears or goes |

Every spring has the damping 0.9: no visible swing. The Windows compositor uses 1 / Period as angular frequency (measured from recordings), Compose uses
the square root of the stiffness, so both columns are the same springs. "There" means within 2 percent. Fades follow the curve (0, 0, 0, 1): 45 percent
are done after a tenth of the time. A curve that begins slowly looks late, however short it is.

Rules:
1. The state changes in the frame of the click, and the input belongs to the new state from then on. What still moves is a picture without hit testing.
   Nothing waits for the end of a motion.
2. No delay, no exit before an entry, no items one after the other. New content can be read within 100 ms.
3. Work that takes the UI thread a while (graphics device, decoder, drivers, files) begins after the first frame (`Moves.AfterFrame`), or earlier, while nobody
   does anything (`MainWindow.Warm`).
4. A motion starts from where things are now, so it can turn round half way.
5. The more often, the less: a colour under the pointer changes without motion, a page opened from the keyboard just stands there, numbers that change all the
   time do not roll, nothing glides while somebody types.
6. Views are kept and get new values. A row, a button or a dot that is built again blinks, forgets its motion and swallows a click.
7. All numbers come from one table per platform (`Moves`, `LumioMotion`). `Lumio.exe --demo --test quick` checks the budget: a page is drawn 60 ms after
   the click at the latest, a device begins to open after 90, input is free in the click frame.

Nothing loops while idle except the radar sweep during an active search and the breathing dot of a live session. Motion is "full" by default; "follow the
system" and "reduced" are choices in the settings: then things change place without moving and only the short fades stay.

The way in: the page behind darkens, the last picture of the device grows, the title strip says at once that it connects. A card comes only when that takes longer
than 600 ms (a connection in the same network stands after about 400), 900 ms after a change of the picture. The way out: the page is there and takes clicks, the black around the picture stays behind, and only the picture goes
home and stays there as the last picture of the device. A new session with the same device waits for the goodbye of the old one (`Hub.Parted`), without showing it.

Measure changes with tools/record-tour.ps1; the recording itself loses pictures, so it shows lengths, not the frame rate.

## Windows window (1080 x 720, minimum 880 x 600)

```
┌ title bar, 44 high: mark + 流光 ───────────────────────────────── – □ × ┐
│ ┌ rail 208 ──┐ ┌ content ───────────────────────────────────────────┐ │
│ │ 设备       │ │  设备                                 [ 搜索 / IP ] │ │
│ │ 文件       │ │  ┌ this computer, wide lit screen ────────────────┐ │ │
│ │ 设置       │ │  │ live thumbnail   名称  LM-7K2M-9QXT  允许连接 ◉│ │ │
│ │            │ │  └────────────────────────────────────────────────┘ │ │
│ │ ── live ── │ │  附近                                               │ │
│ │ 小米手机 ● │ │  [screen] [screen] [screen]   drawn in true aspect  │ │
│ │ 断开       │ │  名称 · 在线 / 可唤醒    hover: 连接 扩展屏 文件 ⋯   │ │
│ └────────────┘ └─────────────────────────────────────────────────────┘ │
└────────────────────────────────────────────────────────────────────────┘
```

- Selection in the rail is one teal bar that slides and stretches between items.
- Device screens keep the last picture of their previous session, dimmed when offline.
- Empty state: the radar sweep and one sentence saying what to do on the other device.
- Pairing on the host is a sheet from the lower right with the device, six large digits and
  允许 / 拒绝. On the viewer the same digits stand inside the growing screen.
- Settings are grouped rows with the control on the right; changes apply at once.

## Session window

Picture edge to edge on black. A dock of pill shape hides at the top centre as a 48 x 5 handle; it
slides down on hover or when the pointer rests at the top edge for 70 ms, and goes away after 2.5 s.
Dock: 显示器, 画质, 键鼠模式, 声音, 快捷键, 文件, 隐私屏, 全屏, 断开 (coral). Panels grow out of the
button that opened them. The performance overlay is one line of tabular numbers, expandable to a
stacked latency bar (采集编码 / 网络 / 解码 / 显示).

## Android

- Home: large title, a list of device screens (2 columns on wide screens), a bottom bar with 设备, 投屏,
  文件, 设置. Edge to edge, predictive back, dynamic insets. Haptic tick on connect and mode changes.
- Tapping a device: its screen expands to full screen (shared bounds), the code or the progress shows
  inside it, the first frame fades in over it.
- Session: a small round handle that can be dragged and snaps to an edge. It opens a sheet with 触控,
  触控板, 游戏手柄, 键盘, 快捷键, 画质, 缩放, 断开. Two-finger pinch zooms and pans locally; three-finger tap
  opens the keyboard. Trackpad mode draws a local pointer without network delay.
- On-screen gamepad: translucent, sticks appear where the thumb lands, buttons react in one frame with
  a haptic tick, layout editable by dragging and resizing, saved per device.
- 投屏 page: the phone itself as the lit screen, one big button, who is watching, and the optional
  permission that lets a computer control the phone.
