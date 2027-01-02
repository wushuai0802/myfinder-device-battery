# Protocols

How each device's battery level is read - one section per device, linked from the support table in
the [README](../README.md#supported-devices). These are the implementation notes: what is sent,
what comes back, and where each protocol was taken from.

## Receivers added in 1.4.0-beta.4

| 2.4 GHz receiver | Battery protocol evidence |
| --- | --- |
| AULA F108 Pro, 05AC:024F | [BrimDeck SonixQuery, revision f1510d0](https://github.com/MoFeng2223/BrimDeck/blob/f1510d09677492a13a31d26bc37c3509da1b818f/src/BrimDeck.Core/Brands/SonixQuery.cs) documents a hardware check on this model. The `F108Pro Dongle` product string and unique FF60:0061 collection identify its 33-byte report-0 transport. The 20 01 query returns the percentage in payload byte 3, with an additive checksum. Zero indicates sleep or an echo. Charging is unknown. |
| MCHOSE V7 Pro, 3837:101D | [Official M HUB](https://www.mchose.com.cn/) lists 4125 as the wireless product ID for V7 Pro. The archived main-DCRwBIvm.js (SHA-256 `405102805e2adeb93073ee2186f6d0193ca1317a6b4657d636e4e611bd25a446`) binds this family to readDeviceInfo, command 0900, output report 4D. Its deviceInfoToObj reads the link, charging and level fields at payload offsets 10, 11 and 12. MyFinder queries the proven FF01:0001 transport and treats a zero wireless level as disconnected. |
| Razer BlackShark V2 HyperSpeed, 1532:0565 | [openrazer-win protocol](https://github.com/Ar4ikov/openrazer-win/blob/2423b2ef24b983a938280fd0ef9e4b7d38cb62ad/openrazer_win/protocol/blackshark.py) and its [Windows reader](https://github.com/Ar4ikov/openrazer-win/blob/2423b2ef24b983a938280fd0ef9e4b7d38cb62ad/openrazer_win/core/blackshark.py) identify receiver interface 3 and a 64-byte output/input report with ID 02. A query of battery register 21 in headset domain 80 returns the percentage. Replies carry the request sequence, status, payload length and XOR checksum. |

These are independent implementations based on protocol facts. BrimDeck identifies its source under Apache-2.0 and openrazer-win under GPL-2.0. MyFinder ships no vendor driver or upstream executable for these readers. The three candidates have synthetic test coverage and await hardware confirmation in MyFinder.

## Angry Miao AM Infinity .97 (0E8D:0703)

Issue #1102, candidate evidence level C. Taken from static analysis of the
vendor's AM Master 1.3.9 installer (PyInstaller, Python 3.7 bytecode; archive
SHA-256 `d59cf1f09c263c22848a8e13f527e21e007087dd206220ce03bf50776d402382`) and its
web driver bundle `app.25de4883.js`. No vendor binary was executed and no vendor
code is included. This project has no hardware capture of the exchange.

Scope is the `0E8D:0703` 2.4G receiver (`AM35_D`) whose product string trims to
`AM Infinity .97`, on its `FF13:0001` collection only. The `FF14:0001` and
`FF15:0001` collections are never opened. A resolved native `pnp:usb` parent is
required, and target collections are counted per parent before the product
string, path or report proof is checked: a duplicate or unresolved parent means
no I/O. Only the descriptor-proven layout is accepted: output report `06` and
input report `07`, each exactly 62 bytes including the report ID.

Before sending, queued interrupt input is discarded with at most 16 reads in
40 ms; failure to see an empty interrupt queue means no send. When the
collection has no interrupt-IN pipe (`dev.read` raises `OSError`/`ValueError`),
the reader proceeds directly to `get_input_report(07, 62)` polling (matching AM
Master `ConnectionManager.read` and `audeze.py`). Each eligible receiver then
gets one write per poll, no retry:

    06 06 80 05 5A 02 00 CF 30 + 53 zero bytes   (62 bytes)

`80` addresses the mouse behind the dongle; `05 5A 02 00 CF 30` is the Airoha
RACE read of mouse battery command `0x30CF`. FOTA, configuration, RGB, DPI and
the dongle's own battery commands are never sent.

Input reports are read for at most 800 ms / 25 reads (20 ms per interrupt read
or 20 ms gap before `get_input_report(07, 62)`; consecutive identical
`get_input_report` snapshots are deduplicated). A report counts
only if byte 0 is `07` and `len = b1 | b2 << 8` satisfies `0 < len <= 59`; its
`len` payload bytes are appended to a stream of at most 4096 bytes. Frames in
the stream are `<05|15> <5B|5D> <len lo> <len hi> <len bytes>` (leading
non-matching bytes are dropped; `len >= 2`). Frames whose bytes 4..5 are
`CF 30` answer the query. A short ACK (`5B`, `len == 3`) is skipped. A full
answer has at least 11 bytes: byte 7 charging (`0` or `1`, otherwise rejected),
byte 8 percent (`0..100`, otherwise rejected), byte 9 health (not shown), byte
10 mouse present. Byte 10 equal to `0` means no mouse is reachable (asleep or
off): no percentage is published, the last reading is shown as cached while the
receiver stays in the USB tree, and it is dropped once the receiver is gone.

## AJAZZ AJ179 NLP (7768:642E)

Issue #1064, candidate evidence level C. Independently implemented from public
[protocol notes](https://github.com/RamonDantasPolicarpo/ajazz-suite/blob/9028eefff6d51bde532f37521c95f62f82061529/docs/protocol/mouse_protocol.md)
and [mouse.rs](https://github.com/RamonDantasPolicarpo/ajazz-suite/blob/9028eefff6d51bde532f37521c95f62f82061529/crates/ajazz-protocol/src/mouse.rs)
at the pinned revision; no vendor implementation or assets are included.
The issue's five-bar display is not hardware confirmation of a percentage.
The public upstream parses a percentage; this project has synthetic evidence only.

Scope is the 7768:642E NearLink 2.4G receiver, interface 1, FFB2:0001,
with a matching MI_01 HID path and resolved native `pnp:usb` parent VID/PID.
Count target collections before checking paths or report proof. Duplicate target
collections block that receiver; any unresolved target parent blocks the poll
because its relationship to the resolved receivers is unknown.
Wired 6D2E, FFB1 DFU, and other identities are excluded.

Windows report sizes use the existing scoped HidP/descriptor helpers. Only
numbered report 06 as the sole IN and OUT report, each exactly 64 bytes including
the report ID, is accepted. Unsupported layouts and an implicit unnumbered
format are conservatively ignored. No Feature report is used.

Before sending, discard already queued input using at most 16 nonblocking reads
and a 40 ms deadline. Failure to observe an empty queue means no send.
Each eligible receiver receives at most one output per poll:
`06 05` followed by 62 zero bytes. A successful full 64-byte write is required;
there is no retry, reset, configuration, firmware command, or additional write.
Reply processing is bounded to 16 reads and 120 ms.

A 64-byte `06 05` status requires at least one nonzero firmware byte at offsets
9 and 10. Offset 12 nonzero means online; offset 13 is 0..100 percent and
offset 14 must be 0 or 1 for a known charging flag. Offline status invalidates
the current percentage, including any pending notification.
During the wait, `06 FA` notifications qualify only when offset 5 is 03,
offset 6 is 1..100, and offset 7 is 0 or 1. Notification zero and other async
messages are ignored. Notifications remain pending while awaiting a preferred
status response. The protocol provides no transaction token; draining excludes
already queued packets, but cannot distinguish an old packet still in flight.
No value is retained across polls.

## Headsets

### ATK N9 headsets (373B:1262, 12D6 and deferred 1204)

**Project verification: C, synthetic tests only; no hardware or network access.**
The independent `atk_headset` reader enables only the N9 V2 Ultimate receiver
`373B:1262` (#233) and N9 V2 ULTRA receiver `373B:12D6` (#175). Initial N9
Ultra `373B:1204` (#172) is a different, serial protocol and remains unsupported.
The three identities are explicitly excluded from Pulsar's broad ATK mouse
fallback, before any output-length probe or I/O. RS7 Air `373B:1258` remains
unsupported as described below. No vendor implementation code was copied.

#### Pinned static evidence and device mapping

Source: the supplied ATK official [web driver](https://v3-hub.atkgear.com/)
3.2.31 snapshot, acquired 2026-11-06 according to the task brief. Inspection
was offline; the vendor scripts were never executed. No licence granting
reuse of the vendor implementation was identified; only protocol facts are
used. All paths below are under `.ai/evidence/atkhub/`.

| Artifact | SHA256 |
| --- | --- |
| `chunks/demoMode.store-DxbvbikM.js` (abbreviated D below) | `c7074e87900c6a5ad7c7cf14a5cb651301db5c596dba047c707e48378811ba5f` |
| `chunks/base-hid-device-LO0Bgz6G.js` (B) | `6167161fbc554e18a07a1ef051a71f0fcee0a2f9030a32b5000440a9453e85c7` |
| `index-CZmQJ_5t.js` | `a50c5a635161e4b90600d54e9a79c435d4cb7f8f3ed78c7912b86f700293f77f` |
| `chunks/keyboard-info.util-BIIiAZ5K.js` | `2c2ba18a25520733e497d4920bc1d057824bd45402f55429f5b9a9f95402bce3` |
| `chunks/keymap-DgEcmce_.js` | `6fc006ea717fb74e350e9481d4b1939142d40c7191ea7f657ea31be5500face6` |

Offsets below are zero-based UTF-16 character indices in the decoded file
(PowerShell/.NET string indexing), **not byte offsets**; literal anchors are
included for independent lookup. The local `chunks.txt` and directory contain
32 JS chunks, rather than the brief's stated 40; some imports are absent.
Claims are limited to the traced files and paths, not the complete application.
REA parsed this tree as inert text, with partial graph coverage (three parse
failures and the semantic node ceiling). Its retained application evidence is
`ev_c7ee1fc64b76b59f44acbe062c0c87c550247c6d76272a003869b53341021a18`, summary
`ev_347c5e384b5c8f3bf189e4a02cd28e8322ceb8ae5e180762647337913d2553f0`.
The following facts were checked directly in the pinned text rather than
inferred from graph omissions.

| Identity | Catalog / controller evidence | Decision |
| --- | --- | --- |
| `373B:1262` / decimal 4706 | D `productId:4706,usage` at 1041170, `controller:wo`, `model:"bolutek"`, N9 V2 Ultimate | Enable receiver only, C. |
| `373B:12D4` / decimal 4820 | Same `controller:wo`, `model:"bolutek"` V2 PRO receiver; #1250 supplies real-hardware `FF82:0001 FF90:0001` collection diagnostics (`"ATK N9V2 PRO dongle"`) | Enable receiver only, C (待实机验证); wired `12D3` remains excluded from both `atk_headset` and Pulsar CompX fallback. |
| `373B:12D6` / decimal 4822 | D `productId:4822` at 1041870, same controller/model, N9 V2 ULTRA | Enable receiver only, C. |
| `373B:1204` / decimal 4612 | D `productId:4612` at 1040567, `controller:yh`, `model:"n9-pro"`, Electron/Windows only, serial options 9600/8N1 | Record only; do not send HID 55 or mouse 08 frames. |
| Other N9 catalog entries | Initial Pro `11CB`/wired `11CA`, initial Ultra wired `1203`; V2 Pro wired `12D3`, Ultimate wired `1261`, ULTRA wired `12D5` | Not enabled by this change. |

The headset catalog's `usagePage:12,usage:1` is a consumer-control discovery
filter, **not** the Windows battery collection. D's Bolutek constants at
740892 (`var yD=85,kz=65424,Cz=1,Sz=65,Iz=65410,Dz=1,WA=63`) and
`connectOtaDevices` at 742446 explicitly map same-VID/PID `FF90:0001` to the
bidirectional report-`55` handle and `FF82:0001` to firmware output report `41`.
The input handler at 744276 also checks report ID `55`. This unsafe OTA path
is inspected only to establish channel identity; **none of it is called**.
The HubKeyBindings selector at D 1519395 independently searches Input report
`55` and falls back to `FF90:0001`. These facts corroborate the two collections
reported in #175/#233 without assuming all 373B receivers share a protocol.

#### V2 battery frame, parsing and session boundary

D `var Az=63` at 726108 and `wo=class Uk` at 726954 allocate a zeroed 63-byte
payload. `getDeviceInfo` at 727406 sets GetBattery `65` and the endpoint byte;
`Gz.processDeviceInfo` at 760068 calls it with `bd.Headset == 1`. `wo.send` /
`bz.promiseRun` use output `sendReport(85, payload)`, not a feature transfer.
The exact hidapi request, including report ID, is:

```text
55 65 01 [61 zero bytes]                 (64 bytes total)
```

No checksum, sequence number, authentication token or preliminary identification
is present in this getter. `wo` inherits B's open/listen lifecycle; B's
`async connect(){await y(this.device)}` only opens the handle. The `wo`
constructor starts `regBindDevice()` (D 732426), an asynchronous local
`bolutekTools` IPC call for audio registry settings, catches failure and does
not await it or gate `getDeviceInfo` on it. That native implementation is not
in the snapshot. We neither invoke it nor claim its effects are read-only.
There is no demonstrated device-side handshake dependency in the inspected
battery path; standalone reads with the vendor application closed remain
unverified on hardware. `requiresDriver` in the catalog is not proof that a
HID battery query requires the vendor's audio driver or registry writes.

D `wp=` at 720935 defines the battery states; `function Ok(t)` at 721962
accepts command `65` only when the input **payload** has at least 21 bytes.
It takes payload byte 1 as percentage and byte 2 as status. Including the HID
report ID, the reader interprets:

| Raw bytes | Meaning / local handling |
| --- | --- |
| `[0]=55, [1]=65, [2]=0..100, [3]=02` | Online, discharging; show percentage. |
| Same header, `[3]=03` | Online, charging; show the reported percentage. |
| Same header, `[3]=04` | Online, full; charging flag false, as in the official parser. Do not force the reported percentage to 100. |
| Same header, `[3]=1A` | Official `Unknown` state maps to offline; stop with no reading. |
| `[0]=55, [1]=0A, [2]=01` | Explicit disconnect event in `bz.onDeviceToHostReportReceived`; stop with no reading. The inverse connect event is not battery evidence. |
| Other state, invalid percentage/header/length, silence | No new reading, no error. In particular `00` is not an accepted ATK state. |

This deliberately does not reuse MCHOSE's `00/03` external-power semantics,
despite the identical request prefix. The vendor parser checks no checksum;
we do not invent one. Its remaining status bytes describe EQ/audio/light and
firmware versions, which the battery reader does not act on.

`topology.discover` obtains report sizes without commands, only for the two
exact IDs on `FF90:0001`. A unique collection with descriptor-proven Input
and Output report `55` is required before opening for I/O. Output must be
64 bytes. The input length must be proven per report, equal its collection
maximum and in **22..64 bytes** including ID: 22 follows the vendor's minimum
21-byte payload, and 64 is a conservative local ceiling, not a captured input
length. Each accepted reply must exactly match that runtime length. Unknown,
split/ambiguous descriptors and incompatible lengths fail closed; no sibling,
feature, mouse or serial fallback is attempted. No actual descriptor was
available to confirm that these guards pass on either receiver.

One output query is followed by at most one second / 32 input reads; short
writes are not retried. Off/disconnect/silence returns an empty reading list,
not 0%, a synthetic error or a fresh disconnected card. Existing engine
history may remain unconfirmed until the receiver disappears. No wake or
configuration command is sent to obtain a reading.

The engine exposes the reader's existing fixed safety reasons and numeric
report proof in diagnostics JSON, including across the isolated reader boundary.
When a poll has no valid reading, compact feedback shows a fixed reason of at
most 48 characters (for example, unproven reports, missing/ambiguous collection,
unresolved physical parent, enumeration/I/O failure, short write, offline or
rejected/no reply). A successful poll clears that summary. These notes do not
become engine errors or increase failure/backoff counts, and do not expose paths,
serials, product strings, exception text or raw packets. This supplements #175's
blank unavailable reason only: synthetic tests do not establish that the real
`373B:12D6` descriptor passes the guards or that 2.4G battery reads work. History,
charging and connection semantics, protocol I/O and verification C are unchanged.

#### Commands excluded from the implementation

All V2 frames below use report `55` unless stated otherwise. Command values
come from D's `qi` enumeration and `wo` methods at 720k..732k; they are not
part of the allow-list. Only the fixed `55 65 01` query above is exposed.

| Operation | Excluded command / path |
| --- | --- |
| EQ / parametric EQ | `21 01 ...` (`setEqMode`); `68 ...` (`setPeqPoint`, `setPeqMultiPoints`). |
| Lighting | `01` run, `02` stop, `03` configure, `04` data, `05` end; hub light `0E 01 ...`. |
| Audio / events / timing | Sidetone `07 01 ...`, surround `08 ...`, spatial `09 ...`, key event `0F ...`, auto-power-off `23 01 ...`, prompt volume `24 01 ...`; all registry/audio setters. |
| Factory reset | `22 01 ...` (`factoryReset`), plus its local registry-reset path. |
| Firmware mode and data | D `enterUpdate` at 742978 sends raw `55 55 <target> 00 ...` on FF90. Firmware data is report `41` with 63 payload bytes on FF82. Neither collection probing for OTA nor any updater lifecycle is reused. |
| Pairing | No separate exact pairing request was established in these inspected N9 classes. Do not infer an opcode or invoke key events/reset/OTA as pairing or initialization. |
| Other reads | Version `AA`, EQ/PEQ/configuration getters and hub-info `10` are unnecessary for battery and never sent. |

#### Deferred initial N9 Ultra and keyboards

Initial N9 Ultra uses D `yh=class extends Uz` (749754), with serial base `t_`
and options 9600 baud, 8 data bits, no parity, one stop bit, no flow control.
`getBatteryInfo` (752919), `runCmd` and `dr.createBatteryInfo` (754640) establish
64-byte **serial** packets: battery `02 00 03` + 61 zeros, connection status
`02 00 04` + 61 zeros. `createData` removes the first three bytes; data[1]
(raw byte 4) contains percentage in bits 0..6 and charging in bit 7. Status
data[1] equal to 1 means connected. The UI first checks status, then battery,
and rounds values above 89 to 100; that UI policy is not a measured precision.
These bytes are not HID reports and prove no `FF02:0002` report ID/size or
safe HID bridge for #172. The desktop follow-up below establishes the Web
Serial association/open path, but still no HID battery transport for `1204`.
Its serial EQ writes (command `03`, subcommands `20/21/22`), microphone writes
(`02`, `20..24`), effect writes/reset (`04`, `20/21`) and surround writes (`05`,
`20/21`) are excluded; no exact initial-N9 pairing, lighting, hardware factory
reset or firmware frame was established in this inspected serial path.

RS7 Air `373B:1258` maps at D `productId:4696` (158274) to `mn`, BITYUAN,
`FF60:0061`, with `custom Ac` naming ATK RS7 Air. The `mn` controller's
`async getPowerInfo(){return this.result()}` at 123446 is empty. Its 32-byte,
report-0 configuration transport is not battery evidence. Do not send its
reset payload `03 96 15`, lighting writes `07 41 ...`, key/macro/calibration,
storage or OTA operations to discover battery state.

#### Desktop ASAR follow-up (2026-11-06)

The supplied ATK Hub 3.2.31 Windows installer was unpacked before this task;
its two ASARs were parsed offline with Python as data. No installer, vendor JS,
native module, device operation or network request was executed. The outer
`package.json` confirms version `3.2.31`. The source URL supplied by #172 is
`https://bpcdn.atkgear.com/device/update-v3/win32/atk-hub-3.2.31.exe`;
that URL was not fetched or independently authenticated in this task.

Paths in this table are relative to `.ai/evidence/atkhub/desktop/resources/`.
ASAR JSON starts at byte 16; member data starts at `8 + uint32le(bytes[4:8])`.
Member offsets are relative to that data start. Every desktop source offset
below is a **zero-based UTF-8 byte offset within the named member**, unlike
the earlier web snapshot's character offsets. These are protocol observations,
not copied vendor implementation code or observations of device execution.

| Artifact / member | SHA256 |
| --- | --- |
| Outer `app.asar` | `53806badedf6341e36d8dc6e388f38988c6274a407c0f07b589934fcafbf9b0a` |
| Renderer `main/app.asar` | `edf329a0b8fb425cede4c2b35c454c10796eab30d576cca93db95eb2b7bd7f8a` |
| Renderer `static/demoMode.store-BX86g6j2.js` (DD) | `5c69a081180aec8bcb6213a0e08a89c80d24c9b99d6cd33ae953e2448da5275e` |
| Renderer `static/filter-Ch93_xPk.js` (NF) | `35eac998392c5652a60169e1ef4d6bf560211b0031c670464948ca1c31d3be00` |
| Renderer `static/base-hid-device-DSGIfKq_.js` (DB) | `4ccf6eadca09f973a0ac6fedbcc9197e279271b9b2910f044cf45a916cf1e7ff` |
| Renderer `static/keymap-CHSYV07T.js` (DK) | `da804dfd0bce437bb391644bf98e59b7363ebcfca19033d2980cdfa34d18b557` |
| Outer `dist-electron/main/index.js` (DM) | `fa497264847977f63386b584e93a0f4b0f93a3dfb8dcd57ae9a04fe5344a5bf2` |
| Outer `dist-electron/threads/HidDevice.worker.js` | `ad6ee3e01a16da6920ebf2ead549d90e69f7c7f09cf498e629d9988a99c48aa7` |

**Initial N9 Ultra `373B:1204`: still deferred.** DD's `productId:4612`
at 1733807 maps to `uj`, `n9-pro`, Electron/Windows only. `000C:0001` is
the discovery filter; it is not a battery HID collection. `getSerialPort`
at 169760 chooses the first `navigator.serial.getPorts()` entry whose
`getInfo()` USB VID/PID match. It does not establish a Windows COM path,
physical-parent uniqueness for two identical receivers, or any relationship
between that serial port and the reported `FF02:0002` HID collection.

The serial base `hg` at DD 164878 opens at 9600/8N1, no flow control
(catalog bufferSize 4096). `cj.connect` at 1068976 only opens and starts
reading; `writeSerialData` at 1071349 writes to the Web Serial writer. No
authentication or device-side initialization command appears in this chain.
DM's general Electron permission callbacks at 1129671/1129747 allow access;
they are not HID-to-serial bridge implementations. OS driver/port availability
and operation with the Hub closed remain unverified.

DD `aj`/`ij` at 1067494/1067824, `getBatteryInfo` at 1075247 and `runCmd`
at 1075448 confirm the serial frames (not HID report IDs):

```text
02 00 03 [61 zero bytes]     battery, 64 serial bytes
02 00 04 [61 zero bytes]     link status, 64 serial bytes
```

`createData` at 1077208 splits `[length, command, subcommand, data...]`;
`createBatteryInfo` at 1076957 reads raw byte 4, low seven bits percentage,
bit 7 charging. `createStatus` at 1077105 takes raw byte 4 equal to 1 as
connected. DD 1082730 checks status before battery and rounds levels above
89 to 100 for the UI. The source parser does not validate response command,
subcommand, checksum or percentage range: `cj.handleSerialData` at 1070535
resolves the oldest pending request. Its local request counter is not on the
wire. Partial serial data can be delivered after 50 ms, and retries are
vendor policy, not evidence for safe HID framing. No HID request, reply
report ID, descriptor size or safe HID handshake is established for `1204`;
`atk_headset` and Pulsar continue to exclude it.

All N9 serial setters remain forbidden: command/subcommand `03/20..22`
(EQ), `02/20..24` (microphone/monitor), `04/20..21` (effects/reset),
`05/20..21` (surround), and local audio volume/mute/registry writes. These
enums follow DD 1067824 and the `uj` methods at 1072088 onward. No exact
initial-N9 pairing, lighting, hardware-reset or firmware frame was established;
V2 Bolutek update commands must not be transplanted to this receiver.

**RS7 Air `373B:1258`: still deferred.** DD `tg` at 155174 names RS7 Air;
the PID entry at 159780 maps to BITYUAN `Tv`, collection `FF60:0061`.
`Tv.getPowerInfo` at 124768 still returns only `this.result()`, without a
request or battery data; `startCorrespond`/`endCorrespond` at 124896/124941
are also empty. Its initialization at 96118 only assigns row/col/custom.
The `vv`/`Hh` transport (86457/10211, size at 10785) sends 32-byte report-0
configuration payloads; that does not establish battery framing or descriptors.
A bounded search of outer application JS found no additional RS7 battery path;
native dependencies were not executed or exhaustively decompiled.

Forbidden RS7 payloads include factory reset `03 96 15` (DD 29659),
backlight `07 41 ...` (26471), logo/side lighting `03 96 21/27 ...`
(31972/33335), calibration reset `03 96 08 <00/01/02>` (40159), calibration
start/finish `03 96 18/19` (57327), and persist custom light `03 96 12`
(53602). The OTA path at 181833 constructs `F1 02 F3` plus 61 zeros;
it is not a battery initialization. DK's enums at 8817/11185 also declare
configuration `03`, keymap `05/13`, keymap reset `06`, lighting `07/20`,
save `09`, EEPROM reset `0A`, boot jump `0B`, macro write/reset `0F/10`;
not every declared operation was traced to an RS7 caller. None is sent.

The third desktop candidate, NANO `373B:1216`, has a separate mouse protocol
and is implemented as described [below](#atk--vxe-nano-receiver-373b1216).

#### Other deferred keyboard candidates

Other keyboard candidates are recorded, not enabled: D `c3` / `controller:ps`
at 542184 maps HFD A87 PRO `111E/111F`, A87 Ultra `1231`, A98 `114D/114E`
and A98 Pro `1151/1152`, all VID `373B`, collection `FF60:0061`. Its `XN`
getter at 205184 sends report-0 payload `02 96 24` + 29 zeros; payload bytes
3/4 are level/charging, with nonzero charging hiding percentage. `ZN` queries
connection using payload `AA FD` + 30 zeros, status byte 2 equal to 1/2 for
connected/disconnected. Numeric constants are in `keyboard-info.util` at
95813/97180/98060/98817. Input size, complete response validation and startup
dependencies were not closed in this review; output size alone proves no input
length. RS6/RS8 Neo's separate mixed/obfuscated BYKB `getBatteryStatus` path
was not fully traced. None supplies missing RS7 Air evidence. Other headset
controllers (Mercury/Ttgk/Ktmicro) are also not declared battery-compatible
from configuration methods or placeholder power values.

#### Validation and remaining boundaries

Synthetic tests cover exact bytes, all documented V2 battery states, malformed
and unrelated replies, runtime per-ID length proof, collection/identity gates,
bounded reads, short writes, handle closure, and absence of every non-battery
send/feature call. Fake Windows descriptor tests check discovery, cache reuse
and recovery without hardware I/O. Registration, the offline ID index, grade C,
scoped headset output and no-error empty readings are covered at the bridge.
`device_pack.py` receives only the provider name in its existing brand-disable
allow-list to preserve registration invariants; no configurable protocol is added.
The generated compatibility section is synchronized without changing its manual
introduction. The required offline suites passed: 722 engine tests and 350
project Python tests, including existing ATK/Pulsar coverage. The latter
reported ResourceWarnings from the unchanged issue-digest file writers;
there were no test failures.

Actual report descriptors, fresh percentage accuracy, cold independent reads,
charging/full transitions, power-off/sleep/wake, unplug/replug, concurrent vendor
software and the native UI remain unverified. No acceptance is inferred from
static protocol recovery or synthetic success.

### MCHOSE V9 PRO (291D:385D)

**Project verification: C, pending hardware validation.** This project implements
only `FF90:0001` with known input and output lengths of exactly 64 bytes (including
report ID `55`). Unknown/mismatched lengths cause no request. Physical receivers
remain distinct; `FF22` and `FF82` are not battery targets. The separate Turbo+
identity now reuses this reader under the evidence and limits below.

One output request `55 65 01` plus 61 zero bytes is followed by input reads on the
same handle, within a one-second deadline and at most 32 frames. Non-battery
frames such as `55 11` are skipped. A full `55 65` response uses byte 2 for the
percentage and byte 3 for state: `02` accepts only 0-100; `00`/`03` signal external
power with `level=None` (charging-compatible flag true, unable to distinguish
charging from full while plugged in); `1A` explicitly signals offline with no
percentage. An explicit unknown percentage clears the old value in the engine.
The official M HUB BLK parser maps status 04 to full. Its createReadBatteryCommand and parseBatteryResponse use the same 55/65 exchange as this reader. For a 291D:385D whose product name is MCHOSE V9 PRO, MyFinder accepts 04 as online and no longer charging. It displays 100% only if the device supplies 100. The existing 00/03 external-power behavior is preserved. An actual 20% discharge reading appears in #546. The absence of a reply on #305 remains open. [M HUB source, BLK parser near offset 459499](https://www.mchose.com.cn/assets/main-DCRwBIvm.js) · [Observed 20% reading](https://github.com/wushuai0802/myfinder-device-battery/issues/546) · [Silent receiver](https://github.com/wushuai0802/myfinder-device-battery/issues/305)

Other states and invalid lengths/percentages are diagnosed and rejected. Silence
does not prove power-off. No EQ, firmware-update or alternative battery commands
are sent, and no speculative checksum is added.

#### Receiver firmware prerequisite (M HUB / issue #305)

The supplied M HUB bundle (identity and static-analysis limits in the
[BY section](#mchose-by-keyboard-receiver-3554fa09)) classifies V9 PRO as BLK P8
only at receiver firmware **0008 or later**. UTF-16 anchors:
`P8_MIN_RECEIVER_VERSION_BY_MODEL_KEY` / `resolveAudioBLKBaseType` near `607996`,
and `initializeBLKHeadsetState` near `626466` read the receiver version before
attempting battery. This threshold is for `291D:385D` only; no new gate is
applied to Turbo+.

`createReadFirmwareVersionCommand` (`461240`) is the read-only
`audio.blk.readFirmwareVersion` operation, target `RECEIVER=1`. It sends Feature
report `AA` with 63 data bytes: full hidapi frame `AA 01 01` + 61 zero bytes.
The transport (`429157`/`429461`) waits 300 ms then reads Feature `AA`;
`parseFirmwareVersionResponse` (`461695`) requires `AA 01` and concatenates
the **decimal representations** of full-frame bytes 2..5. `00 00 00 08` means
`0008`; this is not a hexadecimal/BCD or little-endian integer conversion.
The official parser accepts at least six bytes; this implementation requires
the descriptor-proven full 64 bytes, valid byte values and rejects the exact
query echo. No response checksum is checked by the official parser.

M HUB selects a firmware endpoint by Feature report `AA`, not a hardcoded
usage page. #305 identifies an `FF22:0001` sibling with Feature maximum 64;
it does **not** prove its report ID. The local conservative gate requires one
same-physical-receiver `291D:385D / FF22:0001` collection with descriptor-proven
single Feature `AA/64`, obtained passively by topology. Only then is the
read-only version query allowed. Only a successfully read version below 8 blocks
the battery query and exposes `接收器固件低于 0008，官方驱动也不支持电量` in reader health.
Unknown/missing/ambiguous descriptor or invalid, silent or failed version reads
instead retain the 1.3.9 `FF90` battery exchange, with the diagnostic
`接收器固件版本未知，按原方式查询`. Versions >=8 also permit the existing exchange.
Both known versions and unknown results are cached by `(physical, FF90 path)`
until that receiver path disappears from the inventory; replugging reads the
version afresh. Repeated polls do not retry Feature `AA`, including when an
unknown result is cached. No updater, configuration write or speculative `FF82`
fallback is added.

#305's actual firmware and Feature report ID remain unknown. Static code and
synthetic tests establish this behavior, not that the reported receiver is old or
that upgrading it would fix its silence. Independent hardware reads, concurrent
M HUB ownership, firmware response freshness and final UI remain unverified.

Sources: [rafagfran hardware/caps report](https://github.com/rafagfran/mchose-v9-pro-battery-tray#protocolo)
([MIT](https://github.com/rafagfran/mchose-v9-pro-battery-tray/blob/main/LICENSE));
[Device-Battery-Info issue #24](https://github.com/PyFlat/Device-Battery-Info/issues/24)
and [parser](https://github.com/PyFlat/Device-Battery-Info/blob/main/src/DeviceBatteryInfo/Sources/Mchose/MchoseProtocol.cs)
([MIT](https://github.com/PyFlat/Device-Battery-Info/blob/main/LICENSE)). The issue's
user captures have no separately identified licence. The
[JoaoKSS Linux source](https://github.com/JoaoKSS/MCHOSE_v9_PRO_Controller/blob/main/mchose_qt.py)
corroborates only the battery frame; no licence was found, and no implementation
or extra commands were copied. See [research section 4 and S8-S10/S14](research/p2-protocols.md#4-mchose-v9-pro-291d385d可限定实现)
for evidence limits. Upstream hardware evidence does not count as this project's
acceptance. Independent reads with the vendor app closed, charging/full/unplug
transitions, power cycling, receiver replugging and final UI still need hardware
validation. The current native UI requires a fresh numeric level to display its
charging indicator, so the engine's external-power flag with an unknown percentage
is not yet displayed there; native UI changes are outside this provider task.

### MCHOSE V9 Turbo+ (3837:600A)

**Project verification: C. Source: 用户实机抓包，#61 (2026-11-04).** The user's
capture identifies the 2.4 GHz headset receiver as `3837:600A`, product
`MCHOSE V9 Turbo+`, manufacturer `C-Media Electronics Inc`. Interface 0 has
`FF21:0001` (input/output 2/2), `FF22:0001` (0/0), `000C:0001` (3/0),
`000B:0001` (3/3), `FF90:0001` (64/64), and `FF82:0001` (64/64).
Only `FF90:0001` with exact 64/64 lengths may receive the V9 PRO battery query
`55 65 01` plus 61 zero bytes. Unknown or mismatched lengths cause no I/O.

Two queries returned `55 65 50 02` followed by zeros: **80%, discharging**,
matching the actual headset. Charging/external power (`00`/`03`) and power-off
(`1A`) were **not hardware-tested on Turbo+**; their handling is inherited from
V9 PRO above. Silence still does not prove power-off. This capture establishes
discharge only, not percentage resolution, state transitions or final UI behavior.

The simultaneously connected `3837:6008`, product `V9 Turbo`, manufacturer
`wch.cn`, is a **lighting device**, not another battery target. It is not added
to any reader. Both `3837:600A` and `3837:6008` are excluded from the mouse
provider's broad `3837` scan before any I/O, regardless of their collections or
report lengths, with the reason recorded in diagnostics. No mouse feature,
lighting, EQ or firmware commands are sent. The implementation reuses the
existing local reader from protocol facts; no code is copied from the issue.

### MCHOSE X9 (3837:6045)

**Project verification: C.** M HUB 官方 bundle（BLK profile）+ #103/#308/#468/#777 诊断。无实机回复，充电、休眠、满电未验证。[M HUB 分包](https://www.mchose.com.cn/assets/main-DIt5vAcV.js) · [调查记录](research/mchose-2026-11.md) · [#103](https://github.com/wushuai0802/myfinder-device-battery/issues/103) · [#308](https://github.com/wushuai0802/myfinder-device-battery/issues/308) · [#468](https://github.com/wushuai0802/myfinder-device-battery/issues/468) · [#777](https://github.com/wushuai0802/myfinder-device-battery/issues/777)

Only the original 2.4 GHz receiver with product name `MCHOSE X9` after trimming and case folding is eligible. Each physical receiver must have one `FF90:0001` collection with input and output lengths of 64 bytes. The reader uses the existing BLK battery query. M HUB lists firmware floor `0000` in `p8VersionConfig` and `enableBatteryConfig`, so X9 skips the FF22 firmware exchange. Status `04` does not display a percentage.

### Astro A50 Gen 5 (Logitech 046D:0B1C)

**Connection:** Base station

The station's own vendor collection (usage page 0xFF32 / usage 0x0074): 64-byte reports, report id 0x02, `02 0c <len> 00 <cmd> <handle>`. Battery command 0x06 answers with the level in byte 6 and byte 8 set while the headset sits on the dock (charging). The protocol is HeadsetControl's, reverse-engineered from G HUB captures and verified on this USB id; it is neither HID++ nor the A50 X's Centurion protocol. **Unverified** - no A50 was on hand, so a level out of 0..100 is refused rather than shown

### Audeze Maxwell

**Connection:** 2.4 GHz dongle (3329:4B19) and USB-C cable (3329:4B1A)

The vendor collection (usage page 0xFF13): the sequence HeadsetControl uses, whose answer carries the battery as attribute 0x0CD6 (`05 5D <len> 00 D6 0C <percent>`). One packet is enough — the query for that attribute is answered with the marker on its own (0.19 s against 1.48 s for the whole sequence) — with the full sequence as the fallback. Dongle and cable are one headset and share one icon; charging is inferred from the cable answering, so the icon breathes while it sits on USB-C. With the headset switched off the dongle keeps answering with the last value it held, so the provider goes by the dongle's own product string — `"Audeze Maxwell Dongle"` with no headset linked, `"Audeze Maxwell HID"` with one — and reports nothing: the icon leaves the tray the way any switched-off device does

### Corsair Void v2 Wireless, Virtuoso Max Wireless, HS80 Max Wireless

**Connection:** Wireless receiver (1B1C:2A08, 1B1C:2A02, 1B1C:0A97)

The receiver's vendor collection on interface 4: 65-byte writes `00 02 <endpoint> 02 <cmd>`, endpoint 0x08 the receiver and 0x09 the headset, and 64-byte replies. After a minimal wake handshake (the one HeadsetControl uses, which avoids the pop of switching the headset into software mode), battery command 0x0F answers with a 16-bit value in hundredths of a percent at bytes 4-5. **Unverified** - no Corsair headset was on hand; the receiver sometimes answers with something other than a level, so that is retried and then refused rather than shown

### Corsair Virtuoso RGB Wireless SE / XT

**Connection:** Slipstream receiver or USB cable - SE `1B1C:0A3E` receiver / `1B1C:0A3D` cable / `1B1C:0A40` the newer Slipstream Multi-Device receiver (#204); XT `1B1C:0A64` receiver / `1B1C:0A62` cable

The routed exchange the Dark Core row describes, framed on report `0x02`: the request is a 64-byte report - `02 <target> <command> <property>`, target `0x09` the headset behind a receiver, `0x08` the device itself, command `0x02` "get property" - answered on report `0x01` with `01 01 <command echo> <status> <value:4 LE>` (`00` ok, `05` no such property, `09` refused). Property `0x0F` is the level in tenths of a percent and `0x10` the charge state (1 = charging). The wired ids read with target `0x08` first and the receivers with `0x09`, each with the other as the fallback; reads need neither a session nor software mode (HeadsetControl notes only writes need software mode), and the headset's unsolicited volume reports (report id `0x0E`) are not replies and are skipped. On Windows the frame goes out bare - the 64 bytes with `0x02` first; every report-id-prefixed form is refused with `0x57` (#204, measured on the `0A40`). One icon covers a product's receiver and cable ids together, and a reading that reports charging wins the merge. Source: HeadsetControl's reworked Virtuoso XT/SE device ([#570](https://github.com/Sapd/HeadsetControl/pull/570)), with its four XT/SE ids run on its author's hardware per the #568/#570 discussion, plus the `0A40`'s end-to-end measurement with @jeffpeng3's probe runs (#204: 96 % in both states, charge `0x10` = 1 on the cable). **Confirmed in the app on the `0A40`** - @jeffpeng3's run read 97 % over the receiver (the level frame `01 01 02 00 ca 03` twice, identical) together with the charge state; the four XT/SE ids have not answered a HaloBattery build yet and stay marked unverified

### HyperX Cloud Alpha 2

**Connection:** 2.4 GHz station (03F0:08BE - the station's other function, 03F0:0ABE, is the audio-only "Chat" half and has nothing to read)

The battery collection is picked by usage page, 0xFF13:0xFF00. A 64-byte output report `50 02 00 00 ...` is answered by the input report starting `51 02`: the level is index 2 as a plain percentage, and bit 7 of index 6 was set after a recharge and clear before it, so it is shown as charging. Both were taken from two USBPcap captures of NGENUITY attached to issue #26, at 51 % and 67 %, and matched to the percentage NGENUITY displayed at the time; the `61 02` frame is byte-identical across the two states, so it is not the battery, and a level above 100 is refused rather than shown. **Confirmed on real hardware** by @azizen12 - the percentage was right on the station's first test. With NGENUITY running the station also emits thousands of `ff 01` / `44`-`45` housekeeping frames (its diagnostics showed the app reading only those); stale reports are therefore drained before the request and the reply is read until it arrives, so the two applications can run side by side - both states confirmed by @azizen12 on the final build. Credit for the captures: @azizen12.

### HyperX Cloud II Core Wireless

**Connection:** 2.4 GHz dongle (03F0:0995) or its second mode (03F0:0795)

The same `66 <cmd>` 62-byte exchange as the Cloud III Wireless row, from @dantifrice's USBPcap capture of NGENUITY in [#155](https://github.com/HeyOkay/HaloBattery/issues/155): NGENUITY wrote `66 89` to interface 3 as an output report and the dongle answered `66 89 0e d7 30 ...` (48 % - the level at byte 4, bytes 2-3 non-zero, as the reference parses it), and `66 8a` was answered `66 8a 00 00` (off the cable). **Verified on hardware** in the reporter's run: the icon read the level, and while charging both ids answer at once with the same reading (0995 and 0795) - they share one icon, with the charging reading winning

### HyperX Cloud II Wireless

**Connection:** 2.4 GHz dongle (03F0:0696, and 03F0:018B on the newer dongle revision)

The vendor collection, picked by usage page rather than position (0xFF90:0x0303): the dongle carries four collections on the one interface, so the first one is not the right one. A 52-byte output report `06 ff bb <command> 00` is answered by 20 bytes echoing the command: command 0x02 carries the level in byte 7 (voltage in bytes 5-6), command 0x03 reports charging in byte 4 - the same exchange HeadsetControl uses for these two product ids. **Unverified** - no Cloud II Wireless was on hand, so a reply that does not echo the command is ignored and a level above 100 refused rather than shown

### HyperX Cloud Flight Wireless (0951:16C4 / 1723)

The original Cloud Flight uses the `FF53:0303` or `FF90:0303` vendor collection,
not the Cloud Flight S protocol. The read-only query is a 20-byte output report
`21 FF 05 00 ...`; a 15- or 20-byte reply returns battery voltage as big-endian
millivolts at bytes 3-4. Values above `0x100B` are treated as charging; otherwise
the voltage is converted with the HeadsetControl Cloud Flight curve. The command,
both Kingston receiver PIDs and curve are independently documented by
[HeadsetControl](https://github.com/Sapd/HeadsetControl/blob/1d2ccd1412246d85b2f8733d739cc865ba466aab/lib/devices/hyperx_cloud_flight.hpp)
and the MIT-licensed `kondinskis/hyperx-cloud-flight` implementation.

**Confirmed on local hardware:** the installed HyperX Ngenuity Cloud Flight module
enumerated `0951:1723`; its `FF90:0303` descriptor declares 20-byte input/output
reports. A live `21 FF 05` query returned `21 FF 05 0F 76 ...` (3958 mV), which
the same curve converts to an estimated 95%. This was read while Ngenuity was
running; its displayed percentage was not compared. Charging transition and the
older `16C4` receiver remain untested here. Charging replies clear the percentage
because voltage under charge cannot reliably estimate the remaining capacity.

### HyperX Cloud III S Wireless

**Connection:** 2.4 GHz dongle (03F0:02CC, and 03F0:06BE which the reference also lists)

Another protocol again (LennardKittner/HyperHeadset's `cloud_iii_s_wireless`, and NGENUITY's USB traffic from HyperHeadset #36): a 64-byte *output* report `0c 02 03 01 00 <cmd>` (byte 3 = 01 only reads; the dongle ignores the same bytes as a feature report), command 0x06 for the battery and 0x48 for charging; the answer is input report 0x0C with the command in byte 5 and the value in byte 6 (0xFF = no value). The request goes to the collection that takes output report 0x0C, and all the dongle's collections are read for the answer. **Verified on hardware** in #106 (02CC): 89 %, the same level as NGENUITY; and in #156 (06BE), the level and the charging state

### HyperX Cloud III Wireless

**Connection:** 2.4 GHz dongle (03F0:05B7, 03F0:0C9D which the reference also lists,
and user-verified 03F0:0FCC from #186)

A different protocol from the Cloud II: the vendor collection is `0xFF13:0x0001`, a 62-byte `66 <command> 00 ...` packet goes out (0x66 is the report id) and 62 bytes come back whose second byte is either the command echo or the matching response id - `0x89`/`0x0D` carries the level in byte 4 (only when byte 2 or 3 is non-zero), `0x8A`/`0x0C` carries charging in byte 2 (0 not charging, 1 charging, 2 fully charged). Taken from LennardKittner/HyperHeadset, which lists this product id; that project also documents that some HyperX dongles accept these packets as **feature reports** only on Windows (`write()` fails with "Incorrect function" and the packet is retried with `send_feature_report`, which the diagnostics say either way).

**用户实机验证，#186；充电态和满电未实测。** On 1.3.8, the
`03F0:0FCC` receiver's interface 3 exposes consumer (`000C:0001`), telephony
(`000B:0005`) and vendor (`FF13:0001`) collections. The user sent the existing
`make_request()` 62-byte output reports to the vendor collection: `66 89 ...`
returned `66 89 0F CF 5A` (90%), and `66 8A ...` returned `66 8A 00`
(not charging). `write()` accepted 62 bytes; no feature fallback was used.
After adding the PID, the user's panel showed 90% and not charging, and two
background polls remained current/fresh. This is the same request/parser as
`05B7`/`0C9D`; all three IDs use the existing `hyperx:05b7` icon key. Evidence
remains level C: active charging, full charge and a comparison with NGENUITY
were not tested, and this change has no new local hardware verification.

### JBL Quantum 910 Wireless

**Connection:** 2.4 GHz dongle (0ECB:2088)

The receiver exposes one vendor collection, `ff13:0001` (interface 5 on a real unit), and the headset pushes its own reports there; there is no request to send. The battery arrives as report 0x08 with the level in byte 1 - the pattern plugato/JBL_Baterry_Monitor confirmed on this USB id - and report 0x2f is the microphone mute state. The headset can stay quiet for long stretches, so the last level heard is kept and shown greyed out until something arrives. **Confirmed on a real unit**: the provider finds the receiver, matches its collection and shows the level as soon as the headset reports. That report is an event - on the unit tested it arrives when the headset is plugged into its charger (a capture read 95% at the moment JBL's own app said 95%), and pressing the buttons or the volume rocker does not produce it - so the last level heard is kept and shown greyed out until the next one. The receiver also pushes a power report (0x09 - byte 1 is `0x00` when the headset is switched off and `0x01` when it is on, confirmed on a real unit - plus a 0x02 frame); none of them is a level, and a headset last seen switched off says so in the diagnostics rather than only "nothing heard"

### Logitech G PRO X 2 LIGHTSPEED

**Connection:** 2.4 GHz receiver (046D:0AF7)

Not HID++ on ff43: Logitech's "Centurion" transport on the vendor collection `ffa0:0001`, report 0x51. The app lists the receiver's features, reaches the headset through the receiver's bridge feature (0x0003), lists the headset's features and reads its battery feature 0x0104 (percent, charging state), all with read-only functions. From Solaar (tested on this headset) and HeadsetControl; firmware without 0x0104 gets HeadsetControl's fixed request. Confirmed on hardware in #103 (75 %, level and charging equal to G HUB)

### Razer Barracuda Pro (2.4 GHz)

**Connection:** 2.4 GHz dongle (1532:053a)

Its receiver publishes two collections and neither answers the standard Razer mouse request this app sends. The headset speaks the "PA" protocol instead: 64-byte vendor frames, `P`,`A` out and `P`,`I` back, battery command `0x21` with the level in the reply's data byte, charging `0x2A`. Decoded from a USBPcap capture of Razer Synapse on a real unit (it read 34%), then confirmed on hardware with @phl23's own Barracuda Pro: the level tracks (27% at the test), charging follows the charger, and a switched-off headset reports "no link" rather than a stale value. Over Bluetooth Windows reports the level itself.

### Razer BlackShark V2 Pro (2020)

**Connection:** 2.4 GHz receiver (1532:0528)

Uses a 64-byte feature report `0xFF` on usage page `0xFF00`, with request
`FF 0A 00 FD 04 12 F1 02 05`. Reads the device-reported level and power state.
Observed states are on battery (`0x01`), low battery (`0x02`), then very low battery (`0x03`),
charging (`0x09`) and charge complete (`0x06`). An unknown state keeps a fresh
battery reading visible and marks the charging state as unknown. Stale replies
are rejected. The charging cable (1532:052E) is skipped to keep one icon;
the receiver must remain plugged in.

**The device-reported battery percentage is imprecise and should be treated as
a rough indication of charge, not an exact measurement.** Observed discharge
levels were 100 -> 80 -> 50 -> 30 -> 10, with no intermediate values.
The full set of levels and their thresholds have not been established.
Connecting the charger produced an immediate jump from 10 to 80, so the reported
percentage during charging is unreliable. At charge completion the receiver
reported 100, which remained 100 after unplugging. The application currently
hides the unreliable level during active charging and shows the charging state.
On battery and after charge completion, it displays the reported level unchanged.

### Razer BlackShark V2 Pro (2023)

**Connection:** 2.4 GHz receiver (1532:0555)

The headset's own "PA" protocol: output reports 0x02 on the vendor interface 0xFF00, remote mode 0xE1, commands 0x21 (battery) and 0x2A (charging)

### SteelSeries Arctis and GameBuds (other models)

**Connection:** wireless base station or dongle

The same `b0` exchanges as the Nova 7 above, applied to the other Arctis Nova 7 and Nova 5 family models; and the older Arctis 1, 7, 9, Pro Wireless, the Arctis 7+ (nine-step level) and the GameBuds (lower earbud level) exactly as HeadsetControl documents their requests. The Nova Pro Wireless stations (`1038:12E0`, `1038:12E5`) are handled too. The models in the support table above are the confirmed ones.

### SteelSeries Arctis Nova 7

**Connection:** 2.4 GHz dongle (1038:22A1)

Output report `00 b0` on interface 3 (usage page 0xFFC0); the reply carries the level and the status (off / charging / on battery), as documented by HeadsetControl. Works alongside SteelSeries GG. The other Nova 7 variants and the Nova 5 / 5X use the same request and are included, but not tested

### SteelSeries Arctis Nova Elite

**Connection:** Wireless base station, interface 3 (`1038:2244`)

A read-only status request `01 b0` (a 64-byte output report, report id `01`) goes to the vendor collection of interface 3 that takes it (`0xFFC0` first; the other one refuses the report id); the station answers with a direct `01 b0` reply (headset level in byte 6, power state in byte 14, charging in byte 15, the layout loteran/Arctis-Sound-Manager takes from SteelSeries GG's own description of the station) or with `07` frames, which can arrive on the other collection, so both are read. `07 b7` carries the headset level in byte 2 and charging in byte 4 (`02` charging, `08` on battery); `07 b5` carries the power state in byte 4 (`01` off, `02` cable charging, `04` standby, `08` online). A headset reported as off (power code `01`) shows nothing, and the spare battery level in byte 3 is not shown. A `07 b7` that the station sends by itself is read as well. Exchange from elegos/Linux-Arctis-Manager (made from a USB capture of SteelSeries GG on Windows), the same in loteran/Arctis-Sound-Manager. **Level and charging verified on hardware** in #138: the level matches SteelSeries GG (31 % at the first test, from the direct reply) and the charging animation follows the charger (build 1.12.0.7). A switched-off headset shows 0 %, as SteelSeries GG also does in its tray: on this station the off state does not arrive as power code `01`, so this is parity with the vendor rather than a gap. A level above 100 is refused rather than shown. The other ids of this station (`2246`, `2249`, `2270`) are not included yet

### SteelSeries Arctis Nova Pro Wireless (`1038:12E0`, `1038:12E5` X)

**Connection:** Wireless base station, interface 3 or 4

The same `b0` exchange as the other Nova headsets, asked for with report id `06` instead of `00`, as HeadsetControl asks for these base stations: the level is a nine-step code in byte 6 (shown as "about NN%") and the state in byte 15 (`01` off / out of range, `02` cable charging, `08` on battery). A reply with any other state byte, a level code above 8 or fewer than 16 bytes is refused rather than shown. The request goes only to a vendor collection of these two ids; the diagnostics in #41 show `1038:12e5` exposing `ffc0:0001` on interface 4 (plus a second vendor collection `ff00:0001` there), so both are tried and the answering one is remembered. The reply layout is HeadsetControl's - not yet seen on hardware here

## Mice

### ATK / VXE NANO receiver (373B:1216)

**Verification C: static ATK Hub 3.2.31 evidence and synthetic tests only.**
The existing `pulsar` provider owns an isolated `AtkNanoProvider` battery path,
with `kind="mouse"`. Its normal CompX query/DPI logic never handles `1216`,
including when NANO descriptor proof fails. Server candidate counting and the
offline `known_ids` index consume a separate literal `NANO_PIDS` table; the
existing Pulsar provider registration is reused. It is named
generically: #227/#229 mention A9 Plus / VXE R1, but the shared receiver ID
does not prove its currently paired mouse model. No CID/MID/model reads run.

Evidence abbreviations and hashes are in the desktop table above. NF's
`Nt` at 87739 selects `Et`, BITMOUSE; the filter at 88215 identifies
`373B:1216`, **FF05:0001**, receiver/NearLink true. This is not the FF02
17-byte CompX protocol. NF `de` at 5046 defines a 63-byte payload (6328);
`xe.get` at 18796 selects GetBatteryLevel `07`, paramLen 2, cmdLen 1.
`Et.transferForResult` at 58814 selects receiver target 1 and output report 8.
The sole allowed hidapi write is:

```text
08 7D 72 02 00 01 07 01 [56 zero bytes]    (64 bytes including report ID)
```

Payload byte 0 is checksum `7D`, the sum modulo 256 of payload bytes 1..62;
the rest is command family `72`, parameter length `02`, sequence `00`,
receiver `01`, battery opcode `07`, requested data length `01`, and padding.
There is no challenge/token or preceding write in the traced getter/connect
chain. DB connect at 470 opens the handle; NF `Et.init` at 45045 only merges
custom/sensor fields; DD controller initialization at 169029 connects and
sets custom data. The vendor's `getPowerInfo` at NF 45288 also reads charging
`0F` and remaining time `AE`; neither is necessary for `07`. This reader
sends neither and explicitly reports charging **unknown**.

`At.handleInputReport` at NF 40084 receives WebHID payload (without report
ID), matches payload byte 4 to the requested opcode, ignores status 2 at
byte 1, then prepends a zero before handing data to `xe`. `xe.batteryLevel`
reads normalized byte 7, hence **payload byte 6**. `de.isError` uses status
FF. The same BITMOUSE `due.readVersions` at DD 1973298 additionally validates
success status 0 and declared data length. The local parser requires:

| WebHID payload offset | Acceptance |
| --- | --- |
| 1 | Status exactly `00`; busy/error/other states rejected. |
| 4 | Command exactly `07`; notifications, other queries and request echoes rejected. |
| 5 | Declared data length at least 1 and no greater than available bytes after offset 5. |
| 6 | Integer byte percentage `0..100`. |

There is no proven response checksum or fixed byte-0 marker. In particular,
the request's `72` is not asserted as a verified reply marker. DB's input
listener at 4721 ignores `event.reportId`; the supplied bundle establishes no
fixed input ID or exact input length. Therefore the implementation requires
one unique FF05:0001 collection per physical receiver and **one sole runtime
descriptor-proven byte-array Input report**, whose ID (0..255) is taken from
that descriptor. The Input size must equal its collection maximum and be
8..64 bytes including the Windows ID slot: 7 payload bytes is the source
minimum, 63 payload bytes is a conservative local ceiling, not a capture.
Output report 08 must be proven exactly 64 bytes. Unknown, split/ambiguous,
malformed or mismatched report descriptors fail before opening for I/O.
Actual replies must exactly match the proven size and numbered input ID;
hidapi omits the ID slot only for unnumbered input. No output-to-input ID
assumption, feature fallback or probing of other collections is used.

Each poll sends that query once, reads for at most one second / 32 reports,
and closes the handle. Short writes are not retried. Silence/error/busy-only
streams produce no new reading, not 0% or an invented disconnected state.
The engine may retain unconfirmed history. Physical identities keep multiple
receivers separate, even if their serial strings coincide. DPI is unavailable.

All other commands are excluded. NF enum at 1012..2953 and setters at
19522..39300 identify pairing `82`, clear pairing `83`, lighting `85/14`,
reset `13`, and settings `01 02 03 05 06 0A 0B 0C 0D 15 16 18 1B 1F 21
25 AF` (poll rate, DPI, lift height, keys/macros, profile, correction,
sleep/debounce, address writes, sensor/performance and DPI toggle). `18`
is declared without a traced setter here. Write forms of `22 27 AA AB AC B7`
configure BHOP, reverse scroll, center or sensitivity; no form is sent.
Other read commands, including charging `0F`, are also outside the allow-list.

NearLink firmware uses **FFB1:0001 / FFB3:0001**, selected by DD `ise`
at 1854481, not the battery collection. `buildDfuCtrlPayload` at 1858481
uses FFB1 output report 09 with prefix `EF BE AD DE 0C 00 1E E1`, then
`00 00` to enter or `FF FF` to exit. FFB3 report 0 carries a DFU header
beginning `EF BE AD DE 18 00 D2 2D` and firmware data. Neither collection
is opened by this reader, and no updater lifecycle is reused.

Tests cover every request byte, runtime input IDs/lengths (including ID 0),
malformed/busy/error replies, rejected descriptors without opens, forbidden
send traces, multiple receivers, bounded I/O, topology and the public bridge.
No actual descriptors or hardware battery samples were available: standalone
operation with the Hub closed, charge/discharge accuracy, sleep/wake,
reconnect behavior and paired-model identity remain unverified.

### CompX onboard DPI selection (2026-11-05)

**Project verification: C, fake devices only; hardware acceptance pending.**
This extension to `providers/pulsar.py` reads existing onboard stages and switches
the active stage. It never edits DPI values/counts, polling rate, colours, lights,
LOD, profiles or other settings. Battery protocol-family matching does not grant
DPI capability. `stageSource` is always `onboard`.

Source, retrieved using `gh api repos/OpenMouse-Project/mouse-protocol/contents/<path>?ref=<commit>`:
OpenMouse `mouse-protocol`, commit **`30d6ad37d0ecc9fff53f86d5058d67a88e07150d`**,
licensed **AGPL-3.0-or-later** in its `package.json`. The implementation adapts:

- [`src/drivers/atk/hid.ts`](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/drivers/atk/hid.ts):
  `REGISTER`, `readDpiStage`, `dpiAddress`, `setActiveDpiStage`, `read`, `write`,
  `identify` and the R1 transport predicates.
- [`src/atk/index.ts`](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/atk/index.ts):
  `atkDpiStageLength`, `atkUnpackDpiStageForSensor`, PAW3395/SE and PAW3955 codecs.
- [`src/endgame-gear/wireless.ts`](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/endgame-gear/wireless.ts):
  `weBuildCmdPayload`, `weReportChecksum`, `wePackScalarPair`, `weUnpackScalarPair`.
- [`products.ts`](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/drivers/atk/products.ts)
  and [`device-catalog.generated.ts`](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/drivers/atk/device-catalog.generated.ts):
  exact USB IDs, live CID/MID identities, sensor and transport selection.

The complete allow-list is deliberately small. All three IDs already reach this
project's battery reader. DPI additionally requires a proven physical instance,
the exact `FF02:0002` collection, output length 17, a successful battery reply in
this poll, and the live CID/MID below. Unknown lengths, other IDs/identities and
model-pack definitions grant no DPI capability. NearLink names are excluded;
R1 wired IDs also reject product strings identifying a receiver/dongle.

| USB ID | Required CID,MID | Evidence and DPI map |
|---|---|---|
| `373B:12A7` | `1,62` | Catalog explicitly identifies **ATK F1 V3 ULTIMATE +**, PAW3955Master; ATK `isSupported` accepts its FF02 collection. `dpiAddress` selects **0x1B00 + index * 6**, at most 6 stages. Each row is X low/high, Y low/high, flags, checksum; decode each little-endian axis + 1, doubled by flag 0/4 respectively. Existing battery support uses the strict 373B family gate; this is the only such family ID granted DPI here. |
| `3554:F58C` | `2,27` | `ATK_COMPX_PRODUCT_IDS` plus `ATK_PRODUCTS["2,27"]` and `usesVerifiedR1WiredTransport` explicitly allow wired R1 Pro Max. **0x000C + index * 4**, up to 8 stages, PAW3395 50-DPI codec with high count bits and the doubling bit. Other F58C identities, including R1 PRO `2,7`, remain excluded. |
| `3554:F58F` | `2,32` | `ATK_COMPX_PRODUCT_IDS` plus `ATK_PRODUCTS["2,32"]` and `usesVerifiedR1WiredTransport` explicitly allow wired R1 SE+. **0x000C + index * 4**, up to 8 stages, PAW3395SE skipped-code table and high-range flag, copied from the codec. This PID is shared: all other CID/MID replies remain excluded, even if the catalog names them R1/SE/SE+. |

Excluded branches: `3554:F58A` + `2,27` requires OpenMouse's **complete 10-byte
system-row write** to switch a stage. That would write other EEPROM addresses,
so this task does not enable it. `373B:1085` / `3554:F58E` use R1 live-settings
transport (`0x0070`); upstream explicitly refuses active-stage selection on
those connections. No live-settings write is sent. Native `373B:1278` remains
owned by the C# A9 reader; generic NearLink, unknown 373B IDs and other PAW3955
IDs are not added. `3554:F505`, `3554:FB56`, `3554:F517`, the Pulsar and Hitscan
IDs have battery evidence but are not in this pinned ATK client's exact CompX
transport list; their battery support alone is insufficient for this DPI map.

Wire format (HIDAPI includes the report ID, unlike WebHID's 16-byte payload):
`08 cmd 00 addrHi addrLo length data... zero-padding checksum`, **17 bytes**.
The sum of all bytes, including report ID `08`, is `0x55` modulo 256. `cmd=10`
reads CID/MID with an otherwise empty payload; `cmd=08` reads EEPROM. Reads
accept command `08` or `07` replies, matching upstream's firmware compatibility
branch, but require report ID, success/status byte, address, sufficient bounded
length and valid frame checksum. `system` is read at `0000`, length 6: polling
rate, count and zero-based active index are three value/checksum pairs. Every
pair and every stage row must sum to `55`. Unlike upstream's presentation clamp,
invalid counts/indices are rejected, not repaired or silently clamped.

The only mutation is `cmd=07`, address **0004**, length **2**, data
`[index, (55-index) & FF]`. For example, selecting stage index 1 sends exactly:

```text
08 07 00 00 04 02 01 54 00 00 00 00 00 00 00 00 EB
```

There is no generic EEPROM writer exposed, no full-row rewrite and no rollback
or retry. After the upstream 10 ms settle, the implementation rereads the full
6-byte system block, checks the unchanged rate/count pairs and requested active
index, then rereads that stage and CID/MID. A mismatch, timeout, short write or
exception after dispatch is `outcomeUnknown`: current DPI, token and `canSet`
are cleared. Only a new successful read can grant another write lease. A failed
DPI read leaves independently confirmed battery evidence intact.

Before dispatch the manager checks online/fresh DPI capability, provider,
onboard source, non-pack origin, token, expected current DPI and offered value.
The child restricts inventory to the selected physical receiver and provider,
rejects pack definitions, and rechecks path, USB ID, physical instance, optional
serial, live CID/MID and the complete stage table. The opaque SHA-256 token binds
those fields; raw identity never leaves the private worker. System is reread
after the stage scan and immediately before the single mutation. Duplicate X
values and asymmetric X/Y stages are display-only because the existing UI sends
a DPI value, not a stage index or XY pair. Logitech's provider/codec and original
tests are unchanged; manager dispatch and C# leases now recognize pulsar onboard
stages and keep the issuing provider bound through write confirmation.

Verification: `engine/tests/test_compx_dpi.py` exercises exact frames, sensor
layouts, 8-stage R1, checksums, identity/caps/pack exclusions, state races and
unknown outcomes. `tests/test_compx_dpi_engine.py` exercises real parent/child
routing against fake HID, stale token/expected-value rejection without I/O,
disconnects, pack blocks and read reconciliation. `GenericDpiTests.cs` and
`WirelessDpiUiTests.cs` cover parsing, onboard leases, provider-bound IPC
confirmation and existing panel controls with fake workers. No real hardware
was opened during development or verification.

Maintainer acceptance still needed: an allow-listed F1 V3 ULTIMATE + (or one of
the exact wired R1 identities) must confirm the displayed stage order/current
value, a single switch, unchanged other settings, sleep/wake and replug behavior.
CID/MID identifies a model, not a unique radio unit; this implementation does
not claim to detect replacement by an indistinguishable same-model unit behind
the same receiver. The maintainer's **native ATK A9 Air+** should retain native
DPI behavior. Their **VGN F1 Pro via 3554:F505** should retain battery reads and
offer no generic DPI controls; it cannot validate the enabled DPI transports.

### HECATE G3M PRO (320F:706E)

**C — pending this project's hardware validation.** `providers/g3m.py` is an
independent battery-only implementation of [batch-3 research §4.1](research/batch3-protocols.md#41-g3m-pro-320f706e).
Only `320F:706E / FF1C:0092` qualifies. Descriptor byte-array caps must prove
input/output report `04` are 64 bytes including the ID; unknown caps or more
than one eligible collection per physical receiver send nothing. `320F:5088`
is excluded from G3M; the separate VGN keyboard reader below now has official
and maintainer evidence for that ID, with a different request. Rainy75 remains
unverified despite sharing the ID and collection.

The only query is `04 20 00 1A 06` plus 59 zeroes; `20 00` is the little-endian
sum of request bytes 3..63. Replies must be exactly 64 bytes, report `04`, command
`1A`, without error `FE/FF` at byte 7, and byte 8 must be 0..100. An exact request
echo is rejected, including an indistinguishable all-zero battery payload.
Response checksum rules are unconfirmed and are not inferred from the request.
Charging remains unknown (`charging_known=False`). No configuration session,
commit, DPI, lighting, online-probe or keyboard-collection fallback is used.

Sources G1/G2: BoBppy/g3mpro-macos, commit
`6271ac2bfc482168d88e95480a8bcc5c05a16ff5`,
[CHIDBridge.c](https://github.com/BoBppy/g3mpro-macos/blob/6271ac2bfc482168d88e95480a8bcc5c05a16ff5/Sources/CHIDBridge/CHIDBridge.c)
(`build_packet`, `transact`, battery part of `read_snapshot_open`) and
[README](https://github.com/BoBppy/g3mpro-macos/blob/6271ac2bfc482168d88e95480a8bcc5c05a16ff5/README.md),
[MIT](https://github.com/BoBppy/g3mpro-macos/blob/6271ac2bfc482168d88e95480a8bcc5c05a16ff5/LICENSE),
copyright 2026 BoBppy. Source G3: BlueEve04/G3M-PRO-Controller,
commit `38a11b1bfcb32506f1c2951a33a9e6aaa1723033`,
[Windows README](https://github.com/BlueEve04/G3M-PRO-Controller/blob/38a11b1bfcb32506f1c2951a33a9e6aaa1723033/README.md)
declares MIT and independent battery polling; used only as corroborating
documentation, not copied implementation. Sources checked 2026-11-04.
Both licensing choices are compatible with this project's AGPL-3.0-only.

Still needs hardware comparison at multiple levels, including a genuine 0%,
sleep/wake, receiver removal, cold-start polling with the official driver closed,
actual Windows caps and firmware variants. Charging requires separate evidence.

### EWEADN S9 (089D:062F)

**C — pending this project's hardware validation.** `providers/eweadn.py` follows
[batch-3 research §4.2](research/batch3-protocols.md#42-前行者-s9-089d062f33).
Only `089D:062F / FF01:0010` qualifies; no `FF00:0000`, wired `088D:062E`, M302
or product-name fallback. A physical receiver must have one eligible collection.
Descriptor byte-array caps must identify unnumbered input/output reports.
Output is exactly 33 bytes to hidapi: `00 30` plus 31 zeroes (32-byte payload).
The request checksum at byte 32 sums bytes 5..31, so is zero.

**Input length is learned, not guessed.** The upstream `read(33)` specifies a
buffer limit, not a descriptor. This reader requires actual input caps of
16..34 bytes including Windows' ID slot, and reads exactly caps minus one
(15..33 unnumbered bytes). Unknown caps, contradictory per-ID sizes, numbered
input or insufficient capacity cause no query. These bounds describe the
parser's supported capacity, not a claim that every such length exists in S9
hardware. Exact hardware input caps remain to be supplied at acceptance.

A reply must fill that descriptor-backed read, begin `30 00`, declare enough
payload for bytes 4..14 without exceeding the frame, contain literal ASCII
`M156` at 4..7, percentage 0..100 at 13 and the observed connected value `01`
at 14. `30 02`, other model identities and invalid frames produce no reading,
never 0%. Charging stays unknown; passive `D1` reports and unverified response
checksums are not used. Existing engine history handles silence as unconfirmed.

Sources E1/E2: [HaloBattery PR #352](https://github.com/HeyOkay/HaloBattery/pull/352),
open when checked 2026-11-04; Rum-right/HaloBattery commit
`c9c75371e00e42d5714416718b40992e4a6ac7e7`,
[eweadn.py](https://github.com/Rum-right/HaloBattery/blob/c9c75371e00e42d5714416718b40992e4a6ac7e7/providers/eweadn.py),
[MIT](https://github.com/Rum-right/HaloBattery/blob/c9c75371e00e42d5714416718b40992e4a6ac7e7/LICENSE),
copyright 2026 Halo Battery contributors (AGPL-compatible).
This is an independent implementation of the packet facts, with stricter
identity, descriptor and response checks than the PR; the PR's broad matching,
brand-wide key and charging inference are not imported.

Still needs actual input caps/full frames, 70%/69% or other multi-level comparison,
sleep/wake, removal/reconnect, independent polling and a charging/unplugged
comparison. Other connection-state values are intentionally unaccepted.

### EWEADN S9 PRO 8K (372E:1026)

**C — implemented; 16-byte replies user-verified in #315, pending this project's
independent hardware validation.** The independent
`providers/eweadn_s9pro.py` reader sends only the basics/battery request below.
The fourth-pass brief supplies seven consistent diagnostic inventories with
vendor collections `FF00:0001` and `FF06:0001`. Within each physical receiver,
only the unique collection whose runtime descriptor proves Feature report `03`
has 64 bytes (ID + 63-byte payload) is eligible. Zero or multiple proven matches
cause no protocol handle to open and no request to be sent. Descriptor discovery
uses access-zero handles and preparsed caps only, without feature transfers.

The third-pass snapshot of
[EWEADN Hub](https://new-hub.eweadn.cn/), supplied as retrieved on 2026-11-06,
contains all 67 supplied chunks, including `vendor-bytech` and its module 74590
(71 JavaScript files in total). The previous missing-controller finding is
superseded: battery request bytes, charging parsing and a read-only SDK call
path are established. Collection ownership and length are now required at
runtime rather than guessed from a static usage-page preference. The later
#315 evidence below establishes a real 16-byte reply variant; cold-start and
sleep/offline behavior still need hardware validation.

The earlier analysis used only local text and bounded Python string-table decoding in
`.ai/evidence/eweadnhub/`; no vendor JavaScript, hardware or network was used.
REA's static-analysis call again timed out after 300 seconds without evidence;
none of the conclusions below relies on a successful REA result. The HTML
declares build `3.3.5-20261104025216275`, version `3.3.5`.

Snapshot identity (SHA-256 of the original bytes):

| Local file | Bytes | SHA-256 |
| --- | ---: | --- |
| `index.html` | 1411 | `844fd2d92ed9713d8100ec1e666f46bdf529d8522a7b0fb70b4808c088977e81` |
| `main.0d125cb779cf4c8408a8.js` (runtime) | 7072 | `dc38f4b97d5de7bfd73c21f053bbbc62229471ac7e6ed130e265f801b6c855b2` |
| `main.59124dce33c280445fd9.js` (shared) | 1178843 | `38600cd494f8e505b100379db9d3b3217bfe834fc88804d15c566cf9972a5235` |
| `main.6a3b1fe4700c6a5bd57e.js` (app) | 1404935 | `02ae29b557b435d9d502289aa71f72becd9933fe9aee03ebc02e38be5539cc2f` |
| `main.f8e5777ff051023749db.js` | 333032 | `0263501996a75358d7d7491b321a388baae1d2f30d5913f400b16eb55cfbbbe0` |
| `chunks/main.sdk-mouse-beiying.b4ffbeadbe8c318936bb.js` (mouse wrapper) | 83146 | `0487720e9d1c54c6106588b6d1b460ecff33cb991437d558e4c5bc417274d843` |
| `chunks/main.sdk-api.b41e96c5c2fd148df1b7.js` (includes provider loader) | 471566 | `e25bbe23d82e884f99e9fde54b60628e2095c182092ce3f39ae80d95011c4b7c` |
| `chunks/main.vendor-bytech.803cedc7e7fc4dcad3e3.js` (module 74590) | 103775 | `252fbd62a7cc964e38f6ac84d80cf88967c3de31c17f389da01d58b253913797` |

All offsets below are **zero-based UTF-8 byte offsets in those original files**,
not character positions in a prettified or decoded copy.

**Identity and runtime collection selection.** The app's mouse catalog at
1375074 records decimal VID/PID `14126:4134` (`372E:1026`), product `EWEADN S9`,
display name `S9 Pro`, `deviceId: s9pro`, `is4G: true`, UUID `9895604649998`,
`solutionRovider: beiying` (the vendor's spelling), and `hidReportId: 3`.
At 1374397 the same receiver is listed for `S9 Max`, UUID `9895604650026`.
Other rows share that VID/PID: S7 Max (1372432), S7 Pro (1373092), S7 Ultra
(1373964), S9 Ultra (1375735), and S9 Ultra+ (1376404). Consequently VID/PID
alone does not distinguish these mouse models. `base.getUUID()` is traced
to a read request, described below, but is not sent by this reader. The display
name is `EWEADN S9 PRO 8K` as required by the fourth-pass brief; it is not a
runtime identification of the paired model or a claim of S7/S9-family coverage.

The task's diagnostic reports identify `FF00:0001` and `FF06:0001` collections;
neither the catalog nor the mouse wrapper chooses one. The wrapper's filter `L`
at 4993 derives exact VID/PID pairs from the `beiying` mouse catalog, without
usage-page/usage constraints. Module 74590 now proves **feature** traffic on
report `03`, but contains no collection selector or feature descriptor. WebHID
uses the opened device and report ID; that does not identify which of the two
Windows collection paths owns the report. In particular, the shared file's
`Wo` filter at 248141 is
`vendorId:14126, usage:97, usagePage:65376, productId:0` (`FF60:0061`) in the
keyboard module `68572`, which starts at 48272. It is not evidence for choosing
either S9 diagnostic collection.

`topology.py` enables `battery_hid.byte_report_sizes(..., report_type=2)` only
for this exact VID/PID and these two vendor collections. The reader requires
the proven per-report size `3:64`, consistent feature collection capacity and
a resolved physical parent/path. A collection maximum of 64 alone is not
proof of report 03; another report may own that capacity. Other report IDs may
coexist, including a larger feature report, but only report 03 is transferred.
Selection counts proven matches across both pages before opening either; it
does not prefer FF00, fall back to FF06 after a failed read, or probe both.

For #266's empty `eweadn_s9pro | unavailable |` diagnostic, discovery now
opts these two exact collections into the existing raw-descriptor fallback
when the HidP Feature report map is `None`. The parsed collection's input,
output and feature maxima must all match HidP; only a proven Feature `03:64`
can enter the unchanged unique-match selection. Missing/unsupported methods,
malformed descriptors and inconsistent maxima still prevent battery I/O.
The reader child now exports bounded reasons, including `FF00:0001 Feature 03
length unproven; proof=caps+descriptor failed; descriptor=get_report_descriptor
unavailable; not opened; nothing sent`, ambiguous selection, unresolved parent,
missing inventory/backend and invalid/silent replies. Selection records
`proof=caps` or `proof=descriptor`. Synthetic tests cover both pages, either
proof source, rejected proofs and two qualifying collections. This project has
not independently tested real S9 PRO hardware; #315's user-supplied descriptor
and successful battery/charging evidence is recorded below.

**Resolved loader and controller.** `sdk-api` defines module 5122 at 32786 and module
83143 at 159951. Its Webpack header registers chunk IDs including 8886 and 3143,
so a separate `main.3143.*.js` file is not needed to inspect this loader.
Likewise, `sdk-mouse-beiying` registers chunks 8056, 1274 and 2773 together.

The recovered dependency chain is:

| Evidence anchor | Static observation |
| --- | --- |
| `sdk-api`, 160235 | The `beiying` loader waits for **both** chunks 2542 and 8056, then imports module 4694. |
| Runtime, 1347 and 2296 | Chunk 2542 maps to the now-present `main.vendor-bytech.803cedc7e7fc4dcad3e3.js`. |
| `sdk-mouse-beiying`, 30552 | Module 4694 combines the mouse basic/settings wrappers. |
| `sdk-mouse-beiying`, 406 | Basic module 51274 imports module 74590 as `o`; other wrapper modules import it too. |
| `sdk-mouse-beiying`, 5305, 5471, 5505 | `T(e,t=3)` opens an authorized HID device and constructs `new o.uv(e,{reportId:t, protocolVersion:o.Gf.V2_1})`. |
| `vendor-bytech`, 117, 102531 | Module 74590 exports `uv = me`; `me` constructs the basic, OTA and display adapters and service objects. |
| `vendor-bytech`, 29685, 34567 | Basic plugin `F` creates transport `y`, protocol `M` and feature adapter `_`; `tn` forwards requests through that adapter. |
| `vendor-bytech`, 91111, 91554 | `V2_1` selects the same basic service `sn` as the other listed protocol versions. |

**Reproducible bounded decoding.** Parse each literal string array as data;
try only its finite left rotations. Evaluate the bootstrap checksum using
integer-prefix `parseInt` semantics and arithmetic AST nodes for constants,
unary signs, addition, subtraction, multiplication and rational division.
Reject nonnumeric prefixes, calls and all other AST nodes. Each table below
has exactly one rotation matching its literal target. For index `k`, use
`original[(k - base + rotation) % count]`. Substitute only the aliases bound
to that decoder in the inspected method; short aliases are reused in other
scopes. No bootstrap, function, module, `eval` or JavaScript runtime is executed.

| Decoder / array | Base | Count | Left rotation | Checksum target | Relevant resolved names |
| --- | ---: | ---: | ---: | ---: | --- |
| `d` / `w` (`I`) | 191 | 100 | 64 | 158359 | `224=request`, `248=transport`, `204=protocol`, `216=receive`, `278=onReport` |
| `x` / `E` (`m`) | 246 | 25 | 11 | 389721 | `249=reportId`, `247=sendFeature`, `266=receiveFeatureReport`, `269=connect` |
| `T` / `C` (`N`) | 283 | 55 | 40 | 225694 | `325=requestIndexes`, `284=responseIndexes`, `286=isValidResponse`, `321=decode` |
| `Z` / `V` | 121 | 12 | 10 | 930915 | `130=reportId` |
| `nn` / `J` (`Q`) | 305 | 76 | 26 | 710356 | `352=request`, `329=adapter`, `318=interceptors` |
| `rn` / `un` (`en`) | 482 | 90 | 6 | 309423 | `552=request`, `498=getUint8`, `500=buffer`, `522=bull` |
| `ee` / `te` (`ne`) | 451 | 34 | 2 | 892207 | `463=V2_1`, `460=createServices` |
| `_e` / `we` (`de`) | 456 | 38 | 21 | 120466 | `460=bull`, `472=base`, `476=getUUID`, `464=createServices` |

**Requests and response parsing.** All offsets in this and the next two
paragraphs refer to `vendor-bytech`. `sn.getBasics` (41370) calls
`bull.request(79,129)` with no data: main command `4F`, offset/subcommand `81`.
`M` (17471) defines a 63-byte request payload, command type `50`, a default
response-data limit of 10, and `readCmds = {4F}`. Its encoder (18677) emits one
packet for this call. The payload fields are checksum at 0, command type at 1,
data length at 2, encapsulation index at 3, main command at 4, offset at 5,
and data at 6. The additive checksum (18090) sums the zero-initialized payload
modulo 256, then replaces byte 0; it does not include the HID report ID.

| Read operation | SDK request | 63-byte WebHID feature payload (hex) | hidapi representation if the descriptor permits it |
| --- | --- | --- | --- |
| Basics / battery | `4F,81` | `20 50 00 00 4F 81` + 57 zero bytes | `03` + payload, 64 bytes |
| UUID / version | `4F,80` (40889) | `1F 50 00 00 4F 80` + 57 zero bytes | `03` + payload, 64 bytes |
| Wireless online | `47,00` (41252) | `97 50 00 00 47 00` + 57 zero bytes | `03` + payload, 64 bytes |

Adapter `_` (8372; `request` at 12152) encodes, calls
`transport.sendFeature`, waits and retrieves `transport.receiveFeature`, then
decodes. Transport `y` (14039) maps those operations to
`sendFeatureReport(reportId,payload)` and `receiveFeatureReport(reportId)`.
This is **not** an output-report `write`/input-report `read` exchange. The
controller sets a 100 ms receive delay; the SDK's generic retries/timeouts
are not evidence of an offline frame or permission to copy its retry policy.
The reader performs one SET_FEATURE of the 64-byte battery request, waits
100 ms, then performs one GET_FEATURE of report 03 with a 64-byte buffer.
It stops on a short write or any I/O failure; no retry or other command follows.

`M.responseIndexes` names report ID at 0, command type at 1, ACK at 2, data
length at 3, encapsulation index at 4, offset at 5 and data at 6. Its validator
(18486) checks only ACK `00` and matching encapsulation index (here `00`).
Its decoder (19328) slices `length` bytes starting at 6. It neither validates
a response checksum nor proves an echoed battery command/offset or response
command-type value. Thus the known layout is `ID TYPE 00 LEN 00 OFFSET DATA...`,
not a fully established constant response header. Do not invent additional
constant bytes from the request header.

`getBasics` consumes at least seven decoded bytes. Data byte 0 (raw response
index 6) gives `level = byte & 0x7F` and `charging = (byte & 0x80) != 0`.
The next six bytes contain profile/report/sensor/DPI/macro metadata. Examples
of the observed bit arithmetic: `00 -> 0%, false`, `64 -> 100%, false`,
`80 -> 0%, true`, `E4 -> 100%, true`; values with low seven bits above 100
must not become battery readings. This does not prove that an all-zero reply
is a live 0% report. The SDK's default 10-byte data limit is a request
pagination setting, **not** a descriptor length or proof of a fixed 10-byte
battery reply. A 63-byte outgoing buffer likewise does not prove the incoming
feature report's complete Windows length.

The original 64-byte parser branch requires exactly 64 bytes,
ID `03`, ACK `00`, encapsulation index `00`, and declared data length 7..58
so all decoded data fits after index 6. It follows the SDK signature checks;
TYPE and OFFSET are not assumed to echo request bytes, and no reply checksum
is invented. Empty, short/oversized, wrong-ID/ACK/index, invalid-length,
all-zero, request-echo and out-of-range-level replies produce no reading.
A structurally valid reply may report 0%; an all-zero buffer is not such a
reply. Synthetic fixtures test these rules, not actual receiver captures.

**#315 user-verified 16-byte replies (grade C).** The local
[issue evidence](../.ai/evidence/issue-315.md) records Windows x64 tests on
1.3.9 and beta.6/beta.8. With `feature_report_length = 64` and
`feature_report_sizes = {"3": 64}`, the unchanged battery request on
`FF00:0001` consistently returned only 16 bytes in both 2K and 8K modes:
`03 50 00 0B 00 01 <level> 21 07 01 90 65 04 A5 5A 00`.
The added short branch requires ID `03`, TYPE `50`, ACK `00`, and
`reply[5] == 01` (device present). It reads `reply[6] & 0x7F` as 1..100%,
uses `reply[6] & 0x80` as charging, and reports charging as known. Zero and
values above 100 are rejected. Any `reply[5] != 01`, including the observed
`03 50 00 0B 00 35 ...` empty packet, produces no reading or engine error;
it never becomes a spurious 0% or renews the retained reading's timestamp.
The user reports stable panel readings of 23%–98% and correct charging after
applying this parser change locally. This is user hardware evidence, not an
independent hardware test by this project. The same report describes
`FF06:0001` read failures and failed feature sends; collection selection,
descriptor proof, request bytes and the existing 64-byte branch stay unchanged.
Offline fixtures cover short replies, charging, absent packets, all battery
byte values, invalid headers and continued 64-byte behavior.

**Initialization and freshness.** `me`, `tn`, `_`, `y` and basic-service `sn`
constructors allocate objects, bind handlers and install an `inputreport`
listener; no HID send/receive occurs on their basic creation path. The wrapper's
`init` (7769) calls UUID, then basics (8426), then installs listeners. UUID is
the read frame above; the controller does not cache a token, change protocol
mode or consume its result to enable basics. No state-changing handshake is
required by this static SDK path. Constructing the OTA/display services does
not invoke their write methods, and they are unnecessary for an independent
battery reader. Actual cold-start device behavior remains untested.

The refresh path (`sdk-mouse-beiying`, 9480, 10294) subsequently calls
`checkWirelessOnline()`, which returns true only if its first decoded data
byte equals `01`. The wrapper treats a failed online query as unknown and can
still display basics. Neither the basic parser nor its generic ACK validator
establishes whether an asleep receiver returns an error, zeros, a cached level
or silence. This reader sends no separate online query: missing or invalid
basics yields no new reading and no engine error, leaving history to the
existing engine retention policy without renewing its timestamp or claiming
a live connection. It cannot distinguish a structurally valid cached device
reply from a fresh sample; that remains a hardware acceptance boundary. Passive bubble
events (`M.decodeBubble`, `ce` at 93002) use main `FA`, subcommand `05` for a
battery event; the handler returns a byte, and the wrapper at 8832 defaults
charging to false. That event path is not a substitute for the charged-bit
basics reply or proof of a fresh polled sample.

**Previous false lead remains excluded.** Shared-file keyboard module `68572`
has `getBatteryStatus()` at 150853 using command `87`. Its `xn/_n` table has
72 strings, base 206, rotation 39 and checksum target 446656 (`Sn(271)=encode`,
`Sn(208)=send`, `Sn(241)=decode`). Neither that keyboard command/collection nor
the existing `089D:062F` reader's `00 30 ...` / `M156` format applies here.

**State-changing operations to exclude.** The table identifies concrete
controller requests where established; these are command arguments, not a
denylist sufficient to make arbitrary requests safe. Every operation outside
the independently reviewed read sequence must be unreachable. No operation in
this table is sent by this task. Offsets are in `vendor-bytech` unless noted.

| Operation | Evidence anchor | Command arguments / boundary |
| --- | --- | --- |
| Factory, button and DPI reset | `It`, 57774 | `06,FF`; `06,01`; `06,02` |
| Mouse key binding / macro key binding | `ht`, 56031 | `30,<key index>` with configuration payload |
| Report rate, LOD, debounce, performance, sleep | `Et`, 59248 | `35` with subcommands `01`, `03`, `04`, `05`, `08` |
| Sensor angle, key rate, Bluetooth sleep | `Ct` (V2.1), 62781 | `35,43`; `35,44`; `35,0A` |
| DPI stages / separate X-Y DPI | `Lt` (V2.1), 67567 | `3A,00`; `3B,00` |
| DPI lighting | `sdk-mouse-beiying`, 32379 | `35,0B`, enabled/mode/brightness/speed data |
| Full board configuration | `sdk-mouse-beiying`, `writeFullBoardConfig` at 16046, implementation at 19569 | Composes macro, DPI, performance, lighting and key writes; never call |
| Macro transfer / OTA-format transport | `Gt`, 78740; `setFormatSpace` 84574; batch data 84708; end 84946 | Uses OTA adapter `S`: authorization/start `44`/`57`, status `52`, format `55`, data `50`, checksum `51`, end `5E`; exclude the entire transfer service |
| Display/image/time writes | Display service `$t`, main commands visible in its methods | `A0`..`A3`, `B1`, `B2`, through report `09`; unrelated to battery |
| Receiver pairing | App `pairing.clickToStart`, 974197 | No target-specific pairing method/frame established in the traced Bytech mouse API; other SDK pairing frames must not be borrowed |
| Firmware upgrade | App `otaAuthFailed` / `otaTransferError` near 973987; separate OTA adapter `S` | Full target firmware authorization/erase/transfer flow not established; never call OTA helpers or send guessed upgrade frames |

Hazard-table decoder parameters `(array, base, count, rotation, target)` are
`pt=(ft,117,29,27,686379)`, `dt=(wt,187,14,7,950879)`,
`mt=(xt,284,42,18,817285)`, `Nt=(gt,461,18,11,258563)`,
`Kt=(Xt,326,43,1,653677)`, `Bt=(jt,193,119,100,549013)`,
and `zt=(Jt,141,74,5,687846)`. Their method-local aliases are respectively
`ct`, `lt`, `_t`, `At`, `kt`, `Wt`, `Qt`. Macro methods use OTA terminology;
this does not prove that their macro-transfer framing is a complete firmware
update procedure for this receiver.

**Other candidates, also deferred.** The same mouse catalog records wireless
`372E:103D` (decimal PID 4157; S9 Pro at 1375285, S9 Max at 1374608, plus other
S7/S9 variants) and `372E:106E` (PID 4206; S7 Max at 1372218 and S7 Ultra at
1373744), with `beiying` and report ID 3. They are absent from the current
provider registrations. They route through the same controller/basic service,
so the SDK request/bit arithmetic above applies to those catalog routes too;
their collection descriptors and device response/freshness contracts remain
unproved. The wrapper's decimal `14126` occurrences are
report-rate limits for `372E:103D` and wired `372E:1029` (first at 14171), not
battery protocol definitions for `372E:1026`. None is added while these same
gaps remain. Wired catalog entries are not receiver candidates.

**Remaining evidence and acceptance boundary.** The reader, server registration,
offline ID index, exact-identity feature descriptor discovery and grade-C
catalog are now connected. Synthetic tests cover byte-exact requests, response
bit parsing/validation, unique descriptor-based selection on either page,
ambiguous/missing proof with zero protocol opens/sends, scope isolation,
descriptor caching without feature traffic, silence/history and forbidden I/O.
No hardware or network was accessed for implementation or verification.

The retained SDK path shows no state-changing handshake prerequisite; actual
cold-start device behavior remains untested. Real descriptor shapes may fail
the conservative byte-array proof, in which case the device stays unopened.
#315 supplies the user-captured short format and panel/charging verification
above. Independent replication, real 64-byte replies, remaining TYPE/OFFSET
semantics, cached responses during sleep, wake/reconnect and driver coexistence
are unverified. Only `372E:1026` is added; no UUID, online, reset,
configuration, pairing, macro, display or firmware commands are reachable.

### AM Infinity 8K (Angry Miao)

**Connection:** 2.4 GHz receiver (3151:5007)

The AJAZZ Control Center project's AJ-series exchange: a zero-payload `0xF7` status poll brings the receiver's 2.4G telemetry up, then the charge reads from status report `0x05` (`05 00 00 64 01 01 01 02`, charge at byte 3 on Windows). A zero charge or junk bytes are shown as no level rather than a wrong value, and no charging state is reported. **Unverified** - no AM Infinity was on hand; the exchange is confirmed on the reference project's own unit, so the layout stands until the reporter of #72 confirms it

### ASUS ROG Gladius III Aimpoint and other ROG / TUF wireless mice

**Connection:** 2.4 GHz receiver or USB cable (for example 0B05:1A72)

The battery command G-Helper uses: output report 0 `12 07` (65 bytes) on the vendor collection of interface 0, answered by a report echoing `12 07` with the battery in byte 5 (a percentage, or a level 0-4 on older models such as the Chakram and Keris Wireless) and charging in byte 10. 0 without charging is standby, not empty, so it shows nothing; `ff aa` (command not known) and an all-zero reply are not read as a level. Receiver and cable share one icon. The OMNI receiver and models with other layouts are not included. **Unverified** - no ASUS mouse was on hand

### Corsair Dark Core RGB Pro SE

**Connection:** 2.4 GHz dongle (1B1C:1B7F)

The newer routed exchange that ckb-next calls "bragi" and OpenLinkHub "slipstream": 64-byte frames behind report id 0, route `0x09` asks the mouse behind the receiver (the receiver itself is `0x08`), command `0x02` "get property", property `0x0F` battery. The answer `01 02 00 <value:2 LE> ...` carries the level in tenths of a percent (`26 02` = 550 = 55 %). Frames that are not exactly that shape - the receiver's device records, its notices - are not levels. The request and the answer were captured from the reporter's dongle in #56 and the exchange is confirmed on hardware: KKiruano's test build run showed the same level SignalRGB does. Because the answer echoes the command and not the property, a second app on the same dongle (iCUE, SignalRGB) can put an answer for another property on the channel; the provider asks twice and takes only two equal answers, waits in a time window (traffic frames end a read early) and holds a per-dongle budget. No charging state is reported. The wired id 1B1C:1B7E is left out.

### G-Wolves HSK Pro ACE and the other models with a receiver of their own

**Connection:** the model's own receiver (e.g. 33E4:5803 for the HSK Pro ACE, #105) or USB cable

HSK Pro / Plus / Lite, HSK Plus ACE, HTX, HTX ACE, HTX Mini, HTS Plus, HTS Plus ACE, HTS Ultra, HTR, HTR Pro, HT-S2, HT-S2 Pro, Fenrir, Fenrir Max, VUK; HTM Plus, HSK Pro 2.0, HTXU, Fenrir Pro. The ids and the exchange per model come from G-Wolves' web driver list (mouse.xyz, `Config/env-models.json`). Models with "IsNewProtocol" 0 use the web driver's getOldBattery: feature report `00 02 8f 01` (00 on the cable), reply `a1 02 8f .. <charging> <battery %>`; the others use the exchange of the 8K receiver below. Same 64-byte feature report collection; receiver and cable of one model share an icon. **Unverified** - no such mouse was on hand

### G-Wolves WARG, HTS Plus (Pro), HTXU, Lycan, Fenrir Pro / Asym, HTX Mini

**Connection:** 8K receiver or USB cable

The same feature report exchange as the WLmouse mice (`00 00 02 02 00 83` out, `a1 ... 83 <charging> <battery%>` back), which G-Wolves' web driver mouse.xyz uses for every mouse on this receiver. The request goes only to the collection that Windows reports with a 64-byte feature report (HidP_GetCaps), as the web driver chooses it. A sleeping mouse keeps its last value on a greyed icon. **Unverified** - no G-Wolves mouse was on hand

### Hitscan Hyperlight

**Connection:** 2.4 GHz receiver (3770:0200) or USB cable (3770:0100)

The same 17-byte frames as the Pulsar / ATK / VXE row, on the vendor collection `ff02:0002`: [sopparus/hitscan-battery](https://github.com/sopparus/hitscan-battery) mapped them from USB captures of Hitscan Utility 1.0.2 (command 0x04, level in byte 6, charging in byte 7, millivolts in bytes 8-9) and reads them on Linux. Note the vendor application's own battery indicator is broken - it showed 100 % while the device answered 75 - so the raw byte is the truth. **Unverified** here: no Hyperlight was on hand, [so #105's reporter confirming the level](https://github.com/HeyOkay/HaloBattery/issues/105) would settle it

### LAMZU Maya X

**Connection:** 8K dongle (373E:001E) or USB cable (373E:001C)

The same feature report exchange as the WLmouse and G-Wolves mice (`00 00 02 02 00 83` out, `a1 00 02 02 00 83 <charging> <battery %>` back), on the vendor collection `ffff:0000` of interface 2 only; protocol from Sheroune/lamzu-battery-monitory (MIT). Confirmed on a Maya X on its 8K dongle

### MCHOSE A5 Pro Max

**Connection:** 1K receiver (2023:F013), 4K receiver (2023:F015) or USB cable (2023:F019)

A third MCHOSE exchange, on a third vendor id: 64-byte feature reports on the vendor collection (usage page `0xFFFF`, report id 0), from the community web driver [z750sasr/mchose-a5-pro-max-web-driver](https://github.com/z750sasr/mchose-a5-pro-max-web-driver) - the same route/length/page/command framing for every command, battery on page `0x00` command `0x83`, whose reply carries the `0xA1` marker, echoes page and command, and holds the charging state in byte 6 and the level in byte 7 (clamped to 100, as the reference clamps it). The transport is corroborated by [Klegus/mchose-macos](https://github.com/Klegus/mchose-macos), an independent reverse-engineering of the same vendor id's driver. **Confirmed on hardware** (@Pekish992, [#149](https://github.com/HeyOkay/HaloBattery/issues/149)): his 1K receiver answered 22 % and then 25 % while charging, matching the MCHOSE software and its charging animation; the 4K receiver and cable ids are still untried

### Feedback batch 1: Scyrox and deferred MCHOSE / CompX keyboards (2026-11-04)

The original issue bodies #19, #22, #24 and #25 are preserved under
`engine/tests/fixtures/feedback/`. They supply USB IDs, product strings and
usage-page/usage pairs, **not** manufacturer strings or report lengths. Test
paths, interface placeholders, descriptor lengths and replies are synthetic;
passing these tests does not establish a reading on the reporter's hardware.

**Scyrox Turbo 8k dongle, `3554:F517`: added, 待实机验证 (level C).** #19 has
`FF02:0002`, `FF03:0000` and `FF04:0002`. OpenMouse's
[Scyrox catalog](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/scyrox/index.ts)
and [V8S hardware notes](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/docs/scyrox-v8s-testing.md)
explicitly identify this PID and product string and record command `0x04`
returning 60% / 3931 mV discharging on the receiver. Its
[Scyrox client](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/drivers/scyrox/hid.ts)
inherits the Atlantis report-8 transport. The
[shared constants and checksum](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/pulsar/index.ts)
use report ID 8 plus 16 payload bytes, the existing provider's 17-byte frame;
the [battery decoder](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/lamzu/atlantis.ts)
agrees on percentage, charging and big-endian millivolt offsets.

Only this PID is added to `pulsar.PIDS`. Before opening it for IO, the reader
requires `FF02:0002` and an actual `OutputReportByteLength` of exactly 17.
Missing/other lengths or wrong collections produce no query; silence never
falls through to another collection or protocol. Only the existing battery
query is sent, with no DPI/settings writes. The name comes from the receiver's
product string (including a sibling collection if necessary), falling back to
`Scyrox 8K 接收器`. The reader's existing C verification level is retained.
Still needed: the #19 device's descriptor and a live reading/charging comparison;
the upstream notes warn that the official UI smooths a voltage-derived value,
which can differ from the device's raw percentage. No other Scyrox IDs are added.

Pulsar public reader health (including #323's `3554:F517`) uses a separate,
bounded list of fixed battery-result messages for the existing strict/legacy
CompX and Link 8K paths: missing collections, failed length checks, open/write/read
failures, or no valid battery reply. It never copies legacy logs, product strings,
paths, serials, frames, DPI targets or exception text. The compact reason stays
within 48 characters and does not enter `errors[]`, failure counts or backoff;
a valid reply clears that candidate's failure reason. Silence leaves the
connection unknown, rather than proving sleep or unsupported hardware. Strict
fake-HID traces verify unchanged selection, length-probe counts, opens/closes,
frames, reads/writes, waits and retries; existing DPI, device-pack and history
tests remain in force. These offline checks do not verify #323's actual receiver,
its descriptors, live battery/charging results or sleep/wake behavior.

**MCHOSE A7 V3 Pro, `3837:1018`: deferred in the initial feedback batch;
now implemented by the [separate V3 battery reader](#mchose-a7-v3-pro-38371018).** Matching `FF01:0001` does not
establish the V2 protocol, and #24 has neither RealTek strings nor feature report
lengths. More decisively, OpenMouse's
[V3 codec](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/mchose/v3.ts)
assigns `1018` to the V3 8K receiver: 64-byte **output** frames with report ID
`0x4D`, plain payload with an XOR checksum, and command `0x0900` for identity
and power. This cannot reuse V2's inverted `0x11`/`0x12` feature reports or
command `0x06`. The initial batch excluded this ID from the vendor-wide V2
matcher and offline index. The separate implementation below replaces that
exclusion with a bounded V3 read and adds the ID to the offline index. Descriptors
and battery / charging captures from the exact Pro model are still needed;
the upstream hardware evidence describes an Ultra+ sibling. Existing V2 behavior
is preserved.

**CompX keyboard receiver `3554:FA09`: unified identification/battery path
added on 2026-11-05, C / unverified; see the [M HUB/VGN HUB evidence below](#mchose-by-keyboard-receiver-3554fa09).
`3554:FA07` remains unimplemented.** `FF02:0002` is transport shape, not evidence
that a keyboard answers a mouse battery command. The reviewed OpenMouse mouse package `0.49.0` and
[keyboard package `1.6.1`](https://www.npmjs.com/package/@openmouse/keyboard-protocol/v/1.6.1)
contain no matching keyboard IDs / CompX keyboard battery implementation. The
repository's existing `pulsar.py`, `gwolves.py` and G-Wolves Compx notes describe
mouse framing and mouse battery reads only. They do not justify a keyboard
command or reply offsets. Neither ID receives a mouse query. The FA09 reader
uses the official BY keyboard protocol on `FF04:0002`, not those mouse readers;
unknown identities use a neutral generic battery read, without claiming a
particular brand/model. Hardware captures of the exact
descriptor, responses, charging transitions and sleep/wake behavior are still needed.

Sources above were read on **2026-11-04**. OpenMouse mouse-protocol commit
`30d6ad37d0ecc9fff53f86d5058d67a88e07150d` and the two published packages use
**AGPL-3.0-or-later**, compatible with this project's AGPL-3.0 license. No new
vendor driver code or protocol is imported in this batch; Scyrox reuses the
existing battery exchange.

### CompX receiver batch: FB56, F58E, F505 and deferred K99 V3

Reviewed on **2026-11-04**. The original reports #55, #47, #49 and #43 are
preserved in `engine/tests/fixtures/feedback/issue*-body.txt`. They establish
USB IDs, product strings and collections only; they contain no report lengths
or battery responses. FB56/F58E test caps and replies, and all test paths and
interface placeholders, are synthetic. F505 was subsequently checked on the
project maintainer's VGN F1 Pro on **2026-11-05**; its battery fixture replays
the captured response described below.

| Device | Decision and exact-ID evidence |
| --- | --- |
| VGN Dragonfly F2 Master+ `3554:FB56` (#55) | Added, **C / 待实机验证**. [Batch 3 §5.6](research/batch3-protocols.md#56-dragonfly-3-se-391d1a01) explicitly records that OpenMouse's VGN transport accepts `3554:FB56/FB57`, `FF02`, report `08` with 16 payload bytes, and its VGN codec defines battery command `04` and `sum=55`. Only the requested `FB56` is added. |
| VXE R1 SE 1K receiver `3554:F58E` (#47) | Added, **C / 待实机验证**. The supplied [OpenMouse ATK client](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/drivers/atk/hid.ts) explicitly defines `VXE_R1_COMPX_RECEIVER_PID = 0xf58e`; its CompX transport uses `FF02:0002`, report `08` plus 16 payload bytes. `readBattery()` uses `04`, with percentage/charging at payload offsets 5/6 (raw offsets 6/7), followed by big-endian millivolts. |
| VGN Dragonfly 4K Receiver `3554:F505` (#49) | **Added; 本项目维护者实机确认, model-specific A / historical hardware evidence.** The maintainer's VGN F1 Pro has `FF02:0002`, input/output 17 bytes. The existing `08 04 … 49` query returned `08 04 00 00 00 02 23 00 0e b6 … 60`: valid checksum, **35%, not charging, 3766 mV**, while VGN HUB showed **36%**. This single comparison does not verify charging transitions or sleep/wake. It does not establish the reporter's differently named mouse or upgrade other Pulsar models. |
| MCHOSE K99 V3 `3837:3033`, product `MCHOSE K99 V3 2.4G` (#43) | **Not added; D / observed, unsupported.** [Batch 2 §1](research/batch2-protocols.md#1-g87-v2可实现使用-glw-键盘协议) records the shared PID but warns that the community K99 trace uses `55 03 ...` and reply byte 8, whereas the official G87 GLW path uses `05` and configuration `D[32]`. That does not establish that K99 can reuse the G87 battery field. G87's exact product-name match remains unchanged. |

The three added IDs use the existing `pulsar` battery exchange, sharing Scyrox's
strict selection: exact VID/PID, `FF02:0002`, and a known output report length
of **exactly 17 bytes** before opening for IO. Unknown or other lengths and all
sibling collections receive no query. Only `08 04` plus zero arguments and the
existing checksum is sent. Existing reply header/command/checksum/percentage
validation remains in force; silence or invalid replies never trigger another
collection or protocol. Other pre-existing IDs retain their matching rules.

For FB56/F58E, still needed: each receiver's actual descriptor, successful
standalone reads compared with the vendor display, charging transitions and
sleep/wake behavior. For F505, the maintainer's descriptor and one successful
comparison are recorded in `.ai/evidence/f505-vgn-f1pro-2026-11-05.md`;
charging transitions and repeatable sleep/wake behavior still need confirmation.
For K99, obtain exact product/firmware evidence
for the GLW configuration offset and charging bit (or a separately documented
protocol), plus report IDs/lengths and correlated battery/charging captures.
No speculative `03` query or alternate K99 reader is introduced in this batch.

Source boundary: F58E's local OpenMouse ATK source is supplied at commit
`30d6ad37d0ecc9fff53f86d5058d67a88e07150d`, **AGPL-3.0-or-later**. FB56 relies
on the existing research's V2/V3 findings and AGPL-3.0 attribution; those
[VGN transport](https://github.com/OpenMouse-Project/mouse-protocol/blob/main/src/drivers/vgn/hid.ts)
and [VGN codec](https://github.com/OpenMouse-Project/mouse-protocol/blob/main/src/vgn/index.ts)
links are mutable `main` references, not the supplied pinned ATK snapshot.
The K99 community source has no confirmed reuse licence in the research and
is not copied. No vendor driver code, settings writes or DPI commands are added.

### VGN F1 Moba F503 (3554:F503) and F506 (3554:F506)

**C / 待本项目实机验证; read-only battery candidate.** Issue
[#592](https://github.com/wushuai0802/myfinder-device-battery/issues/592)
contains a user's in-app report from `1.3.11-beta.6`, snapshotted on
**2026-11-14** in `.ai/evidence/vgn-f503-1114i/issue-592-evidence.md`.
This is user-supplied protocol evidence, not a maintainer hardware test or
proof that the reader shipped in that release.

The reported receiver is exactly `3554:F503`, product string
`VGN Mouse 2.4G Receiver`, interface 1, collection `FF02:0002`, with
`OutputReportByteLength = 17`. Its read-only query matches the existing
CompX power request byte for byte:

```text
08 04 00 00 00 00 00 00 00 00 00 00 00 00 00 00 49
```

The user's exact reply is replayed by `ISSUE592_F503_REPLY` in
`engine/tests/test_pulsar.py`:

```text
08 04 00 00 00 02 5F 00 10 05 00 00 00 00 00 00 D3
```

Byte 6 is `0x5F` (**95%**), byte 7 is zero (not charging), and the checksum
is `0x55 - sum(bytes 0..15) mod 256`, matching the existing parser. Only
this exact VID/PID is admitted to `STRICT_COMPX_IDS`: runtime proof of
`FF02:0002` and an output report length of **exactly 17 bytes** is required
before I/O. Unknown/other lengths and sibling collections receive no query;
there is no legacy fallback, broader `3554` family match, new protocol or DPI
support. The existing header/command/checksum/0..100 checks remain unchanged.

The user reports that deep sleep yields only `08 03` events and that replies
resume on wake. No complete sleep-event frame was supplied: regression event
payloads and descriptor/path fixtures are synthetic. Silence or those events
produce no fresh percentage; a prior valid reading stays greyed while the
guarded receiver remains present. Standalone reads against the vendor display,
charging transitions, cold start, deep sleep/wake and vendor-driver coexistence
still require real-device verification. The status remains `researching`
until a release containing this candidate is published; no release version is
claimed here.

Issue [#644](https://github.com/wushuai0802/myfinder-device-battery/issues/644)
reports the wired `3554:F506` identity with product string `VGN F1 MOBA`.
The pinned [official VGN HUB bundle](https://drive.vgnlab.com.cn/assets/index-ZngoA_qG.js),
`.ai/evidence/vgnhub/index-ZngoA_qG.js` (2,960,070 bytes), maps this exact product ID to its
`vgn-f1-pm` driver with `FF02:0002` and report ID 8. Its battery query uses
command `04`; WebHID bytes 5 and 6 are the percentage and charging flag.
Because WebHID excludes the report ID, those are bytes 6 and 7 of this
project's 17-byte receive frame. The existing header, checksum, length and
percentage validation remain unchanged. There is no supplied F506 reply,
vendor-display comparison or hardware test, so it is a strict C-grade
battery-only candidate and DPI remains disabled.

### Windows XInput gamepad battery

Independent read-only use of Microsoft's public
[XInputGetState](https://learn.microsoft.com/en-us/windows/win32/api/xinput/nf-xinput-xinputgetstate),
[XInputGetBatteryInformation](https://learn.microsoft.com/en-us/windows/win32/api/xinput/nf-xinput-xinputgetbatteryinformation)
and [XINPUT_BATTERY_INFORMATION](https://learn.microsoft.com/en-us/windows/win32/api/xinput/ns-xinput-xinput_battery_information).
Only `xinput1_4.dll` from System32 is loaded; missing DLL/functions disable the
reader without an error. There is no fallback DLL, HID exchange or vibration.
Slots 0–3 require a successful state read before requesting gamepad battery data.
Disconnected slots/types are omitted. WIRED and UNKNOWN have no percentage;
ALKALINE/NIMH EMPTY/LOW/MEDIUM/FULL map to **about 5/30/65/100%**, with charging
unknown. Data quality is `system_property`, not a device measurement timestamp.
The maintainer observed an Xbox One controller through the Xbox wireless adapter
(`045E:02E6` / `045E:0B00`), slot 0, NIMH/FULL; the integrated reader remains C
pending end-to-end hardware verification.

Windows Bluetooth gamepad battery properties are also accepted. For every
online Bluetooth gamepad whose name contains `Xbox` (case-insensitive) and
which has a percentage, presentation suppresses one XInput wireless battery
tier, in ascending slot order. XInput cannot reliably map a slot to a Bluetooth
identity: this is a count-based heuristic that favors the system percentage,
and can choose the wrong slot in a mixed Bluetooth/adapter setup. Wired and
unknown battery types remain visible. Filtering runs after history is merged,
so suppressed slots do not return as cached duplicates. Real mixed-controller
Bluetooth deduplication and charging behavior still need hardware checks.

### MCHOSE A7 V3 Pro (3837:1018)

**C / 待本项目实机验证.** Implemented on 2026-11-04 in `providers/mchose.py`,
using the task's read-only OpenMouse source snapshot pinned to
`30d6ad37d0ecc9fff53f86d5058d67a88e07150d`. Reviewed sources:
[codec](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/mchose/v3.ts),
[HID driver](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/drivers/mchose/v3-hid.ts),
[driver fixtures](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/drivers/mchose/v3-hid.test.ts),
[protocol notes](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/docs/mchose-protocol.md),
[registry](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/drivers/registry.ts)
and [LICENSE](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/LICENSE).
The supplied LICENSE is GNU AGPL version 3, compatible with this project's AGPL-3.0
license. Only the battery framing/decoding subset was adapted; no upstream file
was copied into the tracked tree or executed, and no network fetch was needed.

The match keeps **`3837:1018` or `3837:1014`, one proven `FF01:0001` collection**
as the preferred route. Both output/input report `0x4D` lengths and collection
maxima must be proven as **64 bytes including the ID** (63-byte body) for the
normal route. Only `1018` may use one `FF0B:00C4` under the additional gates below.
Discovery tries HidP's per-ID byte-array caps first; if either report map is
`None`, it uses the bounded raw-descriptor parser below. On the alternate,
raw fallback is attempted only when both caps maxima are 64; a known 41-byte
or zero-capacity alternate gets no raw-descriptor handle. All three collection
maxima must match HidP, and any successful caps map must agree with the
descriptor. Unknown lengths are never accepted as 64. If proof still fails,
the battery reader does not open or send. An attempted V3 query never tries
another collection or a legacy protocol after invalid replies or timeouts.
No other V3 receiver/wired IDs are added. V3-only sanitized
reasons reach reader health, including `V3 input report 4D/64 length unproven;
proof=caps+descriptor failed; descriptor=collection maximum mismatch; not
opened; nothing sent`; successful proofs state `proof=caps/descriptor` by
direction. Legacy MCHOSE diagnostic payloads, product strings and exception
text are not exported through this path.

**A7 V3 Ultra+ `3837:1018` on Windows: C / 用户实机验证，#535 (PR #536).** The tested USB receiver reports
`MCHOSE A7 V3 Ultra+` on interface 2. HidP gives `FF01:0001` 64-byte
input and output buffers, but hidapi's reconstructed descriptor repeats the
63-byte Input 4D item, yielding a parsed length of 127. When this mismatch
occurs with Output 4D still declared at 64 bytes, discovery calls
`HidP_InitializeReportForID` on local 64-byte buffers to confirm 4D in both
directions. After both checks pass, the reader sends the existing 0900
query on the unique FF01 collection. The patched Windows engine returned 84%
with charging false on this receiver.

The exact USB name MCHOSE A7 V3 Pro on 3837:1018 can also use the MI_02 Windows check above. The M HUB model table lists 4120 (1018) for this Pro, and #906 reports the Pro name and FF01:0001 collection. Runtime confirmation of both 4D/64 buffers is required before the usual 0900 query. #595 also reports 41-byte reports on this receiver family. Those sizes alone cannot enable the query. The Pro tests replay a synthetic layout based on the Ultra+ descriptor. Hardware confirmation on the Pro is pending. [Official M HUB bundle](https://www.mchose.com.cn/assets/main-DCRwBIvm.js) · [Pro report](https://github.com/wushuai0802/myfinder-device-battery/issues/906) · [Other reported layout](https://github.com/wushuai0802/myfinder-device-battery/issues/595)

**A7 V3 Ultra+ `3837:1014`: C / 用户实机验证，#276.** The supplied
`.ai/evidence/issue-274.md` records five collections (`1:2`, `1:6`, `12:1`,
`FF0B:00C4`, `FF01:0001`); `.ai/evidence/issue-276.md` reports that traditional
`0x06` requests on `11/12` receive no answer, while V3 `readDeviceInfo` succeeds
on FF01. The user locally displayed **42%, not charging**. Their reply prefix
is `4d 01 01 10 00 09 00 00 37 38 26 40 04 00 00 00 00 10 02 00 2a 00 08 e4`,
with reported XOR `A1`. The fixture appends that checksum and reconstructs zero
padding to 64 bytes; it is not a supplied complete 64-byte capture. The original
`MCHOSE A7 V3 Ultra+` name remains the empty-product fallback, keyed separately
from `1018` and legacy receivers. This user result applies only to that A7 model,
not every device sharing `1014`, and does not validate the new descriptor-proof path:
the issue supplied no raw descriptor, and hidapi's missing length fields are
not permission to bypass proof. Both identities remain C. Charging, sleep/wake,
reconnection, firmware variants and the new proof path require hardware checks.

**2026-11-07 health/name follow-up:** #324 (1.3.9) reports `3837:1014`,
`MCHOSE K7 V2 Ultra+`; #346 (1.3.10-beta.1) reports `3837:1018`,
`MCHOSE A5 V3 Ultra+(3955)`. Both list `FF01:0001` / `FF0B:00C4` but lack
a battery card and MCHOSE health reason. The recalled older-version reading
in #346 is an unverified regression clue; the current V3 matcher has no product-name gate.
These two exact VID/PID pairs now count as supported candidates, preserving
`unavailable` health without a reading. Compact feedback prioritizes safe collection,
proof, I/O or no-valid-reply reasons over general notes, within the existing 48-character
limit; it does not add errors, retries or backoff. Legacy logs remain private.
This changes observability and displayed names only: collection/report proof and
all HID exchanges remain unchanged. Neither issue's hardware cause nor successful
battery reading is established by the synthetic tests; both models still need hardware checks.

**2026-11-10 strict alternate candidate, still C:** the local official M HUB
`main-DCRwBIvm.js` was statically rechecked at SHA-256
`405102805e2adeb93073ee2186f6d0193ca1317a6b4657d636e4e611bd25a446`
(9,375,649 bytes). UTF-16 string offsets `917243` and `1845993` respectively
filter exact decimal `14391:4120` (`3837:1018`) for a WebHID device containing
FF01 **or** FF0B, then send `buffer[0]` as the report ID and `buffer.slice(1)`
as payload. This is device selection plus sending by report ID, not proof that
Windows binds 4D to FF01 or FF0B. No vendor JavaScript was executed.

#493 reports `3837:1018 / A7 V3 Pro+`, with FF01 declarations Output `13/41`
and Input `11/41` (hex IDs, decimal lengths including the ID), and an FF0B:C4
sibling without its per-report data. This excludes that FF01 layout from the
existing 4D/64 exchange, not evidence for a new 41-byte battery protocol.
The alternate is allowed only if FF01 is absent or trustworthy maxima/complete,
consistent per-ID maps definitively exclude 4D/64. An unknown primary is not
absence; duplicate FF01 collections always refuse. A fully proven primary
wins even if alternates are unknown or duplicated. `1014` keeps its old route.

The `1018` alternate must be unique before filtering by proof, match exact
`FF0B:00C4`, carry a real Windows USB HID path and matching USB PnP parent for
`3837:1018`, and agree with every collection in the scoped parent's group.
Both maxima must be integer 64 and both complete caps/descriptor byte-array
maps must prove ID 4D at 64; malformed, conflicting or partial proof refuses.
No feature 11/13 request, legacy fallback or padding of 41-byte frames is used.
Full safe diagnostics name the refused FF01/FF0B collection; existing compact
health remains within 48 characters and real errors keep precedence. Successful
fresh reads clear earlier summaries without refreshing failed historical reads.

The positive two-TLC descriptor (FF01 Output13/Input11 at 41, FF0B 4D/64) is
**synthetic**, not #493's captured descriptor or a complete captured reply.
The actual #493 FF0B's 4D placement remains unknown. Test-build diagnostics with
complete per-report proof and comparison against the official reader are still
needed; this is not a verified #493 hardware fix or support for every A7 model.
#496 shares the PID/collections but supplied no matching report layout, so #493's
41-byte observation is not transferred to that device.

Only `readDeviceInfo`, command **`0x0900`**, is sent: full frame
`4d 01 01 00 00 09 00 00 08`, then zeros to 64 bytes. Full-frame offsets are
report ID 0, version 1, flags 2, payload length 3, little-endian command 4–5,
business code 6, sequence 7, payload from 8. With flags 1, XOR of offsets
`2..7+length` must match offset `8+length`; flags 0 has no checksum, as in the
upstream codec. Unknown flags, wrong ID/version/command, bad lengths or XOR
are refused. The declared data must contain at least 14 bytes: vendor at 0–1
must be `3837`, link at 10 must be nonzero, charge at 11 is a nonzero boolean,
and percentage at 12 must be 0–100. Extra declared data is accepted and covered
by the checksum. The reply PID is not used to identify the model: the upstream
Ultra+ returned `4026` (an A5 ID). For both `1014` and `1018`, use the first
nonempty USB product string, including a sibling collection. With an empty name,
`1014` falls back to `MCHOSE A7 V3 Ultra+`; `1018` keeps the neutral
`MCHOSE V3 8K 接收器`. Runtime V3 diagnostics keep the generic C / unverified
label, so #276's A7 result is never attached to another model from its PID or name.

The local reader sends one battery query per poll, then waits at most 1500 ms
and 32 input reads, ignoring unrelated or malformed frames. This clears the
upstream's measured ~1001 ms deferred response. It does not reproduce the full
driver's multi-command status read or its immediate busy/time-out retries.
Busy (`ff` payload), refusal (`0000` command), disconnected link and silence
produce no fresh percentage; any existing reading remains offline within the
legacy cache lifetime. Loss of the required collection/caps drops the V3 cache.
No settings, DPI, lighting, firmware or feature-report commands are sent.

Offline tests reconstruct framing around the upstream 87% discharging fixture
and captured Ultra+ 85% charging payload, and cover invalid replies, input noise,
I/O failures, time/read limits, caps refusal, V2 isolation, cache freshness and
public C-level metadata. They are **not Pro hardware captures**. Still needed:
the exact Pro descriptor/report layout, firmware, live percentage/charging
comparison, sleep/wake behavior and coexistence with M HUB. Shared receiver PID
and Ultra+ evidence do not establish successful reads on every Pro variant.

### MCHOSE V7 / G3 V3 shared 1K receiver (3837:1016)

C / 待实机验证. The V7 and G3 V3 use the shared 1K receiver. OpenMouse
`src/mchose/v3.ts` lists it as `receiver1k`, and the M HUB device table
identifies `3837:1016` for V7. The two diagnostics show why collection
selection matters: a receiver exposing only `FF60:0061` cannot be queried.
[OpenMouse receiver table](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/mchose/v3.ts#L485) · [M HUB table evidence](research/mchose-2026-11.md) · [#443](https://github.com/wushuai0802/myfinder-device-battery/issues/443) · [#508](https://github.com/wushuai0802/myfinder-device-battery/issues/508)

The same gate as `1014` requires a unique `FF01:0001` collection and proof
of 64 bytes in each direction for report `0x4D` before the existing
`0x0900` battery query. Display uses the actual USB product string or
`MCHOSE V3 1K 接收器` when it is blank. Offline fixtures cover the accepted
path and refusal cases. Battery readings and reconnect behavior still
need hardware verification.

### MCHOSE A5 V2 Ultra (3837:100C)

**C / 只读候选，待本项目实机验证。** Added 2026-11-14 only for
`3837:100C`, trimmed product exactly `MCHOSE A5 V2 Ultra`. This is separate
from A7 V2/M7, V3 and first-generation `2023:F013/F015/F019` A5 protocols.
It adds no vendor routing, DPI, identity/configuration/profile initialization,
pairing or firmware commands. The compatibility catalog is descriptive, not
permission to issue I/O.

Static sources (read as text, never executed/imported):

| Source | Fixed evidence / SHA256 |
| --- | --- |
| Official historical [M HUB bundle](https://www.mchose.com.cn/assets/main-DCRwBIvm.js), local `.ai/evidence/mhub/main-DCRwBIvm.js` | 9,375,649 bytes; `405102805e2adeb93073ee2186f6d0193ca1317a6b4657d636e4e611bd25a446` |
| [OpenMouse V2 codec](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/mchose/index.ts) | AGPL-3.0, commit `30d6ad37d0ecc9fff53f86d5058d67a88e07150d`; `d5f309631a878c48c36ab1490323efa44b6e4fc0f67562d99aefc5986afde76b` |
| [V2 HID client](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/drivers/mchose/hid.ts) | Same commit; `6f7c76674959043d5dec88ea64f805ca3ce63446bf7080a43f38824a8b8eefa7` |
| Upstream codec / client tests at that commit | `src/mchose/index.test.ts`: `04f6645eaff3cf06aa994699bac2812f30a013dc03b34b55e3c9f8641a3e98a5`; `src/drivers/mchose/hid.test.ts`: `6aac088b0e0070a025d8e9471e709255708a69084b9ec418297e6d84367c8f58` |
| Local source manifest | `.ai/evidence/a5v2-openmouse-1114n/manifest.json`: `a62c3035b7c04f725b0d9a4b248f1d429278771db8eee4ffbe34c802c812907d`; six pinned files, `executed:false`; source/hash review inherited from research `da7fcc2` |

Official bundle offsets are zero-based UTF-16 code units, not bytes:
`1759898` links the product to decimal PID `4108`; `1990116` lists
`14391:4108` on FF01/FF0B. The reviewed old-generation homepage branch
at `2505710` calls `readCommandEntrance("0x11 0x06",...)`. At `934900`
the command contains `11 06` plus 19 zero parameters; `938281`, `939124`
and `940618` bind its status parser, invert the body and send Feature 11.
This is an exact-target static call chain, not observed 100C traffic.
The upstream codec at lines 273–300 allocates a 64-byte body but inverts
only its first 20 logical tokens; lines 349–360 decode the 11 status bytes.
The HID client's `request` at lines 158–204 independently supplies the
90 ms / 20-pair polling design. Its full `readStatus` (264–298) also reads
identity/version/configuration and is deliberately not transplanted.

Runtime permission is narrower than those sources: `topology.discover`
reopens target metadata with access 0 each call, reads attributes/caps/strings
only and calls the existing `byte_report_sizes(hid,data,caps,2)` only for the
exact product and `FF01:0001`. No `allow_fixed_usage`, raw-descriptor fallback,
Feature query/write or input read participates in discovery. Feature map
keys are canonical decimal strings; `"17"` must own length
`L = max(map.values()) = caps.feature` with `L` exactly 21 or 65. Other
individually proven IDs may coexist but are never sent. Input and Output
maxima cannot stand in for Feature proof. `L < F`, split/alias/nonbyte or
incomplete caps, missing 11 and every other length fail closed.

For both full and partial discovery the fresh, uncached `a5v2_topology`
attestation covers every target path supplied **in that call**. It refuses
the 512-path truncation, duplicate paths, missing/unopenable target paths,
failed attrs/caps, unknown usage, path/attrs disagreement, conflicting or
unresolved parents, multiple physical parents and duplicate/missing FF01
TLCs. Every target collection must have the exact product and a proven
`pnp:usb\vid_3837&pid_100c...` parent; `collection:` fallback cannot authorize
I/O. Failed candidate proof is evicted so the next call retries; unrelated
brands retain their existing cache/channel policy and native exclusions
still precede open. The provider checks the complete attested path set
again after physical grouping. `physical_topology`/the caller supplies the
snapshot: a partial request cannot detect a target path the caller omitted,
nor can this attest hotplug after discovery. It does not claim a global
physical census or carry forward a prior call's uniqueness decision.

The sole request is `11 F9 FF×19` for L21, or
`11 F9 FF×19 00×44` for L65 (lengths include report ID). Existing
`make_request(...,length=64)` inverts that tail to FF and is not used.
Each pair is SET_FEATURE, wait 90 ms, GET_FEATURE(11,L), serially; at most
20 pairs and an independent monotonic soft deadline of 2.0 seconds per
candidate read, checked before SET/wait/GET and after the wait (also after
GET). Insufficient time for the full wait stops the read. The unchanged
isolated MCHOSE worker budget is 7 seconds; the soft check cannot interrupt
a blocked native API call. SET failure/negative/short return ends the read
and releases the handle; GET exceptions invalidate the previous frame.

A reply must actually have length L, ID 11 and command echo F9. Only decoded
payload bytes 0–10 matter: VID `3837` at 0–1, nonzero mouse PID at 2–3,
firmware at 4–7, flags at 8, percent 0–100 at 9, charge at 10. The mouse PID
need not equal receiver `100C`; neither `5253` nor `41E4` is accepted. Empty
status is refused, but valid 0% is retained. Charge nonzero becomes true as
in upstream code; target charge enums are unknown. The upstream **A7 V2
Ultra+ `3837:100B`** fixture is 41%, mouse PID `4021`, flags `09`, charge 0;
its connected bit is false under that decoder, so no connected-bit gate is
added. Its test helper allocates a synthetic **66-byte** wrapper; this is
not a real 100C report length and is rejected here.

Two consecutive valid equal **first 11 decoded payload bytes** are required;
scratch tails may vary. Invalid frames or GET exceptions reset stability,
and previous never survives a new read. This guards echo/stability, not
strict freshness of a device/RF sample or an old same-command buffer. Every
100C failure is exclusive (no FF0B/CFU, report 12, V3 or legacy fallback) and
removes its own provider reading; other devices retain their prior policy.
Public diagnostics use only fixed `A5V2` codes, not raw paths/serials,
frames/product strings or exception contents; server sanitization is unchanged.

Offline regressions in `engine/tests/test_mchose_a5v2.py` and
`tests/test_topology_cache.py` use manufactured 100C frames/Windows metadata
and a fake clock. They are not target hardware evidence. Real descriptor
shape/GET length and ID semantics, correct percent, charge/0% behavior,
sleep/reconnect, native blocking, freshness and official-software coexistence
remain unverified. There is no 100C descriptor or reply capture in this
evidence set and no hardware acceptance or publication claim.

### MCHOSE A7 V2 Ultra

**Connection:** 2.4 GHz receiver (3837:100B, RealTek strings)

The same protocol as the M7 Ultra on MCHOSE's newer vendor id, which the reference driver treats identically: the diagnostics in [#4](https://github.com/HeyOkay/HaloBattery/issues/4) show the same interface shape (collections 0xFF0B:0x104 and 0xFF01:0x01 on interface 2). The status read is documented on the shorter 0x11 report, so both report ids are tried, and the mouse is named from the receiver's own product string. Icon of its own, so it and an M7 Ultra stay two devices. **Unverified** — no A7 V2 Ultra was on hand, so a level out of range is refused rather than shown

On VID `0x3837`, the legacy mouse battery path is limited to PIDs `100A`, `100B`, `1020`, `4015`, `4018`, `4019`, `4021`, `4023`, and `4022`. The first eight come from the [pinned OpenMouse V2 link and model tables](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/mchose/index.ts#L485). `4022` has one [user-reported legacy reading](https://github.com/wushuai0802/myfinder-device-battery/issues/537) and is pending review.

### MCHOSE G7

**Connection:** USB (A8A5:2255, chip 'YJX-CHIP')

A different chip from the M7 Ultra, and a different protocol: a 65-byte output report `00 55 30 A5 0B 2E 01 01 01`, answered by an input report starting `AA 30` whose byte 8 is the level and byte 9 the charging flag. Written from @kek353's own monitor and the device dump in [#8](https://github.com/HeyOkay/HaloBattery/issues/8); only its 0xFF01 vendor collection is written to. Confirmed on @kek353's G7, which answers `aa 30 a5 0b 0a 01 01 01 2e 00 00 00` — 46%, not charging, the same level their own tool shows — and again on its cable (`aa 30 a5 3c 0a 01 01 01 2e 01 00 00`, byte 9 = 1 while charging) with the PID unchanged, so a G7 keeps one icon on the dongle or on the cable. Only the `AA 30` header is relied on: byte 3 differs between the two (`0x0b` against `0x3c`). A level out of range is refused rather than shown

### MCHOSE M7 Ultra

**Connection:** 2.4 GHz receiver (5253:1020)

The vendor collection (usage page 0xFF01; the sibling 0xFF0B never answers): feature report 0x11 (the shorter report, tried first) or 0x12 with command 0x06, every payload byte inverted, which returns `53 52 31 00 02 05 07 00 09 64 00 64` — vid 0x5253, model 0x31, firmware, flags, then the level and the charging byte (1 while charging). The request has to be repeated for each read, and the receiver only relays a real value while the mouse is awake: asleep it answers with zeros, so a silent mouse keeps its last level on a greyed icon. On the cable the mouse answers on its own PID (5253:0031, the number it reports as its model id) and the receiver goes quiet: both connections share one icon, and whichever one reports charging wins

### Pulsar X2 V2 Mini, Pulsar X2 CrazyLight Mini, ATK VXE R1 SE+, VXE R1 Pro Max

**Connection:** 2.4 GHz dongle (3554:F508, 373B:1085, 3554:F58A, 3710:5406) and USB cable (3554:F507, 3554:F58F, 3554:F58C, 3710:3414)

17-byte big-endian frames, report id 0x08: command 0x04 asks for the power details and answers with the level in byte 6, the on-cable flag in byte 7 and millivolts in bytes 8-9, with a checksum (0x55 minus the sum of the first 16 bytes) in byte 16. From andrewrabert/python-pulsar-mouse-tool, which also backs the "HID: pulsar" driver in review for Linux; the Kysona M600 and VXE Dragonfly R1 Pro use the same protocol but their ids are not claimed here. The ATK/VXE control panel of the OpenMouse project (@openmouse/protocol, drivers/atk) lists the R1 Pro Max receiver as 3554:f58a and reads it with the same command 0x04 frame, opening the collection with usage page 0xFF02 and usage 0x0002 - the R1 Pro Max dongle has five other interface-1 collections and the first of them is not the one that answers, so that collection is now preferred; a collection whose output report cannot carry the 17-byte frame is skipped, because Windows refuses that write and the refusal looks exactly like a device that is switched off. The framing is also in G-Wolves' own web driver (mouse.xyz), whose Compx class sends the same report-0x08 frame with a checksum of 0x55 minus the sum of the payload. The R1 Pro Max is confirmed on hardware on both of its transports, by the reporter of #87: this provider read the mouse on its stock 1 kHz receiver, on the `ff02:0002` collection, and on its cable the level agreed with ATK's own panel (hub.atk.pro) with the charging flag following the cable in both directions, so the cable id (3554:F58C) is read on hardware as well rather than only claimed from their report. A frame whose checksum does not match is refused rather than shown. The X2 CrazyLight Mini (#164) was tested by its reporter on both of its transports with this same frame - the dongle and the cable both answered command 0x04 with valid checksums, the cable reporting charging - so both of its ids (3710:5406, 3710:3414) are claimed from that report; the app-side reading was confirmed on their run of this branch in #164 - the dongle read 20 %, the same raw level as their own test, and the cable read while charging.

### Razer Basilisk V3 Pro, Razer Basilisk Ultimate

**Connection:** 2.4 GHz receiver

The standard Razer 90-byte feature report, as used by Synapse and OpenRazer: power class 0x07, commands 0x80 (battery) and 0x84 (charging)

### Razer DeathAdder V4 Pro

**Connection:** 2.4 GHz receiver (1532:00BF)

Same mice protocol: transaction id 0x1F, command class 0x07, command 0x80 answers `02 1f 00 00 00 02 07 80 00 ab`, and raw 0xAB = 171/255 = 67%, stable across polls and unchanged while Synapse runs. Idle, the mouse answers status 04 and keeps its last level on a greyed icon

### Razer Viper V3 Pro SE

**Connection:** USB cable (1532:00DE), 2.4 GHz receiver (1532:00DF)

**Project verification: C, pending hardware validation.** Both IDs use the same
existing battery/charging feature-report reader as Viper V3 Pro (00C0/00C1),
with preferred transaction ID `0x1F`. No other model's handling changes.
The diagnostic report in #78 identifies `1532:00DF "Razer Viper V3 Pro SE"`;
it does not verify battery or charging readings on this project.

Sources: OpenRazer's [mouse IDs](https://github.com/openrazer/openrazer/blob/master/driver/razermouse_driver.h)
define `USB_DEVICE_ID_RAZER_VIPER_V3_PRO_SE_WIRED` / `..._WIRELESS` as `0x00DE` /
`0x00DF`. Its [mouse driver](https://github.com/openrazer/openrazer/blob/master/driver/razermouse_driver.c)
groups them with `VIPER_V3_PRO_WIRELESS` in the charge-level cases and selects
`transaction_id.id = 0x1f`. The [daemon mouse model](https://github.com/openrazer/openrazer/blob/master/daemon/openrazer_daemon/hardware/mouse.py)
with `USB_PID = 0x00DF` exposes `get_battery` and `is_charging`.
OpenRazer is GPL-2.0; only device IDs, transaction values and capability facts
are cited here, with no driver implementation copied.

### Razer wireless mice (other OpenRazer models)

**Connection:** 2.4 GHz receiver or USB cable

The same exchange as the Razer mice above: the 90-byte feature report, command class `0x07`, command `0x80`, transaction ids from OpenRazer's device entries. Pro Click, Pro Click V2 and V2 Vertical, Naga, Viper, DeathAdder, Basilisk, Mamba, Lancehead and others - `KNOWN` in `providers/razer.py` holds the full list. Battery is only read for the models OpenRazer itself reads.

**Conditional recovery from persistent mismatched replies (#489).** A success
status for a different command is still rejected as `STATUS_FOREIGN`; it is
never battery or charging evidence. Previously, this could pin an unverified
interface/transaction ID indefinitely, hiding a healthy existing alternative.
Two fake regressions failed against the original provider: eight polls never
opened the healthy second interface, and six polls never reached an existing
working `0x1F` after persistent foreign replies on preferred `0x3F`.

The first two consecutive foreign reads retain the candidate briefly. The
third removes it from the cache and starts a cursor over the existing ranked
interfaces and allowed transaction IDs. Recovery makes at most two `_read`
calls per poll (at most three including the old cache read), continues across
polls, and wraps even with one allowed candidate. Only a valid battery reply
restores the working cache and clears recovery; ordinary timeout/sleep replies
retain the existing sleeping-cache behavior. Normal successful cache reads
still make one `_read` for battery plus charging. No request, reply matching,
transaction/model table, one-second query wait, three-send limit, or outer
seven-second isolation budget changes. Pack profiles keep their single
approved transaction ID and exact collection constraints. Inventory changes
cannot query an absent cached/cursor path; recovery state is cleared on group
removal or pack reconfiguration and remains scoped to the device group and
physical reader instance.

Offline Clock/Bus tests cover both regressions, bounded all-foreign walks,
transient failures, single-candidate and profile-only recovery, sleep, busy,
short replies, I/O failures, cooldown, inventory changes, pack disable/rematch,
group/parent isolation, unchanged history/charging, and private failure codes.
**Hardware cause remains unconfirmed:** #489's diagnostics identify
`1532:007D` (DeathAdder V2 Pro), alongside separate `1532:007E` (Mouse Dock).
The conditional fake defect does not establish that it caused the reported
failure, or that Synapse caused the mismatched replies. No real HID was tested.

### SteelSeries Aerox 3 Wireless

**Connection:** 2.4 GHz dongle (1038:1838)

The receiver's battery query: it flags its configuration opcodes with `0x40` over their wired values, so the wired `92` stays silent and a 64-byte `00 d2 ...` is answered by a report echoing `d2`. The level byte is the charging flag in bit 7 plus a 1..21 step value (or a direct percentage above 21), as yurtemre7/steel-mouse decodes it; the interface and the product id come from alloyctl's reverse engineering of this exact id, cross-checked against the capture notes at gort818/aerox3-wireless. A level byte of 0 means off or asleep rather than empty, and the 2.4 GHz link sleeps when the mouse is idle - it wakes on the next movement, so a poll that lands on a sleeping mouse simply shows nothing. Works alongside SteelSeries GG; the CS2 Dragon Lore edition (1038:1878) shares the protocol and is included untested The Aerox 5 Wireless (1038:1852, 185C, 1860) and Aerox 9 Wireless (1038:1858, 1874) in 2.4 GHz mode use the same battery exchange in rivalcfg (`0x92` with the wireless flag `0x40`, level `(value - 1) * 5`); the level is confirmed on an Aerox 9 Wireless by @AJD00m in #79 (`d2 04 ...` = 15 %, the same as SteelSeries GG), the charging bit is not tested yet

### SteelSeries Rival 3 Wireless

**Connection:** 2.4 GHz dongle (1038:1830)

The mouse exchange on the same interface and the same `0xFFC0` configuration collection as the headsets, but not the `b0` request: a 64-byte `00 aa 01 ...` out, answered by a report carrying the level. The two references disagree about the reply and neither has been on hardware here, so both shapes are read: a reply that echoes `aa` (level in byte 1, charging in byte 3, as yurtemre7/steel-mouse reads it) and a 3-byte reply read the way flozz/rivalcfg does (level in byte 0, charging in byte 2, the same request and the same hidapi read). A leading report id byte of `0x00` is skipped, a level above 100 is refused in both shapes, and in the 3-byte shape the charging byte has to be 0 or 1 so a stray report cannot pass as a level - the diagnostics print the raw reply and say which shape was used. The collection is picked by usage page `0xFFC0` rather than by interface number, because the Rival 650 has it on interface 0 (rivalcfg issue #202). Works alongside SteelSeries GG; the Gen 2 revision (1038:1872) is included untested

### WLmouse Beast X and Beast X Mini Pro

**Connection:** 8K or 1K receiver, or USB cable

The same feature-report exchange as the Beast X Max (`00 00 02 02 00 83` out, `a1 00 02 02 00 83 <charging> <battery %>` back), on the vendor collection `ffff:0000`. The provider's receiver table lists `0xA887` (Beast X) and `0xA868` (Beast X Mini Pro); the Max is confirmed, these two are not.

### WLmouse Beast X Max

**Connection:** 8K receiver (36A7:A880) and USB cable

Feature request `02 02 00 83`; if there is no reply, the mouse heartbeat is used. Receiver and cable share one icon. A receiver whose mouse is switched off is walked only every fifth poll once nothing is shown (each walk refuses on every vendor collection, ~0.75 s apiece, then listens ~2 s), and at once when the receiver's device set changes (#62 item 5)

### NZXT Lift Elite Wireless (1e71:2101)

**Connection:** 2.4 GHz receiver (enumerates as "NZXT Lift Elite Dongle"); the
same mouse on its USB cable enumerates as `1e71:2129` and speaks the same
protocol, so both ids are read.

No open-source project reads this mouse's battery (OpenRGB covers the wired
Lift's LEDs only), so the protocol comes from a USBPcap capture of NZXT CAM
talking to the dongle ([#148](https://github.com/HeyOkay/HaloBattery/issues/148),
2026-09-30). CAM speaks in 64-byte reports that start `4e`: a request on
interrupt OUT, `4e 02 81 00 b0 ..` (02 = the mouse behind the dongle, `81` =
read a property, `b0` = the telemetry one), answered on interrupt IN with
`4e 02 97 ..` about 25 ms later, after a `4e e5` acknowledgement. In the
reply, bytes 17-18 little-endian are the battery percent (the captures hold
77 then 78 across the reporter's charging session, and 84 while wired) and
bytes 8-9 are the cell voltage in millivolts (4093 wireless, 4348 while
charging); byte 22's low bit reads 1 while the mouse is on its charging cable.
The wired id (`1e71:2129`) carries the identical `ffca:0001` collection and
was read by CAM with the very same request. The flags byte 7 and the
rest of the frame are not decoded and nothing is guessed from them. The
conversation rides the `ffca:0001` collection (the same page OpenRGB uses for
the wired Lift), picked by usage page. **Confirmed on hardware** by @MrBeat93:
both connections read (2.4 GHz and USB cable); the level tracks CAM (one step
above its smoothed panel) and charging follows the cable. While NZXT CAM
itself is open the dongle stops answering this request - the app keeps the
last value on a greyed icon, so live readings want CAM closed.

## Mice and keyboards

### VGN 2.4G keyboard receiver (320F:5088)

**A — one historical project-maintainer hardware reading (2026-11-05).**
The [VGN HUB official driver](https://drive.vgnlab.com.cn/), bundle
[`assets/index-ZngoA_qG.js`](https://drive.vgnlab.com.cn/assets/index-ZngoA_qG.js)
(fetched 2026-11-05 in the supplied evidence), lists `320F:5088 / FF1C:0092`,
report `4`, receiver, type `weisheng`, for VGN S99 / V98 PRO / VXE75 V2 2.4G
Dongle. Its `getElectricQuantity()` sends `sendReport(4, [0,0,0x1A,6,0,0,0])`;
the input callback takes `data[7]` when `data[2]==0x1A` (data excludes the ID).
The vendor bundle has no identified open-source licence; only protocol facts
are used in the independent `providers/vgn_keyboard.py` implementation.

Only this VID/PID and collection qualify. The same byte-array descriptor checks
as G3M must prove input/output report `4` are each exactly 64 bytes including
the ID. Unknown lengths or non-unique eligible collections send nothing. The
only query is `04 00 00 1A 06` plus 59 zeroes: byte 1 is `00`, not G3M's `20`.
A reply must be exactly 64 bytes with `r[0]==04`, `r[3]==1A`, `r[4]==06` and
`r[8]` in 0..100. An exact request echo or a malformed reply is ignored; an
otherwise identical zero-percent frame cannot be distinguished from an echo.

Maintainer caps: interface 1 `FF1C:0092`, input/output 64 bytes, report `4`.
While asleep the receiver returned `04 00 00 FF 06 00...` 15 times; after key
input it returned `04 00 00 1A 06 00 00 00 5D...`, or 93%, while VGN HUB showed
94%. `r[3]==FF` means asleep/offline and produces no new reading or error;
the engine retains an unconfirmed grey historical reading as for silence.
Charging is unknown (`charging_known=False`); no response checksum is guessed.
The device product string is the display name, or `VGN 2.4G 键盘` if empty.

This revises the earlier blanket prohibition on querying `5088` in
[batch-3 research](research/batch3-protocols.md#45-vgn-24g-键盘接收器-320f5088-2026-11-05-补充):
official evidence now names the ID, rather than borrowing G3M's protocol.
Rainy75 (#23) shares `320F:5088` and the product string `Wireless Gaming Keyboard`
but is absent from the VGN device table and is **unverified, not claimed
compatible**. ID, collection, descriptor and product cannot distinguish it, so
it may receive this read-only query; replies outside the validated format never
produce a level. Wired `320F:5055` and other IDs are excluded. A single 93%/94%
comparison and partial sleep/wake observation do not validate every listed VGN
model or firmware, charging transitions, independent cold starts or final UI.

### MCHOSE G98 V3 (3837:1015, QHW)

**Project verification: C, pending hardware validation.** Only the exact product
string `MCHOSE G98 V3 2.4G` and collection `FF80:0001` are eligible. Both input
and output must declare only report ID `4D`, with descriptor capacities of at
least 10 and 8 payload bytes respectively. Windows caps lengths include the ID
slot. The request is zero-padded to that output capacity; input must have its
exact descriptor length and ID. Unknown lengths/IDs and ambiguous collections
are refused before command I/O. No probing on `FF70`, `FF81` or `FF31:0074`.

The only output payload is `01 03 00 04 09 00 ss cc`, where the sequence starts
at zero, wraps at 256, and `cc = 0E XOR ss`. A reply must echo version, flags,
command `0904`, bizCode and sequence, and declare exactly two data bytes:
`charge level`. Percentage is 0..100; charge 0 is discharging, 1 charging,
2 full (charging=false); other values are rejected. The trailing reply checkCode
algorithm is unconfirmed and is **not** validated using a guessed XOR. Padding,
fixed hardware report lengths, full-state behavior, independent cold-start reads
and stale receiver replies while asleep/off still need real captures.

### MCHOSE G87 V2 (3837:3033, GLW)

**Project verification: C, pending hardware validation.** The PID is shared with
other keyboards, so the exact product `MCHOSE G87 V2 2.4G` and collection
`0001:0000` are mandatory. `FF31:0074`, standard keyboard/mouse/consumer
collections and other product names never receive these requests. Output must
be unnumbered, 64 payload bytes (65 Windows/hidapi output bytes). Input must
declare exactly one ID and at least 64 payload bytes. That descriptor ID and
capacity determine the exact accepted input layout: hidapi strips the zero ID
slot on unnumbered input, but retains a nonzero ID. Multiple IDs are rejected,
because collection-wide maximum caps do not prove per-ID capacity.

Only three output requests are used: `04` reads base offset 0/length 56; then
`05` reads the active profile at offset `64*profile`/length 56 and
`64*profile+56`/length 8. The `55 cmd 00 sum len offsetLE 00` header is padded
to 64 payload bytes; sum is the low byte of payload[4..63]. Base data[0] must
be in 0..3; a 0..3 permutation in data[2..5] maps it to the active slot,
otherwise the documented legacy direct index is used and diagnosed. Invalid
indices stop the read; no `setBase`, repair, handshake, heartbeat or settings
commands are sent. Replies must start `AA`, echo command and offset, and declare
the full requested length; a short final segment is not a shorter HID report.
Both segments must be complete before using config[32]: low seven bits are a
0..100 percentage and bit 7 is charging. A failed read never becomes zero.
Reply checksum/other header flags are unconfirmed and are not guessed. Active
profile changes during a read, charging/full transitions, padding, cold-start
independence and sleep/off caching require hardware acceptance.

For both keyboards, descriptor IDs come from Windows `HidP_GetValueCaps` and
`HidP_GetButtonCaps` using the existing zero-access discovery handle, without
reading device input or feature reports. Reads have a one-second/32-frame bound
per request. The mouse provider explicitly skips both keyboard PIDs even when
keyboard matching fails. Provider diagnostics record refusals and unconfirmed
protocol boundaries, also exposed in the engine JSON health diagnostics. Native
UI text is unchanged and does not consume that additional diagnostics array.
An unresolved Windows USB parent is refused: path-scoped readers cannot rule out
another collection belonging to the same receiver. Tests use synthetic HID/caps
only, not hardware evidence.

Sources: [batch2 research, sections 1/3 and source table M1/M2](research/batch2-protocols.md),
the official [M HUB application](https://www.mchose.com.cn/assets/main-ChPQDflP.js)
and [CZ SDK](https://www.mchose.com.cn/cizhou/CZ_SHARED_DATA/main.b1d3fb6f68d495cc5961.js)
(SHA256 recorded in the research). No open-source reuse licence was found for
the vendor code. These readers independently implement documented protocol
facts; no vendor source or automatic repair branch was copied. Community
G87 `3837:201B`, G87 `41E4:2001`, K99 and G98 V2 protocols differ from these
QHW/GLW readers and are not reused here. `41E4:2001` is now separately gated by
the [BY reader](#mchose-41e42001-and-other-41e4-identities). The research table records their MIT, missing or
unverified licence status; none establishes acceptance for these two identities.

### Keychron Ultra-Link 8K, Keychron M5

**Connection:** 2.4 GHz receiver (3434:D028) and USB cable (3434:D048)

Keychron's vendor protocol on interface 4: a 64-byte feature report `b3 06` (status), answered by a 64-byte input report `b4 06` whose byte 20 is the level, retried up to three times. From csutcliff/keychron-battery-dkms, which implements it for these two ids. **Unverified** - no Keychron device was on hand, so a level above 100 is refused rather than shown

### Lofree Hyzen

**Connection:** 2.4 GHz dongle (388D:0025)

The transaction Lofree's own web driver (hyzen.lofree.tech) uses, on report 0x04 of the vendor collection 0xFF1C:0x92: start (`00 00 01`), the command, end (`00 00 02`), each acknowledged in byte 2. Command `AA` asks if the keyboard is online, command `1A` returns the level in byte 7. As in the web driver, only the dongle is read, and not while the same keyboard is on its cable; no charging state. **Unverified** - no Lofree keyboard was on hand

### Logitech G502 LIGHTSPEED, G502 X PLUS

**Connection:** Lightspeed receiver (046D:C539, 046D:C547)

HID++ 2.0 on the receiver's vendor interface: the device name (feature 0x0005) and the first battery feature the device supports (0x1004 unified battery, 0x1000 battery status or 0x1001 battery voltage; the G502 LIGHTSPEED reports voltage, converted to % with the Li-ion curve used by Solaar, the G502 X PLUS the unified battery percentage). The icon follows the device's unit id (feature 0x0003). Works alongside G HUB

### Razer BlackWidow V3 Pro

**Connection:** 2.4 GHz receiver (1532:025C), cable (1532:025A)

The standard Razer commands: class `0x07` id `0x80` for the level (0-255, shown as a percentage) and id `0x84` for charging. The keyboard answers on its own control collection, not a `ff00` vendor page - the probe order's ranking is a preference, not a filter, so it reaches any collection that answers. From OpenRazer's keyboard driver: `razer_attr_read_charge_level()` reads the wireless id with transaction id `0x9F` and the wired id with `0x3F`, and `razer_get_report_params()` puts both on USB interface 2. **Unverified** - no Razer keyboard was on hand; the diagnostics name every interface/usage they try, so a dump from the reporter of #56 settles it

### Razer DeathStalker V2 Pro TKL

**Connection:** HyperSpeed receiver (1532:0296) or USB cable (1532:0298)

The standard Razer commands (class `0x07` id `0x80` for the level, 0-255 shown as a percentage, and id `0x84` for charging) with OpenRazer's keyboard-driver values: transaction id `0x9F` on the receiver on USB interface 2, `0x1F` on the cable on interface 3 (`razer_attr_read_charge_level()` and `razer_get_report_params()`). That interface is asked first, the others stay a fallback. The receiver's product string is " DSV2Pro TKL", without a wireless word, so the PID is listed in `KNOWN` and always polled. The icon shows the keyboard pictogram. Confirmed on hardware over the receiver (#106)

### Razer DeathStalker V2 Pro, BlackWidow V3 Mini, V4 Mini and V4 Tenkeyless HyperSpeed

**Connection:** HyperSpeed receiver or USB cable

The same exchange as the DeathStalker V2 Pro TKL above, with the ids and interfaces from OpenRazer's keyboard driver: DeathStalker V2 Pro 1532:0290 (receiver, `0x9F`, interface 2) and 1532:0292 (cable, `0x1F`, interface 3); BlackWidow V3 Mini HyperSpeed 1532:0271 / 0258 and BlackWidow V4 Mini HyperSpeed 1532:02BA / 02B9 (`0x9F` / `0x1F`, both on interface 3); BlackWidow V4 Tenkeyless HyperSpeed 1532:02D5 (receiver, `0x9F`, interface 2) and 1532:02D7 (cable, `0x1F`, interface 3). **Unverified** - only the DeathStalker V2 Pro TKL has been tested on hardware so far

### AULA V9Pro+ (320F:22BA, 2.4 GHz receiver)

**C - contributor hardware readings, 80 % and 48 % on 2026-11-18; pending this project's own
verification.** `providers/aula_mouse.py` sends one output report on collection `FF1C:0092` (report
id `04`, 64 bytes in and out) and reads the percentage from the reply. Battery only; no charging
state is claimed.

```
request  04 00 00 1A 00 00 00 00 00 00 00 00 00 00 00 00  (then 48 zero bytes)
reply    04 00 00 1A 00 00 00 00 50 00 00 00 00 00 00 00  (then 48 zero bytes)
```

`[8] = 0x50 = 80 %` in the captured reply. The echo covers `[1..7]` but not the parameter byte,
which stays `00`, so only `[3]` is compared - comparing `[4]` rejects every real reply. `320F` is a
shared vendor id (HECATE `706E`, VGN `5088`), so the reader also requires product string
`AULA-V9Pro+`, interface 1 and a single proven `04/64` report in each direction before it writes.
The vendor app reaches the same answer with `00 00 1A 00`; no handshake, checksum or `SetFeature`
is involved.

`[9]` is the charging state, measured on 2026-11-18 with the cable unplugged, plugged and unplugged
again, nine samples at each state:

```
reply    04 00 00 1A 00 00 00 00 50 00 ...   unplugged, 80 %, [9] = 00
reply    04 00 00 1A 00 00 00 00 52 01 ...   charging,  82 %, [9] = 01
reply    04 00 00 1A 00 00 00 00 52 00 ...   unplugged again, 82 %, [9] = 00
```

`[9]` read the same value for all nine samples of each state, and the percentage stayed at 82 after
unplugging, so `[9]` tracks the cable rather than the level estimate. Only 0 and 1 are accepted; any
other value drops the reply instead of guessing.

### AULA F87ProV2 (0C45:FEFE, 2.4 GHz receiver)

**C - contributor hardware readings, 48 % on 2026-11-18; pending this project's own verification.**
`providers/aula_keyboard.py` sends the status page on collection `FF60:0061`: unnumbered 32-byte
reports, so the Windows buffer is 33 bytes and hidapi returns 32. The level sits in `[25]`.

```
request  00 AA 10 18 00 00 00 00 00 00 00 00 00 00 00 00  (then 17 zero bytes)
reply    55 10 18 00 00 00 00 00 00 00 00 12 A6 38 11 27 66 01 00 00 66 01 00 00 02 30 00 00 00 00 00 00
```

`[25] = 0x30 = 48 %` in the captured reply; the percentage bounced 58/64 inside one unplugged phase,
so a rising level is not evidence of charging. The reply echoes request `[2..4]` into `[1..3]`; the
vendor app polls page `18` with the same group and sub-command and that reply differs only in the
echoed byte, so all three are compared before the level is trusted. `0C45` and `FEFE` also appear on
other brands' receivers, so the reader requires product string `AULA F87ProV2D Dongle`, interface 3
and a single proven `0/33` report in each direction.

One bring-up note, not proven to be a device rule: an idle keyboard sometimes accepts the output
report without answering, so one silent attempt is repeated (a rejected reply is not).

Charging is not exposed by this receiver. Four queries the vendor app also polls were captured with
the cable unplugged, plugged and unplugged again, eight samples each: page `00` (only the percentage
moved), page `18`, `AA 13 10 00 00 00 01` and `AA 10 08 30 00 00 01`. Every byte of the last three
stayed identical across all three states, so `[24] = 02` is not a charging bit and the reader keeps
`charging_known = False`.

### AULA F99 MAX (05AC:024F, 2.4 GHz receiver)

**C - official-driver static extract and one read-only local capture; pending this project's hardware
validation.** `providers/aula_f99max.py` is a separate reader, not an F87ProV2 fallback. Its target
is the shared USB identity `05AC:024F`, product string `F99 MAX Dongle`, one physical parent and its
only `FF60:0061` collection. Before opening it requires a proven, unnumbered report `0` with exactly
33 Windows bytes in both directions (32 hidapi payload bytes). Unknown report maps, an unresolved
parent, or a duplicate collection produce zero I/O.

The only requests are the two `GET_DEVICE_INFO` packets below, each report ID 0 plus a 32-byte
payload. They are sent in this order and no retry, configuration, lighting, mapping, reset, pairing
or firmware command is a fallback.

```text
00 AA 10 18 00 00 00 00 + 24 zero bytes
00 AA 10 18 18 00 00 01 + 24 zero bytes
```

Both 32-byte replies must be complete. The first must begin with 55 10 18 00; the second must begin
with 55 10 18 18 and echo the final page/address marker at frame bytes [3..6] as 18 00 00 01.
After the eight-byte report-0 header, the first reply payload bytes [4..7] at frame bytes [12..15]
must self-identify firmware 0C45:800A. Payload bytes [17] and [18] at frame bytes [25] and [26]
are respectively an integer 1..100 percent and chargeStatus limited to 0 or 1. All-zero payloads,
short frames, bad echoes, a foreign
firmware identity, invalid levels, invalid charge values and silence produce no card. `chargeStatus`
is preserved as the official semantic, but no cross-state physical capture is available, so charging
remains unverified (`charging_known = False`).

## Controllers

### Flydigi APEX5 (37D7:2501)

**C — pending this project's hardware validation.** `providers/flydigi.py` follows
[batch-3 research §4.3](research/batch3-protocols.md#43-apex5-37d72501).
Only `37D7:2501 / FFA0:0001` qualifies, with one eligible collection per physical
device. Input report `04` and output report `03` must each be proven 32-byte
byte arrays by Windows caps, including the report ID. APEX5's additional output
`08` (13 bytes including ID) is allowed but never written; its capacity cannot
substitute for report `03`. `FFEE:0001`, charging docks and other PIDs are excluded.

The only request is GET_INFO: `03 5A A5 01 02 03` plus 26 zeroes, with the request
sum `03` at byte 5. No IMU/third-party-control enable, rumble, trigger, lighting
or mode-setting commands are sent. Replies must be exactly 32 bytes, start
`04 5A A5 01 01 00 80` (observed single-fragment APEX5 model) and identify wired
`01` or dongle `02` at byte 7. Other models/fragments remain unknown.

Byte 12's low nibble is a tier 0..5, mapped to 0/20/40/60/80/100 with a nonempty
`approx` label and `kind="gamepad"`. It is never advertised as 1% precision.
High nibble `01` is the vendor charging sentinel: report charging and explicitly
clear the percentage, including any historical value. High nibble `00` is the
non-charging case and requires tier <=5; other states are rejected, without
clamping bad tiers to charging. No response checksum algorithm is assumed.

Sources F1/F2/F3: mkaliaha/openflydigi commit
`11653507bbe4dc77f3c479c2a7aaebf25bbda995`,
[PROTOCOL.md §2/§7](https://github.com/mkaliaha/openflydigi/blob/11653507bbe4dc77f3c479c2a7aaebf25bbda995/PROTOCOL.md)
(CC0-1.0),
[device.py](https://github.com/mkaliaha/openflydigi/blob/11653507bbe4dc77f3c479c2a7aaebf25bbda995/flydigi/device.py)
and [motion.py](https://github.com/mkaliaha/openflydigi/blob/11653507bbe4dc77f3c479c2a7aaebf25bbda995/flydigi/motion.py)
(MIT, copyright 2026 Mikalai Kaliaha), checked 2026-11-04.
The [per-file licence index](https://github.com/mkaliaha/openflydigi/blob/11653507bbe4dc77f3c479c2a7aaebf25bbda995/LICENSE)
distinguishes MIT protocol code from the GPL GUI. Only protocol facts were
independently implemented; MIT/CC0 are compatible with this project's AGPL.

Still needs Windows wired/dongle caps, all six tiers, charging/unplugging,
sleep/wake, removal/reconnect, official-software coexistence and cross-firmware
comparison. Source-reported wired/dongle success is not this project's acceptance.

### BETOP gamepads (20BC / 20DD)

**C — public-protocol candidate, pending hardware validation (#1101).** `providers/betop.py`
follows BrimDeck `src/BrimDeck.Core/Brands/Betop.cs` (Apache-2.0), cross-checked against the MIT
`oitsukiii/betop-battery`, HaloBattery `beitong.py`, `vigil-watt` and BETOP client 2.6.2
(`JoypadConnHelper`). Only the exact VID:PID rows in `PIDS` (vendors `20BC` and `20DD`) are eligible;
there is no wildcard. The collection is the vendor usage `0003` on page `00FF` (Windows) or `FF00`
(HID order). Usage 2/5/6 are never opened. Each USB parent needs exactly one such collection, and
input and output report `02` must each be proven by the runtime descriptor (each
matching its direction's maximum length in 5..64 bytes including the report ID);
otherwise nothing is sent.

Firmware generations differ. Scrambled-only PIDs (`5126 5128 5145 5146 5154 5155 515D 515E 5169 516A`)
get the scrambled request, both-mode PIDs (`5125 5127`) get scrambled first and plain once if silent,
and plain-only PIDs get the plain request. The scramble maps the high nibble through
`0,A,6,F,1,C,2,9,E,3,7,D,4,B,5,8` and xors the low nibble with `8` (`15` becomes `AD`).

Requests, zero-padded to the proven output length, are `02 15 00…` (plain) and `02 AD 00…`
(scrambled). Replies must have exactly the proven input length. Plain: `02 15 LL 00 5S`
with `1 <= LL <= 100` (`S != 0` means charging). Scrambled: after unscrambling bytes 1..4
(byte 0 staying `02`), requires command `15`, byte 3 equal to `00`, `1 <= LL <= 100`, and uses
`unscramble(raw[4]) & 0x0F != 0` for charging (matching BrimDeck `Betop.cs`: KP20 reads state
unmasked while an echoed request unscrambles to `02 15 08 08 08` and is rejected by byte 3).
Level `0` (not-ready placeholder), the request echo and any invalid report ID or plain high nibble
are rejected. No mode, profile, vibration, reset, pairing or firmware command is sent.
The reader keeps the last reading as cached/offline while the receiver stays in the USB tree.

Still needs: real captures per PID, which PIDs use which firmware generation, charging and sleep
behaviour, and comparison with the BETOP client.

### 8BitDo Pro 2, Pro 3, SN30 Pro, SF30 Pro in D-input mode

**Connection:** Bluetooth (2DC8:6006 and the other ids in `providers/eightbitdo.py`) or USB

Listened to, never written: byte 14 of the controller's enhanced input report (report 0x01 over Bluetooth, 0x04 over USB; bits 0-6 the level in %, bit 7 charging), as SDL reads it. The controller sends that report only after Steam or a game has switched it on, see the note below the table. The Pro 3 (2DC8:6009) is the exception: its descriptor declares one input report, 0x04, on both transports, and it carries the level in byte 14 at all times, so the Pro 3 shows its level without Steam - **confirmed on a real Pro 3 over Bluetooth**, with Steam closed and the controller freshly turned on. In XInput mode these controllers are read as Xbox controllers. The other models are **unverified**, so a level of 0 or above 100 is refused rather than shown

### GameSir G7 Pro; FlyDigi Vader Pro

**Connection:** 2.4 GHz receiver (shows up as an Xbox controller)

Windows.Gaming.Input battery report: exact percentage and charging state. XInput is the fallback (four levels only)

### Nintendo Switch Pro Controller, Joy-Con (L) / (R)

**Connection:** Bluetooth (057E:2009, 2006, 2007)

Byte 2 of the controller's own input report: level 0-8 in steps of 2 (full, medium, low, critical, empty) and the charging bit, shown as SDL shows it (level / 8, so 100 / 75 / 50 / 25 / 0 %) with the level name in the tooltip. When Steam has put the controller in the full mode, the 0x30 reports carry the byte and nothing is written; otherwise one read-only subcommand (0x02, request device info) is sent and its 0x21 reply carries the byte. The controller mode is never changed. USB is not read (the controller charges there). **Unverified** - no Switch controller was on hand, so a level above 8 is refused rather than shown

### Sony DualSense (PS5)

**Connection:** USB or Bluetooth

Read straight from the HID input report (USB byte 53, Bluetooth full report byte 54). Over Bluetooth, see the note below the table

### Sony DualShock 4 (PS4)

**Connection:** USB cable and Bluetooth (054C:09CC)

Read straight from the HID input report: exact percentage and charging state (USB byte 30, Bluetooth full report byte 32). Over Bluetooth, see the note below the table

### Steam Controller (2025) with its puck

**Connection:** 2.4 GHz puck (28DE:1304 Proteus, 28DE:1305 Nereid)

Listened to, never written: the puck relays each controller on its own vendor collection (usage page 0xFF00 / usage 0x0001) on interfaces 2 to 5, one interface per controller slot, as SDL's driver reads it (src/joystick/hidapi/SDL_hidapi_steam_triton.c). Input report 0x43 carries the charge state in byte 0 (1 discharging, 2 charging, 4 charging done) and the level in % in byte 1; reports 0x79 and 0x46 report a controller connecting or disconnecting, and 0x42, 0x45 and 0x47 are the controller's state reports. The puck sends 0x43 about every 2.5 s while the controller is awake - ~0.4 Hz, measured over ~9k frames by [CouchTurtle/sc2-research](https://github.com/CouchTurtle/sc2-research) and on live hardware by [eva-val/steambattery](https://github.com/eva-val/steambattery), and #58's first tester run is what showed the original 0.4 s listen window missing it. A slot with a live controller is therefore listened to for up to 5 s per poll (twice the cadence) and stops early on a disconnect; a quiet slot costs only the short window. The last level is kept between reports the way SDL keeps it; a slot that goes quiet keeps its last value greyed, and a disconnect removes the icon at once. SDL sends rumble, IMU and a lizard mode command over the same report and disables lizard mode every 3 seconds - none of that is sent here, so the controller keeps behaving the way the user's games expect. The older 2015 Steam Controller and its dongle speak a different protocol and are not covered. **Confirmed on hardware** (@Kosminaut13, #58): his run caught the 0x43 report inside the 5 s window - `43 01 5f` at 95 % while awake and `43 04 64` at 100 % charging on the cable, with the tray following both states and an asleep slot keeping its last value greyed. A level above 100 is refused rather than shown

### Xbox-compatible controllers (other models)

**Connection:** USB or the Xbox wireless adapter

Any Xbox-compatible controller is read the same way as the GameSir G7 Pro: the battery level from `Windows.Gaming.Input.RawGameControllers`, with XInput's coarse level (low / medium / full) as the fallback. Controllers other than the GameSir have not been individually tested.

## Bluetooth

### Bluetooth devices, tested on the 1MORE SonoFlow headset

**Connection:** Bluetooth (on by default, can be turned off in the menu)

The level Windows itself knows (`DEVPKEY_Bluetooth_Battery`). Only devices connected right now are shown: the link state comes from WinRT (`BluetoothDevice.ConnectionStatus`, the same source as Windows Settings). A device that is also read over HID keeps one icon: the HID reading wins and the Bluetooth copy is dropped

## Others

### VGN Dragonfly3 SE 391D:1A01

**C — protocol implemented, no hardware validation.** Independent battery-only
implementation in `providers/vgn_dragonfly3.py`; only `391D:1A01 / FF01:0010`.
The other diagnosed collection `FF05:0002`, wired `1001`, Pro `1A03` and all
other PIDs are excluded. Unknown report layouts or more than one eligible
collection on a physical receiver cause no open/query.

Source: the official [VGN HUB](https://drive.vgnlab.com.cn/) bundle
`assets/index-ZngoA_qG.js`, supplied at `.ai/evidence/vgnhub/index-ZngoA_qG.js`,
retrieved 2026-11-05, SHA256
`53adfab22f478249bdb9117bb26cedf8a7d3c6c561f2f2eb735e7d86e943be63`.
No source commit or redistribution licence was provided for the proprietary
bundle. Only protocol facts were extracted; vendor implementation code is not
copied or bundled by this change. Stable locators within this exact artifact
(zero-based UTF-16 character offsets, not byte offsets):

- `1718131`: device table, VID 14621 / PID 6657, usage page 65281 / usage 16,
  `customDeviceType:"yongjiaxin"`, receiver, report ID 0.
- `2755846`: `Yd.GetBattery=48`; `2758803`: `class oc`, report ID 0.
- `2776232`: `oc.getBattery`; `2784545`: `oc.sendCmd` and adjacent
  `sendHidBuffer`; `2781311`: `oc.readHidBuffer` reply handler.
- `2884917`: `yongjiaxin` dispatch to `oc`.

REA static inventory Evidence
`ev_4a033baf1ccf93b5e4f41d744777c7f6c6e2de3aaf6b1f738874aac6e03bb5d4`
parsed the supplied JS without execution. Its semantic graph hit a node limit;
the protocol facts above were checked directly at the listed source locations.
Neither the static analysis nor synthetic tests establish hardware behavior.

| Item | Implemented boundary |
| --- | --- |
| Request | WebHID Output ID 0, 64-byte payload: `55 30` + 62 zeros. Hidapi supplies an additional leading ID-0 slot, 65 bytes total. No checksum is added by `oc.sendCmd`. |
| Descriptor gate | Windows input/output lengths exactly 65, each direction proving only report ID 0 using the existing byte-array capability checks (including a lone selector array spanning 0..255). Collection maxima alone are insufficient. |
| Input | Unnumbered hidapi input is exactly 64 bytes, without an ID slot. HUB correlates payload `[1]==30`, takes `[8]` as battery and treats `[9]==1` as wired with no battery reading. This implementation requires 0..100, rejects the exact request echo and emits no reading when wired. |
| Unknown fields | The upstream handler does not check an input report ID, byte-0 signature, or response checksum. This reader accepts only descriptor-proven unnumbered input; it does not invent a signature/checksum or interpret the wired byte as charging. |

One battery request only; no online probe, DPI, lighting, configuration, save,
mode change or firmware command. Silence uses `battery_hid`'s bounded no-reading
behavior and does not become an engine error. Charging remains unknown.
`engine/tests/test_vgn_dragonfly3.py` replies are **synthetic**, derived from the
handler, not captures. A zero-percent response identical to the request echo
is conservatively discarded. Actual Windows caps, firmware response padding,
stale receiver responses during sleep, wired/unwired transitions, physical
battery accuracy and official-driver coexistence remain unverified.

### Ninjutso Sora V2 legacy receiver 1915:AE1C

> Historical implementation. For AE1C and AE11 the [2026-12-14 status-only path](#2026-12-14-issue-follow-up) supersedes the profile and settings sequence below. Other variants retain their separate rules.

**C — protocol implemented, no hardware validation.** Independent read-only
implementation in `providers/ninjutso_legacy.py`. Only `1915:AE1C / FFA0:0001`
with product name exactly `Ninjutso Sora V2`; collection evidence is the task's
user diagnosis #112. AE8C/AE8A are not added: upstream lists their PIDs but does
not prove their collection. The compact `Ninjutso Sora V2 8K` format is excluded.

Source: [OpenMouse-Project/mouse-protocol](https://github.com/OpenMouse-Project/mouse-protocol),
commit `30d6ad37d0ecc9fff53f86d5058d67a88e07150d` (current head checked 2026-11-05),
[`src/ninjutso/index.ts`](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/ninjutso/index.ts)
lines 2, 8, 25–28, 36–37 and 135–139 (identity, legacy report and builder), and
[`src/drivers/ninjutso/hid.ts`](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/src/drivers/ninjutso/hid.ts)
lines 63–70, 441–442, 631–655 and 699–702 (selection, fields and read path).
[`package.json`](https://github.com/OpenMouse-Project/mouse-protocol/blob/30d6ad37d0ecc9fff53f86d5058d67a88e07150d/package.json)
declares **AGPL-3.0-or-later**, compatible with this project's AGPL-3.0-only.
Sources were read through the GitHub contents API at that fixed commit.

All offsets below include the feature report ID. WebHID send payloads exclude
that byte; `receiveFeatureReport`/hidapi feature replies include it.

| Step | Exact read-only request and response |
| --- | --- |
| Active profile | Feature ID 5: `05 0D 00 00 01 00 00 16` + 24 zeros (32 total, payload 31). Wait 15 ms, get report 5/32 bytes; profile is reply `[9]`. Only a well-sized ID-5 zero-profile reply gets one retry, as in upstream. Silence/malformed replies stop; a second zero stops. |
| Configuration block read | Feature ID 4: `04 26 00 00 01 00 <profile>` + 697 zeros (704 total, payload 703). Wait 90 ms, get report 4/704 bytes. No setting is modified by this read request. |
| Integrity | Require exactly 704 bytes and ID 4; `sum(reply[0:701]) == reply[702] + (reply[703] << 8)`. Byte 701 is deliberately excluded, with no modulo, matching upstream. |
| Battery | Upstream slices at offset 9 and reads data `[7]`/`[8]`, hence full reply `[16]` is percent and `[17]==1` is charging. Accept percent 0..100 and charging 0/1; reject other values. |

Before opening, require a unique physical collection and descriptor-proven
feature sizes `4:704` and `5:32`, with collection maximum 704. The shared size
proof now supports feature caps as well as input/output; topology invokes it
only for this exact new identity/collection. No size is inferred from a maximum.
The active profile must be nonzero (1..255); no unproven upper limit or command
echo/header signature is invented. A settings-request echo fails the checksum.

`readLegacySettings` requires no entering/exiting configuration mode, control
command, write/save, profile switching, firmware read or paired-product query.
The new report-6 battery commands 18/17 are **not** used. The normal engine reader
process provides the existing outer isolation/deadline for synchronous feature
I/O. Empty/invalid replies yield no reading and no engine error; previous readings
retain the existing stale-history behavior.

`engine/tests/test_ninjutso_legacy.py` uses **synthetic** replies. Upstream's own
`src/drivers/ninjutso/hid.test.ts:188–244` supports field/checksum offsets but has
inconsistent fake descriptor/report metadata (report-4 count 704 vs driver
payload 703, short ID-5 fake response, zeroed report/header bytes); those mocks
are not descriptor evidence. The driver itself allocates payload 703 and reads
through full reply offset 703. Runtime descriptor proof is mandatory; a real
704-byte payload/705-byte full report, array/split layout that cannot prove
both sizes, or compact 74-byte full report is rejected rather than guessed.
Actual Windows feature transfer lengths, wake/sleep behavior, cached-response
freshness, charge transitions, firmware variants and official-driver coexistence
remain unverified. No hardware was accessed in this task.

### Deferred VGN N75 V2 391D:2A01

**Not implemented.** The same official VGN HUB bundle above lists
`vendorId:14621,productId:10753` at UTF-16 offset `1720691`, with
`FF02:0002`, receiver, report ID 19 (`13` hex), and `beiying` dispatch. Task
diagnosis #97 for `VGN N75 V2 2.4G Dongle` shows only vendor `FF00:0001`, alongside
standard collections. This contradicts the exact official collection; the
`FF00` path must not be substituted or inferred from the shared VID/PID/name.
No provider or compatible-device claim is added. Required evidence: the correct
receiver/firmware's matching collection, descriptor-proven input/output or
feature IDs and lengths, and a battery request/reply tied to that precise
variant. Further N75 implementation remains deferred under the revised brief.

### Rapoo VT nrf54L passive input 24AE:1411 and listed wireless IDs

**C / 被动接收，待本项目实机验证.** The 69 exact wireless PIDs below are
implemented, including VT3S `24AE:1411` (**用户实机验证，#120**).
`24AE:1601` remains **D / not implemented**. Each PID was checked against the official
[Rapoo A HUB](https://hub.rapoo.cn/) bundle supplied at
`.ai/evidence/rapoohub/index-cgGQw9wn.js`, retrieved 2026-11-05 from
`https://hid.rapoo.cn/AHUB_WEB/dist/assets/js/index-cgGQw9wn.js`. SHA256:
`09a7906e669d75275a77ab394207bb6ab7264efa6eb6998fea3c792a31a36ecf`.
Only protocol facts were extracted; no vendor implementation was copied.
No redistribution licence or source commit was supplied for this artifact.

| Target / task diagnosis | Exact official identity and dispatch | Decision |
| --- | --- | --- |
| `24AE:1411`, #120 VT3S (not MAX) | `model:"VT3S"`, `mainControl:"VT3S"`, product IDs `[17937,5137]` (`4611,1411`); `dongleModel:"Dongle_NordicL5"`, `driver:"VT_nrf54L"`, MCU `N54L15` | C / 用户实机验证，#120: passive Input 07, 19 bytes, 67–68%; project hardware verification pending. |
| `24AE:1412`, #120 VT3 dual 8K | `model:"VT3"`, `mainControl:"VT3"`, product IDs `[17938,5138]` (`4612,1412`); `dongleModel:"Dongle_NordicL5"`, `driver:"VT_nrf54L"`, MCU `N54L15` | C / passive input only, pending hardware verification. |
| `24AE:1421`, #86 VT3S MAX | `model:"VT3S MAX"`, `mainControl:"VT3S MAX"`, product IDs `[17953,5153]` (`4621,1421`); same dongle/driver/MCU | C / passive input only, independently matched to this driver. |
| `24AE:14A1`, #54 | `model:"VT0 Air MAX"`, `mainControl:"VT0Air MAX"`, product IDs `[18081,5281]` (`46A1,14A1`); same dongle/driver/MCU | C / passive input only. The exact official name corrects the older batch4 note's shorthand "VT0". |
| `24AE:1601`, #36 user-reported VT9 PRO | No matching device manifest in this supplied bundle; official class, `mainControl`, `dongleModel` and filters unknown | Deferred: identity-to-protocol mapping and the entire battery exchange remain unproven. |

These four implemented identities each occur in exactly one product-ID declaration.
Their official filters all designate **`FF00:0002` as the default
"Configuration Interface (Secondary)"**. `FF00:000E` is "Only update Firmware";
`FF00:0001` is "Only update WCH Firmware". Neither update collection is a battery
fallback. Factory dispatch uses the manifest's `driver`, with
`VT_nrf54L` registered to `Ik` (`VTNrf54LMouseDevice`, extending `Os`/`Dl`).
`mainControl` and `dongleModel` identify firmware models rather than selecting
a different battery class. Each target is the second product ID and selects
wireless command routing byte `A5`; the paired wired IDs are outside this task.

The input channel is the same default channel, not a firmware-update channel:
`Ul.scan` matches `usagePage` and `usage`, `Ul.open` opens that exact path,
and `Ul.onInputReport` splits the first byte as the ID before delivering its
remaining bytes. `Dl` subscribes `this.channel.onInputReport(this.handleReport.bind(this))`
on the primary channel; `Ik.handleReport` consumes ID `7` there. The WebHID
equivalent (`Po`) forwards `event.reportId` and `event.data` from the selected
device. This source route supports `FF00:0002`; it is not a hardware capture
proving the contents of a receiver's actual descriptor.

#### Additional wireless IDs checked against the same driver

All 77 `driver:"VT_nrf54L"` manifests in this supplied bundle were inspected.
Exactly 69 list a wired/wireless PID pair: each has vendor `9390` (`24AE`),
one default `FF00:0002` filter, and no `input-report` capability selecting
the `cybercafe` wrapper. `Ik.detectConnectionType` explicitly treats the second
PID as wireless, so these 69 use the same retail `Ok` -> `dy` battery parser.
The four IDs above plus the following 65 are allow-listed at **C**; the table
records each exact identity rather than enabling a VID-wide or PID-range match.
The wired partner is recorded for evidence only and is **not** enabled.

| Wireless PID | Official model | Excluded wired PID | Manifest symbol / UTF-16 offset |
| --- | --- | --- | --- |
| `24AE:1410` | VT0 | `4610` | `NN` / `1950602` |
| `24AE:1413` | VT7 | `4613` | `BW` / `2038310` |
| `24AE:1414` | VT9 | `4614` | `pK` / `2066908` |
| `24AE:1415` | VT1 | `4615` | `YN` / `1957081` |
| `24AE:1416` | VT7 MAX | `4616` | `kW` / `2031112` |
| `24AE:1417` | VT3 MAX | `4617` | `BH` / `1990407` |
| `24AE:1418` | VT9 MAX | `4618` | `aK` / `2061407` |
| `24AE:1420` | VT0 MAX | `4620` | `RN` / `1948941` |
| `24AE:1422` | VT2 | `4622` | `gH` / `1975019` |
| `24AE:1423` | VT2 MAX | `4623` | `oH` / `1965492` |
| `24AE:1444` | VT1 MAX | `4644` | `GN` / `1953849` |
| `24AE:144A` | VT0 MAX MASTER | `464A` | `UN` / `1947358` |
| `24AE:144B` | VT3S MAX MASTER | `464B` | `GH` / `2001124` |
| `24AE:1451` | VT6 | `4651` | `yW` / `2023087` |
| `24AE:1452` | VT6 MAX | `4652` | `gW` / `2021310` |
| `24AE:1453` | VT9S V2 | `4653` | `xK` / `2075549` |
| `24AE:1459` | VT7S V2 | `4659` | `ZW` / `2048037` |
| `24AE:145B` | VT4 V2 | `465B` | `uW` / `2018027` |
| `24AE:145D` | VT2S V2 | `465D` | `kH` / `1983513` |
| `24AE:1460` | VT7 V2 | `4660` | `PW` / `2036393` |
| `24AE:1462` | VT3 V2 | `4662` | `UH` / `1994085` |
| `24AE:1464` | VT3S V2 | `4664` | `QH` / `2007938` |
| `24AE:1466` | VT9 V2 | `4666` | `dK` / `2064987` |
| `24AE:1468` | VT2 V2 | `4668` | `fH` / `1973304` |
| `24AE:146A` | VT1S V2 | `466A` | `QN` / `1960503` |
| `24AE:146C` | VT8 V2 | `466C` | `SW` / `2054684` |
| `24AE:146D` | VT3 MAX MASTER V2 | `466D` | `AH` / `1986803` |
| `24AE:146E` | VT3S MAX MASTER V2 | `466E` | `WH` / `1999525` |
| `24AE:1470` | VT7 MAX MASTER V2 | `4670` | `wW` / `2027518` |
| `24AE:1471` | VT7S MAX MASTER V2 | `4671` | `IW` / `2043081` |
| `24AE:1473` | VT9 MAX MASTER V2 | `4673` | `nK` / `2057897` |
| `24AE:1474` | VT9S MAX MASTER V2 | `4674` | `mK` / `2070496` |
| `24AE:1475` | VT2 MAX MASTER V2 | `4675` | `eH` / `1962148` |
| `24AE:1476` | VT2S MAX MASTER V2 | `4676` | `wH` / `1980247` |
| `24AE:1477` | VT4 MAX MASTER V2 | `4677` | `iW` / `2014679` |
| `24AE:1478` | VT8 MAX MASTER V2 | `4678` | `XW` / `2051410` |
| `24AE:14A2` | VT3S Air Max | `46A2` | `oW` / `2013119` |
| `24AE:14A4` | VT2K MAX | `46A4` | `hH` / `1978590` |
| `24AE:14A5` | VT3 PRO V2 | `46A5` | `$H` / `1992281` |
| `24AE:14A6` | VT3S PRO V2 | `46A6` | `qH` / `2006248` |
| `24AE:14A7` | VT7 PRO V2 | `46A7` | `MW` / `2033151` |
| `24AE:14A8` | VT7S PRO V2 | `46A8` | `KW` / `2046357` |
| `24AE:14A9` | VT9 PRO V2 | `46A9` | `cK` / `2063189` |
| `24AE:14AA` | VT9S PRO V2 | `46AA` | `_K` / `2073865` |
| `24AE:1B01` | VT9S MAX V2 | `4B01` | `vK` / `2072095` |
| `24AE:1B02` | VT7S MAX V2 | `4B02` | `HW` / `2044680` |
| `24AE:1B03` | VT4 MAX V2 | `4B03` | `lW` / `2016274` |
| `24AE:1B04` | VT2S MAX V2 | `4B04` | `bH` / `1981846` |
| `24AE:1B05` | VT7 MAX V2 | `4B05` | `bW` / `2029233` |
| `24AE:1B06` | VT3 MAX V2 | `4B06` | `PH` / `1988518` |
| `24AE:1B07` | VT3S MAX V2 | `4B07` | `zH` / `2002711` |
| `24AE:1B08` | VT9 MAX V2 | `4B08` | `rK` / `2059612` |
| `24AE:1B09` | VT2 MAX V2 | `4B09` | `sH` / `1963743` |
| `24AE:1B0A` | VT1S MAX V2 | `4B0A` | `qN` / `1958828` |
| `24AE:1B0B` | VT8 MAX V2 | `4B0B` | `JW` / `2053005` |
| `24AE:1B0C` | VT3 Air MAX V2 | `4B0C` | `NH` / `1997923` |
| `24AE:1B0D` | VT3S Air MAX V2 | `4B0D` | `sW` / `2011551` |
| `24AE:1B0E` | VT7 Air MAX V2 | `4B0E` | `OW` / `2041397` |
| `24AE:1B0F` | VT7S Air MAX V2 | `4B0F` | `jW` / `2049842` |
| `24AE:1B10` | VT9 Air MAX V2 | `4B10` | `CK` / `2068812` |
| `24AE:1B11` | VT9S Air MAX V2 | `4B11` | `LK` / `2077358` |
| `24AE:1B12` | VT2 Air MAX V2 | `4B12` | `yH` / `1977026` |
| `24AE:1B13` | VT2S Air MAX V2 | `4B13` | `MH` / `1985235` |
| `24AE:1B14` | VT4 Air MAX V2 | `4B14` | `fW` / `2019746` |
| `24AE:1B15` | VT8 Air MAX V2 | `4B15` | `tK` / `2056333` |

The other eight same-driver manifests have only a single PID and no declared
dongle: `ESM612ACE:464D`, `ESM612MAX:4681`, `ESM612PRO:4631`,
`ESM622MAX:4637`, `ESM622PRO:4632`, `ESM652PRO:4633`,
`ESM672MAX:4640`, `ESM672PRO:4635`. Their receiver identities and wireless
routing remain unproven, so none is enabled. Other driver families and
`24AE:1601` are not inferred from a nearby model name.

#### #120: Windows report-length proof, not missed notifications

The user's local 1.3.8 adaptation is retained in
`.ai/evidence/rapoo-vt3s/issue-120-plaudern.md` and `VT3S.patch`.
This is **用户实机验证，#120**, not a project-maintainer hardware test:
VT3S `24AE:1411`, `FF00:0002`, Input `07`, 19 bytes including the ID.
The reconstructed descriptor was:

```text
06 00 ff 09 02 a1 01 85 07 09 02 15 00 26 ff 00
75 08 95 12 81 00 09 02 15 00 26 ff 00 75 08 95
12 91 00 c0
```

Windows exposes its input as one non-aliased, non-range button cap:
Data,Array, report `07`, fixed usage `2`, `report_count=18`,
no input value caps, collection input maximum `19`. The previous
`byte_report_sizes()` accepted numeric byte arrays or selector ranges
`0..255`, returned `None` for this shape, and left `input_report_sizes`
unproven. `RapooProvider._pick()` therefore refused to open the device.
Adding the PID alone cannot fix this. The earlier attribution to missed
reports, including the provider comment's claimed 30–60 s cadence, was wrong
for this documented failure.

Reuse `fixed_usage_report_size()`, already used for VGN #190, via
`byte_report_sizes(..., report_type=0, allow_fixed_usage=True)` only for the
Rapoo allow-list on `FF00:0002`. It proves `{"7": 19}` for these caps by
checking the lone fixed-usage Data,Array item and `report_count == maximum - 1`.
Aliases, mixed fields, ranges, constant/variable items and count mismatches
still fail closed in this caps proof. The later raw-descriptor fallback below
handles otherwise unprovable caps without guessing report lengths.

#### #120 / #127: raw HID report-descriptor length proof

**Reported symptoms, not new hardware verification.** In 1.3.9-beta.5, #120's
VT3 `24AE:1412` exposed `0001:0002 0001:0006 0001:0006 0001:0080 000C:0001
FF00:0001 FF00:0002 FF00:000E`, yet reported `report 07 unproven; sizes=null;
not opened` even with the fixed-usage caps opt-in. Plaudern's earlier VT3S
`24AE:1411` evidence above demonstrates hidapi `get_report_descriptor()` on
that user's installation, not availability in every hidapi build. #127's
GM01 Pro `35D8:0133` exposed `000B:0005 000C:0001 000C:0001 FF02:0002` but
showed `moondrop | unavailable |` without a reason. That original feedback did
not establish GM01's report lengths; the later user-supplied collection and
50% reply evidence is recorded in the GM01 Pro section below.

`battery_hid.parse_report_descriptor()` is a pure, bounded HID 1.11 short-item
parser. It maintains Global Usage Page, Report ID/Size/Count and the full
Push/Pop state, resolves Local Usage (including an explicit 32-bit page),
resets local state after each Main item, tracks nested Collection/End
Collection, and totals Input/Output/Feature bits per top-level `(page, usage)`
and report ID. Constant padding contributes to the total. Only complete
byte-aligned totals are accepted; returned lengths include the Windows ID
slot (also implicit ID 0), and report-ID keys are strings. The supplied
VT3S descriptor proves input **and output** `{"7": 19}`; Rapoo uses only input.

The parser rejects long/reserved/unknown Main items, unsupported Local items
(including delimiters), truncated or malformed items, missing Size/Count,
zero/oversized reports, unbalanced stacks/collections, ambiguous or duplicate
top-level usages, reports shared across top-level collections, mixed
numbered/unnumbered reports and non-byte-aligned totals. Usage ranges may
describe fields but cannot identify a collection. Descriptors and report
lengths are bounded at 4096 bytes; these are conservative implementation
limits, not new hardware facts. An unsupported descriptor returns `None`
with a fixed short diagnostic reason, never raw bytes or a device path.

`topology` tries caps first, retaining the existing fixed-usage Rapoo proof.
Only a `None` result triggers raw-descriptor retrieval, and only inside the
existing Rapoo PID + `FF00:0002` gate, the exact MOONDROP
`35D8:0133 / FF02:0002 or 000C:0001` gate, MCHOSE V3 `3837:1018/1014/1016 / FF01:0001`, or
S9 PRO `372E:1026 / FF00:0001 or FF06:0001`. A successful caps proof with an unsuitable ID
does not trigger this fallback. If the current hidapi device has no callable
`get_report_descriptor`, it skips opening. Otherwise one temporary handle
opens that same selected path, retrieves metadata and closes, including on
failure. No input reads, output writes or feature requests occur in this step.
The selected top-level collection must be unambiguous, its input, output and
feature maxima must **all** equal HidP's collection maxima, and any already
proven direction must agree with the parsed report map. Only missing proofs
are filled; failed proofs stay uncached and can be retried by normal discovery.
Other providers do not opt in: their existing evidence and proof gates remain
unchanged. V3 now requires per-ID input/output `4D:64` proof, not just collection
capacity; S9 PRO retains exactly one proven Feature `03:64` collection across
its two vendor usages. Existing parent/ID/length guards and battery request
bytes are unchanged; Rapoo remains receive-only. These additional opt-ins and
reason exports were checked with synthetic data only, without hardware/network
access. The optional EWEADN S9, ATK headset, Dareu and FA6x readers are unchanged.

Rapoo reasons now identify their proof source, for example `opened; no input
reports; no new measurement; proof=caps` or `proof=descriptor`. A failed proof
can report `report 07 unproven; sizes=null; proof=caps+descriptor failed;
descriptor=long item; not opened`. MOONDROP exports its existing refusal/I/O
diagnostics through the reader child and feedback health, including e.g.
`input report 4B length unproven; proof=caps+descriptor failed;
descriptor=get_report_descriptor unavailable; not opened; nothing sent`.
These are no-measurement explanations, not engine errors or retry backoff.

Verification uses the supplied VT3S bytes, synthetic descriptors, fake Windows
caps and metadata-only fake handles. GM01 descriptor examples in tests are
illustrative, not captures. Actual VT3/GM01 descriptors, installed hidapi
support, device access/sharing, real battery readings and firmware differences
remain unverified; no hardware/network access or vendor code execution was
performed for this change.

The user received 18 valid notifications in about 55 s, averaging **3.04 s**
between reports, all 68% / state `1`; the patched application later showed
67–68% with zero read errors. Example full report:

```text
07 10 01 40 06 40 06 01 44 00 03 81 00 11 46 01 00 05 b1
```

Full-report `[7]=01` and `[8]=44` use the existing status/percentage parser
without a battery request. The cadence is one user's VT3S observation, not a
promise for the other 68 models or firmware versions. No official-driver
percentage calibration, complete charging transition, long sleep/wake or
cross-firmware validation was supplied; all added identities remain **C**.

#### Confirmed Nordic facts and passive-reader boundaries

| Item | Observation in the supplied artifact / unresolved boundary |
| --- | --- |
| Battery delivery | `Ik.handleReport` handles **Input report ID `07`**, passes the body (excluding report ID) to `Ok`/`dy`, and publishes battery changes. All 69 enabled manifests use the default retail parser, not the cybercafe wrapper. |
| Fields | Body `[0]` low nibble is connection protocol, high nibble sensor; `[6]` is `batStatus`, `[7]` is `batPercent`. Thus hidapi's numbered input would place the battery fields at full-report `[7]` and `[8]`. These are status notifications, not proven replies to a battery query. |
| Charging UI | `le` passes the stored `batStatus` to `batteryStatus`; `Hr` accepts `1/2/3` as battery states, and `Ii` shows charging for `2/3` (also for wired transport, excluded here). Thus `1` maps to not charging and `2/3` to charging, following the official wireless UI. The inspected parser/UI does not distinguish full from charging for `2` versus `3`. `Jm` treats `0` as unavailable; other values have no established mapping. The reader keeps an in-range reported percentage but sets `charging_known=False` for `0`/unknown values; it never invents a full-state flag. |
| Length / integrity | `dy` uses defaults for missing bytes and conditionally parses fields through body `[17]`. This proves field offsets, **not** a universal fixed payload length. #120 supplies a 19-byte full-report VT3S descriptor; every actual collection still needs its own per-report length proof. No checksum validation is present in this parser; that does not prove the firmware has no integrity fields. |
| Request | No standalone battery query or battery EEPROM address is established for this class. `Ik` installs config/DPI/keys/performance/firmware/pairing features, but no battery feature. Its connection callback reads configuration and DPI; those operations are not documented as battery requests. No request bytes, response correlation, request length or response deadline can therefore be specified. |
| Host session | WebHID/NodeHID channel open/close only open/close host handles and register/remove input listeners. The base connection session calls the class callback, which reads configuration/DPI. This passive implementation does not reproduce those operations or report backfill. No battery-specific enter/exit command was found. This does not establish whether/when an otherwise idle receiver will emit a status report without setup. |
| Excluded command families | The AP/Telink3228C `getBatteryLevel:173` / `readBatteryStatus()` and the CH315 `batteryPercent:t[9]` parser belong to other classes. Telink8273's `BB` status path also has no dispatch link to these targets. They cannot supply the missing Nordic exchange. |

In particular, Nordic `en.init_default_flash` is **`AD`**, and
`zx.initAllConfigs` sends Output ID `06` with body `A5 AD 52 3D` for a wireless
factory reset. It is **not** the AP class's `AD` battery query. The Nordic
general command transport uses Output `06` and Feature `08` (busy `02`, OK `01`),
which are separate from passive Input `07`. No reset, configuration write,
pairing, firmware operation, guessed unlock frame, report-length trial or
cross-protocol fallback is implemented or sent.

For `1601`, bounded searches found no standalone decimal `5633`, hexadecimal
`0x1601`, product-ID declaration containing that value, or exact
`model:"VT9 PRO"`. The nearby `VT9 PRO V2` uses `46A9/14A9`, not `1601`.
The older OpenMouse `1205/4405` protocol evidence in
`research/batch4-protocols.md` still does not establish this target's class.

#### Reproducible source locations

All offsets are zero-based **UTF-16 character offsets**, not UTF-8 byte offsets.
The following strings are unique within this exact supplied bundle:

| Offset | Searchable anchor | Fact |
| --- | --- | --- |
| `1996012` | `RH={channel:["china_game","global"],model:"VT3"` | `1412` manifest and filters |
| `2009753` | `eW={channel:["china_game","global"],model:"VT3S"` | `1411` manifest and filters |
| `2004523` | `model:"VT3S MAX",mainControl:"VT3S MAX"` | `1421` manifest and filters |
| `1952330` | `model:"VT0 Air MAX",mainControl:"VT0Air MAX"` | `14A1` manifest and filters |
| `120182` | `static create(t,e){const s=this.registry.get(t.driver)` | Factory dispatch key |
| `815800` | `is.register("VT_nrf54L",Ik)` | Official Nordic class registration |
| `229394` | `class Ik extends Os` | Wireless PID selection, installed features, connection callback |
| `231310` | `async handleReport(e,s){if(e===7){const o=Ok` | Nordic input-report selection |
| `228733` | `batStatus:n[6]??0,batPercent:n[7]??0` | Default retail battery body offsets |
| `141295` | `const Dl=class Dl` | Base host connection lifecycle |
| `123291` | `class Po{` | WebHID host handles and input listeners |
| `126440` | `class Ul{` | NodeHID host handles and numbered input splitting |
| `1788098` | `const Hr=(n,t)=>` | UI valid battery states and adjacent `Ii` charging mapping / `Jm` validation |
| `1795166` | `function J(K){const te=K.features.battery,me=g.get(K.id);if(!te||!me||!S(K))return` | UI battery query requires a battery feature, absent from `Ik` |
| `150137` | `yn={outputReportId:6` | Nordic general command IDs and adjacent command table |
| `162287` | `async initAllConfigs(){const t=en.init_default_flash` | `AD` is factory reset in this class |
| `620900` | `getBatteryLevel:173` | Different AP command family, not target evidence |

REA static inventory Evidence
`ev_94a2e7e23216b9728fd6bd2dcea9f3cdffb8eda7420faeb33ebd74d2ba8ee99c`
parsed the single supplied JS file without execution or parse errors. Its
semantic graph reached its node ceiling and is partial; the identity and
protocol facts above were checked directly in the source. The current static
recheck produced application Evidence
`ev_5b8d9d5481d3711d31b7da30f58085831b5dd6a402e162c3ab73f7e1f96282af`
(summary view `ev_5476d9430c618f9a20dc4de11219c21d8b7546d6073902686e64c7dcc8fe0079`):
one JS file, zero parse failures, semantic graph partial at its node ceiling.
The 77 manifest declarations and input-report capabilities were inspected
directly as inert source. Static analysis does not establish firmware behavior
or battery accuracy.

`providers/rapoo.py` **only receives and never sends**: open, bounded input
reads, close. There is no `write`, `send_feature_report` or `get_feature_report`
(Windows GET_FEATURE also sends a request). Nordic `AD`, Output `06`, Feature
`08`, connection/configuration/DPI reads and guessed setup are never used.
The receiver must have one uniquely selected `FF00:0002` collection under a
proven USB parent. `topology` enables input-only `battery_hid.byte_report_sizes`
proof for exactly the 69 listed wireless IDs and this collection: numeric byte
arrays, a lone byte-selector range, or the opt-in lone fixed-usage Data,Array.
Collection maxima alone do not suffice;
without a proven `"7"` input length, the provider does not open the device.
The descriptor supplies the length (9..4096 full-report bytes); no fixed
payload length is inferred from the optional parser fields. Only exact-length
ID `07` input with percentage `0..100` is accepted; other reports are ignored.

The first poll after opening listens for at most **1500 ms**, bounded to 32
reads. Handles stay open between polls, which drain up to 256 queued reports
with 1 ms read timeouts and keep the newest valid battery report. This handle
lifetime and drain behavior is unchanged by the descriptor-proof fix.
**Notification frequency beyond the #120 VT3S sample is unverified**; a fresh
launch may initially have no battery reading. Silence is normal
`no_measurement`, including after a previous reading, and the UI can show
“休眠中，动一下即可刷新”. It never fabricates 0% or renews a historical timestamp.
The provider instance retains each receiver's last reading/receive time as
`cached`, with unknown current connection/charging, until that receiver leaves
the USB inventory. No configuration, output or feature descriptor is required
for this passive path. No device-pack extension is added.

Synthetic fake-device tests raise on every attempted write or feature request,
cover parsing, other report IDs, silence/history, deadlines, collection and
descriptor rejection, exact PID scope and descriptor-only discovery. No
hardware was accessed by this implementation task. The user supplied one VT3S
descriptor and passive-reading result; actual descriptors for other models,
notification frequency/freshness across firmware, standalone operation,
sleep/wake, charging transitions and coexistence with the official driver
remain unverified by this project. For `1601`, an exact official
device/class/filter mapping is still needed before any implementation.

### MCHOSE BY keyboard receiver 3554:FA09

**C / 待本项目实机验证; `kind="keyboard"`.** Independently implemented in

- **#4537 补充（`3554:FA09` `"VXE V87 2.4G dongle"`，C 级待实机验证）**：实机描述符确认 `MI_01 Col01 FF02:0002`（`i:13=20`, `o:13=20`）+ `MI_01 Col06 FF04:0002`（`f:06=8/8`），仅被 `RECEIVER_NAMES` 拦截；已在 `mchose_by_keyboard.py` 新增仅限 `(0x3554, 0xFA09)` 的 `FA09_RECEIVER_NAMES` 纳入 `"VXE V87 2.4G dongle"`，未知型号回退显示 `"VXE V87"`（仅电量、充电未知），不放宽非 FA09 PID 门控。
`providers/mchose_by_keyboard.py` on 2026-11-05. Source: the official
[M HUB bundle](https://www.mchose.com.cn/assets/main-DCRwBIvm.js), supplied at
`.ai/evidence/mhub/main-DCRwBIvm.js` (9,375,649 bytes, SHA-256
`405102805e2adeb93073ee2186f6d0193ca1317a6b4657d636e4e611bd25a446`).
No vendor implementation was copied. These are static protocol observations,
not USB captures. REA parsed the artifact without execution (Evidence
`ev_102e0e24a8d56d64ad7616da8f8bb184a2382e35239beca57b44a291e060d9f1`,
summary `ev_f7c0b82157dc85a9e57eb71b3257073db80c7f232c88826de8b8fcf555d7410a`);
its semantic graph hit its node ceiling, so the findings below were checked
directly against the named source anchors rather than assuming full graph coverage.

#### Routing and model gate

The filter `{vendorId:13652,productId:64009,usagePage:65284}` (`1991272`) and
`getDeviceMap` predicate (`916939`; `916224` for `41E4:2001`) require a WebHID
device **containing FF04**. This is not a binding of BY output to that collection:
`registerHidDevice` / `instantiateDevice` (`356708`) create `DeviceManager` /
`HidDeviceHandler`; wireless names select `defaultWirelessRID=19` (`0x13`).
`readCommand` (`354502`) calls `device.sendReport(0x13, data)` on the WebHID
device, without a usage-page argument. Other names use wired Feature ID 6 or 9.

Windows hidapi exposes individual collection handles. The local translation
retains one `FF04:0002` marker and the generic-name gate, then selects the
**unique descriptor-proven** 20-byte input/output report `13` on FF04 or FF02
of the same physical receiver. Two eligible transports are ambiguous and cause
no query; no arbitrary enumeration-order preference is used. A sibling needs
resolved physical identity, and an FF02-only receiver remains outside the
official FF04 discovery gate. This is descriptor-based transport selection,
not a claim that the JavaScript explicitly names FF02 for BY.

#312 reports G75 Pro identification on FF02 while FF04 is Feature-only. Under
the above runtime descriptor proof, FF02 handles both `05` and `4A`. Its
notification prefix is decoded below; #312 does not supply a complete raw
descriptor or all 20 reply bytes, so this task does not claim hardware acceptance.

Issue [#476](https://github.com/wushuai0802/myfinder-device-battery/issues/476)
also reports FF04 as Feature-only and FF02 as 20-byte input/output, but maximum
lengths alone do not prove report IDs or byte-array fields. For exactly
`3554:FA09 / FF02:0002`, missing caps field proof may use the existing strict
raw-report-descriptor fallback. It opens only to fetch the descriptor and closes
without input reads, output writes or Feature commands. The descriptor must
match the collection and all caps maxima and agree with any already proven caps
direction; the reader still requires a unique byte-array report `13`, 20 bytes
in each direction. Malformed, wrong-collection, mismatched or incomplete proof
is rejected and not cached as complete. This does not enable another USB ID or
remove the FF04 marker, exact-name or physical-sibling gates.

M HUB does **not** read battery on every FA09 receiver. For the exact generic
names `2.4G Wireless Receiver` and `MCHOSE 2.4G Wireless`, its identification
path (`Va`, `getPassWord`, `keyboardPwds`, `Ba` in `getDeviceMap`) reads a
six-byte model code and searches `keyboardPwds` for an exact match. Only a match
creates `realName = productName + "-" + model`; the unmatched generic entry is
removed. The home battery path (`Nd`, `isValidPrefix`, `getBattery`) then selects
that recognized receiver. `getDevName` also recognizes named K99_V2/G98/X75/
X75_V2/GX87/GX87_V2/K87/G75_Pro variants, but that alone does not prove they use
the wireless rather than wired transport.

This implementation supports **only those two exact generic wireless names**.
The BY branch identifies each receiver once per observed plug-in. A complete unknown
identity is cached: FA09 continues with a neutral battery read as described
below; `41E4:2001` still sends nothing further until removal. Silent
identification is retried on the next poll, then backs off from 60 seconds to
at most 30 minutes; silence never enables the generic battery path.
It never trusts an injected/cached `realName`,
a substring such as `X75`, the manufacturer string, or the USB ID alone. The
following source-table codes are protocol facts, not passwords or credentials:

| Six bytes (hex) | Official model key | Six bytes (hex) | Official model key |
| --- | --- | --- | --- |
| `03 00 00 00 02 1C` | G87 | `03 00 00 00 00 77` | K99 |
| `03 00 00 00 01 DF` | K99_V2 | `03 00 00 00 01 32` | G98 |
| `03 00 00 00 00 D6` | X75 | `0A 00 00 00 00 03` | G98_Pro |
| `03 00 00 00 01 C6` | X75_V2 | `03 00 00 00 01 15` | G75_Pro |
| `0A 00 00 00 00 18` | G98_V2 | `0A 00 00 00 00 2B` | UT98 |
| `0A 00 00 00 00 01` | Z75 | `0A 00 00 00 00 09` | Z75S |
| `03 00 00 00 01 C7` | KX75 | `03 00 00 00 01 74` | GX87 |
| `03 00 00 00 01 ED` | GX87_V2 | `03 00 00 00 01 35` | K87 |
| `03 00 00 00 03 35` | G75_V2 | `0A 00 00 00 00 34` | G87_V2 |

The generic-receiver branch uses the whole table, without an additional
model/PID cross-product filter. These are eligible identification results, **not
18 hardware-verified FA09 models**. Named AULA/狼蛛, NEWMEN/新盟, XUNSHE/迅蛇,
SCC100, bare MCHOSE G75, unknown names and all suffixed product strings receive
no commands here. A generic name shared by another brand receives the same
read-only identity query M HUB issues when the BY descriptor is proven. For FA09 only, an unknown code enables
the generic `4A` battery read below. Sharing FA09 is not a hardware compatibility claim for
#22/#25/#53/#99/#108/#110/#115/#128/#129/#133 or another brand. If another brand
reuses a recognized code, these published fields cannot distinguish it; this
is an unverified firmware-identity boundary, not proof of its compatibility.

#### Shared FA09: one owner, identification before the generic battery read

`3554:FA09` belongs exclusively to `mchose_by_keyboard`, including its offline
device index and worker routing. `vgn_beiying` excludes the pair entirely, so
the receiver's FF02 collection cannot start a second provider or create a VXE
card. The generic-name and model gates remain; one FF04 marker and one proven
FF04/FF02 BY transport are required as above. BY takes priority over the
feature-only AULA fallback documented below. An FF02-only or otherwise
ineligible FA09 is not queried by either reader.

The first BY query is always the fixed read-only `05` identification frame.
A complete accepted `05` reply matching `keyboardPwds` retains the existing
`MCHOSE <model>` name and M HUB battery/charging interpretation. A complete
accepted identity reply that cannot match that table, including an unknown
six-byte code, instead sends the same fixed `4A` battery frame and uses
**`2.4G 无线键盘（3554:FA09）`**. It never infers VXE, AULA, NEWMEN, XUNSHE or
another brand from the shared VID/PID. Both identity outcomes are cached until
observed removal; subsequent polls send only `4A`. Silent identification keeps
the existing retry/back-off state and sends no `4A`; malformed frames, request
echoes and unrelated commands do not count as an identity response.

Basis for this deliberate extension beyond M HUB's model gate: the recorded
[VGN HUB beiying evidence](#vgn-beiying-keyboard-receivers) uses bundle
`index-ZngoA_qG.js` / SHA-256
`53adfab22f478249bdb9117bb26cedf8a7d3c6c561f2f2eb735e7d86e943be63`.
The `3554:FA09` receiver row is in the table starting at UTF-16 offset
`1715479`; `isBeiyingDongle` (`2873695`) explicitly includes it. The branch at
`2878686` selects `ds` for V87pro and calls `getDeviceInfo` ->
`getBatteryInternal` without a product-name or model query/gate. `ds`
(`2168848`) sends report `13`, command `4A`, using the same 20-byte BY frame.
That is evidence for a receiver-level percentage read, not evidence that
every FA09 keyboard is a VXE V87 Pro. We retain M HUB's FF04 discovery gate
and apply this ungated battery-read policy only after an unknown identity
response on the single selected BY transport.

For an unknown model, the generic parser follows VGN HUB's percentage-only
interpretation: full-frame byte 5, 1..100 accepted here, zero suppressed as
for the existing FA09 reader. It does not apply MCHOSE's flag-nibble meanings
to another brand, and exposes charging as unknown. Both HUB input handlers
discard the reply trailer; this FA09 path retains the existing no-checksum
validation policy, rather than extending #190's 258A:024F checksum evidence
to unknown FA09 firmware. Complete single-packet framing and echo rejection
remain required. A zero or invalid battery reply creates no new reading and
does not refresh a previous reading.

`05` is identification only, never authentication, pairing, unlock or a
settings write. This BY branch sends **only `05` and `4A`**, with no other
commands or feature operations. The recorded M HUB/VGN HUB read paths contain
no evidence of `4A` state-changing side effects on non-MCHOSE/non-VGN devices;
that is a bounded static finding, not a hardware safety result. Synthetic
tests cover both provider orders, both FA09 collections, one open/one card,
known/unknown names, silent back-off, zero suppression and stale history.
Other-brand firmware, actual descriptor mapping, cold starts, delayed
or cached replies, charging and coexistence with either HUB remain unverified.

#### Complete exchanges and session requirements

`configManagerMap`, `HidDeviceHandler.readCommand`, `crcHandler16` and
`genCommandHandler` establish these complete **20-byte hidapi frames**, including
the report-ID slot (WebHID supplies ID `0x13` separately and sends 19 data bytes):

```text
identify: 13 05 01 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 19
battery:  13 4A 01 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 5E
```

The last byte is the sum of the preceding bytes for these fixed requests.
There is no nonce, incrementing transaction ID, challenge response, unlock,
pairing, wake, reset, or session-opening write in this read path. The sequence
state is host-local packet reassembly (`expectedSequence=0`). Identification
returns data; it is not an authentication handshake. Its `processQueue` branch
also invalidates the browser's `sessions` WeakMap used for lighting snapshots;
`invalidateByLocalLight` only deletes that host entry and sends no device command.
The constructor/register/read path contains no configuration/firmware writes.
This is the source-level evidence for treating `05` as read-only; actual
firmware behavior and cold-start independence remain hardware-unverified.

`DeviceManager.handleInputReport` passes WebHID input **data without the ID**
to `handleCommandResponse`, which checks command, packet total and packet index,
then appends data `[4:-1]`. `getPassWordParserWireless` takes its first six bytes;
`getBatteryParser(false)` takes percentage and two four-bit flags. In a numbered
20-byte HID reply used here:

| Offset including ID | Meaning and implemented acceptance |
| --- | --- |
| 0 | Input report ID `13`, required by this descriptor-gated implementation |
| 1 | Echoed command `05` for identification, `4A` for battery |
| 2 / 3 | Total packets = 1 / current packet = 0; multipart packets refused |
| 4 | Packet metadata; ignored by upstream, no invented length validation |
| 5..10 | Six-byte identity in the `05` reply |
| 5 | Battery percentage 0..100 in the `4A` reply; 101..255 refused |
| 6 | LOW nibble `fullStatus`, HIGH nibble `chargeStatus` |
| 19 | Trailer discarded by upstream; response checksum not established |

For identified MCHOSE models, the nibble order follows the bundled `Parser.generateBit` little-endian branch,
not the textual field order. `resolveBatteryIcon` and the home battery status
use `chargeStatus === 1 && battery < 100`. Accept only 0/1 for each flag; other
nibble values have no established semantics and produce no reading. Like M HUB,
do not replace percentage with 100 based on `fullStatus`. Reject literal request
echoes, wrong commands/IDs, malformed lengths and out-of-order packets.

The source input handler itself does **not** inspect `event.reportId` or enforce
input length. Consequently this BY branch deliberately accepts only the descriptor
variant with **one input and one output report, ID 13, 20 bytes each**, each
proven as a raw byte array by `battery_caps` (including the single byte-selector
array case). This is a conservative local acceptance boundary, not a claim that
the script proves all FA09 input IDs/lengths. Unknown/multiple IDs, split/aliased
fields, unproven lengths, wrong collection or duplicate eligible collections
cause zero query opens/sends. Topology uses preparsed descriptor data, with the
exact allow-listed raw descriptor fallback above when caps proof is missing;
no feature request or output query is used to discover capabilities.

Each exchange sends once and reads at most 32 packets/2200 ms (M HUB's
`retryTime:2` budget). A silent/asleep receiver or invalid battery reply creates
no new reading and no engine error; unknown FA09 identities use the generic
path above, while unknown `41E4:2001` identities remain blocked. There is no invented sleep byte or
offline 0%. The protocol has no nonce; cached receiver replies, delayed packets,
sleep freshness, charge transitions and concurrent M HUB ownership are untested.
Reply fixtures are **synthetic**, including their trailer values, except the
two complete #476 literals retained verbatim below.

##### #476 raw frames do not establish G75 Pro identification

The supplied issue evidence records these complete frames, without inserting
bytes or substituting a canonical model fixture:

```text
05 reply: 13 05 01 00 03 00 00 00 01 15 00 00 00 00 00 00 00 00 00 00
4A reply: 13 4A 01 00 02 64 01 00 00 00 00 00 00 00 00 00 00 00 00 00
```

Under the established `reply[5:19]` payload rule, the six identity bytes are
`000000011500`, not the issue's claimed `030000000115` (G75 Pro). Offset 4 is
metadata, not evidence of a missing length byte. The discrepancy needs a checked
capture; no decoder change, alternate-offset search or real-device automatic
G75 Pro identification is justified. The raw identity is unknown, so the
existing FA09 generic `4A` path reads the raw battery frame as **100%, neutral
`2.4G 无线键盘（3554:FA09）` name, charging unknown**, with no Feature I/O.
This is offline interpretation of user-supplied bytes, not project hardware
acceptance. Independently, the canonical synthetic
`identity("030000000115") + notification()` remains a strict G75 Pro / 95%
regression; its envelope and notification padding are not the #476 raw capture.

#### Asynchronous `0A` battery notifications (#312)

`batteryParser(false)` (`335541`, near the brief's `335450`) reads the WebHID data without report ID:
command, three skipped bytes, type, batteryLevel, low-nibble fullStatus,
high-nibble chargeStatus. `DeviceManager.handleInputReport` (`349501`)
notifies subscribers without transaction matching or checksum validation.
The home subscriber (`2487086`) and `useBattery` (`4629002`) accept
only command `0A` and type `05`. Thus `0A` is an **asynchronous notification**,
not a `4A` transaction reply: `handleCommandResponse` (`354748`) still
matches the requested command. This implementation accepts it in the bounded
read window after sending `4A`, only after recognized MCHOSE identification;
unknown FA09 models retain the generic `4A` parser and unknown charging.

| Offset including report ID | Notification interpretation |
| --- | --- |
| 0 | `13`; exactly 20 bytes required by this implementation's descriptor gate |
| 1 | `0A` command |
| 2..4 | Skipped by M HUB; no packet sequence/length validation invented |
| 5 | Type `05`; sleep notification type `02` is not battery |
| 6 | Battery percentage; accept 1..100, suppress 0 as in the existing BY path |
| 7 | Low nibble fullStatus, high nibble chargeStatus; accept each only 0/1 |
| 8..19 | Not consumed by batteryParser; no inferred checksum or zero-padding check |

The user-reported prefix `13 0A 01 00 04 05 5F 01` means **95%, not charging**.
FullStatus=1 does not override wireless percentage. ChargeStatus=1 indicates
charging only below 100, as for `4A`. Values above 100, unknown flags, other
types/IDs/commands and truncated packets produce no reading. The eight-byte
#312 prefix alone is not accepted as a complete HID report; tests pad it with
synthetic bytes. M HUB itself has no exact-length/range/flag gate here; these
remain conservative local bounds. No nonce proves notification freshness or
that a notification seen after `4A` was caused by that request.

#### Commands excluded from this reader

The complete `configManagerMap` used by this class has these state-changing
entries. The wireless opcode is at byte 1 of the report; wired opcodes belong
to feature payloads and must not be confused with wireless opcodes.

| Entry | Wireless opcode | Wired opcode | Effect |
| --- | --- | --- | --- |
| setKeySetting | `01` | `03` | Key mapping/configuration |
| setDiyLight | `02` | `06` | Per-key RGB tables |
| setMacro | `03` | `05` | Macro storage |
| setPerformance | `04` | `04` | Performance/configuration |
| setReset | `06` | `04` | Factory reset (confirmed by reset UI call site) |
| setLightColor | `09` | `10` | Lighting configuration |

No pairing or firmware command is present in that class's command map. This is
a bounded finding about the BY class, not a claim that the whole M HUB bundle
has no updater or pairing logic. Those other paths, wired feature operations,
streaming RGB commands, and every read except identity `05` and battery `4A`
are absent from this BY branch. Its fake handles provide no feature API and tests
assert the entire allowed send trace, including failure and unknown-model paths.

`258A:010C / FF00` is selected by the same upstream predicate; `05AC:024F`
appears with FF00/FF04 in the filter table and K99/K87 naming logic. The evidence
does not supply their exact target usage/report descriptor variants or prove
which named devices take feature vs output transport. They are **recorded only,
not enabled**. FA07 and other keyboard/mouse identities are also excluded.

#### Shared FA09 Feature06 battery path disabled (#99 / #485 / #477)

**C / Feature06 电量路径已停用；独立证明的 BY 范围不变，待本项目实机验证。**
Earlier evidence in
`.ai/evidence/issue-224.md` reports F87 on Windows 11, six stable 100%
reads matching Aula Hub, with the same generic product string for F75/F87.
It attributes the query to Aula Hub 2.2.3 `getKeyboardPower()`; that Hub bundle
was not supplied or independently inspected here. Those constant samples did
not prove the field tracks battery depletion.

Issue #108 also reports a non-AULA SCC100 keyboard reading 100% through this
Feature06 path on 1.3.9-beta.3. These are historical user reports of displayed
values, not current compatibility or charging proof. Newer feedback disproves
using byte 3 as a battery measurement:

- [#99](https://github.com/wushuai0802/myfinder-device-battery/issues/99):
  NEWMEN X75 Fn+Alt lights fell from 1–9 to 1–8 while the card stayed 100%.
- [#485](https://github.com/wushuai0802/myfinder-device-battery/issues/485):
  KZZI K75's keyboard screen showed 48% while the program showed 100% (待确认).
- [#477](https://github.com/wushuai0802/myfinder-device-battery/issues/477):
  AULA F99 on 2.4G was reported to remain at 100%.

The following frames are retained **only as historical evidence; neither
SET_FEATURE nor GET_FEATURE is sent by this reader now**:

```text
old SET_FEATURE: 06 87 00 00 01 00 02 00
old GET_FEATURE: report ID 06, length 8
#224 reply: 06 87 02 64 64 64 AB 82
```

#312 adds the counterexample `06 87 02 00 F7 00 FC 51` from G75 Pro: byte 3
stays zero after wake/replug while FF02 BY is reported to identify
`030000000115` and supply the `0A` 95% notification. No alternative Feature
offset or charging/checksum/connection-bit meaning is inferred.

The unified owner remains `mchose_by_keyboard`. Even fully proven
`3554:FA09 / FF04:0002` Feature06/8-only collections with proven empty
input/output maps are rejected **before query-handle open**, with zero reads,
writes or Feature calls. Unknown and malformed capability proofs remain
rejected. Independently proven BY on FF04 or its same-physical FF02 sibling
remains eligible under all existing gates. A failed, silent or zero-valued BY
exchange never falls back to Feature06. No Feature query/parser/back-off path
remains; no new Feature reading or card is manufactured.

Existing historical records retain their key, percentage, confirmation time
and unconfirmed/stale state through the unchanged history layer. Tests seed
these old records explicitly instead of obtaining them through the disabled
path. A later valid BY read may refresh the same physical card with its proven
model name and charging evidence; both provider orders still yield one card.

For #231 feedback, fixed rejection text such as `report sizes unproven`,
`receiver name unrecognized` or `collection missing or ambiguous` is carried
internally as `diagnosticSummary`. After collecting actual engine errors, the
snapshot projects that text onto the outgoing health row's existing `errorCode`
field, which the unchanged feedback UI already displays. The internal health
record is not mutated; health state/reason, engine errors, retry decisions and
history behavior remain unchanged. Actual errors retain priority over the
summary. No raw device path, serial,
product name or backend exception is exported as the summary.

##### Official F-NB98 1.0.0.2 static cross-check (not protocol corroboration)

The supplied `.ai/evidence/aula/unpacked/app/DeviceDriver.exe` is native x86 PE,
1,805,824 bytes, SHA-256
`e31575f5d1b5fed7f277226dac379202d72da4ddea02b41e4810a47d0e30f6b3`.
Offline disassembly with existing Capstone 5.0.6 and configuration inspection
found a different battery path; no evidence executable or DLL was executed.
Addresses below are virtual addresses; the cited `.text` file offsets are
`VA - 0x400c00`.

| Evidence | Static observation |
| --- | --- |
| `app/config.xml:4-8` | F-NB98 uses `05AC:024F "KB98 Dongle"`, `MI_03`, mode 2. The same pair also has wired `"XS75T"`, `MI_00`. No usage page/usage or report descriptor is declared. |
| Battery routine `0x435eb0`; request at `0x435f42` (file `0x35342`) | Mode 2, approximately 15-second query interval, request begins `00 20 01`; calls `0x4501c0`. This is not the requested `06 87` frame. |
| `0x435f64` (file `0x35364`), `0x435f81` | After reply byte 0 equals `20`, reads byte 3, skips zero, caps at 100 and calls `MUI::BatteryCtrl::SetBatteryInfo`. A shared byte offset alone does not establish the same protocol. |
| `0x4501c0` -> `0x451df0` / `0x451ed0` | Appends an additive checksum at offset `0x20` (32 decimal), passes length `0x21` (33 decimal) to a `WriteFile` wrapper (which may pad to its stored HID target length), then uses `ReadFile`. These are hexadecimal constants, not 20/21 decimal bytes. |
| Feature sender `0x452010`, length at `0x452023` (file `0x51423`) | Calls dynamically resolved `HidD_SetFeature` with length `0x41` (65 decimal bytes), not eight. `HidD_GetFeature` / `HidD_SetFeature` names occur at file offsets `0x16f1f4` / `0x16f204`. |

Follow-up static decompilation of the same binary confirms a zero-initialized
65-byte caller buffer beginning `00 20 01`, the 33-byte pre-padding send above,
and removal of a leading zero report-ID slot by the receive wrapper before
testing reply `0x20` and percentage byte 3. The dynamic final write length and
binding among the user's two FF60 collections still lack per-ID caps and a
normal official-refresh capture. No device query is enabled from this finding.

The exact eight-byte AULA request literal was not found in this binary. That
bounded search does not prove no other routine can construct it. The identified
official battery path and configuration **do not prove Feature 06/87 or the
required collection for 05AC:024F**, so that pair remains disabled. The old
FA09 Feature06 evidence does not establish battery validity; that path is now
disabled. Independently proven BY retains level C.

State-changing operations are present in the official package and excluded:

- Configuration/lighting write paths at `0x4346d3`, `0x4346f2`, `0x43474e`,
  `0x434778` construct prefixes `04 18`, `04 13`, `04 02`, `04 F0` and use
  `0x44faa0` -> the 65-byte Feature sender. Individual prefix semantics have
  not all been recovered; none is permitted by this reader.
- `language/1033.lan:34-36,87-106` contains lighting, Reset Keyboard, Factory
  Reset, clear-all-data confirmation and Firmware Update UI. Reset branch
  `0x414450` schedules internal operations 6/13 by mode; factory-reset branch
  `0x4146c0` schedules operation 14. These are internal queue values, **not
  established wire opcodes**.
- `app/firmware/` contains the 2,234,368-byte
  `SI-2195-1.14 F98 Pro 5040135单节4000mAh_HFD80CP100_V1.20_20240111_0x4ACA.exe`.
  Main-program strings also name `FirmwareUpdateTool.exe/.zip` (file offsets
  `0x16ddb0` / `0x16dd70`). No updater or firmware payload was executed.
- No explicit pairing command was established in this bounded inspection.
  Pairing, firmware, reset, lighting, settings and every other Feature request
  remain excluded; this reader sends no Feature request.

Offline tests cover descriptor selection and rejection, mixed BY/Feature
capabilities, Feature-only zero opens/I/O, exact BY send traces,
malformed/zero/out-of-range BY replies, BY silence back-off/recovery,
independent receiver state, one FA09 card in either provider order, worker
serialization, explicitly seeded old history and diagnostic summaries. They
separate #476's unchanged raw literals from canonical synthetic model fixtures. This task
did not access hardware or network. Actual F75 firmware, repeated standalone
polling, delayed/cached replies, charging transitions, sleep/wake and coexistence
with Aula Hub remain unverified by this project; native feedback rendering was
not exercised by the prescribed Python-only test suites.

#### MCHOSE 41E4:2001 and other 41E4 identities

**Implemented, C / synthetic tests only, 2026-11-05.** The same source artifact
and SHA-256 above establish that `41E4:2001` uses **the identical BY wireless
identity/battery path** when its product name is exactly `MCHOSE 2.4G Wireless`
or `2.4G Wireless Receiver`. The task's #169 diagnostics identify the receiver
as `MCHOSE 2.4G Wireless`, with `FF04:0002` and `FF02:0002`; they do not supply
raw reports or prove their sizes. Only `FF04:0002` is eligible here. At runtime
the same preparsed-descriptor proof must establish one input and one output
byte-array report, each ID `0x13` and 20 bytes including the report-ID slot.
Unknown lengths, extra IDs, an ambiguous collection or a different product
name fail closed before any battery/identity handle is opened.

Evidence chain in `main-DCRwBIvm.js` (named anchors, not copied implementation):

| Anchor | Static observation and consequence |
| --- | --- |
| `HidIndexDeviceFilters`, `getDeviceMapInner` predicates `la`, `ca`, `pa` | `16868:8193` / page `65284` is selected by both `la` and `ca`; FA09 is `13652:64009` / page `65284` in `pa`. Both feed the same device map. |
| `getDeviceMapInner` constants `va`, `Ca`, functions `Va`, `Ba`, `keyboardPwds` | Exact generic names enter the same `getPassWord` query and exact six-byte match against all 18 model codes above. Only a match produces `realName` with the model suffix; the unresolved generic entry is removed. There is no additional PID/model cross-product restriction. |
| `registerHidDevice`, `instantiateDevice`, `defaultWirelessRID`, `diffRID` | Both generic names create `HidDeviceHandler` with `isWired=false`, report ID 19. Every model's wireless RID is 19; the 6/9 distinction is for wired feature reports only. |
| `configManagerMap`, `readCommand`, `crcHandler16`, `genCommandHandler` | Both IDs use the exact 20-byte `13 05 ... 19` and `13 4A ... 5E` requests above, additive request checksum included. WebHID sends 19 data bytes with report ID 19 separately. No VID/PID-dependent frame or checksum branch is present in this read path. |
| `DeviceManager.handleInputReport`, `handleCommandResponse`, `getPassWordParserWireless`, `getBatteryParser(false)`, `Parser.generateBit` | Same reply assembly, six-byte model code at HID offsets 5..10, percentage at 5, full flag in the low nibble and charge flag in the high nibble at 6. The trailer is discarded, not checksum-validated; input report ID/length are not checked upstream, hence our conservative descriptor gate. |
| `isValidPrefix`, home battery function `Nd`, `resolveBatteryIcon` | The identified generic receiver enters the BY `getBattery` call. Charging is charge flag 1 below 100%; the full flag does not override percentage. The PID-based `getDevName` defaults (`G87` / `G75_V2`) apply to named devices, not an unidentified generic receiver. |

REA parsed this supplied tree without executing it (Evidence
`ev_162220dc08fe53e87d23d4e5d7c36c3d45ce64d42db5ccb9952aa6c29a630c6c`;
summary `ev_45a313db6506e640effb350cfd228af8557a462b8de73fe34a989eaafef4b1f4`).
Its semantic graph reached the node ceiling; the table's specific branches and
shared method bodies were inspected directly. This proves static reuse for
the selected names/IDs, not complete bundle coverage or device execution.

The provider adds only the exact pair `41E4:2001`, retaining `3554:FA09`;
`3554:2001` and `41E4:FA09` are not accepted. It shares the existing codec,
M HUB model gate, bounded reads and zero-percent rejection. The later generic
unknown-model fallback applies only to FA09, not `41E4:2001`. Model/unknown/silent
back-off caches remain per physical receiver and path across both vendor
inventories, and are pruned only after both have been polled. No model name is
guessed from PID 2001. The **state-changing commands excluded** are the same
complete BY map listed above: wireless `01` key settings, `02` per-key RGB,
`03` macros, `04` performance, `06` reset and `09` lighting (wired `03`, `06`,
`05`, `04`, `04`, `10`, respectively). This reader can only send identity `05`
and battery `4A`; it never invokes any setter, feature operation, firmware or
pairing path. No authentication/unlock or wake command is added.

Other literal product IDs for VID 16868 in this bundle were checked separately:

| PID (decimal / hex) | Upstream route / limit | Decision |
| --- | --- | --- |
| 8705 / `2201` | `la`, page `FF00`; `getDevName` selects G87 for named devices. A non-generic name uses wired feature ID 6, a different transport/frame. | Record only; no exact usage/report descriptor evidence for a wireless variant. |
| 8196 / `2004` | `ua`, page `FF00` on `MI_01`; wireless report `0x13` (20 B) proven on sibling `MI_01&Col01` `FF02:0002` by #1142 full descriptor export (`MCHOSE 2.4G Wireless`, `SINOWEALTH`, fw `0114`; `Col06/07` `FF00:0001` are Feature-only `05`/6 B & `06`/1032 B; `Col08` `FF01:0001` is Feature `0A`/8 B). | Enabled in `mchose_by_keyboard` (C / 待实机验证): requires `FF00:0001` marker(s) + unique sibling `FF02:0002` proven `in/out 19=20` on the same non-empty physical receiver, exact generic wireless name, and `05` six-byte model match (e.g. `0A 00 00 00 00 18` `G98_V2`); unknown `41E4:2004` models stay blocked with zero `4A` queries. |
| 8707 / `2203` | `ua`, page `FF00`; named UT98 or G98_V2 in `getDevName`, wired feature ID 9 via `diffRID`. | Record only; wired feature ID 9 is a different transport/frame and is never queried by the wireless BY reader. |
| 4353 / `1101`, 4354 / `1102` | `ryMouseFilters`, `getMouseMapInner` and the mouse branch of `Nd`; pages `FF01` / `FF0B`. | Mouse paths, not BY receiver evidence; never queried by this reader. |
| 4097 / `1001`, 4099 / `1003`, 4612 / `1204` | `getMouseMapInner` and the mouse branch of `Nd`, page `FF00`. | Record only; no BY receiver claim. |
| Other `21xx` literals in `HidIndexDeviceFilters` / `getDeviceMapInner` | Standard page `0001:0000` or `FF00:0001` entries, without the `la`/`ca`/`ua` BY identity evidence above. | Not enabled; protocol, generic-name eligibility and exact descriptor variant are not established here. |

Validation uses synthetic descriptor/reply fixtures, including the complete
FA09 behavioral suite applied to `41E4:2001`, G87/G75_V2 identity results, exact
request bytes, forbidden-send traces, independent two-vendor caches, scoped
reader-child transport and stale-reading preservation. **No hardware was
opened or queried.** Actual #169 report descriptors, firmware behavior, reply
checksum, cold-start independence, sleeping/cached replies, charge transitions
and coexistence with M HUB remain unverified. These are the same acceptance
limits as FA09, not evidence of a different wire protocol. Dynamic remote M HUB
configuration and other firmware versions are outside this static snapshot.

### VGN beiying keyboard receivers

**C / 258A:024F 用户实机验证，#190；本读取器其余四条仅官方静态协议证据，待本项目实机验证。FA09 已统一到 MCHOSE BY 读取器。**
Thanks to **shijiu599** for issue **#190**, the V98 Pro V3 receiver readout,
the 99% plugged/unplugged comparison, and the fixed-usage descriptor proof
proposal. The supplied issue is `.ai/evidence/issue-190.md`; its saved Chinese
text has encoding damage, but the code, IDs and numeric frame evidence are
legible. This implementation shares BY framing with MCHOSE rather than copying
the proposed provider or vendor code.

Source: the supplied [VGN HUB bundle](https://drive.vgnlab.com.cn/assets/index-ZngoA_qG.js),
`.ai/evidence/vgnhub/index-ZngoA_qG.js`, 2,960,070 bytes, SHA-256
`53adfab22f478249bdb9117bb26cedf8a7d3c6c561f2f2eb735e7d86e943be63`.
REA parsed this file without execution (Evidence
`ev_8b7ab4ceabb53af4ff5db48e9d6a240b92c7f4b397bd4055665c804a651413ae`;
summary `ev_2125bf75a686ed414ee5d9794386480c969df554682a41136f95715cec7914b7`).
Its semantic graph reached its node ceiling; the following findings were
checked directly against source anchors, not inferred from complete graph coverage.
Offsets below are zero-based UTF-16 character offsets in this exact bundle.

#### Complete beiying device table and routing

All 14 `customDeviceType:"beiying"` rows use `deviceKeyboard`. IDs, collections
and report IDs below are hexadecimal. The table starts at offset 1715479;
the last row starts at 1721391. Five `receiver:true` rows use this reader;
shared FA09 uses the single-owner flow documented above.

| VID:PID | Official product | Collection | Report | Decision |
| --- | --- | --- | --- | --- |
| `258A:024E` | VGN V98pro V3 | `FF00:0001` | `09` | Wired; excluded |
| `258A:024F` | VGN V98pro V3 | `FF02:0002` | `13` | Enabled; user hardware evidence #190 |
| `258A:027E` | VGN V98pro V3 | `FF00:0001` | `09` | Wired; excluded |
| `258A:027F` | VGN V98pro V3 | `FF02:0002` | `13` | Enabled; static evidence only |
| `258A:010C` | VXE V87pro | `FF00:0001` | `06` | Wired; excluded |
| `3554:FA09` | VXE V87pro (upstream label only) | `FF02:0002` | `13` | Excluded here; owned solely by `mchose_by_keyboard` with FF04 discovery and proven FF04/FF02 BY transport, neutral name for unknown models |
| `258A:026A` | VGN V87 V2 | `FF00:0001` | `09` | Wired; excluded |
| `258A:027B` | VGN V87 V2 | `FF02:0002` | `13` | Enabled; static evidence only |
| `391D:2003` | VGN N75 V2 | `FF00:0001` | `09` | Wired; excluded |
| `391D:2A01` | VGN N75 V2 | `FF02:0002` | `13` | Enabled; static evidence only |
| `391D:2004` | VGN N75 V2 | `FF00:0001` | `09` | Wired; excluded |
| `391D:2005` | VGN V108 | `FF00:0001` | `09` | Wired; excluded |
| `391D:2006` | VGN V108 | `FF00:0001` | `09` | Wired; excluded |
| `391D:2A02` | VGN V108 | `FF02:0002` | `13` | Enabled; static evidence only |
| `258A:01BB` | Shared BY 2.4G receiver (e.g. Valkyrie VK99 PRO / #720) | `FF02:0002` | `13` | Enabled; contributor capture (100%, neutral name, charging unknown) |

Contributor hardware capture on Windows 11 (Valkyrie VK99 PRO 2.4G receiver `258A:01BB`, `MI_01&Col01`, `FF02:0002`, raw descriptor `06 02 FF 09 02 A1 01 85 13 09 02 15 00 26 FF 00 75 08 95 13 81 00 09 02 15 00 26 FF 00 75 08 95 13 91 00 C0`, HidP fixed-usage proof `{"19": 20}` bidirectional): sending the existing read-only `4A` frame returned `13 4A 01 00 02 64 01 00 00 00 00 00 00 00 00 00 00 00 00 C5` (`100%`, valid trailer checksum `0xC5`). Because `258A:01BB` is a shared BY receiver ID across multiple brands (see also #720), it uses the neutral card name `2.4G 无线键盘（258A:01BB）` and leaves charging unknown (grade C, pending maintainer hardware validation and controlled charging/sleep tests).

The N75 receiver row also contains `path:"mi_01&col01"`. The inspected WebHID
read path uses `getDevice`'s exact VID/PID match and collection page/usage,
not that path string or a product-name/model whitelist. `isBeiyingDongle`
(2873695) explicitly lists all six pairs. The branch at 2878686 selects `ns`
for N75, `ds` for V87pro, otherwise `As`, installs `readBuffer`, then calls
`getDeviceInfo` -> `getBatteryInternal`. Constructors only initialize host
state; this battery path does not call a model query, `getDeviceAllData`,
configuration setters, unlock, pairing or wake commands.

`As` (2064857), `ns` (2120381) and `ds` (2168848) all use report 19 and the
same battery command. `getCrc` seeds the report ID and adds the WebHID data
bytes; `sendCmd` pads to 19 data bytes and calls output `sendReport`, not a
feature operation. Complete hidapi request, including the report-ID slot:

```text
13 4A 01 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 5E
```

`readBuffer` accepts command `4A` and reads WebHID data `[4]` (full-frame
`[5]`) as percentage. It reads/discards data `[5]`; it does not establish
charging semantics or verify the response checksum. Issue #190 supplies the
additional evidence: full-frame `[6]` bit `0x10` changed with external power
at the same 99%, with trailers `D3` plugged and `C3` unplugged. The sum of the
preceding 19 bytes modulo 256 matches both. A request without the checksum
was reported silently discarded. This is user-reported hardware evidence,
not a capture made by this task.

`by_keyboard.py` now holds the existing fixed BY read frames and single-packet
payload parser. The unified FA09 reader retains its FF04 collection, generic-name
gate, identity caching/back-off and zero-percent refusal; recognized MCHOSE
models retain their nibble semantics. Unknown FA09 models use the neutral
percentage-only path above. `providers/vgn_beiying.py` reads its five pairs directly,
requires the reply checksum, rejects echo/bad header/length/out-of-range
percentage, and accepts 0..100 without inventing MCHOSE's zero-asleep policy.
Only `258A:024F` reports charging as known; other IDs leave it unknown. At
100%, bit 4 is not forced off: full-on-external-power semantics remain untested.
`3554:FA09 / FF02:0002` is no longer queried by this provider; only the unified
FF04 path may produce its card. Neither the upstream label nor the PID alone
proves a brand/model or hardware compatibility with other brands.

#### Descriptor gate and excluded state changes

Every enabled pair requires a unique FF02:0002 collection under a resolved
physical parent and **one input and one output report, ID 13, exactly 20 bytes
including ID**, proven at runtime. Unknown or mismatched lengths, extra report
IDs and ambiguous endpoints cause no reader open or send. Existing byte-value
and 0..255-selector proofs remain supported. The additional
`battery_hid.fixed_usage_report_size` proof requires one non-aliased button cap,
Data/Array flags, non-range repeated fixed usage, no value caps, and
`report_count == maximum - 1`. Topology opts into this fallback only for the
five remaining exact pairs and FF02:0002, never for FA09, wired devices or
MCHOSE's FF04 path.
It uses cached preparsed descriptors only; no input/output/feature transfers.
Failed proof is not cached as success and can be retried at later discovery.

The state-changing commands found in the beiying controller classes are:

| Transport / command | Effect and source anchors | Reader policy |
| --- | --- | --- |
| Receiver `01` | Key/layer remapping, disable/clear keys; `setKey`, `clearAllKey`, `sendKeyMatrixPackets` | Never sent |
| Receiver `02` | Per-key custom RGB, including clearing custom lighting; `sendCustomLightingPackets` | Never sent |
| Receiver `03` | Macro storage; `setMacro` / `setMacroInternal` | Never sent |
| Receiver `04` | Profile/performance, OS mode, Win/all-key locks, debounce/tap delay, direction keys, dormancy and lighting settings; `sendProfilePackets` | Never sent |
| Receiver `09` | Lighting color tables; `sendKeyboardLightPackets` | Never sent |
| Receiver factory reset | `factoryDataReset` / `factoryDataResetInternal` compose profile, custom-color, color-table and key writes above; no standalone reset needed | Never invoked |
| Wired feature `03`, `04`, `05`, `06`, `0A` | Key matrix, profile, macros, custom RGB, color table respectively; `_o`, `is`, `rs` setters / `sendCmdWithBuffer` / `sendCmdProfile` | All wired endpoints and feature APIs excluded |
| Wired N75 feature `08` | `is.sendRhythm` writes a 378-byte rhythm-light buffer | Never sent |

The provider exposes only the fixed `4A` battery request, once per poll per
eligible receiver, with no write retry and bounded input reads. It does not
send even the read-only `05` model query or other configuration reads; no
firmware, pairing or reset entry point is implemented. Synthetic write traces
assert the entire packet, so any command other than this battery request fails.

Tests cover both #190 charging frames, checksum corruption, percentage limits,
echo rejection, all five remaining pairs, FA09 exclusion, crossed/wired IDs, descriptor positive/negative
cases, isolation/JSON preservation, history on silence and existing MCHOSE BY
behavior. **This task did not access hardware or the network.** Remaining
unknowns: sibling descriptors/reply checksums and firmware behavior in practice,
full-charge external-power meaning, zero-percent/sleep/cached replies, repeated
polling, cold starts and coexistence with VGN HUB. No current hardware acceptance
or new verification level is inferred from synthetic tests.

### Pulsar Link 8K receiver 3710:5501

**2026-11-05: integrated, C / 待实机验证.** The follow-up task supplies #134's
program diagnostic: `3710:5501 "Pulsar Link 8K Dongle" 0001:0006 0001:0080
000C:0001 FF02:0002 FF03:0000 FF04:0002 FF05:0000`. This establishes the target's
`FF02:0002` collection; it does not establish report lengths. The web snapshot
selects by report shape/ID, not usage page, and specifies no conflicting usage.
Only this exact VID:PID and a unique `FF02:0002` collection are enabled.
`topology.py` now requests per-report proof through `battery_hid.battery_caps`:
both input and output must contain only report ID `08`, each exactly 17 bytes
including the report-ID slot. Unknown, wrong or ambiguous descriptors never
open an I/O handle and never fall back to a sibling collection. Descriptor
discovery itself uses access-zero metadata handles and sends no device commands.
This replaces the earlier D / observed-only conclusion; actual hardware replies
are still unverified. No identification handshake or DPI support is enabled.

#### Local evidence and reproducible anchors

Only the supplied `.ai/evidence/pulsarhub/` snapshot was inspected; no website,
device or updater was run. The brief attributes it to
`https://bbb.pulsar.gg/cMouse/`; `cfg.json` reports version `1.3.13`.
Protocol facts below are independently described, not copied implementation code.

| Artifact | SHA-256 |
| --- | --- |
| `app.2262e49f.js` | `45ee1dca4bd3196dbf5cfad73b984c5e592d03ad15a501cfad76b751e2b5cec5` |
| `cfg.json` | `85e02f7f77e71236b6acfe30c6a04ed91593e4aeeb8b947796711214a6d94d52` |
| `devicename.json` | `b0470ebf70f0ffbb2eed597f92cc381fc5eb5c2d7924560c2969d0fc6debe8e9` |
| `sensor.json` | `72c4b019ad255c2ca0f5b66599e43df1798b9299d380dc108eff81245185cdb6` |
| `chunk-vendors.adfd4048.js` | `770bd14f84ba13a767099b5bb91e394afa784c6fa87c16d3298c1b3390b598d8` |

Anchors below are function/symbol names and zero-based UTF-16 character offsets
in the hashed application file (not byte offsets). REA static inventory Evidence
`ev_3d249fb29eb54de8c5ad8a623089f929fe02f6d37350c4d1c5b78b77e304fe40`
parsed both JS files without parse errors; its semantic graph is partial. The
following conclusions use direct inspection of the named functions and JSON,
not a claim of complete automatic data-flow recovery or observed execution.

| Question | Observed static evidence / boundary |
| --- | --- |
| USB selection | `cfg.json` `/vid` and `/pid/mouse/wireless`; filter construction near `94319` forms the Cartesian product of the VID list and all configured PIDs. This includes `3710:5501`, but does not prove that every generated pair is a real product. |
| Collection | `Ut` at `40090`, repeated in `ds` at `48225`: one input report, one output report, output report ID equal to `mt=8` (`37676`). Neither predicate checks usage page, usage, report size/count or input report ID. `os` separately accepts incoming report ID 8. |
| Descriptor boundary | The snapshot contains no target usage/descriptor fields. The follow-up #134 diagnostic supplies the collection list above. Actual report IDs/lengths must be proven at runtime; the web transmit buffer alone does not establish them. |
| Request | `ut.BatteryLevel=4` (`36122`), `hs` (`48118`), checksum `cs` (`47852`), sender `ls` (`47519`): 16 payload bytes sent with report ID 8. Including that ID, the full request is `08 04 00 00 00 00 00 00 00 00 00 00 00 00 00 00 49`; the sum modulo 256 is `55`. This matches `make_request()` byte for byte. Buffer length is not descriptor evidence. |
| Reply | `os` (`43145`) reads the 16-byte payload excluding report ID: command at 0, success status at 1, percentage at 5, charging iff byte 6 equals 1, voltage at 7–8 big-endian. Including report ID, these are raw bytes 1, 2, 6, 7, 8–9. The snapshot does not establish that every actual reply has exactly this payload length. |
| Model identity | `gs` (`48918`) sends command `01` with an eight-byte payload (four random bytes, then four zeros). `os` takes CID, MID, transport type and dongle type from payload 9–12 (raw 10–13). `deviceConnect` near `95000` matches CID/MID against `cfg.json` mouse entries and selects `sensor.json`; the name handler near `117062` uses matching CID and `name[MID-1]` in `devicename.json`. PID `5501` alone does not identify the paired mouse. No live CID/MID is available. |

The raw battery field layout agrees with the existing reader for normal 0/1
charging flags, but the complete behavior is **not identical**. The web handler
updates battery only for status zero and treats charging as exactly 1; the
existing parser does not check status and treats any nonzero charging byte as
true. Conversely, the existing parser validates checksum and percentage range;
the web battery handler has no equivalent checks. The web UI also smooths and
persists the displayed percentage, whereas the provider returns the raw level.
The 5501-specific `parse_link8k_power` accepts only exactly 17 bytes, status zero,
report `08`, command `04`, a valid checksum and percentage 0..100. It takes the
raw percentage from byte 6 and sets charging only when byte 7 equals 1 (2/255
are false, not a bitmask). Voltage remains big-endian bytes 8..9. Checksum and
range validation are retained defensive guards, not claims about checks made
by the web handler. Existing models keep `parse_power` unchanged, including its
nonzero charging interpretation and lack of a status check. Rejected 5501 replies
are skipped within the existing bounded receive loop, with no extra command.

`Cs` (`49818`) wraps the battery request in `ys(1)` / `ys(0)` device-online
commands (command `03`, payload byte 5 toggled), and the driver has a separate
PC-driver-status command `02`. It is unknown whether this receiver answers a
standalone `04` query without that session setup. The web retry timing, UI
smoothing and initialization are not permission to reproduce its state changes.
The existing provider's bounded timeouts and sleeping/history behavior are
unchanged; none has been verified on this receiver.

#### State-changing paths — never send for this investigation

The `ut` command map at `36122` declares the following operations. The distinction
between a declaration and a directly traced sender matters: declarations alone
do not prove execution on `3710:5501`.

| Operation | Commands / anchors |
| --- | --- |
| Pair / factory reset | `05 DongleEnterPair` (`ws`) and `09 ClearSetting` (`xs`), both directly constructed and sent. `06 GetPairState` only polls the result; do not start pairing to identify the mouse. |
| Write configuration / active profile | `07 WriteFlashData`, directly sent by `Qs` (`54288`) and `ei` (`54693`) for settings, DPI, keys and macros; `0F SetCurrentConfig` in `$s`. |
| Driver/session state | `02 PCDriverStatus` in `fs`; `03 DeviceOnLine` with the control byte changed in `ys`; command `01` is the random identity handshake, whose side effects are not established. None is required or sent by this investigation. |
| Other settings | Declared `14 Set4KDongleRGB`, `16 SetLongRangeMode`, `18 SetPulsarDongleLightParam`, `23 SetPulsarDongleKeyFunction`, `25 SetPulsarDongleDPILightParam`, `27 SetPulsarDongleOButtonCurrentMode`, `29 SetPulsarDongleOButtonFunction`; these have setter paths using `us`. Also declared: `0B SetDeviceVidPid`, `0C SetDeviceDescriptorString`, `0D EnterUsbUpdateMode`, `11 EnterMTKMode`, `B0 MusicColorful`, `B1 MusicSingleColor`, `F0 WriteKBCIdMID`; do not treat the declaration as a verified target-specific frame. |
| Firmware / bootloader | Separate updater map `oe` (`25977`) defines `B0 Cmd_PrepareDownLoad` and `B1 Cmd_DownLoadFile` (distinct from the music-command namespace), and packet markers `C0`/`C1`. `Ge` (`31473`) loads reset/prepare/data commands, report IDs and endpoints from a firmware file; `qe` (`33686`) sends reset-to-update, and `ze`/`it` send preparation and firmware data with output or feature reports. Firmware files are absent, so the exact target boot/reset frames cannot be established. Never fetch firmware or invoke this updater. |

No web application code was executed and no hardware commands were sent during
implementation. Synthetic tests check the exact battery request, target-specific
status/charging fields, invalid frames, report-ID/length and collection rejection,
and that only command `04` is sent even after silence or invalid replies. No
identity, online/session setup, pairing, configuration, reset or firmware commands
are sent by the 5501 path. Sleeping/history behavior is exercised synthetically;
it is not a captured hardware exchange.

#### Other configured receiver candidates — not newly enabled

The wireless PID list is `5406, 5502, 5501, 5504, 5407, F517, 5601, 5603`.
Existing `3710:5406` and `3554:F517` keep their separate prior evidence and
behavior. The remaining Cartesian-product candidates are recorded only:

| VID | PIDs not currently claimed by this provider |
| --- | --- |
| `3710` | `5502`, `5504`, `5407`, `F517`, `5601`, `5603` |
| `3554` | `5406`, `5502`, `5501`, `5504`, `5407`, `5601`, `5603` |

All lack the same exact-collection/descriptor proof in this snapshot; no
additional real products or mouse model names are inferred. The configured
keyboard and wired PID lists are not expanded by this receiver task.

Hardware acceptance still needs the actual runtime descriptor proof and a
standalone read-only `04` request/reply trace with status/checksum. Whether a
particular firmware answers without the web driver's session setup, charging
transitions, sleep/wake, cached readings and paired-model identity remain
unverified. The displayed name identifies only the receiver. `server.py` already
routes VID `3710` to Pulsar and counts its explicit `PIDS`; `known_ids.py` derives
its static IDs from that same table. Adding `5501` there registers it through
both existing paths without duplicate registrations or changes to either file.
The compatibility catalog now includes this receiver under the C-level Pulsar
reader and removes its D-level observed-only entry.

### Dareu EM901 260D:1074

The CM610 Pro shares this VID/PID. A contributor reported a hardware-tested
split route with manufacturer `Compx` and product `2.4G Wireless Receiver`.
Feature `08` on `FF02:0002` sends the same 17-byte power request. Input `09`
on `FF01:0000` carries 17 bytes with command `04`, status zero, percentage
at byte 6, charging at byte 7 and a byte sum of `55` modulo 256. The candidate
requires a common USB parent and per-report descriptor evidence on both paths.
It drains stale input before sending once. The existing single-collection
EM901 route below retains priority and its original response validation.
MyFinder's split implementation has offline fixture coverage. A device run
with the stricter descriptor checks is pending. [Contributor attachment, #725](https://github.com/wushuai0802/myfinder-device-battery/issues/725#issuecomment-6969007615)

**2026-11-06: integrated, C / 待实机验证; 260D:1090 remains disabled.** The
third-round brief supplies #81's `FF02:0002` control collection and authorizes
the official driver's **17-byte Feature report `08`, command `04`, followed
by input report `09`** as a separate CompX transport. `providers/dareu.py`
reuses only Pulsar's fixed power-frame/checksum constructor, not its output
transport, input-08 parser, identification or DPI paths. The displayed name
is `Dareu EM901`, kind `mouse`. This is not the BY `13 / 4A / 20-byte` path.

Only exact `260D:1074` and a unique `FF02:0002` collection per physical group
are eligible. Before opening a query handle, runtime descriptor evidence must
prove Feature `08` is 17 bytes (also the collection's feature maximum) and
Input `09` exists with a known length of at least 8 bytes. Input lengths are
bounded at 4096 bytes; the collection maximum must agree with the per-ID map.
`topology.py` enables `battery_hid.byte_report_sizes` only for this exact
identity/collection, for feature and input directions. Its descriptor handles
have zero access and send nothing. Missing/unsupported descriptors, wrong IDs,
wrong lengths or ambiguous collections never open a battery query handle.
The feature and input proofs must belong to the same collection; no sibling
fallback or active collection-association probe is used. `260D:1090` appears
in the configuration below but lacks the supplied #81 collection evidence,
so it is not registered or enabled for descriptor proof.

#### Source identity and analysis boundary

The supplied snapshot came from the official
[EM901X AIM-WL Driver page](https://www.dareu.com/pages/mice-driver), obtained
2026-11-06 and extracted with innoextract by the supervisor. This investigation
did not fetch the page or run the installer. Evidence is under
`.ai/evidence/dareu-em901x/unpacked/app/`:

| File | SHA-256 |
| --- | --- |
| `OemDrv.exe` (2,172,928 bytes, PE32 x86) | `afac433fbd34b67994886a079a917c832c7f5e12cd22189e5fd84b303f56052e` |
| `InitSetup.dll` (56,320 bytes, PE32 x86) | `72f5cfe575253eaff31e27ce8f70b4caaa079d2c42a4130515eecf7f0967115d` |
| `Cfg.ini` (GBK) | `34e23f5067f77620c58803ecc243bf7a8fa1a52fdf9d49d63a371f269024c02c` |

Analysis used local Ghidra 12.1.4 disassembly/decompilation and independent PE
file-byte checks. All addresses below are static preferred VAs, not observed
runtime addresses; offsets are zero-based original file offsets. For the cited
EXE `.text` anchors, `file = VA - 0x400C00`; for the cited `.rdata` anchors,
`file = VA - 0x401400`. Optimized calling conventions confuse some decompiled
signatures; the byte positions and arguments below were checked against x86
instructions. No evidence EXE/DLL was executed or loaded as executable code;
no HID enumeration, device commands, network access, or firmware operation was
performed. The local analysis project and text extracts remain in ignored
`tmp/`; this section contains the durable findings.

`Cfg.ini` contains `Title=EM901 Dual Mode Wireless Mouse` at file `0x2F`,
`VID=0x260d` at `0x207`, `PID=0x1090` at `0x213`, `PID2=0x1074` at `0x21F`,
and `ptPower=949,110` at `0x26C`. Its `[DEV_1]` also specifies `CID=0x10`,
`MID=0x04`. The configuration loader at VA `0x443D30` / file `0x43130` reads
these VID/PID/PID2 keys into the globals used by discovery. This proves both
IDs are configured for this driver, but does not prove the #81 receiver's
descriptor, firmware, or connection mode matches this snapshot.

`InitSetup.dll` exports only `SetupInit`, VA `0x10001080` / file `0x480`.
It checks `PathFileExistsW` and calls recursive filesystem cleanup at
`0x100010F0` / `0x4F0`: `FindFirstFileW`, `SetFileAttributesW`, `DeleteFileW`,
`FindNextFileW`, `FindClose`, and nested `RemoveDirectoryW`. Its imports are
SHLWAPI/KERNEL32, with no HID/SetupAPI imports. The strings at file `0xA9A4`
(`InitSetup: pszAppdata = NULL.`), `0xAA64` (`Remove Folder OK.`) and `0xAAB0`
(`DeleteFile %s, err=%d`) corroborate this installation role. It supplies no
evidence of a battery handshake. The English/Chinese XML has `tc_msg10` for
the mouse being offline and `tc_msg8` for firmware update; labels alone are
not protocol evidence.

#### Transport, battery frame and reply

| Question | Static evidence / conclusion |
| --- | --- |
| HID transport | `HidD_SetFeature` IAT VA `0x5771F0` / file `0x175DF0`, thunk `0x56365A`. The battery sender reaches it at `0x449D4A` / `0x4914A`. This path does not use `WriteFile` or `HidD_GetFeature` for the request. |
| Discovery and collections | Enumeration at `0x410900` / `0xFD00` matches the configured VID with either PID, calls `HidD_GetAttributes`, `HidD_GetPreparsedData`, `HidP_GetCaps`, and records usage/page and report lengths. `FindDev` at `0x40C430` / `0xB830` selects input handles with `InputReportByteLength == 17` (`0x40C533` / `0xB933`) and command handles with `FeatureReportByteLength == 17` (`0x40C5D0` / `0xB9D0`). These selectors do **not** test usagePage/usage. Input and command handles need not be the same collection. No `FF04:0002` or `FF02:0002` mapping is established. |
| Battery constructor | `GetPower` at `0x449BD0` / `0x48FD0`, reached from `0x433F50` / `0x33350`, zeroes a 15-byte command payload and sets its first byte to `04` at `0x449C5B` / `0x4905B`. There is no extra device command within this getter. |
| Framing/checksum | `SendCommand` at `0x449CE0` / `0x490E0` prepends report ID `08` and copies the 15-byte payload. For the zero-initialized battery buffer it sets raw byte 16 so the complete 17-byte sum is `0x55` modulo 256. The helper also subtracts the previous value of byte 16; the battery caller explicitly initializes that slot to zero. It calls `HidD_SetFeature(..., 17)` with up to three attempts, 50 ms apart on failure. |
| Input handling | `ServiceThread` at `0x448320` / `0x47720` initializes the input report-ID slot to `09` and calls `ReadFile(..., 17)` at `0x4483DD` / `0x477DD`. It passes the buffer **after the report ID** to `0x448090` / `0x47490`, which queues non-`0A` command replies. `WaitNotify` at `0x448220` / `0x47620` selects command `04`; it sleeps/polls a queue with roughly a one-second empty-queue budget. |
| Battery fields | `0x449C8D` / `0x4908D` requires status zero; `0x449C93` and `0x449C98` load percentage and the raw charging byte. Including the report ID these are **raw bytes 2, 6, 7**, respectively; raw byte 1 is command `04`. The UI at `0x433F8F` / `0x3338F` accepts percentage `0..100` and treats any nonzero raw charging byte as charging (`0x433F9C`). It does not apply the BY nibble/bit interpretation. |
| Reply limits | The inspected getter/queue path does not validate a reply checksum, actual returned report ID, or exact received byte count. `09` is the driver's expected input ID, not a captured descriptor/report. No reply checksum rule, charging value enumeration, voltage field, sleep sentinel, or freshness guarantee is established here. |

The statically constructed battery request, including report ID and checksum,
is exactly:

```text
08 04 00 00 00 00 00 00 00 00 00 00 00 00 00 00 49
```

This differs from BY in transport, IDs, length, command, field offsets and
checksum rule. Reusing `by_keyboard.make_request()` or its payload parser would
send/interpret the wrong protocol even though #81 lists similar vendor pages.

#### Initialization and commands excluded from any battery implementation

Discovery sends `08 03` followed by **15 zero bytes**, via `HidD_SetFeature`
at `0x40C66E` / `0xBA6E`. It does not use the regular checksum helper for this
probe (the final byte is zero, not `4A`). Temporary read threads at `0x40C3C0`
/ `0xB7C0`, using `GetData` at `0x448A40` / `0x47E40`, associate a responding
input handle with the command handle. This is not proof of physical-parent
uniqueness or a safe exact-collection selector for this project.

`Psd_Thread` at `0x40BF70` / `0xB370` then calls `GetConnectStatus` at
`0x4486E0` / `0x47AE0` (regular checksummed command `03`). It normally follows
with `CheckPsd` at `0x448820` / `0x47C20`: command `01`, length marker `08`,
four random bytes, and CID/MID processing. The configured model is `10:04`.
There is a global bypass branch, but no instruction to enable it is inferred.
The code does not establish that the random exchange has no device side effects,
or that an uninitialized device answers standalone `04`. The UI's first getter
occurs after this discovery sequence; later timer calls reuse its handles.
No additional explicit wake command was identified in the inspected battery
chain. That bounded finding does not prove one is unnecessary on hardware.

| Operation | Confirmed command / anchor / boundary |
| --- | --- |
| Driver/session status | Command `02` with a one-byte value; `TellDrvStatus` at `0x448DC0` / `0x481C0` sets the generic sender's command to `02` at `0x448DDB`. Show/minimize/exit callers send 1/0. This changes driver/session status and is excluded. |
| Write DPI, keys/macros, lighting and other settings | `WriteEEPROM` at `0x449100` / `0x48500` sends command `07`, address and payload. The apply worker `0x40FB60` / `0xEF60` has explicit `Set Key`, `Set LED`, `Set DPI`, `Set DPI Color` paths into it. DPI uses `0x4496F0` / `0x48AF0` (addresses starting at `0C`), key mapping uses `0x449930` / `0x48D30` (starting at `60`), and lighting writes include addresses `A0`, `4C`, `54`, `58`. These are settings writes, never battery initialization. |
| Restore / apply completion | The restore-confirmation text `tc_msg5` is loaded into `0x603270` at `0x4314AA`; the restore UI at `0x436A20` / `0x35E20` uses it, then queues an all-settings apply (`EAX=FFFF` at `0x436D00`, `0x409220` / `0x8620`). The apply worker's flag-`0100` branch sets command `09` at `0x410765` / `0xFB65` and calls the generic sender at `0x41076C` / `0xFB6C`, after the enabled `07` writes. Exclude this entire restore/apply path. A standalone hardware factory-reset meaning for `09` is not established. |
| Active profile | `SetCurProfile` caller `0x412B00` / `0x11F00` reaches `0x449020` / `0x48420`, which sends command `10` with the selected profile byte. Excluded. |
| Identification / status / EEPROM read | Commands `01` (random `CheckPsd`), `03` (connection status), `08` (EEPROM read at `0x449460` / `0x48860`), `0E` (current-profile read at `0x448E80` / `0x48280`) and `0F` (getter at `0x449AD0` / `0x48ED0`) are distinct from battery `04`. Their presence does not authorize copying the initialization sequence. |
| Pairing and firmware | No exact pairing, bootloader or firmware-write frame was recovered in the inspected HID senders/callers. `tc_msg8=Firmware Update` and the `ShowFWUpdate` configuration key are UI evidence only; the latter defaults to zero and is absent from this Cfg.ini. Do not borrow presumed `05`/`0D`/`B0`/`B1` meanings from other drivers, run the updater, or infer these operations are absent from every version. |

#### Battery-only implementation, validation and remaining boundaries

Each eligible poll sends exactly one `send_feature_report` (`HidD_SetFeature`)
with the 17 bytes above, then reads input reports for at most one second and
32 reads. It never uses output `write` or `get_feature_report`; a failed/short
send is not retried. The receive buffer uses the descriptor's input maximum,
and an accepted reply must have Input `09`'s exact proven length, report ID
`09`, command `04`, status byte 2 equal to zero and byte 6 in `0..100`.
Byte 7 is charging whenever nonzero. Command correlation follows the driver's
`WaitNotify`; report ID and length checks are additional local safeguards.
The inspected getter/queue path does **not** validate a reply checksum, so
this reader does not impose Pulsar's unproven reply-checksum rule. No voltage
or other fields are inferred. Silence/sleep or invalid replies produce no new
reading and no error; there is no setup, retry, wake, pairing or firmware
fallback. In particular, commands `02`, `07`, `09` and `10` are never sent.

The server, offline ID index and C-level compatibility catalog register only
`260D:1074`; `device_pack.py` also registers the reader in its brand-disable
allow-list, preserving the existing provider/disable registry invariant.
The marked generated documentation reflects that same catalog.
Synthetic provider tests cover the exact request bytes, feature-only send,
input-09 parser, status/range/ID/length rejection, nonzero charging, deliberately
unchecked checksum bytes, descriptor/collection rejection before opening,
bounded silence, handle cleanup and absence of all non-battery commands.
Fake Windows descriptor tests cover feature/input proof, caching and recovery
from incomplete proof without device I/O. The required offline suites also
retain the existing Pulsar tests; synthetic success is not hardware acceptance.

The prior static driver findings above are reused; no evidence EXE/DLL is run
and no hardware or network is accessed in this implementation. Whether the
real receiver exposes both reports on the required collection, answers a
standalone `04` without the vendor's initialization, reports fresh percentages,
and behaves correctly through charging and sleep/wake remains unverified.
Actual report captures and authorized hardware acceptance are still needed;
the implementation fails closed if runtime descriptor proof is unavailable.

### MOONDROP GM01 Pro (35D8:0133)

**Evidence and identity.** Static inspection of the supplied official MOONDROP
Hub snapshot `.ai/evidence/moondrophub/index-BJe6cqeQ.js`, SHA256
`5385b8f8a65643aa5cb65f54e865aa87cef91474db1669743a86904406698f13`.
`oj=13784`, `ij/pR`, `iy=Qp` map VID `35D8`, PID `307` (`0133`) to `Qp.config`:
`GM01 Pro`, `HEADPHONE`, report ID `75` (`4B`), feature `zP()`. This is a
headset, not a CompX mouse. Provider `moondrop` exposes only this exact pair,
name `MOONDROP GM01 Pro`, kind `headset`, level **C**. No vendor code is copied
or executed; the local implementation uses protocol facts from static text.
REA analyzed 15 JavaScript files without parse failures; its semantic graph
was partial at its node ceiling, so the following anchors were also inspected
directly. Analysis evidence:
`ev_26296df6304414d418feebf35f8902c5e7976c091a19f2a0832228a5378bb7f9`.

**#127 collection evidence (2026-11-06).** The supplied snapshot still
uses **output `4B` -> input `4B`**. It does not establish a Feature reply,
an alternate input ID, a particular usage page/usage, or a fixed report length.
The [new user hardware report](https://github.com/wushuai0802/myfinder-device-battery/issues/127#issuecomment-6687188223)
identifies four top-level collections on the same `35D8:0133` receiver:

| Collection | User-reported capability |
| --- | --- |
| `FF02:0002` | 64-byte input/output report `02`; no `4B`. |
| `000C:0001` battery collection | Input/output reports `4B` and `54`, each a 63-byte array plus ID (64 bytes). |
| `000B:0005` | 3-byte multimedia collection. |
| Second `000C:0001` | 3-byte volume input, no output. |

On the battery `000C:0001`, the user sent one `4B 80 27 00` request padded to
64 bytes and received `4B 80 27 06 00 00 00 00 01 32 00 ...`. Index 8 is
nonzero and index 9 is `0x32`, so the existing parser returns **50%**. The user
also tested selection by report proof locally. The earlier “FF02 has no 4B”
finding applies to that collection, not the whole receiver. It does not
authorize report `02` encapsulation, a Feature reply, or any new handshake.
This evidence supersedes waiting for a first reply capture, but is **user
verification, not maintainer hardware retesting**; grade **C** is unchanged.
The implementation adds only the exact `000C:0001` candidate and preserves
both directional proof gates and the existing wire exchange.

The following anchors are in `index-BJe6cqeQ.js` (same SHA256 above). The bundle
is minified, so symbol names disambiguate the large lines:

| Anchor | Static observation |
| --- | --- |
| Line 65, `oj`, `ij/pR`, `iy=Qp`, `Qp.config` | `35D8:0133` selects `Qp`, type `HEADPHONE`, report ID 75, battery feature `zP()`; no usage filter or report length in this configuration. |
| Line 65, `zP`, `UG`, `tb`, `em.queryCommand`, `pj`, `hj/mR` | Read OP `80`, command `27`, payload length zero; `pj.sendData` passes the same report ID with response-wait enabled. No report-ID rewrite or length padding in this chain. |
| Line 69, `nK`, `Jj.q`, `Xj.send` | `nK` supplies `sendData`, not `sendFeatureData`; `q` calls `me.send(V,N,W,!1,ce)`. The false feature flag selects `device.sendReport`, not `sendFeatureReport`. |
| Line 69, `Xj.d` | `addEventListener("inputreport", d)` on that same device; resolves only when `c.reportId===event.reportId` and `claimReport` has not claimed it. Hence battery reply ID `4B`. The shared transport's optional Feature-send branch also waits on input events; it is not a Feature receive implementation. |
| Line 65, `tb.isUnsolicitedReport`, `iR`; line 69, `nK.claimReport` | Claiming excludes OTA command `4F`; it does not translate or accept another reply ID. |
| Line 69, `tK`, `tf`, `Wa`, `vg` | Initial filter is VID/PID/reportId. Prefer a WebHID device containing output `4B` and any input capability, then output `4B`, then generic fallbacks. `tf` and `Wa` search independently across `device.collections`; neither proves input `4B` or its owning collection. There is no fixed usage, same-collection assertion, or length check here. Remembered-device reconnect filters can additionally use the first saved collection's usage; that value is not a static GM01 constant. |
| Line 65, `Sc/Lt`, `zP.decode`, `Yt` | WebHID payload indices 7 and 8 are validity and unsigned percentage; with hidapi's ID slot these are indices 8 and 9. At least 9 payload bytes are needed, but no actual descriptor length is supplied. |
| `chunks/index-B-KWtA3L.js`, `A9/DeviceBattery` | Consumes the device battery getter and displays percent; no alternate HID transport or charging field in this path. |

Static searches of the main bundle and all 14 supplied chunks found no
`receiveFeatureReport` or `oninputreport` property assignment; the listener is
registered with `addEventListener` as above. No vendor script was executed.
Reinspection evidence `ev_8001813028f6bee0817c439e0e0de99696513f5c36c501b84db8124adaa5ef4a`
(summary view `ev_05bf5ae2c056a848ec98f4d1dd1380cb70336a7d44adb963e4b946dc446f0221`)
parsed 15 JavaScript files without failures. The semantic graph again hit its
node ceiling; the explicit call sites above were inspected directly. These
are static observations, not a device capture or proof of Windows routing.

**Request and reply.** `et.OP_READ=128`, `zP.command=39`, `UG` and
`em.buildCommand/queryCommand` establish WebHID output report `4B` with exactly
three payload bytes `80 27 00` (OP, CMD, zero request payload length).
`Xj` calls `sendReport`, then accepts an input event with the same report ID;
this is not a feature-report protocol. The hidapi frame is
`4B 80 27 00` plus zeros to the runtime-proven output length. No checksum is
present in this request builder. No fixed 17/64/65-byte report size is inferred.
`Sc.PAYLOAD=Lt=3`, `UG` calls the decoder with `Lt`, and `zP.decode` reads
`Yt(reply, Lt+4) !== 0 ? Yt(reply, Lt+5) : 0`. Thus WebHID indices 7 and 8
are the validity gate and raw percentage; hidapi indices are **8 and 9**.
`Yt` reads an unsigned byte (0..255); this reader accepts only **0..100** and
does not clamp or invent a scale. Gate zero or a truncated response yields
no reading, rather than the Hub helper's fallback zero. A valid gate and a
genuine zero percentage remain representable. The ancillary UI snapshot
`chunks/index-B-KWtA3L.js`, `A9/DeviceBattery`, displays this value as percent
and does not pass charging state. No charging field was found in this path;
`charging_known=False` keeps the public value unknown.

The reader additionally requires exact runtime-proven input length, report
ID `4B`, CMD `27` and a declared payload length of at least 6, no larger than
the available report. CMD/LEN use the shared three-byte framing (`Sc`, `Lt`,
`tb.readFirmwareVersion`, `iR`); the user's captured `27 06` now satisfies this
existing conservative correlation guard. This single sample does not prove
every firmware's headers. The
Hub transport itself only correlates report ID, excluding OTA `iR` frames.
No response OP, checksum, charging, voltage or percentage resolution is
assumed. Command `4F` OTA/control replies, other commands and request echoes
cannot become readings under the local guard. A different response header
still fails closed; the maintainer has not repeated the hardware capture.

**Preflight and descriptor boundary.** `jp/F8/N8` wrap async device methods;
`Qp.beforeHook/pingDevice` query `OP_READ/DONGLE_STATUS` (`80 31 00`) and delay
50 ms before checking the returned flag. This is a read-only reachability
guard, with no flash/EQ/initialization write. `UG`'s battery getter directly
calls `queryCommand`; its settle object only waits. The implementation sends
only the battery query and omits even that status read. Static analysis does
not prove a cold receiver answers the standalone battery query. The user
obtained a standalone reply on the reported receiver, without establishing
cold-start or reconnect behavior; silence remains no measurement, with no
fallback initialization or retry.

The task's #126 diagnostic identifies `35D8:0133 "MOONDROP GM01 Pro"` and
includes `FF02:0002`, but does **not** establish its report lengths or prove
that this collection owns `4B`. The Hub's `tf/vg` selects by output report ID
and input capability, not a hard-coded usage. Locally, only `FF02:0002` and
the user-proven `000C:0001` on exact `35D8:0133` are candidates, grouped by
resolved physical receiver. Passive Windows preparsed-data inspection, or
the existing gated raw-descriptor fallback documented under #120 / #127,
must prove input and output `4B` sizes independently before any query handle
opens. Proof-map keys must be decimal string `"75"`; declarations alone do
not authorize I/O. Input must hold at least 10 bytes and
output at least 4, both at most 4096 including ID; `4B` must equal the
collection maximum in each direction. Unknown, inconsistent, non-byte-aligned,
ambiguous, or shorter-than-maximum `4B` descriptors are rejected. Prefer a
proven `FF02:0002`; if it has only `02` and `000C:0001` proves `4B`, select
that battery collection. Multiple proven candidates at the selected priority
are rejected. The original stricter rule for duplicate raw `FF02:0002` paths
also remains: reject even if one proof fails or a valid `000C:0001` exists.
The 3-byte volume collection never opens for a query; its shared usage cannot
borrow the battery collection's proof. Unknown physical parents, other
VID/PIDs and other usages remain ineligible. Raw descriptors with duplicate
top-level usages remain rejected by the unchanged generic parser. Runtime
proof is always required; the user's 64-byte sample is not a hard-coded size.

**Descriptor diagnostics and truncation.** The shared descriptor fallback now
retains a separate `declared_report_sizes` map for the selected collection's
input/output/feature declarations, including declarations that subsequently
fail caps/max-length consistency checks. This map is diagnostic metadata only;
the existing `*_report_sizes` proof maps still authorize I/O. Other collections,
raw descriptor bytes, paths, serials and arbitrary failure text are not exported.
When raw parsing is unavailable, summaries use available caps proofs; `none`
means proven absence and `unknown` means unavailable or invalid metadata.
Summaries contain numeric ID/byte-length pairs (length includes the ID slot),
at most eight per direction, with `+N` for additional declarations. The shared
output/input reader and Rapoo's proof-failure diagnostic also use this formatter.

For example, a **synthetic** descriptor with output `4B/64` and input `4C/64`
produces the complete diagnostic below in the engine JSON and sends no command;
this is not a claim about #127's actual descriptor:

```text
input report 4B length unproven; proof=descriptor; declared=out:4B/64,in:4C/64,feature:none; not opened; nothing sent
```

The reported `proof=descripto` suffix is exactly the existing C# worker's
48-character `ReaderHealth.ErrorCode` limit. `scripts/GenericBattery.cs` is
outside this task's scope and remains unchanged, including its 80-character
feedback-field bound and redaction. The engine retains full diagnostic lines
up to 1024 characters in `health[].diagnostics`; the bounded declarations fit
with their complete reason and safety suffix. For desktop `errorCode` it now
builds a separate summary of at most 48 characters, preserving complete reason
clauses or numeric report declarations and explicitly marking omitted details
with `...`. The example above reaches the existing desktop parser and feedback
formatter as:

```text
moondrop | unavailable | in:4B unproven;declared=out:4B/64,in:4C/64,...
```

The full proof source, remaining declarations and safety suffix are available
in engine JSON, not the compact desktop feedback. The existing 6000-character
issue URL budget can also omit whole health rows with a truncation notice.
Diagnostics do not become provider failures, retry backoff, or snapshot errors.

**Commands never sent.** `et.OP_WRITE=01`: EQ flash save (`01`), offset flash
save (`04`), flash clear (`05`, target ALL=`04`), active EQ (`0F`), PEQ update
(`09`), EQ coefficients (`0A`), DAC offset/global gain (`03`), pre-gain (`23`),
and control-panel writes (ANC `25/33`, gain `26`, LED `28`, prompt tone `2B`,
dual-mic ENC `34`). No generic command API is exposed. OTA command `4F`
(`oR`, `zd/cW/bW/EW`) and its subcommands, including START_OTA `02`,
ENTER_OTA_MODE `03`, BLOCK_RESP `05`, FINISH `08`, REBOOT `09`, CANCEL `0B`
and LINK_MODE `0C`, are never sent. Nor are status, identity, firmware-version,
pairing or wake requests. One battery write is followed by at most 32 reads
within one second; short writes, silence, invalid data and ordinary HID I/O
failure produce no new reading or provider error. Existing engine history
can remain unconfirmed; it is not refreshed as a new observation.

Registration includes server dispatch, the offline ID index, descriptor
discovery, the compatibility catalog and its generated documentation. The
brand-disable registry in `device_pack.py` adds only `moondrop`, preserving
the existing required equality with registered brand readers. Synthetic
tests cover wire bytes, offsets/ranges, guards before opening, no other
commands, deadlines, cleanup, child isolation, history, and fake Windows
descriptor discovery/caching. No hardware, network or vendor script is used.
The reply-path regression rejects synthetic input `4C` and Feature-only `4B`
without opening a query handle. The collection-selection regression reproduces
the user's four-collection layout and 50% reply, one original query frame,
FF02 preference, ambiguity rejection, directional proofs, descriptor fallback,
cache and reader-child isolation. Existing failed-proof, history and sanitized
diagnostic assertions remain. No C# or packaging work is part of this change.
The reported collection/lengths, header and standalone 50% reply are user
evidence only; maintainer hardware acceptance, cold start/reconnect, freshness
while off, charging and sleep/wake remain unverified.

### AULA mice: SC800 Max investigation blocked by collection mismatch

**Not implemented or enrolled (2026-11-06).** The supplied official drivers do
not establish a battery protocol for the `38A6:28E9 "AULA Receiver"` collections
reported in issues #173/#175: `FF02:0001`, `FF70:0071`, `FF80:0001`. The Hub
uses a different collection for that same VID:PID, while the native SC800
package configures different IDs. Do not substitute either protocol onto the
reported collections, infer a report size, or use a generic vendor-page probe.
No new provider, registration, compatibility entry or grade C support claim
was added. This is a stopped investigation, not a completed mouse adaptation.

#### Pinned evidence and conflicting device routes

The task supplied these files as official downloads acquired on 2026-11-06.
Inspection was offline: Python parsed the ASAR header/member offsets and
literal string tables; local Ghidra decompiled the native files. No supplied
EXE, DLL or JavaScript was executed, and no hardware or network was accessed.
Hashes below identify the exact evidence, not every release of these drivers.

| Artifact (relative to `.ai/evidence/aula/`) | SHA256 |
| --- | --- |
| `hub265/resources/app.asar` | `f2c3296c641693c44cecf27053451c43a6994340177a7630bf9e33922ea8ef18` |
| ASAR `dist/assets/index-uuESAaqN.js` | `429762c75f7ca1feca13386f22f9addacd09791d324a9ca126b15ba0fe2a3dd7` |
| ASAR `dist/assets/CmysjeBP.js` | `7acf8d6caffec8110e129d82d7080b757144b2cc3a96996be948d2b4e36ef99b` |
| ASAR `dist/assets/DB8F-XTB.js` | `35d740d77d0f17feee60f33f5cb2506801c679b8fa3261ae07509718ca5e9da2` |
| `sc800/unpacked/app/Mouse.exe` | `5d499ec20b371b6336f0d0d871cb1076bd56c19de14e3f6857d00f56ec4ae971` |
| `sc800/unpacked/app/hiddriver_1.dll` (identical to `_2.dll`) | `f9efbf0630218b3e13e894b132d77ceb16113acef1bc841e25af8ce57eac39f4` |
| `sc800/unpacked/app/hiddriver_4k.dll` (identical to `_8k.dll`) | `ef551819adebd979a52ac07f9a0a70e0d22c8e028f4e27f7bb1eacaea0b05f2f` |

The ASAR has header words `(4, 170128, 170124, 170117)` and member data begins
at byte `170136`. In `index-uuESAaqN.js`, the literal device table at member
byte offset `6879830` contains `pId:0x28e9, vId:0x38a6, wireless:1,
usage:2, usagePage:0xffa8`. `CmysjeBP.js` maps that wireless PID to
`AULA-SC800 Max Mouse`, boot PID `28ED`, and the `hx` SDK; its `getDevices`
also compares VID, PID, product name and collection. The string table was
decoded as data with rotation 131, checking its literal checksum `0xD694E`.

`CmysjeBP.js` imports `bQ` from `DB8F-XTB.js`; that export is `n1t`, wrapping
the Infortech/HX SDK. Its plain string table has 1126 entries, rotation 133,
checksum 582567. The SDK's `we` collection constants independently confirm
usage `2`, usage page `65448` (`FFA8`). These observations do not prove that
the issue reporter has this firmware/collection variant.

In the native package, `Mouse.exe` constructor `00406440` initializes the
backend ID slots to `1D57:1013`, `1D57:FA60`, `1D57:FA65`. Initializer
`0040C5F0` passes them to the respective `Set_VIDPID` exports. The `_1/_2`
filter at `10001D70` requires `000A:0000` for monitoring or `000B:0000` for
Feature I/O. The `_4k/_8k` filter at `10002980` additionally allows
`FF00:0001` for `Open_ReportDevice`. These traced routes do not connect the
native package to the reported `38A6:28E9` vendor collections.

#### Hub protocol facts retained for a corrected follow-up

The HX `queryDeviceInfoCmd` returns `[0x81, 0x00]` (`DevGetInfo`).
`sendCommand` calls WebHID `sendReport(11, new Uint8Array(payload))`: output
report ID `0B`, payload `81 00`. Thus `0B 81 00` is a hidapi **prefix**, not
a proven complete padded report. No fixed report lengths or input report ID
were established. `getDeviceInfo` checks response payload byte 0 equals
`81` and byte 2 equals zero; `getDataSlice` removes the first three bytes.
The remaining data's offsets 13, 14 and 15 hold charging (`==1`), percentage,
and full (`==1`) respectively. These are WebHID payload offsets 16/17/18
(hidapi offsets 17/18/19 only if an input report ID is present). No synthetic
fixture is presented as a captured reply or descriptor.

`connectDevice`/`openHidDevice` open and attach an input listener. The SDK's
`initDevice` subsequently reads device type, receiver lighting configuration,
connection state, device information and further settings. The direct
`getDeviceInfo` path has no initialization write or authentication call in
the traced code, but this does not prove that a cold receiver answers a
standalone query. Handshake necessity and actual reply freshness remain
unverified; copying the full driver initialization would not resolve that.

State-changing HX commands identified in the SDK's `H` table include button
write `84`, configuration `86`, DPI data `88/9B`, pairing `89`, shortcut/macro
writes `8C/8E`, profile/DPI/mode switches `8F/90/91/92`, factory reset `93`,
sensor angle `97`, receiver lighting `99/D1`, axis/calibration `A2` through
`A7`, firmware start/data/finish `C1/C2/C3`, RF band `D3`, and wallpaper `D4`.
This is a bounded list from the HX SDK, not an exhaustive native-driver
command inventory. None is authorized as a battery request; no new commands
are sent by this change.

The first-round AULA investigation left `1D57:FA60` (#239) and `1D57:FA65`
(#242) unenrolled: the brief records
cross-brand reuse (#101/#148/#189), and the traced native filter supplies no
brand/model distinction. Their battery frames, reply parsing and handshake
were not completed after the primary target mismatch was established.
SC580 (#208) still lacks an exact diagnostic identity. A follow-up needs
official evidence matching the target collections and report descriptors,
plus a safe identity gate before considering the shared `1D57` IDs. Runtime
length proof, hardware battery/charging behavior and coexistence with the
official driver remain unverified. Registration and generated compatibility
documentation were intentionally unchanged by that investigation. The
second-round receive-only decision for FA60/FA65 is recorded below; it does
not enable this AULA command path or claim brand identification.

### Shared 1D57:FA60 / FA65 receivers: receive-only battery

**Implemented at grade C (web 2026-11-06; exact legacy IN10 route 2026-11-07; SC650 user prefix 2026-11-10): 只接收，绝不发送。**
`providers/fa6x_passive.py` listens for the INPHIC and reported SC650 battery prefixes with
exact collection, descriptor-length and variant-specific model/event gates. It never calls
`write`, `send_feature_report` or `get_feature_report`, and performs no vendor
initialization. This supersedes the first-round decision to leave the IDs
unenrolled. The tradeoff is deliberate: accepting a matching notification can
still misinterpret a shared receiver's percentage, but sends no speculative
command to it. Shared IDs/model bytes do not establish a brand-independent
contract or globally unique model identity. Cards therefore use the neutral
names `2.4G 无线鼠标（1D57:FA60）` / `2.4G 无线鼠标（1D57:FA65）`, `kind="mouse"`,
and always unknown charging. No real hardware validation is claimed.

The original **web table's per-PID listener and model values** remain unchanged:

| VID:PID | Unique input collection | Accepted model bytes (hex) |
| --- | --- | --- |
| `1D57:FA60` | `000A:0000` | `07 76 77 78 79 E8` |
| `1D57:FA65` | `FF00:0001` | `71 76 77 78 79 90` |

For these web routes, a proven USB parent and a unique matching collection
are required. Topology inspects only
Input descriptor metadata; the input handle is not opened unless Input `03`
has a proven byte-array length in `5..4096`. Each received report must match
that length exactly and begin `03 <allowed-model> 40/41 <state> <percentage>`.
Only `1..100` is displayed: zero, out-of-range values, other IDs/events/models
and short/overlong reports are ignored. State does not change the percentage
or charging status. There is no assumed five-byte total length or checksum.

Issue [#490](https://github.com/wushuai0802/myfinder-device-battery/issues/490)
adds a separate C-level candidate for a user-reported AULA SC650 on exactly
`1D57:FA60 / 000A:0000`: `03 8E 40 01 5B` (91%, 2026-11-05) and
`03 8E 40 01 31` (49%, 2026-11-09). These are user-supplied samples, not
official software acceptance or this repository's hardware verification. The
reported local `aula_sc650` reader is the user's own branch, not an existing
adapter here. Only model `8E` on FA60 is added, with event **exactly `40` and
byte 3 exactly `01`**; `41`, other states and FA65/8E remain rejected. The
five bytes are a prefix: runtime Input `03` proof and exact received length
still apply. The two samples do not establish support for every SC650,
other shared receivers or charging; neutral names and unknown charging remain.

SC650 #490 additionally reports the no-Report-ID descriptor
`05 0A 09 00 A1 01 75 08 95 04 81 03 C0` and the measured five-byte frame
`03 8E 40 01 29` (41%): only a unique `FA60 / 000A:0000` collection with
`input_report_length=5`, exactly `input_report_sizes={"0":5}` and
`input_report_proof="descriptor"` enables this separate receive-only route,
which accepts only exact five-byte `03 8E 40 01 <1..100>` and
`03 95 40 01 <1..100>` frames; grade C, pending this project's real hardware
verification（待实机验证）. A contributor capture on Windows 11 with an Inphic
IN9 PRO (`1D57:FA60`, `Inphic 2.4G Receiver`, `MI_02&Col03`, `000A:0000`)
confirmed the exact same unnumbered descriptor
`05 0A 09 00 A1 01 75 08 95 04 81 03 C0` (`{"0": 5}`) and passive notifications
`03 95 40 01 59` (89%) emitted every ~2.0 s (corroborating the native `INPHIC.exe`
model `95` / event `40` branch documented below). Event `41`, states other than
`01`, zero/out-of-range percentages, numbered web fallback and `FA65` remain
rejected; card name stays neutral and charging stays unknown.

For exactly `1D57:FA60 / 000A:0000`, topology first tries the existing
`byte_report_sizes` caps proof. Only when that Input proof is missing may the
existing strict raw Report Descriptor fallback call hidapi's optional
`get_report_descriptor` as read-only metadata, then close its metadata handle.
It parses the entire descriptor and requires the matching collection, all
Input/Output/Feature maxima and any existing proof to agree. Truncation,
duplicate top-level collections, report IDs shared across collections and
caps contradictions remain rejected. Complete proof is cached normally;
failed proof is retried without caching a complete entry. This adds no
Feature/Output, initialization, pairing or firmware command. The same strict
fallback now also covers the existing FA65 routes described below, not other
identities or collections; native exclusions stay unchanged.

The user's failed `HidD_GetPhysicalDescriptor` reads a **Physical Descriptor**,
not a **HID Report Descriptor**; it does not prove the latter is unavailable.
If the real Report Descriptor is also unavailable or invalid, black-box
collections remain refused with `input report 03 length unproven`, a fixed
proof/declared-size summary and `not opened`.
There is no maximum-only assumption or opt-in bypass. Fake DLL/getter/listener
fixtures verify the boundary, not actual descriptor availability, notification
frequency, cold start, sleep/wake or official-driver coexistence on hardware.

The added **legacy FA65 IN10** route requires one proven physical USB parent
shared by exactly one `1D57:FA65 / FF00:0001` communication companion and one
`1D57:FA65 / 000A:0000` status collection. Both `release_number` values must
be real integers in `0..65535` with low byte `16` (hex), and both paths must
be valid and distinct. The communication companion is topology metadata only:
the provider never opens or reads it. Only the status collection is opened,
after the same Input `03` byte-array and exact report-length proof. New
topology proof is limited to this exact status identity and release, with no
Output/Feature report I/O. Native ATK exclusions and descriptor cache semantics
are unchanged.

Issues #264 / #356 / #470 (latest feedback: 1.3.11-beta.4) show IN10
`1D57:FA65` receivers stopped at `input report 03 length unproven`, before
opening the listener. If HidP per-report Input proof is missing, topology now
tries the existing strict raw Report Descriptor fallback for `FF00:0001` and
for `000A:0000` only under the existing release-low-byte `16` gate. Proven
HidP caps are never replaced. Missing Input `03`, fewer than five bytes,
collection/maxima mismatches or unavailable descriptors still cannot open a
listener. A valid descriptor lacking a usable Input `03` is not itself a
descriptor parser error. Diagnostics now retain known proof/failure codes and
numeric declared lengths in JSON; health uses the existing at-most-48-character
compression and fixed-vocabulary whitelist. No arbitrary device text is echoed.
We still have no real descriptor from these FA65 receivers: this is a grade-C
candidate, awaiting new user diagnostics, not a confirmed IN10 fix.

Legacy reports must begin `03 93 40 <state> <percent>`, match the proven length
exactly and contain `1..100` percent. States `02` and `03` are discarded: the
native UI synthesizes 100% or a charging animation for them. Other events
(including `41`), other models (including `95` and the web models), zero and
out-of-range percentages are ignored. Charging stays unknown. A valid
release-`16` marker on either the FA65 status collection or communication
companion selects the strict legacy route; ambiguity or failed
peer/release/path/report proof rejects it without trying the web input instead.
Without a valid release-`16` marker on either side, the web selection remains
unchanged and ignores any extra `000A:0000` collection, including one with
release `18`, missing release or invalid release. No native FA60 models or
`1D57:FA93` route are enabled.

Issue #264 reports that official INPHIC HUB 1.0.1.24 displays IN10 battery;
#356 reports an IN10 `FA65` with `000A:0000` and `FF00:0001`, and a separate
IN10 `FA93` identity. Neither report establishes a successful read by this
project. The added route remains C, pending real hardware verification; its
name stays neutral and no confirmed fix is claimed.

As with Rapoo, handles remain open between refreshes so input can queue. The
first poll listens for up to 1500 ms / 32 non-battery reports; after a valid
report, and on subsequent polls, it drains with 1 ms reads, bounded to 256
reads and the same 1500 ms deadline per poll, retaining the newest valid value.
Silence returns no first reading and no error; existing history keeps its
original measurement time with unknown connection/charging and
`no_measurement` health. Descriptor/parent uncertainty retains history but
closes the input handle; receiver removal clears history. A changed protocol
variant, status/companion identity or report proof reopens the handle only
after revalidation. Fixed allow-listed diagnostic reasons reach child JSON
and reader health; their compact summaries fit 48 characters, clear on a new
measurement and never populate actual errors/failure counts/backoff. Paths,
serials, products, packets and exception text are excluded from this channel.
No fallback writes
or feature fetches are available.

#### Evidence identity and comparison

Paths below are relative to `.ai/evidence/`. Only local static inspection was
performed: byte hashes, literal JavaScript parsing and Ghidra 12.1.4 native
decompilation. No supplied EXE, DLL or JS was executed; no hardware or network
was accessed. REA's JavaScript call failed with `Transport closed`, so no REA
Evidence ID is claimed. Native analysis used the installed local Ghidra with
its project, settings, cache and output under this worktree's ignored `tmp/`.
Native addresses below are virtual addresses in the named artifact; web offsets
are zero-based UTF-8 byte offsets in the original file.

For the 2026-11-07 extension, the executor independently rechecked the copied
`.ai/evidence/inphic-legacy/INPHIC.exe` hash and the retained Ghidra text
`.ai/evidence/inphic-legacy/inphic-exe.txt` (SHA256
`5e1936ee6d2856136422a037206e64a1df495ce214589f8397495d6ab058c2a1`).
The EXE matches the digest below; neither importing nor executing it was
needed. These are observations from an existing decompilation, not original
vendor source or a hardware capture. The original acquisition notes and
other artifact digests below are historical, not new inspections in this turn.

| Artifact | SHA256 |
| --- | --- |
| `inphic/unpacked/app/INPHIC.exe` | `349d4ecff5dcaad606ce89e36d0124a70d9bdb877a2a71e81d54403594788a8d` |
| Every `inphic/unpacked/app/hiddriver_1.dll` through `_10.dll` | `f9efbf0630218b3e13e894b132d77ceb16113acef1bc841e25af8ce57eac39f4` |
| `inphic/unpacked/app/hidapi.dll` | `f4e23fe7182822b57305a8aee056a38e875c047e0785e598c1cfd2c1ab7a92bd` |
| `inphic/unpacked/app/Data/CONFIG.ini` | `170b124b47a6129db3cf73ede63513459d2f5b601d09fd236e791220a01fb1c4` |
| `inphic/web/js/page-fdff76e9871af3c5.js` | `4737cf6d5487da0521a5221389323a67e6cb8841a4b6fa58114563d4dfabd482` |
| `inphic/web/js/webpack-8090df2a20b3dcef.js` | `691f28708a566f6e2013831036db8f41a8859bbc6ba7b784ec82e6c534cb448c` |
| `inphic/web/js/560-f95779da4a40a4b6.js` | `c0ae2b7ba7957aac2708af752d8a25d8d8637ff17223c82af7ea6b8ea3d8ecaf` |

All ten INPHIC hiddriver files are byte-identical to AULA SC800 `_1/_2.dll`;
both packages' `hidapi.dll` files are also identical. AULA `_4k/_8k.dll` has the
different digest recorded in the preceding section. `CONFIG.ini` contains only
`lanId`, `Startup`, `Feedback` and `LowPower`; it supplies no protocol or model
allow-list. Similar package layout is not evidence that all backend routes are
interchangeable.

The shared DLL's `10001D70` filters `000A:0000` for monitoring and `000B:0000`
for Feature I/O, with VID/PID supplied by `Set_VIDPID` (`10002370`).
`GetFeature`/`SetFeature` (`10001F20`/`10002340`) are generic wrappers, not
battery getters. Monitor worker `10001A70` reads the descriptor's input buffer,
requires first byte `03`, and posts bytes 1..2 and 3..4 as two little-endian
words. It does not identify the brand or establish a five-byte report length.

#### Collections and passive battery formats

INPHIC.exe has additional hidapi routes beyond that shared DLL:

| Native entry | Identity / communication collection | Status collection and parser |
| --- | --- | --- |
| `00412E70` | `1D57:FA60`, `000B:0000` | `000A:0000`; reader `004133B0`, dispatch `00413900` |
| `004140D0` | `1D57:FA65`, `FF00:0001`, low byte of hidapi `release_number` = `16` | `000A:0000`; reader `00414620`, dispatch `00414B70` |
| `004156E0` | `1D57:FA65`, `FF01:0002`, release low byte = `18` | `FF00:0001`, also release low byte = `18`; reader `00415C50`, dispatch `004161A0` |

The native dispatchers require Input report ID `03`. Their battery prefix is
`03 <model> <event> <charge-state> <percentage>`. This is a **prefix**, not a
descriptor or an assertion that every report is exactly five bytes. The hidapi
readers allocate 100 bytes; that allocation is not a report length either.
Model selection initially tests event bit `40`, then uses a fixed model table;
the downstream handlers make the more specific event checks below.

The legacy text at lines 26421 onward confirms `004140D0`'s enumeration and
communication release gate. Its status open has no matching release check;
this project deliberately requires it on both sides. `00414620` (line 26597)
only `hid_read`s the status handle and associates normalized paths to the
communication companion; model `93` selects index 2. `00414B70` (line 26878)
requires report `03` and packs model/event and state/percent into separate
words before dispatching index 2 to `00460380` (line 84649). That handler
requires model `93` and event exactly `40`; state `02` forces a 100% display,
state `03` starts the charging animation, and only the remaining states use
byte 4 when it is `1..100`. The receive-only parser follows that last branch
and never applies the web `40/41` normalization to legacy notifications.

Examples traced through native constructors and battery handlers:

| Model branch | Event and percentage | Charging/display behavior |
| --- | --- | --- |
| IN9 PRO, model `95`, constructor `00438060` | `0043ACC0`: event `40`, byte 4 accepted in `0..100`; FA65 handlers `0043B220` / `0043FA50` accept `1..100` | FA65 state `02` displays 100; state `03` starts charging animation; other states use the percentage. Some FA60 branches also depend on wired/connection state. |
| IN10, model `93`, constructor `0045D1B0` | `00460380`: event exactly `40`, byte 4 in `1..100` only outside states `02` / `03` | Constructor at text line 82717 also lists `FA93`, which establishes model association but does not enable that separate PID here. `02` synthesizes 100%; `03` animates charging; neither is used as a measurement. |
| IN10 PRO, model `71`, constructor `0049CCD0` | `0049F120`: event `41`, byte 4 in `0..100`; FA65 handlers `0049F680` / `004A31B0` accept `1..100` | Corresponding FA65 `02` / `03` display handling as above. |
| AULA SC800, model `13` | `Mouse.exe` `00411460` / `00411A20`: packed model/event `4013`, percentage from the high byte of the data word | `00411460` uses `1F` for full and `11` for charging; `00411A20` uses `02` / `03`. The former is reached from `00410FB0` / `00411120`, the latter from `004112E0`. |

The AULA executable identity is pinned in the preceding section. Its two
charging encodings are direct counterevidence to one undifferentiated parser
for shared FA6x IDs. These SC800 findings do not establish the SC650/SC680
variants named in the task. Likewise, native IN10 uses model `93`, whereas
the newer web table has IN10 `78`; the model namespace is version-specific.

In the web `page` bundle, product table `k=JSON.parse` (byte `2501`) selects:

| PID | Communication / listener | Mapped model bytes (hex) |
| --- | --- | --- |
| `FA60` | `000B:0000` Feature / `000A:0000` Input | `76/79` ZHEN, `78` IN10, `77` IN9 PRO V2, `07/E8` X11 SE |
| `FA65` | `FF01:0002` Output / `FF00:0001` Input | `71` IN10 Pro, `90` IN9 Ultra, `76/79` ZHEN, `78` IN10, `77` IN9 PRO V2 |

`eM` (byte `38544`) listens to WebHID input events. `tL` (`179909`) interprets
data as `[model,event,charge,percent,...]`, normalizes event `41` to `40`,
and tolerates an additional leading `03`/`04` in the **payload**.
`setupReportListener` (`192373`, battery branch `194151`) maps charge `02`
or `03` to true. UI case `64` (`246741`) accepts percentages `0..100`.
That parser is shared by this web product table, not established for every
brand using these receiver IDs. It differs from the native full/animation
handling; neither fabricated 100 nor an animated value is a fresh measurement.
WebHID `event.data` excludes the transport report ID, and this listener does
not validate `event.reportId`. Do not infer Input `04`, a fixed report length,
or a checksum from its permissive payload parser. No battery checksum check
was found in these specific native/web notification handlers.

#### Identity, requests and handshake boundary

No active battery/charging request was recovered from the inspected FA6x
paths; battery values arrive through passive input notifications. Native
enumeration starts input readers, and web `scanAuthorizedDevices` (`185588`)
opens endpoints and installs listeners before identification. No mandatory
battery-enable write or challenge was found in those discovery paths.
Whether an actual receiver sends fresh battery data without vendor setup,
after cold start, while idle, or after sleep remains unverified.

Web `matchProductByDeviceId` (`196513`) first matches VID/PID/model and then
falls back to model byte alone. It has no independent brand authentication.
The permissive status parser also accepts event `50`, and generic command ACKs
in `webhid_send_report` (`34732`) start `71 50 <status> <command>`: that `71`
must not automatically identify an IN10 Pro. Communication input is also fed
to the observer. This discovery logic cannot be copied as a reliable gate.

The connection handler `ef` (`257233`) subsequently reads version/settings;
`loadMouseData` (`223224`) explicitly skips onboard reads for IN10/ZHEN
wireless paths and uses local cached settings. `A0 0B 08 00 00 00 00 00`
belongs to configuration/version reading, not a proven battery or brand query.
Do not turn any of these operations into speculative battery initialization.

#### State-changing commands excluded from any future battery reader

The following settings commands are in the web `page` bundle. Its direct
Feature transport uses the first byte as report ID and sends the remaining
bytes as payload, padded when descriptor information is available. Its 8K
Output transport instead wraps the settings command as described below.
Neither route is a battery request. No command was sent during this investigation.

| Command | Observed writer and UTF-8 byte anchor |
| --- | --- |
| `04` | DPI/sensor settings, `setDpiData` at `55540` |
| `05` | Lighting/sleep settings, `setLightConfig1` at `53179` |
| `06` | Polling-rate setting at `55328` |
| `07` | Movement/wake configuration at `61884`, also IN10 `setWakeConfig` |
| `08` | Button remapping, `setMouseKeys` at `51017` |
| `09` | Macro data, `sendMacroData` at `59200` and its chunk sender |
| `0A` | Vibration level at `62052` |
| `0B` | Countdown reminder at `62652`, frame `0B 08 01 00 00 00 00 00`; distinct from `A0 0B` |
| `0C` | Active profile, `0C 0A slot ~slot ...` at `59008` |
| `0D` | OLED writes and the `clearAllMacros` sequence at `62201`; OLED builder module 1860 at `1030960` |

`restoreFactorySettings` (`57500`) combines settings writes.
`buildChunk8K` (`42683`) wraps inner commands with `04 <5+inner-length>
<chunk-index> <inner-data> <sum-high> <sum-low>` and zero padding in a
64-byte application array; `webhid_write_8k` (`35431`) passes it to `hid_write`,
which sends Output report ID `04` with the remaining 63 bytes as payload.
That application array is not a hardware descriptor length proof.
The separate wired-mouse OTA path uses Feature IDs `B1/B2/B3` for start/data/
reset (`cE` / `cR` at `865043`, `cU.sendFeature` at `868432`), not inner 8K
commands. Its `usbIds.filter(e=>"mouse"===e.kind)` at `877790` explicitly
excludes the FA65 entry marked `dongle`. These are forbidden OTA operations,
not established FA60/FA65 firmware commands. Do not borrow either route for
a battery poll. Exact pairing commands were not established;
no generic sender, reset, pairing, firmware, settings, wake or retry fallback
is implemented.

#### Missing web chunks and remaining work

All four runtime-named chunks absent from the supplied 13 scripts are locale
resources. Module `471` at the start of `560-f95779da4a40a4b6.js` maps them;
webpack `l.u` (byte `1441`) and `l.p` (`3126`) give the filename/base rule:
`https://hubbeta.inphic.cn/_next/static/chunks/<id>.<hash>.js`.

| Missing filename | Declared resource |
| --- | --- |
| `234.346fe9d1a0ad8c60.js` | `./cn/common.json` |
| `821.486b679d596a236f.js` | `./cn/landing.json` |
| `249.d30f1455bfccc163.js` | `./en/common.json` |
| `35.099700917d28f3e1.js` | `./en/landing.json` |

These locale files were not downloaded and are not needed by the receive-only
parser. Protocol/identity gaps remain: cross-brand meaning, notification
frequency, fresh reports after cold start without vendor setup, sleep/wake,
charging transitions and coexistence with the official driver are unverified.
The web model allow-list is a format gate, not a proven global identity.
Runtime descriptors must prove Input `03` before opening the listener; the
historical five-byte prefixes and 100-byte read buffers are not length proof.
Unprovable descriptor shapes fail closed. Future hardware validation needs
full descriptors and passive samples with independently known percentages.
Synthetic tests now cover parsing, model/collection/length rejection,
receive-only AST checks, persistent handles, latest queued values, silent
history and descriptor-only topology discovery. No supplied evidence code was
executed and no hardware or network was accessed for this implementation.

### CHERRY MX 2.0S WL Pro (046A:01E0 / 01DE)

Independent battery-only implementation based on protocol facts from
`zcmk123/cherry-battery-state@af82d4d98cbad872a586302ba44e6a6b75ba65f4`
and contributor [#482](https://github.com/wushuai0802/myfinder-device-battery/issues/482),
not copied upstream application code. The supervisor's contents-API check found
an MIT License declaration in that commit's README and no standalone root
LICENSE. This is not a complete copyright/permission-text verification.

Only USB `046A:01E0` (`MX 2.0S Pro Dongle`) and `046A:01DE`
(`MX 2.0S WL Pro`), MI_01, FF1C:0092, one eligible collection per proven
physical parent. Each direction must enumerate all button/value caps and prove
only ID 04 with collection maximum 64 bytes. Discovery is metadata-only,
access 0, with failed proof uncached and no new raw-descriptor fallback.
The single request is `04 20 00 1A 06` plus 59 zeros; the 64-byte reply must
have that five-byte prefix, byte7=0, byte8=1..100 and byte9=0/1
(not charging/charging). Echoes, zero and unknown enums produce no new reading.
No handshake, settings, pairing, firmware or DPI operations are included.

Grade C: #482's contributor reported 55% unplugged, 58% charging, 63% wired,
and later 59% matching the official UI. Earlier 60–61% versus official 64%
after a connection change leaves a transient 3–4 percentage-point discrepancy
of unknown cause; the screenshots are not simultaneous. These are contributor
comparisons, not maintainer hardware acceptance or complete raw captures.
Synthetic tests pad reported prefixes with zero tails and do not inherit the
contributor's historical test counts or build claims.

Zero/low battery, full-charge termination, sleep, cold start/reconnect,
firmware differences, official-driver coexistence, multiple keyboards and
simultaneous transports remain unverified. There is no transaction/sample-time
proof to distinguish otherwise valid stale frames. Existing query/round/slot
budgets and history expiry remain unchanged; silence retains old confirmation
times and clears charging knowledge. Independent parents remain separate even
at similar percentages. BLE `0687:01DE` stays on existing Windows system
properties with unknown charging, no private query, new GATT probe or name-based
USB/BLE merging. Keyboard activity hooks and global polling-clock changes are
excluded. Details: `docs/cherry-mx2-pro.md`.

### Lingbao M1 Pro (088D:052F)

Independent project implementation from contributor evidence in this repository's
[#171](https://github.com/wushuai0802/myfinder-device-battery/issues/171), with related
request [#95](https://github.com/wushuai0802/myfinder-device-battery/issues/95).
Neither issue is a HaloBattery protocol reference. No vendor application code is
copied. Grade C: contributor captures and observations, not maintainer hardware
acceptance.

Only `088D:052F`, exact product name `Wireless-Receiver`, MI_01 and a unique
FF00:0001 collection within a proven USB parent. Nonempty path/parent and no
collection fallback are mandatory. Discovery uses access 0, the existing complete
`byte_report_sizes` caps proof for Feature (report type 2), and fixed-usage arrays
only within that exact gate. Maximum 33 plus the sole map `{"15":33}` are required;
unknown/partial/failed/mismatching proofs stay uncached. The raw HID Report
Descriptor is missing; a maximum alone never authorizes a query or a fallback.

Each eligible query performs only one `get_feature_report(0x0F, 33)` and closes
in finally. No SET_FEATURE, Output, initialization, configuration, pairing,
firmware or DPI operation. Replies must be exactly 33 integer bytes, report ID
0F, bytes7..10=`M536`, bytes13..14=`LX`; bools and out-of-range bytes are refused.
No unproven header constants or byte21 semantics are imposed.

The two complete contributor frames both carry byte18/19=`41/00` (65%, flag0),
differing only at byte4. Separately, the contributor's table reports wireless
65→68→66 and frozen 100 when charging flag1. The latter scenarios in tests are
synthetic mutations, not full captures. First candidate accepts flag0 and 1..100
only; flag1, including 100, yields no new reading with the fixed charging
placeholder reason. Unknown flags and zero are refused. Charging and mouse RF
connection remain unknown, and rejected reads cannot refresh history timestamps.

The original Device Descriptor has zero-based offsets14/15/16=`01/02/00`,
consistent with no serial number; the contributor's field table mixed offsets.
Configuration A0 has remote-wakeup bit5 set despite the accompanying wording.
These corrections do not replace or invalidate the Feature bytes.

RF freshness/receiver caching, sleep/off behavior, cold start/reconnect, official
software coexistence, firmware variants and actual device sample time remain
unverified. Existing schema timestamps for accepted replies are host query
evidence, not device measurement-clock or RF-online proof. Fixed diagnostics
reach child/manager/compact health without adding real errors/backoff. Independent
parents stay separate; pack disable rules block manager and child queries. No
downloadable private profile is added. Complete literal frames, synthetic-test
distinctions and acceptance limits: `docs/lingbao-m1pro.md`.

### ROG OMNI and SPEEDNOVA 8K mouse candidates (0B05:1ACE / 0B05:1AD0)

Independent grade-C candidate, pending hardware validation. Protocol facts:
`seerge/g-helper@0bda6b55317f67c0ad68f3b5366a0e12a9096c53` (GPL-3.0),
`Mouse/AsusMouse.cs` and the OMNI mouse model definitions, recorded in
[`docs/rog-omni-ghelper.md`](../docs/rog-omni-ghelper.md), section 2.2.
No upstream implementation is copied. The existing `asus.py` is unchanged.

SPEEDNOVA 8K (`0B05:1AD0`) uses the same mouse battery exchange.
G-Helper's `Mouse/Models/HarpeIIAce.cs` pins interface 2, collection 03,
report `03`, and the inherited 64-byte report size.
[HaloBattery PR #364](https://github.com/HeyOkay/HaloBattery/pull/364)
records a Harpe II Ace receiver reply on Windows 11 with byte 5 equal to
`0x35` (53%) and byte 10 equal to zero for discharging. The pinned
HaloBattery implementation `73e229cbee2e97fad659fcd96c78afdfa78488fb`
corroborates the route. MyFinder reports a receiver mouse card. This
candidate covers the mouse's battery and charging over 2.4 GHz.

Before a query handle opens, require exact VID:PID `0B05:1ACE` or `0B05:1AD0`, interface 2
and path `MI_02&Col03`, exact collection `FF01:0001`, a proven USB parent,
and exactly one target route within that parent (count before report proof).
Access-0 discovery uses the existing complete byte-array caps mechanism to
prove Input and Output ID `03`, each 64 bytes including ID. A maximum alone,
an incomplete map or ambiguity cannot authorize I/O. Other proven report IDs
do not substitute for `03/64`; no looser proof or raw-descriptor handle
fallback is added. FF00, FF02, FFC0, 0059 and other interfaces/collections are
not fallback routes. Unproven/incompatible target reports stay uncached.

Each poll per physical receiver sends only `03 12 07` plus 61 zeros (64 bytes),
once, then at most four `read(64, 300)` calls; timeout stops the poll with no
resend or drain. Skip other reports; only a 64-byte `03 12 07` echo yields
byte `[5]` in `1..100` and charging `[10] > 0`. Target-ID `FF AA`, `[1..3]`
all zero, battery zero (including charging), or battery above 100 yields no
new reading, never 0%. All diagnostics are fixed and sanitized. Existing
child/round budgets, failure backoff and historical timestamps are retained.
Independent USB parents remain separate cards even with the same name/level.

Task scope deliberately differs from the analysis document's proposed
three-channel discovery: no `01 A0` pairing-table query, `03 7D` Booster query,
or any other command. There is no downstream-model identification; the name
is always `ROG OMNI 接收器（鼠标）`, kind mouse. Only mouse; keyboards through
OMNI are not covered. The analysis's one-read suggestion is replaced by this
task's four-read cap without retrying the request.

Underlying Input/Output versus wrapped Feature transport, actual per-path
descriptors, cold-start independent queries without full initialization,
sleep/off/unpaired raw replies, RF/sample freshness and official-software
coexistence remain unconfirmed. Host acceptance times are not a device sample
clock. Keyboard routing, model-dependent battery offsets and pairing-table
semantics remain outside this candidate. Offline synthetic fixtures do not
constitute hardware acceptance. Full evidence limits are in the linked analysis.

### ZhuAudio ZG4 (3654:5055)

Independent grade-C, read-only candidate based on official Z HUB static
protocol facts and #459's raw descriptor. Official reference:
<https://drive.zhuaudio.cn/web/main.dart.js>, SHA256
`04bee7a730669e758dd3e01df12e1823c18f262b2be4df43879595b6413bab3d`.
Source anchors `cxF/cxE/cxD`, `bP2/cvR/cvQ`, `aaX.bnv/bmb/a7I`,
`afq.bGW`, `pw`, `lU.JQ/b29/b3O` and `c_m` were reread as inert text;
no vendor code or device probe was executed. No vendor JS is bundled or copied
as application code. This supersedes the unstarted FF02/CD selection proposal.

Only `3654:5055`, full product name `ZhuAudio ZG4`, MI04 / `FF05:0001`,
with a unique exact FF05 collection on a proven parent, may query. Runtime
byte-array caps must prove precisely Input `CE/64` and Output `CD/64`,
including the Windows ID slot. #459's descriptor binds these different IDs;
the other two FF02 collections (unnumbered/64 data and C0/63 data) are never
protocol-opened or used as fallbacks. Fixed-Usage Data,Array caps opt-in is
limited to that exact VID/PID/FF05; shared parsers, native exclusions and cache
semantics are unchanged. Failed APIs/partial counts are uncached and retried
by existing discovery. No new raw-descriptor I/O fallback is added.

The only requests are zero-parameter dongle `02` (`CD 07 AA 5A CC 80 51 01 02`
plus 55 zeros; ARC-shaped CRC16 initial zero/poly A001), followed only on a
CRC-proven online state by `FE` property `07` (`CD EE 80 00 06 00 FF seq 02 FE 07 AA`
plus 52 zeros). Complete matching-seq `FF ... AA` replies, direct or assembled
from strict EE/EA fragments, accept cmd `07` or `FE/07`, value length at least
three, low-seven-bit level 1..100 and bit7 charging. Unknown trailing value
bytes are not interpreted. ACKs are received only; there is no added host ACK,
arbitrary command passthrough, Feature, setting, reset, pairing or OTA path.

**Hardware replies (#459, 2026-11-10, listen-only while Z HUB showed 50%, not charging;
`.ai/evidence/zhub-desktop/issue-459-20261110/zg4_frames.log`).** The opcode-02 online state arrives as
`CE 09 AA CC 00 02 C0 A0 02 01` plus zeros: the leading byte is 7 + length while the CRC covers exactly
the `length` opcode + payload bytes. Before 1.3.11-beta.3 the parser required prefix = 6 + length, rejected
this frame and never sent FE (`ZG4 no valid reply within limits`, #393/#457/#459/#538). A prefix, when
present, must now be 7 + length. The battery reply `CE EA 80 00 08 00 FF seq 04 07 32 00 00 AA` matches the
existing single-fragment EA + cmd `07` parsing (50%). The capture is receive-only: both request frames are
still backed only by the official web source, and no end-to-end read by this app is confirmed yet.

Both phases share a two-second/32-read deadline and a 1024-byte assembly bound.
Short writes/errors end the current query without an immediate retry. The
per-call pending guard is always released in finally; status-only failures have
no FF transaction and consume no sequence. Reserve a per-parent 8-bit sequence
only when preparing to attempt FE, before its write. An incomplete FE attempt
(including short write, exception, timeout, ACK-only or incomplete battery frame)
retires that sequence for this instance. Later polls may use a different free
sequence; late retired-seq battery/ACK frames neither measure nor free it.
No drain, reopen, silence or temporary inventory absence cancels reservations.
Only a complete current-seq valid battery reply releases its reservation.
Successful sequences may wrap 1..255,0,1; only all 256 unresolved FE sequences
block further opens, with `ZG4 all 256 FE sequences unresolved` diagnostics.
Successful reads have no 256-attempt limit. Old duplicate frames after a
successful wrap remain indistinguishable by sequence alone. Worker
reconstruction/instance or cache eviction/cold start can lose this local state;
matching seq cannot prove device sample age or lifetime reply ownership, and
cross-session freshness/coexistence remain unverified. Global worker/poll
budgets and Bluetooth timing are unchanged. Finally-close behavior, fixed
<=48-character diagnostics, manager/child pack disables and separate same-name
cards across independent parents use existing engine boundaries.

No valid battery frame preserves history without renewing confirmation or
measurement times and clears charging knowledge. The official UI can retain
old batteryInfo; 100% is not proof of a fresh round. The user's idle eight-second
silence is not proof that unsolicited reports never occur. All test replies are
synthetic, not hardware captures. No actual target replies, firmware seq echo,
charging/sleep/cold-start/reconnect or official-software coexistence were
validated. Sources, exact byte/line anchors, descriptor attachment hash and
remaining hardware acceptance are recorded in `docs/zhuaudio-zg4.md`.

### Logitech (more HID++ 2.0 devices and G-series headsets)

**Connection:** Lightspeed, Unifying or Bolt receiver

The provider reads HID++ 2.0 generically from the receiver's `ff00` vendor collections (slots 1-6), so most other HID++ 2.0 mice and keyboards on a Lightspeed, Unifying or Bolt receiver should answer the same `0x1004` unified battery request. The G-series headsets - G533, G535, G633, G635, G733, G933, G935, G PRO, G PRO X - are in the headset pid table and use feature `0x1F20` (the G535 on its consumer collection). Only the models listed in the support table above are confirmed so far.

Devices with no feature table at all (the older HID++ 1.0 generation) are read through the old battery registers instead: a short report `10 <slot> 81 <register>` on the short collection reads register `0x0D` (a percentage with a charging status - `30` discharging, `50` recharging, `90` full) or register `0x07` (a discrete level - 7 full, 5 good, 3 low, 1 critical - beside a charging byte), the same registers and order Solaar uses. This was added for the M710 keyboard of the MK710 wireless desktop ([#159](https://github.com/HeyOkay/HaloBattery/issues/159)), built from Solaar's implementation; **confirmed on hardware** in the reporter's test-build run - the icon shows the keyboard's coarse level.

### VGN ryMs Dragonfly 3 Pro Max (391D:1A04)

The [contributor's PR #717](https://github.com/wushuai0802/myfinder-device-battery/pull/717)
traces VGN HUB's ryMs receiver battery command and records 92% and 91% on
the 2.4 GHz receiver against 92% in VGN HUB. The MyFinder candidate is grade C.

The contributor-tested route is `391D:1A04`, collection `FFFF:0002`, with a proven
physical parent, one candidate collection and exactly one unnumbered
65-byte Feature report including the Windows ID slot. The vendor's
index-ZngoA_qG.js also maps five 2.4 GHz receivers to the same ryMs driver:
391D:1A08 (Y2 V2 Pro Max), 1A13 (F1 V2 Pro Max), 1A25 (3 Ultra),
1A2B (F1 V5 Ultra) and 1A41 (F2 V2 Ultra). Those five additionally
require MI_01&Col01 and remain C based on source and offline evidence.
The eligible receivers send one 64-byte
payload that starts with `F7 00 00 00 00 00 00 08`, preceded by the ID slot,
then read back Feature ID 0. The reply starts with ID 0 and payload byte 0
equal to zero. Payload byte 2 is battery percent and byte 4 flags sleep.
All-zero and wrong-length replies yield no reading. Charging is unknown.

### DELUX M900 Ultra GH8K receiver (3554:FB26)

[Contributor PR #453](https://github.com/wushuai0802/myfinder-device-battery/pull/453)
includes GH8K hardware replies at 90% and a user retest at 85%. MyFinder retains grade C.
The reading is confined to `3554:FB26`, `FF02:0002` and proven, sole input
and output ID `08`, each 17 bytes, with a known USB parent and one candidate.
The existing bounded exchange sends `08 04` once with checksum `49` after
the zero arguments. The decoder validates the reply command, status, checksum
and voltage before accepting the percentage at byte 6. Charging is unknown.

## VGN shared 3554:FB3E 2.4 GHz receiver

Reports from two owners identify the same CompX receiver under two retail mouse names.
Both describe interface 1, FF02:0002 and the report 08 battery query. The Y2 Pro report
includes 17-byte input and output reports and two distinct checksum-valid replies at
40%. The F2 Pro Max report includes a 90% reply and a later reading of 85%.
Only the 90% and 40% raw frames are available for replay. Keep the receiver name
generic, treat charging as unknown, and require live per-report proof and one
resolved USB parent. The wired 3554:FB3D identity is outside this candidate.
Project verification grade C. Sleep transitions and concurrent use of VGN HUB
on the released MyFinder reader still require hardware feedback.

[Issue 733](https://github.com/wushuai0802/myfinder-device-battery/issues/733) · [Issue 802](https://github.com/wushuai0802/myfinder-device-battery/issues/802)

## Sony INZONE H5, H9 II and Buds USB receivers

The three receivers support Sony HCI battery GET on report 02, with 64-byte
input and output reports including the ID. Windows issue #813 reports the H5
(054C:0EBF) on FF04:0001. HeadsetControl also lists FF04:0002 for H5.
H9 II (054C:0FA8) uses MI_05 FF04:0001. Buds (054C:0EC2) use FF04:0001.
Select one such collection on a resolved USB receiver and prove report 02 in
both directions. An unanswered request yields no new reading.

The request addresses the receiver from the PC and carries only BATTERY_INFO
GET. Match its transaction, sender, destination, event, lengths and checksum.
H5 and H9 II report a charge flag and percentage. Buds return three pairs for
left, right and case. Windows capture examples show 100%, 100%, 97% and also
an unavailable left ear (FF) alongside a right ear at 100%. Each part retains
its own identity. Case charging state is unknown. All three are grade C in
MyFinder pending feedback on the shipped build.

[HeadsetControl H5](https://github.com/Sapd/HeadsetControl/blob/163c6edf744c28804d95e3653e5ea7bc9486b46c/lib/devices/sony_inzone_h5.hpp) · [H9 II](https://github.com/Sapd/HeadsetControl/blob/163c6edf744c28804d95e3653e5ea7bc9486b46c/lib/devices/sony_inzone_h9_ii.hpp) · [Sony HCI](https://github.com/Sapd/HeadsetControl/blob/163c6edf744c28804d95e3653e5ea7bc9486b46c/lib/devices/protocols/sony_inzone_protocol.hpp) · [Windows H5 reader](https://github.com/Timor778/DeviceViewer/blob/d8150a26c219791875687c3811d5ac0810923b2c/deviceviewer/devices.py) · [Buds Windows captures](https://github.com/kinako19/inzone-buds-battery-tray/blob/4ebabd26a93acd0901e2806195f7595efe794b03/docs/protocol-notes.md) · [Buds descriptor](https://github.com/orkun-soylu/inzone-buds-gnome/blob/04c580af7bca12351efe55248535b9ab15b02340/docs/protocol.md)

### Razer Viper V4 Pro battery

The independent Windows reader records the battery GET on 1532:00E6 (receiver) and 1532:00E5 (cable). Issue #646 isolated MI_03, usage 000C:0001, on the receiver and read raw 184. The other collection recorded in #910 advertises a short, numbered Feature and is excluded. The reader requires a matching USB parent, one MI_03 collection and a 91-byte unnumbered Feature report, including the report-ID slot. It sends only the class 07 command 80 with TID 1F and converts nonzero raw values on a 255 scale. The capture yields about 72% against a separate Synapse log of 74%. Charging remains unknown. MyFinder hardware comparison is pending. [Windows reader at b045ad42](https://github.com/Riqqqque/RazerBatteryDisplay/blob/b045ad42a27d537af62d30fbcdf4ed98c88f1db9/src/battery.rs) · [Receiver report](https://github.com/wushuai0802/myfinder-device-battery/issues/646)

### MCHOSE K99 V3 wireless

The 3837:3033 receiver with the complete product name `MCHOSE K99 V3 2.4G` uses `MI_01`, Generic Desktop usage zero (`0001:0000`), and unnumbered 64-byte payloads (65 bytes on Windows including the report-ID slot, proven via HidP caps or strict raw-descriptor fallback). User reports [#1050](https://github.com/wushuai0802/myfinder-device-battery/issues/1050) and [#1220](https://github.com/wushuai0802/myfinder-device-battery/issues/1220) showed the earlier `55 03 00 38 38` (`getInfo`, command `03`) reply returning a static `0x34 = 52` board/firmware byte at offset 8 while official M HUB displayed `100%`. Static analysis of the official M HUB Cizhou bundle (`https://www.mchose.com.cn/cizhou/CZ_SHARED_DATA/main.603a04ac22cc1e88d46c.js`) confirms `3837:3033 "MCHOSE K99 V3 2.4G"` uses the exact same GLW read-only configuration protocol as `MCHOSE G87 V2` (`research/batch2-protocols.md` §1): command `04` (`getBase`, offset `0`, length `56`) reads the active profile index, and command `05` (`getFuncConfig`, offset `64 * profile`, lengths `56` + `8`) reads the 64-byte profile block whose byte `32` encodes `rf_battery = config[32] & 0x7F` (`0..100`) and `isCharging = bool(config[32] & 0x80)`. No `setBase` or configuration repair write is ever sent. The `G87 V2` and `K87S` sharing `3837:3033` have distinct product names. [Descriptor fixture](https://github.com/arutkowski00/mchose-hid-bridge/tree/ad74f3e75fd5ae099b2ea4af039678c54dea73ac/tests/fixtures) · [GLW protocol notes](research/batch2-protocols.md#1-g87-v2可实现使用-glw-键盘协议) · [#1050](https://github.com/wushuai0802/myfinder-device-battery/issues/1050)

### VGN DragonFly F2 Ultra+ receiver (3554:FB49)

**Verification C: official VGN HUB static evidence (#1217) and synthetic tests only; pending hardware verification.**
In the official VGN HUB bundle (`.ai/evidence/vgnhub/index-ZngoA_qG.js`), `{vendorId: 13652 (0x3554), productId: 64329 (0xFB49), usagePage: 65282 (0xFF02), usage: 2, customDeviceType: "vgn-y2", receiver: true, reportId: 8}` maps `3554:FB49` (`"VGN DragonFly F2 Ultra+"` in [#1217](https://github.com/wushuai0802/myfinder-device-battery/issues/1217)) to the `vgn-y2` CompX report-8 battery protocol (`$i.BatteryLevel = 0x04`). `topology.py` proves 17-byte Input/Output report `08` on `FF02:0002` (HidP caps first, then strict raw-descriptor fallback), and `pulsar.py` (`STRICT_REPORT8_PREFIXES`) requires a single resolved `pnp:usb\vid_3554&pid_fb49\...` receiver and `MI_01` `FF02:0002`, sends one 17-byte `08 04` query with `0x55` checksum, rejects request echoes and non-zero status/address bytes, keeps `charging_known = False`, and disables DPI writes.

### MCHOSE V9 Pro 2 wireless

The official M HUB bundle maps VID 3837 PID 6011 explicitly to V9 PRO 2, wireless MC profile and headset report ID 55. The MC battery GET is subcommand 0B, message type 00 01, with no body. Its 63-byte payload begins AA 01 00 01 00 01 0B 00. The validated response body starts with the awake flag. In the next byte the low seven bits give the percentage and the high bit indicates charging. An asleep response or silence produces no new measurement. The reader requires the exact USB parent and product, the MI_03 FF07:0222 collection from #595 and per-ID 64-byte input and output reports. Wireless USB only. Offline fixtures exercise the published layout, including optional checksum. User hardware validation of the query is pending.

Source file SHA256 `405102805e2adeb93073ee2186f6d0193ca1317a6b4657d636e4e611bd25a446`, particularly `createAudioHidProduct`, `createReadBatteryCommand$1`, `buildMCFrame` and `parseBatteryResponse`. [Official M HUB bundle](https://www.mchose.com.cn/assets/main-DCRwBIvm.js) · [Receiver identification from the reporter](https://github.com/wushuai0802/myfinder-device-battery/issues/595)

### MCHOSE R9 wireless (3837:6013)

**Project verification: C.** The official M HUB bundle assigns R9 to the same MC profile and report `55` as V9 Pro 2. Diagnostics identify the `FF07:0222` collection. The R9 receiver interface number is unknown. The reader requires the exact `MCHOSE R9` product string and `pnp:usb\vid_3837&pid_6013\` parent, one `FF07:0222` collection per parent, and descriptor proof that report `55` is 64 bytes in each direction. The existing MC battery request and reply parser apply.

R9 has no hardware capture of the reply. Battery percentage, charging and sleep behavior await hardware confirmation. [Official M HUB bundle](https://www.mchose.com.cn/assets/main-DIt5vAcV.js) · [Research and diagnostic sources](research/mchose-2026-11.md#mchose-r938376013) · [#373](https://github.com/wushuai0802/myfinder-device-battery/issues/373) · [#495](https://github.com/wushuai0802/myfinder-device-battery/issues/495) · [#496](https://github.com/wushuai0802/myfinder-device-battery/issues/496) · [#497](https://github.com/wushuai0802/myfinder-device-battery/issues/497)

### WEIKAV NUT75 2.4G

The exact NUT75 2.4G product on 0C45:FEF9 exposes FF60:0061 according to user diagnostics. A public battery reader specifies an unnumbered 64-byte payload starting AA 10 30 00 00 00 01. A 55 10 response stores the level at payload offset 25 (1..100 in that reader). Unlike the upstream program, MyFinder opens just the proven battery collection and does not open or retain standard keyboard and mouse handles. A receiver requiring other handles may remain silent. Charging is unknown. Initial MyFinder testing used synthetic frames; real results from this version are pending. [Public Windows implementation](https://github.com/Dhhh2026/duo/blob/418136431c6b5809c17f7d200efcbeae035e0af8/Drivers.cs) · [Receiver diagnosis](https://github.com/wushuai0802/myfinder-device-battery/issues/258)

### Veekos Shine 60 2.4G

On 3151:5026, MI_02 FFFF:0002 is a feature-only collection. The firmware exposes its status through one passive GetFeature(83,65). The reporter observed 61% and then 48%, with leading bytes 83 00 30 64 in the latter read. The percent is at offset 2, and offset 3 must be 100. The reader checks the exact receiver name, physical parent and per-ID report length. Charging is unknown. The reporter also read the same page with ID 00 and observed the requested ID echoed. If the descriptor instead proves one unnumbered 65-byte Feature, request ID 00 and validate its echo. Do not try other IDs. The wired PIDs 5029 and 5030 are excluded. [User report and captures](https://github.com/wushuai0802/myfinder-device-battery/issues/914)

### ROG Delta II 2.4G

The 0B05:1AFA receiver in #844 exposes FF00:0001. The contributor isolated a read-only GearLink exchange on report CC. An output starting CC 12 07 queries the percentage at input offset 6. CC 12 08 queries the cable/charging flag at offset 5. Both per-ID byte lengths must be proven on one target collection. An asleep receiver, echo, or invalid level cannot refresh the displayed battery. Playback is offline; awaiting comparison on this build. [Contributor implementation and tests](https://github.com/wushuai0802/myfinder-device-battery/pull/570) · [rigstats GearLink implementation](https://github.com/dvalfrid/rigstats/tree/26defcf5e531f9d34a10d6f1731f45005c8b32e4/sensor-sidecar/Control/Lighting) · [Receiver report](https://github.com/wushuai0802/myfinder-device-battery/issues/844)

### EWEADN X23 Pro 2.4G

The Windows upstream reports that the sensor interface of 04F3:026F pushes a 32-byte native input about every five seconds, with percentage at byte 4. Its author compared this field with the vendor app. The receiver in #843 is named X23 Pro Receiver and exposes two ordinal collections. Only MI_01 Col04, 000A:0000, on the matching USB parent is eligible. MyFinder listens once within a bounded window, and never writes or fetches features. The descriptor must prove a single 32-byte native input. If it is unnumbered, hidapi omits the zero ID slot and the field shifts to offset 3. A quiet window yields no new reading. Charging is unknown. Offline tests cover both encodings. [Pinned Windows implementation](https://github.com/17iii/eweadn-battery-tray/blob/7bf6923804767c1328dbe41b4ea7a09166c0583c/EweadnBattery.cs) · [Issue #843](https://github.com/wushuai0802/myfinder-device-battery/issues/843)

### EWEADN X87 wireless

0C45:FEFE is shared. For the original X87, the documented HFD selector is 3141:65278:2.4G Dongle:2:5. Issue #262 shows FF60:0061. The Windows source identifies the command interface as MI_03. MyFinder requires all of these USB/interface facts and equal, unnumbered input and output payloads of 32 or 64 bytes. It uses the public ping's 24-byte read of the device-info page at address zero: payload AA 10 18 00 00 00 01 00, padded with zeroes. No settings, lighting or alternative probe is sent. The reply begins 55 10 and echoes the address. Byte 2 can be a type rather than a count. Within the response payload (after the 8-byte header), manufacturer 2 and product 5 are little-endian at offsets 12 and 14, wireless mode 2 is at 16, and battery is at 17. Reject any other identity and placeholder zero. Charging remains unknown. The Linux reader independently exposes the same percent field. This scope excludes X87s, X87 V2 and other keyboards using FEFE. Offline fixtures cover both report sizes; MyFinder hardware results are pending. [HFD model gate, ping and battery fallback](https://github.com/futao-awa/EWEADN_x87_Agreement/blob/cea036b1583e7c293a67a4de2ee197a0a5eb2f71/extension/hid.js) · [Linux driver](https://github.com/marcelowbr/eweadn-x87/blob/33161093f70a08c153a26a3a3d4c895b17df0939/src/eweadn_x87/protocol.py) · [Receiver report](https://github.com/wushuai0802/myfinder-device-battery/issues/262)

### MCHOSE G3 V2 wireless

The M HUB USB table lists vendor 14391 and product 16965 (3837:4245) for the G-series mouse handler. The vendor page loads its gmouse frame, which selects FF01:0010. Issues #716 and #719 identify the receiver as MCHOSE G3 V2. The wired G3 V2 uses a different PID. MyFinder checks the USB product name, physical parent, unique target collection and unnumbered 64-byte input and output payloads before opening the receiver.

The official getMouseOnlineStatus sends report zero, with payload 55 ED padded to 64 bytes. The AA ED response carries the status at offset 8. M HUB hides the wireless level for status 1. MyFinder accepts only fresh status 0 or 2 followed by a valid battery reply. The getBatteryInfo payload starts 55 30 A5 0B 2E 01 01 01 followed by zeroes. AA 30 input byte 8 is the raw percentage and byte 9 is the charge flag. MyFinder uses the same displayed charge bands as the M HUB home page, from 10% for raw 1–14 to 100% for raw 95–100. A missing response, zero, invalid fields or a sleeping receiver yields no reading. No version, DPI, lighting or pairing queries are needed. Fixtures are synthetic. Real wireless levels, timing and charge transitions await user feedback.

Official gmouse chunk SHA256 657287a3bf72a871794c909a1b9d5e36b64948b3989dc50a522d78c082119e6b. [M HUB product dispatch](https://www.mchose.com.cn/assets/main-DCRwBIvm.js) · [Official gmouse battery functions](https://www.mchose.com.cn/gmouse/_next/static/chunks/610.f545f27ca6bb6807.js) · [Receiver details](https://github.com/wushuai0802/myfinder-device-battery/issues/719)

### ROG Azoth keyboard battery

Issue #317 identifies the original Azoth receiver as 0B05:1A85 with USB product ROG AZOTH. Issue #711 reports the shared ROG OMNI RECEIVER (0B05:1ACE). ChargeDock reports hardware verification on Windows for the OMNI keyboard route. OpenAzoth documents both the original receiver and its transition to the OMNI identity on newer firmware. MyFinder selects the dedicated FF00:0001 keyboard collection, then verifies the Windows input and output report lengths separately. The direct receiver uses MI_01, unnumbered, 65 bytes including the report-ID slot. OMNI uses MI_02 Col02 and report 02, 64 bytes including its ID. Its separate mouse collection stays on the mouse reader. On OMNI, the receiver ID alone cannot select a percentage field. A separate query first reads the product IDs currently associated with that receiver.

The G-Helper Windows implementation selects MI_02 Col01 for device identity. The rogctl transport writes 01 A0 padded to 64 bytes, then checks its echoed header. Its captured Falchion example starts 01 A0 00 01 00 06 1B 02 04. Four-byte slots beginning at byte 5 contain little-endian product IDs. The identity request only reads the list. The reader requires the exact Col01 path and per-report input/output proof of ID 1 at 64 bytes before opening it, and separately proves the keyboard port on that physical receiver. It accepts one Azoth (1A85) or Falchion RX Low Profile (1B06), optionally with one documented mouse. Unknown, ambiguous or absent models do not trigger a keyboard page read.

The power port receives one padded 12 01 battery-page query. hidapi removes the implicit ID on unnumbered input. Relative to the payload beginning with the 12 01 echo, Azoth byte 5 is the percentage and byte 8 is the charging flag. On OMNI, including the ID, those are bytes 6 and 9; Falchion uses byte 11 for its percentage. A Falchion gauge at byte 6 must not be shown as a percentage. An absent reply, an ambiguous zero or an invalid value leaves the level unknown. Fixtures cover both layouts. MyFinder hardware results are pending. [ChargeDock battery reader](https://github.com/SgZincanya/ChargeDock/blob/b2e25a965c2e01db6ef6e684cfc55c7927eab805/rog_proto.py) · [ChargeDock hardware check](https://github.com/SgZincanya/ChargeDock/blob/b2e25a965c2e01db6ef6e684cfc55c7927eab805/VALIDATION.md) · [OpenAzoth protocol](https://github.com/albzO/OpenAzoth/blob/d3e8482fdd2f9916790f75e98b564e75672517c2/docs/PROTOCOL.md) · [Dedicated receiver](https://github.com/wushuai0802/myfinder-device-battery/issues/317) · [OMNI receiver](https://github.com/wushuai0802/myfinder-device-battery/issues/711) [rogctl identity transport](https://github.com/Humblemonk/rogctl/blob/de007e06974fc630e9299516153ea202ab94282f/src/device.rs#L219-L234) · [Captured Falchion battery and receiver identity frames](https://github.com/Humblemonk/rogctl/blob/de007e06974fc630e9299516153ea202ab94282f/src/protocol.rs) · [Falchion report](https://github.com/wushuai0802/myfinder-device-battery/issues/694)

## Rapoo MT560 passive input (24AE:1872)

Grade C candidate for [#1060](https://github.com/wushuai0802/myfinder-device-battery/issues/1060), based on the supplied official [A HUB static source](https://hid.rapoo.cn/AHUB_WEB/dist/assets/js/index-cgGQw9wn.js) snapshot, SHA256 `09a7906e669d75275a77ab394207bb6ab7264efa6eb6998fea3c792a31a36ecf`. Its equipment directory maps `24AE:1872` to `Telink8273_Mouse`; the default control collection `FF00:000E` also appears in the reporter's inventory. This establishes a narrowly scoped passive candidate, not MyFinder hardware confirmation.

A HUB independently dispatches BB input reports. The BA control path is not used. Including the report ID, accepted input begins `BB B0`, has at least seven bytes (six payload bytes), has `raw[5] == 1`, and carries an integer percentage in `raw[6]` from 0 through 100 inclusive. Missing or invalid percentages and other headers/flags are rejected. Charging remains unknown.

The separate `rapoo_mt560` provider requires exact `24AE:1872`, a resolved physical USB parent, and one `FF00:000E` candidate. Duplicate candidates count before report proof; an unparented candidate or a conflicting VID/PID path blocks opening. Windows report-size discovery is scoped to this exact collection and input reports only. Input ID 187 must have descriptor-proven length, and every accepted raw report must equal that length; no 64-byte size is assumed. VT Input 07, other PIDs, and `25A7:2410` are excluded.

The provider inherits the existing passive handle lifecycle: bounded initial listening, retained handles, bounded draining to the newest valid queued reading, and historical status on silence or proof loss until receiver removal. It performs no output, feature request, activation, or BA exchange. Synthetic fixtures cover parsing, descriptor proof, ambiguity, identity exclusions, lifecycle, and VT separation. Report timing, native Windows topology execution, and real MT560 behavior remain unverified.


## Logitech PRO X3 SUPERSTRIKE Receiver (`046D:C54F`)

- **Issues**: `#1087` (`1.4.0-beta.4` diagnostic: `046D:C54F "USB Receiver" 0001:0002 0001:0006 000C:0001 FF43:0301 FF43:0302`).
- **Upstream sources**:
  - `pwr-Solaar/Solaar` PR `#3352` (`cbeaca92783016452974a2f4c7095ab9cba080ab`, hardware-tested): `046D:C54F` is a HID++ 2.0-only passthrough LIGHTSPEED dongle for the PRO X3 Superstrike (WPID `40BE`); HID++ 1.0 registers return HID++ 2.0 errors, the dongle itself answers on `0xFF`, and the single paired mouse answers on index `1`.
  - `Lken-cmd/SuperLightBattery` issue `#3`: Windows 11 `HidP_GetCaps` confirms `MI_02&COL01` (`FF43:0301`, 7-byte input/output) and `MI_02&COL02` (`FF43:0302`, 20-byte input/output).
- **Reader gate (`engine/providers/logitech.py`, `engine/topology.py`)**:
  - Exact `046D:C54F`, unique `FF43:0302` with runtime per-report descriptor proof of report `0x11` (`"17"`) = 20 bytes in both directions (and optional unique `FF43:0301` with report `0x10` (`"16"`) = 7 bytes in both directions; unproven or duplicated -> do not open).
  - Polls only HID++ 2.0 index `1`, skips HID++ 1.0 register reads, and does not enable GPW DPI writes. Verification grade **C** (pending hardware verification in MyFinder).

## Dareu 2.4G JM mouse receiver (260D:1156)

Grade C candidate for [#1092](https://github.com/wushuai0802/myfinder-device-battery/issues/1092), based on the official DAREU All in one WEB driver (`https://dr.dareu.com/`, v1.3.26): `index.html` (SHA256 `456f65e7b6bad6e45b941a8b9e0bbb2327a5abe09db3288f4116e5b368f22f50`), `js/global.js` (`7667a603f78a98de4bf3e0dd3303ecdaade5b15dda75ba43239fae70b48d4b65`), `js/device/jmdevice.js` (`38e7374ae10107134000b12c455732ea4cbf804e2fe7f54cffadebbf04f400b8`), `products/1156/1156.json` (`a672665a188d60fc6c095805b3765676c86c69872e37e0a8f47e17fb31a90357`), and `pages/subpage/jm/energy.html` (`1cfc577c3706f0138108e733e664d1d294e24d6a2b8df4ed12e1dd569c87adfe`).

`1156.json` declares `Type: 2` (2.4G receiver) and `FwType: 2` (JM firmware), and `JM_WIRELESS_MAP` pairs `PID 4438` (`0x1156`) with CM610 V2 MAX (`1165`/`1181`), CM610 MAX (`1155`/`1168`), and A950 LCD (`1182`). `ParseDevices` opens `FF02:0002` with report ID `0x08` (`HidUsbDeviceBase`: `ReportId = 8`, `REPORT_SIZE = 16`, so 17-byte numbered input and output reports on hidapi). `JmHidDevice.CheckActive` sends `08 03` padded to 17 bytes with checksum `0x4A` (`sum(bytes[0..16]) & 0xFF == 0x55`) and requires input `08 03` with `raw[6] == 0x01` (`raw[6] == 0x00` indicates offline/asleep). Only when active does `GetBatteryStatus` send `08 04` padded to 17 bytes with checksum `0x49`; input `08 04` carries percentage `raw[6]` (`0..100`) and status `raw[7]` (`0x01`/`0x02` charging per `jm/energy.html`, `0x00` discharging). Push events with `raw[1] == 0x0A` are skipped; both gate and battery replies are additionally guarded by the CompX `sum(bytes[0..16]) & 0xFF == 0x55` checksum (matching `lofree_flow.json` and `pulsar.py`).

The declarative family `engine/families/builtin/dareu_jm_24g.json` requires exact `260D:1156` (product string `"2.4G Wireless Receiver"`) or `260D:1175` (Dareu A950 Air, product string `"DAREU Receiver"`, manufacturer `"Compx"`, `MI_01`), resolved USB receiver parent, unique `FF02:0002`, and descriptor-proven 17-byte Input/Output report `08`. On Windows 11 hardware for `260D:1175`, `FF02:0002` exposes fixed-usage 17-byte Input/Output report `08` (proven passively via `battery_caps(..., allow_fixed_usage=True)`), `08 03` returned `08 03 00 00 00 01 01 69 9E 4D 00 00 00 00 00 00 F4` (online, checksum `0x55`), `08 04` returned `100%` (`4120 mV`) and `95%` (`4106 mV`) with checksum `0x55`, and the read-only JM DPI reader (`families/dpi/dareu_jm_24g.py`) read onboard stages `[400, 800, 1200, 1600, 2000]` (active `1200`). No mode, pairing, or configuration writes are sent. Hardware confirmation for `1156` and charging transitions on `1175` remain pending.

### ATK / VGN / VXE wired keyboards (320F:5055)

**Project verification: C — read-only candidate for #1091 (VGN S99) and #1085 (VXE V87); no device reply yet.**
Static analysis only of the official ATK HUB bundle, chunks `keyboard-info.util-BIIiAZ5K.js` and
`base-hid-device-LO0Bgz6G.js`; no vendor code was executed or copied. `DEVICE_PATHS["0x320f"]["0x5055"]` lists
the supported models by whitespace-free lower-case product name: `atkv75x`, `vxev75x`, `vgnvxe75v2`, `vgnvxe75`,
`vxev87`, `vxev87rgb`, `kokomikeyboard108`, `acheronkeyboard108`, `acheronkeyboard87`, `shenhekeyboard108`,
`kafka87`, `kafka108`, `vgnv98prov2`, `vgnv98pro`, `vxev75pro`, `vgns99`, `s99`, `vgnn75pro`.

`320F:5055` is shared with models outside that table (Rainy75, WOB). The separate `providers/vgn_keyboard_wired.py`
therefore requires the product string, with all whitespace removed and lower-cased, to be an exact member of the
list above. A missing, empty or unlisted name never opens a handle and sends nothing. The `320F:5088` reader
(`providers/vgn_keyboard.py`, grade A) is untouched and does not share this identity table.

Only `FF1C:0092` qualifies, on a resolved `pnp:usb\vid_320f&pid_5055` parent with exactly one such collection
(counted before the product and report gates), and `topology.py` collects the byte-array caps for it like for
`320F:5088`. Runtime caps must prove input and output report `04` as the only report, 64 bytes each including
the ID; unknown, partial or ambiguous proofs send nothing.

ATK HUB's `K` class writes Report ID 4, a 16-bit request code `0x0001` (little-endian at bytes 1..2) and the
power-info command `Y.power_info = 26` (`0x1A`) at byte 3, zero padded to 64 bytes. The only request, sent once
per poll without retry, is `04 01 00 1A 00` plus 59 zeros. A reply must be exactly 64 bytes with prefix
`04 01 00`, command `1A` at byte 3 and a percentage at byte 8 in 0..100; an exact request echo is ignored.
`Ge.createBattery` treats byte 9 equal to 2 as charging and everything else as discharging, so `charging_known`
is true. A `0%` frame that is not charging is rejected as an uninitialised placeholder. Byte 3 equal to `FF`
(`04 01 00 FF ...`) is a no-reading/sleeping reply: it is neither published nor an error.

Not verified: real replies, the 0% and full-charge behaviour, the meaning of byte 9 values other than 2,
sleep/wake and cold start, official-software coexistence and whether wireless dongles on `320F:5055` exist.
This candidate covers the wired keyboard only; VGN HUB lists `320F:5088` as the 2.4 GHz dongle of some of these models, which stays with the existing reader.

## Valkyrie VK wireless mice (374A)

Grade C for [#1093](https://github.com/wushuai0802/myfinder-device-battery/issues/1093) (VK M2 `374A:A305`) and its siblings. The identities, collections and request come from static analysis of the official `ValkyrieVK1.0.4.5.exe` (`config.xml` PID table and the `DeviceDriver.exe` disassembly). The reply shape was then measured on real hardware: `VK M2 Pro` (`374A:A308`, 2.4 GHz receiver, firmware `v111`, product string `VK M2 Pro`, manufacturer string `Gaming Mouse 8K`, official Valkyrie VK 1.0.4.5 installed and running), which answers every poll with the same 16-byte battery frame. Thirteen consecutive polls over 11 seconds (root enumerated HID inventory, one `SET_FEATURE` + one `GET_FEATURE` each) returned `03 50 00 0b 02 01 e4 21 07 02 30 75 04 a5 5a 00` unchanged, and the reading kept working after the official `DeviceDriver.exe` was closed, so the vendor application is not needed to initialise or serve the answer.

Exact identities (`config.xml`, no wildcards, VID `374A`): `A301` / `A302` M1 PRO (USB / 2.4G), `A304` / `A305` M2, `A307` / `A308` M2 Pro, `A312` / `A313` M3, `A315` / `A316` M3 PRO, `A324` / `A325` / `A327` M5 PRO (`A325` and `A327` are both 2.4G). The Rongyuan family receivers on `374A` (`A205`, `A311`, `A329`, ...) and VK keyboards are different identities and stay with their own readers.

Collections: `DeviceDriver.exe` (`0x4538ad`, `0x4539c7`) accepts `FF00:0001` or `FF06:0001`, as for the EWEADN S9 PRO. `topology.py` therefore requests Feature (report type 2) per-ID proof for exactly these PIDs and collections: HidP caps first, then the strict raw-descriptor fallback. The reader opens a collection only when it proves Feature `03` as 64 bytes (ID plus 63) and is the single proven one across both pages of a resolved `pnp:usb\vid_374a&pid_<same PID>\...` parent. Zero or several proven matches, an unresolved parent or a missing path cause no open and no send.

Request (`0x4542e3..0x454303`, `0x454790..0x4547b1`): one `SET_FEATURE` of `03 22 50 00 02 4F 81` plus 57 zeros, where byte 1 is `(0x50 + 0x00 + 0x02 + 0x4F + 0x81) & 0xFF = 0x22`. After 100 ms, one `GET_FEATURE(03, 64)`. There is no retry.

Reply: **the firmware answers with 16 bytes, not 64**; the earlier 64-byte reading of the disassembly was wrong and is corrected here. The frame is a 5-byte header plus an 11-byte payload:

```
03 50 00 0b 02 01 e4 21 07 02 30 75 04 a5 5a 00
|  |  |  |  |  |  |
|  |  |  |  |  |  `- bytes 5..15: payload; byte 6 bit7 charging, low 7 bits percent (0x64 = 100%)
|  |  |  |  |  `---- byte 5: block index (0x01 in every battery answer)
|  |  |  |  `------- byte 4: data block 02 = battery (block 01 carries DPI/other state)
|  |  |  `---------- byte 3: payload byte count, always length - 5 (0x0B)
|  |  `------------- byte 2: ACK 00 (EC_SUCCESS); non-zero = refused, e.g. cold device
|  `---------------- byte 1: command echo 50 (GetMouseData)
`------------------- byte 0: report ID 03
```

`GET_FEATURE(03, 64)` still returns the short report as-is (hidapi hands back 16 bytes), so the reader sends and reads the proven 64-byte report length but validates the 16-byte frame. Two short status frames are also seen and are **not** readings: `03 50 02 00 0f` (command refused while the device is cold) and `03 00 02 00 0f` (idle register left after a completed exchange). Byte 6 low seven bits are the percentage, bit 7 is charging; percentages above 100 and `0%` while not charging (the offline/sleep placeholder) never produce a reading. No reply checksum is established, so none is imposed. A 64-byte frame with a consistent header (`payload byte count == length - 5`) is still accepted for the other, as yet unmeasured, PIDs.

Never sent by the battery path: configuration, lighting, macro, pairing, reset and firmware commands. Silence or an invalid reply keeps the engine's unconfirmed history behaviour. Cards are marked C and unconfirmed. Measured on hardware: the frame shape and length, the battery block, the percentage/charging bit and the two status frames, on `374A:A308` only. Still unverified: every other PID in the table (same protocol family, unmeasured), the `0%` placeholder wording, charging transitions, sleep/wake beyond the cold-start status frame, the meaning of payload bytes other than byte 6, and coexistence with the official driver while it is actually open (closing it was tested instead).

#### DPI (same Feature 03 channel)

Read (main command `4F`, encap 0, one 64-byte Feature 03 write and one read per page, no retry):

- `4F:40` sensor info (10 data bytes): byte 0 sensor code, byte 1 bit 7 single-axis adjustment, byte 2 high nibble active DPI stage (1-based) and low nibble stored stage count (0 means 6 on this device).
- `4F:41` onward, 10 data bytes per page, build the 64-byte DPI table: X raw uint16 LE at `1+2*s`, RGB at `17+3*s`, Y raw uint16 LE at `41+2*s` (single-axis only). A raw at or below `maxDpi/50 - 1` decodes to `50*(raw+1)`; a larger raw is the literal DPI.
- `4F:81` bytes 4..5 hold max DPI (uint16 LE, 30000 here).

Measured on `374A:A308` (firmware `v111`, same device as the battery frame): stages `400/800/1200/1800/2000/3000` (raw `7/15/23/35/39/59`), colors red/green/blue/cyan/yellow/magenta, active stage 5 (2000), max DPI 30000, sensor code 2, single-axis off. Stage count comes from the low nibble of `4F:40` byte 2 when it is 1..8, otherwise 6; the active stage is `(high nibble)-1` and must be inside the table.

Switch (main command `3A`, offset 0, one 64-byte Feature 03 write, 100 ms, readback): 6-byte payload `[gear<<4 | maxGear, X low, X high, R, G, B]` with 1-based gear. Writing an existing stage with its own values switches the active stage; measured on hardware, a 6-byte write switched 2000 (stage 5) to 400 (stage 1) and a second write switched back to 2000, both confirmed by `4F:40`/`4F:41` readback. The vendor's `applyNow` flag is client-side only and is not on the wire. The 9-byte dual-axis form (single-axis devices) was not exercised; single-axis devices stay read-only (`dpi_dual_axis_unsupported`). The reader writes only stages the live device offered, re-checks identity/current/token before writing, reads back, and detaches the target on any mismatch; it never retries.

Not verified: every other PID, DPI writes for other firmware versions, single-axis writes, the remaining payload bytes, and DPI coexistence while the official driver is actually open.

### ATK 8K dongle-M1 (373B:12F5)

**Verification C: static ATK Hub evidence (#1114, ATK Phantom Master / Wireless mouse 8k dongle-M1) and synthetic tests only.**
In the official ATK HUB bundle (`chunks/filter-DJ0h7EXv.js`), `vendorId: 14139 (0x373B), productId: 4853 (0x12F5), usagePage: 65285 (0xFF05), usage: 1, receiver: true` (`custom.name: "Wireless mouse 8k dongle-M1"`, `firmwareMark: "dongle"`) is registered in the exact same `controller: z / solutionProvider: G.BITMOUSE` array as `373B:1216` (`4630`). The `singleRgb` flag controls only dongle LED UI options in `demoMode.store` and does not affect battery telemetry.

`373B:12F5` therefore shares `pulsar.py`'s isolated `AtkNanoProvider` (`NANO_PIDS`) path and never falls back to legacy CompX `FF02` or DPI queries: unique `FF05:0001` collection, descriptor-proven Output report `08` (64 bytes) and sole Input byte-array report (8..64 bytes, HidP caps first with strict raw-descriptor fallback in `topology.py`), single read-only `08 7D 72 02 00 01 07 01` + 56 zero bytes, status `0`, command `07`, percentage `0..100`, charging unknown. Real replies, descriptor shape, sleep/wake and official-software coexistence remain pending hardware verification.

### XIBERIA K03S / K02BS Actions receiver (10D6:4801, grade D observed unsupported)

**Verification D: observed unsupported — no reader registered, zero commands sent (#1107, #954, #736, #789).**
This Actions Semiconductor (`VID 0x10D6`, `PID 0x4801`) 2.4 GHz headset receiver (seen with product strings `XIBERIA K03S`, `K02BS`, `K01S`, `S21GS`, and `Baseus AeQur G10`) is distinct from the supported `36F9:C001` (`XIBERIA K03S Wireless 7.1`) hardware. Independent user testing of the official GlobalSign-signed `XIBERIA X HUB V0.3.1.13` (#1107) and static upstream analysis of XIBERIA HUB's `ActHID.dll` (`MoFeng2223/BrimDeck` `Xiberia.cs`) both confirm that XIBERIA X HUB binds `VID 0x36F9` receivers only and does not bind `10D6:4801`. User captures on `10D6:4801` show `FF90:0001` (Input-only Report `0x55`, 64 bytes) and `FF82:0001` (Report `0x41`, 64 bytes in/out), no standard HID battery usage page `0x06`, 0 unsolicited frames over 6 seconds of passive listening across all 4 collections, 0 replies to read-only `55 65 00 00` / `41 65 00 00` / `41 55 65 00 00` / `55 10 01` probes, and no Windows Bluetooth battery PnP property. Kept in `observedUnsupported` (grade D) with zero writes until an official PC battery protocol is documented.

## WOB Rainy75 V2 (36B0:3071 / 36B0:3075)

**Verification C: passive receive-only candidate from PR #943 (`caizhixin8`, official WOB HUB `rainy75v2-wireless-test.html`) + contributor live 2.4G capture; pending maintainer hardware verification.**

- Identities: `36B0:3071` (2.4G receiver) and `36B0:3075` (USB wired) only; unrelated `36B0` devices (such as shared `36B0:3002`) are excluded.
- Collection & descriptor proof: unique `FF60:0061` collection per resolved `pnp:usb\vid_36b0&pid_<3071|3075>\...` USB parent with consistent HID path; `topology.py` proves unnumbered Input report `0` at 257 bytes (256-byte payload + Windows report-ID slot) via `byte_report_sizes(..., allow_fixed_usage=True)` first, then the strict raw-descriptor parser (`_descriptor_fallback`). Collection maxima alone never authorize opening.
- Passive framing (zero writes): the receiver pushes a `BE BB` battery frame roughly every 5 seconds inside the 256-byte payload. Accepted frames have `raw[0] == 0xBE`, `raw[1] == 0xBB`, length byte `raw[2]` in `0x00` (=6), `0x06`, `0x0A`, `0x0E`, terminator `raw[length - 1] == 0xED`, `raw[3]` percentage `0..100`, and `raw[4]` charge state `0` (idle), `1` (full), or `2` (charging). The official test page also mentions an active `BE BB 04 ED` query, which dropped 3/10 packets in contributor tests and is deliberately not sent.
- Handle lifecycle: bounded 1500 ms initial listen on handle open, retained open handle between polls, bounded `DRAIN_TIMEOUT_MS = 1` drain to keep the newest valid reading, and cached historical state on silence until receiver removal.
- Contributor hardware observation (2026-11-20, 2.4G `36B0:3071`): 6/6 passive reads succeeded at 97% not charging. Still unverified: sleep/wake, active charging, full-charge transition, wired `36B0:3075`, dual connection, and cross-check against the keyboard's own battery indicator.

## Xiaomi Mi Mouse 4 Pro (2717:50FC)

**Verification C: read-only 2.4 GHz receiver candidate ported from PR #91 (`isDayu`), based on Xiaomi's official web driver (`https://web.mieco.net/yuemi--manual/mouse/h/p/index.html#/M001/home`); pending maintainer hardware verification.**

- Identity & collection gate: exact `2717:50FC` only (other `2717` devices such as `2717:5111` are pre-filtered out and never queried), interface `MI_02`, unique `FF03:0000` collection per resolved `pnp:usb\vid_2717&pid_50fc\...` USB parent with consistent HID path.
- Runtime descriptor proof (`topology.py` + `BatteryHidProvider`): HidP caps first (`battery_caps(..., allow_fixed_usage=True)`), then strict raw-descriptor parser (`_descriptor_fallback`), proving sole unnumbered Report ID `0` at 33 bytes (32-byte payload + Windows ID slot) for both input and output. Missing, partial or ambiguous proofs send nothing.
- Read-only battery exchange: one 33-byte output write `00 00 16` + 30 zero bytes (no retry, no config/DPI/pairing/reset/firmware writes). Valid 32-byte unnumbered input replies start `00 16 02 01 <level>` with `1 <= level <= 100`; request echo `00 16 00 ...` is rejected; `00 16 02 00/01 00` indicates mouse off/asleep and emits no new reading. Charging state is not reported (`charging_known = False`).
- Contributor hardware observation (2026-11-05, #91): 85% reading matched the official web driver; sleep/wake, 1–100% transitions, cold start, and official-driver coexistence remain pending maintainer verification.

## AULA MINI 60 HE PRO 2.4G receiver (0C45:FEFE, narrowed from PR #901)

**Verification C: narrowed read-only candidate from PR #901 (`2478641181`, AULA `hec.aulacn.com` web driver + contributor live 76% capture); pending maintainer hardware verification.**

- Narrowed scope & why other PR #901 entries were excluded: `0C45:FEFE` is shared across brands (including `eweadn_x87`'s `"2.4G Dongle"` already on `main`), and PR #901's 16 other PIDs lacked hardware verification (11 of them also relied on wildcard `0xFF00..0xFFFF` matching and dual-stack `0x10`/`0xA0` probing). To keep the engine fail-closed and collision-free, only the hardware-evidenced `0C45:FEFE` `"MINI 60 HE PRO Dongle"` is enrolled directly inside `engine/providers/aula_keyboard.py`.
- Gate & transport: exact `0C45:FEFE`, exact product string `"MINI 60 HE PRO Dongle"`, `MI_03`, unique `FF60:0061`, resolved USB parent, and runtime descriptor proof (HidP `battery_caps` with strict raw-descriptor fallback) of sole unnumbered 33-byte Input/Output report `0`.
- Single-write read-only query: sends `00 AA 10 18 00` + 28 zero bytes once per poll (no retry, no `0xA0` probe), expects 32-byte unnumbered reply starting `55 10 18 00` with `reply[25]` (payload[17]) in `1..100`. A `0%` / all-zero asleep payload emits no reading; charging state remains unknown (`charging_known = False`). Contributor live observation (2026-11-19): awake reply returned `76%` (`payload[18] = 0x02`, unverified and ignored); asleep unit returned silence on `0x10`.

## ROG Strix Scope II 96 Wireless via OMNI (`0B05:1AB0`, PR #123)

**Verification C: read-only candidate ported from PR #123 (`Xineyu123`) into existing `engine/providers/asus_azoth.py`; pending maintainer hardware verification.**

- Enrolled directly under `asus_azoth.KEYBOARDS` (`0x1AB0: "ROG Strix Scope II 96 Wireless"`), reusing the existing `0B05:1ACE` OMNI dual-collection gate: `MI_02&Col01` (Report 1/64 proven) sends `01 A0` to verify `0x1AB0` is the sole paired keyboard, and `MI_02&Col02` (`FF00:0001`, Report 2/64 proven) sends `02 12 01`.
- Contributor live capture (#123): paired frame `01 A0 00 01 00 B0 1A 02 04 ...`, battery frame `02 12 01 00 00 00 2E FF 00 00 ...` (`reply[6] = 46%`, `reply[9] = 0`, matching user's ~40% reference). Because charging was not hardware-tested, `AsusAzothProvider` keeps `charging_known = False` and `charging = False` for `0x1AB0` while preserving existing behavior for Azoth (`0x1A85`) and Falchion RX LP (`0x1B06`).

## VGN Dragonfly 3 MasterGT (`391D:1A1A`, PR #66)

**Verification C: read-only candidate ported and hardened from PR #66 (`jigongke`) into `engine/providers/pulsar.py`; pending maintainer hardware verification.**

- Strict identity & descriptor proof (matching `3554:FB3E`'s highest guard level): exact `391D:1A1A` only, `MI_01`, unique `FF02:0002` per resolved `pnp:usb\vid_391d&pid_1a1a\...` USB parent, and runtime HidP `battery_caps` / strict raw-descriptor proof (`topology.py`) of sole 17-byte Input/Output report `08`. Other `391D` devices (e.g., `vgn_dragonfly3`, `vgn_ry_ms`, `vgn_beiying`) are never queried by `pulsar` and produce `0` candidate count.
- Contributor live capture (#66, `"Dragonfly 3 MasterGT"`, manufacturer `Compx`): request `08 04 00 ... 49` (`0x55 - 0x0C = 0x49`), three consecutive identical replies `08 04 00 00 00 02 64 00 10 2c 00 00 00 00 00 00 a7` (`byte6 = 100%`, `byte7 = 0`, `4140 mV`, CompX `0x55 - sum(0..15) = 0xA7`). Parsed via strict `parse_fb3e_power`, keeping `charging_known = False`, DPI disabled, and per-receiver history retention on idle silence until removal.


## 1.4.1-beta Multi-Brand DPI Expansion (OpenMouse 93c4cc60 + #1052, #558, #872, #405)

**Verification C: expanded multi-brand DPI support queued on isolated 1.4.1-beta branch (`feat/dpi-expansion-1.4-beta`); pending maintainer and user hardware verification.**

- **Logitech HID++ (`engine/providers/logitech.py`)**: Opened volatile HID++ 2.0 `0x2201` (`ADJUSTABLE DPI`, fn 3 volatile write + readback) to all HID++ 2.0 mice (`kind == "mouse"`, live non-zero 8-hex `unit_id`, `feature_index(0x2201) > 0`, sensor 0), replacing the GPW-only name lock while retaining all pre-write/post-write unit & DPI readback checks and adding range/mixed `parse_dpi_list` support. Added read-only `0x8100` (`ONBOARD PROFILES`) CRC16-validated sector parsing (v1/v6 profile formats; `canSet = False`, `#1052`) when `0x2201` is absent, after verifying OpenMouse `onboard-profiles.ts` (`fn6`/`fn7` are flash writes, not DPI index commands).
- **Razer (`engine/providers/razer.py`, `engine/providers/razer_v4.py`)**: Added mouse-only DPI read/write across 64 builtin classic 90-byte mice (incl. `#558` Viper V3 Pro `1532:00C1`) and Viper V4 Pro (`#872` `1532:00E5/00E6`). Classic uses `0x04:0x85` (read), `0x04:0x86` (onboard stages with `QUICK_DPI` fallback), and `0x04:0x05` (`size=0x07`, mandatory `varstore=0x01`) + mandatory `0x04:0x85` readback, skipping concurrent Synapse `0x0f:0x03` foreign replies; V4 uses `0x04:0x86` and `0x04:0x06` (`store=0x01`) on the proven `MI_03` `000C:0001` collection with mandatory readback. Docks, headsets, keyboards, and packs are strictly excluded from `0x04:*` traffic.
- **CompX (`engine/providers/pulsar.py`)**: Expanded `DPI_MODELS` from 3 to 139 wired and 2.4G `(VID, PID)` pairs per OpenMouse `93c4cc60` (ATK/VXE mice + shared 1K/8K dongles with live `0x10` CID/MID lookup, Pulsar `0x3710`/`0x3554`, Lamzu Atlantis, Scyrox, GravaStar, Hitscan `0x3770`, Noir, VGN, Teevolution), retaining `0xFF02:0x0002` `output_length == 17`, NearLink/pack exclusion, `0x55` checksum, `0x07@0x0004` stage-only select, and full readback. Pulsar Link 8K (`3710:5501`) and R1 1K/F503/F506/FB3E/`391D:1A1A` remain battery-only.
- **MCHOSE / ASUS ROG / WLmouse / Lamzu / G-Wolves & C4 Adapter (`engine/providers/{mchose,asus,wlmouse,lamzu,gwolves}.py`, `engine/families/dpi/dareu_jm_24g.py`)**: Added onboard stage read + single stage switch + readback for MCHOSE V2 (`0x5253`/`0x3837`) & A5 Gen1 (`0x2023`), ASUS ROG Harpe Ace (`0B05:1A92/1A94`), WLmouse (`0x36A7` excl. `A887` which lacks active stage read), Lamzu Maya X (`373E:001C/001E`), G-Wolves XVI/XVI-new (`0x33E4`, 48 PIDs excl. `3854`), and first Architecture v2 C4 adapter `dareu_jm_24g` (`260D:1156`). MCHOSE V3 / A5 V2 (`v3-hid.ts` unexercised writes) and ASUS OMNI (`01 A0` guard) remain battery-only.
- **Server & Host Plumbing (`engine/server.py`, `scripts/GenericBattery.cs`, `scripts/WirelessLayout.cs`)**: Registered all 8 static DPI providers + dynamic `families` in `DPI_PROVIDERS`; generalized C# `WirelessDpi.CanWrite` beyond the 3-provider list while preserving `pulsar`/`families` `onboard`-only and `pack`/system-provider exclusions; fixed `WirelessLayout.DpiFresh` so valid read-only DPI (`canSet=False, targetToken=null`) renders current DPI & read-only highlight cleanly until stale.


## Rapoo VT9 PRO read-only status/notification (24AE:1221, 1205, 4405, 1601)

- Verification grade: **C** (pending owner hardware verification; static + OpenMouse protocol evidence + user HID diagnostics & captures).
- Sources:
  - OpenMouse commit `93c4cc601d448ea481eb59d7b785eec75ae16ec2` (`docs/rapoo-vt9-pro-testing.md`, `src/rapoo/index.ts`, `src/rapoo/index.test.ts`): documents `24AE:1205` (2.4 GHz receiver) and `24AE:4405` (wired USB).
  - User hardware diagnostic (`1.4.0-beta.6`): `24AE:1221` ("Rapoo Gaming Device") exposes collections `0001:0002 0001:0006 0001:0080 000C:0001 FF00:0002 FF00:0002 FF00:000E FF0B:0104`.
  - Issue `#1172` live 20s capture (`24AE:1601` `"Rapoo Gaming Device"`, `MI_01 Col05` `FF00:0002`, Input `0xBB` 7 bytes): 7 periodic frames (~3.00s cadence) `BB B0 43 DC 05 01 60` (`96%`, matching official A HUB ~96%), corroborated with `.ai/evidence/rapoohub/index-cgGQw9wn.js` `_F(n)` (`batteryValid === 1`, `batteryPercent`).
- Read-only protocol (strictly zero writes; no `0xBA` commands, no DPI writes):
  - **Primary Feature channel (`FF0B:0104`, `1221/1205/4405` only)**: `GET_FEATURE` Report ID `0x2A` (`42`), Windows buffer length `>= 10` (with leading report ID `0x2A` at `raw[0]`, e.g. `2a 01 00 00 04 11 20 00 00 62 00` or `2a 01 00 00 04 21 50 00 00 62 00`); `raw[9]` holds battery percent (`0..100`). Works even while the mouse is idle/asleep.
  - **Fallback passive Input channel (`FF00:000E`, `1221/1205/4405` only)**: passive listen for Input Report ID `0xBB` (`187`), length `>= 7`, `raw[0] == 0xBB`, `raw[1] == 0xB0`, `raw[5] in (1, 2)` (1=Wireless, 2=Wired), `raw[6]` holds battery percent (`0..100`).
  - **Passive-only channel (`FF00:0002`, `24AE:1200/1214/1244/1601/1851/185A`)**: proves `input_report_sizes` across all `FF00:0002` collections under the same USB parent (failing closed if any sibling lacks proven `input_report_sizes`), selects the unique collection proving Input `0xBB` (`>= 7` bytes, ignoring sibling `0xBC` 12B), and never opens `FF0B:0104` or `FF00:000E`. Issue `#2477` (`24AE:1851` Rapoo VT9S, `"Rapoo Gaming Device"`) confirmed the identical `MI_01` descriptor layout (`col04 FF00:000E BA/32`, `col05 FF00:0002 BB/7`, `col06 FF00:0002 BC/12`), enrolled as Grade C zero-write passive pending live hardware verification.
- Scope exclusions:
  - Unverified older VT9 PIDs (`24AE:1849`) remain excluded.
  - No DPI support in `rapoo_vt9` (`DPI_PROVIDERS` does not include `rapoo_vt9`).


## HyperX Cloud Flight S (0951:16EA)

- Verification grade: **C** (pending owner hardware confirmation; Issue `#1130` diagnostic `0951:16EA "HyperX Cloud Flight S" 000C:0001 000C:0001 FF13:0001`).
- Corroborated independent open-source protocol references:
  - `TERABAYTYCH/hyperx-cloud-flight-s-macos` (`42a73a93c0880f53738048da0e6070eb72cca40b`, `Sources/HeadsetMonitor.swift`)
  - `CubE135/hyperx-cloud-flight-s-battery-monitor` (`e2271dff2cc78006f509aebee6e0f65281e23f82`, `src/assets/js/classes/HyperX.js`)
  - `TheRealRazbi/hyperx-cloud-flight-s-battery-icon` (`cfddb9c30031e86b5ab5e78ff7d536728304dc90`, `headset_interface.py`)
- Bounded query (`engine/providers/hyperx_flight_s.py`):
  - Exact `0951:16EA` under resolved USB parent, unique `(0xFF13, 0x0001)` collection, runtime-proven Output report `06` (`>= 16` bytes) and Input report `0B` or `06` (`>= 8` bytes).
  - Sends only `06 00 02 00 9A 00 00 68 4A 8E 0A 00 00 00 BB 02` zero-padded to proven Output length (`output_report_length`).
  - Accepts replies matching either `input_report_sizes[str(rid)]` or Windows `input_report_length` zero-padded frames (`#1167`; `HeadsetMonitor.swift` documents Windows `hidapi` returning 62-byte padded `0x0B` frames despite a 12-byte report definition), where `raw[0] in (0x0B, 0x06)`, `raw[3] == 0x02`, `(raw[5], raw[6]) != (0, 0)`, `0 <= raw[7] <= 100`, suppressing `level == 0` when voltage `>= 3500 mV` (startup glitch), and treating `raw[3] == 0x01, raw[4] == 0x03` as power-off (`no reading`). Charging stays unknown; EQ/button/mic/7.1 packets are never sent.


## CHERRY MW5500 (046A:0133)

- Verification grade: **C** (pending owner hardware confirmation; Issue `#131` diagnostic `046A:0133 "MW5500 Dongle" FF00:0001 FF10:0001 FF11:0001 FFAA:0001`).
- Source: static extraction of CHERRY official web driver `https://utilitywebmw5500.cherry.cn/_next/static/chunks/app/page-2d87df2859342c64.js` (`getParam1Info`, `webhid_send_report2`, `loadMouseData`).
- Bounded query (`engine/providers/cherry_mw5500.py`):
  - Exact `046A:0133` under resolved USB parent, unique `(0xFF10, 0x0001)` collection, runtime-proven unnumbered Feature report `0` (`9` bytes) and unnumbered Input report `0` (`>= 10` bytes incl. Windows report-ID slot).
  - Sends only 9-byte Feature query `[0x00, 0x82, 0, 0, 0, 0, 0, 0, 0]` (`getParam1Info`) and reads one bounded Input reply (`input_report_length - 1` bytes).
  - Decodes `batt_byte = raw[8]`, `level = batt_byte & 0x7F` (`1..100`), `charging = bool(batt_byte & 0x80)`. Rejects zero/echo/out-of-range frames. No DPI, LED, macro, pairing, or configuration writes.


## Rapoo VT nrf54L passive read-only DPI (24AE:1412 & listed wireless IDs)

- Source: `.ai/evidence/rapoohub/index-cgGQw9wn.js` (`dy(n)` offset `227909`: `xCpiVal = kc(n, 2)` after report ID `07`) and real Issue `#120` capture `07 10 01 40 06 40 06 01 44 ...` (`0x0640 = 1600 DPI`).
- `engine/providers/rapoo.py` decodes current X DPI passively from `Report 07` bytes `3..4` (50..45000) and exposes it with `canSet = False` (`rapoo` stays excluded from `server.DPI_PROVIDERS`, strictly zero writes).
- Active EEPROM DPI stage switching (`Output 06 / Feature 08`, `write_eeprom 0xA5`) from A HUB remains disabled until real `24AE:1412` HID descriptor proof is captured for those reports (requested on `#1138`).


## Batch 1126 Device Fixes & Candidates (PR #1146 port, #1127, #1148)

- **Generic `05AC:024F` `"2.4G Dongle"` (`engine/providers/aula_keyboard.py`, `engine/topology.py`, hardened port of PR `#1146` by `@Nasak2`)**:
  - Grade **C** (contributor Windows 11 capture: `iface=3 FF60:0061` write `00 20 01 ... 21` -> `20 01 00 64 ... 85` = 100%, checksum `0x85`; sibling `MI_04` 65B returned `0f 01 01 11 ...` and stays excluded).
  - Strictly gated to `05AC:024F`, `"2.4G Dongle"`, `interface_number == 3` (`int`), `FF60:0061`, resolved USB parent, unique `MI_03` collection, and proven 33-byte unnumbered Report 0 I/O (`caps` or `_descriptor_fallback`). Displays neutral name `"2.4G 无线键盘（05AC:024F）"`.
- **ATK N9 V2 Ultimate / ULTRA (`373B:1262` / `12D6`, `#1127`, `engine/topology.py`, `engine/providers/atk_headset.py`)**:
  - Diagnosed from `#1127` (`atk_headset | unavailable | report sizes unproven`): C-Media/Bolutek `FF90:0001` declares `OutputReportByteLength = 64` with Constant items (`ob=ov=0`) or fixed-usage arrays. Added `allow_fixed_usage=True`, `_descriptor_fallback`, and strict `output_constant_only` proof for `(0x373B, 0x1262/0x12D6, 0xFF90, 0x0001)` (`Input 0x55` proven in `22..64` bytes, `output_report_length == 64`).
- **MCHOSE K7 Ultra (`3837:1001`, `#1127`, `engine/providers/mchose.py`, `engine/topology.py`)**:
  - Grade **C** read-only candidate (`allowUpdateDevice`-excluded in M HUB `main-DCRwBIvm.js`, wired to V2 `0x11 0x06` on `FF01:0001`). `#1127` confirms Windows collections `FF01:0001` & `FF0B:0104` on `"MCHOSE K7 Ultra"`.
  - Proves Feature Report `0x11` (`"17"` = `21` or `65` bytes; allows sibling Feature `0x12`) via HidP (`allow_fixed_usage=True`) or `_descriptor_fallback`; requires 2 consecutive identical valid `0x11 0xF9` replies (`vid in {0x3837, 0x5253}`); never opens `FF0B:0104`, never writes `0x12`, never enables DPI.
- **Angry Miao AM Infinity .97 (`0E8D:0703`, `#1148`, `engine/topology.py`, `engine/providers/am_infinity_97.py`, `engine/server.py`)**:
  - Enabled `allow_fixed_usage=True` on `0E8D:0703 FF13:0001`, relaxed `reports_proven()` to accept multi-report collections (`REPORT_BYTES <= length <= 4096` with `max(sizes.values()) == length` and proven OUT `06` / IN `07` == `62` bytes), and added `am_infinity_97` safe `diagnosticSummary` -> `errorCode` health projection in `server.py` (`+ declared=` proof notes).


## Batch 1126 Wave 2 — Backlog & Stock Resolution (#959, #966, #737, #1035)

- **Inphic IN9 SLE (`7768:642C` 2.4G / `7768:6D2C` wired, `#959`, Grade C, `engine/providers/inphic.py`)**:
  - Source: Contributor `@NJjojoj` hardware captures on both 2.4G SparkLink receiver and wired USB compared against official driver V1.0.1.2 (90% and 100%).
  - Protocol: Receive-only passive 64-byte Input Report ID `0x06` on `MI_01` `FFB2:0001` (`06 FA 03 00 00 03 <percent 1..100> <0|1> ...`), ~30s heartbeat; zero writes / zero Feature transfers; ignores transient `0%` link-handoff placeholders and excludes `7768:642E`.
  - Design: No local disk cache; keeps open per-parent handle across polls (`READ_WINDOW_MS = 1500` initial listen, `DRAIN_TIMEOUT_MS = 1` queued drain) and shares `"Inphic IN9 SLE"` across both links so `suppress_old_connections` folds the inactive link automatically.

- **AJAZZ AK980 PRO (wired `0C45:8039` / 2.4G `0C45:FEFE`, `#966`, Grade C, `engine/providers/ajazz_ak980.py`)**:
  - Source: Official web driver `https://ajazz.driveall.cn/custom-keys` (`layout-classic-CMxiG14P.js` `GET_DEVICE_INFO = 0x10`) + `@NJjojoj` hardware captures on both links (100%).
  - Protocol: Wired requires exact `"AK980 PRO"`, `MI_02` `FF68:0061`, proven unnumbered `0:65` I/O (`FF67:0061` is never opened). 2.4G requires all `FF60:0061` collections on the receiver to carry `"AJAZZ AK980 PRO 2.4G"` and narrows strictly to `MI_03` (`MI_04` junk frames excluded) with proven `0:65` I/O. Single 65-byte `00 AA 10 30 00 00 00 01 ...` write, validates `55 10` header + echoed `0C45:8039` fingerprint (`raw[12:16]`) + `workMode` (`0`/`2`) + `1..100%` (`0` = asleep/offline); `charging_known = False`.

- **MCHOSE A5 V2 Ultra (`3837:100C`, `#737`, `engine/server.py`, `scripts/GenericBattery.cs`)**:
  - Added `(A5V2_VID, A5V2_PID)` to `recognized_candidate_count("mchose", ...)`, projected the bounded 6-value `A5V2` failure enum (excluding `stable_reply_C_pending_hardware`) via `diagnosticSummary`, and rendered fixed `mchose` `ok`/`no_devices`/`A5V2` health rows in `FeedbackReport`.

- **XIBERIA K03S Wireless 7.1 (`36F9:C001`, `#1035`, Grade D `observedUnsupported`)**:
  - Hardware testing on `1.4.0-beta.6` & `1.4.1-beta.1` and owner verification against official `XIBERIA X HUB` both confirmed no PC battery support; removed `36F9:C001` from `engine/families/builtin/xiberia.json` and recorded Grade D `observedUnsupported` in `engine/compatibility.json`.

### VGN kc2 Mouse Receivers

- **Scope (`391D` 2.4 GHz receivers, Grade C)**:
  - Official VGN HUB bundle (`.ai/evidence/vgnhub/index-ZngoA_qG.js`, `customDeviceType: "vgn-kc2"`, `serveProvider: "kcMs2"`, `class mr`) maps nine wireless `0x391D` receivers exposing `FFC1:0001` (`65473:1`): `1A20` (`Dragonfly 3 Turbo`, `#856`, `mi_01`), `1A21` (`Dragonfly 3 Turbo+`, `#1153`, `mi_01`), `1A22` (`Dragonfly F1 V5 Turbo 2.4G`, `mi_01`), `1A23` (`Dragonfly F1 V5 Turbo+ 2.4G`, `mi_01`), `1A35` (`Dragonfly 3 MINI Turbo`, `mi_01`), `1A36` (`Dragonfly 3 MINI Turbo+`, `mi_01`), `1A3B` (`Dragonfly F1 V5 Air Turbo 2.4G`, `mi_01`), `1A3C` (`Dragonfly F1 V5 Air Turbo+ 2.4G`, `mi_01`), and `1A3E` (`Dragonfly 3 RT+`, `mi_02`).
- **Descriptor & Wire Protocol**:
  - Live `#856` 68-byte HID descriptor on `391D:1A20` interface 1 (`FFC1:0001`) proves Input `0xB4` (64 bytes incl. ID) & `0xB6` (21 bytes) and Output `0xB3` (64 bytes incl. ID) & `0xB5` (21 bytes), with no Feature reports.
  - `getDeviceInfo()` sends Output report `0xB3` (`179`), 63-byte payload `[0x06, 0x00 * 62]` (`64` bytes on wire). Reply on Input report `0xB4` (`180`) starts `B4 06` (`64` bytes); `battery = raw[20] & 0x7F` (`127 & e[19]` in WebHID payload), confirmed by `#856` live capture (`b406...3f...` = `63%`).
  - `0%` is treated as asleep/unready placeholder (`no_reading_reply`); `>100%` and wrong ID/command/length are ignored; `0xB5`/`0xB6` and DPI/config/DFU commands are never sent; charging is unknown (`charging_known = False`). Note `#1153` shows VGN VHUB `69%` on `391D:1A21`. [VGN HUB source evidence](.ai/evidence/vgnhub/index-ZngoA_qG.js) · [Issue #856](https://github.com/wushuai0802/myfinder-device-battery/issues/856) · [Issue #1153](https://github.com/wushuai0802/myfinder-device-battery/issues/1153)

### 1.4.1-beta.4 Device Batch Notes (`#1174`, `#1177`, `#1176`, `#1171`)

- **ATK A9 NANO (`373B:1216`, `#1174`, `engine/topology.py`, `engine/providers/pulsar.py`)**:
  - Issue `#1174` captured the exact 55-byte raw HID report descriptor for `373B:1216` `"NK mouse NANO dongle"` `FF05:0001`: Report ID `0x08` declares two 63-byte `Input(Data, Array)` items (127 bytes total) while Windows `HidP` reports `input_report_length = 64` (`collection maximum mismatch`), and Output `0x08` = 64 bytes. The reporter also confirmed the NANO read-only query `08 7D 72 02 00 01 07 01` returns `08 72 00 05 00 07 01 3F ...` (`63%`).
  - Added `(0x373B, 0x1216)` to the scoped `_descriptor_fallback` tuple, added `atk_nano_windows_report_candidate()` + `_windows_report_id_supported(hid, data, 0x08, 64)` verification setting `nano_windows_report_confirmed = True`, and taught `AtkNanoProvider._pick` to use that explicit confirmation without relaxing safety gates or mutating caller dicts. Remains Grade C (`待实机验证`).
- **Angry Miao AM Infinity .97 (`0E8D:0703`, `#1177`, `engine/providers/am_infinity_97.py`, `engine/server.py`)**:
  - Multi-report `FF13:0001` collections on Windows can report `input_report_length > 62` / `output_report_length > 62` while Report `06`/`07` sizes are 62 bytes. Updated `make_request`, `_is_report`, `report_payload`, `_drain`, and `_query` to pass and accept the collection's proven `output_report_length` / `input_report_length` while still bounding Report `07` payload extraction to 59 bytes (`REPORT_BYTES - 3`), increased response wait slightly (`1200 ms` / `40` reads), and projected sanitized `seen=ID/len` summaries on timeout.
- **Logitech HID++ `0x1001` `batteryVoltage` (`#1171`, `engine/providers/logitech.py`)**:
  - Decodes `flags & 0x07` when external power (`flags & 0x80`) is set per Linux `hid-logitech-hidpp.c` / Solaar: `1 = FULL` returns `(100, True)`, `2 = NOT_CHARGING` returns `(voltage_to_percent(mv), False)`, and `0 = CHARGING` (or unknown external-power codes) caps the discharge-curve estimate at `99%` (`min(voltage_to_percent(mv), 99), True`) so charging terminal voltage does not claim `≈100%` before firmware signals `FULL`.
- **Lunafury TYPE33EVO (`373E:0084`, `#1176`, Grade C, `engine/providers/lunafury.py`)**:
  - Static analysis of the official WebHID driver (`https://mouse.lunafury.games/`, `js/app.1700b96d.js` & `js/output.xvi3.min.js`, model `TYPE33` / `TYPE33_54H` binding `VIDWireless4K8K = 373E`, `PIDWireless4K8K = 0084`): selects the single collection among `FFA0:0001 / FFFF:0000 / FFFF:0001` whose runtime descriptor proves Feature report `0` = `65` bytes (requiring all present candidates to complete Feature proof first). Sends only read-only XVI `0x83` query `[0x00, 0x00, 0x00, 0x02, 0x02, 0x00, 0x83] + [0]*58`, polls `GET_FEATURE` Report `0`, validates `[0x00, 0xA1, ..., 0x02, ..., 0x83]` (65B or 64B payload), `charge in (0, 1)`, and `1 <= percent <= 100` (`0%` ignored as asleep/offline). Never sends bootloader (`0xB0`), firmware, DPI, LED, or config commands.


### 1.4.1-beta.5 Device Batch Notes (`#1186`, `#1174`)

- **MCHOSE A5 Ultra 2.4G (`0BDA:4762`, `#1186`, Grade C, `engine/providers/mchose.py`, `engine/topology.py`)**:
  - Official M HUB web bundle (`.ai/evidence/mhub/main-DCRwBIvm.js`, offsets `920294`, `1015470`, `1760119`, `1989494`, `934922`, `938135`) explicitly registers `{vendorId: 3034 (0x0BDA), productId: 18274 (0x4762), usagePage: 65281 (0xFF01)}` for `"A5 ultra"` / `"A5 Ultra"` using the V2 Feature `0x11` `0x06` (`mouseDeviceReadOrder` / `mouseDeviceReadParser`) exchange, while explicitly blocking `"G3 Mouse"` in `readCommandEntrance`.
  - Real Windows 11 hardware testing in `#1186` confirmed that `0BDA:4762` `"A5 ultra"` answers `SET_FEATURE`/`GET_FEATURE` `0x11 0x06` with `pay[0:2] = 0x0001` (not `0x5253`/`0x3837`) and `pay[2:4] = 0x4762` (PID self-check), reporting `pay[9]` battery percentage (`95% -> 93% -> 92% -> 91%`).
  - Implementation is strictly isolated to `(0x0BDA, 0x4762)` with case-insensitive trimmed product name in `{"a5 ultra", "mchose a5 ultra"}`, resolved `pnp:usb\vid_0bda&pid_4762\...` parent, unique `FF01:0001` collection, runtime Feature `0x11` proof (`21` or `65` bytes via `caps` or strict `_descriptor_fallback`), two consecutive identical replies matching `pay[2:4] == 0x4762` and `0..100%`, zero DPI/config writes, and immediate skip for every non-`4762` `0x0BDA` RealTek device.
- **ATK / VXE NANO (`373B:1216` & `373B:12F5`, `#1174`, Grade C — 用户实机验证 #1174, `engine/providers/pulsar.py`)**:
  - User hardware verification in `#1174` confirmed `v1.4.1-beta.4` reads live battery on `373B:1216` `"NK mouse NANO dongle"` (`percent: 51`, `online: true`, `sourceQuality: device_reply`, `pulsar health: state=ok`).
  - Added best-effort read-only BITMOUSE `GetBatteryChargingStatus` (`0x0F`, `08 85 72 02 00 01 0F 01` + 56 zero bytes) from official ATK Hub (`.ai/evidence/atkhub/chunks/filter-DJ0h7EXv.js`, `GetBatteryChargingStatus = 15`, `getPowerInfo` offset `45288`), executed on the already-open proven `FF05:0001` handle only after `0x07` succeeds (`250 ms` / `8` reads budget). Accepts only `status == 0`, `cmd == 0x0F`, `data_len >= 1`, `value in (0, 1)` (`1 = charging`, `0 = discharging`); silently degrades to `charging_known = False` without discarding the valid `0x07` battery level if a firmware does not reply or returns an error.


## HyperX Cloud Stinger Core Wireless DTS (`03F0:0A8E`, `03F0:0A93`, `0951:170B`)

- **Source & License**: Derived from MIT-licensed `davidsantanaalves/HyperBatteryMonitor` @ pinned commit `999d40bc1502d6e932c5c3df4e6a32d5f00c7158` (`Devices/CloudStingerCoreWirelessDevice.cs`), covering Kingston `0951:170B`, HP `03F0:0A93` (PR #6), and HP `03F0:0A8E` (PR #16; also observed in a MyFinder `1.4.1-beta.4` user report showing `03F0:0A8E "Hid Interface" 000C:0001 FF00:0001 FFC0:0001`).
- **Strict Gate (`engine/providers/hyperx_stinger_core.py`, Grade C)**:
  - Exact `(VID, PID)` pairs `(0x03F0, 0x0A8E)`, `(0x03F0, 0x0A93)`, `(0x0951, 0x170B)` only, unique `FF00:0001` collection per resolved `pnp:usb\vid_...&pid_...` USB parent, and runtime descriptor proof (`topology.py`) that Feature report `0xFF` (`255`) exists with length in `32..128` matching `feature_report_length`. `FFC0:0001` (mic/mute) and `000C:0001` are never opened.
  - Sends one read-only connection check Feature report (`FF 07 00 FD 04 00 00 02 82 03 05 29 0F 00 00 03 68 10 00 00`, zero-padded to proven length) without write retry. HP revisions poll `GetFeature(0xFF)` up to 10 × 20 ms skipping stale `raw[1:3] == 01 00`; Kingston reads once. If `raw[11] != 0x01`, stops immediately without sending the battery query.
  - When connected, sends one read-only battery query (`FF 07 00 FD 04 0C F1 02 01 04 F0 0C`, zero-padded). HP revisions require header `FF 12 05`. State byte `raw[9]`: `0x06` = 100% full (`charging = False`, exact), `0x05` = charging (`charging = True`, `about NN%`), `0x03` = discharging (`charging = False`, `about NN%`); `int16_le` millivolts at `raw[11:13]` must fall in `2500..5000` mV and map through the 11-knot piecewise-linear voltage curves. Pending real-hardware confirmation on MyFinder.

## VGN ryMs Wired Mode (`391D:1004` `#1203` and Official Siblings)

- **Source**: Official VGN HUB bundle (`.ai/evidence/vgnhub/index-ZngoA_qG.js`, `ryMs` driver `jc.GetPowerSupply = 138` (`0x8A`), `getMsPowerSupply()`, `sendCmd()`).
- **Protocol (`engine/providers/vgn_ry_ms.py`, Grade C)**:
  - Extends `vgn_ry_ms` with the 6 official wired `vgn-ry-mouse` PIDs paired with the existing 6 wireless receivers: `391D:1004` (`VGN 蜻蜓3 Pro Max`, `#1203`), `1008` (`Y2 V2 Pro Max`), `1015` (`F1 V2 Pro Max`), `1028` (`3 Ultra`), `102F` (`F1 V5 Ultra`), and `1048` (`F2 V2 Ultra`).
  - Wired PIDs strictly require `FFFF:0002`, `interface_number == 1`, HID path containing matching `vid_391d&pid_<pid>&mi_01&col01`, resolved non-`collection:` USB parent, unique collection, and proven unnumbered Feature report `0` of 65 bytes (`{"0": 65}`).
  - Sends one 65-byte Feature report `00 8A 00 00 00 00 00 75 00...` (`crc = 0xFF - 0x8A = 0x75`), waits 60 ms, reads `GetFeature(0, 65)`, rejects request echo and `0` placeholder, and extracts `1..100%` from `raw[2]` (WebHID `payload[1]`). `charging_known = False`; pending real-hardware verification.

## Batch 11-27 User Verification & Grade-D Updates (`#1176`, `#781` / `#1208`)

- **Lunafury TYPE33EVO (`373E:0084`, `#1176`, Grade C — 用户实机验证，#1176)**: Reporter verified `v1.4.1-beta.4` on real hardware (`69%`, confirming both everyday discharge and charging battery readings work normally). Remains Grade C per maintainer policy.
### iKF-V11 Pro (7.1) (`0E6A:0110`, Grade D Observed Unsupported)

- Two independent detailed diagnostics (`#781`, `#1208`) confirm `0E6A:0110` `"iKF-V11 Pro (7.1)"` exposes only USB Audio (`MI_00`) and standard Consumer Control (`000C:0001`) with zero vendor HID collections and no Windows Bluetooth battery/GATT property; official `hub.ikeepfun.com` binds only VID `38B1`. Recorded as Grade D `observedUnsupported` strictly scoped to `"iKF-V11 Pro (7.1)"` so unrelated `0E6A:0110` devices (such as `AULA-G7`) are unaffected. [Issue #781](https://github.com/wushuai0802/myfinder-device-battery/issues/781) · [Issue #1208](https://github.com/wushuai0802/myfinder-device-battery/issues/1208)


## XIBERIA K03S 2.4G (`36F9:C001`, `#1226` User Hardware Verification)

- **Source & Hardware Confirmation (`engine/families/builtin/xiberia_k03s_c001.json`, Grade C — 用户实机验证，#1226)**:
  - Reporter (`@wang39512`, follow-up to `#1035`) verified `36F9:C001` (`"XIBERIA K03S Wireless 7.1"`) on real Windows 11 hardware via `FF90:0001` (`0x55` 64-byte Input + Constant-only 64-byte Output, `_xiberia_constant_output_proven`, isolated in dedicated family `xiberia_k03s_c001` so `55 65 01` is never sent to `F008/F016/F002/F001` and `FF82:0001` is never opened).
  - Sending `55 65 01` (zero-padded to 64B, matching `fifine_ht6`) returns `55 65 <percent> <state>` (`79%` observed live; also explains `#528`'s `87%` reading): `state == 0x02` discharging (`1..100`, rejecting zero placeholder), `0x04` full (`100`), `0x1A` off/asleep, while `0x00`/`0x03` (external power/charging) carry no percentage and are safely ignored. Removed former Grade-D `observedUnsupported` entry. [Issue #1226](https://github.com/wushuai0802/myfinder-device-battery/issues/1226)

## ASUS ROG Pelta 2.4G (`0B05:1B84`)

- **Source & Protocol Facts (`engine/providers/asus_headset.py`, Grade C)**:
  - Corroborated independently across `seerge/g-helper` (local `.ai/evidence/g-helper/0bda6b55317f/app/Peripherals/Headset/Models/Pelta.cs` & `AsusHeadset.cs`, `0B05:1B84`) and `OthrineTM/pelta-control` (`5c690c1ea1bea18cc557da4df4bcb773a1b71086`, `pelta/device.py`, reverse-engineered from ASUS `AacAudioHal` `C_A501_Protocol`), plus `#1225` Windows diagnostic showing `0B05:1B84 "ROG PELTA (2.4GHz)"` with unique `FF00:0001` (`0B05:1B82` USB-C held pending Windows collection diagnostics).
  - Uses the exact same ASUS GearLink report `0xCC` read-only exchange as ROG Delta II (`0B05:1AFA`): `CC 12 07 00 00 ...` returns percentage at byte 6 (`0xFE` when offline, safely rejected by `<= 100`), and `CC 12 08 00 00 ...` returns charging flag at byte 5 (`0`/`1`). Requires resolved matching USB parent and proven `0xCC` input/output report sizes on `FF00:0001`. Pending real-hardware confirmation on MyFinder. [Issue #1225](https://github.com/wushuai0802/myfinder-device-battery/issues/1225)


## VGN V98Pro V4 / TIMI (`391D:2A03` `bykeyboard` 521B Feature)

- **Source & Protocol (`engine/providers/vgn_v4_keyboard.py`, Grade C)**:
  - Derived from official VGN HUB bundle (`.ai/evidence/vgnhub/index-ZngoA_qG.js`, `customDeviceType: "bykeyboard"`, `vendorId: 0x391D`, `usagePage: 0xFF60`, `usage: 0x0061`, `reportId: 0`): 2.4G receivers `391D:2A03` (`VGN V98Pro V4`, `#530`), `2A04`, `2A0A` (`TIMI`), and wired `200B`, `200C`, `201C` (`TIMI`).
  - Requires resolved matching `pnp:usb\vid_391d&pid_<pid>\...` parent, unique `FF60:0061` collection, and runtime descriptor proof (`topology.py`) of unnumbered Feature report `0` at 521 bytes (`{"0": 521}`, 1-byte Windows report-ID slot + 520-byte WebHID Feature payload).
  - Sends one read-only `getBattery()` Feature report (`00 87 00 00 01 00 02 00` zero-padded to 521 bytes, no write retry), waits 60 ms, reads `GetFeature(0, 521)`, validates `raw[0] == 0` and `raw[1] == 0x87`, rejects request echoes and zero placeholders, and reads `1..100%` from `raw[9]` (WebHID `A.getUint8(8)`). Official `getBattery()` does not invoke `parseChargingState()`, so `charging_known = False` pending `#530` real-hardware feedback. [Issue #530](https://github.com/wushuai0802/myfinder-device-battery/issues/530)

## ASUS ROG Azoth Extreme / SE & Strix Scope II 96 RX via OMNI (`0B05:1ACE`, `#1232`)

- **Source & Protocol (`engine/providers/asus_azoth.py`, Grade C)**:
  - Corroborated by local `seerge/g-helper` (`PeripheralsProvider.cs`, `Azoth.cs`, `StrixScopeII.cs`, `AsusKeyboard.cs`): OMNI paired-model IDs `0x1B42` (`ROG Azoth Extreme`, `#1232`), `0x1CF1` (`ROG Azoth Extreme SE`), and `0x1B7A` (`ROG Strix Scope II 96 RX Wireless`) inherit `AzothOmni` / `StrixScopeII96WirelessOmni` on `0B05:1ACE` (`MI_02&Col02`, report `0x02`, 64 bytes), querying `02 12 01` with percentage at `reply[6]`. Gated behind `Col01` `01 A0` paired-PID confirmation; charging stays `charging_known = False` (`_UNVERIFIED_CHARGING_NAMES`) until verified on hardware with charger toggled. [Issue #1232](https://github.com/wushuai0802/myfinder-device-battery/issues/1232)


## Batch 11-29 Candidate Extensions (`373B:11DC`, `373B:12D4`, `MCHOSE G9 PRO`)

- **ATK / VXE 8K NANO (`373B:11DC`, `#1240` / `#1241`, `engine/providers/pulsar.py` `AtkNanoProvider`, Grade C)**:
  - Official ATK HUB bundle (`.ai/evidence/atkhub/chunks/filter-DJ0h7EXv.js:88018`) registers `{vendorId:14139, productId:4572, usagePage:65285, usage:1, custom:{name:"NK mouse 8K NANO dongle", isNearlink:true}}` directly adjacent to `373B:1216` (`4630`, `"NK mouse NANO dongle"`).
  - `#1240`/`#1241` Windows diagnostics confirm `373B:11DC` (`NK_MOUSE_8K_NANO_DONGLE`) exposes the identical `FF05:0001 / FFB1:0001 / FFB3:0001` collection set (no `FF02:0002`). Added `0x11DC` to `NANO_PIDS`, `NANO_WINDOWS_REPORT_IDS`, and `engine/topology.py` (`(0x373B, 0x11DC, 0xFF05, 0x0001)` + `_descriptor_fallback` + `HidP_InitializeReportForID` confirmation); never falls back to legacy CompX `FF02:0002`. [Issue #1240](https://github.com/wushuai0802/myfinder-device-battery/issues/1240) · [Issue #1241](https://github.com/wushuai0802/myfinder-device-battery/issues/1241)
- **ATK N9 V2 PRO 2.4G Receiver (`373B:12D4`, `#1250`, `engine/providers/atk_headset.py`, Grade C)**:
  - Official ATK Hub 3.2.31 already established `373B:12D4` shares `controller:wo` / `model:"bolutek"` with `373B:1262` and `373B:12D6`; `#1250` now supplies real-hardware collection diagnostics (`373B:12D4 "ATK N9V2 PRO dongle" 000B:0001 000C:0001 FF82:0001 FF90:0001`). Enabled `0x12D4` in `atk_headset.py` and `topology.py` (with `allow_fixed_usage`, `output_constant_only`, and `_descriptor_fallback`), and added both `0x12D4` and wired `0x12D3` to `pulsar.ATK_HEADSET_PIDS` so CompX fallback never probes them. Wired `373B:12D3` stays unenabled. [Issue #1250](https://github.com/wushuai0802/myfinder-device-battery/issues/1250)
- **MCHOSE G9 PRO 2.4G (`291D:385D`, `#1245`, `engine/providers/mchose_headset.py`, Grade C)**:
  - Official M HUB bundle (`.ai/evidence/mhub/main-DCRwBIvm.js:607934`, `P8_MIN_RECEIVER_VERSION_BY_MODEL_KEY = {"MCHOSE G9 PRO": 6, "MCHOSE V9 PRO": 8}`; `p8VersionConfig` `versionDongle: "0006"`) confirms `MCHOSE G9 PRO` shares `291D:385D` BLK protocol with `MCHOSE V9 PRO` but has a lower receiver firmware floor (`0006` vs `0008`). Lowered the `FF22` firmware gate to `0006` exclusively for trimmed casefolded `"mchose g9 pro"` and display its card as `"MCHOSE G9 PRO"` while preserving V9 PRO's `0008` floor and keeping state `0x04` (full) restricted exclusively to `"mchose v9 pro"`. [Issue #1245](https://github.com/wushuai0802/myfinder-device-battery/issues/1245)


## Batch 11-29 Wave 2 (`MCHOSE G75 V2`, `ATK HECHI`, and `ATK HFD Keyboard`)

- **MCHOSE G75 V2 2.4G (`3837:3033`, `#1205`, `engine/providers/mchose_glw_keyboard.py`, Grade C)**:
  - Official live M HUB CZ SDK (`https://www.mchose.com.cn/cizhou/CZ_SHARED_DATA/main.045a01a94a9a3ff28f18.js`, `@119948`) registers `_identity: {vendorId: 0x3837, productId: 0x3033, productName: "MCHOSE G75 V2 2.4G"}` on the exact same GLW RF firmware (`e553557a_d8d9002e3131`) and `0001:0000` GLW read-only configuration path (`cmd 04` + `cmd 05`, `config[32]`) as `MCHOSE G87 V2 2.4G`.
  - `#1205` real-hardware Windows diagnostic confirms `3837:3033 "MCHOSE G75 V2 2.4G" 0001:0000 ... FF31:0074`. Extended `KeyboardProvider` (`engine/mchose_keyboard_hid.py`) with exact `products` map so `mchose_glw_keyboard` matches `"MCHOSE G75 V2 2.4G"` (displayed as `"MCHOSE G75 V2"`) alongside `"MCHOSE G87 V2 2.4G"` without overlapping `mchose_k99v3`, and added `(0x3033, "MCHOSE G75 V2 2.4G", 1, 0)` to `engine/topology.py`. Pending real-hardware verification. [Issue #1205](https://github.com/wushuai0802/myfinder-device-battery/issues/1205)
- **ATK A9 PRO MAX 8K / HECHI Receiver (`373B:1196` / `373B:1148`, `#1192`, `engine/providers/atk_hechi.py`, Grade C)**:
  - Official ATK HUB bundle (`.ai/evidence/atkhub/chunks/demoMode.store-DxbvbikM.js`, `qH` `@429432`, `Zd` `@397906`, `th` `@374500`, `Yo` `@414600`) registers `solutionProvider: HECHI` on `FFA0:0002`, Report ID `0x0B` (`11`), 63-byte payload (64 bytes on Windows including the numbered report-ID byte) for `373B:1196` (`ATK A9 PRO MAX 8K` receiver, `#1192`) and `373B:1148` (`ATK HECHI 1K Receiver`).
  - Requires resolved matching `pnp:usb\vid_373b&pid_<pid>\...` parent, unique `FFA0:0002` collection, and runtime descriptor proof of Report ID `11` at 64 bytes for both Input and Output (`allow_fixed_usage=True` + `_descriptor_fallback`). Sends one read-only `getMouseInfo` Output report (`0B 13` zero-padded to 64 bytes, no write retry), rejects request echo and unrelated/offline frames (`wireless_connected != 1` at `payload[19]` / `raw[20]`), and reads `batteryLevel` (`1..100` at `payload[17]` / `raw[18]`) and `batteryCharge` (`0`/`1` at `payload[16]` / `raw[17]`). Added `0x1196`, `0x1148`, and wired `0x1147` to `pulsar.ATK_DEDICATED_PIDS` so CompX fallback never probes HECHI devices. Wired `373B:1147` stays unenabled until wired diagnostics arrive. Pending real-hardware verification. [Issue #1192](https://github.com/wushuai0802/myfinder-device-battery/issues/1192)
- **ATK A87 PRO / A98 2.4G Keyboard (`373B:111F` / `373B:114E`, `#1206` & `#1247`, `engine/providers/atk_hfd_keyboard.py`, Grade C)**:
  - Official ATK HUB bundle (`.ai/evidence/atkhub/chunks/demoMode.store-DxbvbikM.js`, `c3` `@541986`, `P6`/`Ps` `@196447`/`@212426`, `XN` `@205153`, `ps.getPowerInfo` `@218783`, and `keyboard-info.util-BIIiAZ5K.js`) registers `solutionProvider: HFD` on `FF60:0061`, unnumbered Report ID `0`, 32-byte payload (33 bytes on Windows including the report-ID slot) for 2.4G keyboards `373B:111F` (`ATK A87 PRO`, `#1206` & `#1247`) and `373B:114E` (`ATK A98`).
  - Requires resolved matching `pnp:usb\vid_373b&pid_<pid>\...` parent, unique `FF60:0061` collection (sibling `FF59:0061` is never opened), and runtime descriptor proof of `input_report_length == output_report_length == 33` with `{"0": 33}` on both directions (`allow_fixed_usage=True` + `_descriptor_fallback`). Sends one read-only battery query (`00 02 96 24` zero-padded to 33 bytes, no write retry), reads the 32-byte unnumbered Input reply requiring `02 96 24` and rejecting request echo. Following official `ps.getPowerInfo()`, discharging (`raw[4] == 0`) reports `1..100%` from `raw[3]`, while charging (`raw[4] == 1`) reports `charging=True` with `level=None` (`level_unavailable=True`). Added `0x111F` and `0x114E` to `pulsar.ATK_DEDICATED_PIDS`. Pending real-hardware verification. [Issue #1206](https://github.com/wushuai0802/myfinder-device-battery/issues/1206) · [Issue #1247](https://github.com/wushuai0802/myfinder-device-battery/issues/1247)


## Batch 11-29 Wave 3 (`VGN vgn-y2` 12 Receivers, `MCHOSE G3 A`, and `05AC:024F` MCHOSE BY)

- **VGN `vgn-y2` Strict Report 08 / 17B Receivers (`3554:FB52` `#792` & 11 Official Siblings, `engine/providers/pulsar.py`, Grade C)**:
  - Official VGN HUB bundle (`.ai/evidence/vgnhub/index-ZngoA_qG.js`, `customDeviceType: "vgn-y2"`, `usagePage: 0xFF02`, `usage: 0x0002`, `receiver: true`, `reportId: 8`) lists the wireless receivers alongside already-shipped `3554:FB3E`/`FB49` and `391D:1A1A`:
    - `3554`: `FB52` (`VGN Y2 Master`, `#792`), `FB54` (`VGN Y2 Pro Max`), `FB4A` (`VGN UFO Pro`), `FB4B` (`VGN UFO Ultra`), `FB58` (`VGN Dragonfly 3 Master`)
    - `391D`: `1A05` (`VGN Dragonfly 3 Master`), `1A2F` (`VGN Dragonfly Y2 V2 MasterGT`), `102D` (`VGN Dragonfly F2 MasterGT`), `1A30` (`VGN Dragonfly F2 Turbo`), `1A31` (`VGN Dragonfly F2 Turbo+`), `1A32` (`VGN Dragonfly F1 V2 SE+`), `1039` (`VGN Dragonfly 3 MINI SE+`)
  - All 12 enter `STRICT_REPORT8_PREFIXES` (`pick_strict_report8` + `parse_fb49_power`: unique `MI_01` `FF02:0002`, resolved USB parent, runtime descriptor proof of Report `0x08` 17B Input & Output, request-echo rejection, payload length 2 or 4). Pending real-hardware verification. [Issue #792](https://github.com/wushuai0802/myfinder-device-battery/issues/792)
- **MCHOSE G3 A (`3837:4245`, `#801`, `engine/providers/mchose_g3v2.py`, Grade C)**:
  - `#801` confirms `3837:4245 "MCHOSE G3 A" ... FF01:0010 FF05:0002`; official M HUB (`.ai/evidence/mhub/main-DCRwBIvm.js@921070`, `@1025176`) routes `MCHOSE G3 A` on the same `3837:4245` `FF01:0010` 65B G-series protocol as `MCHOSE G3 V2`. Added exact product name `"MCHOSE G3 A"` (`PRODUCTS` + `device_name()`) and updated `topology.py` to keep non-G3 V2/A names blocked. Pending real-hardware verification. [Issue #801](https://github.com/wushuai0802/myfinder-device-battery/issues/801)
- **MCHOSE BY `05AC:024F` Receiver (`#688` `MCHOSE K99 V2`, `engine/providers/mchose_by_keyboard.py`, Grade C)**:
  - `#688` confirms `05AC:024F "2.4G Wireless Receiver"` (`FF02:0002` + `FF04:0002`, 20B BY); official M HUB (`.ai/evidence/mhub/main-DCRwBIvm.js@916559`) explicitly matches `vendorId === 0x05AC && productId === 0x024F && usagePage in (0xFF00, 0xFF04)`, and `MODEL_CODES` already carries `"0300000001df": "K99_V2"`.
  - Four-layer safety gate protects unrelated `05AC:024F` keyboards (Apple/QMK/Keychron/AULA): (1) `topology.py` only inspects `FF04:0002`/`FF02:0002` when `product_string in ("2.4G Wireless Receiver", "MCHOSE 2.4G Wireless")`; (2) `mchose_by_keyboard` requires unique `FF04:0002` and proven bidirectional Report `0x13` = 20B (`{"19": 20}`); (3) `0x05` model identification MUST match `MODEL_CODES` (no VGN generic fallback); (4) `(0x05AC, 0x024F)` remains in `known_ids.SHARED_UNINDEXED`. Pending real-hardware verification. [Issue #688](https://github.com/wushuai0802/myfinder-device-battery/issues/688)
## Sony DualSense / DualShock 4 Receive-Only Gamepad Battery

- **Source & Protocol (`engine/providers/sony_gamepad.py`, Grade C)**:
  - Strictly derived from Linux kernel `drivers/hid/hid-playstation.c` (`dualsense_parse_report`, `dualshock4_parse_report`, `ps_check_crc32`).
  - Covers exact VID `0x054C` PIDs `0x0CE6` (`Sony DualSense`), `0x0DF2` (`Sony DualSense Edge`), `0x05C4` and `0x09CC` (`Sony DualShock 4`) on unique `(0x0001, 0x0005)` Gamepad collection.
  - Zero writes and zero Feature reports are ever sent; `topology.py` performs input-only report proof (`byte_report_sizes(..., 0, allow_fixed_usage=True)` + `_descriptor_fallback(..., ("input",))`). USB requires proven Input `0x01` = 64B (`raw[53]` DualSense / `raw[30]` DS4); Bluetooth requires proven full Input `0x31` = 78B (`raw[54]` DualSense) or `0x11` = 78B (`raw[32]` DS4) with IEEE CRC32 (`seed = 0xA1`) verification over `raw[:-4]`.
  - Uses bounded brief per-poll read (250 ms / 16 reads) and closes the HID handle immediately to avoid interfering with Steam or games. Pending real-hardware verification on MyFinder.


## Batch 11-29 Wave 5 (`iKF-V11 Pro 2.0/Pro+`, `PMO Aurora 80 / P75 / Wave75 / PMO 80`, `Thunderobot ML6PRO`, and `JBL Quantum TWS`)

- **iKF LinkCodec Headset (`38B1:3419` `#1253/#1219/#1086` & `38B1:3412`, `engine/providers/ikf_headset.py`, Grade C)**:
  - Official `hub.ikeepfun.com` web bundle (`index-Db3a7n1d.js`) defines LinkCodec over `FF00:0001` (`OUT 0x02` / `IN 0x03`, 64 bytes), querying read-only `get_battery` (`[0xFA, 0x0C]` wrapped in `FF 00 02 FA 0C AA` inside transport frame `55 80 00 06 00 ...`) and decoding attribute `12` (`{left, right, case, charging}`). Never opens `FF02:0002`, requires proven `IN 0x03 = 64B` and `OUT 0x02 = 64B`, rejects echoes/zero placeholders, and leaves `charging_known = False` pending hardware validation. [Issue #1253](https://github.com/wushuai0802/myfinder-device-battery/issues/1253) · [Issue #1219](https://github.com/wushuai0802/myfinder-device-battery/issues/1219)
- **PMO RDR Keyboards (`36B0:3002` `#1197` & USB `3004/302B/3009/3012`, `engine/providers/pmo_keyboard.py`, Grade C)**:
  - Official `pmohub.cn` web bundle (`app/page-a4a04d6657717ec2.js`, module `79318`) defines the 65-byte unnumbered Report `0` RDR protocol on `FF60:0061` (`RDR_MAGIC = 0xAA`, `SUCCESS_FLAG = 0x55`; disjoint from `rainyrt.py` 257-byte reports). Requires `{"0": 65}` bidirectional proof; on shared receiver `36B0:3002` (kept in `known_ids.SHARED_UNINDEXED`), strictly runs `CMD_GET_DEVICEINFO` (`0x12`) and checks `keyboardType` in `{101: Aurora 80, 102: PMO P75, 103: Wave75, 151: PMO 80}` before querying `CMD_GET_BATTERY_STATUS` (`0x30`, `level = raw[8]`, `charging = raw[9]`), always closing with `CMD_STOP_COMM` (`0x11`). Pending real-hardware validation. [Issue #1197](https://github.com/wushuai0802/myfinder-device-battery/issues/1197)
- **Thunderobot ML6PRO (`3554:F54F`, `#1234` / `#607`, `engine/providers/pulsar.py`, Grade C)**:
  - `#1234` confirms `3554:F54F "2.4G Wireless 8K Receiver"` exposes `FF02:0002 FF03:0000 FF04:0002`. Added to `STRICT_REPORT8_PREFIXES` (`THUNDEROBOT_STRICT_IDS`) and `topology.py`: sends CompX read-only Report `0x08` query only when `MI_01` `FF02:0002` proves exact bidirectional Report `08` = 17B; otherwise fails closed with zero I/O. Pending real-hardware validation. [Issue #1234](https://github.com/wushuai0802/myfinder-device-battery/issues/1234)
- **JBL Quantum TWS (`0ECB:208A`, `#1234`, `engine/providers/jbl.py`, Grade C)**:
  - `#1234` confirms `0ECB:208A "JBL Quantum TWS"` exposes `FF13:0001` matching `0ECB:2088` (`JBL Quantum 910 Wireless`). Enabled receive-only (`zero writes`) passive listening strictly on `FF13:0001` (no fallback to `000C:0001`, ignoring `0%` placeholders) pending real-hardware validation. [Issue #1234](https://github.com/wushuai0802/myfinder-device-battery/issues/1234)


## Batch 11-29 Wave 6 (`DARKRIM SHADOW`, `Razer Barracuda X (2022)`, and `EWEADN X23 Pro` retained passive handle)

- **DARKRIM SHADOW 2.4G Headset (`3654:6901`, `#1276` / `#617` / `#860`, `engine/providers/darkrim_headset.py`, Grade C)**:
  - Protocol derived from [BrimDeck Darkrim.cs](https://github.com/MoFeng2223/BrimDeck/blob/f1510d09677492a13a31d26bc37c3509da1b818f/src/BrimDeck.Core/Brands/Darkrim.cs) (MIT; referencing vigil-watt's measured capture `FE 00 11 00 03 00 00 03 00 01 01 5A 98 B4` = 90%).
  - Requires resolved `pnp:usb` parent for `3654:6901`, unique `FF02:0002` on `interface_number == 3` (isolating from the second `FF02:0002` interface seen in `#1276`/`#617`/`#860`), and exact bidirectional unnumbered 65-byte report proof (`{"0": 65}`).
  - Sends one read-only `GetBasicInfo` query (`00 FE 00 10 00 02 00 00 03 00 09 01 00 E2 3C` padded to 65B), validates `FE <seq> 11` notices with CRC-16/CCITT-FALSE (`0x1021` / `0xFFFF`), rejects echoes and all-zero unlinked frames, and stands aside without opening the receiver whenever `DARKRIM.exe` is running on Windows to avoid link resets. Pending real-hardware validation. [Issue #1276](https://github.com/wushuai0802/myfinder-device-battery/issues/1276) · [Issue #617](https://github.com/wushuai0802/myfinder-device-battery/issues/617) · [Issue #860](https://github.com/wushuai0802/myfinder-device-battery/issues/860)
- **Razer Barracuda X (2022) 2.4G YS-Tech (`1532:0550`, `#1275`, `engine/providers/barracuda_x.py`, Grade C)**:
  - Protocol derived from [nightdevx/barracuda-x-battery](https://github.com/nightdevx/barracuda-x-battery/blob/main/barracuda.py) (MIT, verified on a real `1532:0550` receiver; YS-Tech framing also in [mehdibouchami/razer-barracuda-x-battery](https://github.com/mehdibouchami/razer-barracuda-x-battery/blob/main/src/Protocol.cs), MIT).
  - Scoped strictly to `1532:0550` (YS-Tech bridge) on unique `FF00:0001` with proven bidirectional Report ID `0x02` = 64B (`1532:0552` Macronix excluded due to undocumented app-mode undo; `barracuda.py` `1532:053A` untouched).
  - Wraps Airoha `50 41` commands in 64B YS-Tech frames (`[02, 80, len, crcLo, crcHi, payload...]`, CRC-16/XMODEM) with `get_input_report(0x02, 64)` `'O'`/`'F'` ACK handling; symmetrically enters remote mode (`E1 01`), queries read-only `BATTERY (0x21)` and `CABLE (0x2A)` only after `status == 0` ACK, and unconditionally exits remote mode (`E1 00`) in `finally:`. Pending real-hardware validation. [Issue #1275](https://github.com/wushuai0802/myfinder-device-battery/issues/1275)
- **EWEADN X23 Pro 2.4G (`04F3:026F`, `#1252`, `engine/providers/eweadn_x23.py`, Grade C)**:
  - Upgraded from open-and-close 1.2s per-poll read (which frequently missed the receiver's ~5s passive push cadence on `1.4.0`) to a retained read-only passive handle matching `rapoo.py` (`_listen` on first open, `_drain` on subsequent polls, historical status on silence until unplug/proof loss, zero writes and zero Feature requests). [Issue #1252](https://github.com/wushuai0802/myfinder-device-battery/issues/1252)


## AULA V3 SE 2.4G (`3554:F5D5`)

- **Source & Evidence (`engine/providers/pulsar.py`, Grade C — user hardware capture, `#165` / `#486` / `#503`)**:
  - User hardware report on Windows 11 (`v1.4.0` embedded Python + `hid_inventory.py`) confirmed `3554:F5D5` (`"2.4G Wireless Receiver"`, mfr `"CX"`) exposes `MI_01 Col05` `FF02:0002` with exact bidirectional Report `0x08` = 17 bytes.
  - Real hardware replies to `08 04 ... 49` passed CompX `0x55` checksum and showed live discharge over time:
    - `08 04 00 00 00 02 4b 00 0f 8d 00 00 00 00 00 00 60` (`75%`, `3981 mV`)
    - `08 04 00 00 00 02 46 00 0f 8d 00 00 00 00 00 00 65` (`70%`, `3981 mV`)
  - Added to `AULA_STRICT_IDS` / `STRICT_REPORT8_PREFIXES` (`pick_strict_report8` + `parse_fb49_power`) and `topology.py` descriptor proof so `3554:F5D5` opens only when `MI_01` `FF02:0002` proves Report `08/17B` on a resolved USB parent; `charging_known` stays `False` and DPI remains disabled pending charging/sleep comparison against official software. (Same report also confirmed MCHOSE G87 `41E4:2001` already works out of the box via `mchose_by_keyboard`, model code `03000000021c`, reading `100%`.)


## Keyboard Receiver Fixes (AJAZZ AK980 PRO 33B, VGN V98Pro V4 64B vendor-bytech, AULA MI_03 / MINI 60 HE Pro)

- **AJAZZ AK980 PRO 2.4G (`0C45:FEFE`, `engine/providers/ajazz_ak980.py` + `engine/topology.py`, Grade C)**:
  - Real user `myfinder-hid-inventory.txt` (`1.4.1-beta.11`, firmware `0136`) confirmed `0C45:FEFE "AJAZZ AK980 PRO 2.4G"` exposes `MI_03` (`FF60:0061`, `col=None`) with `InputReportByteLength=33` / `OutputReportByteLength=33` (`{"0": 33}`) and `MI_04` (`FF60:0061`, `col=None`) with `65B` junk frames.
  - Updated `ajazz_ak980.py` and `topology.py` to accept equal descriptor-proven `(33, 65)` unnumbered I/O on 2.4G `MI_03` (wired `0C45:8039` stays strictly 65B; `MI_04` remains excluded) and send/read using the proven report length (`33B` write / `32B` read or `65B` write / `64B` read).
  - **2026-11-30 Real-Hardware Follow-Up (`v1.4.1-beta.14`)**: Live hardware test on `0C45:FEFE` `fw 0136` (`MI_03` 33B + `MI_04` 65B) proved `MI_04` only emits `0f 01 01 11` junk while `MI_03` echoed non-Sonix `AA 10` frames with a tail additive checksum (`sum(bytes[:31]) & 0xFF`), and immediately answered the documented Sonix 33B query `00 20 01 00...00 21` (BrimDeck `SonixQuery.cs` @ `f1510d0` / official Sonix driver `0x435eb0`) with `20 01 00 62 00...00 83` (**98%**, matching the keyboard's TFT full-battery indicator; `charging_known` stays `False`). Updated `ajazz_ak980.py` so 33B 2.4G `MI_03` queries Sonix `20 01` first (treating `0` as asleep/echo with no fallback write) and falls back once to official 32B Huafenda `00 AA 10 18 00 00 00 00` (from `ajazz.driveall.cn` `layout-classic-CMxiG14P.js` `NX`/`PX`) only if no valid Sonix frame arrives; 65B links remain unchanged.
- **VGN V98Pro V4 / TIMI (`391D:2A03 / 2A04 / 2A0A / 200B / 200C / 201C`, `#530` / `#702` / `#447` / `#567` / `#949`, `engine/providers/vgn_v4_keyboard.py` + `engine/topology.py`, Grade C)**:
  - Re-examination of `#530` real `391D:2A03` USBPcap (`pkt#22`) showed `MI_03` (`FF60:0061`) uses `EP 0x84 IN 64B` + `EP 0x04 OUT 64B` (36B HID report descriptor), not 521B Feature reports.
  - Live official VGN HUB (`https://hub.vgnlab.com/assets/vendor-bytech-Chc84dq5.js`, `class xs` -> `nA.getBatteryStatus()` / `un` protocol) proved V98Pro V4 uses the **64-byte Output/Input** `vendor-bytech` protocol (1B non-zero numbered `reportId` from `outputReports[0]` + 63B `totalPacketSize` body, `cmd=0x87`, outbound tail checksum `(255 - ((rid + sum(body[:62])) % 256)) & 0xFF`; inbound `isValidResponse` checks `cmd=0x87/param=0/total=1/cur=0`, `2 <= data_len <= 56`, `level = body[6]`, `charging = bool((body[7] & 0xF0) >> 4)`, skipping unsolicited bubble events `0xFE`/`0x98`/`0x94`).
  - Rewrote `vgn_v4_keyboard.py` and `topology.py` from the misattributed 521B Feature class to the real 64-byte Output/Input `vendor-bytech` protocol (`charging_known` stays `False` pending `#530` real-hardware verification).
  - **2026-11-30 Real-Hardware Follow-Up (`v1.4.1-beta.13`)**: Live test on real `391D:2A03` (fw `0107`, Report ID `0x09`, 64B I/O) exposed two critical issues: (1) `dev.read(..., 0)` without `set_nonblocking(True)` blocks indefinitely in Windows `cython-hidapi` (fixed across `vgn_v4_keyboard`, `pmo_keyboard`, `logitech_centurion`, and `astro` by using `timeout_ms=1` plus a static gate in `tools/check_code_hygiene.py`); (2) VGN HUB (`index-t0bwHwFj.js` + `vendor-bytech-Chc84dq5.js` `class gi` / `class hi`) instantiates `2A03`/`2A04`/`2A0A` with `connectType: Wireless8K`, which wraps the 64-byte `[rid] + un_body63` inner packet into `0x66` (`102`) Wireless8K frames (`maxByteSize=20`, `validDataSize=14`, 5 frames with 3-bit `syncFlag`, additive checksum `sum(frame) & 0xFF`, and bidirectional `length=0` ACK frames), whereas wired `200B`/`200C`/`201C` send the 64-byte report directly. Implemented full bounded `Wireless8K` `0x66` framing & ACK reassembly for `2A03`/`2A04`/`2A0A`.
- **AULA Keyboards (`engine/providers/aula_keyboard.py`, `engine/providers/aula_f99max.py`, `engine/topology.py`, Grade C)**:
  - Narrowed multi-collection `FF60:0061` Sonix receivers (`F87ProV2` / `MINI 60 HE PRO` on `0C45:FEFE` and `F99 MAX` on `05AC:024F`) strictly to `interface_number == 3` (`MI_03`) before uniqueness checks so sibling `MI_04` (`65B` junk) cannot trigger false ambiguity rejection while duplicate `MI_03` still fails closed.
  - Matched `"MINI 60 HE Pro Dongle"` / `"MINI 60 HE PRO Dongle"` case-insensitively (`.casefold()`) across `aula_keyboard.py` and `topology.py`.



## Misiom Scorpio 2.4G (`3206:7015`, `#383`, vendor driver control interface)

- **Misiom Scorpio (`3206:7015`, `#383`, `engine/providers/misiom_scorpio.py`, Grade C)**:
  - `#383` in-app diagnostics report `3206:7015 "Misiom-Scorpio"` exposing only `000B:0005`, `000C:0001`, `FF02:0001` and `FF02:0002` HID collections, none of which carry a battery channel. The receiver is an XMOS-based vendor audio device, so the reading goes through the installed Misiom Windows audio driver instead of HID: the provider lists present interfaces for `KSCATEGORY_AUDIO` `6994ad04-93ef-11d0-a3cc-00a0c9223196` (`...\\xmosctl`) and the vendor Control interface `50894fa4-9206-4a91-8728-cf6f268f271d` (`...\\control`), keeps only paths whose `pnp:usb\\vid_3206&pid_7015&mi_00#` parent matches an enumerated `Misiom-Scorpio` receiver, and requires exactly one such path per physical receiver.
  - One read-only query per poll: opens the interface read/write and issues IOCTL `0x2214D3` with a 128-byte request beginning `17 43 17 87 00 00 01`; the reply must start with `87` followed by a level in `1..100` (`0` is the vendor software's uninitialized placeholder), otherwise no reading is reported. Charging stays unknown. Without the vendor driver no interface matches, so the provider performs zero I/O and reports nothing rather than guessing.
  - A contributor hardware comparison matched O HUB 1.1.1 at 89%; a re-check on current `main` returned 85% against O HUB 89%, and the shared-driver write path has not been co-existence tested, so the reader stays **Grade C** pending maintainer real-hardware validation. [Issue #383](https://github.com/wushuai0802/myfinder-device-battery/issues/383)


## Batch 11-30 Devices (`Misiom Scorpio` hardening, `PMO Wave75` 33B, `Logitech G522 LIGHTSPEED`, and `Astro A50 Gen 4`)

- **Misiom Scorpio (`3206:7015`, `#383`, PR #1277 follow-up hardening, `engine/providers/misiom_scorpio.py` + `engine/server.py`, Grade C)**:
  - Applied cross-vendor audit hardenings after merging community PR #1277: copy `_BATTERY_REQUEST` into a fresh mutable `ctypes.create_string_buffer` per `METHOD_NEITHER` IOCTL call (preventing driver in-place mutation of immutable Python `bytes`), explicitly set `verification_level="C"` and `connection_known=True`, add `"misiom_scorpio"` to `server.NO_CHARGING_EVIDENCE`, lazily cache `kernel32` with an explicit `sys.platform == "win32"` guard, and expand negative/edge unit tests.
- **PMO Wave75 / `36B0:3002` 33-byte RDR 2.4G (`#1288` / `#1289`, `engine/providers/pmo_keyboard.py` + `engine/topology.py`, Grade C — user hardware capture 89%)**:
  - Real Windows 11 capture on `36B0:3002` (`"Wireless 2.4G Dongle"`, `RDMCTMZT`) confirmed `FF60:0061` uses 33-byte unnumbered bidirectional reports (`{"0": 33}`, 32B payload) with the exact same RDR command header (`aa 10 00 00 1a`, `aa 12 00 00 1a`, `aa 30 00 00 18` -> `aa 30 00 00 18 00 00 55 59 00` = `89%`, not charging).
  - Because this 2.4G firmware leaves `frame[19]` (`keyboardType`) at `0x00` while echoing `aa bb b0 36 09 30` (`VID=0x36B0, PID=0x3009` = Wave75) at `frame[8:14]`, `pmo_keyboard.py` now accepts equal proven `(33, 65)` unnumbered reports, drains stale queued frames before `START_COMM`, and falls back to matching `AA BB <VID LE> <PID LE>` against known `USB_PIDS` when `keyboardType == 0`.
- **Logitech G522 LIGHTSPEED (`046D:0B18`, `#1285` / `#1286`, `engine/providers/logitech_centurion.py` + `engine/topology.py`, Grade C)**:
  - Derived from [Sapd/HeadsetControl `logitech_g522_lightspeed.hpp`](https://github.com/Sapd/HeadsetControl/blob/master/lib/devices/logitech_g522_lightspeed.hpp) and `logitech_centurion_protocol.hpp` (GPLv3, protocol facts only; corroborated by `#1286` real `hid_inventory.py` showing `FFA0:0001` Input/Output 64B).
  - Strictly gated on resolved `pnp:usb` parent for `046D:0B18`, unique `FFA0:0001` collection, and runtime descriptor proof of bidirectional 64-byte Report ID `0x50` (`{"80": 64}`). Uses 2-byte prefix `[0x50, 0x23]`, direct `Root.getFeature` lookups (`0x0003` Centurion bridge -> `0x0104` CenturionBatterySoc), and bridge disconnect event handling (`[bridge, 0x00, 0x00, 0x00]`). Read-only queries only; pending real-hardware validation.
- **Astro A50 Gen 4 (`9886:002C`, `#1287`, `engine/providers/astro.py` + `engine/topology.py`, Grade C)**:
  - Derived from [Sapd/HeadsetControl `logitech_astro_a50_gen4.hpp`](https://github.com/Sapd/HeadsetControl/blob/master/lib/devices/logitech_astro_a50_gen4.hpp) (commands from MIT `eh-fifty`, also corroborated by BrimDeck MIT `AstroA50Gen4.cs`, matching `#1287` `9886:002C "Astro A50" FF32:0074`).
  - Strictly gated on resolved `pnp:usb` parent, unique `FF32:0074` collection, and runtime descriptor proof of bidirectional 64-byte Report ID `0x02` (`{"2": 64}`). Drains stale frames, queries read-only `0x54` (`STATUS_LINKED` bit 1) to avoid stale base-station cache when the headset is off, then queries read-only `0x7C` (`bits 0..6` = `1..100%`, `bit 7` = charging; `charging_known` stays `False` pending real-hardware validation).


## ASUS GearLink ROG OMNI Wireless Keyboards (`0B05:1ACE`, `#1310`)

- **Source & Protocol (`engine/providers/asus_azoth.py`, Grade C)**:
  - Corroborated directly from official ASUS GearLink web bundles (`https://gearlink.asus.com/view/<pid>/manifest.json`, `6862` OMNI `SUPPORT_DEVICES`, and per-model keyboard `fetchPowerInfo()`): every listed wireless keyboard issues `sendCommandWithResponse(18, 1, 0, new Uint8Array(16))` (`02 12 01` on Windows OMNI `MI_02&Col02` `FF00:0001` 64B) and parses WebHID `e[5]` (`reply[6]` with report ID) as battery percentage and `e[8] === 1` (`reply[9]`) as charging.
  - Added official GearLink OMNI wireless keyboard PIDs (all kept in `_UNVERIFIED_CHARGING_NAMES` -> `charging_known = False` pending real-hardware verification):
    - `0x1CEA` (`ROG Strix Morph 96 Wireless` / ROG 术士 98, `#1310`), `0x1E0C` (`ROG Strix Morph 96 X Wireless`), `0x1E5D` (`ROG Strix Morph 96 Wireless PBZ`)
    - `0x1C25` (`ROG Azoth X`), `0x1C12` / `0x1EC3` (`ROG Azoth 96 HE`), `0x1DA0` (`ROG Azoth II`), `0x1DA4` (`ROG Azoth Extreme Edition 20`)
    - `0x1C31` (`ROG Falcata`), `0x1DF1` / `0x1E3D` / `0x1E3E` (`ROG Falchion Ace 65 HE Wireless`), `0x1E05` / `0x1E41` / `0x1E42` (`ROG Falchion Ace TKL HE Wireless`), `0x1D6A` (`ASUS TX75 Analog Gaming Keyboard`)
  - `0x1D47` (`PROART KEYBOARD KD300`, `controlUsage = 2` on `ASUSOMNI 0x1D54`) is intentionally excluded from `0B05:1ACE` (`FF00:0001`).
  - Synced `_MOUSE_PIDS` with the latest GearLink OMNI wireless mouse PIDs (`0x1C6B`, `0x1D4E`, `0x1D7C`, `0x1DBF`, `0x1DC2`, `0x1DE0`, `0x1E32`, `0x1E4B`, `0x1E4F`, `0x1E52`) so keyboards sharing an OMNI receiver with newer ROG mice are not rejected during `01 A0` pair-slot validation (`asus_azoth` never opens or queries the mouse channel). [Issue #1310](https://github.com/wushuai0802/myfinder-device-battery/issues/1310)


## Batch 11-30 Evening Triage (`VGN DragonFly F1 SE 3554:FB50` and `MCHOSE K7 V2 Ultra+ 3837:1014` V3 Siblings)

- **VGN DragonFly F1 SE (`3554:FB50`, `#509`, `engine/providers/pulsar.py` + `engine/topology.py`, Grade C — user hardware capture)**:
  - Corroborated by official VGN HUB (`index-Cw5Cr2W_.js` SHA-256 `616e521aaf2e...` / local `.ai/evidence/vgnhub/index-ZngoA_qG.js`: `vendorId: 0x3554, productId: 0xFB50, usagePage: 0xFF02, usage: 0x0002, customDeviceType: "vgn-f1-pm", productName: "VGN F1 SE", receiver: true, reportId: 8`) and `@downloadthisvideo`'s Windows hardware capture (`3554:FB50 "VGN DragonFly F1 SE"`, `MI_01` `FF02:0002`, bidirectional Report `08` = 17B via raw descriptor fallback `{"8": 17}`).
  - Real-hardware capture verified `08 04 ... 49` -> `08 04 00 00 00 02 32 00 0F 0C ... FA` (`50%`, `3852 mV`, discharging), charging progression `55% / 65% / 75% / 95%` (`byte[7] == 0x01`, `3937..4145 mV`), full charge `100%` (`byte[7] == 0x00`, `4136 mV`), and sleep silence (mouse asleep -> no reply, receiver stays greyed out). Enrolled in `VGN_F1_STRICT_IDS` / `STRICT_REPORT8_PREFIXES` (`pick_strict_report8` + `parse_fb50_power`, `charging_known = True`, DPI disabled, Grade C). [Issue #509](https://github.com/wushuai0802/myfinder-device-battery/issues/509)
- **MCHOSE K7 V2 Ultra+ & Official M HUB `4116/4120` V3 Siblings (`3837:1014` / `3837:1018`, `#1320` / `#1057`, `engine/providers/mchose.py`, Grade C)**:
  - Local official M HUB (`.ai/evidence/mhub/main-DCRwBIvm.js`, `mouseDiffConfig` & `newMouse3955`) registers `MCHOSE K7 V2 Pro`, `K7 V2 Pro+`, `K7 V2 Ultra`, `K7 V2 Ultra+` (`#1320` / `#1057`), `A7 V3 Magnetic`, `K5 Pro`, `K5 Ultra`, and `R7 Ultra` on the exact same `["4116" (0x1014), "4120" (0x1018)]` V3 8K receiver family as `MCHOSE A7 V3 Ultra+` / `A7 V3 Pro`.
  - `#1320` real Windows diagnostics confirm `3837:1014 "MCHOSE K7 V2 Ultra+"` (`MI_02` `FF01:0001`, 4D 64B reconstructed Windows descriptor) was skipped only by the `V3_WINDOWS_REPORT_PRODUCTS` name allow-list. Extended `V3_WINDOWS_REPORT_PRODUCTS` with these 8 M HUB-verified `4116/4120` models while keeping WCH/other models (`MCHOSE V7 Pro`, etc.) excluded. Pending real-hardware verification. [Issue #1320](https://github.com/wushuai0802/myfinder-device-battery/issues/1320)


## AULA F87 Pro V2 C (`38A6:2712` / `0C45:FEFC`, PR #1325)

- **Source & Protocol (`engine/providers/aula_f87v2c.py` + `engine/topology.py`, Grade C)**:
  - Contributed by `@liuqingang940-cyber` (PR #1325) with live Windows hardware captures on both endpoints and corroborated by official AULA HUB (`https://hub.aulacn.com/assets/index-iZ0-Eypr.js`, registering `{vId: 0x38a6, pId: 0x2712, usagePage: 0xff68, usage: 0x61}`).
  - Endpoint A (`38A6:2712`, `MI_02`, `FF68:0061`, product `"AULA F87ProV2C*"` without `"dongle"`, proven unnumbered 65B I/O report `0`): sends `00 AA 10 38 00 00 00 01` padded to 65B; requires 64B reply `55 10 38 00` with identity `A6 38 12 27` at `reply[12:16]` and `1..100%` at `reply[25]` (captured `0x10` = `16%`).
  - Endpoint B (`0C45:FEFC`, `MI_02`, `FF80:0001`, product `"AULA F87ProV2C* Dongle"`, proven unnumbered 33B I/O report `0`): sends `00 AA 10 18 00` padded to 33B; requires 32B reply `55 10 18 00` with identity `A6 38 12 27` at `reply[12:16]` and `1..100%` at `reply[25]` (captured `0x64` = `100%`).
  - **2026-12-19 revision (`#3279` / `#3412`)**: live `#3279` Windows descriptor (`0C45:FEFC` `rev 0116`, `"AULA F87ProV2C Dongle"`) places `FF80:0001` (`33/33B` unnumbered report `0`) on `MI_03` alongside sibling `MI_04` `FF70:0071` (`65/65B`). Extended Mode B (`aula f87prov2* dongle`) in `topology.py` and `aula_f87v2c.py` to accept `interface_number in (2, 3)` (keeping Mode C strictly on `MI_03`) and enrolled `38A6:2747` (`A6 38 47 27`, observed on `#864` / `#3412`) in `DONGLE_AULA_IDENTITIES`. Pending user hardware confirmation on `rev 0116` (Grade C).
  - Hardened before merge: fixed `DONGLE_VID` -> `DONGLE_VENDOR` `NameError` in `poll()`, removed silent `except OSError: pass`, rejected `0%` placeholders, required explicit proven `{"0": 65}` / `{"0": 33}` report sizes (backed by `topology.py` `battery_caps` + `_descriptor_fallback`), validated USB parent matching VID/PID, kept `charging_known = False` and `requiresModelMatch = True` for shared `0C45:FEFC`. Pending maintainer real-hardware validation. [PR #1325](https://github.com/wushuai0802/myfinder-device-battery/pull/1325)



## Batch 12-01 Devices (PMO P75 kb_type 0x02 & Charging Fix, and Darmoshark M3 248A:FF30)

- **PMO P75 2.4G `keyboardType=0x02` & Charging False-Positive Fix (`36B0:3002`, `#1330`, `engine/providers/pmo_keyboard.py`, Grade C)**:
  - Real Windows 11 33B/32B capture by `@PaprikaZ` on PMO P75 2.4G (`36B0:3002`, `Wireless 2.4G Dongle`, `MI_01` `FF60:0061`) showed `CMD_GET_DEVICEINFO` (`0x12`) returning `aa 12 00 00 1a 00 00 55 aa bb b0 36 2b 30 15 01 03 01 00 02 ...` (`frame[8:14] = AA BB B0 36 2B 30` echoing `VID=0x36B0, PID=0x302B` = `PMO P75`, while `frame[19]` `keyboardType = 0x02`).
  - Relaxed the `AA BB <VID LE> <PID LE>` fallback in `parse_device_info_model()` so any `keyboardType` outside `{101, 102, 103, 151}` still verifies the strict `AA BB` marker, `VID == 0x36B0`, and `PID in USB_PIDS` (unknown `36B0:3002` devices remain rejected).
  - The same unplugged wireless capture returned `CMD_GET_BATTERY_STATUS` (`0x30`) `aa 30 00 00 18 00 00 55 64 01 ...` (`100%`, `frame[9] = 0x01` despite no charging cable connected). Set `charging_known = False` and added `"pmo_keyboard"` to `server.NO_CHARGING_EVIDENCE` until cross-state charging vs unplugged semantics are verified on hardware. [Issue #1330](https://github.com/wushuai0802/myfinder-device-battery/issues/1330)
- **Darmoshark M3 / M3S / N3 2.4G Receiver (`248A:FF30`, `#689` / `#978`, `engine/providers/darmoshark_m3.py` + `engine/topology.py`, Grade C — user hardware capture)**:
  - Corroborated by `@z65002`'s Windows 11 USBPcap 1.5.4 capture (`m3-desc.pcap`, `.ai/evidence/darmoshark-689/`) and standalone `hidapi` reproduction matched against official Darmoshark Mouse 1.6.5 (`82%` -> `0x52`, and `83%` -> `0x53` 18 minutes earlier).
  - Targets `USB\VID_248A&PID_FF30` (`RF Dongle`, manufacturer empty or `Darmoshark`), `MI_01`, `UsagePage 0x008C / Usage 0x0001`, requiring resolved `pnp:usb` parent, unique collection, `input_report_length == 33`, `feature_report_length >= 21`, proven Feature Report `0x51` (`"81": 21`), and proven Input Report `0x54` (`"84": 21` or `33`).
  - Drains stale input frames, sends ONE read-only 21-byte Feature status subscription (`51 0C 02 00*18`, page `0x0C` subcommand `0x02`), then performs bounded Interrupt IN reads (2.0 s deadline covering the 0.8–1.1 s push window), skipping `54 E4` empty pages, stopping immediately if a validated `54 E3` status frame reports `0%` (asleep/offline), and extracting `1..100%` from `54 E3 00 01 02 <level> ...` (`frame[5]`). Charging state stays unknown (`charging_known = False`, Grade C). [Issue #689](https://github.com/wushuai0802/myfinder-device-battery/issues/689) · [Issue #978](https://github.com/wushuai0802/myfinder-device-battery/issues/978)
- **VGN V98Pro V4 Direct 64B Probe + `0x66` Framed Fallback (`391D:2A03 / 2A04 / 2A0A`, `#530` / `#1306` / [PR #1333](https://github.com/wushuai0802/myfinder-device-battery/pull/1333), `engine/providers/vgn_v4_keyboard.py`, Grade C)**:
  - Real `391D:2A03` hardware verified by `@z199023` (`96%`) answers the 64-byte `[rid, 0x87, ...]` `getBatteryStatus` query directly without `0x66` framing (with `DRAIN_TIMEOUT_MS = 10` clearing queued `FF60:0061` bubble reports), whereas `391D:2A04` (`#1306`) uses `Wireless8K` `0x66` ACK framing.
  - Updated `2A03`/`2A04`/`2A0A` to run a bounded 400 ms direct 64B probe first (failing closed on short/failed writes or validated `0x87` `level == 0` asleep replies without sending `0x66` frames, and breaking early if a `0x66` frame arrives), then draining and falling back to the `0x66` 5-frame + ACK transport while preserving primary `ReaderHealth` summary order.


## Batch 12-01 Evening Devices (Delux M800 mini `1D57:FA60`/`FA2A` Passive & `eweadn_x23` Diagnostics)

- **Delux M800 mini (`1D57:FA60` 2.4G `0x2A` & `1D57:FA2A` Wired Charging `0x2A`, `#1340`, `engine/providers/fa6x_passive.py` + `engine/topology.py`, Grade C — user hardware capture)**:
  - Corroborated by `#1340` Windows 11 Build 26300 real-hardware captures on both links:
    - 2.4G receiver `1D57:FA60` (`bcdDevice 0x1108`, product `"2.4G Wireless Device"`, `MI_02&Col03` `000A:0000`, descriptor-proven unnumbered 5-byte input `{"0": 5}`): pushes `03 2A 40 01 59` (`89%`, later diagnostic `95%`). Enrolled model `0x2A` in `UNNUMBERED_FA60_MODELS`; when matching the exact `0x1108` + `"2.4G Wireless Device"` identity, uses display name `"Delux M800 mini"` so dual-link duplicate folding pairs with wired charging (neutral name kept for all other `FA60` identities; charging stays unknown on 2.4G).
    - Wired charging `1D57:FA2A` (`bcdDevice 0x0104`, product `"USB Gaming Mouse"`, `MI_02&Col03` `000A:0000`, descriptor-proven unnumbered 5-byte input `{"0": 5}`): pushes `03 2A 40 03 5C` (`92%`, 8 pushes in ~16 s while receiver is silent). Strictly gated on exact PID/release/product/interface/descriptor proof and exact `03 2A 40 03 <1..100>` frame, setting `charging=True, charging_known=True` exclusively on this verified wired charging path. Receive-only (`open_path`/`read`/`close` only). [Issue #1340](https://github.com/wushuai0802/myfinder-device-battery/issues/1340)
- **`eweadn_x23` Health Diagnostic Projection (`#1345`, `engine/diagnostics_projection.py` + `engine/server.py`)**:
  - Added `"eweadn_x23"` to `PROJECTED_DIAGNOSTIC_PROVIDERS`, `FIXED_FIRST_DIAGNOSTIC_PROVIDERS`, and `server.py` passive `measured` check so `eweadn_x23 | unavailable |` reports its concrete safe diagnostic summary instead of blank. [Issue #1345](https://github.com/wushuai0802/myfinder-device-battery/issues/1345)


## ATK N9 Ultra Initial (373B:1204) USB CDC Serial Reader

- **Real-Hardware Verification (2026-12-01, Windows 11, `engine/providers/atk_n9_serial.py`, Grade C — user hardware capture)**:
  - Corroborates the ATK Hub 3.2.31 Web Serial (`9600 8N1`) protocol documented above (`demoMode.store-BX86g6j2.js` `uj` / `model:"n9-pro"`):
    - PnP enumeration on Windows 11 confirmed `USB\VID_373B&PID_1204&MI_05\7&337A8019&0&0005` exposes a native USB CDC virtual COM port (`COM4`) under the exact composite parent `USB\VID_373B&PID_1204\1120051301090303`.
    - Live read-only query on `COM4` (`9600 8N1`, ATK HUB closed) returned:
      - Status (`02 00 04` + 61 zeros): 128 bytes consisting of one unsolicited 64-byte event frame (`04 00 82 00 00 ...`) followed immediately by the 64-byte status reply (`04 00 04 00 01 00 ...` -> connected).
      - Battery (`02 00 03` + 61 zeros): 64 bytes (`04 00 03 00 32 00 ...` -> `0x32` = `50%`, bit7 = `0`, matching the official ATK HUB screenshot showing `50%`).
  - Implementation (`atk_n9_serial`) uses System32 Win32 DLLs (`setupapi.dll`, `cfgmgr32.dll`, `advapi32.dll`, `kernel32.dll`, `LOAD_LIBRARY_SEARCH_SYSTEM32`) with zero external dependencies, matches strictly `USB\VID_373B&PID_1204&MI_05` + composite USB parent, skips unsolicited frames by enforcing `04 00 04 00` / `04 00 03 00` headers, sends only read-only status/battery queries (forbidding EQ/mic/effect/surround setters), rejects `0%` / out-of-range values, and keeps `charging_known = False` until plugged-in charging (`bit7=1`) is hardware-verified.


## Batch 12-02 Morning Devices (Razer BlackShark V3 Pro Xbox `1532:0A55` & `sony_gamepad` Health/BT Fix, `#1366`)

- **Razer BlackShark V3 Pro Xbox Edition (`1532:0A55`, `#1366`, `engine/families/builtin/razer_blackshark_v3_pro_xbox_rx.json`, Grade C)**:
  - Corroborated by `iiKovu/blackctl@9bfc05f9` (hardware-tested on real `1532:0a55`), `RiskRunner0/blackshark-linux@a340f6de` (commit `fe619574` adding `0x0a55` on interface `5`), and `#1366` Windows 11 diagnostics (`1532:0A55 "BlackShark V3 Pro Xbox HID"`, `000B:0005 000C:0001 FF13:0001 FF14:0001`).
  - Dedicated declarative family `razer_blackshark_v3_pro_xbox_rx` targeting `1532:0A55` `MI_05` unique `FF14:0001` Report `02` (64B IN/OUT): runs bounded 200 ms passive listen first, then sends one read-only `0x21` battery query (`02 00 60 00 00 00 04 00 00 80 21 ... C7 00`) throttled to `>=60s` per receiver (`families._ACTIVE_COOLDOWN_SECONDS`). Per `blackctl.c`, Xbox replies encode payload size in `data[6]` (`>= 0x04`, `payload_len = data[6] - 3`) with `data[1] == 0x02`, `XOR(0..62) == 0`, percent `0..100` at `data[13]` (`0xFF` = asleep/unlinked), without relying on PC `data[12]`/`data[11]`. Charging stays uninferred (Grade C pending Windows verification).
  - Updated `engine/providers/razer.py` to skip `0x0577` and `0x0A55` (matching `0x053A`) so legacy Razer Feature/PA probes never disturb BlackShark V3 Pro wireless audio or emit `razer_interfaces_cooling_down`.
- **`sony_gamepad` Empty-Diagnostic `unavailable` & Windows Bluetooth Path Fix (`#1366`, `engine/server.py`, `engine/topology.py`, `engine/providers/sony_gamepad.py`)**:
  - Gated `server.recognized_candidate_count("sony_gamepad", ...)` on `sony_gamepad.matches_collection(d)` (`0001:0005`) and enrolled `"sony_gamepad"` in the pre-dispatch candidate filter so non-gamepad/unparsed `054C` collections never produce a blank `sony_gamepad | unavailable |` health warning.
  - Fixed `topology.py` descriptor caching for `sony_gamepad` (which previously invoked `reports_proven(info)` before `enrich()` populated `physical_id`), and allowed `sony_gamepad._transport_from_info()` to recognize strict Windows Classic Bluetooth HID paths (`collection:\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}_...vid&xxxx054c_pid&<pid>...`) while still rejecting arbitrary `collection:` fallbacks. [Issue #1366](https://github.com/wushuai0802/myfinder-device-battery/issues/1366)


## Batch 12-02 Safety Hardening (MCHOSE V2 Factory-Reset Mitigation, Global `readDpi` Gate & P1 Fallback Tightening)

- **MCHOSE V2 RealTek (`0x5253` & `LEGACY_3837_PIDS`, `engine/providers/mchose.py`)**:
  - Static analysis of official M HUB (`main-DCRwBIvm.js`, `setMouseAllInfo$1` / `readCommandEntrance`) confirmed that RealTek V2 receivers share a single `0xFF01` Feature report buffer: if a concurrent read corrupts left-button byte `buttonValue1 !== "0x000000"`, M HUB automatically dispatches `setCommand("0x11 0x0B", 0xAA00)` after 3 s, triggering a full mouse factory reset.
  - Hardened `mchose.py`: (1) locked legacy V2 strictly to `0xFF01:0x0001` (never touching `0xFF0B:0x0104` Microsoft CFU firmware update interface); (2) removed the undocumented `0x12 0x06` fallback (`CHANNELS = ((0x11, 20),)` only); (3) disabled MCHOSE V2 `0x12 0x67` full-config polling and whole-blob `0x12 0x57` writes (keeping CompX A5 Gen1 `0x2023` single-stage DPI intact) and narrowed `server.DPI_PROVIDERS["mchose"]` to `(0x2023,)`; (4) added `0x0020`/`0x0030` (M7 / M7 Pro wired) to `V2_WIRED_PIDS`; (5) added M HUB process stand-aside (`m hub.exe`, `mhub.exe`, `mchose hub.exe`) across all RealTek V2 paths (`A5V2`, `K7_ULTRA`, `A5_ULTRA`, and `MCHOSE_VIDS`).
- **Global `DpiControlEnabled` -> `readDpi` Backend Propagation (`scripts/GenericBattery.cs`, `engine/server.py`, all 9 DPI providers)**:
  - Forwarded `readDpi` from `DeviceSettings.Current.DpiControlEnabled` on every `poll` command through `server.py` (direct + isolated `reader_child`) into every DPI-capable mouse provider (`mchose`, `pulsar`, `asus`, `wlmouse`, `lamzu`, `gwolves`, `razer`/`razer_v4`, `logitech`, `families`), so turning off "鼠标 DPI 切换" eliminates all backend DPI HID traffic on refresh, clears stale `dpi`, and blocks `set_dpi`.
- **P1 Broad-Fallback Tightening (`engine/providers/razer.py`, `asus.py`, `audeze.py`)**:
  - `razer.py`: skipped all BlackShark V3 PIDs (`0576/0577/0579/057A/0A4E/0A55`) and removed blind `_poll_pa` remote-mode fallback on unknown non-`PA_PIDS` headsets.
  - `asus.py`: restricted interface-0 vendor collections to matching report lengths (`None` or `65`), prioritized `(0xFF01, 1)` first, and stopped after the first valid reply per PID.
  - `audeze.py`: removed the arbitrary third `usage_page >= 0xFF00` fallback so only `is_vendor_interface(d)` or `usage_page == 0xFF13` is probed.
- **`eweadn_x23` (`04F3:026F`) Proof & Diagnostic Truncation Fix (`#1379`/`#1345`, `engine/topology.py`, `engine/diagnostics_projection.py`)**:
  - Enabled `allow_fixed_usage=True` on `04F3:026F` `MI_01&Col04` (`000A:0000`) inside `topology.py` and allowed descriptor inspection regardless of `caps.input` while keeping `eweadn_x23.report_id()` strictly enforcing 32-byte passive input only; updated `eweadn_x23_diagnostic_summary()` to surface `in:` declarations or the full `X23 desc: <reason>` without being truncated behind `out:unknown`.


## Batch 12-02 Clean-Room Upstream Absorption (`battery-hub/battery-hub@577c5991`, MIT)

Independently restated protocol facts from MIT-licensed `battery-hub/battery-hub@577c5991101add85d162b24fa1b899510589fc6e` (no third-party code copied; all readers strictly gated by exact VID:PID + runtime Windows HID descriptor/caps proof; all Grade C pending MyFinder user validation):

- **Delux M800 Pro (`248A:5B2F`/`5B2E`, `#76/#146/#318/#404/#432`..., `engine/families/builtin/delux_m800_pro.json`)**: `FF00:0001` Feature report `0C` (33B), read-only `0C 01 20 00 <seq>` with optional monotonic `sequenceAt: 4` and `waitMs: 50` settle in `families/runner.py`, parsing `level@18` (`1..100`) and `charging@19 == 1`.
- **1EA7 2.4G Wireless Mouse (`1EA7:0066`/`0064`, `#224/#299/#620/#732/#787/#816/#1198/#1211`, `engine/families/builtin/raigor_1ea7.json`)**: `FFB5:0001` report `B5` (8B in/out); runs passive 250 ms `listen` first for unsolicited heartbeat `B5 67 .. <percent@7>`, falling back to read-only `B5 05` register read (`B5 05 94 .. <percent@6>`).
- **CROCIRIS X7 (`36F9:AA20`, `#285/#314/#469`, `engine/families/builtin/crociris_x7.json`)**: `FF0A:0001` unnumbered 64B payload (`65B` Windows in/out), read-only `00 AA 12 00 00`, reply `55 12 <len> 00 <charging> <percent> <full> <link>` (`link & 0x0F == 1`).
- **Ninjutso Sora V3 (`093A:EB02`/`E010`, `#298/#573`, `engine/families/builtin/ninjutso_sora_v3.json`)**: unique `FF01:0001` collection proving Feature report `06` (16B), read-only `06 12 00 00 01` with `waitMs: 30`, parsing `percent@8` (`1..100`, charging unknown).
- **Razer BlackShark V3 PC lineup (`1532:0576`/`0579`/`057A`, `#198`, `engine/families/builtin/razer_blackshark_v3.json`)**: `FF14:0001` report `02` (64B in/out), 200 ms passive listen first + `>=60s` throttled read-only `0x21` query (`XOR(0..62)==0`, `00`/`FF` asleep, `percent@13`).
- **HyperX Cloud Core Wireless (`0951:173F`/`1740`, `#164/#182`, `engine/providers/hyperx_stinger_core.py` + `engine/topology.py`)**: `FF00:0001` proven Feature `0xFF` (`32..128`B), read-only Avnera `BATTERY_PREFIX`, parsing `FF 12 .. FE` little-endian mV at `[11:13]` (`0` = offline; charging unknown).
- **ATK N9 Pro (`373B:11CB`/`11CA`) & N9 Ultra wired (`373B:1203`) (`engine/providers/atk_n9_serial.py` + `engine/providers/pulsar.py`)**: extends the hardware-verified (`50%` & `#1401` `80%`) read-only 9600/8N1 `MI_05` CDC serial reader with same-PID parent validation and `pulsar.ATK_HEADSET_PIDS` exclusion.

## Batch 12-02 Batch 2 Clean-Room Upstream Absorption (`battery-hub@577c5991`, MIT)

Independently restated protocol facts from `battery-hub/battery-hub@577c5991101add85d162b24fa1b899510589fc6e` (MIT, no third-party code copied; all Grade C pending MyFinder user validation; strict descriptor proof required before opening):

- **SKN Ultra-Link 8K (`362D:D028`, `#577/#634/#691/#710/#712/#765/#828/#912/#1177/#1319`) & VGN Keychron-platform wired/receivers (`391D:1023..1045`) (`engine/families/builtin/skn_ultralink_8k.json`)**: `FFC1:0001` numbered 64B Output `B3 06` / Input `B4 06`, decoding `byte[20] & 0x7F` (`1..100`, `0`=asleep) and bit 7 charging.
- **Edifier HECATE G5 Max / Dock / V2 / Wired (`35BB:A00B/A228/A23F/A211/A229/A23E`, `#201/#211/#221/#892/#896/#1077/#1108/#1181/#1188/#1359/#1400`, `engine/providers/hecate_g5max.py` + `engine/topology.py`)**: disambiguates the 3–5 `FF02:0002` collections strictly by runtime descriptor-proven Report ID `0xD0` (wireless) / `0xE0` (wired), sends only read-only `[report, 0x35, 0xBB, 0x01, 0x00]` zero-padded to proven output length, and never sends `ED 01` LED wake (avoiding audio crackle).
- **Razer Headsets (`engine/families/builtin/razer_blackshark_v2_hs_rx.json`, `razer_blackshark_v2_hs_wired.json`, `razer_blackshark_v3x.json`)**: Kraken V4 (`1532:056C/056B`), BlackShark V2 HS USB (`1532:056E`, `#543/#1122`), Kraken V4 Pro USB (`1532:0567`), Barracuda X Chroma (`1532:0574`) with 200ms passive listen first + `>=60s` throttled `0x21` query on `FF14:0001`; BlackShark V3 X HyperSpeed (`1532:057D/057C`) on `FF82:0001` Feature `07` 64B with XOR checksum.
- **Waizowl OGM 8K & Darmoshark N5 (`1915:0723/0728/073C`, `#438/#819`, `waizowl_ogm_8k.json` & `darmoshark_n5_wired.json`)**: `FF0A:0001` unnumbered 65B in/out Nordic framing with full-frame `sum(0..63) & 0xFF == 0xA1` checksum.
- **ASUS ROG Wireless Keyboards & Headsets (`asus_rog_keyboard.json`, `asus_rog_falchion.json`, `engine/providers/asus_headset.py`)**: Claymore II / Azoth / Azoth X / Azoth Extreme (`0B05:1B3F`, `#1386`) / Strix Scope II / Falchion (`FF00:0001` read-only `00 12 01` only, `0B05:1A85` kept in `asus_azoth`); extended `asus_headset` with Delta II KJP (`0B05:1D41`) & Cetra SpeedNova (`0B05:1AD3`).
- **VGN `ldMs` (`391D:101B/1A18/102E/1A2A/1037/1A29`, `#191/#912`, `vgn_ldms.json`)**: `FFA0:0002` report `A0` 33B read-only `A0 02 25`.
- **Redragon M690 PRO (`258A:002F`, `#311`, `redragon_m690_pro.json`)**: `interface 1` `FF00:0001` Feature `05` 8B with `05 80` online gate before `05 90`.
- **Logitech G325 LIGHTSPEED (`046D:0B21`, `logitech_g325.json`)**: `interface 3` `FFA0:0001` report `50` 64B Centurion query.
- **HyperX Cloud Flight PS / HP (`0951:1749`, `03F0:0E90`, `engine/providers/hyperx_cloud_flight.py` + `engine/topology.py`)**: extends existing proven `FF53/FF90:0303` 20B report-33 reader.
- **Bluetooth BLE GATT `0x180F` Read-Only Fallback & `cfgmgr32.dll` PnP Fast Path (`engine/providers/bluetooth.py`)**:
  - In-process `cfgmgr32.dll` (`LOAD_LIBRARY_SEARCH_SYSTEM32`, `CM_Get_Device_ID_ListW` + `CM_Locate_DevNodeW` + `CM_Get_DevNode_PropertyW`) enumerates present Bluetooth PnP nodes and properties in ~3 ms without loading PowerShell `PnpDevice`/WMI/CIM modules, skipping `powershell.exe` entirely on hosts with zero Bluetooth devices and running a slim WinRT-only query when Bluetooth roots exist.
  - Adds read-only WinRT BLE GATT Battery Service (`0x180F` / `0x2A19` `BatteryLevel`) fallback strictly for already-`Connected` `BTHLE` devices missing `DEVPKEY_Bluetooth_Battery`, bounded by a 4.5 s total budget and excluded from the 2-second watcher heartbeat so sleeping devices are never woken.

## Batch 12-03 User Hardware-Capture Protocols (LANGTU & BETOP KP20EB)

Clean-room restatements of three real-hardware-verified protocols contributed via maintainer-supplied hardware capture archive (2026-12-03, Grade C, no third-party code copied):

- **LANGTU 2.4G Wireless Keyboard (`1A2C:8FFF`, `#159/#192/#206/#296/#487/#1344`, `engine/families/builtin/langtu_keyboard.json`)**: `FF02:0002` unnumbered 65B in/out (64B payload via hidapi), read-only query `00 AA 55 CC 33 0E` returning `AA 55 CC 33 0E <percent@5>` (`1..100`, `00`=asleep, charging unknown). Real-hardware verified at `83%` on LANGTU T75 (`1A2C:8FFF`).
- **LANGTU M8LED PRO Mouse (`B6A4:40C1`, `engine/providers/langtu_m8led.py` + `engine/topology.py`)**: derived from official web driver (`device.yxt-tech.com`) and real-hardware verified at `75%`; exact `FF01:0001` Feature report `0x06` (41B) proof, seed `GetFeature(0x06, 41)` sync read, one read-only `SetFeature` (`byte[3]=0x81`, rolling `byte[4]=seq`), 300ms settle, `GetFeature` decoding `byte[10] & 0x7F` (`1..100`, `0`=asleep, charging unknown).
- **BETOP Kunpeng 20 EB (`20BC:5191`, `engine/providers/betop.py`)**: real-hardware verified at `69%` matching gamepad screen in plain `02 15` mode while online. `20DD:5191` is explicitly excluded (no reply and receiver fault on write), and `20BC:5191` enforces a read-only `XInputGetState` online gate before opening/writing so zero bytes are ever sent while the gamepad is powered off.

## Batch 12-03 Morning Triage Devices (LEOBOG GM3, Rapoo MT760/MT560, MCHOSE V2 & 248A:5B2F Naming)

- **LEOBOG GM3 / AULA SC380 Pro (`258A:0138`, `#1476/#1477/#963`, `engine/providers/leobog_gm3.py` + `engine/topology.py`)**:
  - Real-hardware capture on LEOBOG GM3 (`258A:0138`, `"Gaming MS "`, SINOWEALTH `bcdDevice 0x0214`, `MI_01 Col07 FF02:0002`, Feature Report `0x09` = `520B` [ID + `519B`]) confirmed 3 read-only commands: `05 01` (len 6) → model signature `04 00 00 00 00 22`; `07 00` (len 1) → `01` linked; `09 01` (len 1) → `0x41` (`65%`). OpenMouse `aula/index.ts` documents the identical read-only protocol for AULA SC380 Pro with signature `04 00 00 00 00 2E`.
  - Enforces strict `product_string.strip() == "Gaming MS"` (isolating MCHOSE G3 `#1398` `"Wireless Mouse"` with zero bytes sent), `MI_01` + `FF02:0002` + Feature `0x09` `520B` descriptor proof, 180 ms open settle, signature allowlist gate, link-state gate, and read-only commands `05/07/09` only (never `04` write or `44` settings). Charging unknown; Grade C.
- **Rapoo MT760 (`24AE:1870`, `#1463`) & MT560 (`24AE:1872`, `#1371`) (`engine/providers/rapoo_mt560.py` + `engine/topology.py`)**:
  - `#1463` real-hardware zero-write passive capture on MT760 (`24AE:1870`) `MI_01 FF00:0002` recorded 7-byte Input `0xBB`: `BB B0 01 40 06 01 58` → `88%` not charging (matching RapooOfficeDev 1.2.1).
  - `#1371` hardware diagnostics on MT560 (`24AE:1872`) showed `FF00:000E` declaring only `BA/32` while `FF00:0002` exists on the same receiver; `rapoo_mt560.py` now proves all allowed passive collections (`FF00:0002` for `1870`; `FF00:000E` / `FF00:0002` for `1872`) and opens only the unique collection proven to carry Input `0xBB` (`>= 7B`), strictly rejecting unproven or ambiguous siblings with zero writes. Grade C.
- **MCHOSE V2 (`5253:*` / `3837:LEGACY`, `#1453/#1449`, `engine/providers/mchose.py` + `engine/topology.py`)**:
  - After PR `#1393` removed the undocumented `0x12 0x06` fallback for safety, `_read_collection` still hardcoded a 21-byte buffer for `0x11 0x06`. On Windows `FF01:0001` collections declaring both 21B report `0x11` and 65B report `0x12`, `HidP_GetCaps().FeatureReportByteLength == 65` causes `HidD_GetFeature(0x11, 21)` to fail with `OSError`.
  - Keeps strictly `0x11 0x06` only (never re-enabling `0x12 0x06` or `FF0B:0104`), exposes `feature_report_length` from `topology.py`, and aligns the `0x11` buffer to `21` or `65` bytes (zero-padded after the 20 inverted logical payload bytes, matching `make_a5v2_request`).
- **Shared OEM `248A:5B2F`/`5B2E` Neutral Naming (`#1465`, `engine/families/builtin/delux_m800_pro.json`)**:
  - `#1465` confirmed Inphic IN9 2.4G (`248A:5B2F`, `"Wireless-Receiver"`) reads `86%` via `delux_m800_pro.json` alongside Delux M800 Pro, AULA SC580, Machenike M7 Pro, and Ajazz AJ159. Updated `devices[].name` from hardcoded `"Delux M800 Pro"` to neutral `"2.4G 无线鼠标（248A）"`.

## Batch 12-03 Wave 1 Devices (AULA SC360SE 249A:5C2F, Mpanda P1 3554:F5A2, HyperX Cloud II Kingston 0951:1718 & ZhuAudio ZG4 Descriptor Fallback)

- **AULA SC360SE / Shared OEM `249A:5C2F` (2.4G) & `248A:5D2E` (Wired) (`#1385/#1435/#1486/#1487/#1495`, `engine/providers/aula_sc360se.py` + `engine/topology.py`)**:
  - Clean-room protocol facts derived strictly from static disassembly of the official AULA SC360SE v1.0.0.2 driver (`AULA SC360SE.exe` + `MUI.dll`, never executed): `config.xml` binds `249A:5C2F` (`MI_02`) and `248A:5D2E` (`MI_02`); `HidP_GetCaps` (`0x411246`) accepts `FF01:0010` or `0001:0000`; unnumbered Report ID 0 (`33B` in/out, `32B` payload after hidapi strips leading `0x00` @ `0x44d933`).
  - Passive-first listen (`0x4364f2..0x4367e5`) accepts `32B` push `C0 01 <percent:1..100> <charging:0/1>`; fallback sends one read-only `00 10 ... 00` (`33B`, trailing checksum = `sum(buf[5..31]) & 0xFF`) (`0x44b630`), parsing `32B` reply (`reply[1] == 0x00`, `reply[14] != 0x00` online, `reply[13]` percent `1..100`, `reply[12]` charging `0/1`, verified via `MUI.dll` `BatteryCtrl::SetBatteryInfo` @ `0x1001f8e0` and `OnPaint` @ `0x1001f93f`). Stands aside while `AULA SC360SE.exe` runs; neutral name `"2.4G 无线鼠标（249A）"` avoids brand mislabeling across shared OEM receivers. Grade C.
- **METAPHYUNI / Mpanda P1 1K (`3554:F5A2`, `#1451`) & MpandaMouse Ultra 4K (`3554:F5AC`, `#2464`, `engine/providers/pulsar.py` + `engine/topology.py`)**:
  - `3554:F5A2` user hardware capture confirmed `MI_01 FF02:0002` Report `08` bidirectional `17B` CompX reply `08 04 00 00 00 02 64 00 10 43 00 00 00 00 00 00 90` (`0x55` checksum valid, `100%`, `4163 mV`).
  - `3554:F5AC` (`#2464`, `"MpandaMouse Ultra"`) read-only HID caps diagnostic confirmed the identical CompX 4K receiver layout (`MI_01 / COL05` `FF02:0002` Input 17B / Output 17B alongside `FF05`/`FF03`/`FF04`/`FF06`). Both are enrolled in strict `MPANDA_STRICT_IDS` (unique `MI_01` `FF02:0002` bidirectional Report `08/17B` proof, battery-only, `charging_known=False`, no DPI; `3554:F5AC` Grade C pending live hardware verification).
- **HyperX Cloud II Wireless Kingston Revision (`0951:1718`, `#1500`, `engine/providers/hyperx_flight_s.py` + `engine/topology.py`)**:
  - Corroborated with `Sapd/HeadsetControl` `hyperx_cloud_2_wireless_kingston.hpp` and `#1500` diagnostics showing unique `FF13:0001`. Uses the exact same read-only Output `06` battery query (`06 00 02 00 9A 00 00 68 4A 8E 0A 00 00 00 BB 02`, padded to proven output length), validating Input `0B` replies with `raw[2] == 0xBB`, `raw[3] == 0x02`, and `1 <= raw[7] <= 100`. Never sends sidetone/auto-shutdown writes; charging unknown, Grade C.
- **ZhuAudio ZG4 Raw Report Descriptor Fallback (`3654:5055`, `#1498`, `engine/providers/zhuaudio.py` + `engine/topology.py`)**:
  - `#1498` hit `ZG4 CE/CD byte reports unproven` on Windows 10 when HidP value caps did not prove `CE/CD` despite valid `FF05:0001` 64B reports. Enabled strict `_descriptor_fallback(info, caps, ("input", "output"))` in `topology.py` and accepted error-free `"descriptor"` proof alongside `"caps"` in `zhuaudio.py` while preserving all exact `64B` and single-ID `{206:64}/{205:64}` checks.

## 2026-12-03 Afternoon Triage Device Batch (Grade C, Offline Regressions)

- **EWEADN X87 Pro (`0C45:FEFE`, `#1514` / `#1520`, `engine/providers/eweadn_x87.py`, Grade C — 用户实机验证，#1514)**:
  - `#1514` hardware-tested `0C45:FEFE "2.4G Dongle"` `MI_03 FF60:0061` (unnumbered 33B Input/Output, `{"0": 33}`) on 1.4.0 and 1.4.2-beta.7: the original X87 Huafenda identity query `00 AA 10 18 ...` yields no reply / zero identity bytes, while the documented read-only Sonix 33B query `00 20 01 00...00 21` returns `20 01 00 64 00...00 85` (`100%`, dynamic `sum(reply[:31]) & 0xFF == reply[31]`). Extended `eweadn_x87.py` to try one read-only Sonix `20 01` query only when `size == 33` and the first Huafenda read is empty or has all-zero `reply[20:25]`, strictly enforcing `reply[:3] == (0x20, 0x01, 0x00)`, `1 <= reply[3] <= 100`, and exact additive checksum; non-X87 Huafenda models still receive only 1 write.
- **Logitech PRO X3 SUPERSTRIKE / GPW5 Ultra Wired (`046D:C0A9`, `#256`, `engine/providers/logitech.py` + `engine/topology.py` + `engine/server.py`, Grade C)**:
  - `#256` user diagnostics on v1.4.2-beta.6 showed wired `046D:C0A9 "X3 SUPERSTRIKE"` exposing the exact same HID++ 2.0-only `FF43:0301` (`0x10`/7B) and `FF43:0302` (`0x11`/20B) collections as receiver `046D:C54F`. Added `0xC0A9` to `topology.py` `FF43:0301/0302` report proof, `logitech.py` `PASSTHROUGH_WIRED` (queried on direct USB slot `0xFF`, skipping HID++ 1.0 registers), and `server.CHARGING_TWINS` (`(0x046D, 0xC0A9) -> (0x046D, 0xC54F)`) so cable charging folds cleanly onto the receiver card.
- **VGN Dragonfly3 Pro (`391D:1A03`, `#1519` / `#1525`, `engine/providers/vgn_dragonfly3.py` + `engine/topology.py`, Grade C)**:
  - Official VGN HUB bundle (`.ai/evidence/vgnhub/index-ZngoA_qG.js`) explicitly maps `{vendorId:14621, productId:6659 (0x1A03), usagePage:65281 (0xFF01), usage:16 (0x0010), customDeviceType:"yongjiaxin", productName:"VGN Dragonfly3 Pro", receiver:true, reportId:0}` to the identical `oc.getBattery` (`55 30`, 65B Output / 64B Input) path as `391D:1A01` (`Dragonfly3 SE`). Enrolled wireless `0x1A03` only (wired `0x1003` excluded as HUB sets `battery=null` on wired bit).
- **SKN Ultra-Link 8K (`362D:D028`, `#1508`) & Declarative Families Descriptor Fallback (`engine/topology.py` + `engine/families/builtin/skn_ultralink_8k.json`, Grade C)**:
  - Enabled `_descriptor_fallback` inside `topology.py`'s `wants_caps` branch whenever HidP omits `*_report_sizes` for a non-zero direction (fixing `#1508` `families | unavailable` on Windows 10/11). Updated `skn_ultralink_8k.json` `reply.variants` to accept both mouse `B4 06` (`byte[20] & 0x7F` / bit 7 charging) and Keychron Launcher / SKN keyboard receiver pushed frame `B6 E2 <mode> <linked> <charging> <level>` (corroborated via `battery-hub@577c5991` `#164`).





## 2026-12-03 Evening Wave 1 Device Batch (Grade C, Offline Regressions)

- **Lunafury / Yourun PONG ZERO 8K (`373E:0086`, `#1445`, `engine/providers/lunafury.py` + `engine/topology.py`, Grade C)**:
  - `#1445` diagnostics showed `373E:0086` exposing the exact same `FFA0:0001` / `FFFF:0000` / `FFFF:0001` unnumbered `65B` Feature report `0` layout as `373E:0084` (`TYPE33EVO`, verified `#1176`). Enrolled `0x0086` in `lunafury.py` (`00 00 00 02 02 00 83` read-only Feature query) and `topology.py` Feature proof without opening unproven collections.
- **VGN Dragonfly 3 Master+ Wired (`391D:1005`, `#1403`, `engine/providers/pulsar.py` + `engine/topology.py` + `engine/server.py`, Grade C)**:
  - Paired wired PID for already-supported wireless `391D:1A05` (`VGN Dragonfly 3 Master`, official VGN HUB `vgn-y2` CompX family). Enrolled in `VGN_Y2_STRICT_IDS` (`MI_01 FF02:0002` bidirectional Report `08` 17B proof, battery-only, no DPI) and `server.CHARGING_TWINS` (`(0x391D, 0x1005) -> (0x391D, 0x1A05)`).
- **Logitech Bluetooth HID++ 2.0 (`046D:B000..BFFF` on `FF43:0202`, `#1380` G603 `B01C` / `#1474` `B015` / `#1470` K251 `B397`, `engine/providers/logitech.py` + `engine/topology.py`, Grade C)**:
  - `#1380` / `#1474` / `#1470` Windows Bluetooth diagnostics showed Logitech BLE/BT peripherals exposing `FF43:0202` with long HID++ 2.0 Report `0x11` (20B) while Windows `DEVPKEY_Bluetooth_Battery` is missing or stale. Added strict single-collection runtime proof for `046D:B000..BFFF` `FF43:0202` (`11/20B` bidirectional), queried on direct slot `0xFF` while skipping HID++ 1.0 registers.
- **EPOS H3PRO Hybrid (`1395:0303` Dongle `#1390` & `1395:0101` Wired, `epos_h3pro_dongle.json` & `epos_h3pro_wired.json`, Grade C)**:
  - Clean-room declarative families derived from `Sapd/HeadsetControl` (`epos_h3pro_hybrid.hpp`): `interface 3` `FFFF:0001` Report `0x01` (`107B` in / `107B` out, CRC-8 `poly=0x07, init=0xFF`). Dongle gates with read-only `CMD_CONNECTED` (`01/09`, CRC `0x7A`) requiring `reply[17] == 1` before `CMD_BATTERY` (`12/03`, CRC `0xA5`, target `0x05`, `reply[17]` `1..100%`); wired queries target `0x01` directly. Charging unknown.
- **AKKO / Wobkey & CHERRY `FF1C:0092` Peripherals (`akko_ff1c.json`, `cherry_evision_ff1c.json`, `cherry_mx3s_ff1c.json`, Grade C)**:
  - Clean-room declarative families derived from `battery-hub@aa5a0840` (MIT):
    - `akko_ff1c`: `38EE:0024` (AKKO V9 MAX mouse `#1479`) and `38EE:000F`, `FF1C:0092` Output/Input Report `0x04` 64B read-only `04 00 00 1A 06` (fallback `04 20 00 1A 06`), `reply[8]` `1..100%` (`00`=asleep), `reply[9] == 1` charging (`320F:226F` kept in `machenike_l7_air`).
    - `cherry_evision_ff1c`: `046A:0144` (CHERRY XTRFY K63W Pro), `FF1C:0092` Output/Input Report `0x04` 64B with `04 AA 00 AA` online gate (`reply[8] == 0xFF`) before `04 A0 00 9A 06` (fallback `04 20 00 1A 06`), `reply[8]` `1..100%`, `reply[9] == 1` charging.
    - `cherry_mx3s_ff1c`: `046A:00EA` (`#1111`, CHERRY MX 3.0S Wireless Dongle) and `046A:00E3` (USB), `FF1C:0092` Output/Input Report `0x04` 64B `04 72 00 1A 03 00 00 55` (fallback `04 20 00 1A 06`), `reply[8]` `1..100%`, `reply[9] == 1` charging (`046A:01E0/01DE` kept in `cherry.py`).
- **Sony PULSE 3D / PlayStation Gold & Platinum (`054C:0D5E`, `12BA:0035`, `12BA:0050`, `sony_pulse3d_passive.json`, Grade C)**:
  - Clean-room zero-write passive-only declarative family derived from `battery-hub@aa5a0840` (`pulse3d.js`, MIT) & `HeadsetControl`: listens only on `FF01:0020` Input Report `0xB0` (`8B`), requiring `reply[4] & 0x08 == 0x08` (connected; `0x00`=asleep) and parsing `reply[3]` (`1..100%`; `0x80` charging sentinel carries no numeric level and is skipped). Zero writes.

## 2026-12-03 Evening Wave 2 Device Batch (Grade C, Offline Regressions)

All five new Python readers below route exclusively through `hid_guard.open_device()` (preserving `MAX_PROVIDER_RAW_HID_DEVICE = 91/91` with zero raw `hid.device()` calls).

- **Akko Pulse01 8K Receiver (`3554:FB2A`, `#1419` 用户实机验证, `engine/providers/pulsar.py` + `engine/topology.py`, Grade C)**:
  - User hardware-verified on v1.4.2-beta.5 (`50%` vs official `47%` under standard 5% CompX step). Enrolled in `AKKO_STRICT_IDS` (`MI_01 FF02:0002` bidirectional Report `08` 17B proof, battery-only, no DPI, charging unknown).
- **VAXEE Wireless Mouse Receivers (`3057:1001/1002/2001/2002`, `#1543`, `engine/providers/vaxee.py` + `engine/topology.py`, Grade C)**:
  - Clean-room implementation corroborated across `ryanlewis/mousebatt`, `stuffz/mouse-battery-monitor`, `HaloBattery` (`vaxee.py` on E1 Wireless), `battery-hub@aa5a0840` (MIT), and `#1543` (`3057:2001` VAXEE 4K unique `FF05:0001`). Requires runtime proof of Feature Report `0x0E` (`64B`); sends read-only `0E A5 0B 01 01` (`raw[5]` in `1..20` -> `5..100%` in 5% steps), then `0E A5 10 01 01` (`raw[5] != 0` charging).
- **NuPhy IO Keyboards (`19F5:1037/2620/8F01/A011`, `#1489` Node 100 LP & `#1512` WH80 Dongle, `engine/providers/nuphy_io.py` + `engine/topology.py` + `engine/server.py`, Grade C)**:
  - Clean-room implementation of NuPhy IO protocol (`battery-hub@aa5a0840` MIT) paired with `#1489` raw descriptor proof (`interface 3`, `0001:0000`, unnumbered 64B Input + 64B Output) and `#1512` (`19F5:8F01`). Sends read-only `GetMode` (`55 04`) then `GetFunc` (`55 05` at `mode * 64 + 32`, fallback `0x20`), strictly validating additive checksum `sum(raw[4:]) & 0xFF == raw[3]` and decoding `raw[8] & 0x7F` (`1..100%`) / `0x80` charging. `CHARGING_TWINS` folds wired `19F5:1037` onto dongle `19F5:2620`.
- **ATK Holtek Mouse Receivers (`373B:10F0/10F1/1178`, `engine/providers/atk_holtek.py` + `engine/providers/pulsar.py` + `engine/topology.py`, Grade C)**:
  - Clean-room implementation of official ATK Holtek web driver protocol (`battery-hub@aa5a0840` `atk-holtek.js`, MIT). Excluded from `pulsar.py` broad `373B` fallback; requires unique `FF10:0001` with Feature `0` (`9B`) and Input `0` (`>=10B`) proof, sends read-only `00 82`, treats `raw[9] == 0` as offline/asleep, and parses `raw[8] & 0x7F` (`1..100%`) / `0x80` charging.
- **Logitech G735 & ASTRO A30 LIGHTSPEED (`046D:0AD8`, `9886:0062`, `engine/providers/logitech_f2.py` + `engine/topology.py`, Grade C)**:
  - Clean-room implementation of F2-wrapped HID++ 2.0 (`TaskbarVitals`, `Wireless-Device-Battery-Monitor`, `battery-hub@aa5a0840` `logitech-f2.js`, MIT). Requires unique `FF03:0001` bidirectional Report `0xF2` proof; executes only two read-only HID++ 2.0 calls (`Root.getFeature(0x0104)` -> Battery `fn 0`, `sw=0x0B`).
- **Nintendo Switch Pro Controller & Joy-Con (`057E:2009/2006/2007`, `engine/providers/nintendo_switch.py` + `engine/topology.py`, Grade C)**:
  - Clean-room implementation based on Linux `hid-nintendo.c` and `battery-hub@aa5a0840` (`nintendo.js`, MIT). Requires unique `0001:0005` or `0001:0004` collection with proven Output `01` and Input `21`/`30`. Consumes already-queued `0x30` reports with zero writes; otherwise sends one read-only no-rumble `DEVICE_INFO` (`0x02`) subcommand and decodes 5-step approx battery (`10/25/50/75/100%`) + charging bit (`0x10`).

## 2026-12-03 Beta.10 P1 Fixes & Families Flywheel Infrastructure

- **ROG Azoth 98 HE / SPEEDNOVA 8K (`0B05:1AD0`, `#1575/#1573/#1445/#1447`, `engine/providers/asus_azoth.py` + `engine/topology.py`, Grade C — 用户实机验证，#1575)**:
  - `#1575` user hardware-verified `0B05:1AD0 "ROG SPEEDNOVA 8K RECEIVER"` uses the exact same OMNI Col01 identity (`01 A0 ... -> 0x1C12`) and Col02 keyboard battery (`02 12 01 ... -> 0x5A = 90%`, matching keyboard OLED) 64B framing as `0B05:1ACE`. Added `0x1AD0` to `asus_azoth.py` `PIDS`/`_PRODUCTS`/`_query` and `topology.py` `(0x1AD0, 64, 64)`. Charging stays unknown for non-`1A85/1B06` models.
- **Universal Listed Families Descriptor Fallback & Safe Diagnostic Projection (`#1579` LANGTU T98 `1A2C:8FFF`, `engine/families/__init__.py` + `engine/topology.py` + `engine/diagnostics_projection.py`)**:
  - Added `families.listed_fallback_directions(vid, pid, page, usage)` covering only explicitly listed (non-probe) declarative families. In `topology.py`, `wants_caps` now retries read-only `allow_fixed_usage=True` and falls back to strict raw Report Descriptor parsing (`_descriptor_fallback`) for missing required directions — resolving `#1579` (`1A2C:8FFF FF02:0002` LANGTU T98) and preventing future per-family manual allowlist omissions.
  - Added `"families"` to `PROJECTED_DIAGNOSTIC_PROVIDERS` with strict regex-bounded, path-free summaries (`<=48` chars, family ID + fixed category).
- **Rongyuan Per-Device `kind` Override (`#1559` `3151:5045` Mouse)**:
  - Added optional per-device `"kind"` field in `engine/families/spec.py` (`Device.kind`) consumed by `engine/providers/families.py` and `families.listed_ids()`. Updated `3151:5045` in `engine/families/builtin/rongyuan.json` to `"kind": "mouse"`.
- **Angry Miao AM Infinity .97 `07 <len> 80` Dongle Relay Header (`#912/#1576`, `engine/providers/am_infinity_97.py`)**:
  - Real-hardware feedback (`#912`, `#1576`) reported `seen=07/62` because Airoha HID-RACE dongle replies carry `07 <len> 80 <RACE>` (1-byte length + `0x80` dongle relay byte, matching outgoing `06 06 80` and BrimDeck `AirohaRace.cs L40`) instead of `07 <len> 00`. Updated `report_payload()` to accept `raw[2] in (0x00, 0x80)` while preserving strict RACE frame & range validation.
- **MCHOSE V2 RealTek 65B Buffer Fix (`#1453` A7 Pro `5253:1020`, `#1449` A7 V2 Ultra+ `3837:100B`, & A7 Ultra beta.8/9 regression, `engine/providers/mchose.py` + `engine/topology.py` + `engine/diagnostics_projection.py`)**:
  - `topology.py` now populates `feature_report_length = caps.feature` (zero extra handles) for `0x5253` and `0x3837` `LEGACY_3837_PIDS` on `FF01:0001`. `mchose.py` `_read_collection` now checks `send_feature_report() < 0` and empty `get_feature_report()` (`[]`) as `io_error = True` (fixing `cython-hidapi` silent `-1`/`[]` that caused `if idx == 0 and not io_error: break` to skip the 65B attempt), tries 65B first when `feature_report_length` is absent, and projects `"M HUB running; stepping aside"` / `"no fresh reply to 0x06"` in `diagnostics_projection.py`.

## 2026-12-03 Beta.10 P3 Community Hardware & OSS Harvest

All new Python readers use `hid_guard.open_device()` or `BatteryHidProvider` with strict frame-level / passive read-only `hid_guard` policies (preserving `MAX_PROVIDER_RAW_HID_DEVICE = 91/91` with zero new raw `hid.device()` calls).

- **Dareu A980/A980Pro Mouse (`260D:1131`) & A98 2.4G Keyboard (`260D:0037`) (`#1420`, `engine/providers/dareu_hs.py`, Grade C — 用户实机验证，#1420)**:
  - Reverse-engineered by community contributor from official DAREU web driver (`dr.dareu.com` v1.3.26 `js/device/tgdevice.js`) and hardware-verified on Windows 11 (`95% -> 90%` mouse, `85% -> 84%` keyboard). Uses 65B Feature report (`0x0A` on MI_01 for `1131`, unnumbered `0x00` on MI_03 for `0037`, `000C:0001`) with descriptor fallback proof and read-only `GET_BAT_STATUS` (`10 03 07 80`). `hid_guard` forbids `write()` and restricts `send_feature_report()` to exact `[00|0A] 10 03 07 80 00...`.
- **Dareu EH925 Ultra Headset (`260D:2033`, `#1420`, `engine/providers/dareu_headset.py`, Grade C — 用户实机验证，#1420)**:
  - Hardware-verified by community contributor (`65%` matching DAREU-Audio UI with vendor driver stopped). Zero-write passive OHID Input `0x02` (64B, MI_03 `008C:0001`) listener for 30 s push frames (`02 12 01 00 <1..100>`). Enforced zero-write in `hid_guard.PASSIVE_READ_ONLY_PROVIDERS` with thread-safe `stop.set(); join(); close()` teardown.
- **EWEADN / 前行者 X98 Pro & ES98 2.4G (`372E:106C` / `372E:10B0` / `372E:10D5`, `engine/providers/eweadn_x98_8k.py`, Grade C)**:
  - Decoded by community contributor from official E-HUB (`hub.eweadn.cn/by/kb/x98/8k/light/` `vendor-bytech-*.js`) and hardware-verified on `372E:106C` (`45 / 51 / 64 / 99%`, within 1% of E-HUB). `#2473` user diagnostic confirmed EWEADN ES98 (`372E:10D5`, `Beiying Tech`) exposes the identical `MI_02 Col01 FF60:0061` bidirectional 20B Report `0x09` collection alongside sibling `FF05:0002` Feature `0x0C` (20B) and `MI_01 FF02:0002` (17B), enrolled as Grade C pending live hardware verification. Requires exact 20B Report `0x09` bidirectional descriptor proof on `FF60:0061` (excluding 64B wired interfaces and non-`FF60:0061` siblings); keeps a resident guarded handle per physical receiver, sends Wireless8K `0x66` `0x87` chunks, ACKs every received frame clearing length bits while preserving sync bit7 (`b3 & 0x80`), and parses direct or reassembled 63B replies (`1..100%` + charging nibble). `hid_guard` restricts writes strictly to the 40 precomputed `0x87` chunks and valid `0x66` ACK frames.
- **MCHOSE V3 Extended Mouse Family (`3837:101C, 4026..4041`, incl. `#1587/#1588` K5 Ultra `3837:4038`, `engine/providers/mchose.py` + `engine/topology.py`, Grade C)**:
  - Extended `V3_PIDS` and `topology.py` with the 19 additional M HUB `newMouseFilters` PIDs sharing the exact Report `0x4D` 64B `0900` read-only protocol (`battery-hub@aa5a0840`, MIT).
- **Flydigi Vader 4/5 Pro (`37D7:2401`, `#1596`) & APEX 6 (`37D7:2502`) (`engine/providers/flydigi.py` + `engine/topology.py` + `engine/hid_guard.py`, Grade C)**:
  - Clean-room extension from `SDL_hidapi_flydigi.c` / `padctl vader5.toml` via `battery-hub@aa5a0840` (`controllers.js`, MIT): unnumbered `FFA0:0001` read-only `GET_INFO` (`00 5A A5 01 02 03`, fallback `00 5A A5 01 02 00`), parsing `r[11]` high nibble (`0=battery, 1=charging, 2=full`) and low nibble (`*20%` on `2401`, `*10%` on `2502`). Never sends ACQUIRE/SET_STATUS; `hid_guard` enforces read-only `GET_INFO` allowlist.
- **8BitDo Ultimate 2 / Ultimate 3 (`2DC8:6012/6011/202F` D-Input passive + `2DC8:310B` X-Input 2.4G dongle gated on `0x6013`, `engine/providers/eightbitdo.py`, Grade C)**:
  - Clean-room implementation from `SDL_hidapi_8bitdo.c` and `8bitdo-ultimate2-linux` via `battery-hub@aa5a0840` (`controllers.js`, MIT). Passive zero-write D-Input reads (`01/03/04`, `byte[14]`) and strictly identity-gated `310B` (`FF7A:0001` `81 04 00 01 -> 0x6013` before `81 04 21 01 00 00 06 -> byte[18]`). `hid_guard` enforces strict two-command write allowlist.
- **Declarative Families (`ajazz_aj200.json`, `keychron_nape_pro_wired.json`, Grade C)**:
  - `ajazz_aj200`: `363C:ED00..FC26` (14 PIDs, `FFA0:0002`, Report `0x0B` 64B `0B 13 00`, HECHI layout from OpenMouse `docs/ajazz-aj200p.md` / `battery-hub@aa5a0840`).
  - `keychron_nape_pro_wired`: `3434:0440` (`FF60:0061`, 33B unnumbered `00 A7 31 -> A7 31 <pct> <chg>`, from `nvalis/nape_pro` / `battery-hub@aa5a0840`).
- **Topology Per-Path Stall Circuit Breaker (`engine/topology.py` + `engine/server.py`)**:
  - Real-world feedback on Windows 11 (`v1.4.2-beta.9`): a single stalled HID dongle (`36B0:3002`, 7 interfaces × 15 s = 105 s due to 3 × 5 s synchronous `HidD_Get*String` USB control timeouts) blew the 6 s `topology` child budget and starved every healthy HID device (`291D:385D` MCHOSE V9 PRO, mice, etc.).
  - Added per-path bounded probing (`PATH_PROBE_TIMEOUT_S = 0.8 s` with lock-coordinated `on_abandon` handle/PreparsedData release), string-query short-circuit (`STRING_SHORTCIRCUIT_S = 0.4 s` skips Manufacturer/Serial after a stalled Product string), and 300 s per-`(VID, PID)` cooldown carried across child restarts via `stalledSkip`/`stalledDevices` and auto-cleared when the device is unplugged. Healthy `36B0:3002` (`pmo_keyboard`) remains fully supported.


## 2026-12-03 beta10 night triage devices

### Logitech PRO X 3 LIGHTSPEED (`046D:0B45`, `#1603`, grade C)
- Source: `Sapd/HeadsetControl` commit `1d2ccd1412246d85b2f8733d739cc865ba466aab` (`lib/devices/logitech_gpro_x3_lightspeed.hpp`, `tests/test_protocols.cpp` L1589-1596/1643-1666: USB rev 1.02 receiver, 78% battery read).
- Same Centurion `[0x50, 0x23]` framing over `FFA0:0001` (locked to `interface_number == 3`) as G522 LIGHTSPEED (`046D:0B18`), gated on resolved `pnp:usb\vid_046d&pid_0b45\...` parent, unique collection, and runtime descriptor proof of 64-byte bidirectional Report ID `0x50`. Charging state is accepted only for HeadsetControl states `0/1/2`; unknown/missing values preserve valid percent with `charging_known=False`.

### ATK Mercury I / M1 (`373B:107C`, `#1628`, grade C)
- Sources: `DillanCidral/Joule` (AGPL-3.0 PR #79, hardware-verified receiver `0005` / headset firmware `0007`), `symNistaken/TaskbarVitals` (GPL-3.0), and `ferloom/Wireless-Device-Battery-Monitor` (`atk_mercury.rs`).
- Interface `0`, `FF22:0001`, 64-byte Feature Report `0xAA` mailbox (`SetFeature` -> 300ms -> `GetFeature`):
  1. `AA 01` -> requires exact prefix `AA 01 00 00 00 07` (firmware `0007`; cached per receiver path until removal; non-matching firmware halts immediately).
  2. `AA 03 00 01 04 01 00 FE 94` -> requires `AA 03 04` and LE u32 `0x0100FE5C` (power structure pointer check).
  3. `AA 03 00 01 04 01 00 FE 78` -> requires `AA 03 04` and LE u32 `0..100` (battery %).
- Guarded by `hid_guard` strict feature-only allowlist (exactly these 3 64-byte frames; `write()` forbidden). `charging_known=False`.

### VGN ZHOU / OMNISOUND (`372E:10BB`, `#1617`/`#1622`, grade C)
- Sources: VGN V HUB 4.0.8 (`HdServe.getBattery`, pid `4283`) corroborated by `krisgfx9/Wireless-Device-Battery-Monitor` and `symNistaken/TaskbarVitals` (`src/drivers/vgn.cpp`).
- Target collection: `000C:0001` uniquely selected by runtime descriptor proof of Report ID `0x55` (`output_report_sizes["85"] == 64`, `input_report_sizes["85"] in 3..64`), avoiding sibling consumer-key `000C:0001` collections.
- Sends exact 64-byte read-only battery query `55 65 01 00...` via whitelisted Windows `HidD_SetOutputReport` (with guarded `hidapi.write` fallback under `hid_guard` exact-frame allowlist) and parses `55 65 <0..100>` (or unnumbered `65 <0..100>`), rejecting self-echoes. `charging_known=False`.

### AULA SC680 8K (`1D57:FA65`, `#1619`/`#1531`, zero-write passive, grade C)
- Source: `jinseob-dev/aula-sc680-mac` `docs/protocol.md` (reverse engineering of OEM `hiddriver_8k.dll` `0x10002630` + `Mouse.exe` `0x413A40` + v1.0.9 hardware capture `03 10 40 01 63` = 99%).
- Receive-only listener on `1D57:FA65` gated to exact `product_string == "2.4G 8K HS Receiver"` and unique `000A:0000` collection with runtime descriptor proof of Input `03` (5..4096B) or strict raw-descriptor unnumbered `00/5`. Parses only exact `03 10 40 01 <1..100>` (LE event `0x4010`, state `01` normal); charging state `02` carries no measured percentage and is rejected. Zero writes.

### EWEADN freqLinkHint:"c" (`A8A5:2255`, `#1610`/`#1614`, grade C)
- Source: Official EWEADN WebHID `sdk-mouse-freq` (`freqLinkHint: "c"`, `hidWriteMode: "c"`).
- On `A8A5:2255` `FF01:0010`, only when `product_string` matches the official EWEADN freq-c product allowlist and runtime descriptor proves bidirectional 64-byte Report ID `0xF0` (`"240": 64`), sends 64-byte `[F0 30 A5 0B 2E 01 01 01 00...]` and accepts `F0 30` / `AA 30` replies (`level@8`, `charge@9`). Legacy `MCHOSE G7` and unnumbered `00 55` receivers stay unchanged.

### MCHOSE G9 PRO (`291D:385D`, `#1602`/`#1613`) diagnostic projection fix
- Added `"接收器固件低于 0006，官方驱动也不支持电量"` to `_MCHOSE_HEADSET_REASONS` in `engine/diagnostics_projection.py` so older G9 PRO receivers report their concrete firmware floor instead of a blank `mchose_headset | unavailable |` status.


## 2026-12-04 v1.4.3-beta.1 post-release triage fixes

### MCHOSE V2 fallback & recognized diagnostics (`#1742`/`#1682`/`#1730`), A5 V2 Ultra `41E4:1102` (`#1693`), G3 Ultra `0BDA:4762` (`#1726`)
- **V2 21B/65B retry & diagnostics (`engine/providers/mchose.py`, `engine/server.py`, `engine/diagnostics_projection.py`)**: Removed the premature `if idx == 0 and not io_error: break` exit in `_read_collection` so both 65B and 21B read-only Feature Report `0x11 0x06` lengths are tried when the first length returns zero/echo without raising `OSError` (zero `0x12 0x06` writes). Added `MEASURED_VID (0x5253)`, `LEGACY_3837_PIDS`, `A5_PIDS`, `G7_VID/PID`, `41E4:1102`, and extended `0BDA:4762` names to `server.recognized_candidate_count("mchose")` and projected `"open failed on report 0x11"` so `mchose` surfaces concrete diagnostics instead of silent `unsupported`.
- **MCHOSE A5 V2 Ultra (`41E4:1102`, `#1693`, grade C)**: Archived official M HUB `main-DCRwBIvm.js` maps `"MCHOSE A5 V2 Ultra"` to `pids: ["4353", "4354", "4108"]` (`4354 = 0x1102`) on `vendorId: 0x41E4`, `usagePage: 0xFF01`, sharing the exact read-only Feature `0x11 0x06` (21B/65B) protocol as `3837:100C`. Strictly gated to exact `41E4:1102`, trimmed product name `"MCHOSE A5 V2 Ultra"`, resolved native `pnp:usb` parent, unique `FF01:0001`, and proven Feature `0x11` (all other `41E4` PIDs remain excluded).
- **MCHOSE G3 Ultra 8K/4K (`0BDA:4762`, `#1726`, grade C)**: Archived official M HUB `main-DCRwBIvm.js` (`isG3Mouse`) blocks only exact `"G3 Mouse"` while mapping `"G3 Mouse 8K"` / `"G3 Mouse 4K"` to `MCHOSE G3 Ultra 8K` / `4K` on `0BDA:4762` `FF01:0001` Feature `0x11 0x06` with the same `pay[2:4] == 0x4762` self-check. Exact `"G3 Mouse"` remains strictly blocked.

### MCHOSE K87 V3 2.4G (`3837:1015`, `#1683`, grade C)
- Archived official M HUB `main-DCRwBIvm.js` (`isK87V3`) explicitly maps `3837:1015` with exact product string `"MCHOSE K87 V3 2.4G"` to the `"qhw"` keyboard protocol identical to `MCHOSE G98 V3 2.4G` (`FF80:0001`, bidirectional Report `0x4D`). Added `"MCHOSE K87 V3 2.4G": "MCHOSE K87 V3"` to `mchose_qhw_keyboard.py` and `topology.py`.

### Logitech Bluetooth HID++ 2.0 transport label & BAS deduplication (`046D:B000..BFFF`, `#1723`)
- `engine/providers/logitech.py` now sets `via="bluetooth"` for Bluetooth HID++ 2.0 PIDs (`0xB000..0xBFFF`) on both live and cached statuses.
- `engine/server.py` adds `suppress_bluetooth_hidpp_duplicates()` to suppress redundant Windows `bluetooth` BAS cards when an online `logitech` Bluetooth HID++ reader reports the same device (matching model token overlap and bounded battery delta / unknown BAS level).

### VGN ZHOU (`372E:10BB`, `#1736`/`#1737`), VGN ryMs wired `colNN` (`391D:1004`, `#1752`), Sony & LEOBOG diagnostics (`#1750`, `#1732`/`#1662`)
- **VGN ZHOU (`engine/providers/vgn_zhou.py` + `engine/topology.py`)**: Real-hardware diagnostics (`#1736`/`#1737`) showed `output_report_sizes={}` because C-Media/Bolutek `000C:0001` exposes Report `0x55` output as a 64B constant-only array (`caps.output==64, ob==0, ov==0`, identical to `atk_headset.py`). Enabled `output_constant_only` proof in `topology.py` and `vgn_zhou.py` (still requiring proven Input `0x55`) and formatted bounded `report 55 length unproven` diagnostics.
- **VGN ryMs wired (`engine/providers/vgn_ry_ms.py` + `engine/diagnostics_projection.py`)**: Real-hardware diagnostics (`#1752`) showed `391D:1004` `FFFF:0002` enumerating on `mi_01&col02` after `FFFF:0001`. Relaxed wired path check to `&mi_01&col[0-9a-f]{2}` while keeping `interface_number == 1`, unique `FFFF:0002`, and 65B Feature `0x00` proof; registered `vgn_ry_ms` in `FIXED_FIRST_DIAGNOSTIC_PROVIDERS`.
- **Sony & LEOBOG diagnostics (`engine/providers/sony_gamepad.py`, `engine/providers/leobog_gm3.py`)**: Aligned `sony_gamepad` unproven diagnostic wording to `"input report XX length unproven..."` so `reader_health_summary` projects `in:01 unproven;declared=...` instead of a generic fallback (`#1750`); added privacy-safe structural framing flags (`len`, `rid_ok`, `cmd_ok`) in `leobog_gm3` when `258A:0138` returns a non-standard identity reply (`#1732`/`#1662`, zero raw device bytes/serials).


## 2026-12-04 v1.4.3-beta.1 wave 2 (post-triage new issues & local evidence)

### Razer Barracuda X 2.4G (`1532:0552`, `#1765`, 用户实机验证 — grade C)
- User hardware capture on `1532:0552` (MI_03 `FF00:0000`) confirmed full compatibility with `engine/providers/barracuda.py` PA protocol (`cmd 0x21 -> 01 80 0E 50 49 ... 21 01 01 33` = 51%, `cmd 0x2A -> ... 2A 01 01 00` = not charging, plus passive `0x20` link-state notification). Added `0x0552: "Razer Barracuda X (2.4 GHz)"` alongside `0x053A` in `barracuda.py` and indexed both via `PIDS` in `known_ids.py` (leaving `barracuda_x.py` `1532:0550` untouched).

### MCHOSE A5 V2 Ultra (`3837:100C`, `#1766`/`#1790`) & MCHOSE S9 PRO (`291D:385D`, `#1766`)
- **`3837:100C` Windows 11 `A5V2 topology_unproven` fix (`engine/topology.py` + `engine/providers/mchose.py`)**: RealTek `FF01:0001` declares Report `0x11` (21B) alongside Report `0x12` (65B) with fixed Usage; previously `topology.py` omitted `allow_fixed_usage=True` and `_descriptor_fallback` and rejected `sizes["17"] != caps.feature`, forcing `caps_complete=False` before setting `a5v2_descriptor_complete` and surfacing `A5V2 topology_unproven`. Aligned `3837:100C` Feature `0x11` proof with `K7 Ultra` / `A5 Ultra` / `41E4:1102` (still enforcing `pnp:usb` parent, exact `"MCHOSE A5 V2 Ultra"`, unique `FF01:0001`, and read-only `0x11 0x06` 2-reply stability).
- **`291D:385D` BLK P1 zero-I/O guard (`engine/providers/mchose_headset.py` + `engine/diagnostics_projection.py`)**: Archived official M HUB `main-DCRwBIvm.js` defines `FIXED_P1_MODEL_KEYS = ["MCHOSE S9 PRO", "MCHOSE G9", "MCHOSE V9"]` and throws `"属于 BLK P1，不支持该能力"` on battery reads. Added zero-I/O early return and projected diagnostic `"官方驱动确认该型号（BLK P1）不支持电量读取"`.

### Keychron Ultra-Link 8K (`3434:D028`, `#1767`) `FFC1:0001` Output `0xB3` + `B4/B6` fix
- `engine/topology.py` now proves `3434:D028`/`3434:D048` `(0xFFC1, 0x0001)` Report `0xB3/0xB4` via `battery_caps(..., allow_fixed_usage=True)` + `_descriptor_fallback`. `engine/providers/keychron.py` prefers proven `FFC1:0001` Output `0xB3 0x06` (parsing `B4 06` with bit 7 charging flag and `B6 E2` status frames, matching `skn_ultralink_8k.json`), retains legacy `interface_number == 4` Feature `0xB3` fallback, refuses to fall back to mouse `0001:0002`, and exports bounded `reader_diagnostics()` via `diagnostics_projection.py` + `server.py`.

### Lunafury LUNA33 (`373E:0033` 8K / `373E:0032` wired, `#1432`, grade C) & TYPE33EVO wired (`373E:0054`)
- Verified directly from live official WebHID bundle `https://mouse.lunafury.games/js/app.e66f70ae.js`: `LUNA33` (`373E:0032` wired, `373E:0033` 8K receiver) and `TYPE33` (`373E:0054` wired, `373E:0084` 8K receiver) share `IsNewProtocol: "1"`, `CoreVersion: "1.0.0.0"`, and identical `FFA0:0001 / FFFF:0000 / FFFF:0001` Feature 0 (65B) XVI `0x83` battery query. Added `0x0032`, `0x0033`, `0x0054` to `engine/providers/lunafury.py` and `engine/topology.py`.


## 2026-12-04 v1.4.3-beta.1 wave 3 (official driver static disassembly)

### GANSS GS3104T-PRO & GS3108T-PRO (`05AC:024F`, `#1270` / `#1776`, grade C)
- Evidence: Static unpacking and `objdump` disassembly (zero binary execution) of the maintainer-archived official `GS3104T-PRO驱动_固件_20250722.zip` (`SHA-256: 81f7d86e1b5d47d1b5bce5509821c7dc4d30d5dd22399cb7adb8793d5ece16de`):
  - `app/config.xml` binds `vid="05AC"`, `pid="024F"`, `product_name="GS3104T-PRO 2.4G"`, `hid_interface="VID_05AC&PID_024F&MI_03"`. Bundled firmware `DSM318_108K_RGB三模_HFD64KC200_V1.20_20250722_0x2765.exe` confirms the shared 104K/108K controller (`#1776` reports `05AC:024F "GS3108T-PRO 2.4G"` `FF59:0061 FF60:0061`).
  - `DeviceDriver.exe` (`0x43581d` + `0x44f490`) prepares `[0x00, 0x20, 0x01, 0x00 * 29, 0x21]` (33 bytes, additive checksum in byte 32), checks `reply[0] == 0x20`, reads `reply[3]` (`1..100%`, `0` ignored), and updates `BatteryCtrl::SetBatteryInfo(percent, 0)`.
- Reused `AulaF108ProProvider` (`engine/providers/aula_keyboard.py` + `engine/topology.py`), strictly gating `"GS3104T-PRO 2.4G"` and `"GS3108T-PRO 2.4G"` to `interface_number == 3` (`MI_03`) and proven 33-byte `FF60:0061` Report 0.

### Incott GHERO / G23 / G24 (`093A:522C` / `093A:622C`, `#1517`, zero-write passive, grade C)
- Evidence: Static unpacking and `objdump` disassembly (zero binary execution) of the maintainer-archived official `G23+G24整合驱动（打不开的用这个压缩包，解压缩）.rar` (`SHA-256: 376f5a181aacc3d2479672998134905a6e2165364181a958762adf6dade9d529`, `_E4773F9044EB47A8A6E26090479827EF`):
  - Targets `VID_093a&PID_522c` (observed in `#1517` as `"incott 8K wireless mouse"`) and `VID_093a&PID_622c` on `UsagePage == 0xFF05` (`0x4443ab` -> `FF05:0001`).
  - Passive reader thread (`0x446200` / `0x44625e` / `0x446298`) calls `ReadFile` for 33 bytes (`0x21`), filters `buf[0] == 0x09`, and dispatches `(buf[1]<<24)|(buf[2]<<16)|(buf[3]<<8)|buf[4]` via window message `0x80A`.
  - Handler `0x434610` + paint routine `0x401524`: `buf[2]` is battery percentage (`1..100%`, `0` ignored); `buf[1] == 0x00` selects `battery_fullh.png` (`charging = False`), while `buf[1] == 0x01` selects `battery_chargingh.png` (`charging = True`).
- Implemented zero-write `IncottProvider` (`engine/providers/incott.py`) enforced by `hid_guard.PASSIVE_READ_ONLY_PROVIDERS` and `check_code_hygiene.PASSIVE_READ_ONLY_PROVIDERS`. Strictly gated on `"incott" in product_string.casefold()` (so shared PixArt `093A:522C` devices from other brands are completely excluded from candidates, queries, and `known_ids.py` auto-triage) and runtime descriptor proof of Input Report `0x09` == 33 bytes.


## 2026-12-05 v1.4.3-beta.2 wave 1 (morning triage fixes & WebHID adaptations)

### AOC GKM100 (`1A2C:8FFF`, `#1678`, 用户实机验证 — grade C)
- User hardware probe on `1A2C:8FFF` (`Shinetek Technology`, `FF02:0002`, 65B unnumbered) confirmed `00 AA 55 CC 33 0E` returns `AA 55 CC 33 FD <percent@5> 01 ...` with monotonic drops `0x64 -> 0x63 -> 0x62` (100% -> 99% -> 98%). Updated `engine/families/builtin/langtu_keyboard.json` with `variants` accepting `at4 == 0x0E` (LANGTU) or `at4 == 0xFD` (AOC GKM100), keeping `at5 == 0x00` asleep and `charging_known = False`.

### 京造 JZ990 Pro V2 (`0C45:FEF9`, `#1755`, 用户实机验证 — grade C)
- User hardware probe on `0C45:FEF9` (`"JZ990 Pro"`, `FF60:0061`, 65B unnumbered) confirmed exact NUT75 query `00 AA 10 30 00 00 00 01` returns `55 10 30 00 ... payload[25]=87` (87%, matching keyboard). Added `"JZ990 Pro": "京造 JZ990 Pro"` to `engine/providers/weikav_nut75.py`, `engine/topology.py`, and `engine/server.py` (keeping shared `0C45:FEF9` strictly product-name gated so non-NUT75 receivers like `#1780` X87 V2 are never probed with NUT75 frames).

### ASTRO A50 Gen 4 (`9886:002C`, `#343`, 用户实机验证 — grade C)
- User `@Plaudern` verified on hardware (base `40372.40` / headset `39964.43`: 83% & 84% charging, 87% discharging) that `parse_gen4_battery()` decodes bit 7 accurately. Enabled `charging_known=True` in `engine/providers/astro.py`.

### Ausdom 阿斯盾 G02–G04 & M05–M06 (`363C:FF9B` et al., `#1819`, grade C)
- Verified directly from live official WebHID bundle `https://ausdomhub.com/assets/device-mKHbf-2L.js`: 23 Ausdom `363C` wired/dongle PIDs (`EA00/EA01/EA03`, `FD01..FD0A`, `FF92..FF9F`, including `#1819` `363C:FF9B` G04 Pro Dongle) on `FFA0:0002` use identical Report `0x0B` `[19, 0, 0]` (`0B 13 00`) and identical reply offsets (`e[17]=raw[18]` power, `e[16]=raw[17]` charging, `e[19]=raw[20]` wireless_connected) as `engine/families/builtin/ajazz_aj200.json`. Added all 23 PIDs to `ajazz_aj200.json`.

### LEOBOG GM5 / GM5 Pro (`04F3:026F`, `#1817`, zero-write passive — grade C)
- Verified directly from live official WebHID bundle `https://hid-driver.top/leobog/GM5/assets/index-CkTp_iOQ.js`: `04F3:026F` (`2.4G`) reports `batteryLevel` at payload byte 3 (`raw[4]` with Report ID `0x04`) via passive `oninputreport` on `000A:0000`, identical to `engine/providers/eweadn_x23.py`. Extended `eweadn_x23.py` to accept `"2.4G Wireless Receiver"` strictly on the unique `MI_01` `000A:0000` collection whose runtime descriptor proves Report ID `0x04` (32 bytes), rejecting `0%` asleep frames, zero writes.

### Diagnostics & Hardening (`#1842`/`#1843`/`#1821`, `#1753`, `#912`)
- `engine/providers/aula_sc360se.py`: appended privacy-safe `report_proof_summary(info, "input", include_declared=True)` on unproven `249A/248A` collections so field diagnostics expose the exact descriptor proof error.
- `engine/providers/mchose.py`: tightened `parse_g7` charging check from `bool(r[9])` to `r[9] == 1` to prevent non-1 status bytes from triggering false charging (`#1753`).
- `engine/compatibility.json`: recorded user hardware validation (`#912`) on `am_infinity_97`.

## 2026-12-05 Wave 2 Triage Adaptations & Collection Fixes (`v1.4.3-beta.2` target)

- **Inphic KP 8K / IN10-MAX (`1D57:FA65`, model `0x74`, `#1919` / `#1914`, zero-write passive, Grade C)**:
  - User hardware capture on Windows (`1D57:FA65` `"Inphic KP 8K"`, `FF00:0001`, Input Report `0x03`, 5 bytes) observed 10 identical passive notifications `03 74 41 01 2A` (`0x2A` = 42%, matching the official Inphic driver).
  - Added `0x74` to `fa6x_passive.MODELS[0xFA65]` with a narrow prefix guard requiring `(raw[2], raw[3]) == (0x41, 0x01)` and `1..100` percent (rejecting `0x40`, other state bytes, and `0xFA60`). Zero HID writes.
- **DAREU TM290 2.4G (`260D:1261`, `#1858`, Grade C)**:
  - User Windows capture on `MI_01&COL05 FF02:0002` (`"DAREU Receiver"`, manufacturer `"Compx"`, 17B Input/Output Report `0x08`) confirmed standard CompX/JM `sum=0x55` replies: `08 03 ... 4A` -> `08 03 00 00 00 01 01 ... 52` (`online = 1`) and `08 04 ... 49` -> `08 04 00 00 00 02 1E 00 ... 75` (`30%`, discharging).
  - Added `260D:1261` (`"DAREU Receiver"`) to `engine/families/builtin/dareu_jm_24g.json`, `_RECEIVER_PARENTS` in `engine/families/__init__.py`, and the fixed-usage 17B Report `0x08` caps proof branch in `engine/topology.py`.
- **VGN Dragonfly F1 V5 Ultra (`391D:1A2B`, `#1855`, collection match fix, Grade C)**:
  - `#1855` auto-collected Windows HID descriptor showed `391D:1A2B` exposes its unique `FFFF:0002` 65-byte Feature Report `0x00` collection on `MI_02` (without a `ColNN` suffix), which `vgn_ry_ms.matches_collection()` previously skipped because it required `interface_number == 1` and `&mi_01&col01`.
  - Updated `vgn_ry_ms.matches_collection()` to accept `391D:1A2B` on `interface_number == 2` with matching `vid_391d&pid_1a2b(?:&rev_....)?&mi_02(?:&col01)?` while keeping strict interface/path consistency, `FFFF:0002` uniqueness, `pnp:usb` parent check, and `feature_report_sizes == {"0": 65}` proof.
- **Razer BlackShark V3 Pro PS (`1532:101B`, `#1892`, Grade C)**:
  - Cross-verified between `cunningorb/windows-headset-control` (MIT, `crates/headset-device/src/select.rs` `SUPPORTED_PRODUCT_IDS = &[0x101B]` and `crates/headset-protocol/src/param.rs` `0x21` battery frame) and `#1892` Windows HID descriptor (`MI_05` `FF14:0001` 64B Input/Output Report `0x02`).
  - Added `1532:101B` to `engine/families/builtin/razer_blackshark_v3.json` (passive listen first + 60s-throttled read-only `0x21` query), `_RECEIVER_PARENTS` in `engine/families/__init__.py`, and the BlackShark V3 exclusion tuple in `engine/providers/razer.py`.

## 2026-12-05 Evolution Wave A1 (`evo-20261205-a1-gate-and-backlog-protocols`)

Clean-room implementations referencing `ferloom/Wireless-Device-Battery-Monitor` (BatteryHub v2.6, GPL-3.0; attributed in `THIRD_PARTY_NOTICES.md`) and calibrated tiered write-gate rules (`AGENTS.md`):

- **Sensitive receiver rate gate (`engine/rate_gate.py`, `ReceiverRateGate`)**:
  - Clean-room adaptation of BatteryHub v2.6 `gate.rs`: immediate first query during 30s startup window, 15s hot-plug settle after startup, 60s minimum interval on success reusing cached `DeviceStatus` with original `measured_at_utc`, exponential failure backoff `120s -> 240s -> 300s` (1st failure marks asleep retaining last valid reading; 2nd+ failure marks offline), and automatic slot reset after >150s absence.
  - Wired into `barracuda_x` (`1532:0550`), `barracuda` (`1532:053A`/`0552`, `#1765`), and `hyperx_stinger_core` (`03F0:0A8E/0A93`, `0951:170B/173F/1740`) to prevent audio dropouts from frequent polling.
- **Tiered HID write gate (`engine/hid_guard.py`)**:
  - Preserves Tier 0 permanent red lines (factory reset, pairing/unpairing, firmware flash/bootloader, silent background poll config writes).
  - Formalizes `WriteTier` (`TIER_0_FORBIDDEN`, `TIER_1_BATTERY_QUERY`, `TIER_2_EXPLICIT_USER_CONTROL`), `validate_dpi_value()` (safe range `100..20000` + step alignment + `dpi_out_of_range`/`dpi_step_adjusted`), and `explicit_user_control_context()` (physically isolated from background `poll`, concrete `allowed_paths`, bounded per-click write budget `1..16`, Tier 0 validators chained first).
- **Backlog high-frequency protocol verifications & extensions**:
  - `1D57:FA65` (`engine/providers/fa6x_passive.py`): added `0x73` (Inphic IN10R MAX, narrow `41/01` guard alongside `0x74`) and `confirm_readings()` 2-consecutive-frame spike guard suppressing unconfirmed lone `100%` (`state=0x01`) reconnect spikes while remaining strictly zero-write passive.
  - `0C45:FEF9` (`engine/providers/weikav_nut75.py` + `engine/topology.py`, `#1780` X87 V2): preserved exact 65B `00 AA 10 30` path for `NUT75 2.4G` and `JZ990 Pro` (`#1755`), and added `MI_03` `FF60:0061` `"2.4G Dongle"` support (33B 3-frame Sonix device-info read `AA 10 18 00` / `18 18` / `08 30 00 00 01` and 65B `AA 10 38` fallback; neutral name `"2.4G 无线键盘（0C45:FEF9）"`, Grade C).
  - `372E:106C` (`engine/providers/eweadn_x98_8k.py`, `#1749` isolation): added passive Wireless8K `FE 05 <level> <flags>` push decoding (from BatteryHub `aula_hero.rs` facts) on `FF60:0061` 20B while preserving strict collection isolation from `#1749` `FF05:0002` / `FF02..FF04`.
  - `391D:1A05` (`#1667`, `pulsar.py` CompX Report `08`) and `vgn_beiying` (`258A:024F/027F/027B`, `391D:2A01/2A02`, `FF02:0002` Report `0x13` 20B): cross-checked against BatteryHub `compx.rs` and `vgn_beiying.rs`; all VID:PIDs, framing, and `topology.py` descriptor proofs match.


## 2026-12-05 Evolution Wave B2 (`evo-20261205-b2-devices-airpods-phonelink-audio`)

Clean-room implementations referencing `ferloom/Wireless-Device-Battery-Monitor` (BatteryHub v2.6, GPL-3.0) and `AirPodsDesktop` (`AppleCP.h`, MIT), attributed in `THIRD_PARTY_NOTICES.md`:

- **Apple AirPods / Beats BLE Continuity Passive Reader (`engine/providers/airpods_ble.py`, Grade C, `PASSIVE_READ_ONLY_PROVIDERS`)**:
  - Strictly zero-write passive BLE advertisement listener (`Company ID 0x004C`, TLV walker locating type `0x07`, len `0x19`, subtype `0x01`, model `0x20xx` LE16).
  - Gated by Windows `cfgmgr32.dll` `BTHENUM` present/connected Apple audio enumeration (`_VID&0001004C` + `_PID&20xx` or connected AirPods/Beats name): when no Apple audio device is connected to this PC, the BLE scanner is never invoked (0% overhead, never leaks nearby strangers' AirPods).
  - Dual-bud AirPods emit Contract B `kind="earbuds"` and `buds={left, right, case, leftCharging, rightCharging, caseCharging, leftInCase, rightInCase}`; compatible top-level `percent` selects the lowest active (out-of-case) bud and falls back to charging case when both buds are in case. Single-battery AirPods Max / Beats models emit `kind="headset"` without `buds`.
  - Multi-packet side merge (`SIDE_KEEP_SECONDS=60`, `RSSI_SPREAD=15` dBm, bounded `MAX_ADDRESSES=64`) prevents rotating BLE MACs or weaker nearby pairs from corrupting state; scheduled in `server.py` at `AIRPODS_BLE_POLL_SECONDS=10`.
- **Microsoft Phone Link Start Menu Card Reader (`engine/providers/phone_link.py`, Grade C, `PASSIVE_READ_ONLY_PROVIDERS`)**:
  - Strictly read-only local JSON file reader (`%LOCALAPPDATA%\Packages\Microsoft.YourPhone_8wekyb3d8bbwe\LocalState\StartMenu\StartMenuCompanion.json`, 2 MiB size cap, UTF-8 BOM safe, bounded depth `16` / nodes `512`).
  - Parses localized connected `speak` suffixes (`- 已连接到你的电脑`, `- Connected to your PC`, `- PC に接続しました`) and battery `tooltip` strings across zh-CN / en-US / ja-JP; disconnected cards are ignored.
  - Enforces 30-minute (`1800s`) mtime expiry fallback: stale cards emit `level=None, level_unavailable=True, charging_known=False` so outdated phone percentages are never fabricated. Emits Contract B `kind="phone"`; scheduled at `PHONE_LINK_POLL_SECONDS=15`.

### 社区高热度外设引入评估（2026-12-05，供后续波次排期）

| 外设族 | 传输与协议形态 | 证据确定性 | 风险与前置约束 | 建议排期结论 |
| --- | --- | --- | --- | --- |
| **墨将 BIGBIG WON**（`413D:2104` 2.4G/有线，空载 `413D:2106` 跳过） | USB HID `MI_02` `FF7A:0001` 64B 无报告 ID；`A5 04 04 AD` → `A5 06 04 <level> <chg> <sum>`（padtune + BatteryHub 实机验证 79%） | **高（确定性最高）** | 协议帧极简、带校验和、仅读状态；电压估算充电期略有上冲，充电位准确 | **优先纳入下一批（Tier 1 声明式/独立 C 级）** |
| **盖世小鸡 GameSir**（`3537:1098` Nova 2 / `3537:100B` Cyclone 2 / `3537:10C5/10C6` G7 Pro） | USB HID `FF7A:0001` 65B（`00 01 01` → `raw[19]`，充电 `0xFF`）与 `FFF0:0040` Report `12`（`0F 03` / `0F 0B`）；已获 BrimDeck / HaloBattery / 实机佐证 | **高** | `3537:0575` 与 G7 空载接收器共用 PID，必须加产品名包含 `Cyclone` 门控并避开流式 `F4` 帧 | **优先纳入下一批（分型号严格描述符门控，C 级）** |
| **卓威 BenQ ZOWIE DW / U2**（`04A5:800A` DW / `04A5:8008` U2） | 双集合 HID：`FF03` Output `08 B4 15 00...`（16B）→ `FF04` Input `09 HH LL 00 C8` 电压换算；源自 `zowie-battery-tray` (MIT) | **高** | **存在同族高危指令（重启/解绑接收器）**，必须在 `hid_guard.py` 写入精确字节白名单仅放行 `08 B4 15 00...` 且锁双集合描述符证明 | **纳入下一批（强白名单 + 仅电压估算标注，C 级）** |
| **Royal Kludge RK MG6 Pro**（`2E3C:00A6/00E6` 2.4G，`00A5/00E5` 有线） | USB HID `FF00:0001` / `FFF2:0001` 64B Output `00 01 01 02 01` → `reply[3]` 在线位、`[6]` 电量、`[10]` USB 充电 | **中高** | BatteryHub 尚未实机验证；需等待至少 1 份本仓用户诊断描述符确认 64B 长度后快速接入 | **候补队列（有工单描述符即刻落地，C 级）** |
| **Samsung Galaxy Buds 系列**（Buds / Buds+ / Pro / FE） | 经典蓝牙 RFCOMM/SPP（`2E73A4AD-...` / `00001102-...`）打开串口后**零写入被动监听** `FD/FE` 帧（CRC-16/XMODEM）解析左/右/盒三电量 | **中高** | 需新建 Python Winsock `AF_BTH` RFCOMM 会话层（精简运行库需确认 ctypes `ws2_32.dll` 可行，且与三星官方 Buds 应用互斥抢占通道），限频 `>=300s` | **单列 Wave C/D 蓝牙音频专项（复用 Contract B `buds`）** |
| **Sony WH/WF MDR 蓝牙耳机**（XM4/XM5/LinkBuds 等） | 经典蓝牙 RFCOMM（双私有 UUID）MDR 帧 `3E type seq len payload sum 3C` 主动请求 `10 00/01/0A` 或 `22 00`（XM5 实机确认） | **中高** | 主动发起 RFCOMM 音频链路会话有历史反馈称过频可能引起视频暂停；需严格复用 `>=300s` 退避门控与音频类 CoD 过滤（隔离 PS5 手柄 `054C`） | **与 Galaxy Buds 合并单列蓝牙 RFCOMM 专项（限频 >=300s）** |
## oss-batch-v143b3

Open-source-first Clean-Room adaptations added in `v1.4.3-beta.3` (all Grade C, pending hardware verification):

- **AULA SC580SE (`248D:5B5F` / `248D:5B5E`)**: Reference `ferloom/Wireless-Device-Battery-Monitor` (GPL-3.0, `aula_sc580se.rs`), corroborated by #1789/#1922. `FF00:0001` 33B Feature `0x0C` query with strict `M057` model signature guard.
- **BIGBIG WON (`413D:2104`)**: Reference `deddroid/padtune` (`docs/PROTOCOL.md`) and `ferloom/Wireless-Device-Battery-Monitor` (GPL-3.0, `bigbigwon.rs`), corroborated by #1930. `FF7A:0001` unnumbered 64/65B read-only `A5 04 04 AD` + `A5 04 E2 8B`; idle `413D:2106` excluded.
- **GameSir (`3537:1098`, `103E/1050/100E`, `0575/100B/1035/10C5/10C6/10B7..10FE`)**: Reference `MoFeng2223/BrimDeck` (Apache-2.0), `ferloom/Wireless-Device-Battery-Monitor` (GPL-3.0), and `cyclone2-linux`, corroborated by #335/#786/#1026/#1503/#1633/#1909.
- **BenQ ZOWIE DW / U2 (`04A5:800A` / `04A5:8008`)**: Reference `IgnacioBarb/zowie-battery-tray` (MIT) and `ferloom/Wireless-Device-Battery-Monitor` (GPL-3.0, `zowie.rs`), corroborated by #1492/#1621. Read-only `08 B4 15` voltage query on `FF03:0000` -> `FF04:0000` `09 HH LL 00 C8`.
- **HyperX Cloud Flight 2 Wireless (`03F0:0AC1`)**: Reference `evren-oct/vigil-watt` and `ferloom/Wireless-Device-Battery-Monitor` (GPL-3.0, `hyperx_flight2.rs`), corroborated by #111/#612/#1421. Passive zero-write listener on `FF90:FF00` 64B.
- **Edifier Halo Space D1 (`2D99:E049`) & HECATE GX03 Ultra TWS (`35BB:A217`)**: Reference `s0ng1v/Octans` (GPL-3.0, `family_request.c`), corroborated by #131/#1004/#1515/#1748/#1894/#1895/#1921.
- **Sony INZONE H9 / H7 (`054C:0E53`)**: Reference `janit88/InZoneH9Tray`, `s0ng1v/Octans` (GPL-3.0, `sony_h9.c`), and `ferloom/Wireless-Device-Battery-Monitor` (GPL-3.0, `inzone.rs`), corroborated by #1439/#1594/#1767/#1769/#1776/#2357/#2468. Scoped SetupAPI COM serial `115200 8N1` (460800 fallback when link check is unanswered, DTR/RTS asserted) read-only Sony HCI GET (`0x21/0x01 -> 0x41/0x02 -> 0x41/0x04` txn 1/2 + `14 04 A0`).
- **Existing-provider PID expansions**: HECATE G3/G4 Max Dock (`35BB:A22B/A22C/A22D`, #1652/#1891), HECATE G3M PRO / G5M Ultra CompX (`35BB:D3FB/D017`, #681/#925/#1872/#1894), MCHOSE V9 Turbo (`3837:600D`, #1457/#1883), Valkyrie VK S1 (`10D6:B011`, #115/#1412/#1597), MCHOSE A7 Pro (`5253:1021`, #1973), BETOP Kunpeng 70C (`20BC:5174`, #1971), Rapoo VT9 Air / VT9 (`24AE:1200/1214/1244`, #1182/#1639/#1736/#1889), Dareu EK75 Pro / A980 Pro wired (`260D:0042/0046/1148`, #1736).
- **Logitech HERO 2 (`0x2202`) DPI list cap fix (`#1986`)**: Raised `parse_dpi_list` range expansion limit from 4096 to 65536 so HERO 2 sensors (`100..44000` step 5/1 on GPW4 / PRO X SUPERLIGHT 2c `046D:C09F`) expose inline DPI switching cleanly.


## 2026-12-06 Morning Triage Wave 1 (`v1.4.3-beta.4` target)

1. **MCHOSE G87 V3 (`3837:1015`, `#1883` / `#1999` / `#2016`, Grade C)**:
   - Three independent user diagnostics confirmed `"MCHOSE G87 V3 2.4G"` exposes the exact same `MI_02 FF80:0001` 64-byte Report `0x4D` IN/OUT collection as `MCHOSE G98 V3` / `K87 V3`. Added `"MCHOSE G87 V3 2.4G"` to `mchose_qhw_keyboard.py` and `topology.py` QHW caps whitelist.
2. **ATK ZERO / Phantom Ultimate (`373B:1155` / `124F` / `12CD`, `#2002`, Grade C)**:
   - `#2002` descriptor (`MI_03 FF05:0001`, 64-byte Report `0x08` IN/OUT) matches `ferloom/Wireless-Device-Battery-Monitor` `atk_zero.rs` (GPL-3.0) and existing BITMOUSE `08 7D 72 02 00 01 07 01` reader in `pulsar.py` (`NANO_PIDS[0x373B]`) + `topology.py`.
3. **HyperX Cloud Stinger 2 Wireless (`03F0:0D93`, `#2016`, Grade C)**:
   - Corroborated by `davidsantanaalves/HyperBatteryMonitor` (MIT, `CloudStinger2WirelessDevice.cs`), `ferloom/Wireless-Device-Battery-Monitor` (`hyperx_legacy.rs`), and `#2016` descriptor (`MI_03 Col03 FF90:0303`, 20B Report `0x06` IN/OUT). Extended `hyperx.py` to honor descriptor `output_report_length` (20B for `0x0D93`, preserving 52B default for Cloud II Wireless) and wired `ReceiverRateGate` on `0x0D93` to prevent audio disruption.
4. **Razer Kraken V4 (`1532:056C` / `056B`, `#1847` / `#1849`, Grade C)**:
   - Cross-checked against `HeyOkay/HaloBattery` (`providers/kraken_v4.py`, MIT) and `ferloom/Wireless-Device-Battery-Monitor` (`kraken_v4.rs`, GPL-3.0): relaxed `razer_blackshark_v2_hs_rx.json` and `razer_blackshark_v2_hs_wired.json` reply checks to match `r[2] & 0x1F == 0x00` (seq bits only), `count` span `01..30`, and extended `Checksum.equals` to accept `["00", "02"]` so a single battery query accepts both full-frame XOR and payload-only XOR without double-sending.
5. **EXX Alpha 6 (`3554:FB5F`, `#1987`, Grade C)**:
   - EWEADN sub-brand mouse exposing standard CompX `FF02:0002` collection; added `0xFB5F` to `pulsar.PIDS[0x3554]`, `STRICT_COMPX_IDS`, and `topology.py` (strict 17-byte Report `0x08` guard).
6. **Valkyrie VK99 / VK99 Pro (`05AC:024F` `"VK99Pro Wireless Receiver"`, PR `#1994` `@unmmx`, hardware-verified 87%, Grade C)**:
   - Same Sonix/HFD 33B `20 01` query (`20 01 00 57 ... 78` = 87%) as AULA F108; added to `aula_keyboard.py` and `topology.py`.
7. **Bloody R72 Pro Duo (`1956:3064` / `1956:3031`, PR `#1994` `@unmmx`, USBPcap + hardware-verified 80%, Grade C)**:
   - Hardened Clean-Room `engine/providers/bloody_r72pro.py` using `hid_guard.open_device()`, `hidlist.enumerate`, `pnp:usb` parent & unique `FF02:0001` (Feature 9B fail-closed via `topology.py`) / `FF01:0001` (Input 8B) checks, strict 2-frame Feature allowlist in `hid_guard.py` (Output write forbidden), cached-0 direct fallback, and privacy-safe diagnostics.
8. **Acer OKR239 3-Mode Wireless Combo (`A8A6:3353` / `3351` / `3352`, PR `#2004` `@200737914-oss`, Win11 hardware-verified 81% / 100% charging, Grade C)**:
   - Hardened Clean-Room `engine/providers/acer_okr239.py` registered as a first-class provider (no `standard_hid` wrapper), using `hid_guard.open_device()`, strict 1-frame 65B Output allowlist in `hid_guard.py` (Feature write forbidden), `topology.py` 65/65B caps collection, thread-safe atomic state persistence, and privacy-safe diagnostics.

## 2026-12-06 Triage Wave 2 (`v1.4.3-beta.4` target)

1. **EWEADN X23 Pro Receiver `col03`/`col04` fix (`04F3:026F`, `#2018` / `#2020`)**:
   - Real-hardware diagnostics showed `04F3:026F "X23 Pro Receiver"` enumerating its passive 32-byte Input Report `0x04` on `mi_01&col03` while `col04` was feature-only (`in:none`), matching `ferloom/eweadn_x23.rs`. Relaxed `eweadn_x23.matches_collection` for `"X23 Pro Receiver"` to accept any `mi_01&col*` on `000A:0000` and select strictly the unique collection with a proven 32-byte input report (zero-write passive).
2. **GANSS GS3104T-PRO / GS3108T-PRO (`#2013`) `AA 10 18` fallback & LANGTU LT95 Pro (`05AC:024F`, `#2026`, Grade C)**:
   - `#2013` reported `aula_keyboard | battery reply rejected` on `GS3104T-PRO 2.4G` (`MI_03 FF60:0061 33/33B`); corroborated by `ferloom/sonix.rs` (`#968`, 77% capture), which shows GS3104T-PRO answering the read-only `00 AA 10 18 00` device-info frame (`55 10 18 00 ... reply[25] = pct`). Added read-only `AA 10 18` fallback in `AulaF108ProProvider._query` for GANSS & `LT95PRO-2.4G` and whitelisted `"LT95PRO-2.4G"` on `MI_03 FF60:0061` in `aula_keyboard.py` and `topology.py`.
3. **HyperX open-source PID coverage (`0951:1713` `#2019`/`#2025`, `03F0:0B93`, `03F0:0C8C`, `03F0:069F`, Grade C)**:
   - Cross-checked against `ferloom/Wireless-Device-Battery-Monitor` (`hyperx_legacy.rs`, GPL-3.0) and `#2019`/`#2025` descriptor (`0951:1713` Kingston `FF00:0001 f:FF=64`): added `0951:1713` & `03F0:0B93` to `hyperx_stinger_core.py` (using PlayStation retrying `FF 12 05` path + `ReceiverRateGate`) and `topology.py`; added `03F0:0C8C` (Cloud Flight PlayStation) to `hyperx.py` (20B + `ReceiverRateGate`) and `topology.py`; added `03F0:069F` (Cloud II Core Wireless) to `hyperx_cloud3.py`.
4. **V3Pro 2.4G (`A8A5:2255`, `#2023`, Grade C)**:
   - `#2023` descriptor (`A8A5:2255 "V3Pro 2.4G" YJX-CHIP MI_02 FF01:0010 i:F0=64 o:F0=64`) matches the proven EWEADN `freq-c` `0xF0/64` protocol in `mchose.py` + `topology.py`. Added `"v3pro 2.4g"` to `EWEADN_FREQ_C_PRODUCTS`.
5. **Semico wired keyboards (`1A2C:A034` Attack Shark X98 / `1A2C:A036` AJAZZ AK820 Max Plus, Grade C)**:
   - Corroborated by `ferloom/semico.rs` (GPL-3.0, `openajazz` / `Kraber`): same `FF02:0002` 65B `AA 55 CC 33 0E` protocol as `1A2C:8FFF` in `engine/families/builtin/langtu_keyboard.json`.
6. **Dareu EM901X wired (`260D:1090`) & Sharkoon Skiller SGM50W (`260D:1125`, Grade C)**:
   - Corroborated by `ferloom/dareu_em901x.rs` (`TaskbarVitals` GPL-3.0): same `FF02:0002` Feature `0x08` (17B) -> `FF01:0000` Input `0x09` (17B) split CompX protocol as `260D:1074` in `dareu.py` and `topology.py`.
7. **Machenike L7 Mix (`248A:FF4C` receiver / `248A:FF4E` USB cable, Grade C)**:
   - Clean-Room `engine/providers/machenike_l7mix.py` from `TaskbarVitals` (`docs/machenike.md`, hardware-verified on both transports) / `ferloom/machenike.rs`: strictly gated on `248A:FF4C/FF4E`, `"l7 mix"` product name, `MI_01`/`MI_02`, `008C:0001`, `topology.py` Feature `0x51` proof (`21..65B`), `hid_guard.open_device()` single-frame Feature allowlist (`51 06 00...`, Output write forbidden), and in-frame `8A 24 4E FF` ID check.

## 2026-12-06 Triage Wave 3 (`v1.4.3-beta.4` target)

1. **LANGTU T87 Ultra 2.4G (`0C45:FEFC`, `"T87Ultra-2.4G"`, `mfr: HFD`, `MI_03 FF80:0001` 33/33B, `#2012`, Grade C)**:
   - `#2012` live descriptor proved `0C45:FEFC "T87Ultra-2.4G"` `MI_03` `FF80:0001` unnumbered `33/33B` (`i:00=33, o:00=33`), matching the HFD `0C45:FEFC FF80:0001` 33B protocol corroborated by `ferloom/Wireless-Device-Battery-Monitor` (`aula_hub.rs` / MIT `HeyOkay/HaloBattery`) and official `hub.aulacn.com`.
   - Extended `engine/providers/aula_f87v2c.py` and `engine/topology.py` with a dedicated mode `"C"` strictly gated on `0C45:FEFC`, exact product string `"t87ultra-2.4g"`, `MI_03` (`interface_number == 3`), `FF80:0001`, and proven `{"0": 33}` Input/Output reports. Sends read-only `00 AA 10 18 00` (33B) and parses `55 10 18 00 ... reply[25] = 1..100` (rejecting `0%` asleep placeholder, without requiring AULA's `38A6:2712` ID bytes).
2. **Delux M900 Pro 8K & 13-Model Delux 8K HS Receiver Family (`1D57:FA65`, `"2.4G 8K HS Receiver"`, `ver=0016`, `000A:0000 in:00/5`, `#1963`, Grade C)**:
   - Static disassembly of official `DELUX Gaming Driver 20251112` (`DELUX.exe` `0x4195b8`, `0x41a160..0x41ad70`, `0x4cf05c..0x4cf3ad`, `0x4d89dc`, `0x4ec3fa`; never executed) proved pure receive-only passive HID reads on `1D57:FA65` `000A:0000` with 5-byte frames `[0x03, model, 0x40, state, pct]` across 13 Delux model bytes (`0x21, 0x29, 0x30, 0x32, 0x34, 0x37, 0x38, 0x39, 0x3A, 0x3D, 0x3F, 0x50, 0x56`): `state == 0x01` reports real `1..100%`, while `state == 0x02` (synthetic 100%) and `state == 0x03` (charging animation) are rejected.
   - Root cause in `fa6x_passive.py`: `#1963`'s LXDDZ `"2.4G 8K HS Receiver"` also carries `bcdDevice 0x0016`, so `legacy_release()` preempted `is_sc680_8k_receiver()` and rejected `in:00/5`. Fixed precedence in `Fa6xPassiveProvider._pick()` so exact `"2.4G 8K HS Receiver"` is matched before `legacy_release()` (preserving `legacy_in10` on other `ver & 0xFF == 0x16` receivers) and added the 13 verified Delux model bytes to `HS_8K_RECEIVER_MODELS`.
3. **ATK NearLink EVISION Mouse Family (`373B:108C / 1179 / 108B / 1156 / 11B5`, `FFB2:0001` 64B, `#1972`, Grade C)**:
   - Clean-Room `engine/providers/atk_nearlink.py` from official `hub.atk.pro` v3.2.35 WebHID protocol facts (`useDevice` class `jr extends Mee`, `fc.power_info = 26 = 0x1A`, `vo.BUFFER_LEN = 63`, `vo.DATA_OFFSET = 7`, `dv.createBattery`, `utils` `p(raw)` all-zero disconnect check).
   - Strictly gated on exact 5 PIDs (`108C` ATK X1 NearLink 8K dongle `#1972`, `1179` ATK F1 NearLink 8K dongle, `108B`/`1156`/`11B5` wired 8K), native `pnp:usb` parent, unique `FFB2:0001` collection, and `topology.py` descriptor-proven 64B Input/Output Report `0x05` (wireless) or `0x04` (wired). Uses `hid_guard.open_device()` with strict single-command Output allowlist (`04|05 <1..FE> 00 1A 00...`, Feature write permanently forbidden), exact sequence matching, all-zero offline rejection, `0xFF` error/echo rejection, `raw[8] = 1..100%`, `raw[9] = 0|1` charging. Added all 5 PIDs to `pulsar.ATK_DEDICATED_PIDS`.
4. **ATK BITMOUSE 8K/NANO Receivers (`373B` `FF05:0001`, 14 conflict-free PIDs, Grade C)**:
   - Added 14 verified conflict-free official `receiver: true` BITMOUSE `373B` 8K/NANO receiver PIDs from `hub.atk.pro` v3.2.35 (`0x1290, 0x1291, 0x12D1, 0x12EA, 0x1302, 0x1315, 0x1332, 0x133E, 0x133F, 0x1346, 0x1347, 0x1348, 0x134B, 0x1375`) to `pulsar.NANO_PIDS[0x373B]` and `topology.py` (descriptor-proven `FF05:0001` Report `0x08` 64B).
5. **Static-analysis verdicts on remaining watchlist items (not added, kept honest)**:
   - `#2027` AULA S100 (`1A2C:7FFF`): absent from `hub.aulacn.com` WebHID JS (only `1A2C:9902` is listed) and open-source repos; 2.4G battery protocol remains unknown (Bluetooth works natively).
   - `#1947` VGN Zhou Pro Max Jieli revision (`372E:10BB`, `000C:0001 i:FD=32, o:FD=32, f:ED=16`): absent from `hub.vgnlab.com` WebHID JS; requires Jieli audio desktop driver or USBPcap.
   - `#1955`/`#1958` Dareu EM901 (`260D:1026`) & EK810 (`25A7:FA70`): absent from `dr.dareu.com` v1.3.26 WebHID JS; legacy models pending user wired/official driver evidence.

## 2026-12-06 Triage Wave 4 (`v1.4.3-beta.4` target)

1. **AirPods BLE WinRT in-process scanner fix (`#2031` / `#2070`, `engine/providers/airpods_ble.py`)**:
   - Live Windows PowerShell 5.1 reproduction proved two fatal crashes in the original PowerShell BLE watcher script: `$watcher.AdvertisementFilter.Advertisement.ManufacturerData.Add(...)` threw `MethodNotFound` on `System.__ComObject` AND `Register-ObjectEvent -InputObject $watcher -EventName Received` threw `INVALID_REGISTRATION` ("Windows PowerShell cannot subscribe to Windows RT events"), causing 100% of Windows machines to silently receive zero BLE packets.
   - Replaced the PowerShell subprocess with a live-verified, zero-subprocess, pure Python `ctypes` WinRT COM implementation (`combase.dll` `RoInitialize(1)` / `RoActivateInstance("Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementWatcher")` / `put_ScanningMode(0)` / `add_Received` / `IBluetoothLEAdvertisement::get_ManufacturerData` slot 11 / `IBufferByteAccess::Buffer`) running in a bounded MTA worker thread. Also widened `_APPLE_VID_PID_RE` to `_VID&000[12]004C` (covering both Bluetooth SIG `0001` and USB-IF `0002` PnP forms).
2. **Phone Link + Bluetooth duplicate iPhone 3-card collapse (`#2039`, `engine/providers/bluetooth.py` + `engine/server.py`)**:
   - `#2039` showed one connected iPhone producing 3 cards (`iPhone` 93% + bogus `iPhone` 100% via Bluetooth + `iPhone666` 93% via Phone Link).
   - `bluetooth.py` now reads `DEVPKEY_Device_ContainerId` in `_read_pnp_cfgmgr32`, collapses same-container Classic+BLE duplicates (preferring fresh non-100% HFP over static 100% BLE), and suppresses a stuck `100%` generic `"iPhone"`/`"Android"` twin when a `1..99%` twin exists.
   - `server.py` adds `suppress_bluetooth_phone_link_duplicates()` right after `suppress_bluetooth_hidpp_duplicates()` so redundant online Bluetooth `device`/`phone` entries are collapsed into `hiddenDuplicates` (`reason: "bluetooth_phone_link_duplicate"`) when `phone_link` is actively reporting the phone.
3. **Inphic IN10 `ver=0016` unnumbered `in:00/5` fix (`#2039` / `#264` / `#356` / `#470`, `engine/providers/fa6x_passive.py` + `engine/topology.py`)**:
   - `#2039` supplied the first real Windows descriptor for `1D57:FA65 "Inphic IN10"` (`ver=0016`, `MI_02 col03 000A:0000 len=[5,0,0]`, `in:00/5`). Enabled descriptor-proven unnumbered `{"0": 5}` (`legacy_in10_unnumbered`) alongside numbered `in:03` for `legacy_in10`, keeping zero writes and exact `03 93 40` parsing.
4. **AULA `F108Pro Dongle` (`05AC:024F`) dual `FF60:0061` disambiguation (`#2076`, `engine/providers/aula_keyboard.py`)**:
   - `#2076` exposed two `FF60:0061` collections on `"F108Pro Dongle"` (`MI_03` 33B + `MI_04` 65B), causing `collection missing or ambiguous`. Added `F108_PRODUCT` to `MI_03` narrowing when `interface_number == 3` is present while preserving fail-closed duplicate-`MI_03` rejection.
5. **XIBERIA `K02S PRO` (`36F9:C001`, `#2035`/`#2072`) & `10D6:4801` (`XIBERIA K03S` / `K02BS`, `#2053`/`#2074`, Grade C)**:
   - Added `K02S PRO` (`36F9:C001`, `"K02S PRO"`) to `engine/families/builtin/xiberia_k03s_c001.json`.
   - Added `10D6:4801` (`"XIBERIA K03S"` & `"K02BS"`, Actions `FF90:0001 i:55=64/64` constant-only output) and read-only `55 65 01` fallback to `engine/families/builtin/xiberia.json`; updated `engine/families/__init__.py` to check `vid = proved[0][0].vendor_id` instead of hardcoded `0x36F9`.
6. **Honest open-source check on `35BB:A008` (HECATE G5 wireless Jieli, `#2038`/`#2046`/`#2047`/`#2068`)**:
   - Verified `35BB:A008` uses a Jieli `FF02:0002 i:02=64 o:02=64` stack (distinct from `hecate_g5max`'s `0xD0`/`0xE0` `35 BB 01 00`) and has no public battery protocol in `battery-hub` or other open-source repos; remains waiting for official HECATE Gaming Center USBPcap.

## 2026-12-06 Wave 5 Evening Triage Fixes & Open-Source/Driver-Backed Adaptations

- **Logitech HID++ `0x2202` (`EXTENDED_ADJUSTABLE_DPI`) Paged List & Fallback (`#2082` PRO X SUPERLIGHT 2c `046D:C54D`, `engine/providers/logitech.py`)**:
  - Cross-checked against `pwr-Solaar/Solaar` (`settings_templates.py` `produce_dpi_list` @ `e7304c4c`) and `OpenMouse-Project/mouse-protocol` (`src/drivers/logitech/hidpp.ts` `getDpiOptions` lines 1225–1254).
  - Previously `logitech.py` read only page 0 of `0x2202` `fn 2` (`[0, 0]`) into a 14-byte buffer (`[0] + reply[3:]`, which failed `len >= 16` when unterminated on page 0), rejected ranges where `(last - first) % step != 0`, and never fell back from `0x2201` to `0x2202` if a dual-feature mouse errored on `0x2201`.
  - Updated `_read_extended_dpi_list` to iterate `[0, direction, page]` (`page = 0..15`), accumulate `reply[3:]` until an even-aligned `0x0000` terminator, expand `range(first + step, last + 1, step)` bounded by `<= 65536`, fall back to `0x2202` when `0x2201` is absent or errors, and log privacy-safe fixed `dpi=<error>` tokens into `self._diag`. No `0x8100` profile writes are ever sent.
- **Inphic KP 8K `ver=0116` Passive Unnumbered 5B Route (`#2086`, `1D57:FA65`, `engine/providers/fa6x_passive.py`, Grade C)**:
  - Live diagnostic `#2086` (`1D57:FA65`, `prod: "Inphic KP 8K"`, `ver=0116`) exposes `MI_02 col03 000A:0000` with unnumbered 5-byte Input (`in:00/5`) and companion `MI_02 col04 FF00:0001` (`64/64B`), unlike `ver=0118` (`#1919`) which puts numbered `i:03=5/5` on `FF00:0001`.
  - Because `0x0116 & 0xFF == 0x16`, `legacy_release()` routed `KP 8K` into `legacy_in10` and failed `in:03 unproven`. Added strictly gated `kp_8k_unnumbered` variant (`product_string == "Inphic KP 8K"`, `release_number == 0x0116`, `000A:0000`, `input_report_length == 5`, `input_report_sizes == {"0": 5}`, `input_report_proof == "descriptor"`), accepting only exact 5-byte `[0x03, 0x74, 0x40|0x41, 0x01, 1..100]` with `guard_lone_100=True`. Zero writes.
- **CHERRY XTRFY M50 Wireless (`#2085`, `046A:01D3`, `engine/families/builtin/cherry_m50.json`, Grade C)**:
  - Clean-Room declarative family from `ferloom/Wireless-Device-Battery-Monitor@c91739807df27e727ebc72d049300aaf89ab688a` (`src/drivers/cherry_m50.rs`, GPL-3.0, USBPcap `#1044`) corroborated by live `#2085` descriptor (`046A:01D3 "M50 Wireless Dongle"`, `FFA0:0002`, `i:A1=64/2(single_id_caps_maximum)`, `o:A0=64/2(single_id_caps_maximum)`).
  - Output Report `0xA0` (64B) `A0 02` -> Input Report `0xA1` (64B) `A1 02 ... 02 25 <pct 1..100>` at offsets `20..22`; charging state unknown.
- **EWEADN GS01 (`#2081`, `3151:5031`, `engine/families/builtin/rongyuan_mouse.json`, Grade C)**:
  - Confirmed by official web driver `new-hub.eweadn.cn` (`3.3.6`, `vendorId:12625, productId:20529, is4G:true, solutionRovider:"rongyuan", usagePage:65535, usage:2, protocol:"ry-receiver"`), `ferloom/Wireless-Device-Battery-Monitor` `src/drivers/rongyuan.rs` (`0x31515031`), and live `#2081` descriptor (`MI_02 FFFF:0002 f:00=65/65`).
- **EWEADN X98 (1K) Touch (`#1933`, `258A:0233`, `engine/providers/vgn_beiying.py` + `engine/topology.py`, Grade C)**:
  - Confirmed by official web driver `new-hub.eweadn.cn` (`3.3.6`, `vendorId:9610, productId:563, is4G:true, displayname:"X98 (1K) Touch", solutionRovider:"beiying"`) and live `#1933` descriptor (`258A:0233 "Gaming KB"`, `mfr:"SINOWEALTH"`, `MI_01 col01 FF02:0002`, `i:13=20 o:13=20`).
- **IROK HE3 (`#2093`, `3554:F5E1`, `engine/providers/pulsar.py` + `engine/topology.py`, Grade C)**:
  - Live `#2093` descriptor (`3554:F5E1 "IROK HE3"`, `mfr:"Compx"`, `MI_01 col05 FF02:0002`, `i:08=17 o:08=17`, plus standard CompX sibling pages `FF03/FF04/FF05`). Enrolled in `IROK_STRICT_IDS` (strict bidirectional Report `08/17B`, battery-only, charging unknown, no DPI).
- **ATK N9 V2 PRO / Ultimate / ULTRA Wired USB (`#1814`, `373B:12D3` / `1261` / `12D5`, `engine/providers/atk_headset.py` + `engine/topology.py` + `engine/server.py`, Grade C)**:
  - Official `ATK Hub 3.2.31` (`demoMode.store-DxbvbikM.js`) routes wired `4819` (`0x12D3`), `4705` (`0x1261`), and `4821` (`0x12D5`) to the exact same `model:"bolutek"` / `firmwareMark:"bolutek"` controller as dongles `12D4`/`1262`/`12D6`. Live `#1814` descriptor confirms `373B:12D3 "ATK N9V2 PRO"` (`mfr:"Actions"`, `MI_00 col03 FF90:0001`, `i:55=64/64` constant-only output) matches `373B:12D4` byte-for-byte, with user ATK HUB screenshot proving live wired battery readout. Added `1261`/`12D3`/`12D5` to `atk_headset.PIDS`, `topology.py`, `pulsar.ATK_HEADSET_PIDS`, and `server.CHARGING_TWINS` so wired+dongle dual cards fold cleanly.

## 2026-12-06 Wave 6 Gate Relaxations, Official Driver Disassembly & Open-Source Protocol Fusion

- **Gate Relaxations (Maintainer calibration 2026-12-06 — keep Tier 0 hard red lines, drop over-strict descriptor/topology blockers so Grade C hardware can validate live)**:
  - **`aula_sc360se.py` + `topology.py` (`249A:5C2F` / `248A:5D2E`, unblocks `#1842`/`#1843`/`#1821`/`#1486`/`#1487`/`#1495`)**: Real Windows `249A:5C2F` `MI_02` `0001:0000` collections expose `input_report_length == 33` and `output_report_length == 33` with `report_sizes=None`. Relaxed `_reports_proven()` and `topology.py` `caps_complete` to accept `sizes is None` when exact bidirectional length is 33B (still rejecting conflicting numbered report maps like `{"1": 33}`).
  - **`mchose.py` (`3837:100C` MCHOSE A5 V2 Ultra `#1790`, `3837:1001` K7 Ultra, `41E4:1102`, `0BDA:4762` A5 Ultra, plus 1st-gen `2023:F017/F018`)**: Dropped the brittle cross-interface `a5v2_topology` / `a5v2_descriptor_complete` gate on `_pick_a5v2()` in favor of the clean single-parent + unique `FF01:0001` collection + `Feature 21/65B` gate (also allowing `feature_report_sizes=None` when `feature_report_length in (21, 65)` and no descriptor error). Added `2023:F017` (`MCHOSE A5 Pro (wired)`) and `2023:F018` (`MCHOSE A5 Pro Max (receiver)`) to `A5_PIDS`.
  - **`mchose_v9pro2.py` + `topology.py` (`3837:6011` V9 Pro 2 & `3837:6013` R9 `#1682`)**: Fixed USB parent matching to allow optional `&rev_[0-9a-f]{4}`, added `_descriptor_fallback` in `topology.py`, and accepted async battery notification topic `00 04 22` alongside `00 01 0B`.
- **SAVAGE SG5/SG6/SG7 Pro / SG5 Ultra Dock (`#1388`, `38C4:C795/C746/C747/C748/C750`, `engine/families/builtin/savage_sg.json`, Grade C)**:
  - Static disassembly of official `SAVAGE_Wireless_8KM_Esport_20260807.exe` (`ESAPI.dll` `GetBatteryValue @ 0x10002f60`, never executed, no code copied) + `#1388` live descriptor (`38C4:C795 MI_02 FF02:0001 i:00=65/65 o:00=65/65`).
  - Sends read-only unnumbered Output `00 8B 00 00 00 00 00 00 74` (`0xFF - 0x8B = 0x74`), parses 64B reply `reply[0] == 0x8B` -> `reply[1]` (`1..100%`).
- **AULA VID `0x38A6` Wireless Headsets (`engine/families/builtin/aula_headset_38a6.json` + `aula_x5.json`, Grade C)**:
  - Static disassembly of official `AULA_Driver_v0.9.45.exe` (`0x1400a6da0` G7/A7 battery parser + `38A6` PIDs `001A`/`0025`/`0027`/`0029`) combined with `ferloom/Wireless-Device-Battery-Monitor@c9173980` (`headsets_55.rs` `38A6:0001` A7Pro, `aula_x5.rs` `38A6:28F9` AULA X5).
  - `aula_headset_38a6` (`FF90:0001`, Report `0x55/64B`, enrolled in `_XIBERIA_CONSTANT_OUTPUT_FAMILIES`): `55 65 01` -> `55 65 <pct> <state>` (`02`=discharging, `03`/`00`=charging, `04`=full, `1A`=offline/asleep).
  - `aula_x5` (`38A6:28F9`, `FFA8:0002`, Report `0x0B/0x0A` 64B): link gate `0B D0` -> `0A D0 .. 00 <0/1>` then `0B 81` -> `0A 81 .. 00 ... [17]=charging [18]=percent`.
- **BY-tech `372E` Mouse Family Expansion (`#2084`/`#2090` `IPI 雾 372E:10F9`, `IPI PIAO 1014`, `EWEADN 1033/1055`, `RK M3 1019/102A`, `MACHENIKE L9 X1 101F/1020/104F`, `engine/providers/eweadn_s9pro.py` + `topology.py`, Grade C)**:
  - Restated cleanly from `ferloom/Wireless-Device-Battery-Monitor@c9173980` (`eweadn_s9.rs`, `piao.rs`) plus `#2084`/`#2090` live descriptor (`372E:10F9 MI_03 FF00:0001 f:03=64`). Supports `seq=0` and `seq=2` Feature `03/64` requests, parses both standard `reply[6]&0x7F` and PIAO/雾 `reply[5]==0x4F -> reply[7]&0x7F` frames, with single `seq=2` fallback on `10F9` if `seq=0` is silent. Zero overlap with `eweadn_beiyin.json`.
- **SXS W910 (`B6A4:4101`, `engine/providers/langtu_m8led.py` + `topology.py`, Grade C)** & **Darmoshark M3 PRO (`1915:0725/0734/072D`, `waizowl_ogm_8k.json` & `darmoshark_n5_wired.json`, Grade C)**:
  - Restated cleanly from `ferloom/Wireless-Device-Battery-Monitor@c9173980` (`sxs_w910.rs` & `darmoshark_m3pro.rs`).

## 2026-12-06 Wave 7 New Issues & Official AULA G9 Disassembly

- **AULA G9 Wireless Headset (`#1818`, `38A6:0021` / `38A6:0030`, `engine/families/builtin/aula_g9.json`, Grade C)**:
  - Static disassembly of official `AULA_Driver_v0.9.45.exe` (`0x1400b1079` query builder `AB 47 4D 06 01 00` + `0x1400a74d0..0x1400a7714` `AB 47 4D 86` parser, never executed, no code copied) + `#1818` live descriptor (`38A6:0030 "AULA G9"`, `FFAB:0000`).
  - Sends 64B Output Report `0xAB`: `AB 47 4D 06 01 00`, parses `AB 47 4D 86 <len>`: `len=03` (`01 <connected 0/1> <pct 1..100>`) or `len=04` (`<connected 0/1> <pct 1..100> <charge 0|1|2> <full>`), with `connected=0` treated as asleep/offline.
- **Inphic `2.4G 8K Receiver` (`#2101`, `1D57:FA65`, `ver=0116`, `engine/providers/fa6x_passive.py` + `engine/topology.py`, Grade C)**:
  - Live `#2101` diagnostic confirms `"Inphic 2.4G 8K Receiver"` (`ver=0116`) uses the same unnumbered 5-byte `000A:0000` (`in:00/5`) passive route as `"Inphic KP 8K"` (`#2086`). Added `"Inphic 2.4G 8K Receiver"` to `INPHIC_8K_LEGACY_PRODUCTS` (allowing `FA65` models + `0x93`, `guard_lone_100=True`, zero writes) and enrolled both `ver=0116` products in `topology.py` `is_fa65_000a_unnumbered`.
- **AJAZZ AK992 (`#2100`, `320F:50C3`, `"2.4G Receiver"`, `FF1C:0092`, `engine/families/builtin/akko_ff1c.json`, Grade C)**:
  - Enrolled `320F:50C3` (`productString: "2.4G Receiver"`, `kind: "keyboard"`) on EVision/Telink `FF1C:0092` Report `0x04` 64B.
- **Razer Kraken V4 / Barracuda X Chroma / BlackShark V2 HS Passive Listen Fix (`#1847`/`#1849`, `razer_blackshark_v2_hs_rx.json` & `razer_blackshark_v2_hs_wired.json`)**:
  - `battery-listen` previously matched `{"at": 2, "mask": "1F", "eq": "00"}`, dropping 31/32 unsolicited headset pushes with non-zero sequence numbers. Changed to `{"at": 2, "mask": "E0", "eq": "60"}` so all valid unsolicited pushes are accepted before falling back to the 60s-throttled active query.
- **Honest hardware revision record on `#1947` (`VGN 周听 Pro Max`, `372E:10BB`, `Jieli Technology`)**:
  - Live `#1947` descriptor reveals a Jieli 32-byte revision (`000C:0001 len=[32,32,16]`, `i:FD=32, o:FD=32, o:FF=16, f:ED=16`) with no 64-byte Report `0x55` channel. `vgn_zhou.py` rejecting `0x55` on this revision is intentional fail-closed behavior; requires a Jieli-revision capture/driver study.

## 2026-12-06 Wave 8 Late-Evening New Issues (#2105–#2112)

- **ATK 烈空 魂 Ghost (`#2112`, `373B:11D9`, `engine/providers/pulsar.py`)**:
  - Live `#2112` diagnostic confirms `pulsar` already reads `95%` on `373B:11D9 "Wireless mouse 8k dongle-L"` (`MI_01 col05 FF02:0002 i:08=17 o:08=17`). Enrolled `0x11D9: "ATK 烈空 魂 Ghost"` in `PIDS[0x373B]` so the card displays the proper model name instead of the generic dongle string.
- **XIBERIA K03 超竞版 / K03S (`#2106`, `36F9:F016`, `engine/families/builtin/xiberia.json`, Grade C)**:
  - Live `#2106` failed `xiberia: reads exhausted` because `xiberia.json` only tried `55 65 00 00` and `55 10 01` without the `55 65 01` (`55 65 <pct> <02|03|00|04|1A>`) Actions/C-Media variant used by K03S / K03 超竞版. Added `battery_55_65_01` read fallback to `xiberia.json`.
- **Royal Kludge MG6 Pro (`2E3C:00A5/00A6/00E5/00E6`, `engine/families/builtin/royal_kludge_mg6.json`, Grade C)**:
  - Clean-Room declarative family restated from `ferloom/Wireless-Device-Battery-Monitor@c9173980` (`src/drivers/royal_kludge.rs`, GPL-3.0).
- **Honest status records on remaining `#2105`–`#2111` issues**:
  - `#2105` (`20BC:5174` Betop KP70C): user on `1.4.2`; already fixed in `v1.4.3-beta.3`.
  - `#2107` (`362D:D028` SKN 青龙 4.0 Ultra): Keychron stock 2.4G keyboard firmware does not report battery through the dongle (`ferloom/keychron.rs`; user also confirmed official software cannot read battery).
  - `#2109` (`1A2C:7FFF` AULA GK65), `#2110` (`258A:0143` RK BY Tech keyboard), `#2111` (`3837:3033` MCHOSE K87S non-GLW `MI_03 FF70:0071` protocol): no public open-source battery protocol exists yet (`ferloom/mchose_glw.rs` explicitly notes K87S speaks a separate protocol); tracked for future vendor driver/capture analysis.

## 2026-12-07 Wave 1 Morning Triage (#2116–#2152 & v1.4.3-beta.4 Live Feedback)

- **Inphic KP 8K `ver=0116` Unnumbered Passive Model & State Fix (`#2086`/`#2146`, `1D57:FA65`, `engine/providers/fa6x_passive.py`, Grade C)**:
  - Live `v1.4.3-beta.4` diagnostics (`#2086` supplement & `#2146`) showed `fa6x_passive` opened `1D57:FA65` `000A:0000` (`in:00/5`) cleanly but emitted `no valid battery notification`.
  - Static inspection of the cached official INPHIC web bundle (`.ai/evidence/inphic/web/js/page-fdff76e9871af3c5.js`) confirmed six 8K SKUs (`0x71`, `0x76`, `0x77`, `0x78`, `0x79`, `0x90`) all share `productName: "Inphic KP 8K"` on `1D57:FA65`, and normal discharging telemetry uses state `0x00` or `0x01` (only `0x02`/`0x03` are synthetic full/charging animations). Relaxed `kp_8k_unnumbered` runtime parsing to accept the full INPHIC 8K model set (`0x71/0x73/0x74/0x76/0x77/0x78/0x79/0x90/0x93/0x95`) and `state in (0x00, 0x01)` while keeping `0x02`/`0x03` rejected and zero writes intact.
- **XIBERIA K03S Actions `10D6:4801` Cold-Start Prelude & `t10_status` (`#2144`, `engine/families/builtin/xiberia_actions_4801.json`, Grade C)**:
  - Live `v1.4.3-beta.4` `#2144` reported `xiberia_actions_4801: reads exhausted` on `10D6:4801 "XIBERIA K03S"` (`FF90:0001 0x55/64B`). Completed `battery_556501` charging variants (`03`/`00`) and added the `t10_status` (`55 10 01` + `55 AA 55 AA 55` cold-start prelude, `preludeDelayMs=2500`) verified on the same Actions platform in `PR #2122` / `ferloom/xiberia.rs`.
- **AULA SC580 (`#2152`, `248D:5B5F`, `engine/providers/aula_sc580se.py`, Grade C)**:
  - Live `v1.4.3-beta.4` `#2152` reported `248D:5B5F "Wireless-Receiver" (XC TECH, ver=0212, FF00:0001 f:0C=33/33)` unavailable for non-SE AULA SC580 because `aula_sc580se.py` hard-coded `buf[8:12] == b"M057"`. Generalized the model tag check to valid 4-byte ASCII XC TECH `'M' + 3 alnum` tags (`M057` -> `"AULA SC580SE"`, `M137` -> `"AULA SC580"`, other `Mxxx` -> `"AULA SC580"`) while keeping all Feature `0x0C/33B` frame and online/range guards strict.
- **Valkyrie VK 75 Wireless Receiver (`#2136`, `05AC:024F`, `engine/providers/aula_keyboard.py`, Grade C)**:
  - Live `v1.4.3-beta.4` `#2136` descriptor (`05AC:024F "VK 75 Wireless Receiver"`, `MI_03 FF60:0061 len=[33,33,0]`, `MI_04 FF60:0061 len=[65,65,0]`) matches `VK99Pro Wireless Receiver` / `LT95PRO-2.4G` / `GANSS` Sonix layout verbatim. Added `VK 75 Wireless Receiver` (`瓦尔基里 VK75`) to `F108_PRODUCTS` and `SONIX_AA1018_FALLBACK_PRODUCTS`.
- **ZAP68 (`#2127`, `3151:502F`, `engine/families/builtin/rongyuan_checksum.json`, Grade C)**:
  - Live `#2127` descriptor (`3151:502F "ZAP68"`, `MI_02 FFFF:0002 f:00=65`, `MI_01 Col05 FFFF:0001 i:05=32`) matches the Rongyuan checksum keyboard family (`3151:502B` / `3151:5055`). Added `3151:502F` to `rongyuan_checksum.json`.
- **RK T98 2.4G (`#2137`, `19F5:8F0B`, `engine/providers/nuphy_io.py` + `topology.py`, Grade C)**:
  - Live `#2137` reports `19F5:8F0B "RK T98 2.4G"` exposing `0001:0000` (alongside `FF31:0074`) matching `19F5:8F01` (NuPhy WH80). Enrolled `0x8F0B` in `nuphy_io.py` and `topology.py` under the existing strict `0001:0000` unnumbered 65B + `AA 05` checksum gate.
- **Ninjutso Sora V2 8K (`#2143`, `1915:AE8A` / `1915:AE8C` & wired `1915:AE11..AE16`, `engine/providers/ninjutso_legacy.py` + `topology.py`, Grade C)**:
  - Clean-room protocol expansion from `OpenMouse-Project/mouse-protocol` (`src/ninjutso/index.ts` & `src/drivers/ninjutso/hid.ts` L631–656): `"Ninjutso Sora V2 8K"` (`1915:AE8A`/`AE8C`) uses the 74-byte compact Feature Report 4 (`sum[:71] == u16le[72:74]`) paired with 32-byte Feature Report 5 profile query, while `1915:AE1C` / wired `AE11..AE16` (`"Ninjutso Sora V2"`) use the 704-byte Report 4 format. Each variant remains strictly bound to its exact PID, product string, and per-ID descriptor sizes.
- **Dareu EM901 (`#1955`/`#2132`/`#2134`, `260D:1016` wired & `260D:1026` 2.4G, `engine/providers/dareu.py` + `topology.py`, Grade C)**:
  - User `#2132` hardware test verified official `DAREU EM901 Setup v3.0` (`OemDrv.exe`, `Cfg.ini`: `VID=0x260D`, `PID=0x1016`, `PID2=0x1026`) reads 80% over wired `260D:1016` with identical topology to `EM901X` (`1090`/`1074`). Enrolled `0x1016` and `0x1026` in `dareu.py` and `topology.py` CompX Feature `08/17B` -> Input `09/17B` path.
- **Xiaomi Gaming Mouse 2 (`2717:5111` 2.4G & `2717:5110` USB, `engine/families/builtin/xiaomi_gaming2.json`, Grade C)**:
  - Clean-room declarative family restated from `ferloom/Wireless-Device-Battery-Monitor` (`src/drivers/xiaomi_mouse.rs`, GPL-3.0, hardware-verified upstream in ferloom `#1080`): Feature Report `0x05` 64B `05 01 16` on `FFEF`, reply `05 01 16 03 CH LL`. Zero overlap with `xiaomi_mouse.py` (`2717:50FC`).
- **Honest status records on remaining `#2116`–`#2152` issues**:
  - `#2148` (`2D99:E032` HECATE G4 S PRO `FF07:0212`/`FF0B:0104`), `#2140`/`#2138`/`#2142` (`0E6A:0110` iKF-V11 Pro 7.1 `000C:0001` `0xBC/0xFD`), `#2139` (`32C2:0027` Inphic YUN `HS6219` `FF0F:0001`), `#2144` second device (`2022:2865` ThundeRobot ML903 4K DOCK `FFFF:0000 f:00=65`): no public open-source battery protocol or static vendor evidence yet; tracked for future capture/driver disassembly.
  - `#2135` (`291D:385D` MCHOSE S9 PRO): confirmed hardware/official driver limitation (BLK P1 does not report battery).
  - `#2124` (`3A95:3EE3` Misiom-Scorpio Base): distinct chipset from XMOS `3206:7015`; user also confirmed official software does not report battery.
  - `#2131` (`2717:503A` Xiaomi Wireless Mouse Lite 2 / 3): exposes only standard mouse/consumer HID collections with no vendor or HID Battery Service interface.
  - `#2150` (`3554:FA09` KZZI K75): user confirmed official software cannot read battery; `#2145` (`249A:5C2F` VK-M3 lite) and `#2133` (`3837:6011` V9 Pro 2) were filed from `1.4.2` prior to `v1.4.3-beta.4` fixes.

## 2026-12-07 Wave 2 Evening Triage (PR #2200 & #2153–#2220)

- **Community PR `#2200` Absorbed & Hardened (`@lanksdh`, `eweadn_x98_8k.py` + `hid_guard.py`, `372E:106C`, Grade C)**:
  - Real-hardware capture on `372E:106C` (`IPI 极光65 Pro` via `qbz.ipigame.cn`, Windows 11, 81% vs 82%) proved the Wireless8K request body is 64 bytes prefixed with Report ID `0x09` (`09 87 00 00 01 ... crc`, split 14+14+14+14+8) and frame ACKs clear the length bits while keeping only sync bit7 (`header4[3] & 0x80`).
  - Absorbed framing, `hid_guard` allowlist, and `PIDS[0x106C]` display name (`"EWEADN X98 Pro / IPI 极光65 Pro"`) with `Co-Authored-By: lanksdh`, hardened `parse_body` length check to `len(body) in (63, 64)`, and kept `verification_level="C"` per project policy (user hardware verification recorded as `用户实机验证，PR #2200`).
- **LEOBOG GM3 / AULA SC380 Pro Short Feature Reply Fix (`#2167`, `258A:0138`, `leobog_gm3.py`, Grade C)**:
  - User hardware log showed Windows `hidapi` `get_feature_report(0x09, 520)` returning actual payload length (14B for identity `05 01`, 9B for link `07 00` and battery `09 01`). Relaxed `parse_reply_payload` to accept `HEADER_LEN + length <= len(raw) <= REPORT_LEN` while retaining every header/command/length check.
- **AJAZZ AJ200 Input `0x0A` Descriptor Proof Fix (`#2204`, `363C:ED05`, `engine/families/__init__.py`, Grade C)**:
  - Live `#2204` descriptor (`363C:ED05 "AJAZZ 2.4G"` `FFA0:0002`) exposes `i:0A=64` paired with `o:0B=64`, whereas `ajazz_aj200.json` declared `input: 0B/64` (even though `reply.match` already accepted `0A/0B` via `mask: FE`). Added `_ajazz_aj200_input_0a_proven()` scoped strictly to `ajazz_aj200` `FFA0:0002` with Output `0x0B=64B` + Input `0x0A=64B`.
- **MCHOSE G87 V2 (`#2168`, `3837:201B`, `mchose_by_keyboard.py` + `topology.py` + `server.py`, Grade C)**:
  - Live `#2168` descriptor (`3837:201B "MCHOSE 2.4G Wireless"`, `MI_01 Col01 FF02:0002 i:13=20 o:13=20` + `Col06/07 FF00:0001`) matches `41E4:2004` (`_pick_ua_2004`) verbatim, and `G87_V2` (`0a0000000034`) was already in `MODEL_CODES`. Enrolled `(0x3837, 0x201B)`.
- **LEOBOG GM5 SE Passive Listen (`#2163`, `248A:5B4A`, `engine/families/builtin/leobog_gm5_se.json`, Grade C)**:
  - Clean-Room zero-write declarative family restated from `ferloom/Wireless-Device-Battery-Monitor` (`leobog_gm5_se.rs`, GPL-3.0, upstream capture `#1042` 89%->97%) and `#2163` live descriptor (`MI_02 FF05:0001 i:09=9`).
- **Razer Kraken V3 Pro USB CDC COM Reader (`#2165`/`#2166`, `1532:052C`, `engine/providers/razer_kraken_v3pro.py`, Grade C)**:
  - Clean-Room SetupAPI COM serial reader restated from `ferloom/Wireless-Device-Battery-Monitor` (`kraken_v3pro.rs`, GPL-3.0) / `immortalbob/razer-peripherals-protocol` / `OmaKraken` (MIT): strictly matches `USB\VID_1532&PID_052C` at 9600 8N1, stands aside when Razer Synapse runs, sends read-only 28B `01 F3 FF 18 02 20 24 ...`, parses 31B reply (`V0 & 0x04` charging, `V3` 1..100%).
- **VGN F1 Split CompX Reader (`#2203`, `25A7:FA7C`, `engine/providers/vgn_f1_compx.py` + `hid_guard.py` + `topology.py`, Grade C)**:
  - Clean-Room guarded split Feature `08=17B` (`FF02:0002`) -> Input `09=17B` (`FF01:0000`) reader restated from `ferloom/dareu_em901x.rs` and `#2203` descriptor; strictly gated on `manufacturer_string == "Compx"` and `product_string == "VGN F1"` to isolate shared `25A7:FA7C` mice.
- **Sonix / EVISION / CompX / Actions Enrollment Expansions (All Grade C)**:
  - `#2162` (`0C45:FEFC "MINI60HE MAX Dongle"`) & `#2171` (`0C45:FEFC "AULA NOVA98 Dongle"`): enrolled in `aula_f87v2c.py` Mode C (`MI_03 FF80:0001 33B`) + `topology.py`.
  - `#2156` (`05AC:024F "LT75PRO-2.4G"`) & `#2199` (`05AC:024F "PD100M 2.4G"`): enrolled in `aula_keyboard.py` (`F108_PRODUCTS` + `SONIX_AA1018_FALLBACK_PRODUCTS`) + `topology.py` (also added Wave 1 `"VK 75 Wireless Receiver"` to `topology.py` L1438).
  - `#2191` (`0C45:FEF9 "T87UItra-2.4G"` / `"T87Ultra-2.4G"`): enrolled in `weikav_nut75.py` + `topology.py`.
  - `#2180` (`260D:1257 "DAREU Receiver"`, Compx `MI_01 FF02:0002 i:08=17 o:08=17`): enrolled in `dareu_jm_24g.json` + `_RECEIVER_PARENTS` + `topology.py`.
  - `#2194` (`046A:01CF` CHERRY MX 3.0S Pokemon) + `046A:01C3` (MX 8.2 Xaga) + `046A:01DA/01DB` (MX 8.3): enrolled in `cherry_mx3s_ff1c.json` (`ferloom/cherry.rs`).
  - `#2174` (`320F:2260 "DELUX 4K Receive"` `FF1C:0092 i:04=64 o:04=64`): enrolled in `akko_ff1c.json`.
  - `#2179` (`10D6:4801 "XIBERIA WG500S"` `FF90:0001 i:55=64`): enrolled in `xiberia_actions_4801.json`.
- **Honest status records on remaining `#2153`–`#2220` issues**:
  - `#2209`/`#2196`/`#2183` (`260D:1026` Dareu EM901) and `#2208` (`05AC:024F` VK 75 Wireless Receiver): already merged in Wave 1 (`PR #2155`), awaiting `v1.4.3-beta.5` release.
  - `#2219`/`#2160`/`#2158`/`#2186`: submitted on older builds (`1.4.2` / `1.4.2-beta.7`) before `v1.4.3-beta.3`/`beta.4` support landed.
  - `#2197`/`#2178` (`291D:385D` MCHOSE V9 PRO fw < 0008) & `#2220` (`4C4A:4155` AULA-G7Pro): confirmed official/hardware unsupported.
  - `#2217` (`054C:0E4C` Sony INZONE H9/H7 HID-only variant, distinct from `054C:0E53` COM serial), `#2170` (`362D:D101`), `#2173` (`3837:200E` MCHOSE K87S), `#2211` (`0E6A:0110` THS326), `#2215` (`2717:50D2` Xiaomi Combo 3), `#2192` (`342D:E51A` NUT65), `#2185` (`2023:F024` MCHOSE AX5), `#2207` (`20BC:501B` legacy 2019 Betop Sparta 2), `#2177` (`37D7:1002` Flydigi Apex 5), `#2172` (`373B:1278` ATK A9 mini+/Air+ shared native PID), `#2153` (`046D:C086` Logitech G903 HID++ 0x1001 voltage curve): tracked pending hardware captures or upstream protocol disclosures.
  - `#2195` (remaining-time estimate UI) and `#2206` (tray icon visibility): UI/host scope (`[myfinder:ui]`).

## 2026-12-07 Wave 3 Evening Deep Triage (PR #1881 & #2221–#2230)

- **Community PR `#1881` Absorbed & Hardened (`@xiaoshuxiaofu`, `atk_axe_gamepad.py`, `413D:2131` & `373B:10FC`, Grade C)**:
  - Author removed all closed-source DLL dependencies and rewrote ATK 战斧 / AXE gamepad battery decoding in pure Python (64B `FF10:0001` Output `0x80` / Input `0x81`, verified against USBPcap `hub2_battery.pcap` packet 16590 = 67% matching ATK HUB 3.2.34).
  - Absorbed with `Co-Authored-By: xiaoshuxiaofu`, tightened `hid_guard._atk_axe_gamepad_write_validator` to whitelist ONLY the two exact 11-byte read-only queries (`66be40709c3598732ed859` & `643af2b7a0986b63bd97fa`), added `atk_axe_gamepad` to `CANDIDATE_GATED_PROVIDERS`, and included `suppress_dedicated_gamepad_xinput()` to fold duplicate generic XInput cards.
- **Logitech HERO 2 / GPW4 Onboard-Mode DPI Stage Switch (`#2228`, `046D:C54D` PRO X SUPERLIGHT 2c, `engine/providers/logitech.py`)**:
  - Live `v1.4.3-beta.4` `#2228` reported hover-card DPI buttons displayed properly on `PRO X SUPERLIGHT 2c` (`046D:C54D`) via `0x2202`, but clicking a DPI preset showed `"dpi请求切换中 -> 原dpi -> dpi待确认或只读状态"`.
  - Root cause confirmed against Solaar (`settings_templates.py` `DpiExtended`) and OpenMouse (`hidpp.ts` `ensureHostControl`): Logitech firmware rejects volatile `0x2202 fn 6` writes when `0x8100` (`ONBOARD_PROFILES`) is in `PROFILE_MODE_ONBOARD (1)`. Added read-only active-profile inspection + volatile RAM `0x8100 fn 12 (0xC0)` (`setCurrentDPIIndex`, per `libratbag/src/hidpp20.c`) fallback when the requested DPI matches one of the active onboard profile's 5 slots — zero flash writes, zero mode changes, with mandatory strict `_dpi_current` + `_fresh_unit` readback confirmation.
- **ATK `373B:11D9` Shared Model Naming (`#2228`, `engine/providers/pulsar.py`)**:
  - User `#2228` confirmed `ATK 烈空 F1 V2` shares `373B:11D9` with `ATK 烈空 魂 Ghost` (battery & DPI both work). Updated display name to `"ATK 烈空 F1 V2 / 魂 Ghost"`.
- **GameSir Nova 2 Lite / Nova Vision (`#2214`, `3537:10BD`) & Cyclone 2 Offline `0%` Fix (`#2210`, `engine/providers/gamesir.py` + `topology.py`)**:
  - `ferloom/Wireless-Device-Battery-Monitor` (`src/drivers/gamesir.rs`) confirms the `3537:2106` idle dongle switches to **`3537:10BD`** (`FF7A:0001`, 65B unnumbered) once linked (same `00 01 01` status protocol as `3537:1098`). Enrolled `0x10BD` in `gamesir.py` and `topology.py`.
  - Fixed `#2210` false `0%` on sleeping/disconnected `GameSir Cyclone 2` (`0x12` report): reject `buf[36] == 0` when not charging (`not (buf[35] & 1)`).
- **XIBERIA S21GS (`#2230`, `10D6:4801 "S21GS"`, `engine/families/builtin/xiberia_actions_4801.json`, Grade C)**:
  - Live `#2230` exposes identical `10D6:4801 FF90:0001` Actions headset layout; enrolled `"S21GS"` -> `"XIBERIA S21GS"`.
- **Flydigi Direwolf 4 (`37D7:2414` / `37D7:2601`, `engine/providers/flydigi.py` + `topology.py`, Grade C)**:
  - Enrolled unnumbered `FFA0:0001` Direwolf 4 PIDs from `ferloom/flydigi.rs` / `SDL` / `Octans`.
- **Honest status records on remaining `#2181`–`#2230` issues & PR `#2222`**:
  - **PR `#2222`** (`feat/ui-inline-app-volume`, `@xiaoshuxiaofu`) & **`#2229`** (charging lightning icon suggestion): pure UI/host scope (`[myfinder:ui]`).
  - **`#2221`** (`320F:2260` DELUX 4K Receive): already enrolled in Wave 2 (`PR #2226` `akko_ff1c.json`); **`#2230`** second device (`2717:5111` Mi Gaming Mouse 2): already enrolled in Wave 1 (`PR #2155` `xiaomi_gaming2.json`).
  - **`#2218`** (`1532:0555` BlackShark V2 Pro 2023 already supported; `1532:02B4` BWV4 PRO 75% not yet in OpenRazer/ferloom), **`#2216`** (`0B05:1C7D` ROG Falchion Ace 75 HE, `33E4:3854` G-Wolves Receiver RS already in `gwolves.py`), **`#2227`** (`391D:200F` VGN Neon75 Air wired / VGN 周听 on `1.4.2`), **`#2225`** (`291D:385D` MCHOSE G9 Pro — user confirmed official software cannot read battery), **`#2223`/`#2205`/`#2181`** (Hexgears X5 `062A:38CF` / X4 `276D:1101` — official software cannot read battery), **`#2213`** (`2F24:0135`), **`#2212`** (`373B:11CB` ATK N9 PRO dongle on `1.4.2`), **`#2202`** (`3151:5007` AM Infinity 8K on `1.4.2`), **`#2190`** (`1A2C:7FFF` AULA S99 — official software cannot read battery), **`#2188`** (`05AC:024F` `"2.4G"` EWEADN V102 on `1.4.1`, no descriptor attached), **`#2184`** (`09DA:0025` A4tech FB45CS Air 2), **`#2182`** (`A8A5:2255 "USB Receiver"` SMAILWOLF M3 `FF03:0000` `i/o:0A=33`, distinct from `FF01:0010` EWEADN freq-c): tracked pending captures or upstream protocol proof.




## 2026-12-08 Morning Triage Wave 1 (#2241–#2269, `v1.4.3-beta.6` target)

- **P0 Hardware Side-Effect Fix — AULA G9 Wireless Headset (`#2257` / `#2258`, `38A6:0021` / `38A6:0030`, `engine/families/builtin/aula_g9.json`)**:
  - Two independent `v1.4.3-beta.5` users reported that every battery refresh toggled off spatial audio ("关闭全境模式") and falsely showed charging on the swappable-battery AULA G9.
  - Static re-disassembly of official `AULA_Driver_v0.9.45.exe` (`0x1400b1079` + UTF-8 log `0x140574430` `'G9 音效命令已写入: AB 47 4D 06 01 %1'`, `0x140567b40` `'等待 0x86 周期状态校正'`, `0x1405741f0` `'G9 电量推送超过 12 秒未刷新，判定耳机已离线'`, and `0x1400a7694..0x1400a7733` + `0x140574148` `'G9 音效状态值无效: effect=0x%1 spatial=0x%2'`; never executed) proved two root causes:
    1. `AB 47 4D 06 01 <val>` is the **sound-effect / spatial-audio write command** (`00` = turn off spatial audio), NOT a battery query. The receiver periodically pushes `AB 47 4D 86` unsolicited.
    2. In `len=04` (`AB 47 4D 86 04 <connected> <pct> <effect> <spatial>`), bytes 7 and 8 are audio `effect`/`spatial` states (`1|2`), NOT charging flags.
  - Switched `aula_g9.json` to **zero-write passive `"transport": "listen"`** (`aula-g9-battery-listen`, `timeoutMs: 3000`, `reports.input` only — `output` report removed) and removed `chargingAlways: true` from the `len=04` variant.
- **Gamepad XInput Deduplication & Wired/Wireless Twin Folding (`#2248`, `#2250`, `engine/server.py`)**:
  - User `#2248` confirmed `gamesir` reads accurate `100%` matching GameSir Connect on both `3537:10B9` (2.4G) and `3537:10B7` (wired).
  - Expanded `DEDICATED_GAMEPAD_PROVIDERS` to include `"gamesir"`, `"flydigi"`, `"bigbigwon"`, and `"betop"` alongside `"atk_axe_gamepad"` so unknown-battery `Xbox 手柄` XInput cards are cleanly suppressed whenever a dedicated gamepad reader reports a live percentage.
  - Added wired/wireless twin pairs `(0x3537, 0x10B7): (0x3537, 0x10B9)` (GameSir G7 Pro), `(0x3537, 0x10C5): (0x3537, 0x10C6)` (GameSir G7 Pro 8K), and name-guarded `(0x3837, 0x402A): (0x3837, 0x1016)` (MCHOSE V7 `#2250`) to `CHARGING_TWINS`.
- **AUSDOM G04 Pro 8K Dongle `256B` Output Proof (`#2257`, `363C:FF9B`, `engine/families/__init__.py` + `runner.py` + `providers/families.py`)**:
  - Live `#2257` descriptor shows `363C:FF9B` `MI_01 col05 FFA0:0002` with `len=[64, 256, 0]` (`i:0A`, `o:0B`, plus sibling 256B OTA `o:A2`). Extended `_ajazz_aj200_input_0a_proven` to accept proven `output_report_sizes["11"] == 64` when collection `output_report_length` is `128`/`256`, and padded `ajazz_aj200` Output writes to the collection's proven `output_report_length` so Windows `hidapi` `WriteFile` receives exact report-length buffers.
- **LANGTU T88 (`#2269`, `05AC:024F "T88-2.4G"`) & `LT75PRO-2.4G`/`PD100M 2.4G` Gate Fix (`#2156`/`#2199`, `engine/providers/aula_keyboard.py` + `topology.py`, Grade C)**:
  - Live `#2269` descriptor matches the exact `MI_03 FF60:0061 len=[33,33,0] + MI_04 FF60:0061 len=[65,65,0]` Sonix/HFD layout. Enrolled `T88-2.4G` (`"狼途 T88"`) and fixed `aula_keyboard.py` line 193 to check `product in allowed_mi3` so `LT75PRO-2.4G`, `PD100M 2.4G`, and `T88-2.4G` all pass the final interface gate cleanly.
- **SteelSeries Sensei Pro / Rival Pro (`#2264`, `1038:1880`, `engine/providers/steelseries.py`, Grade C)**:
  - Restated cleanly from `ferloom/Wireless-Device-Battery-Monitor` (`src/drivers/steelseries.rs` `rival_pro`, GPL-3.0; no code copied) corroborated by `#2264` live descriptor (`1038:1880 "Sensei Pro"`, `MI_02 FFC0:0001 len=[65,65,513]`). Sends 65-byte unnumbered `00 92`, accepts `92 00 <pct 1..100>` (`0` treated as asleep/off), and skips non-battery `0x92` frames.
- **Honest Triage Records on Remaining `#2241`–`#2269` Issues**:
  - **`#2254`** (`1D57:FA65` `"2.4G 8K HS Receiver"` AULA SC680 8K `ver=0016` on `v1.4.3-beta.4`): already fixed in `v1.4.3-beta.5` (`sc680_8k_unnumbered` in `fa6x_passive.py` + `topology.py`).
  - **`#2259`** (`36F9:F008` XIBERIA T7 always showing `100%`, user notes official software cannot read): firmware responds `55 65 00 64` (100); no alternate upstream query exists (`BrimDeck`/`ferloom` both use `55 65 00`). Retained existing T7 reader pending USB capture.
  - **`#2268`** (`10D6:B011` `"S9 Gaming Headset"`, Actions reference VID:PID shared with Valkyrie VK S1): `mchose_headset` `55 65 01` returned `unavailable`; tracked pending capture / official driver analysis.
  - **`#2260`** (`04F3:026F` MCHOSE AX5 4K on `1.4.2`), **`#2253`** (`35BB:A009` HECATE G2 Wireless 7.1 Jieli `i/o:02=64` distinct from `0xD0` G5 Max), **`#2252`** (`320F:2284` L8 Max `FF1C:0092` & `258A:02D7` LB Hi87 Pro), **`#2249`** (`0C45:80BB` wired X87 V2), **`#2247`** (`1D57:FA65` Inphic IN10 raw firmware voltage-sag bounce 88%–83%), **`#2265`** (`291D:385D` MCHOSE V9 PRO fw < 0008 official unsupported), **`#2267`** (`1EA7:0066` Lenovo CM10 official unsupported / `25A7:FA70` Redragon TL84), **`#2261`/`#2262`** (`054C:0E53` Sony INZONE Bluetooth mode official unsupported; 2.4G COM already supported), **`#2255`/`#2241`/`#2242`/`#2243`/`#2251`/`#2263`**: tracked honestly as unsupported or awaiting captures/upstream proof.
  - **`#2266`** (`python.exe` launch failure / AV block) and **`#2256`** (taskbar auto-hide): UI/host scope (`[myfinder:ui]`).

## 2026-12-08 Evening Triage Wave 2 (#2271–#2317, `v1.4.3-beta.6` target)

- **HyperX Cloud Flight 2 Wireless Background Drain Thread (`#2316` / `#2286`, `03F0:0AC1`, `engine/providers/hyperx_flight2.py`)**:
  - Live `v1.4.3-beta.5` `#2316` reported the headset stayed stuck on "已关机" after auto-off + power-on even when clicking Refresh (`#2286` stayed unavailable).
  - Root cause confirmed against `ferloom/Wireless-Device-Battery-Monitor` (`src/drivers/hyperx_flight2.rs`): the dongle pushes `45 02 ..` heartbeats at ~70 Hz, overflowing the Windows HID input ring buffer between 60-second polls and dropping `FB 0A 01` (power-on) and `51 02 <LL>` (reconnect battery) frames.
  - Added a lightweight read-only daemon background listener thread (`_ListenerSlot`, strictly `hid_guard.open_device`-guarded, zero writes, `threading.Lock`-synchronized state, auto-stopping on removal / 120s idle / 10 consecutive fast-fail reads) to continuously discard `0x45` heartbeats and capture every state transition.
- **Corsair HS80 Max Wireless `MI_04` Collection & Bare 64B Report `0x02` Fallback (`#2315`, `1B1C:0A97`, `engine/providers/corsair.py`)**:
  - Live `v1.4.3-beta.5` `#2315` descriptor shows `1B1C:0A97` `MI_04` exposes two collections (`col01 FF42:0001 i:01=64 o:02=64` and input-only `col02 FF42:0002 i:03=64`) and requires 64B bare Report ID `0x02` when Windows rejects 65B Report ID `0x00` writes.
  - Updated `_pick()` to prefer `FF42:0001` (and non-zero output length) on `CONTROL_INTERFACE`, and updated `_write()` in `_query()` to fall back cleanly from 65B `[0x00, 0x02, ...]` to 64B `[0x02, ...]` (caching the working framing per query).
- **MCHOSE V3 False Charging Fix (`#2307`, `3837:1016` MCHOSE V7, `engine/providers/mchose.py`)**:
  - Live `v1.4.3-beta.5` `#2307` reported MCHOSE V7 showed charging while unplugged at 100%. Changed `parse_v3()` from `bool(data[11])` to `data[11] == 1` (matching `ferloom/mchose_modern.rs` `r[DATA + 11] == 1`; non-1 values such as `2` full/idle no longer trigger false charging).
- **EWEADN S9 (`089D:062F`, `#2304`, `engine/topology.py`)**:
  - Live `v1.4.3-beta.5` `#2304` descriptor shows `089D:062F MI_02 FF01:0010` exposes `i:00=33/2(single_id_caps_maximum)` and `o:00=33/2(single_id_caps_maximum)` (user confirmed live `M156` replies with `byte[13]` battery). Added `(0x089D, 0x062F)` to the `_descriptor_fallback` allow-list in `topology.py` L925 so raw USB Report Descriptor proves `{"0": 33}` while keeping `FF01:0010` strictly isolated from `089D:062F FF02:0000` (`#2275` AULA SC580 Pro).
- **VK M5 Kind Fix (`#2281`, `374A:A322`, `engine/families/builtin/rongyuan.json`) & EWEADN GS01 (`#2280`, `3151:5031`, `engine/families/builtin/rongyuan_mouse.json`)**:
  - Added `"kind": "mouse"` to `374A:A322` in `rongyuan.json` (`#2281` confirmed 100% accurate battery, only misclassified as keyboard).
  - Added `"waitMs": 20` (matching `ferloom/rongyuan.rs` `sleep_ms(20)` + retry on echo) and a single-slot mouse fallback variant (`byte[7] == 00` and `byte[2] == 00` -> `at:3`, preserving rejection of `byte[7] == 01` keyboard-only combo replies) to `rongyuan_mouse.json` (`#2280` live `rongyuan_mouse: reads exhausted`).
- **AULA NOVA98 Wired (`#2279`, `38A6:273B`, `engine/providers/aula_f87v2c.py` + `topology.py`, Grade C)**:
  - Live `#2279` confirmed 2.4G (`0C45:FEFC` `"AULA NOVA98 Dongle"`) reads accurately; wired `38A6:273B "AULA NOVA98"` exposes identical `MI_02 FF68:0061` 65/65B layout to `38A6:2712`. Enrolled `0x273B` with exact LE `38A6:273B` reply-ID verification.
- **WEIKAV NUT87 (`#2288`, `0C45:FEF9 "NUT87 2.4G"`, `engine/providers/weikav_nut75.py` + `topology.py`, Grade C)**:
  - Live `#2288` descriptor proves `0C45:FEF9 "NUT87 2.4G"` `MI_03 FF60:0061 len=[65,65,0]`, matching `"NUT75 2.4G"` / `"JZ990 Pro"`. Enrolled in `weikav_nut75.PRODUCTS` and `topology.py`.
- **XIBERIA S21 (`#2284`/`#2285`, `36F9:C001 "XIBERIA S21 Wireless 7.1"`) & XIBERIA S21GS (`#2282`, `36F9:F039 "S21GS"`, Grade C)**:
  - Enrolled `36F9:C001 "XIBERIA S21 Wireless 7.1"` in `xiberia_k03s_c001.json` and `36F9:F039 "S21GS"` in `xiberia_actions_4801.json` + `_RECEIVER_PARENTS` (identical `FF90:0001 i:55=64/64` constant-only output layout).
- **Honest Triage Records on Remaining `#2271`–`#2317` Issues**:
  - **`#2290`** (`05AC:024F "PD100M 2.4G"` on `beta.5`): already fixed in Wave 1 (`PR #2272`, `aula_keyboard.py` L193).
  - **`#2306`** (`36F9:F001` XIBERIA T10 on `beta.4`, `xiberia: vendor app running`): intentional stand-aside while XIBERIA HUB is running (`beta.5` also includes T10 prelude).
  - **`#2300`** (`089D:062F` AULA SC580 on `1.4.2`) & **`#2275`** (`089D:062F` AULA SC580 Pro `FF02:0000` on `beta.5`, Bluetooth works): distinct `FF02:0000` 2.4G collection from EWEADN S9 `FF01:0010`; pending capture.
  - **`#2312`** (`260D:1026` Dareu EM901 showing 10% vs full, official cannot read): `#2132` verified 0..100% scale on `EM901 Setup v3.0`; tracked pending capture.
  - **`#2317`** (`4C4A:9002` AULA F3687), **`#2314`** (`1D57:FA60` AULA SC680), **`#2313`** (`5566:000A` KOOMZE H81 / iKF V11 Pro on `1.4.2`), **`#2311`** (`248A:5B2F` Inphic IN9 `FFEF:0000`), **`#2310`** (`373B:107C` ATK Mercury / Flydigi Direwolf 2), **`#2309`** (`3654:4255` DaiLingG4 Jieli), **`#2308`/`#2293`** (`258A:0150` LEOBOG K98 Pro), **`#2305`** (`10D6:4801 K02BS` silent / Dareu AE6v2), **`#2303`** (`1956:3031`), **`#2302`** (`3554:F54F` ML6PRO 6% delta on `beta.3`), **`#2301`** (`39A5:3D21` Misiom-Aries Pro Actions), **`#2299`** (`1A2C:7FFF` AULA F3387, official cannot read), **`#2298`** (`062A:4106` Sanwa / `2B89:0043`), **`#2297`** (`41E4:2004` MCHOSE G98 V2), **`#2296`** (`0C45:FEFE "2.4G Wireless Receiver"` JIZE ZE980 on `1.4.2`), **`#2295`** (`35BB:A009` HECATE G2 Jieli), **`#2294`** (`372E:10F9` WU-mouse), **`#2292`** (`1235:AA22` SR10 BT), **`#2291`** (G-Wolves HTS Plus Pro), **`#2289`** (`372E:10BB` VGN ZHOU Jieli revision without Report 0x55), **`#2287`** (`38A6:2915/2F1A` AULA Kunlun L5/X5), **`#2283`** (`1915:AE1C` Sora V2 on `1.4.2-beta.9`), **`#2278`** (`3554:FA09`), **`#2277`** (`3044:520C` MIIIW MECH-KBPro), **`#2276`** (`1915:232A` RAWM SA-MH01 on `1.4.1`, official cannot read), **`#2274`** (`32C2:0027` Inphic F9 / `1EA7:0066`), **`#2273`** (`2717:5055` Xiaomi Combo 2, no vendor HID), **`#2271`** (`0461:4EC0` Alienware AW610M): tracked honestly pending hardware captures or upstream protocol disclosures.

## 2026-12-08 Evening Triage Wave 3 (#2318-#2342)

- **Ninjutso Sora V2 / Sora V2 8K (`#2319`, `1915:AE1C` `ver=0200`, `engine/topology.py`)**:
  - Live `v1.4.3-beta.5` `#2319` descriptor shows `1915:AE1C "Ninjutso Sora V2"` `MI_01 Col04 FFA0:0001` exposes `len=[0,0,704]` with `f:04=-/3(data_bits_only)` and `f:05=-/3(data_bits_only)`. `topology.py` L1206 previously ran `_descriptor_fallback(info, caps, ("feature",))` only for `0x372E` and omitted `0x1915`, leaving `feature_report_sizes=None`. Enabled `_descriptor_fallback` strictly for the already-scoped 9 Sora V2 PIDs on `FFA0:0001` (preserving isolation of non-`FFA0:0001` usages in `tests/test_proof_fallback_2.py`).
- **EWEADN S7Max & Beiyin Siblings (`#2328`, `372E:106E`, `engine/families/builtin/eweadn_beiyin.json`)**:
  - Live `#2328` reported `eweadn_beiyin: rejected` on `372E:106E "EWEADN S7Max"` (`MI_02 Col01 FF00:0001 f:03=64/64`). Cross-checking pinned upstream `BrimDeck` (`Eweadn.cs`) confirmed two omissions in `eweadn_beiyin.json`: (1) missing `waitMs: 100` (`BeiyinGapMs = 100`, matching `eweadn_s9pro.py`'s `0.100s` receive delay, without which `get_feature_report` reads back the echoed request); (2) `reply[4]` matched only `0x02` instead of `0x00` or `0x02` (`mask: "FD", eq: "00"`).
- **Corsair K65 PLUS Wireless (`#2332`, `1B1C:2B07`, `engine/providers/corsair.py`, Grade C)**:
  - Verified against `jurkovic-nikola/OpenLinkHub` (`src/devices/k65plusWdongle/k65plusWdongle.go`, GPL-3.0, protocol facts only) and live `#2332` descriptor (`MI_01 FF42:0001 i:00=65/65 o:00=65/65`, `MI_02 FF42:0002 i:00=65/65`). Uses standard framed 65-byte Bragi `00 09 02 0F` battery query and `01 02 00 <u16le>` (`val // 10`) reply, identical to `1B1C:1B7F` (`Dark Core RGB Pro SE`), with `kind="keyboard"`.
- **AULA F-NB98 (`#2322`, `05AC:024F` `"KB98 Dongle"`, `engine/providers/aula_keyboard.py` + `topology.py`, Grade C)**:
  - Live `#2322` descriptor exposes identical Sonix/HFD dual-interface layout (`MI_03 FF60:0061` 33/33B + `MI_04 FF60:0061` 65/65B) to `PD100M 2.4G` / `T88-2.4G` / `LT95PRO-2.4G`. Enrolled `"KB98 Dongle"` strictly on `MI_03` with `20 01` + `AA 10 18 00` read-only fallback.
- **Triaged Without Blind Writes (`#2318`–`#2342`)**:
  - `#2342`: `MCHOSE K87S 2.4G` (`3837:3033`) uses a separate non-GLW `MI_03 FF70:0071` protocol (already excluded from GLW); `MCHOSE G9 Pro` (`291D:385D`) is on receiver `ver=0005` (below M HUB minimum `0006`) and M HUB was running (`stepping aside`).
  - `#2324`: `BEITONG T9` (`20BC:5073`, Zeus 2 Elite) exposes `FF00:0003` Report ID `0x05` (not `betop.py` Report `0x02` cmd `0x15`); tracked pending driver/capture analysis.
  - `#2334`: `Delux M900 Pro` (`1D57:FA65 "2.4G 8K HS Receiver"`, `ver=0016`) truncated `declared=out:none,in:00/5,...`; tracked pending full descriptor capture.
  - `#2337`: user confirmed fixed in `1.4.3-beta.5` (`MCHOSE G87 V2`); `#2338`: `xiberia: vendor app running`; `#2341` / `#2325`: UI/autostart scope.

## 2026-12-09 Morning Triage Wave 1 (#2346-#2378)

- **User Hardware Verifications (`v1.4.3-beta.6`, stay Grade C)**:
  - **AULA G9 (`38A6:0030`, `#2368`)**: User hardware verification confirmed `80%` matches official driver with zero-write passive `aula_g9.json`.
  - **AUSDOM G04 Pro (`363C:FF9B`, `#2367`)**: User hardware verification confirmed `92%` matches official driver.
- **AJAZZ AJ159 NearLink (`#2365`, `7768:6426` `"AJAZZ NearLink"`, `engine/providers/inphic.py` + `topology.py`, Grade C)**:
  - Contributor hardware capture on `7768:6426 MI_01 Col02 FFB2:0001` (zero writes, 12s passive read) received 64-byte `06 FA 03 00 00 03 3C 00 ...` (`60%`, cable flag `0`), byte-for-byte identical to Inphic IN9 SLE (`7768:642C`/`6D2C`). Enrolled `0x6426: "AJAZZ AJ159 NearLink"` in `inphic.py` with exact `product_string == "AJAZZ NearLink"`, `MI_01 FFB2:0001` (any `ColNN`), and `Input 0x06 == 64B` descriptor proof; `charging_known = False`.
- **SteelSeries Arctis Nova 7 WoW Edition (`#2374`, `1038:22AB`) & Rival 650 Wireless (`#2355`, `1038:1726`/`172B`, `engine/providers/steelseries.py`, Grade C)**:
  - Cross-checked against `ferloom/Wireless-Device-Battery-Monitor` (`src/drivers/steelseries.rs`, GPL-3.0, protocol facts only) and live `#2374` (`1038:22AB MI_03 FFC0:0001` 65/65B) / `#2355` (`1038:1726 MI_00 FFC0:0001` 65/65B) descriptors. Added `0x22AB` (`parse_nova7`) to `MODELS` and `0x1726`/`0x172B` (`parse_rival3`, `00 AA 01`) to `MOUSE_MODELS`.
- **XIBERIA K03S (`#2363`, `36F9:C009` `"XIBERIA K03S"`, `engine/families/builtin/xiberia_actions_4801.json` + `engine/families/__init__.py`, Grade C)**:
  - Live `#2363` descriptor (`mfr="Actions"`, `FF90:0001 i:55=64/64`, companion `FF82:0001 i:41/o:41=64/64`) matches `xiberia_actions_4801.json` (`10D6:4801` / `36F9:F039`). Added device and `_RECEIVER_PARENTS` entry.
- **Triaged Without Blind Writes (`#2346`–`#2378`)**:
  - `#2358`/`#2359` (`089D:062F` llTECH `MI_02 FF02:0000` passive `D1 <00|01> 5D ...` without `CBMouse.exe` reference %; `30 02` echo matches asleep reply on `FF02:0000`): tracked pending reference % comparison against `CBMouse.exe` and awake-mouse test.
  - `#2357` (`054C:0E53` Sony INZONE H9/H7 `COM7` `ERROR_SEM_TIMEOUT(121)` across all baudrates): tracked pending INZONE Hub USBPcap capture (device also exposes `MI_03` HID `FF00/FF01/FF03`).
  - `#2376` (`372E:10F9` `"WU-mouse"` `eweadn_s9pro` unavailable on `beta.6`), `#2378` (`291D:385D MCHOSE S9 PRO` BLK P1 officially unsupported), `#2370` (Kaspersky AV false positive / DPI — UI/packaging scope), `#2348`/`#2349`/`#2360`/`#2375` (users on `1.4.2`, already covered in `1.4.3-beta.x`).

## 2026-12-10 Triage Updates (#2478)

- **AULA F87 Pro V2 C Dongle rev 0113 (`#2478`, `0C45:FEFC` -> identity `38A6:2738`, `engine/providers/aula_f87v2c.py`, Grade C — 用户实机验证，#2478)**:
  - Live hardware capture on `0C45:FEFC` (`AULA F87ProV2C Dongle`, HFD rev `0113`, `MI_02 FF80:0001`, 33/33B unnumbered) returned 5/5 stable replies to read-only `00 AA 10 18 00 ...`: `55 10 18 00 00 00 00 00 00 00 00 12 A6 38 38 27 67 01 00 00 66 01 00 00 02 4D 00 00 00 00 00 00` (`reply[12:16]` = `38A6:2738`, `reply[25]` = `0x4D` = `77%`, verified locally on hardware). Added `[0xA6, 0x38, 0x38, 0x27]` to `DONGLE_AULA_IDENTITIES` alongside `[0xA6, 0x38, 0x12, 0x27]` and surfaced non-private `"unexpected device identity XXXX:YYYY"` diagnostics when valid-shape replies carry an unlisted VID:PID.

## 2026-12-10 Triage Updates (#2475)

- **MCHOSE A5 V3 Ultra+(3955) (`#2475`, `3837:1018`, `engine/providers/mchose.py`, Grade C)**:
  - Live `v1.4.3-beta.7` `#2475` diagnostic shows `3837:1018` (`MCHOSE A5 V3 Ultra+(3955)`, `MI_02 Col02 FF01:0001`, `len=[64,64,64]`, `declared=out:13/41,in:11/41,...`), matching the exact `newMouse3955` / V3 8K receiver reconstructed-127B `4D` Windows descriptor pattern documented for `A7 V3 Ultra+` / `K7 V2 Ultra+` (`#1320`). Added exact `"MCHOSE A5 V3 Ultra+(3955)"` to `V3_WINDOWS_REPORT_PRODUCTS`, preserving the runtime `HidP_InitializeReportForID` bidirectional `4D/64` confirmation gate. Pending real-hardware verification.

### HECATE G2 Wireless (`35BB:A209`, Grade D `observedUnsupported`)

- Two independent real-hardware investigations on `#1648` (2026-12-03 reporter & 2026-12-09 `@wa2loveqm-dotcom` on Windows 10 22H2 x64 with bundled Python 3.14 + hidapi 0.15.0) plus `#857` Bluetooth check confirm that `35BB:A209` (`"HECATE G2无线版"`) exposes no readable PC battery channel:
  - `MI_03` exposes only `000C:0001` (In=3 media keys), `FF02:0002` (In=64 / Out=64, accepting only Report ID `0x02` — `hecate_g5max`'s `0xD0`/`0xE0` are rejected by HID with `ERROR_INVALID_PARAMETER`), and `000C:0001` (In=2 / Out=2 / Feature=16, Report ID `0xED`).
  - Passive listening on `FF02:0002` (8–10 s) yields 0 frames; read-only probes framed with Report ID `0x02` (`35 BB 01 00`, `02 04`, `AA 10 18`) succeed on write with 0 replies and `HidD_GetInputReport` fails on IDs `0x00..0x02`.
  - Read-only `Feature 0xED` returns a static non-battery frame (`ED 07 00 05 00 01 02 0A 0D 00...`); `ED 01` LED wake is strictly avoided to prevent audio pop.
  - Official software reports no battery and Windows Bluetooth exposes no Battery property. Recorded in `engine/compatibility.json` `observedUnsupported` (Grade D, zero writes) to avoid duplicate effort unless a new official PC protocol or capture emerges. [Issue #1648](https://github.com/wushuai0802/myfinder-device-battery/issues/1648)

## triage-20261210-wave1

- **Razer DeathAdder V4 Pro Carbon (`1532:00F0`, `#2565`, `engine/providers/razer_profiles.py`, Grade C)**:
  - Live `#2565` descriptor confirms `MI_03 000C:0001 f:00=91/91(caps_maximum)` matching Razer's 90B Feature battery protocol (`0x07:0x80`, transaction `0x1F`) alongside sibling PIDs `0x00BE/0x00BF`. Added `0x00F0: ("Razer DeathAdder V4 Pro", 0x1F)` to `KNOWN` and updated builtin registry assertions (`85` / `86`).
- **Edifier Halo Space (`2D99:E048`, `#2565`, `engine/providers/edifier_audio.py` & `engine/topology.py`, Grade C)**:
  - Corroborated verbatim by `s0ng1v/Octans` (`prototable.h` `VAR_INDEP_EDIFIER_EC` `2D99:E048 FF14:0001` `0x2E`/`0x2F`) and live `#2565` descriptor (`MI_04 Col02 FF14:0001 i:2F=64/64 o:2E=64/64`). Added `(0x2D99, 0xE048): "花再 Halo Space"` with PID-parameterized `_poll_ec` and `topology.py` allowance.
- **VEGA108 2.4G (`0C45:FEF9`, `#2561`, `engine/providers/weikav_nut75.py` & `engine/topology.py`, Grade C)**:
  - Live `#2561` descriptor exposes `MI_03 FF60:0061 len=[65,65,0] i:00=65/2 o:00=65/2` identical to `WEIKAV NUT75/NUT87` and `JZ990 Pro`. Added exact `"VEGA108 2.4G"` to `PRODUCTS` and `topology.py`.
- **XIBERIA K01S (`10D6:4801`, `#2557`, `engine/families/builtin/xiberia_actions_4801.json`, Grade C)**:
  - Live `#2557` descriptor (`FF90:0001 i:55=64/64`, companion `FF82:0001`) matches the Actions 2.4G layout in `xiberia_actions_4801.json`; enrolled with strict `productString == "K01S"`.
- **Valkyrie VK 87 Max V2 (`374A:A272`, `#2554`, `engine/families/builtin/rongyuan.json`, Grade C)**:
  - Live `#2554` descriptor (`MI_02 FFFF:0002 f:00=65/65`) matches the Rongyuan F7 family; added `374A:A272` (`preferProductName: true`).
- **ASUS ROG Keris II Ace wired (`0B05:1B16`, `#2487`, `engine/providers/asus.py`, Grade C)**:
  - Confirmed in `seerge/g-helper` (`KerisIIAce.cs`, `MI_00`, report ID `0x00`, `0x12 0x07` 65B) and live `#2487` descriptor (`MI_00 FF01:0001 i:00=65/65 o:00=65/65`). Enrolled `0x1B16` in `KNOWN` while keeping OMNI (`0B05:1ACE`) separate.
- **ATK AXE Gamepad (`413D:2131`) clone noise mitigation (`#2462`, `engine/providers/atk_axe_gamepad.py`)**:
  - Issue `#2462` showed a clone 413D:2131 controller echoing random `byte[8]` noise across identical queries. Hardened `_read_level()` to fail closed immediately on any `invalid_payload` matching our active sequence, and require `CONFIRM_READS = 3` identical consecutive readings on the open handle.
- **Honest deferred triage notes (no speculative writes added)**:
  - `#2547` / `#2466` (VGN ZHOU `372E:10BB` Jieli `MI_03 000C:0001 0xFD/32B`): does not declare `0x55/64`, `vgn_zhou` safely refuses; pending official driver capture.
  - `#2542` (VGN Dragonfly F1 V2 SE+ `391D:1A2E`, `FF60:0061 0x09/64B` & `FF04:0001 0x08/21B`): distinct from `vgn_kc2`/`vgn_ldms_64`; pending V Hub USBPcap capture.
  - `#2564` (HyperX Cloud III S `03F0:06BE`): already enrolled in `hyperx_cloud3s.py`; known dongle post-unplug silence (`HyperHeadset #36`) documented without speculative changes.

## triage-20261210-wave2

- **MCHOSE AX5 2.4G (`2023:F024`, `#2576`, `engine/providers/mchose.py`, Grade C, battery-only)**:
  - Live `#2576` diagnostic (`v1.4.3-beta.7`) shows `2023:F024` (`"MCHOSE AX5 2.4G"`, `mfr="MCHOSE"`) exposing `MI_01 Col04 FFA0:0001`, `MI_01 Col05 FFFF:0001`, and `MI_02 FFFF:0000 f:00=65/65(caps_maximum)` — matching the first-generation `0x2023` A5 2.4G receiver (`2023:F013`, `#149`) feature-report 0x83 layout.
  - Enrolled `0xF024: "MCHOSE AX5 (2.4G receiver)"` in `A5_PIDS`, added `(A5_VID, 0xF024)` to `device_key()` so it keeps its isolated `"mchose:2023:f024"` card key, and explicitly excluded `0xF024` from `_a5_dpi_eligible()` so it stays strictly battery-only pending real-hardware verification.
- **Honest deferred / closed-by-evidence triage records (no speculative writes added)**:
  - `#2578` (AKG N9 Hybrid `0ECB:20D9`): the reporter uses the mobile app. The earlier PC assessment is superseded by the [2026-12-14 N9 USB receiver evidence](#2026-12-14-issue-follow-up).
  - `#2544` (AULA F87ProV2D Dongle `0C45:FEFE`): diagnostic already shows live `AULA F87ProV2 | aula_keyboard | 94%` card on `1.4.3-beta.7` (also listed in unattributed device summary section due to unrelated collections).
  - `#2594` (PMO WAVE75 `36B0:3002`): diagnostic reports `pmo_keyboard | timeout` with no HID descriptor summary captured (keyboard likely asleep/disconnected); no protocol change warranted.
  - `#2568` / `#2546` (竹林鸟朱雀 ZG3 `3537:2106`), `#2575` (`25A7:FA70`), `#2577` (`THS326 0E6A:0110`): no public OSS protocol found; tracked pending official software/capture.

## triage-20261211-wave1

- **ROG Pelta USB-C wired (`0B05:1B82`, `#2619`, `engine/providers/asus_headset.py` + `topology.py` + `server.py`, Grade C)**:
  - Corroborated across `OthrineTM/pelta-control` (`pelta/device.py` `PRODUCT_IDS = {0x1B84: "2.4 GHz dongle", 0x1B82: "USB-C cable"}`) and live `#2619` diagnostic showing `0B05:1B82` exposing `MI_03 Col02 FF00:0001` `i/o:CC=64/64` alongside `2.4G` `0B05:1B84`.
  - Enrolled `0x1B82: "ROG Pelta"` in `PIDS` and `topology.py` (`0xFF00:0x0001` CC proof), added `CHARGING_TWINS` pair `(0x0B05, 0x1B82) -> (0x0B05, 0x1B84)` in `server.py`, added pre-write nonblocking `_drain()` guard, and mirrored `seerge/g-helper` `AsusHeadset.cs` `reply[5:7] == (0xFF, 0xAA)` device-error rejection in `_read()`.
- **VALKYRIE VK-87 / VK-87 Loki (`05AC:024F` `"VK-87 Wireless Receiver"`, `#2717`, `engine/providers/aula_keyboard.py` + `topology.py`, Grade C)**:
  - Live `#2717` (`v1.4.3-beta.8`) descriptor shows `05AC:024F "VK-87 Wireless Receiver"` with `MI_03 FF60:0061 len=[33,33,0]` and `MI_04 FF60:0061 len=[65,65,0]` — identical Sonix/HFD layout to verified `VK99Pro Wireless Receiver` and `VK 75 Wireless Receiver`.
  - Enrolled `VK87_PRODUCT = "VK-87 Wireless Receiver"` (`瓦尔基里 VK-87`) strictly on `MI_03` with `20 01` + `AA 10 18 00` read-only fallback (`SONIX_AA1018_FALLBACK_PRODUCTS`, excluding `MI_04` 65B).
- **Jingzao JZ M5 (`362D:D107` `"Wireless Link-KM"`, `#2695`, `engine/families/builtin/skn_ultralink_8k.json`, Grade C)**:
  - Live `#2695` (`v1.4.3-beta.8`) descriptor exposes `MI_01 Col02 FFC1:0001` (`i:B4=64/64`, `i:B6=-/21`, `o:B3=64/64`), matching `skn_ultralink_8k` (`362D:D028`) Keychron-platform `FFC1:0001` Output `B3 06` / Input `B4`/`B6` layout. Added exact `362D:D107` `"Wireless Link-KM"` (`京造 JZ M5`) entry to `skn_ultralink_8k.json`.
- **ATK RS8 Neo (`373B:1255`, `#2667` / `#2668`, `engine/providers/pulsar.py` + `engine/providers/vgn_v4_keyboard.py` + `topology.py` + `known_ids.py` + `server.py`, Grade C)**:
  - Excluded ATK BYKB keyboard PIDs (`0x124B, 0x1254, 0x1255`) from `pulsar.py` CompX broad matching via `ATK_DEDICATED_PIDS` so RS8 Neo no longer misreports as a `0%` mouse.
  - Static ATK HUB 3.2.34 evidence (`bykb-keyboard-controller` / `bykb-advanced-keys.util`, `productId 4693 = 0x1255`) + live `#2667`/`#2668` descriptors (`MI_02 Col01 FF60:0061 i/o:09=20/20`) prove ATK RS8 Neo uses the same `vendor-bytech` `cmd 0x87` + `0x66` Wireless8K framing wrapped in 20-byte HID reports (`reportId=0x09` + 19B body). Extended `vgn_v4_keyboard.py` to support exact 20B Wireless8K framing directly (skipping 64B direct probe) for `ATK_PIDS` `(0x373B, 0x1255)`.
- **HyperX Cloud III Wireless (`03F0:05B7`) transient polling miss debounce (`#2675`, `engine/providers/hyperx_cloud3.py`)**:
  - Raised `READ_ATTEMPTS` to `16`, added bounded nonblocking `_drain()` before writes to flush unsolicited queued HID frames, retried `CMD_BATTERY` once on `no_reply` (never retrying write errors or explicit `66 89 00 00` offline replies), and added a 1-poll `TRANSIENT_MISS_GRACE = 1` (`cached=True, online=True, connection_known=False`) while clearing state immediately on unplug, write/open failure, explicit offline `00 00`, or consecutive `no_reply`.
- **Confirmed / version-resolved / honest deferred triage records (zero speculative writes)**:
  - `#2622` / `#2676` / `#2677` (`XIBERIA K03S 36F9:F016`): reporter tested `55 65 00/01/02` and 20s passive listen with 0 replies; documented pending further capture without blind writes.
  - `#2647` (`1D57:FA65 ver=0016` Delux M900 Pro on `beta.6`): already addressed in `beta.7`/`beta.8` `sc680_8k_unnumbered`.
  - `#2674` (`0C45:FEFC` AULA F87ProV2C on `beta.7`): `beta.8` already added `38A6:2738` identity and identity-mismatch diagnostics.
  - `#2657` (`413D:2131` Chike Magician CG1 on `beta.7`): `flybing.cn` shows model `200E` fw `1.64` 100% vs MyFinder ~33%; `beta.8` already hardened `413D:2131` with consecutive identical confirm reads (`#2462`), pending `beta.8` retest.
  - `#2680` (`RK K99 2.4G 19F5:8F0B`): user confirmed accurate 2.4G reading on `v1.4.3-beta.8`.
  - `#2666` (`XIBERIA T7 36F9:F008` on `beta.3`): intentional `standAsideFor` conflict-avoidance when XIBERIA driver/EQ is running.
  - `#2697` (`Logitech G903` voltage table ~7% variance vs official curve): noted without altering calibrated table.
  - Pending upstream/capture (no public OSS protocol): `#2672` (`MCHOSE K87S 3837:3033` already confirmed separate non-GLW protocol in `#2342`), `#2708`/`#2616` (Ultra-Link 8K keyboards `362D:D028`/`3434:D028`), `#2718`/`#2679`/`#2664` (`1A2C:7FFF`), `#2645`/`#2646` (`369B:0043/0044`), `#2669` (`258A:019D`), `#2668` (`040B:F779`), `#2673` (`41E4:2132`), `#2635` (`2B89:0043`), `#2696` (`32C2:0018`), `#2698` (`062A:4180`), `#2634` (`2D99:E023` BT HFP mic vs BLE), `#2665` (`Dareu A980 Pro` wired USB), `#2671` (`Dareu Flex87`), `#2678` (`BEITONG BTP-21855X`), `#2663` (`GuliKit KingKong 2 Pro`), `#2644` (`VGN V98pro V2` charging false-positive), `#2707` (`EWEADN E7 A8A5:2255`), `#2676`/`#2677` (`MCHOSE A7 Pro 5253:1021` / `G87 V2 3837:201B`).

## triage-20261211-wave2

- **AULA L9 (`38A6:28FD` `"AULA Receiver"`, `#2719`, `engine/families/builtin/aula_x5.json`, Grade C, mouse)**:
  - Live `#2719` (`v1.4.3-beta.8`) diagnostic shows `38A6:28FD` (`"AULA Receiver"`, `mfr="INF"`) exposing `MI_02 Col03 FFA8:0002` `i:0A=64` / `o:0B=64` alongside `FF80:0001` (`i/o:13=64`) and `FF02:0001` (`i/o:14=64`), matching `ferloom/Wireless-Device-Battery-Monitor` `aula_x5.rs` (`38A6:28F9` AULA Kunlun X5 mouse, `0B D0` link gate + `0B 81` query).
  - Corrected `aula_x5.json` `"kind"` from `"headset"` to `"mouse"` (per `aula_x5.rs` `DeviceKind::Mouse`) and added `38A6:28FD` (`"狼蛛 L9"`, `productString: "AULA Receiver"`).
- **OnMicro `32C2:0066` 2.4G Wireless Mice (`"M2 MAX-2.4G"` `#2730` & `"2.4G Wireless"` `#2524`, `engine/families/builtin/raigor_1ea7.json`, Grade C)**:
  - Live `#2524` (`"2.4G Wireless"`, `ver=428A`) and `#2730` (`"M2 MAX-2.4G"`, `ver=428A`) diagnostics expose identical `MI_01 Col02 FFB5:0001` `i:B5=8/8` / `o:B5=8/8` endpoints matching `raigor_1ea7.json` (`1EA7:0066/0064`). Added `32C2:0066` (`"2.4G 无线鼠标（32C2）"`) to `raigor_1ea7.json` (`preferProductName: true`), keeping zero-write passive `B5 67` heartbeat first with read-only `B5 05` fallback.
- **WEIKAV NUT108 (`342D:E554` `"NUT108 2.4G WIRELESS"`, `#2728`, tracked unsupported on 2.4G)**:
  - Official `hangshengkeji/qmk_firmware` (`keyboards/leku/nut108/wls/wls.c`, `post_rules.mk`, `quantum/via.c`, `keyboards/linker/wireless/module.c`) exposes only sleep-timeout (`0x01`) and RGB record (`0x02..0x04`) over VIA Raw HID (`FF60:0061` `i/o:00=33/33`). Battery (`md_getp_bat()`) is polled internally via UART `0xA7/0x5C` for LED indicator / BT only, and no USB HID battery query command was found in the reviewed upstream firmware source; intentionally left unadapted (zero speculative writes).

## 2026-12-11 Post-beta.9 Work-Queue Device Fixes (#2743, #2748, #2736, #2738/#2763) & Unproven Leads (#2558)

- **玄派玄熊猫 Ultra 4K (`3554:F5AC`, `#2464` / `#2743`, `engine/providers/pulsar.py` + `engine/compatibility.json`, Grade C)**:
  - Live `#2743` hardware captures on `08 04`: discharging `08 04 00 00 00 02 46 00 0F 94 00 00 00 00 00 00 5E` (`70%`, `byte[7]=0x00`, `3988 mV`) and charging `08 04 00 00 00 02 46 01 0F 94 00 00 00 00 00 00 5D` (`70%`, `byte[7]=0x01`, `3988 mV`).
  - Enrolled `(0x3554, 0xF5AC)` / `"pulsar:3554f5ac:"` into `STRICT_CHARGING_PROVEN_IDS` and `STRICT_CHARGING_PROVEN_PREFIXES` (`parse_fb50_power`). Left raw firmware `byte[6]` percentage untouched (~5% delta / plug-in voltage jump reflects internal firmware voltage estimation).
- **HyperX Cloud III Wireless (`03F0:0FCC` / `03F0:05B7`, `#2748`, `engine/providers/hyperx_cloud3.py`)**:
  - When the dongle stays plugged in after headset power-off and replies `66 89 00 00 00 ...` (`explicit_offline`), emit an explicit disconnected `DeviceStatus` (`online=False, connection_known=True, charging_known=False`) so `server.normalise` sets `connectionState="disconnected"` instead of falling into `"unconfirmed"` `historical()` retention (`passiveWindowFresh`). Transient `no_reply` after grace and I/O errors continue returning `[]`.
- **Logitech PRO X SUPERLIGHT 2c / GPW4 (`046D:C54D`, `#2736`, `engine/providers/logitech.py` + `engine/server.py`)**:
  - On `0x2202` (`F_EXTENDED_DPI`) mice only (leaving `0x2201` completely untouched), read-only inspect `0x8100` (`_read_onboard_active_slots`): when `PROFILE_MODE_ONBOARD` decodes verified profile slots, expose `stages` with `stageSource="onboard"`, `canSet=True`, `canEditValue=False`, and route `mode="stage"` switches straight to volatile `0x8100 fn 12` (`setCurrentDPIIndex`) before `0x2202 fn 6`.
  - When `write_fn` (`0x2201 fn 3` / `0x2202 fn 6`) gets an explicit HID++ error reply (`channel.error=True`) and strict readback still matches `expected_dpi`, return `dpi_device_readonly` with `outcomeUnknown=False` and `confirmedDpi=expected_dpi`, and update `server.set_dpi` so `dpi_device_readonly` preserves stage usability only for `mode == "value"` while cleanly marking `canSet=False` for `mode == "stage"`.
- **AULA F87 Pro V2 C / NOVA98 wired (`38A6:2712` / `38A6:273B`, `#2738` / `#2763`, `engine/providers/aula_f87v2c.py` + `server.py` + `topology.py` + `known_ids.py`)**:
  - `#2738` showed wired `38A6:2712` reporting `16%` while 2.4G `0C45:FEFC` reported `80%` (actual `80%`): the wired `#1325` reply `55 10 38 00 ... 0C 11 0A 10` carries a static metadata byte `0x10 = 16` at index 25, and `#2763` `38A6:273B` NOVA98 wired rejected replies. Retired wired Mode A (`AA 10 38`) while keeping 2.4G `0C45:FEFC` Modes B & C intact.
- **Honestly deferred / unproven `[270]` leads (no speculative probing or guesses)**:
  - `#2558` 机械师 L8 Air 星闪版 (`369B:0054`, ITON Corp. BS25 `FFA0:0002` `i:A1=64, o:A0=64`): L8 Driver v2.0 `A0 50` -> `A1 50` replies vary at `XX` (`0x41/0x42/0x50/0x51`) and `YY` (`0x2b/0x37`), driver UI has no numeric readout and no public OSS protocol decoding exists yet; needs paired discharge/charging captures.
  - `#2752` (`0C45:FEFC` lacks charging bit; unplug relaxation `100% -> 82%`), `#2759` (`3554:F517` firmware 5% quantization), and capture-needed devices `#2766` (`20BC:511C`), `#2753` (`1D57:FA60` GM3323D), `#2764` (`25A7:2420` 御斧 Y98), `#2735` (`3837:3033` MCHOSE K87S), `#2737` (`0461:4EC0` Alienware 610M), `#2765` (`4131:830A` 天剑 Pro), `#2755` (`291D:385D` G9 Pro rev `<0006`).


## triage-20261212-wave1

- **Rapoo VT9 PRO (`24AE:1205` & `24AE:1211`, `#2809`, `engine/providers/rapoo_vt9.py` + `topology.py`, Grade C)**:
  - Live `#2809` hardware diagnostics show `24AE:1205` exposing `MI_01 Col05 FF00:0002` (`i:BB=7`) and `FF0B:0104` (`f:2A=61`), with no `0xBB` on `FF00:000E`. Querying `GET_FEATURE 0x2A` on `1205` overstated battery by +43% (`98%` vs official `55%`), whereas `ferloom/Wireless-Device-Battery-Monitor` (`src/drivers/rapoo.rs@66bdecaa`) routes both `24AE:1205` and `24AE:1211` strictly to passive `FF00:0002` 7-byte Input `0xBB` (`BB B0 .. LL`).
  - Enrolled `0x1205` and `0x1211` in `PASSIVE_ONLY_COLLECTIONS` (keeping zero writes, strict sibling proof, and never calling `get_feature_report(0x2A)`), added `0x1211: "Rapoo VT9 PRO"` to `PIDS`, and synced `topology.py` so `1205` uses passive `FF00:0002` `input_report_sizes` (while `1221` and `4405` keep their `FF0B:0104 Feature 0x2A` + `FF00:000E` route).
- **HyperX Cloud III Wireless (`03F0:05B7`, `#2675`, `engine/providers/hyperx_cloud3.py` + `server.py`)**:
  - Overnight `beta.9` stopwatch reports (`#2675`) showed the card recovering immediately when opening the popup and dropping offline ~2 minutes after closing it. `ferloom/src/drivers/hyperx_core.rs` confirms `66 89 00 00` is also the echoed request / not-ready frame on some dongles before RF telemetry arrives.
  - Stopped `_query_ex()` from returning prematurely on the first `66 89 00 00` frame: it now records `saw_explicit_offline` and finishes the bounded `READ_ATTEMPTS` / `MAX_EMPTY_READS` window to catch a real non-zero RF reply if one follows. Furthermore, when transitioning from an online reading in `self._last` to `explicit_offline`, `poll()` performs one bounded read-only confirmation query (`BATTERY_RETRY_ATTEMPTS = 2`) before committing `explicit_offline` (cold-start offline still returns immediately after 1 write). Also enrolled `"hyperx_cloud3"` in `server.READER_DIAGNOSTICS`.
- **HyperX Cloud Stinger Core Wireless DTS (`0951:170B`, `#2823`, `engine/providers/hyperx_stinger_core.py`, Grade C)**:
  - Raised `KINGSTON_MAX_READS` from `1` to `6` (bounded read-only `get_feature_report` retries up to 120 ms with zero extra writes) and unified connection-read filtering across Kingston/HP so echoed `CONNECTION_PREFIX` and stale `FF 01 00` frames are skipped instead of causing premature `rate-gated` cooldowns.
- **Razer Nari Essential (`1532:051E`, `#2767`, `engine/providers/blackshark2020.py` + `razer_profiles.py` + `razer.py` + `known_ids.py` + `topology.py`, Grade C)**:
  - Corroborated live `#2767` descriptor (`1532:051E`, `prod="Hid Interface"`, `MI_03 Col03 FF00:0001 f:FF=64/3`) with `ferloom/src/drivers/razer_nari.rs@ed0215ac`, `Modzeleczek/RazerNariBatteryLevel`, and `BrimDeck/RazerHeadsets.cs`: shares the identical 64-byte Feature `0xFF` exchange (`FF 0A 00 FD 04 12 F1 02 05` -> `FF 0F 05 FE 12 04 1F 08 05 ...`) with `1532:0528`.
  - Extended `blackshark2020` (`NARI_ESSENTIAL_PID = 0x051E`, `PIDS`, stricter optional `FF00:0001` 64B Feature `0xFF` checks), registered `NARI_ESSENTIAL_PID` in `razer_profiles.reserve_ids()` and `known_ids` (leaving `KNOWN` hash intact), routed `0x051E` to `_poll_2020` with canonical name `"Razer Nari Essential"` (`kind="headset"`, `verification_level="C"`), and added `0x051E`/`0x0528` `FF00:0001` `feature_report_sizes` parsing in `topology.py`.
- **ATK 1K 接收器 (`373B:101A`, `#2821`, `engine/providers/pulsar.py`, Grade C)**:
  - Live `#2821` user verification confirmed stable `100%` (`device_reply`) on `"ATK Mouse 1K Dongle"` (`373B:101A`, already enrolled in `DPI_MODELS` and `STRICT_CHARGING_PROVEN_IDS`). Added `0x101A: "ATK 1K 接收器"` to `pulsar.PIDS[0x373B]` so shared 1K receivers show a clear Chinese name while preserving custom alias editing.
- **User hardware verification records (Grade C retained)**:
  - `#912` VGN Falcon 3 Extreme (`391D:1A2A`): `@Steven-Liush` confirmed `v1.4.3-beta.9` (`vgn_ldms_64.json`) reads `100%` on Windows 11 with independent `A0 02 25 -> A1 02 25 64` `hidapi` verification; recorded in `vgn_ldms_64.json` and `compatibility.json` (kept Grade C).
  - `#2717` 瓦尔基里 VK-87 Loki (`05AC:024F` `"VK-87 Wireless Receiver"`): reporter confirmed `v1.4.3-beta.9` displays battery normally (`50%`); recorded in `compatibility.json` (kept Grade C).
- **Honestly documented `[272]`/`[273]` research leads (zero speculative writes or guesses)**:
  - `#2444` (VK 87 Max V2 `374A:A272`): `rongyuan.json` marks asleep strictly when `byte[4] == 0x01` (or `byte[5] == 0x01` on `at7=0x02`); frequent sleep flags during active typing require raw `0xF7` frame capture to distinguish firmware sleep cadence from field offset nuances.
  - `#2817` (XIBERIA T7 `36F9:F008` reporting fixed `100%`, +44% vs official): likely shares the `55 65 00 -> constant 0x64` quirk seen in `ferloom/src/drivers/xiberia.rs` (`55 10 09 01 LL` on K06S); awaiting user capture to verify whether T7 uses `55 10 09` or `55 10 01` before altering `xiberia.json`.
  - `#2813` (EWEADN X87 `0C45:FEFE ver=0136` cached `94%`, `eweadn_x87 unavailable`): `ver=0136` exposes both `MI_03 33B` and `MI_04 65B`; needs live wired/2.4G capture to check whether firmware uses Sonix `20 01`, Huafenda page, or `MI_04`.
  - `#2810` / `#2306` (`36F9:F001` T10): diagnostics show `xiberia: vendor app running` (intentional stand-aside while XIBERIA X HUB is open).
  - `#2824` (Razer mouse on `beta.7`): `razer_interfaces_cooling_down`, no `1532` HID descriptor present.
  - `#2802` / `#2795` / `#2793` / `#2811` (AULA S98 `1A2C:7FFF` `MI_02 FF01:0001 65B`): `#2802` proved Semico `00 AA 55 CC 33 0E` gets 0 replies across 11 reads, corroborating `ferloom` README (`1A2C:7FFF` != `AA 55 CC 33`); awaiting static analysis of official AULA S98 Beta 1.0.3.5 installer.
  - `#2820` / `#2818` / `#2812` (DaiLing G3/G4 `3654:4255`, Jieli `FF02:0002` `i/o:02=64B`): `#2820` confirmed passive listen 0 frames and `WriteFile` / `HidD_SetOutputReport` `err=87`; `ferloom` also tracks `3654:4255` as unsupported on 2.4G until capture/driver evidence exists.
  - `#2815` / `#2768` (`10D6:4801` K02BS), `#2819` (`36F9:C009` K03S), `#2794` (`36F9:C001` K02S PRO), `#2806` (`10D6:B011` VK S1): Actions chipsets (`10D6:4801` confirmed no public protocol in `ferloom` / `#1107`; `36F9:C001` already enrolled in `xiberia_k03s_c001.json` while official software lacks readout).
  - `#2647` (Delux M900 Pro `1D57:FA65 ver=0016` supplemented with `DELUX Gaming Driver 1.0.1.8`): tracked for static driver inspection; `#2825` (ROG Gladius IV Ace `0B05:1DBF`, not yet in `seerge/g-helper`), `#2814` (WLMOUSE `36A7:A888` `FF1C:0092`, distinct from legacy `FFFF:0000` `wlmouse.py`), `#2807` (`372E:103E` HERO 68 Air vs `372E:106C`), `#2805` (`38A6:2F1A` Kunlun L5), `#2798` (`342D:E494` iloubee B98), `#2792` (`258A:010C` K500E-B94), `#2791` / `#2772` (`05AC:024F` F98Pro V3 / PD75M), `#2822` / `#2771` / `#2801` (iKF-V11 Pro audio-only) await captures or static installer analysis.

## triage-20261212-wave2-sweep

- **WLmouse Gen.1 Beast X 4K wired (`36A7:A888`, `#2814`, `engine/providers/wlmouse.py` + `topology.py`, Grade C)**:
  - Live `#2814` descriptor (`36A7:A888`, `"USB  Gaming Mouse"`, `MI_01 Col04 FF1C:0092 i:04=64 o:04=64`) corroborated with `Leonade112/battery-hub` (`GPL-3.0`, `src/protocol/wlmouse.rs`), `djnawara/mouse-gauge` (`GPL-3.0`), `OpenMouse-Project/mouse-protocol` (`MIT`, `beast-x-4k.ts`), and MyFinder's proven `aula_mouse.py` `FF1C:0092` Report `04`: drains stale input and sends a single documented read-only Report `0x04` 64B `04 00 00 1A` query, requiring `len == 64`, `reply[0] == 0x04`, `reply[3] == 0x1A`, non-echo, and `1 <= reply[8] <= 100` (charging unknown).
  - Scoped strictly to `0xA888` with zero `0xFFFF` fallback (`0xA887` stays isolated on its existing path while both `0xA887`/`0xA888` remain excluded from CompX DPI page commands). Implemented bidirectional `04/64` proof check in `topology.py` and zero HID I/O fail-closed guards.
- **ROG Gladius IV Ace (`0B05:1DBF`, `#2825`, `engine/providers/asus_omni.py` + `topology.py`, Grade C)**:
  - Live `#2825` descriptor (`0B05:1DBF`, `"ROG GLADIUS IV ACE"`, `ver=0506`, `MI_03 Col03 FF01:0001 i:03=64 o:03=64`) shares OMNI's `03 12 07` Report `03` 64B battery protocol (`asus_omni.py`), relocated from `MI_02` to `MI_03`. Enforced strict per-PID interface binding (`0x1ACE/0x1AD0 -> MI_02`, `0x1DBF -> MI_03`) in both `topology.py` and `asus_omni.py`.
- **`05AC:024F` deferred siblings (`#2791` `"F98Pro V3 Dongle"`, `#2772` `"Armoury PD75M 2.4G"`)**:
  - Live reports came from `1.4.2` without compact HID report-size proofs or capture replies (`05AC:024F` spans distinct Sonix `20 01`, `AA 10 18`, and `F99 MAX` two-frame protocols); retained as deferred research leads pending `1.4.3+` descriptor JSON or USB capture.
- **Deep-sweep verification of deferred items (all evidence- or hardware-blocked; no speculative writes)**:
  - `#2647` (`1D57:FA65 ver=0016` Delux M900 Pro): local `DELUX.exe` v`1.0.1.8` static disassembly confirms receive-only `0x03` 5B frames on `000A:0000` (`beta.6` reporter saw `topology.py` `collection maximum mismatch` on `in:00/5`; `sc680_8k_unnumbered` + `ver=0016` handling already merged for `beta.7`/`beta.8` and awaits `beta.9`/`beta.10` diagnostics confirmation).
  - `#2444` (`374A:A272` VK 87 Max V2): local `valkyrie-114/web/js/index.8358f9f9.js` (`___dongleCheck24GStatusByF7`) confirms `rongyuan.json` offsets verbatim (`reply[4]==0x00` online / `0x01` asleep when `reply[7] in {1,3}`); raw `0xF7` frame capture still needed to inspect active-typing sleep transitions.
  - `#2802` (`1A2C:7FFF` AULA S98): `shengengfun/OpenALUA` (`MIT`) disassembly of `ShinetekTools.exe` confirms F3009 `1A2C:7FFF` (`MI_02 FF01:0001 65B`) has zero battery query over 2.4G (write-only RGB / BT-only battery); S98 `Beta 1.0.3.5` awaits uploaded installer for static check.
  - `#2820`/`#2818`/`#2812` (`3654:4255` DaiLing G3/G4): `dailing-g3-1124` installers use Inno `6.4.3` / unsupported loader; `zhuaudio_live_main.dart.js` targets only `3654:5055`. Note `#2818` shows G3 `MI_03 Col02` uses Report ID `0x02` (`64B`, explaining `err=87` on `0x00`-prefixed probes).
  - `#2817` (`36F9:F008` T7) & `#2813` (`0C45:FEFE ver=0136` X87) & `#2807`/`#2805`/`#2798`/`#2792`: no unblocked upstream battery frames (`X-Battery`/`ferloom` confirm `55 65 00 -> 64` quirk on `F008`; `eweadn_x87.py` intentionally guards shared `0C45:FEFE` echo collisions).

## triage-20261212-evening

- **Rapoo VT9 PRO Wired (`24AE:4405`, `#2853`, `engine/providers/rapoo_vt9.py` + `topology.py`, Grade C)**:
  - Live `v1.4.3` diagnostic `#2853` proved that when `24AE:4405` (wired cable) and `24AE:1205` (2.4G dongle, `43%`) coexist while charging, `24AE:4405` Feature `0x2A` returns inflated `98%` overriding the wireless reading while exposing the exact same `FF00:0002` Input `0xBB` (`7B`) passive collection. Moved `0x4405` out of Feature `0x2A` into `PASSIVE_ONLY_COLLECTIONS` alongside `0x1205`/`0x1211` (zero writes; never opens `0x2A`).
- **ATK Z87 Dual-Mode (`373B:1012` 2.4G & `373B:1013` Wired, `#2834`, `engine/families/builtin/atk_z87_ff1c.json`, Grade C)**:
  - Corroborated official `ATK HUB` (`demoMode.store` VID `14139` / `0x373B` PID `4114`/`4115` `FF1C:0092` Z87 Series) with live `#2834` `hidapi` capture (`04 00 00 1A 06` 64B query -> wired `373B:1013` `04 00 00 1A 06 00 00 00 64 02 ...` = `100%` charging; 2.4G `373B:1012` `... 5A 00 ...` = `90%` discharging). Added declarative builtin family `atk_z87_ff1c`.
- **ATK A87 Ultra (`373B:1242`) & BYKB 20B Siblings (`373B:1244`/`124B`, `#2837`, `engine/providers/pulsar.py` + `vgn_v4_keyboard.py`, Grade C)**:
  - Live `#2837` (`373B:1242` `mi=02 FF60:0061 len=[20, 20, 0]`) was misclaimed by `pulsar.py` as mouse `0%` (`ATK_DEDICATED_PIDS` missed `0x1241..0x1244/0x1247`), while `atkhub`'s `bykb-keyboard-controller` confirms `4674=0x1242` (`ATK A87 Ultra`), `4676=0x1244` (`ATK A98 Ultra`), and `4683=0x124B` (`ATK V75X Ultra`) share the exact `20B` Report `0x09` `0x66` `Wireless8K` `CMD 0x87` controller already running in `vgn_v4_keyboard.py` for `(0x373B, 0x1255)` (`ATK RS8 Neo`). Added `0x1241..0x1244, 0x1247` to `pulsar.ATK_DEDICATED_PIDS` and added `0x1242/0x1244/0x124B` to `vgn_v4_keyboard.ATK_PIDS` (`W8K_20B_DEVICES`, C-grade `charging_known=False`).
- **EWEADN X98 Pro Model Name Disambiguation (`372E:106C`, `#2838`, `engine/providers/eweadn_x98_8k.py`, Grade C)**:
  - Live `#2838` carries exact `product_string = "X98"` on `372E:106C`, distinguishing it from `"8K Wireless Receiver"` (shared with IPI Aurora 65 Pro). Added strict equality check for `product_string.strip().casefold() == "x98"` to display `"EWEADN X98 Pro"`.
- **ATK A87 PRO Sleep-While-Typing Mitigation (`373B:111F`, `#2846`, `engine/providers/atk_hfd_keyboard.py`, Grade C)**:
  - Added `TRANSIENT_MISS_GRACE = 2`, bumped `READ_TIMEOUT_MS = 1500` / `MAX_READS = 32`, and retained `self._last` with `wake_on_input=True` across up to 2 transient silent polls (clearing immediately on unplug) so busy 2.4G radio traffic does not flicker to sleeping.
- **HECATE G5 Max Fixed-Usage Caps & Diagnostic Projection (`35BB:A00B`/`A22D`, `#2850`/`#2829`, `engine/topology.py` + `hecate_g5max.py`, Grade C)**:
  - Enabled `allow_fixed_usage=True` on read-only `battery_caps` for `0x35BB FF02:0002` and shortened `hecate_g5max` diagnostics to `<= 48` chars so `reader_health_summary` projects exact causes rather than generic `"reader unavailable; details in engine JSON"`.
- **`1D57:FA65 ver=0016` `2.4G 8K HS Receiver` Descriptor Fallback (`#2830`/`#2647`, `engine/topology.py` + `fa6x_passive.py`, Grade C)**:
  - Both `#2830` (`beta.9`) and `#2647` (`beta.9`) failed `fa6x_passive` with `in:03 unproven;declared=out:none,in:00/5,...` because raw descriptor `collection["feature"]` conflicted with `caps.feature == 0` under `_descriptor_fallback(..., ("input",))`. Scoped `ignore_zero_caps_feature` strictly to `(0x1D57, 0xFA65, 0x000A, 0x0000)` `"2.4G 8K HS Receiver"` with `caps=[5, 0, 0]` (`directions=("input",)`), and accepted `"caps"` alongside `"descriptor"` proof for `sc680_8k_unnumbered`.
- **Evening Triage Deferred Leads (static analysis complete; awaiting user captures / official installers)**:
  - `#2848` (`3554:FA09 ver=3000` Mechanike KG98 misread as `MCHOSE G87` `03000000021c`): shared BY receiver protocol collision (M HUB & Mechanike share byte code `0x021C`; cannot split safely via HID without model/UI override or USB capture).
  - `#2858` (`3151:4017` AULA M75 `rongyuan: rejected`), `#2835` (`A8A5:2255` VIPERADE X12 `X12 2.4G` not in EWEADN freq-c allowlist), `#2856` (Betop Ashura 2 Pro NearLink `20BC:511C` `00FF:0003`), `#2461` (MoJhon `E2B7:122C`, `#2461` 19:33 comment contained no capture dump/url), `#2842` (`3206:9061` + `39A5:3D21`), `#2841` (`10D6:4801`), `#2851` (`36F9:AB18`/`F027`), `#2852` (`3151:3020`), `#2844` (`258A:02D7` / `36B0:3071`), `#2829` (`41E4:2132`), `#2839` (`38FF:0001`), `#2832` (`3654:4255`).

### 2026-12-13: BETOP Zeus 2 (BTP-T9) passive Report 0x04 (`20BC:5073 / 5075`, `#2882`)
- **BETOP Zeus 2 (`20BC:5073` active 2.4G receiver, `20BC:5075` wireless pair PID, `engine/providers/betop_t9.py`, Grade C)**:
  - Restated from BETOP Gaming Hall 1.5.0 bundled JS (`devid == 1 && rid == 0x04`, `extkeyevent_o` `batlevel: 3`) and verified `#2882` user captures (`20BC:5073` `FF00:0002` Input 24B / Output 16B / Feature 0B, where `SetOutputReport(02)` fails with `ERROR_INVALID_FUNCTION`):
  - Unsolicited Input Report `0x04` encodes a 5-step discrete level in `raw[1] & 0x07` (`[0, 50, 80, 100, 100]`, e.g. `04 02 80 80 80 80 00 00` = `80%`, `04 0c 80...` = `100%`). Registered in `PASSIVE_READ_ONLY_PROVIDERS` and `NO_CHARGING_EVIDENCE` (pure read-only listen, zero writes, `approximate=True`, `unconfirmed=True`).

### ZhuAudio ZG2 (4C4A:4155)

#2890 / #2891 的诊断中，产品串为 `ZhuAudio ZG2` 的接收器仅暴露 UAC 音频和 MI_03 媒体键（`000C:0001`，输入 `i:01=3B`）。未发现厂商 HID 集合或电量读数，登记为 D 级，零发送。共享 VID/PID 的其他产品（如 Legion）需独立判定。

### 2026-12-13 Wave 2 Open-Source Protocol Additions & Negative-Evidence Archives
- **BETOP Asura 2 Pro NearLink (`20BC:511C`, `#2856`/`#2766`, `engine/providers/betop.py`, Grade C)**:
  - Clean-Room protocol facts from `MoFeng2223/BrimDeck` (`src/BrimDeck.Core/Brands/Betop.cs`, `Apache-2.0`, `AsuraNs -> Plain -> Scrambled`): Report ID `0x02` on `(0x00FF/0xFF00, 0x0003)` sends `[0x02, 0x00, 0x00, 0x10]` + zero pad (`>=4B`), reading `len >= 9` reply starting `[0x02, 0x00, 0x00, 0x10]` with `reply[6]` (`1..100`) as percent (`charging_known=False`; falls back once to `plain` then `scrambled` where `charging_known=True`). Enforces `XINPUT_GATED_PIDS` read-only XInput ownership gating (`045E:028E` BEITONG child + active XInput slots strictly exceeding foreign XInput devices) so powered-off receivers receive zero HID writes even when another controller is connected.
- **GameSir Nova Vision Unlinked Dongle (`3537:2106`, `#2819`/`#2771`, `engine/providers/gamesir.py`, zero-write diagnostic)**:
  - Cross-checked with `ferloom/Wireless-Device-Battery-Monitor` (`src/drivers/gamesir.rs:25-28`): `3537:2106` is the Nova Vision 2.4G dongle idling unlinked while the gamepad is off/unpaired; once linked it re-enumerates to `3537:10BD` (already supported). Never opens or writes `0x2106`; emits a Chinese diagnostic hint when `0x2106` is seen without `0x10BD`.
- **Archived Unconfirmed / No-Public-2.4G-Battery Models (negative evidence; zero blind writes)**:
  - `1A2C:7FFF` (AULA S98/S99/GK65, `#2802` / `#956` / `#2299`): confirmed via `shengengfun/OpenALUA` (`ShinetekTools.exe` MIT disassembly) and `#2802` 11-read probe that Semico `00 AA 55 CC 33 0E` receives 0 replies and no public 2.4G HID battery command exists.
  - `258A:010C` (`#2792` K500E-B94, `FF00:0001` `06`) and `258A:0150` (`#2308`/`#2293` LEOBOG K98 Pro / KZZI `#2141`): wired/SINOWEALTH shared PIDs without public battery-query frame in `ferloom`, `BrimDeck`, or `OpenALUA`; retained in archive pending official driver/USB capture.

## triage-20261213-morning
- **Razer Reclusa Mini 65% HyperSpeed (`1532:02F5`, `#2876`, `engine/providers/razer_profiles.py`, Grade C)**:
  - Live `#2876` descriptor (`1532:02F5`, `MI_03 000C:0001 len=[0, 0, 91] f:00=91/91(caps_maximum)`) matches Razer's standard 90-byte Feature battery query (`0x07:0x80` / `0x07:0x84`) on `KEYBOARD_INTERFACE` 3 with transaction ID `0x9F`. Enrolled in `KNOWN` and `KEYBOARD_INTERFACE`.
- **IPI 雾 (`372E:10F9`, `#2862`, `engine/providers/eweadn_s9pro.py`, Grade C)**:
  - Cross-checked with `ferloom/Wireless-Device-Battery-Monitor` `src/drivers/piao.rs`: enabled `PIAO_PIDS` (`0x1014`, `0x10F9`) read-only `0x81/0x01` subcommand echo (`reply[6]`, `reply[3] > 0`) alongside `0x4F` (`reply[7]`), plus bounded read-only `get_feature_report` retries (`+3`, zero extra writes) on `seq=2` / `0x1014`.
- **EWEADN GS01 (`3151:5031`, `#2874`, `engine/families/builtin/rongyuan_mouse.json`, Grade C)**:
  - Cross-checked with `ferloom/src/drivers/rongyuan.rs` (`3151:5031` EWEADN GS01): removed the uncorroborated `byte[9] & 0x01 == 0` rejection from `rongyuan_mouse.json` while keeping keyboard-only `byte[7] == 0x01` rejection intact.
- **`darkrim_headset` & `eweadn_s9pro` Safe Diagnostic Projection (`#2878` / `#2862`, `engine/diagnostics_projection.py`)**:
  - Enrolled both in `PROJECTED_DIAGNOSTIC_PROVIDERS` (`eweadn_s9pro` in `FIXED_FIRST_DIAGNOSTIC_PROVIDERS`; `darkrim_headset` via bounded `_DARKRIM_RULES` <= 48 chars) so `unavailable` health lines expose exact causes without leaking paths.
- **Morning Queue Archived Pending Captures/Installers (zero blind writes)**:
  - `#2877` HECATE G5M Pro (`35BB:D3F8/D3F9` ITON BS25) & `G4 S PRO` (`2D99:E032`), `#2880` Misiom-Scorpio Base (`3A95:3EE3` Jieli), `#2888` BlackCanyon X3 (`062A:38CF` MosArt `FF41:FF41`), `#2861` SAVAGE SG5 PRO (`38C4:C795 ver=0013`), `#2863` EWEADN E9 (`A8A5:2255` static 100%) / X87 (`0C45:8006`), `#2885` DaiLing G4 (`3654:4255`), `#2879/#2868` iKF V11 Pro, `#2869/#2871` on beta.7 / S9 PRO DPI; `#2867` user confirmed working, `#2873` Grade D unsupported (`35BB:A209`), `#2875`/`#2881` old `1.4.2`, `#2866` (`24AE:4405`) fixed for next beta.

## triage-20261213-midday
- **LAMZU Aurora `0x37B0` Line & `0x373E` Additions (`#2898` `37B0:0015`, `engine/providers/lamzu.py`, Grade C)**:
  - Live `#2898` diagnostic (`37B0:0015 "LAMZU MAYA 8K Receiver"`, `MI_02 FF FF:0000 f:00=65/65`) corroborated against `OpenMouse-Project/mouse-protocol` (`src/lamzu/index.ts`, `docs/lamzu-inca-testing.md`, MIT, protocol facts & IDs restated cleanly). Extended `LamzuProvider` to poll both `0x373E` and `0x37B0` on `interface_number == 2`, `usage_page == 0xFFFF`, `feature_report_length in (None, 65)` with the read-only `0x83` 64B query, preferring wired PIDs per model group. DFU bootloaders (`0x37B0:0x0002`, `0x0004`, `0x0008`, `0x000A`) are excluded, and DPI write eligibility remains strictly scoped to `0x373E` (`PIDS`).
- **Rongyuan Receiver Expansion (`#2894` `3151:502D` & BrimDeck `Shared` Additions, `engine/families/builtin/rongyuan.json`, Grade C)**:
  - Enrolled live `#2894` (`3151:502D "MonsGeek Keyboard"`, `MI_02 FFFF:0002 f:00=65/65`) alongside 8 conflict-free PIDs from upstream `MoFeng2223/BrimDeck` (`src/BrimDeck.Core/Brands/RongyuanStatus.cs`, Apache-2.0): `3151:5072`, `374A:A355`, `374A:A364`, `38EE:0039`, `145F:03B5`, `145F:03B6`, `14A5:C045`, `046A:012F` (`preferProductName: true`).
- **INFI100 (`05AC:024F` `"2.4G Wireless Keyboard"`, `#2895`, `engine/providers/aula_keyboard.py` + `engine/topology.py`, Grade C)**:
  - Live `#2895` diagnostic (`05AC:024F "2.4G Wireless Keyboard"`, `MI_03 FF60:0061 33/33B` + sibling `MI_04 FF60:0061 65/65B`) matches the Sonix/HFD dual-collection layout. Enrolled `"2.4G Wireless Keyboard"` in `F108_PRODUCTS` / `SONIX_AA1018_FALLBACK_PRODUCTS` and `topology.py`, gated strictly on having a same-physical-parent `MI_04 FF60:0061` 65/65B sibling so single-interface QMK/VIA keyboards and Grade D `INFI75` (`FFB5:0001` 8B) are strictly excluded with zero HID opens/writes.
- **Deferred Without Blind Writes (honest negative / pending archive)**:
  - `#2894` sibling `36EB:1087` (`Akko S9 Ultra_Dongle` GTAI): no public 2.4G HID battery protocol (Bluetooth reports battery natively).
  - `#2880` (`3A95:3EE3` `Misiom-Scorpio Base`, Jieli `FF02`): distinct from XMOS `3206:7015`; pending user USBPcap capture or official driver lead.
  - `#2892/#2896` (`372E:1026` `EWEADN S9 PRO 8K`): charger jump reflects raw firmware ADC step reporting (`eweadn_s9pro` read-only `0x03/64`); DPI tuning on `FF06:0001` remains unadapted pending official EWEADN Hub capture.
  - `#2876` sibling `1532:058C` (`Razer Hammerhead V3`): no verified public 2.4G HID battery frame.

## triage-20261213-evening

- **Logitech HID++ `0x1004` `UNIFIED_BATTERY` Charging Complete / Fault Fix (`#2924` / `#2926`, `engine/providers/logitech.py`, Grade C)**:
  - Cross-checked Linux `drivers/hid/hid-logitech-hidpp.c` (`hidpp20_unifiedbattery_map_status`) and `OpenMouse-Project/mouse-protocol` (`src/logitech/index.ts:decodeUnifiedBatteryState`): HID++ `0x1004` (`UNIFIED_BATTERY`) maps `p[2]=1` (`charging`), `p[2]=2` (`slow charging`), `p[2]=3` (`complete/full`), and `p[2]=4` (`charging error / NOT_CHARGING`), unlike `0x1000` (`BATTERY_STATUS`, where `2` is almost full and `4` is slow charging), and exposes `external_power_status` in `p[3]` (V1+..V5, incl. `046D:C54F` PRO X3 SUPERSTRIKE).
  - Separated `0x1004` from `0x1000`'s `ON_CHARGER = (1, 2, 3, 4)`: `0x1004` now marks `charging=True` only for `p[2] in (1, 2)` or `p[2] == 3` when external power is present (`len(p) >= 4 and p[3] in (1, 2)`: wired or POWERPLAY wireless charging, so a full mouse on the charger shows 已充满 and fires the full reminder) and level is `100` (or approximate `0`), preventing unplugged `100%`/`97%` mice (`#2924`/`#2926`) and fault state `4` from staying stuck charging. (`#2924` DPI note: volatile G HUB mode overrides software DPI on switch, while onboard Flash sector+CRC writes persist active hardware slot.)
- **EWEADN A5 Ultra (`04000000001D`) & Royal Kludge M30 (`040000000026`, `#2925`, `engine/providers/leobog_gm3.py`, Grade C)**:
  - Live `#2925` hardware diagnostic confirmed `258A:0138` (`"Gaming MS"`, `SINOWEALTH`, `MI_01 Col07 FF02:0002`, Feature `0x09 = 520B`) reported verified 6-byte signature `04 00 00 00 00 1D`. Added `0x1D` (`"EWEADN A5 Ultra"`) and `0x26` (`"Royal Kludge M30"`, from MIT `OpenMouse-Project/mouse-protocol` `src/drivers/sinowealth-520/hid.ts`) to `MODEL_SIGNATURES` under the same strict 3-command read-only query (`0x05`/`0x07`/`0x09`). (`#2925` sibling `291D:385D` `MCHOSE S9 PRO` is early BLK P1 correctly blocked with zero I/O; `41E4:2201` wired `MCHOSE G87` stays blocked without wired protocol evidence.)
- **XIBERIA K05S (`36F9:C001`, `#2928`, `engine/families/builtin/xiberia_k03s_c001.json`, Grade C)**:
  - Live `#2928` descriptor (`36F9:C001`, `"K05S"`, `MI_00 Col05 FF90:0001`, Input `0x55 = 64/64`, Output constant-only `64B`) matches `xiberia_k03s_c001` identically. Added `productString: "K05S"` entry.
- **AULA G7Pro (`4C4A:4155`, `#2911`, `engine/families/builtin/aula_headset_38a6.json`, Grade C)**:
  - Live `#2911` descriptor (`4C4A:4155`, `"AULA-G7Pro"`, `C-Media`, `MI_00 Col05 FF90:0001`, Input `0x55 = 64/64`, Output constant-only `64B`) matches `aula_headset_38a6` (`FF90:0001` `55 65 01`). Strict `productString == "AULA-G7Pro"` gate leaves Grade D `"ZhuAudio ZG2"` on `4C4A:4155` completely untouched.
- **Royal Kludge RK R87 2.4G (`342D:E487`, `#2935`, `engine/providers/aula_keyboard.py` + `topology.py` + `known_ids.py`, Grade C)**:
  - Corroborated live `#2935` (`342D:E487`, `"RK2.4G Dongle"`, `Hangsheng`, `MI_01 FF60:0061` `i:00=33/33 o:00=33/33`) with `ferloom/Wireless-Device-Battery-Monitor` (`src/drivers/sonix.rs`: `(0x342D, 0xE487)` standard `20 01 ... 21` 33B Sonix query). Added `RkSonix33Provider` (`interface_number == 1`, `product_string == "RK2.4G Dongle"`, zero access to `MI_04` `"Dongle DFU Interface"`).
- **`asus_azoth` Safe Diagnostics Projection (`#2915` / `#2917`, `engine/providers/asus_azoth.py` + `diagnostics_projection.py` + `server.py`)**:
  - Added bounded `<= 48`-char path-free diagnostics (`OMNI kb report unproven`, `OMNI pair query failed/empty`, `OMNI pair no keyboard`, `OMNI pair unknown pid=XXXX`, `OMNI kb query empty/asleep`) and enrolled `"asus_azoth"` in `READER_DIAGNOSTICS`, `PROJECTED_DIAGNOSTIC_PROVIDERS`, and `FIXED_FIRST_DIAGNOSTIC_PROVIDERS`. (Note `seerge/g-helper` upstream `PeripheralsProvider.cs` contains no additional OMNI keyboard PIDs yet; `#2915` will expose the exact unknown PID on next `v1.4.4-beta.2` diagnostic.)
- **Deferred Evening Queue Leads (no speculative writes)**:
  - `#2922` (`41E4:2004` `MCHOSE G98 V2` plug-in drop `90% -> 50%` on `1.4.3`, `mchose_by_keyboard` `4A`/`0A` frame capture needed), `#2334` (`1D57:FA65 ver=0016` DELUX M900 Pro fixed in `v1.4.4-beta.1`, awaiting upgrade test; `DELUX Gaming Mouse Driver to PRO.rar` noted), `#2897` (`3837:100A` / `17EF:F006` / `24AE`), `#2927` (`FFF1:0010` `Baseus Editor Pro`, `FF00:0001 65B`, no public protocol), `#2917` (`0D8C:0334` `iKF-V11 Max`, `FF02:0002` single-id 64B, distinct from legacy `ikf_headset`), `#2909` (`38B1:3418` `iKF-影刺 Pro` + `1CA6:0529` `IROK MG75 MAX`, no descriptor/installer capture), `#2064` (`25A7:FA70` `RK G68` Compx `FF01`/`FF02` user URLs pending offline unpack), `#2919`/`#2920` (KVM `1A86:9354` blocks USB HID passthrough), `#2923` (AoJiaShi K20 XInput), `#2899` (Flydigi Direwolf 4 BT), `#2912` (`3837:1015` / `1ACC:1A60`), `#2913` (`372E:103E` on `beta.9`), `#2893` (`36EB:1074` Savage Tribes TR50).

### 2026-12-13: IPI 雾 (`372E:10F9` / `10F8`) 实机抓包定案与 `MouseUni` 迁移 (`bytech_mouse_uni`)
- **实机抓包 (`#2862`, `v1.4.4-beta.1` 用户测试) + 官方前端 (`https://qbz.ipigame.cn/assets/wujieProps-DRxzPvDM.js`, `ki.getInitialInfo` & `Zi.getDeviceStatus`)**：
  - 实机测试证实 `372E:10F9`（`"WU-mouse"`）对 `MI_03 Col02`（`FF00:0001`）Feature `0x03` 一律 `STALL / GEN_FAILURE(31)`（`mi_02` 的 `FF00/FF01` Feature 同样返回 `-1`）；该设备实际使用同品牌旗下的 **`MouseUni`** 协议，在 `MI_03 Col04`（`FF04:0001`）通过 64B Input/Output **Report `0x08`** 通信（有线 `372E:10F8` `#2084` 同构暴露 `MI_03 Col03 FF04:0001 i/o:08=64/64`）：
    1. 只读初始信息握手（`ki.getInitialInfo`，`Re=0xFD`）：发送 `08 FD 00 FA ...`（64B）-> 返回 `08 FD 00 <uuid:6B> <ver:2B> <rsv:1B> <pkgSize:1B> <chk:1B>`（实测 `08 FD 00 23 00 00 00 00 02 01 10 00 40 84`，`sum[0:14] & 0xFF == 0xFF`）。
    2. 只读状态查询（`Zi.getDeviceStatus`，`mainCmd=0x02`）：发送 `08 02 00 00 00 F5 ...`（64B）-> 返回 `08 02 00 <flags:bit4=0> 04 <workMode> <isConnect> <bat|chg> <isLowPower> <chk>`（实测 `08 02 00 00 04 01 01 1F 00 D0`，`31%` 与 IPI Hub 网页一致，`sum[0:10] & 0xFF == 0xFF`）。`wujieProps.js` 源码进一步证实 `raw[6]==0` 为断开/休眠、`raw[6]==1` 时 `raw[7]&0x7F` 为电量、`raw[7]&0x80` 为充电状态、`raw[8]` 为低电标志，并存在 `08 29 05 00 02 <bat|chg> <low> <chk>` 等主动上报。
  - **代码调整（保持 Grade C “待实机验证”，`#2862` 用户实机已读取 31%）**：
    - 新增声明式方案族 [bytech_mouse_uni.json](engine/families/builtin/bytech_mouse_uni.json)（`interface: 3`, `FF04:0001`, Report `08/64`，两帧只读 `gate` + `uni-status`），绑定 `372E:10F9` 与有线 `372E:10F8`；
    - 从 `eweadn_s9pro.py` 与 `topology.py` Feature `0x03` 列表中移除 `0x10F9`（保留 `battery_hid.py` 目标唯一 TLC 描述符解析、`topology.py` `0x372E` 单 ID Windows Feature 证明兜底，以及 `eweadn_s9pro.py` `expected_seq` 校验、`0x1014` 多读轮询与诊断顺序修复）。

## 2026-12-13 Night Sweep (unadapted device sweep)

- **VGN F1 Pro wired (`3554:F502`, `engine/providers/pulsar.py`, Grade C pending verification)**:
  - Issue `#2030` descriptor confirms `MI_01 Col05 FF02:0002` with Input/Output Report `0x08` = `17B`; corroborated by official VGN HUB bundle (`vgn-f1-pm`, `reportId=8`, `BatteryLevel=0x04`) and `Fan4Metal/mouse_tray@65ec0db3feca67c5d114743f85c58b79c228edbd` (`nordic52.py`, Clean-Room protocol facts only, no explicit repo license). Uses strict `pick_strict_report8` + `parse_fb49_power` (`08 04 ... 49`, `0x55` checksum, echo rejection, `charging_known=False`, no DPI).
- **GravaStar Mercury 2.4G receiver (`3554:F54B`, `engine/providers/pulsar.py`, Grade C pending verification)**:
  - `OpenMouse-Project/mouse-protocol@93c4cc601d448ea481eb59d7b785eec75ae16ec2` (`AGPL-3.0-or-later`, `src/drivers/gravastar/products.ts` & `hid.ts`), official GravaStar Control HUB (`https://controlhub.top/gravastar/cfg.json` & `assets/index-CGK53oYE.js`: `BatteryLevel=4`, `reportId=8`, `0x55` checksum; also notes `st[9]==1 ? st[10] : st[5]` on newer firmware), and Issue `#1933` live diagnostics (`MI_01 FF02:0002` `i/o:08=17B`, reading `95/80/75%`). Cataloged in `PIDS[0x3554]` and `GRAVASTAR_DPI_BATTERY_IDS` (`FF02:0002`-only without sibling fallback, exact `{"8": 17}` input/output maps or a 17-byte or unknown (beta.1-compatible) Windows Output length if both maps are absent, rejecting probe errors and descriptor conflicts, echo rejection, `charging_known=False`, DPI preserved for `test_compx_dpi.py`).
- **Akko Pulse01 wired (`3554:FB29`, `engine/providers/pulsar.py`, Grade C pending verification)**:
  - Issue `#1645` supplemental diagnostic confirms `MI_01 Col05 FF02:0002` Input/Output Report `0x08` = `17B` (`"Akko Gaming Mouse"`, `mfr="Compx"`), identical in structure to `3554:FB2A` (`#1419`). Confirmed via official Akko Web Hub (`https://hub.akkogear.com/` -> `https://controlhub.top/akko/cfg.json` listing wired `0xFB29` alongside wireless `0xFB2A` under `0x3554`, and `assets/index-DzdJ02hU.js` using `reportId=8`, `BatteryLevel=4`, `0x55` checksum). Enrolled in `AKKO_STRICT_IDS` / `STRICT_REPORT8_PREFIXES` with `parse_fb49_power` (`charging_known=False`, no DPI).
- **VGN N75 V2 Wired (`391D:2003`, `#2176`, `engine/families/builtin/vgn_beiying_wired.json`, Grade C)**:
  - Live descriptor places Feature `0x09` (`520B`, `single_id_caps_maximum`) on `MI_01 Col07 FF02:0002` (not `FF00:0001`). Clean-Room facts from `MoFeng2223/BrimDeck` `Bytech916.cs@572e678ef1bc8cf2d09cb9e0f9984807c590bd14` (`Apache-2.0`; PR `#327` measured `09 87 00 00 01 00 02 00 64 11` on `258A:024E`) and `s0ng1v/Octans@498c9ba7b75b4e161818599ae7f31ebab4475171` (`GPL-3.0`, facts only), matching VGN HUB `is.getBattery()`: `SetFeature 09 87 00 00 01 00 02` (`520B`) + `30ms` `GetFeature(0x09, 520)`, `reply[8]` percent `1..100` (`0`=asleep), `(reply[9] & 0xEC)==0` with `(reply[9] & 0xF0)==0x10` charging.
- **Shared `258A:0150` 2.4G keyboard receiver (`engine/providers/vgn_beiying.py`, Grade C)**:
  - LEOBOG K98 Pro `#2308`/`#2562`, RK S98-ES `ferloom#195`, ARDOR Katana V2 `ferloom#433`, KZZI `#2141`: `#2308`/`#2562` live descriptors prove `MI_01 Col01 FF02:0002` `i:13=20/-(single_id_caps_maximum)` + `o:13=20/-(single_id_caps_maximum)`, and `ferloom#195` proved 15s passive listen emits 0 battery frames. Clean-Room facts from `MoFeng2223/BrimDeck` `Bytech916.cs@572e678ef1bc8cf2d09cb9e0f9984807c590bd14` (`Apache-2.0`) and `s0ng1v/Octans@498c9ba` (`GPL-3.0`, facts only): enrolled in `vgn_beiying.PIDS` under neutral name with strict `FF02:0002` `i/o:13=20` gate, `parse_1khub_reply` enforcing `reply[4]==0x02`, `1..100%`, and checksum validation when `reply[19]!=0` (`charging_known=False` pending hardware verification).
- **Darmoshark M3 Micro Pro USB (`1915:073E`, `#1307`) & M2 PRO USB (`1915:073F`, `#1315`, `engine/families/builtin/darmoshark_n5_wired.json`, Grade C)**:
  - `FF0A:0001` unnumbered `65B` Output `00 01 00 81 01 .. 1E` (`sum[0..63]&0xFF==0xA1`), parses both `dms_v2` (`bytes[6..7]==15 19` -> `percent[11]`, `charging[10]==01` with `3->0`) and `dms` v1 (`percent[6]`, `charging[5]` in `{1,3}`). Protocol facts verified from official Darmoshark WebHID `main.47068c4b56a18ed4.js`, `battery-hub@577c5991` (`MIT`), and `ferloom/Wireless-Device-Battery-Monitor@63125a93b0ac75d86aec8aa9a1a9c984d0817744` (`GPL-3.0`, `AGPL-3.0-only` compatible; clean-room protocol restatement only).
- **Machenike L8 Max (`369B:0043` USB / `369B:0044` NearLink, `#852`/`#2644`/`#2645`/`#2646`) & L8 Air (`369B:0054` NearLink, `#1462`/`#2390`/`#2558`, `engine/providers/machenike_iton.py`, Grade C)**:
  - Clean-Room implementation from `wch2012asd/BLPowerBattery@1d682bdb2865471aff2ab037fa3d16d3b9a6d3aa` (`MIT`, `vendor_battery.py` & `changelog.md` v1.0.2 L8 Air hardware-verified), `MoFeng2223/BrimDeck@ab23070250955c2282cf473e4fb6257d8b13561e` (`Apache-2.0`, `Metapanda.cs` & `Thunderobot.cs`), and `s0ng1v/Octans@498c9ba7b75b4e161818599ae7f31ebab4475171` (`GPL-3.0`, `family_request.c` & `prototable.h`). Strictly gated on resolved `pnp:usb` parent, unique `FFA0:0002` collection, and runtime descriptor proof of Input `0xA1=64B` / Output `0xA0=64B`. Sends only `hid_guard`-allowlisted `64B` Output `A0 50` (`report_device_status`; falls back to read-only `A0 02` only when `A0 50` receives no valid reply, never when offline `A1 50 00...` is returned). Parses `A1 50 [ws, 0x03, vlen, ...TLV 02 <len>=2+ 25 <bat>...]` (corroborating `#2558` L8 Driver v2.0 plaintext log `XX=0x41/0x42/0x50/0x51 = 65/66/80/81%`; supersedes earlier note at `#L5820`) and `A1 02 25` / `02 04..02 11..02 13..02 25 <bat>`: `1..100%` (`charging_known=False`), `0xBC` charging (`level_unavailable=True, charging=True`), `0xBD` full (`100%, charging=False, charging_known=True`), `0x00`/all-zero offline.
- **GravaStar Mercury K98 PRO wired USB (`372E:10E5` `#1281` & `372E:10FE`, `engine/providers/vgn_v4_keyboard.py`, Grade C)**:
  - Verified directly from official GravaStar K98 Pro WebHID (`https://support.gravastar.com/k98pro-app/js/device-C2fVxG9X.js` defining `_ = 4350` / `0x10FE` alongside `0x10E5`, and `js/index-CGDkZAwr.js` classes `ip`/`Kd`/`yp`; proprietary web driver facts only, clean-room Python) and corroborated by `#1281` (`372E:10E5` `MI_02 FF60:0061` RID `0x09`, `63B` payload = `64B` HID I/O) plus `Pepeuch/gravastar-local@4e6afe1873fbd8b0a21a7e5812b47daeeeb25ea6` `docs/supported-devices.md` (unlicensed public ID note, no code copied). Both `0x10E5` and `0x10FE` route to `sn.Wired` -> `Kd` transport (direct `64B` `[rid] + 63B` report with non-zero `outputReports[0].reportId` from `Md(device)`, read-only `cmd=0x87`, outbound checksum `(255 - ((rid + sum(body[:62])) % 256)) & 0xFF`, `level=body[6]`, `charging=bool((body[7] & 0xF0) >> 4)`, `charging_known=False`), whereas wireless `372E:106C` remains handled by `eweadn_x98_8k.py` (`20B` `0x66` Wireless8K).
- **VGN Siren V2 2.4G headset receiver (`391D:0010`, `engine/providers/vgn_siren_v2.py`, Grade C)**:
  - Clean-room protocol facts from VGN V HUB 4.0.11 `LxServe` documented in `s0ng1v/Octans` (`GPL-3.0`, commit `498c9ba7b75b4e161818599ae7f31ebab4475171`, `engine/prototable.h#L1746-L1751` & `engine/family_request.c#L4765-L4781,L10438-L10448`) and `EvanRar/Volti` (`GPL-3.0-or-later`, commit `868a7263947d65d731e73e18355a3aee70c6b6b7`, `crates/volt-core/src/protocols.rs#L310-L311,L1676-L1694`), corroborated by MyFinder `#1637` and BatteryHub `#675` hardware descriptors. Strictly targets `MI_03` collection `008C:0001` with proven `13B` Input `0x02` and `65B` Output `0x02` (never opens `000C:0001` or `FFAB:0000`). Drains stale inputs, writes `65B` Output `[02 0B 01 00*62]`, and decodes payload `[0B 01 _ raw@3]` as `10%` for `raw==0xFF` or `(raw+1)*10` for `0<=raw<=9` (`10%` step estimate; charging unknown on 2.4G receiver).
- **Bytech 916 wired platform (`258A:019D`, `#2669` 银雕 YD-Y95, `engine/families/builtin/bytech_916_wired.json`, Grade C)**:
  - `MI_01 Col07 FF02:0002` with Input `0x09=8B` and Feature `0x09=520B`: read-only `SET_FEATURE 09 87 00 00 01 00 02` zero-padded to `520B`, `25ms` settle, `GET_FEATURE(0x09, 520B)`; accepts replies `>=10B` matching `09 87 00 00 01 00 02` with `byte[8]` in `1..100` (`0`=asleep/echo ignored; charging omitted pending `#2669` hardware comparison of `(byte[9]>>4)&0xF==1`). Clean-Room declarative family from `MoFeng2223/BrimDeck@572e678ef1bc8cf2d09cb9e0f9984807c590bd14` (`src/BrimDeck.Core/Brands/Bytech916.cs`, `Apache-2.0`, facts only), BrimDeck PR `#327` (`258A:024E` capture `09 87 00 00 01 00 02 00 64 11`), and `#2669` live descriptor.
- **CHERRY MX 2.0S Wireless 2.4G Dongle (`046A:01AC`, `engine/families/builtin/cherry_mx2s_ff1c.json`, Grade C)**:
  - Clean-room declarative family derived from `zcmk123/cherry-battery-state@af82d4d98cbad872a586302ba44e6a6b75ba65f4` (`cherry_battery.py`, `MIT` declared in README) and cross-checked with `1gcat/BatteryTool@cd7dc1ad2efe1c3affba8bb781e5a18d001c4c94` (`BatteryProtocol.cs`, `GPL-3.0`, protocol facts only). Requires unique `FF1C:0092` collection proving Report `0x04` `64B` Input/Output; sends single read-only query `04 20 00 1A 06` (padded to `64B`) and strictly validates `reply[0]==0x04`, `reply[1]==0x20`, `reply[3]==0x1A`, `reply[7]==0x00`, `reply[8]` in `1..100%` (`0x00`=asleep), and `reply[9]` in `0/1` charging.
- **Darmoshark M3 Ultra 8K receiver (`1915:0805`, `#1625`, `engine/families/builtin/waizowl_ogm_8k.json`, Grade C)**:
  - Verified from MyFinder `#1625` diagnostics (`"8K NRF Receiver"`, `FF0A:0001`) and Darmoshark official WebHID (`main.47068c4b56a18ed4.js` `deviceFilters` `6421:2053`; `Ut.getPower()` `65B` output `00 41 00 81 01 [00*59] DE`, `sum(0..63)&FF==0xA1`); `dms_v2` (`bytes 6..7 == 15 19`) reads `percent[11]` (`1..100`, rejecting `0` without fallback to legacy `byte[6]=0x15`) and `charging[10]==01` (`03->00`), while legacy branch keeps charging unknown per Waizowl official WebHID (`0x0728` `parseNotify`). `MIT` (`battery-hub@380f3ff5`) / clean-room restatement of public vendor WebHID facts, no third-party code copied.
- **LANGTU T75 Wired (`1A2C:A071`, `#2073`, `engine/families/builtin/langtu_keyboard.json`, Grade C)**:
  - Real-hardware capture confirmed identical `FF02:0002` unnumbered `65B` in/out query (`00 AA 55 CC 33 0E` -> `AA 55 CC 33 0E <pct@5> <conn@6>`, `00` asleep) as `1A2C:8FFF`; `byte[6]` reports link mode (`0x01=2.4G`, `0x03=USB wired`), not charging (`charging_known=False`). Corroborated by `ferloom/Wireless-Device-Battery-Monitor@63125a93` (`src/drivers/semico.rs`, `GPL-3.0-or-later`, Clean-Room protocol facts only).
- **OnMicro HS6219 / BYKC6239 2.4G Wireless Mice (`32C2:0027`, `engine/families/builtin/inphic_hs6219.json`, Grade C)**:
  - Read-only `16`-byte Output Report `0x0E` (`0E 20 00 ...`) on `MI_02` `FF0F:0001` (`i:0E=32/32`, `o:0E=16/16`, no Feature; verified on live MyFinder `#2274`/`#2800`/`#1396`/`#2139`/`#900` diagnostics). Reply `32B` `0E 20 ...`: `online=(b[9]&0x80)!=0` (`0`=offline/asleep, drops stale `100%`), `charging=(b[8]&0x80)!=0`, `percent=b[8]&0x7F` (`1..100`, rejects `00 80` transient). Clean-Room protocol facts from `BruceZhang1993/open-inphic-driver@834ee5f5` (`MIT`), corroborated by `s0ng1v/Octans@498c9ba7` (`GPL-3.0`, facts only, `#144` Fenglingdu A7S `80%`) and `ferloom/Wireless-Device-Battery-Monitor#1141` (Inphic A9 Explorer V2 captures). Wired `32C2:0024` `0x20` returns settings, not battery, and stays excluded.
- **AULA Kunlun L5 / L5 Ultra (`38A6:2F1A` `"AULA Receiver"`, `engine/families/builtin/aula_x5.json`, Grade C, mouse)**:
  - Clean-Room extension from `MoFeng2223/BrimDeck@b1873a516e1ca5cd535cd9bd3e502764e6b66c73` (`src/BrimDeck.Core/Brands/Aula.cs`, `Apache-2.0`, listing `0x2F1A` alongside `0x28F9`/`0x28FD`/`0x28E9` on `0xFFA8:0x0002` `0x0B 0x81`/`0x0A 0x81`) and `ferloom/Wireless-Device-Battery-Monitor@0d1f849d4938a78dc681d99c6a6597465529cc12` (`src/drivers/aula_x5.rs`, `GPL-3.0`, `0B D0` link gate + `0B 81` battery read), corroborated by MyFinder `#2287`/`#2957`/`#1595`/`#1301` live descriptors (`38A6:2F1A` `"AULA Receiver"`, `mfr="INF"`, `MI_02 Col03 FFA8:0002` `i:0A=64/2` / `o:0B=64/2`, isomorphic with `#2719` `38A6:28FD`). Gated on exact `productString: "AULA Receiver"`; hardware validation pending.
- **Sony INZONE Mouse-A (`054C:0FAE` wired & `054C:0FAF` 2.4G dongle, `#2240`, `engine/providers/sony_inzone_mouse.py`, Grade C)**:
  - Wired USB mouse `054C:0FAE` exposes `MI_02` collection `FF00:0001` and 2.4G RF dongle `054C:0FAF` exposes `MI_02` collection `FF90:FF00` (`#2240` Windows 10 live diagnostic; bootloader PIDs `0x0FB1`/`0x0FB2` and keyboard `0x0FB0` excluded). Unnumbered Report ID `0x00` with `65`-byte Output/Input reports (`{"0": 65}`, `1B` ID `0x00` + `64B` payload; Windows `hidapi` strips leading `0x00` on input). Read-only Sony Protocol A `GET` (`0xA0`) queries: `[00 A0 03 00 00...]` (`0x03A0`, dongle RF link `0xCC`=connected / `0xDD`=disconnected), `[00 A0 04 00 00...]` (`0x04A0`, coarse 4-step level `0..3` -> `10/40/70/100%`), `[00 A0 09 00 00...]` (`0x09A0`, charge state `0`/`1`). Protocol A `SET` (`0x20`) and reset commands are never sent. Sources: `patyhank/linzone-hub@d12fe2376193aecf9caec1a438369c75b1aa173a` (`docs/INZONE_Hub_Technical_Reference.md` & `internal/protocol/kbm.go` `MIT`; `kernel/hid-inzone-battery-dkms/hid_inzone_battery.c` `GPL-2.0-only`, protocol facts only, clean-room Python implementation) and `#2240`.
- **Akko / ROYALAXE / DeviceYZW 2.4G Keyboard Receiver (`25A7:2420`, `#3414` 御斧 R100 / `#3279` / `#2764` 御斧 Y98 / `#2091` `#1902` 达摩鲨 K7 Pro, `engine/providers/akko_yzw.py`, Grade C)**:
  - Clean-room protocol facts derived from `MIT`-licensed `battery-hub/battery-hub@6f0fc94d4e671562883ad79915ebdd3bf4e06f4d` (`src/main/hid/drivers/table.js`, `Akko 2.4G receiver` / `web.akkogear.com` `DeviceYZW` 9639/9248, unconfirmed on hardware; no third-party code copied) and corroborated by MyFinder diagnostics `#2764`, `#2091`, and `#1902` (`25A7:2420` `MI_00` `0001:0006` `f:00=65/65`, distinct from `MI_01 Col03` `0001:0006` `16B` Input with no Feature report).
  - **2026-12-19 enhancement (`#3414` / `#3279`)**: added clean-room protocol facts from `GPL-3.0`-licensed `s0ng1v/Octans@d7a3fb0cbe005cc43222078455789d384b2006e4` (`engine/family_request.c`, Issue `#142` ROYALAXE R87 hardware capture of official `iot_driver` & `#204` OUSAID DK67 fallback; no upstream code copied). `hid_guard` allowlists three fixed `65B` read-only Feature Report `0x00` frames:
    1. Primary `0x83` BIT7 query `[0x00, 0x83, 0,0,0,0,0,0, 0x7C, ...]` (`~(0x83) & 0xFF = 0x7C`): requires `1 <= payload[1] <= 100`; online anchor `payload[3]==1, payload[4]==0, payload[5]==1` yields `(level, payload[2] != 0, charging_known=True)`; offline/asleep anchor `payload[0]==0, payload[3]==0, payload[5]==0` stops without fallback or stale reading.
    2. Strict fallback: ONLY when all `4` polls return all-zero or exact `0x83` request echoes with zero I/O errors and zero unexpected non-empty frames, sends legacy `[0x00, 0xFD, ...]` (requiring `[0xAA, 0x55]`) before `[0x00, 0xFB, ...]`, accepting `payload[0] in (0, 1)` and `payload[3] in (0, 1)` (requiring at least one non-zero when online to support DK67 `read_ready=0, write_finished=1`; `payload[2] != 0` reports offline/asleep; `1 <= payload[1] <= 100`; `charging_known=False`). Removed `"akko_yzw"` from `server.NO_CHARGING_EVIDENCE` because `DeviceStatus.charging_known` is now explicitly set per protocol branch. Pending MyFinder hardware verification.
- **Dareu Flex 87 2.4G (`260D:0211`, `#1646` / `#2671`, `engine/providers/dareu_hs.py`, Grade C)**:
  - Official DAREU WebHID (`https://dr.dareu.com/` v1.3.26: `js/global.js` PID `529`/`0x0211` + `528`/`0x0210`, `products/0211/0211.json` `Type=2, FwType=1`, `products/0210/0210.json` `TK53P`/`FLEX 87` `Type=1, FwType=1`, `index.html`, `js/device.js`, `js/device/tgdevice.js`, corroborated by `https://unihub.dareu.com/`) uses `HsDongleHidDevice` (`ReportId=0x0A`, `65B` with ID, `TargetId=0x10`, read-only `CLASS_POWER | GET_CMD | PWR_CMD_BAT_STATUS` `[0A 10 03 07 80]`). Live `#1646` descriptor confirms `260D:0211` `"2.4G Receiver"` (`mfr="TOGRAN"`) exposes `MI_01 Col09 000C:0001` single Feature `0x0A=65B` alongside sibling `MI_01 Col02 000C:0001` `i:02=24B` (no Feature). Added `0x0211` to `dareu_hs.py` (`interface_number=1`, tightened single-report-ID proof `set(sizes) == {str(report_id)}`, `kind="keyboard"`, `charging_known=False`). Clean-room specification from vendor web driver; no third-party license copy.
- **Valkyrie VK 99 Max V2 2.4G (`374A:A281`, `#360`/`#367`/`#1530`/`#1998`, `engine/families/builtin/rongyuan.json`, Grade C)**:
  - Corroborated live diagnostics (`374A:A281` `"VK 99 Max V2"` `ver=0804`, `MI_02 FFFF:0002` `f:00=65/65(caps_maximum)`) with official VK HUB web driver (`https://vkhub.valkyrie.com.cn/js/index.69b12e53.js`: `dongles` entry `vendorId:14154, productId:41601, usagePage:65535, usage:2, interfaceNumber:2` polling bare `0xF7` via `___dongleCheck24GStatusByF7`) and `MoFeng2223/BrimDeck@f1510d0` (`src/BrimDeck.Core/Brands/RongyuanStatus.cs`, `Apache-2.0`). Enrolled `374A:A281` in `rongyuan.json` (`preferProductName: true`, read-only Feature `00 F7` `65B`, `charging_known=False`); awaiting user hardware confirmation.
- **Misiom Alpha Pro (`39A5:3FF1`, `#1201` / `#1202`, `battery-hub#421`, `engine/providers/misiom_scorpio.py`, Grade C)**:
  - Refactored `misiom_scorpio.py` from single-VID/PID constants (`VID = 0x3206`, `PIDS = {0x7015: ...}`) to `VIDS = (0x3206, 0x39A5)` and `(vid, pid)` table `PIDS`, adding `(0x39A5, 0x3FF1): "Misiom Alpha Pro"`. Clean-Room protocol facts independently verified from `battery-hub/battery-hub` (`MIT`, commit `380f3ff50d93180f4c17914bd7cb6097de326c77`, `src/main/batteries/SystemBatteries.cs#L159-L254`), `s0ng1v/Octans` (`GPL-3.0`, commit `498c9ba7b75b4e161818599ae7f31ebab4475171`, `engine/misiom.c#L22-L144`), MyFinder `#1201`/`#1202`, and `battery-hub#421`: unlike `3206:7015` (`"Misiom-Scorpio"`), `39A5:3FF1` reports HID product string `"USB Composite Device"` on IF 3 (`000B:0005`, `000C:0001`, `FF02:0002`, `FF04:0004`) while `MI_00` binds `shengmang-misiom-service`. Scopes queries strictly per physical USB parent and exact `\\?\usb#vid_<vid>&pid_<pid>&mi_00#` interface prefix (`\xmosctl` under `KSCATEGORY_AUDIO` preferred, `\control` under `50894fa4-...` fallback) using read-only IOCTL `0x2214D3` (`128B` buffer, `<7I=(0x17,0x43,0x17,0x87,0,0,1)`). Unrelated `0x39A5` models (e.g. `39A5:3D21`) and missing-driver systems perform zero I/O; charging stays unknown (`NO_CHARGING_EVIDENCE`).
- **Alienware AW610M (`0461:4EC0` 2.4G receiver, `0461:4E9D` wired USB, `#2737`/`#2271`, `engine/families/builtin/alienware_aw610m.json`, Grade C)**:
  - `MI_02 FF00:0001` unnumbered Report `0x00` (`65B` In/Out, Feature `0` or `65B` depending on firmware). Read-only output query `00 C0 0A 00` + zeros (`65B`); `hidapi` `64B` payload reply `C0 0A 04 .. payload[6] <= 1` (`1`=charging, `0`=discharging), `payload[10] = 1..100` percent; `C0 0A 03` short NAK ignored while waiting up to `800ms`. Protocol facts verified from `ferloom/Wireless-Device-Battery-Monitor#1069` (AWCC hardware capture) and commit `63125a93b0ac75d86aec8aa9a1a9c984d0817744` (`src/drivers/aw610m.rs`, `GPL-3.0`, Clean-Room protocol restatement only) plus MyFinder `#2737` and `#2271` live descriptors.
- **BenQ ZOWIE EC-CW (`04A5:8006` 2.4G charging dock receiver, `04A5:8005` wired USB; `#752`, `#2854`, `engine/providers/zowie.py`, Grade C)**:
  - Clean-Room protocol facts from `yleshchuk/zowie-battery` (`GPL-3.0`, commit `611828d66bb082c973d809ee514a48094b69992e`, `zowie_daemon.py`) and `ferloom/Wireless-Device-Battery-Monitor` (`GPL-3.0`, commit `63125a93b0ac75d86aec8aa9a1a9c984d0817744`, `src/drivers/zowie.rs` & `#568`). Interface 1 `00FF:0001` unnumbered `65B` Output/Input pair (Report ID `0x00`). Read-only query: `[0x00, 0xA5, 0x03] + 0x00*62` (commands like `A5 09` reboot/unpair and are forbidden by `hid_guard`). Reply payload (`64B` after stripping optional leading `0x00`): LE uint16 `mv` at `[0:2]` (`0`=unlinked, active `3000..=4500`), direct percent at `[2]` when `1..=100` (fallback to voltage curve when `0`). Wired `04A5:8005` ignores `mv==0`. Both transports lack an independent charging field (`charging_known=False`).
- **Incott 8K / AULA SC900 & SC900PRO (`093A:522C`/`093A:622C`, `#2508`/`#1358`/`#331`/`#838`, zero-write passive, `engine/providers/incott.py`, Grade C)**:
  - Extended `engine/providers/incott.py` with `parse_packed_battery()` and per-unit layout auto-locking (ambiguous initial packets produce no reading) while retaining `PASSIVE_READ_ONLY_PROVIDERS` zero-write enforcement and `#1517` legacy layout (`raw[1] in {0,1}`, `raw[2] in 1..100`). Packed layout (`raw[1]` `1..100` discharging or `129..228` = `128 + percent` charging, `0`/`128` ignored; `raw[2]` `(dpi_stage << 4) | polling_index` with `dpi_stage <= 5` and `polling_index <= 6`) is Clean-Room restated from `OpenMouse-Project/mouse-protocol@93c4cc60` (`AGPL-3.0`), `livvaa/AulaToolkit@db2f4192` (`GPL-3.0`), `MoFeng2223/BrimDeck@f1510d09` (`Apache-2.0`), `ferloom/Wireless-Device-Battery-Monitor@63125a93` (`GPL-3.0`), and `s0ng1v/Octans@498c9ba7` (`GPL-3.0`). Product gating now accepts Incott plus exact `SC900`/`SC900PRO` strings (`AULA_SC900_PRODUCTS`) and selects the unique `FF05:0001` collection proving `33B` Input Report `0x09`, keeping unverified shared `093A:522C` devices (`LB-M9PRO` `#1522`, `IYX AM35.68` `#1774`) excluded with zero I/O.
- **HUAWEI Mouse CD28S NearLink (`12D1:10DB`, `#1980`, `engine/families/builtin/huawei_cd28s.json`, Grade C)**:
  - Clean-Room declarative family from `MIT`-licensed `battery-hub/battery-hub@380f3ff50d93180f4c17914bd7cb6097de326c77` (`src/main/hid/drivers/table.js#L1021-L1033`, `test/research-1210.test.js#L132-L137`, HUAWEI GoPlay 13.0.5.185 `HidReadDevicePowerInfo`, `battery-hub#319`) corroborated by MyFinder `#1980` live descriptor (`MI_01 Col05 FFB3:0001`, `i:05=64/-(single_id_caps_maximum)`, `o:05=64/2(single_id_caps_maximum)`). Uses `topology.py` `wants_caps`/`listed_fallback_directions` raw descriptor fallback to prove `64B` Report `0x05` Input/Output; sends read-only `05 20 00 1A 06` (`0x0020` = 16-bit LE sum of `bytes[3..63]`) and parses `64B` replies matching `byte[0]==0x05`, `byte[3]==0x1A` (`0xAA` no-data ignored), `byte[7] not in (0xFE, 0xFF)`, `byte[8]==0` asleep or `1..100%`, `byte[9] in {0: discharging, 1: charging, 2: full}`.
- **Razer Basilisk V4 Pro (`1532:00E2` wired & `1532:00E3` 2.4G HyperSpeed receiver, `#1553`, `engine/providers/razer_profiles.py` + `engine/providers/razer.py`, Grade C)**:
  - Verified against `openrazer/openrazer` PR `#2975` (`commit a5b8804ffa90cbe2fdbbec4ce7c697dc0a8cbc17`, `driver/razermouse_driver.h`, `driver/razermouse_driver.c`, `driver/razerchromacommon.c`, `GPL-2.0-or-later`, clean-room protocol facts only) and live `#1553` descriptor (`1532:00E3` exposing `0001:0000` / `0001:0002` / `0001:0006` collections). Enforces proven `feature_report_length in (90, 91)` interface gating (preferring `interface_number == 3` / `MI_03`), queries read-only `0x07:0x80` (`data_size=0x02`, `data[9]` `0..255` -> percent) and `0x07:0x84` (`data[9] == 1` charging) strictly with `TID = 0x1F`, validates `90/91B` reply framing, `tid == 0x1F`, `data_size >= 2`, XOR CRC (`bytes[2..87]`), and `charging in {0, 1}`, and excludes `0x00E2`/`0x00E3` from classic `DPI_MICE` (`DPI_EXCLUDED`) because OpenRazer PR `#2975` confirmed `0x04:0x05` does not update DPI on this hardware.
- **Holtek / MOSART Stock 2.4G Wireless Keyboard Receiver (`1A81:1202`, iKBC W200/W210, `engine/providers/ikbc_1a81.py`, Grade C)**:
  - Clean-room protocol facts from `ferloom/Wireless-Device-Battery-Monitor` (`GPL-3.0-or-later`, commit `63125a93b0ac75d86aec8aa9a1a9c984d0817744`, `src/drivers/ikbc.rs`, measured on an iKBC W210) corroborated by MyFinder `#1427/#1428/#2253/#2554/#2657` Windows live descriptors (`1A81:1202`, `"wireless dongle"`, `MOSART Semi.`, `mi:01 col:06`, `FF02:0002`, `len:[0,0,8]`, `rep:["f:06=8/8(caps_maximum)"]`). Zero-write `GET_FEATURE(0x06, 8B)` only (enrolled in `PASSIVE_READ_ONLY_PROVIDERS`); requires strict `MI_01` + `FF02:0002` + `input_report_length == 0` + `output_report_length == 0` + `feature_report_sizes == {"6": 8}`. Parses `8`-byte `00/06 00 00 00 00 00 00 LL` with `byte[7]` in `1..127` clamped to `100` (`0` or `>127` rejected). Receiver reports its cached reading without live link or charging flags (`connection_known=False`, `charging_known=False`; battery replacement requires receiver replug to refresh).
- **Rapoo V700DIY-98 Long Battery Edition (`24AE:1924` 2.4G receiver, `24AE:4824` wired USB; MyFinder `#399`/`#416`/`#679`/`#809`/`#1392`, `engine/providers/rapoo.py`, Grade C)**:
  - Strict passive-only listen on the unique proven `FF00:0002` or `FF00:000E` collection (never sends `0xBA` mouse queries). Primary Input report `0xBD` (`len>=9`, `r[0]==0xBD`, `r[1]==0x01`): `r[7]` state (`1`=battery, `2`=charging; others rejected), `r[8]` percent (`0..100`); fallback Input report `0x07` (`len>=9`, `r[0]==0x07`): `r[7]` state (`1`=battery, `2/3`=charging; `0`/others rejected), `r[8]` percent (`0..100`). Sources (facts only, clean-room): `HeyOkay/HaloBattery@3c325277767f73c5fe8ed639d0428bb901940454` (`GPL-3.0`, `src/HaloBattery.Core/Providers/Vendors/RapooProvider.cs` & `tests/golden/rapoo.json` capture `bd 01 00 07 00 46 00 01 54 ad cf 7d`) and `MoFeng2223/BrimDeck@ab23070250955c2282cf473e4fb6257d8b13561e` (`Apache-2.0`, `src/BrimDeck.Core/DeviceProtocols.cs`).
- **LeadJoy Xeno Pro / 天剑 Pro (`4131:830A`, `#2765`, `engine/providers/leadjoy_zhiwan.py`, Grade C)**:
  - Clean-room protocol facts derived from `JMechan/wirebatt` (`MIT`, commit `1e81a5c2ea3f18dc12eb3b316b550485b4e01224`, `src/protocols/leadjoy_zhiwan.rs`; `50d0ef07f662bbdd2274784a55b3dfffb97e4eec`, `src/devices/leadjoy.rs`), `s0ng1v/Octans` (`GPL-3.0`, commit `498c9ba7b75b4e161818599ae7f31ebab4475171`, `engine/prototable.h#L2801-L2812` & `engine/family_request.c#L5368-L5419`), and live `#2765` Windows HID descriptor (`MI_03`, `FF80:0001`, `i:00=65/65`, `o:00=65/65`, `prod="Hid Gamepade"`, `mfr="LiteEMF"`). Strictly binds `4131:830A` `MI_03` `FF80:0001` with proven `65B` Report `0x00` Input/Output caps (excluding `MI_00..MI_02` and standby R20 `4131:8008`). Drains stale frames then emits one read-only `65B` Output query `00 A5 08 CC 81 A1 63 0E 0C` (MessagePack `{"c": 14}`, 8-bit sum checksum `0x0C`); validates `0xA5 <len> 0xCC <msgpack> <sum8>`, `c == 0x0E`, `e == 0`, `sb`/`mb` (`0..100`, preferring `1..100` `sb`), and `cs` (`bool` or `0/1`; `percentage == 0 and not cs` emits explicit sleeping/disconnected state).
- **MOJHON Storm 2 / GALE2 (`E2B7:122C`, `#2461`, `engine/providers/bigbigwon.py`, Grade C)**:
  - Clean-room protocol facts from `evren-oct/vigil-watt@c97adc389b60b0e945a62cddacbaaace39887723` (`MIT`, `docs/hardware/brands/mojhon.md` & `captures/mojhon-vendor-frames.jsonl`) and `ferloom/Wireless-Device-Battery-Monitor@63125a93b0ac75d86aec8aa9a1a9c984d0817744` (`GPL-3.0`, `src/drivers/mojhon.rs`), corroborated by live `#2461` HidP descriptors (`MI_02 FFAB:0001`, `i:00=65/65`, `o:00=65/65`, skipping write-only `FFB1:0001`, XInput `0001:0005`, and unverified `122D`). Both 2.4G dongle and wired USB enumerate as `E2B7:122C`, emit zero unsolicited frames (50s passive listen), and share the `A5` checksum framing: `0x04` (`A5 04 04 AD` -> `A5 <len>=5|6 04 <pct 0..100> [<chg>] <sum>`) and `0xE2` (`A5 04 E2 8B` -> `58 52 00 C4_SERVER` / `C4_DONGLE` -> `MOJHON GALE2`).

## 2026-12-14 Static driver queries

Independent protocol facts from local snapshots of the official vendor software below. No vendor code, binaries or SDKs shipped. C candidates only, **not** hardware verification. Report sizes include the report ID. Only an exact USB parent with one eligible collection and verified report map may be queried. Unknown or contradictory evidence, bad handshakes, echoes and short writes yield no reading. No control channel. See `providers/driver_queries.py` and `tests/test_driver_queries.py`.

| USB | Source / SHA-256 | Scope and exclusions |
| --- | --- | --- |
| 046A:00EC | CHERRY Utility 2.3.28.7 0x4dde50/0x4ddc40, #1467 `a92412c6e3bd05d722c30e0d1ab1762570934b28bd31ea482ad2b51ce187f396` | MX 8.2 MI_00 FF1C:0092 04/64. Online AA then 1A/06, byte 8; no assumed charge or 3.12 fallback. |
| 046A:01E8 | CHERRY Utility 2.3.28.7 0x41394f, #1111 `a92412c6e3bd05d722c30e0d1ab1762570934b28bd31ea482ad2b51ce187f396` | PIXIU98 MI_01 only, same legacy 64-byte exchange. A 32-byte collection does not qualify. |
| 05AC:024F | AULA DeviceDriver 0x435820, #2791 `9a48bf2ed3e1c8ee536bb387702f07a20d87e784598e5de48996b6e08376438c` | Only F98Pro V3 Dongle, MI_03 FF60:0061 00/33. Sonix 20 01, payload[3]; not PD75M or a generic shared PID. |
| 0738:A0AF | AULA V5Pro WillGetBatteryThread, #1981 `3ffc20b35bb3b63e54e10bf1ddbe1351ff7782c5e0a8c3848e203992b7da56f7` | AULA-V5Pro MI_02 FF00:FF00 00/33. 0A AA FF DD, stripped payload[4], zero offline, no charging. |
| 0D8C:035B | TAIDU THS326 IsDeviceSupportedBatteryProtocol, #1481 `6a910d913db8c52c362d81192486ee823127e704657d098d539ee92dfdf8c618` | FF02:0002 only if 55/64 proven on both directions. 55 65 01, byte 2, status 03 charging, 02/04 not charging. Not 0E6A:0110. |
| 0E8D:0101 | AM Master 1.3.9 MusicSetting.refush, #1390 `5a983c54c207b3190fb2d0536a751d12dca7c9aef28351bff97e57e350224f82` | FFA0:0001 02/21 only. FACT-CMD 3 and read trigger, strict ordered fragments. UPDATE-BAT-CHA is case only. |
| 248A:60AB | MicLink TL 2.7.3 0x487060, #640 `4e5ab0efcad1ee90a2afeef5ee148e7c39e7c0e59c3dcb14344f8f6c36dc669a` | AiMouse MI_02 FF91:0000 0C/33. 61 handshake then 69 with online byte 4 zero; byte 5. Never FFEF. |
| 258A:02D7 | LEOBOG Web Ga.getBatteryStatus, #2844/#2754 `4ecb7629503e2911904e69bb9011390d88b28726ceaeeb08f173913bb9b66a0b` | LB Hi87 Pro / X98 Wireless 8K Dongle, MI_03 FF60:0061 09/64. Direct 87 with inverse sum, byte 7 and high nibble of 8. No 20-byte fallback. |
| 2B0D:0168 | LOMZ Gaming Headset 0x14004f180 `74a35c474ffa27fd5da23fe41b36c9353d40aca0ad040f0d479fa1da636defce` | Clear W only. Driver matches by report ID, not fixed MI. Among FF22/82/90 require unique 55/64 bidirectional proof. 55 65 01, byte 2; no borrowed TAIDU status. |
| 391D:1A2E | VGN Web Rf.getDeviceStatus, #2542 `94c57eb7db32174d7700a984cade2aa371d6b3bd89fef96fdb3cc195415270a8` | SE+ MI_01 FF04:0001 08/21. Only MouseUni 02; byte 6 online, 7 level and charge bit. Never keyboard 09. |
| 391D:1A37 | VGN VHUB 4.0.11 app.asar, #1651 `b9fab561cf765fe13dfc1759ad4c71fd2005ce41252491cf05e5ddca69c7cd9c` | Pro+ MI_01 08/64. FF04:0001 or desktop FF00:0001 on Col01 exclusively, reject ambiguity. FD handshake then MouseUni 02. |
| 391D:2A06 | VGN VHUB 4.0.11, #1349 `401179c4b4c659744c94778b02b854f81a85043853aaa9301ea50ce4984ce4ef` | V87Pro V2 MI_03 FF60:0061 09/64 direct 87 only. Earlier FF00/FF01-only report remains ineligible. |
| 395A:0004 | Scyrox S-Center 1.0.49 decodeMouseCard, #1655 `d21f99fab5918b2db685f6df0a69addff501c004d4b938bc7b182f5187f42a1e` | V12L RECEIVER FF00:0002 08/64. Only 2E with zero parameters and sum 36; bytes 4/5/6, status 62 and sum 63. Not 01. |
| 41E4:2201 | M HUB main-BJ5gWLeC.js getBattery, #2925 `3338ecadb4c8b976876b224df313b3209dafcb0d42c99f7a6c1e7ce2d3fbbbc3` | G87 wired MI_01 Col06 FF00:0001 Feature 06/520. Only 87, byte 8 and high nibble of 9 below 100%. No wireless request. |
| 997C:7003 | AJAZZ Driver(F) 1.0.0.8 0x42ded1, #696 `144118cd3231d72a7fa0663d524a53057fc2e48bc1272839e9f5e66fd914201a` | MI_02 FF10:0010 20/65. Read 08, byte 17, never write 88. F0 notification has separate offline gate and level at 18. |
| 395A:000A | [S-Center products](https://gaming.scyrox.net/products.js?v=1.0.49) `ea9c2cdd921c76f911cb97e7388b737cd6b7774de96d89ad64bdbcb5af016a1b`, [app](https://gaming.scyrox.net/app.js?v=1.0.49) `c38d7a4c27b97bf5184d5de69aba00530683b14a52b71fdb2b3745b1f5c43ca3`, [protocol](https://gaming.scyrox.net/protocol.js?v=1.0.49) `b0e1f2fd239e10b3fe9592009219fe6905711d9b73308734a69a9213eb99e935`; #615 | V12M Ultra RECEIVER only, not V12M 0006. Same FF00:0002 08/64 home-card 2E as V12L; require linked, success, checksum and valid charge bit. |
| 3554:FB35 | [Ulu Games WebDriver](https://driver.ulugames.com.tr/assets/index-DYyTiDdx.js) `bfa8f2ea70ec38d3da691e813c4f026668f9e3faef0596626ca72191adc71d2f`, reload-pro-wireless-fb35 and buildBatteryQueryPacket; [descriptor](https://github.com/ferloom/Wireless-Device-Battery-Monitor/issues/274#issuecomment-7166039914) | Only Reload MI_01 FF02:0002 08/17. 08 04, sum 55 hex. Strict 04 00 variant, percent/charging at 6/7, big-endian mV at 8..9. Approximate via vendor 5% intervals, no UI defaults. Not G53 Ultra (#1479); do not index the shared ID. |
| 0B05:1DB0 | [GearLink P729 USB](https://gearlink.asus.com/view/7600/manifest.json) [1.00.10](https://gearlink.asus.com/view/7600/chunk-1.00.10-7600-1789024731-34b199-C9DkXjFJ.js) `1d854f4cee42beb1487c4c445fe7628c894b07378aaabd45763254031bda5921`; #1536 | ROG GLADIUS IV ACE FF01:0001 control, never FFC1 or 1DBF. Only one proven matching I/O pair (00/65 or 03/64), not a probe sequence. Mouse 12 07, payload[4]/[9] excluding ID; no keyboard 12 01 or settings writes. |
| 3837:2020 | [M HUB Cizhou](https://www.mchose.com.cn/cizhou/CZ_SHARED_DATA/main.2c247b5e78bcb6c0ce1b.js) `596c3edecb15875ecba979b1e912d0691be6c070170e29aaf7c47d938582dfdd`, [BrimDeck](https://github.com/MoFeng2223/BrimDeck/blob/ab23070250955c2282cf473e4fb6257d8b13561e/src/BrimDeck.Core/DeviceProtocols.cs#L1152-L1190), #1415 | MCHOSE K99 V3 USB only, 0001:0000 00/65. GLW 05, offset 0 size 56; require AA 05, offset, length and sum; config[32] low 7 bits (1–100) plus charging bit. Never 03, FF00 or 3033. M HUB hides wired percentage; field freshness remains unverified. |

See [the 50-ID follow-up](research/receiver-followup-2026-12-14.md) for conflicting reports and explicit exclusions.

### 2026-12-14 receiver follow-up

C candidates, not MyFinder hardware confirmations. IDs below are hexadecimal; lengths and percentages decimal. The Windows report-ID slot counts toward the declared length; hidapi normally strips the zero slot from unnumbered input. Only protocol facts are used. See [the guard tests](tests/test_driver_queries.py), [passive tests](tests/test_durgod_passive.py) and [fake Windows caps](../tests/test_topology_cache.py).

**MCHOSE G75 V2 USB (#380/#1346), 3837:3016.** PowerDock [profile](https://github.com/jiazengp/powerdock/blob/1f9ad7272e3d037751db5eb1c7ee77623045bdc4/src/adapters/mchose/profiles.rs#L45-L52) and [reader and captured example](https://github.com/jiazengp/powerdock/blob/1f9ad7272e3d037751db5eb1c7ee77623045bdc4/src/adapters/mchose/g75_usb.rs) distinguish the FF00:0001 collection by Windows lengths 8/0/520. Require exact name and Feature 06/520. Only `06 87 00 00 01 00 02 00` padded to 520; require all eight header bytes, 1–100 at 8, charging only on 10 at 9. The upstream capture reports 99%; not a local measurement. No 3033 GLW transaction, no selection by order among the three siblings.

**DaiLing G4 (#2812), 3654:4255.** MouseDock [identity and unnumbered report](https://github.com/late-autumn-gif/mousedock/blob/16ae4a9e8e66ae27b09e5fc36e71f312c4191965/src/MouseDock/Services/Detection/HeadsetExpansion.Profiles.cs#L115-L120), [power transaction](https://github.com/late-autumn-gif/mousedock/blob/16ae4a9e8e66ae27b09e5fc36e71f312c4191965/src/MouseDock/Services/Detection/HeadsetExpansion.Dailing.cs). Only Jieli Technology rev 0100, DaiLingG4, MI_03 FF02:0002 00/65 both ways, no Feature, plus MI_04 64/64 sibling. The narrow single-ID fallback requires both in-memory Windows report initializations, not merely the collection maximum. `00 55 65 01` once, payload `55 65 pct state`, states 2/3/4 (3 charging). Never open MI_04 or use 02/64 for G3 (#2818).

**Shared 8K receiver (#1479), 3554:FB35.** [TeclaAPP identity](https://github.com/Klorenn/TeclaAPP/blob/9640525fe6b45ba52ddca1d3797ede2b0692d31c/docs/aula-dispositivos.json#L4237-L4249), [MouseDock X23](https://github.com/late-autumn-gif/mousedock/blob/16ae4a9e8e66ae27b09e5fc36e71f312c4191965/src/MouseDock/Services/Detection/VendorProtocol.MouseExpansionX23.cs#L10-L52), [dorsal](https://github.com/Zelozzzz/dorsal/blob/55f702fc70ce852228cf2c7d20173541e4f17420/src/dorsal/compx.py#L281-L298). Not the Reload voltage path. Require `2.4G Wireless 8K Receiver`, MI_01 FF02:0002 08/17 plus FF03:0000 and FF04:0002 siblings. Ordered reads 01/03/04/01, one status pair rather than two. Each identity request has four guard-bound random bytes; each reply must match opcode, size and sum 55. Both identities must agree (decimal cid 41, mid 13/19/20/23, kind 5), online must be 1, power at 6/7. No retail attribution; the G53 Ultra pairing ID is unknown.

**Alternate firmware only.** For 0D8C:0334 [iKF](https://ikfaudio.com/pages/product-driven) V11 Max 1.1.10.1 `XearONE.exe` SHA-256 `42b0a2899c8c163b8721c482c61794e955e75085758360d7f413be4d8a8dd44d` (RequestBattery #1310 / HIDeventCallback #301) and MouseDock IkfLegacy: only MI_03 FF02:0002 with proven bidirectional 55/64 supports `55 65 01`. The actual report 02 from #2917/#360 remains excluded.

For 342D:E554 (#2728), [NUT108 type check](https://github.com/lie-jiu/nut108-driver/blob/b1f4dd576460eceafe0870cf7383ef91ff69d83b/crates/nut108-runtime/src/session.rs#L186-L215), [wireless vs USB traces](https://github.com/lie-jiu/nut108-driver/blob/b1f4dd576460eceafe0870cf7383ef91ff69d83b/docs/baseline/m8-firmware-ext.md#L295-L311), [SignalRGB firmware](https://github.com/lie-jiu/nut108-signalrgb/blob/70dce54935f8a81a3c2e906aa10d055f941aad31/firmware/src/signalrgb/signalrgb.c#L517-L559). Only LEKU rev 2004, exact wireless name, MI_02 FF60:0061 00/33. Firmware-type read 28 must return exactly 28 02 with zero fill before status GET 2E (extension available from 69.1.0). Never issue ambiguous vendor 21, change firmware or start streaming. Reject unhandled replies, USB, inactive modules, and cached 100 without the full pin. Require status 0, device/transport/module 6/2/2; charge flag bit 0. Not stock support.

**DURGOD K330W (#1840, #632), 2F68:8041.** [Zeus Engine](https://www.durgod.com/driver-download/) `Durgod_Zeus_Engine_1.0.9.27-1.zip` SHA-256 `a0c9adf3350d7f6b4c511e544c4936c611f2a65a91bd14fe61934bb66fe8cfd4`, `Durgod Zeus Engine.exe` `1d7a07eb216091a34ce5c6f603ffafded198eb3c27acfc6cccf3432cde6c3697`. The two INF files `durgodice8041.inf` and `durgodice01C1.inf` distinguish the Infinite Link V2 receiver from the K330W. Static VAs: 514AF7..514B0E reads HID input; 514EA2..5150E8 checks `83 07 E3`, formats the logical PID from bytes 5 then 4, and forwards state/number to 5AD650 (Qt `deviceBatteryState`). Both flags 00/10 reach the same check via 514F86/5161B2. 520410..5204C3 shows the numeric state; 2 and 4 are icon paths. Only listen to Hoksi rev 0111, MI_02 FFC2:0002, 00/65. Require 64 payload bytes, `C1 01`, device selector 0 and state 1, percentage at 8. No initialization, vendor queries, Feature or charge inference. Delivery without vendor software is unknown.

**SAVAGE TR50 (#2893), 36EB:1074.** [Product](https://www.isavage.cn/detailed.php?id=69), [SAVAGE 2.4G Audio 1.6-261103](https://oss.bloody.cn/driver/SAVAGE%202.4G%20Audio%201.6-261103.exe) SHA-256 `dc635af8d9b3234f9e921c5c88e0aa5b05aaa6cede3c8d55e2d59c7b4cffc52b`, inner `SAVAGE-Audio.exe` `9c5630061eeedb40921bc49b272d2e31150393eba6ff516580edf8bea5c63f81`. Static RVAs: normal controllers 2/5 select 008C:0001 at 187E4C..187EEA; 189190/189199 converge at 189453, table 26E2B8, report 02. Battery handler F99B0 dispatches slot A0 to 193CD0. 193D0E..193DAF builds `02 12 01` padded to 62, CRC FFFF, right shift with 8005 on low bit, big-endian `71 12`. F99D8..F9B71 consumes status at 4 after `02 12 01 00`; BC is charging without level and FF unavailable. Accept 1–100 only. Boot controller IDs can share this PID: require exact normal name, GTAI rev 0100, MI_03 Col02 02/64 in/out, no Feature and only the matching Col01 consumer sibling (3/0). No alternate controller query.

## 2026-12-14 Issue follow-up

本节对应 [12 月 14 日反馈草稿与判据](research/issue-replies-2026-12-14.md)。以下六项均为 **C 级待实机验证**。上游样本仅用于离线复核。本轮没有调用真实 HID，未执行厂商程序或脚本。所有长度含报告编号，下标从 0 起，字节用十六进制，未列出的请求尾部全部补零。仅提取协议事实，许可见 [THIRD_PARTY_NOTICES](../THIRD_PARTY_NOTICES.md)。

### 三个新增接收器

`driver_queries` 与写入保护共同核对物理 USB 父设备、完整产品名、Windows 接口和集合、用途以及逐报告长度。单个目标集合须无 Feature，输入、输出各只有指定 ID，未证明或冲突时不发送。绑定后只放行一次完整查询，禁止第二条命令、短写重试和灯控等其他用途。

**#2936　VGN Dragonfly King，372E:10AD。** 产品串 `VGN Dragonfly King`，MI02 Col04，FF10:0010，双向 20/64。发 `20 11 00 28 01 00 01 00 08`。仅接收 64 字节、ID 20、[8] 为 08 且 [17] 为 1–100 的状态。网页把 [16] 的位用于连接状态，不据此标充电。未扩到 10AC、其他蜻蜓或相邻编号。

- [battery-hub/battery-hub @ 380f3ff5，src/main/hid/drivers/table.js L568–572](https://github.com/battery-hub/battery-hub/blob/380f3ff50d93180f4c17914bd7cb6097de326c77/src/main/hid/drivers/table.js#L568-L572) 给出帧和百分比。[L1948–1952](https://github.com/battery-hub/battery-hub/blob/380f3ff50d93180f4c17914bd7cb6097de326c77/src/main/hid/drivers/table.js#L1948-L1952) 列接收器和用途。
- [s0ng1v/Octans @ 498c9ba7，engine/prototable.h L1758–1760](https://github.com/s0ng1v/Octans/blob/498c9ba7b75b4e161818599ae7f31ebab4475171/engine/prototable.h#L1758-L1760) 及 [engine/family_request.c L4783–4793](https://github.com/s0ng1v/Octans/blob/498c9ba7b75b4e161818599ae7f31ebab4475171/engine/family_request.c#L4783-L4793)、[L10449–10452](https://github.com/s0ng1v/Octans/blob/498c9ba7b75b4e161818599ae7f31ebab4475171/engine/family_request.c#L10449-L10452) 互证 MI、命令及电量位置。
- [VGN HUB index-t0bwHwFj.js](https://hub.vgnlab.com/assets/index-t0bwHwFj.js) 的 SHA-256 为 `20af45603250c8dc88dda6d1e28ce5ffffdc8871047a7e70340106dd00acdb04`。第 2 行附近可按解码后全文字符位置 2465814、3572713、3580478、3586209、3588200 查到设备表、状态字段、GetUserMouseConfig、切片与发送封装。

**#2961　HECATE G2 MAX 无线版，35BB:A239。** 产品串 `HECATE G2 MAX无线版`，MI03 Col02，FF02:0002，双向 D0/64。诊断中的单 ID 数组没有数据位计数。普通描述符证明不足时，仅对此端点的 0100 固件在内存核实双向 HidP 初始化、每方向唯一 D0 和各自 64 字节上限。Col03 的 ED 不参与。用现有 HECATE 状态构造器发 `D0 35 BB 01 00`，只认 `D0 35 BB 03|04 00 01`、[6] 为 1–100。负载 04 时 [7] 仅限 0/1/2，其中 1 表示充电。负载 03 时充电未知。不发命令 01，不唤醒，不查询 LED，不借用有线 A238。

- [Octans @ 498c9ba7，engine/prototable.h L2307–2309](https://github.com/s0ng1v/Octans/blob/498c9ba7b75b4e161818599ae7f31ebab4475171/engine/prototable.h#L2307-L2309) 与 [tests/test_engine.c L2804](https://github.com/s0ng1v/Octans/blob/498c9ba7b75b4e161818599ae7f31ebab4475171/tests/test_engine.c#L2804) 对应 A239。见 [engine/family_request.c L3460–3468](https://github.com/s0ng1v/Octans/blob/498c9ba7b75b4e161818599ae7f31ebab4475171/engine/family_request.c#L3460-L3468)、[L3477–3503](https://github.com/s0ng1v/Octans/blob/498c9ba7b75b4e161818599ae7f31ebab4475171/engine/family_request.c#L3477-L3503)、[L3781–3798](https://github.com/s0ng1v/Octans/blob/498c9ba7b75b4e161818599ae7f31ebab4475171/engine/family_request.c#L3781-L3798)、[L9701–9731](https://github.com/s0ng1v/Octans/blob/498c9ba7b75b4e161818599ae7f31ebab4475171/engine/family_request.c#L9701-L9731)。[漫步者产品页](https://www.edifier.com/cn/product/product-950.html) 仅用于产品核对，协议依据来自开源实现和本单端点。

**#2578　AKG N9 Hybrid，0ECB:20D9。** 产品串 `AKG N9 Hybrid`，MI03 Col02，FF13:0001，输出 06/62，输入 07/62。同用途 Col04 的长度为 3/0/17，排除。先至多四次读取 07 确认空闲，发 `06 07 80 05 5A 03 00 D6 0C 00`，随后间隔 15 ms 至多读取 12 次 07。按 [1] 指定的有效区拼接 RACE 消息，忽略连续重复片段、缓存尾和确认之前的结果。须先见 `05 5B 03 00 D6 0C 00`，再见 `05 5D 05 00 D6 0C 00 00 <1–100>`。充电未知。无官方 PC 应用不足以排除接收器查询。AKG 美国站返回 403，未绕过访问限制。

- [evren-oct/vigil-watt @ c97adc38，docs/hardware/devices/akg.md L5–21](https://github.com/evren-oct/vigil-watt/blob/c97adc389b60b0e945a62cddacbaaace39887723/docs/hardware/devices/akg.md#L5-L21) 给出 N9 的端点、命令和 50% 样本。[L26–31](https://github.com/evren-oct/vigil-watt/blob/c97adc389b60b0e945a62cddacbaaace39887723/docs/hardware/devices/akg.md#L26-L31) 明确缓存与确认边界。
- [MoFeng2223/BrimDeck @ ab230702，src/BrimDeck.Core/Brands/AirohaRace.cs L3–23](https://github.com/MoFeng2223/BrimDeck/blob/ab23070250955c2282cf473e4fb6257d8b13561e/src/BrimDeck.Core/Brands/AirohaRace.cs#L3-L23)、[L30–69](https://github.com/MoFeng2223/BrimDeck/blob/ab23070250955c2282cf473e4fb6257d8b13561e/src/BrimDeck.Core/Brands/AirohaRace.cs#L30-L69) 与 [Octans @ 498c9ba7，engine/prototable.h L2627–2629](https://github.com/s0ng1v/Octans/blob/498c9ba7b75b4e161818599ae7f31ebab4475171/engine/prototable.h#L2627-L2629)、[engine/family_request.c L4931–4957](https://github.com/s0ng1v/Octans/blob/498c9ba7b75b4e161818599ae7f31ebab4475171/engine/family_request.c#L4931-L4957)、[L10167–10176](https://github.com/s0ng1v/Octans/blob/498c9ba7b75b4e161818599ae7f31ebab4475171/engine/family_request.c#L10167-L10176) 互证地址、长度及控制读取。

### 三个已有读取器的修正

**#2904　Ninjutso Sora V2，1915:AE1C 接收器与 1915:AE11 有线。** 原反馈为 AE1C，补充为 AE11，用户已更正为官方可读。仅限同名产品、MI01 Col04 FFA0:0001、输入输出均 0，且有逐 ID 证据证明 Feature 04/704 与 05/32。诊断只记录了最大 704 和两条数据位摘要，不能直接推导 05 的完整长度，现场仍可能因缺证跳过。仅发送 32 字节 `05 15 00 00 01`，15 ms 后读取 05/32。核对前两个字节，取 [9] 电量、[10] 充电、[11] 满电、[12] 在线。无线须在线，有线允许在线位为 0。仅满电标记明确且电量为 0 或 100 才按满电处理。短写或无效回复停止，不再读配置块。AE12–AE16 和 AE8A/AE8C 保持既有路径。

- [ferloom/Wireless-Device-Battery-Monitor @ 2137a340，src/drivers/ninjutso.rs L1–69](https://github.com/ferloom/Wireless-Device-Battery-Monitor/blob/2137a340ff11eed3028332d1a55cd2fdfa0ade3e/src/drivers/ninjutso.rs#L1-L69)、[L251–273](https://github.com/ferloom/Wireless-Device-Battery-Monitor/blob/2137a340ff11eed3028332d1a55cd2fdfa0ade3e/src/drivers/ninjutso.rs#L251-L273)、[L319–339](https://github.com/ferloom/Wireless-Device-Battery-Monitor/blob/2137a340ff11eed3028332d1a55cd2fdfa0ade3e/src/drivers/ninjutso.rs#L319-L339) 确认两种连接、状态位、长度与间隔。
- [yunluoxincheng/Wireless-Battery-Center @ 1e17372a，src/drivers/ninjutso.cpp L60–86](https://github.com/yunluoxincheng/Wireless-Battery-Center/blob/1e17372a8f29ea6e63005c5d094d8cb81a32419a/src/drivers/ninjutso.cpp#L60-L86)、[tests/ninjutso_cable_test.cpp L124–128](https://github.com/yunluoxincheng/Wireless-Battery-Center/blob/1e17372a8f29ea6e63005c5d094d8cb81a32419a/tests/ninjutso_cable_test.cpp#L124-L128) 给出有线 76% 样本。[NinjaForce C3Dp1aN3.js](https://www.ninjaforce.co/_nuxt/C3Dp1aN3.js) 的 SHA-256 为 `ad347bec6d7bf993307771a54a39d50bbafb0240eb986a6f625fbfa68a57a74c`，字符位置 6648、8367 附近的在线检查另有 [7]=04 的变体。本实现未采用该变体。

**#2963　迈从 V7 Pro，3837:101D。** 限 `MCHOSE V7 Pro`、单一物理父设备、唯一 MI02 FF01:0001、双向 4D/64。保留原 0900 查询 `4D 01 01 00 00 09 00 00 08` 及忙帧策略。只新增一种满电回复，要求 flags=01、负载长度 10、[6:8] 为零、鼠标端 3837:403E、[18:21] 为 `01 02 64`、[2:24] 的 XOR 等于 [24]、尾部全零。计为 100% 且未充电。其他状态 02 仍拒绝。原反馈只记载无有效应答，无法认定现场就是满电。

- [sdparklab/Voltide @ 79df80ba，src/Providers/MchoseV7ProMouseProvider.cs L181–247](https://github.com/sdparklab/Voltide/blob/79df80ba7596a2dc75dce326404c5d7cb5e83d30/src/Providers/MchoseV7ProMouseProvider.cs#L181-L247) 与 [#64 的满电样本](https://github.com/sdparklab/Voltide/pull/64) 对应。离线复算 XOR 为 5D。#64 正文请求长度字节与构造器不一致，采用现有实现与 L193–202 一致的 00。回复的负载长度为 10。
- [迈从 M HUB main-BJ5gWLeC.js](https://www.mchose.com.cn/assets/main-BJ5gWLeC.js) 的 SHA-256 为 `3338ecadb4c8b976876b224df313b3209dafcb0d42c99f7a6c1e7ce2d3fbbbc3`。字符位置 3811166 附近的型号表对应十进制 16446 和 4125，2706823 附近可核对用途页。未引入升级引导、其他查询或 DPI 权限。

**#2152　狼蛛 SC580SE 无线，248D:5B5F。** 限 `XC TECH` / `Wireless-Receiver`、MI01 Col04 FF00:0001、0/0/33、唯一 Feature 0C/33。仅 0212 这版无线接收器对 `0C 01 20 00 <序号>` 启用 1–255 循环序号，其余 28 字节为零。每轮只发一次，每 20 ms 读一次，至多三次。回包须完整，前 8 字节为 `0C 01 20 00 <本轮序号> 01 10 00`，仅既有 M057/M137，且 [21] 在线。对 M057 的充电占位 100% 只报告充电，拒绝满电标记与电量冲突。5B5E 有线保留原命令。此次没有为同机 AL87 Pro 启用任何新读取。

- [youmikk/X-Battery @ 6477cead，src/backends/aula_sc580se.rs L9–25](https://github.com/youmikk/X-Battery/blob/6477cead2ee0bd44541103636f8b7973bb9ef108/src/backends/aula_sc580se.rs#L9-L25)、[L55–77](https://github.com/youmikk/X-Battery/blob/6477cead2ee0bd44541103636f8b7973bb9ef108/src/backends/aula_sc580se.rs#L55-L77)、[L141–165](https://github.com/youmikk/X-Battery/blob/6477cead2ee0bd44541103636f8b7973bb9ef108/src/backends/aula_sc580se.rs#L141-L165)、[L198–203](https://github.com/youmikk/X-Battery/blob/6477cead2ee0bd44541103636f8b7973bb9ef108/src/backends/aula_sc580se.rs#L198-L203) 对应查询、在线位和实测样本。[ferloom #1124](https://github.com/ferloom/Wireless-Device-Battery-Monitor/issues/1124) 明确同版本、接口、递增序号和 M057 的 76% 帧。[狼蛛官网下载目录](https://www.aulacn.com/index/index/driverdownload.html) 第 1482 行条目 218 区分 SC580SE 与条目 323 SC580，未下载或运行程序。

本轮亦复核了 #2959 的 [vigil-watt @ c97adc38，docs/hardware/brands/inphic.md L30–69](https://github.com/evren-oct/vigil-watt/blob/c97adc389b60b0e945a62cddacbaaace39887723/docs/hardware/brands/inphic.md#L30-L69) 和 [SC360 公开样本 L24–47](https://github.com/user-attachments/files/35653610/issue-aula-sc360.md)。现有 248A 方案已按轮递增序号。样本型号字符串的文字释义与十六进制不符，插线时的 100% 也不能证明满电，保留中性名称，未加命令。

## 2026-12-15 读取失败复核

以下三项均为 **C 级待实机验证**，只调整已有读取器的报告编号或读取窗口，不新增写入命令。

**#3110/#3114　达尔优 EK75 2.4G 接收器，260D:0042。** 两份 beta.2 诊断的 MI_03 000C:0001 只有 65 字节 Feature，没有编号报告，读取器因 0x0A 未证明而未发送。官方 `https://dr.dareu.com/products/0042/0042.json`（SHA-256 `e667942b5add9f220bc88ff7614c7d7bc7e019592202843898527805608f458f`）为 `USB 2.4G Receiver`、`Type=2`、`FwType=0`，与已实机验证的 `0037.json`（`e8ce18c1757be0e16f5754292ad3548eb1650f8faab05a0deceb206e790da30e`）相同；`js/device.js` 的 `HidUsbDeviceBase` 对 FwType 0 使用 `ReportId=0`（蓝牙为 7）。改为 MI_03、无编号 Feature 0x00、槽位 0x10，请求仍为 `00 10 03 07 80`。#3114 的 `260D:0045` 是 EK75 键盘蓝牙链路（`0045.json` `FwType=0`，Col07 推定报告 07），蓝牙电量已由系统读取，本轮不接入。

**#2578　AKG N9 Hybrid，0ECB:20D9。** beta.2 仍为 `No valid battery response`。上游 vigil-watt `docs/hardware/devices/akg.md` 第 2–3 节的实机日志显示首次认领需 13 个非空片段才读到 `len=0`，并在窗口内重试空读和其他报告编号。原实现只等 4 次空闲、查询后读 12 次，任何空读即结束。现改为发送前最多 20 次、查询后最多 60 次（间隔 50 ms），空读或其他编号继续等待，格式错误仍立即停止，长度 0 重置重复片段比较。仍只发一次查询。

**#3105　HECATE G2 MAX 无线版，35BB:A239。** 查询已发出但单次 350 ms 读取未得到有效回复。Octans `engine/family_request.c` L9701–9731 在一次 `D0 35 BB 01 00` 后最多读 6 个 220 ms 输入报告并跳过无法解析的帧，现有 `hecate_g5max` 读取器同样跳过无关帧。现对 A239 采用相同的 6 次读取，只接受 `D0 35 BB .. 00` 状态帧，第一帧状态决定结果；离线状态不产生读数，不重发。

**#3132/#3004　戴灵 G4，3654:4255。** beta.2 已发出 `00 55 65 01` 但单次 350 ms 读取未得到有效帧。MouseDock @ 16ae4a9e `src/MouseDock/Services/Detection/HeadsetExpansion.Dailing.cs` 以 2000 ms 预算调用 `ExpansionTransport.cs` 的 `Exchange`/`Wait`（L94–113、L128–134）：发送一次后按 50 ms 读取、最多 128 个报告，跳过空读、与请求相同的回显和不匹配 `55 65` 的帧。现对 G4 采用同样窗口，第一帧 `55 65` 决定结果，状态非 2/3/4 不产生读数，不重发。

**#2969/#2991/#2974　HS6209 接收器鼠标，32C2:0066/0064、1EA7:0066/0064。** 原家族规格先监听心跳 `B5 67`、再发 `B5 05` 寄存器转储，两者取的字节都是连接标志：[battery-hub @ 679d47d1，src/main/hid/drivers/hs6209.js L1–52](https://github.com/battery-hub/battery-hub/blob/679d47d18217f5e9306f1ff5043fd5089b1f4ce3/src/main/hid/drivers/hs6209.js#L1-L52) 与 [ferloom/Wireless-Device-Battery-Monitor @ 48fbc822，src/drivers/raigor.rs L1–18](https://github.com/ferloom/Wireless-Device-Battery-Monitor/blob/48fbc8227766be839d123e6642cb097c55afd9c1/src/drivers/raigor.rs#L1-L18) 均指出其在空电到满电间恒为 `0x40`（连接）或 `0x00`（关机）。寄存器转储共 64 帧，0x94 块排在第 38 帧，原 16 次读取上限也读不到，故三份反馈均为 `reads exhausted`。改为只读状态命令 `B5 01 00 00 00 00 00 00`，回复 `B5 01 <flags> <电量>`，电量取 [3] 并按 battery-hub 屏蔽最高位（1–100）。实机来源：[minghao680/mouse-battery-tray @ c94144bd，MouseBatteryTray.cs L717–739](https://github.com/minghao680/mouse-battery-tray/blob/c94144bdc24bfcabb01badbbcabcf36b30ecdfa3/MouseBatteryTray.cs#L717-L739)（1EA7:0064，用 `HidD_SetOutputReport` 发送）与 [ksanjeev284/acer-popgo-companion @ 6a68a8d5，mouse_device.py L251–261](https://github.com/ksanjeev284/acer-popgo-companion/blob/6a68a8d59cc68d70d33c198f4a503b6397183e6e/mouse_device.py#L251-L261)、[docs/PROTOCOL_MAP.md L53](https://github.com/ksanjeev284/acer-popgo-companion/blob/6a68a8d59cc68d70d33c198f4a503b6397183e6e/docs/PROTOCOL_MAP.md#L53)（32C2:0066，普通写入）。新增描述符相同的 `32C2:0064`（#2991，FFB5:0001 i/o:B5=8）。不含键盘 `32C2:0018`。家族规格没有 `HidD_SetOutputReport` 传输，`1EA7:0064` 若只接受该方式仍会无回复，待反馈后再议。无充电位，电量可能长时间不变（PopGo 说明）。

**#2858　容源 2.4G 接收器，3151:4017 等。** 诊断为 `rongyuan: rejected`。[BrimDeck @ 8a7ba429，RongyuanStatus.cs L90–103](https://github.com/MoFeng2223/BrimDeck/blob/8a7ba42969811cd3b396adb8bfaf60811fc19aa7/src/BrimDeck.Core/Brands/RongyuanStatus.cs#L90-L103) 指出 gen2/yc3121 接收器（含 3151:4017、5006）校验第 8 字节并忽略不带校验和的 F7，对共享接收器列表在裸 F7 之后追加 `00 F7 00 00 00 00 00 00 08`（`0xFF-0xF7`）。家族规格追加同一回复布局的 `status-sum` 读取，仅在前一步无回复或被拒时发送，得到读数或休眠即停止。BrimDeck 唯一排除的 `3151:5007` 不在本家族列表中。

**#2879　MADLIONS MAD G 1K 接收器，373B:100F。** 产品串 `MAG 1K DONGLE-PAW`，MI_02 FF10:0001，Feature 00/9、Input 00/65，与 `atk_holtek` 完全相同。[ferloom @ 48fbc822，src/drivers/mad_g.rs L1–21](https://github.com/ferloom/Wireless-Device-Battery-Monitor/blob/48fbc8227766be839d123e6642cb097c55afd9c1/src/drivers/mad_g.rs#L1-L21) 对 100D/100F/1010 使用同一 `00 82` GetConfigData：`82 .. [8]=电量低 7 位、最高位充电，[9]=链接`。仅接入有诊断的 100F，并加入 pulsar 的 ATK 专用排除表。

**#3088　Glorious Model O Wireless，258A:2022。** MI_02 FFFF:0000 唯一无编号 65 字节 Feature。[BrimDeck Glorious.cs](https://github.com/MoFeng2223/BrimDeck/blob/8a7ba42969811cd3b396adb8bfaf60811fc19aa7/src/BrimDeck.Core/Brands/Glorious.cs) 与 MouseShapes.cs L22–28：发 `00 00 00 02 02 00 83`，约 100 ms 后读回，`[1]=A1`、`[5]=00`、`[6]=83` 时 `[8]` 为电量、`[7]=1` 充电，`[1]=A4` 为休眠；HaloBattery 在 2022 接收器上实测。新家族 `glorious_model_o_wireless` 限定产品串 `Model O Wireless` 与接口 2。

**#3004　VGN V98Pro V3 有线，258A:024E。** MI_01 Col09 FF02:0001 仅 Feature 09/520；同接口 Col04 FF02:0001 只有 Input 04，无法证明而不会被选中。[BrimDeck Bytech916.cs L1–45](https://github.com/MoFeng2223/BrimDeck/blob/8a7ba42969811cd3b396adb8bfaf60811fc19aa7/src/BrimDeck.Core/Brands/Bytech916.cs#L1-L45) 在该型号线缆上实测 `09 87 00 00 01 00 02 00 64 11`（100%，充电）。新家族 `vgn_v98pro_v3_wired`：[8] 电量，[9] 高半字节为 1 表示充电。早先"有线排除"的记录以此为准更新。

**#3123　维咖 NUT21，0C45:FEFA。** 产品串 `NUT21 2.4G Wireless`，MI_03 FF60:0061 双向无编号 65 字节，与已实机验证的 FEF9 NUT75 相同。[BrimDeck SonixQuery.cs L62–82](https://github.com/MoFeng2223/BrimDeck/blob/8a7ba42969811cd3b396adb8bfaf60811fc19aa7/src/BrimDeck.Core/Brands/SonixQuery.cs#L62-L82) 将 FEFA 列入同一批厂商接收器（未实测；ferloom `sonix.rs` L176 引自 BrimDeck，非独立来源）。仅接受该精确产品串，沿用 `00 AA 10 30 00 00 00 01` 只读查询。

### 2026-12-15 第二轮（PR #3190 待决项）

- **达尔优 EK75 `260D:0042` 实机门禁回放**：#3110/#3114 的 MI_03 行为 `{"mi":"03","up":"000C","u":"0001","len":[0,0,65]}`，没有 `rep`（HidP 无 Feature 值/按钮能力），beta.2 诊断为 `dareu_hs | unavailable | feature 65B collection not proven: nothing sent`。`byte_report_sizes` 在无能力时返回 None，hidapi 0.15 在 Windows 上由能力重建描述符，也给不出 Feature 长度，所以 `feature_report_sizes` 保持 None。`providers/dareu_hs.py` 仅对 0042 放宽：报告 0、`feature_report_length == 65`、sizes 为 None/{}、同一物理父设备下唯一的 MI_03 `000C:0001` 候选。其他 PID（含实机验证的 0037/1131）不变。
- **EVO75s `19F5:8F17`（#3131）**：MI_01 `0001:0000` `len [65,65,0]`、`i:00=65/2`、`o:00=65/2`，与 #2680 用户实机读通的 RK K99 `19F5:8F0B` 相同。`nuphy_io` 新增 PID，并以 `PRODUCT_GATES` 要求产品串精确为 `EVO75s 2.4G`。
- **HECATE G5 Max `ED 01` 唤醒（#2850/#2886）**：
  - (a) 来源：battery-hub `679d47d` `src/main/hid/drivers/table.js` L425-452、L1425-1438（HECATE 1.2.0 `Connecter_G5Max`，耳机出现时在 LED 集合发 `ED 01`，200 ms 后查询；该项目只在无回复时发送，且 5 分钟一次，`tabled.js` L149-165），以及测试 `test/recheck-1201.test.js` L34-58；ferloom `48fbc82` `src/drivers/hecate.rs` L33-60（每次插入只唤醒一次，注释称“captured from the app and checked on the headset”，其 #386）；Octans `a71ed0c` `engine/family_request.c` L3503-3508（`build_hecate_led_init`）、L8579-8680（每次插入只发一次，限 `mi_03&col04`、FF02:0002、64B）。本项目 #2886 用户在 1.4.3 源码构建上实测：Col03 静默，Col04 发 `ED 01` 后 `D0 35 BB 01 00` 立即回 `D0 35 BB 0A 00 01 44 00`（68%），可复现。
  - (b) 性质：这是官方应用在耳机出现时自己发送的 LED 集合初始化帧，不改设置、不配对、不涉及固件；已知副作用是每次轮询都发会引起电流声（battery-hub #929，本项目 c06d119 因此移除）。
  - (c) 可复用机制：本仓库 families 的 `prelude`（仅在回复 asleep 时发、120 s 冷却），以及上述三个上游的“仅静默时、限频”做法。
  - 实现：仅 `35BB:A00B` + 产品串 `HECATE G5 Max无线版`，`0xD0` 查询完全无帧时，在 interface 3、路径含 `mi_03&col04`、FF02:0002 且输入输出均证明为报告 0xED/64B 的唯一集合发一次 64 字节 `ED 01 00..`，等待 250 ms 重查一次；每个物理接收器至少间隔 300 s；诊断记录发送、冷却跳过与是否回复。`hid_guard` 只放行精确的 64 字节 `ED 01` 加全零。
- **XIBERIA K03S `10D6:4801`**：停用原因见 82e37ba（2026-12-13）与 `compatibility.json` `xiberia_actions_10d6_4801_observed`：官方 XIBERIA X HUB V0.3.1.13 只绑定 VID 36F9；1.4.3 测试期累计 46 次无读数（13 次 reads exhausted），无确认回包。#2864（1.4.3）健康表显示 `XIBERIA K03S | headset | families | 56% | 当前读数：是`，同一份诊断的 `xiberia_actions_4801: reads exhausted` 为累计计数。现仅恢复产品串 `XIBERIA K03S` 一行，读取组与 1.4.3 完全相同（`55 65 00 00`、`55 65 01`、`55 10 01` + `55 AA 55 AA 55` 预热）；K02BS/WG500S/S21GS/K01S 仍为 D 级零发送。
- **`1EA7:0064` 控制传输回退（#2974）**：mouse-battery-tray `c94144b` README.md:54 写明该接收器忽略中断 OUT 的 `WriteFile`，必须用 `HidD_SetOutputReport`（MouseBatteryTray.cs:717-739：先挂读，再发 `B5 01`）；battery-hub `679d47d` `hs6209.js` 在普通写入无回复后才这样做。families 新增读取选项 `controlFallback`（只用于无 gate/prelude 的 output 读取，须列出本族设备 VID:PID），普通写入 silent 后由 `GuardedHidDevice.set_output_report` 经同一写入校验与写入预算发送同一帧（`engine/hid_control.py`，第二个只写句柄），再在原句柄上读取。只有 `1EA7:0064` 启用。

### 2026-12-17 beta.3 实机反馈修正（`3837:100C`）

- **#3302 / #3315　迈从 `3837:100C`（`A5 ultra` / `MCHOSE A5 V2 Ultra`）**：依据官方 M HUB `main-DCRwBIvm.js`（同时映射 `"MCHOSE A5 V2 Ultra"` 与 `"A5 ultra"` 至同款 RealTek Feature `0x11 0x06` 通道）与 `#1186` 实机抓包（RealTek 固件回包 `pay[0:2]=0x0001`）：① `topology.py`、`providers/mchose.py` 与 `server.py` 对 `3837:100C` 精确白名单同时放行 `"MCHOSE A5 V2 Ultra"` 与 `"A5 ultra"`（仍要求原生 `pnp:usb` 父节点、兄弟接口产品名一致、唯一 `FF01:0001` 及 Proven Feature `0x11` 门控）；② `_read_a5v2` 与 `parse_a5v2` 接受 `(0x3837, 0x5253, 0x41E4, 0x0001)` 应答头，并同时接受 `caps.feature` 最大缓冲长度（`65`）与报告 `0x11` 声明长度（`21`），解决 `#3302` 名称拒收与 `#3315` `A5V2 no_stable_reply`。保持 C 级待实机验证，仍不向 V2 接收器发送 `0x12 0x67` / `0x12 0x57` DPI 配置帧。

### 2026-12-18 beta.3 实机反馈与开源协同修正（`#3358` / `#3343` / `#3360` / PR `#3361`）

- **#3358　VGN `Dragonfly 3 Master+`（`391D:1A05` 与有线孪生 `391D:1005`）电压曲线修正**：用户实机对比 VGN HUB 显示 `73%` 而 MyFinder 显示 `55%`。核对官方 VGN HUB `vgnhub/index-t0bwHwFj.js`（`vgn-y2` 系列）确认当回包携带 `2500..4500 mV` 有效毫伏值时，官方驱动通过 21 点分段曲线 `Ki`/`ji(mv, charging)` 换算百分比而非直接使用原始 `byte[6]`；仅针对 `(0x391D, 0x1A05)` 与 `(0x391D, 0x1005)` 应用 `vgn_y2_voltage_percent`，不改变 `parse_fb49_power` 及其他型号行为，保持 C 级待实机复测。
- **#3343　游狼 `33E4:3854`（`G-Wolves Receiver RS`）CompX 17B 通道与多接收器隔离**：实机诊断显示新固件批次 `33E4:3854` 仅暴露 `MI_01 FF02:0002`（`i/o:08=17`），无 `65B Feature` 集合；且同机多插两只 `33E4:3854` 时不能共用单一 `gwolves` 键。现于 `topology.py` 补充 `33E4:3854 FF02:0002` 描述符回退，`hid_guard.py` 为 `gwolves` 增设 `write_validator` 仅放行精确 17B 查询 `08 04 ... 49`，`gwolves.py` 在无 65B Feature 时按 `physical_id` 分组校验 `pick_strict_report8` 后独立读取并灰显保留，保持 C 级待实机验证。
- **#3360　Sony DualSense / Edge（`054C:0CE6` / `054C:0DF2`）蓝牙只读 Feature `0x05` 触发 `0x31`**：Windows 蓝牙模式下若未读取一次只读校准 Feature `0x05`（`41B`），手柄默认仅上发不含电量的 `0x01` 基本报告；在保持 `"sony_gamepad"` 只读被动（`write` / `send_feature_report` 硬禁用）的前提下，仅当蓝牙 DualSense 首轮未见有效 `0x31` 时调用一次只读 `get_feature_report(0x05, 41)` 再读 `0x31`，USB 与 DualShock 4 零 Feature 行为不变。
- **PR #3361　索尼 INZONE H9/H7（`054C:0E53`）串口 HCI 修正（致谢 `@2974531402`）**：按 `janit88/InZoneH9Tray`、`s0ng1v/Octans`、`ferloom/Wireless-Device-Battery-Monitor` 将只读 HCI GET 修正为 `0x21/0x01`（链路）→ `0x41/0x02`（状态初始化）→ `0x41/0x04`（电量 + txn 2 重试 + `14 04 A0` 主动通知），置位 DTR/RTS；修正 PR 原实现中“115200 链路已答复但电量未答复也错切 `460800`”的问题，仅在链路查询本身无应答时回退 `460800`。

### 2026-12-18 存量与新进反馈修正（`#3370` / `#3351` / `#3355`）

- **#3370　达尔优 `260D:1114`（`TM265Dongle` CompX 2.4G 鼠标接收器）**：官网配置 `https://dr.dareu.com/products/1114/1114.json`（SHA-256 `aa253133d113f38824c5e6c75b5ef7b37b517af515a9fa25a982298a9b281e9e`）证实 `PID=1114`、`Model=TM265Dongle`、`ProductName="2.4G Receiver"`、`Type=2`、`FwType=2`，与已支持 `260D:1156`（`TM265D`、`FwType=2`）一致；实机诊断 `260D:1114` `"2.4G Wireless Receiver"`（`Compx`，`MI_01 Col05 FF02:0002` `i/o:08=17`）完全吻合。已收入 `dareu_jm_24g.json` 与 `families._RECEIVER_PARENTS`，保持 C 级待实机验证。
- **#3351　HyperX Cloud II Wireless Kingston（`0951:1718`）预读与控制传输回退**：依据 `Sapd/HeadsetControl` `lib/devices/hyperx_cloud_2_wireless_kingston.hpp`（SHA-256 `6cd213659feabab529d6920e50842af7653d03e15df7585c6f2e6fbb64103b22`）`prepareDevice()` 与 `#3351` 实机报错 `Flight S battery write short/failed; no retry`，在 `hyperx_flight_s.py` 仅针对 `0x1718` 于写入前执行一次只读 `get_input_report(0x06)` 预读，并在中断 `write()` 失败时回退一次受 `hid_guard` 校验的 `set_output_report()`（`HidD_SetOutputReport`）；`0x16EA` 行为不变，保持 C 级待实机验证。
- **#3355　漫步者 HECATE G5 无线版（`35BB:A008`）负向取证归档**：`#3355` 贡献者 `@chongleung0311-lab` 补齐 122B 报告描述符、`FF02`/`0xED` 全指令扫描及连通/未连通 `USBPcap` A/B 抓包，证实官方 `HecateGamingCenter 0.0.2` 无电量页且零访问接收器、固件未向主机暴露电量；已同步更新 `engine/research/families-2026-11.md` 状态为 `已取证不支持`。

### 2026-12-18 12 月 17 日存量同家族接入（`#3326` / `#3334` / `#3328`）

- **#3326　VGN Siren V2（`391D:0003` `"VGN Siren V2"`）**：实机诊断暴露 `MI_03 008C:0001`（`i:02=13/13`, `o:02=65/65`），同 `391D:0010` 完全一致。已接入 `vgn_siren_v2.py` 与 `topology.py` 并按 `pid_{pid:04x}` 校验物理父节点，保持 C 级待实机验证。
- **#3334　iKF-V11 Turbo（`38B1:341A` `"iKF-V11 Turbo"`）**：实机诊断暴露 `MI_03 FF00:0001`（`o:02=64/64`, `i:03=64/64`）与独立 `FF02:0002`（不打开），与 `38B1:3419`/`3412` iKF LinkCodec 完全一致。已接入 `ikf_headset.py`，保持 C 级待实机验证。
- **#3328　黑鲨星闪鼠标（`369B:0304` `"BlackShark Mouse 2.4G"`，`ITON Corp.`）**：实机诊断暴露 `MI_01 Col04 FFA0:0002`（`i:A1=64/2`, `o:A0=64/2`），与 `machenike_iton.py` 的 `369B:0043/0044/0054`（`FFA0:0002`, `A0 50` -> `A1 50` TLV）完全一致。已接入 `machenike_iton.py`，保持 C 级待实机验证。

### 2026-12-18 ROG 月刃 2 RGB（OMNI）及 ASUS / OMNI DPI 扩展与负向取证（`#3108` / `#3379`）

- **ASUS `MI_00` 与 `asus_omni` 板载 DPI 档位读取/切换（`#3108` / `#627`，`engine/providers/asus.py` + `asus_omni.py` + `hid_guard.py` + `server.py`，Grade C）**：
  - 核对本地 G-Helper 证据（`.ai/evidence/g-helper/0bda6b55317f/app/Peripherals/Mouse/AsusMouse.cs`、`PeripheralsProvider.cs` 与 `Models/*.cs`）：
    1. 修正 `asus.py` `_dpi_state()` 中长期隐藏的 DPI 步进编码公式偏差：G-Helper `ParseDPI()` 与 `GetUpdateDPIPacket()` 实际为 `raw * DPIIncrements() + DPIIncrements()`（`raw * step + step`），而非 `raw * step + min_dpi`（此前仅 `Harpe Ace Aim Lab` 的 `min_dpi == step == 50` 掩盖了差异）。
    2. 按 G-Helper 支持 `CanChangeDPIProfile() == true` 的型号将 `ASUS_DPI_MODELS` 从 2 个 PID 扩充至 25 个 PID / 15 款非早期 ROG / TUF 鼠标，补充有线端 `0x1C0C`（`ROG Keris II Origin`）、`0x1D4C`（`ROG Keris II Origin KJP`）、`0x1B63`（`ROG Harpe Ace Mini`）、`0x1B67`（`ROG Harpe Ace Extreme`），并依据 `CanChangeDPICount()`（`r_prof[m_prof + 18]`，`2..max_stages`）支持动态活跃档位数；早期 25%-step 型号（`Chakram` / `Keris Wireless` / `Pugio II` / `Strix Impact II Wireless`）保持仅读电量。
    3. `asus_omni.py` 在 `Col03` 电量查询成功且同接收器存在经 `01/64` 双向证明的 `MI_02&Col01` 集合时，发送 `01 A0` 查询 `PeripheralsProvider.MouseFromOmniPid` 列明的 12 个配对鼠标 PID（9 款型号，含 `#3108` `0x1C0E` ROG 月刃 2 RGB / `Keris II Origin`），命中时将卡片名称细化为具体型号，并在开启 `readDpi` 时从 `Col03` 读取 `03 12 00` / `03 12 04` 档位（切换仅写 `03 51 31 09 00 <1..n>`，不写闪存、不修改档位数值）；无 `Col01` `01/64` 证明时不发 `01 A0`。
    4. 在 `hid_guard.py` 中为 `asus`（65B）与 `asus_omni`（64B）新增精确命令白名单与只读/显式用户操控分层约束，禁止一切 Booster、配对写及档位/闪存覆写命令，并在 `asus.py` 与 `asus_omni.py` 对 `written <= 0` 强制区分 `dpi_write_failed (outcomeUnknown=False)` 与部分写入 `dpi_readback_unconfirmed (outcomeUnknown=True)`。
- **#3379　`AUSDOM A87 2.4G`（`19F5:8F0D`）负向观测归档**：用户实测插线充电时状态字节由 `0x64` 跃迁至 `0xE4`（最高位充电 bit 已置位），但 20 小时 / 31 次轮询期间百分比读数始终停留在 `100`；目前无内置/在线规则或硬件抓包证实固件真实电量字节位置，暂记入观测档案待抓包证据。

### 2026-12-19 实机验证修复与新设备接入（华为 CD28S / Moon75 2.4G / 小鸡风行者 2）

- **华为星跃鼠标 GT 竞技版 / `HUAWEI Mouse CD28S`（`12D1:10DB`，`engine/topology.py` + `engine/families/builtin/huawei_cd28s.json`，Grade C，用户实机验证）**：
  - 实机 Windows HID 描述符（`12D1:10DB` `ver=0152` `MI_01 Col05` `FFB3:0001`）显示输入/输出报告 `0x05` 均为 `single_id_caps_maximum`（`i:05=64/-`, `o:05=64/2`, `feature=0`），且同接口 `Col08`（`0001:0080` `i:03`）含 `inconsistent_caps`，导致 `_descriptor_fallback` 原始描述符解析失败并触发 `huawei_cd28s: proof unproven`。
  - 在 `topology.py` 声明式证明分支中仅针对 `(0x12D1, 0x10DB, 0xFFB3, 0x0001)`、`interface_number == 1`、`caps.input == caps.output == 64`、`caps.feature == 0`，当普通 caps 与描述符回退仍未证明时，调用内存只读 `_windows_report_id_supported(hid, data, 0x05, 64)` 与 `_exact_caps_maximum(..., initialized_id=0x05)` 核实唯一报告 `0x05` 长度 `64B`（零设备 I/O），实机验证通过。
- **Moon75 2.4G 键盘（`36B0:2003` `"Moon75 2.4G"` 及有线 `36B0:2018`，`engine/providers/pmo_keyboard.py` + `engine/known_ids.py`，Grade C，用户实机验证）**：
  - 依据官方网页驱动 MR HUB（`https://mrhub.rdmctmzt.com/assets/index-D3uuiOjK.js`，SHA-256 `f6ecd70aaa51130509a7b555fd2a73014192979a1bbd634d851b0699e3586299`）与实机 WebHID 控制台抓包，确认 `36B0:2003`（`MI_01 FF60:0061` 无编号 `33B` 双向报告 `{"0": 33}`）采用与 `pmo_keyboard.py` 同源的 RDM91683 RDR 协议：`00 AA 10 00 00 00` 启动通讯（无需强制等待 `0x55` 应答）→ `00 AA 30 00 00 18` 查电量；实机抓包显示接收器对首包 `0x30` 常回复 `frame[7] == 0x0F`（要求先重发 `0x10` 再重发 `0x30`），随后返回 32 字节 `AA 30 00 00 18 00 00 55 64 00 ...`（`byte[8]=100%`, `byte[9]=0` 未充电），且 2.4G 模式不发 `CMD_STOP_COMM`。
  - 在 `pmo_keyboard.py` 中接入 `0x2003`（严格门控 `product_string` 含 `moon75`，同步加入 `known_ids.SHARED_UNINDEXED` 防误触其他 `36B0:2003` 接收器）与 `0x2018`，实现 `0x10(len=0)` 与 `0x0F` 自动重试逻辑并上报充电态，实机验证通过。
- **小鸡 风行者 2 / `GameSir-Cyclone 2`（`3537:0575` / `3537:100B`，`engine/providers/gamesir.py`，Grade C，用户实机验证）**：
  - 实机 `3537:0575`（`"GameSir-Cyclone 2"`，`ver=0116`，`Col03 FFF0:0040` `i:10=64`, `i:12=64`, `o:0F=64`）此前上报 `gamesir: unavailable`。核对 `MoFeng2223/BrimDeck` (`Apache-2.0`, `src/BrimDeck.Core/Brands/GameSir.cs`) 确认 Cyclone 2 / 3 在 `FFF0:0040` 上响应 GameSir Connect 官方心跳 `0F F2 00`，且同集合并发的 `Input 0x10` 高频帧易在旧上限 `MAX_READS=10` 内截断 `Input 0x12`。
  - 将 `MAX_READS` 放宽至 `1000`（仍受 `600ms` 单调时钟窗口约束）并扩大清缓存至 `32` 帧，且对 `0x0575`/`0x100B` 在 `0x0F 0x03` 无应答时自动回退只读心跳 `0x0F 0xF2` 与 `0x0F 0x0B`，实机验证通过。
- **#3241　雷蛇旋风黑鲨 V3 Xbox 版 / `BlackShark V3 Xbox HID`（`1532:0A58`，`engine/families/builtin/razer_blackshark_v3_pro_xbox_rx.json` + `engine/families/__init__.py` + `engine/providers/razer.py`，Grade C 待实机验证）**：
  - 用户 `#3241` Windows 11 实机诊断明确暴露 `MI_05 Col04 FF14:0001` Report `02` 双向 64 字节（`i:02=64/64`, `o:02=64/64`），同 `1532:0A55` 完全一致。
  - 经 `MoFeng2223/BrimDeck`（`Apache-2.0`, `RazerBlackSharkV3.cs`）、`A1mAssist/OpenSynapse`（`AGPL-3.0`, `HEADSET_TRANSPORT_MATRIX.md` & `RazerValkyrieHeadsetProtocol.cs`）与 `Couiz/rztray`（`MIT`, `audio.rs`）三方独立印证：`1532:0A58` 为 `Razer BlackShark V3 for Xbox` Dongle，同属 `AudioValkyrie` 家族，共用 `MI_05 FF14:0001` Report `02` 64B `0x60` 事务 `0x80 0x21` 电量查询帧。
  - 复用 `razer_blackshark_v3_pro_xbox_rx`（200ms 被动监听优先 + `>=60s` 主动查询冷却防无线断连 + Xbox `data[6]` 宽容解析），同步将 `0x0A58` 加入 `_RECEIVER_PARENTS` 与 `razer.py` 跳过元组；不推断充电，保持 C 级待实机验证。
- **#3418　雷蛇旋风黑鲨 V3 / V3 Pro USB 有线（`1532:0576` / `1532:0579`，`engine/families/builtin/razer_blackshark_v3_wired.json` + `razer_blackshark_v3.json` + `engine/providers/families.py`，Grade C 待实机验证）**：
  - 用户 `#3418` 报告 `1532:0576`（`"BlackShark V3 Pro USB HID"`，`MI_05 Col04 FF14:0001` Report `02` 64B）无线连接正常、有线充电时返回 `razer_blackshark_v3: silent`。核对 `OpenSynapse` 与 `BrimDeck`（`RazerBlackSharkV3.cs`）：有线直连查询帧应使用 `transport=0x00`（`XOR 0x47`）而非接收器转发位 `0x80`（`XOR 0xC7`）。
  - 拆分专用规格书 `razer_blackshark_v3_wired.json` 承载 `0576`/`0579`（`razer_blackshark_v3.json` 仅保留接收器 `057A`/`101B`）：依次执行 200ms 被动监听、`transport=0x00 (0x47)` 有线查询、`transport=0x80 (0xC7)` 回退查询，均配 `>=60s` 主动查询冷却并兼容 `XOR 00/02`，保持 C 级待实机验证。

### #3308 Corsair HS80 RGB Wireless (`1B1C:0A6B`)

- **#3308　Corsair HS80 RGB Wireless 接收器（`1B1C:0A6B`，`engine/providers/corsair.py`，Grade C 待实机验证）**：
  - 用户 `#3308` Windows 诊断显示 `CORSAIR HS80 RGB Wireless Gaming Receiver`（`1B1C:0A6B`）暴露 `MI_03 Col04 FF42:0001`（`o:02=64`, `i:01=64`）与只读通知集合 `MI_03 Col05 FF42:0002`（`i:03=64`），且用户确认 iCUE 显示满/中/低/极低 4 档位电量。
  - 上游 `jurkovic-nikola/OpenLinkHub`（`GPL-3.0`，仅核对协议结构、未复制任何代码）`src/devices/devices.go` 中十进制 `2667`（`0x0A6B`）与 `2660`（`0x0A64`, Virtuoso XT）同属 `headsetdongle` Bragi/Slipstream 家族，查询属性 `0x0F`（电量，0.1% 单位）与 `0x10`（充电状态）。
  - 在 `corsair.py` 中将 `0x0A6B` 加入 `BRAGI_PIDS`、`BRAGI_KEYS`（`corsair:hs80-wireless`）、`BRAGI_BARE_PIDS`（64B 裸帧 `02 <route> 02 <prop>`）及 `_routes` 的 `(0x0A3E, 0x0A64, 0x0A6B)`（优先 `0x09`，无回包回退 `0x08`）；不启软件模式，保持 C 级待实机验证。
  - **#4589 补充（`1B1C:0A73`，C 级待实机验证）**：用户 Windows 诊断显示 `CORSAIR HS80 RGB Wireless Gaming Receiver`（`1B1C:0A73`）暴露相同的 `MI_03 Col05 FF42:0001`（`i:01=64/64`, `o:02=64/64`）与只读通知集合 `MI_03 Col06 FF42:0002`（`i:03=64/64`）；已同步纳入 `BRAGI_PIDS`、`BRAGI_KEYS`（`corsair:hs80-wireless`）、`BRAGI_BARE_PIDS` 与 `_routes`。

### #3442 TickType EVO75 (`36B0:3002` / `36B0:30A9`)

- **#3442　TickType EVO75 2.4G 接收器（`36B0:3002` `"EVO75 2.4G"`，显式排除零写入）**：用户实机排查确认 `36B0:3002` 的 `MI_01 FF60:0061`（33B 双向）对 PMO RDR（`0x10`/`0x12`/`0x30`）、MR HUB 91683 与 VIA `0x01`/`0x0102` 全部零回应，`MI_02 FF00:0001`（`0x3F` 64B）仅回固定帧从不上报 `AA D0`，7 个接口 `report id 0..255` 的 `get_feature_report` 全部报错且无 `0006:0002` Battery Strength；同时用户补充拔插重启复测推翻有线 `36B0:30A9` 的 `0x0102` 结论（重启后变为 `ff 01 02` 不存在，非实时电量）。已在 `pmo_keyboard.py` 的 `EXCLUDED_RECEIVER_PRODUCTS` 中显式排除 `36B0:3002` `"EVO75 2.4G"`，避免无谓 `CMD_START_COMM`/`CMD_STOP_COMM` 握手写入。

### MCHOSE K87S wireless (3837:3033) & wired (3837:200E)

**Verification C: pending real-hardware validation (#3354, #3447).**

- **#3354 USBPcap 实机抓包修正旧假设**：用户提供的 `MCHOSE K87S 2.4G 显示电量40% 未充电.zip`（`1,218,022` B，SHA-256 `0ff549dd819529d8053e277a4e4e803f4dbc33f17a2fe92192bb3120dbdcbaf9`，`20,382` 包 / `26.318s`）证实 `3837:3033`（`bcd=0130`）**仅在 `MI_01`（`0001:0000`, `ep=0x02/0x82`, 64B 无编号 Interrupt）上运行 GLW `55/AA` 帧协议**（12/12 帧校验 `byte[3] == sum(byte[4:]) & 0xFF`），`MI_02`（`FF31:0074`）与 `MI_03`（`FF70:0071`）全程 0 流量，直接修正早期 `#2111` / `#2342` / `#2672` 对 `MI_03 FF70:0071` 非 GLW 的误判。注：本次 26.3s 窗口仅录得 M HUB 每 ~5–7s 的 `0xF1`/`0xF2` @ `0x0268` 会话时间戳同步心跳，未录到打开软件瞬间的初次电量查询帧（`cmd 04`/`05`）。
- **官方现网 M HUB Cizhou JS 证据**：`https://www.mchose.com.cn/cizhou/CZ_SHARED_DATA/main.3143c30ccb5015bf69ad.js`（SHA-256 `acdfb7697217010a02899a0ae8297310b6f874d6799c45c9b4fb4e2186116546`）：
  - `@140673`：`3837:3033` `"MCHOSE K87S 2.4G"` 与 `MCHOSE K99 V3 2.4G` 共用完全相同的 RF 固件 `update_K87S_RF.e553557a_d8d9002e3131.bin`、`hidFilters: [{usagePage: 1, usage: 0}]` 及 `@562726` 的 GLW 电量解析（`rf_battery = e[32] & 0x7F`, `isCharging = (e[32] >> 7) & 1`）；
  - `@139636`：`3837:200E` `"MCHOSE K87S"` 有线（固件 `142`）与 `#3447` 实机描述符 `ver=0142`、`MI_01` `0001:0000` `65/2(single_id_caps_maximum)` 同源，复用 `driver_queries.py` 的 `k99_usb` 只读 `cmd 05`（偏移 `0`、长度 `56`）查询。
- **实现与安全边界**：`mchose_k99v3.py` 与 `topology.py` 扩展精确产品名 `"MCHOSE K87S 2.4G"`（仍严格门控 `MI_01` `0001:0000` `65/65/0` + `pnp:usb\vid_3837&pid_3033\...` 物理父设备 + 原始描述符补证），`server.py` 将 `mchose_k99v3` 切换为 `PRODUCTS` 映射计数，与 `mchose_glw_keyboard`（`G87 V2` / `G75 V2`）严格隔离，零 `setBase` 写入、不触碰 `MI_02`/`MI_03`；`driver_queries.py` 新增 `(0x3837, 0x200E)`（`Gate((1, 0), 1, ("MCHOSE K87S",))`）。均保持 C 级待实机验证。

### 2026-12-20 wave 2 (#3477, #3481, #3460)

- **#3477　达尔优 `Dareu A950 Air`（`260D:1175` `ver=0300`，`engine/topology.py`，Grade C 待实机验证）**：Win10 实机描述符显示 `MI_01 Col05 FF02:0002` `len=[17,17,0]` 的报告能力为 `i:08=17/-(single_id_caps_maximum)`、`o:08=17/-(single_id_caps_maximum)`；原有 `topology.py` 分支在 `battery_caps(allow_fixed_usage=True)` 返回 `None` 后直接判定 `caps_complete = False`，导致跳过原始描述符与内存只读 `HidP_InitializeReportForID` 证明。现已按与 `huawei_cd28s` 同源的纯内存只读证明补齐 `_descriptor_fallback` + `not caps.feature` + `_windows_report_id_supported(0x08, 17)` + `_exact_caps_maximum(..., initialized_id=0x08)`，维持精确 PID/接口/产品串/厂商串门控不变。
- **#3481 / #3460　狼蛛 `AULA SC680 8K 三模`（`1D57:FA60` / `1D57:FA65`，`engine/providers/fa6x_passive.py`，Grade C 待实机验证）**：静态解包并反汇编官方 `AULA SC680 8K 三模.exe`（`SOAI.exe`，未执行任何二进制）确认其同时支持 `SC680 Single 8K`（`0x415fe3`，型号字节 `0x10`）与 `SC680 Double 8K`（`0x423743`，型号字节 `0x91`），两者均注册 `1D57:FA60` 与 `1D57:FA65`（Report `0x03`, 事件 `0x40`, `0x02`=满电强制值, `0x03`=充电动画, `byte[4]`=`1..100%`）。已将 `0x91` 加入 `HS_8K_RECEIVER_MODELS`（`FA65` `sc680_8k`），并新增窄边界 `parse_sc680_fa60_battery`（仅 `1D57:FA60` `"2.4G Wireless Device"` `000A:0000` 接受 `03 <10|91> 40 01 <1..100>`，拒绝 `0x02`/`0x03` 假值与动画），零写入被动监听。

### 2026-12-20 wave 3 (#3493, #3347)

- **#3493　黑鲨 `Black Shark JoyBuds Plus`（`3654:4255`，`engine/providers/blackshark_joybuds_ble.py` + `engine/providers/airpods_ble.py`，Grade C 待实机验证）**：
  - 用户双固件实机实测确认 `3654:4255` 的 HID `FF02:0002` 不返回电量（`AA 55 CC 33 0E` 仅回显 ACK），实际电量通过耳机主动发出的 BLE 广播携带（Company ID `0x05D6`，固定头 `00 01 00 00 19 20` + 6 字节设备标识 + 类型 `0x02` + `L/R/C` 三字节，约每秒一帧）。
  - **新旧固件差异**：旧固件为明文百分比（`5C 5E 4D` = `92/94/77%`），新固件最高位 `bit7` 表示充电中（`E4 E4 2C` = `100/100/44%` 且双耳充电中）；统一按 `& 0x7F` 取电量（`> 100` 拒绝、`0` 视作未知）、`bool(raw & 0x80)` 取充电状态。
  - **实现与安全边界**：泛化 `airpods_ble.py` 现有纯 Python 进程内 WinRT COM 被动监听器（共用 `_SCAN_SINGLE_FLIGHT` 锁，零外部 `.exe` 与零子进程），新增 `blackshark_joybuds_ble` 登记至 `PASSIVE_READ_ONLY_PROVIDERS`；仅在检测到 `3654:4255` 在位时才触发扫描（15s 最小间隔、90s 在线/300s 撤卡缓存、60s 失败退避），按 `RSSI >= -75` 与 `15 dB` 近场窗口及 6B 设备标识分组防误收邻居耳机（不硬编码个人 ID），按原生 TWS `earbuds` Contract B 单卡展示左/右/仓三电量与充电位。`(0x3654, 0x4255)` 继续保留在 `known_ids.SHARED_UNINDEXED`。
- **#3347　赛钛客 / 美加狮 `Mad Catz R.A.T. 9`（`0738:1709`，`engine/providers/saitek_rat9.py`，Grade C 待实机验证）**：
  - 用户实机验证无需加载闭源 `Saitek.Devices.dll`，在已安装 Saitek SST 驱动的 Windows 上打开接口 GUID `{3b0bc249-97f2-49c7-a5b4-8af34040e48d}`（`GENERIC_READ`、`FILE_SHARE_READ | FILE_SHARE_WRITE`、`OPEN_EXISTING`），发送 buffered 只读 `DeviceIoControl` `0x00222BC8`（`CTL_CODE(0x22, 0xAF2, METHOD_BUFFERED, FILE_ANY_ACCESS)`）请求 `90 00 00 BA 00`，返回 2 字节小端 `u16`（`5C 00` = `92%`、`5B 00` = `91%`，与官方 DLL `GetBatteryChargeLevel()` 交叉核验一致；`> 100` 抛弃）。
  - **防抖与安全边界**：登记至 `SYSTEM_NON_HID_PROVIDERS` 与 `NO_CHARGING_EVIDENCE`；严格校验直接父节点 `hid\vid_0738&pid_1709\` 并唯一匹配 `usb\vid_0738&pid_1709\` 物理父设备；首次返回 `0` 时等待 `300 ms` 复读一次，连续两次 `0` 判为离线/休眠且绝不输出伪 `0%` 卡片。

### 2026-12-20 wave 5 (#3557, #3558)

- **#3557　华硕 `ROG Azoth 96 HE` USB 有线模式（`0B05:1C10`，`engine/families/builtin/asus_rog_keyboard.json`，Grade C 待实机验证）**：
  - 用户 `#3557` Windows 11 实机描述符显示 `0B05:1C10` `"ROG AZOTH 96 HE"`（`ver=0801`，`ASUSTeK`）暴露 `MI_01 FF00:0001` 无编号双向 `65B` 报告（`i:00=65/65`, `o:00=65/65`），与既有 `asus_rog_keyboard.json` 家族（Claymore II / Azoth / Azoth X / Azoth Extreme）完全一致。
  - 将 `0B05:1C10` 加入 `asus_rog_keyboard.json`（只读 `00 12 01` → 64B `12 01 .. percent@5` / `charging@8==01`，`00`/`FF` 视作休眠），与 OMNI 无线模式 `1C12`/`1EC3` 互补；保持 C 级待实机验证。
- **#3558　`EXX Alpha 6`（`3554:FB63`，`engine/providers/pulsar.py` + `engine/topology.py`，Grade C 待实机验证）**：
  - 用户 `#3558` Windows 11 实机描述符显示 `3554:FB63` `"EXX Alpha 6"`（`ver=0206`，`Compx`）暴露 `MI_01 Col05 FF02:0002`（`i:08=17`, `o:08=17`），`Col06 FF04:0002`（`f:06=8`），与已接入的 `3554:FB5F` `"EXX Alpha 6"` 同源。
  - 将 `0xFB63` 并入 `pulsar.PIDS[0x3554]`、`pulsar.STRICT_COMPX_IDS` 与 `topology.py` 严格 17B Report `0x08` 描述符门控（未证明零发送、不开放 DPI、充电未知），保持 C 级待实机验证。

### 2026-12-20 wave 4 (#3523, #2863, #3504, #3506)

- **#3523 / #2863　停用 EWEADN `freqLinkHint:"c"`（`A8A5:2255`）假 100% 电量查询（`engine/providers/mchose.py`）**：核对官方 `EWEADN Hub` WebHID JS 源码（`main.sdk-mouse-freq.9058b9e53e1fdb365a7f.js`、`main.sdk-api`、`main.5969`、`main.994` 四份 bundle 一致）确认存在 `if ("c" !== e.freqLinkScheme) try { await e.getBatteryInfo() ... }`，官方驱动主动跳过全部 `freqLinkHint:"c"` 鼠标的电量查询；实机反馈 `#2863`（EWEADN E9，4 天卡 100%）与 `#3523`（EWEADN E11，一直显示 100%、官方读不到）均证实固件 `F0 30` 仅回固定假值。现对 `A8A5:2255` 上匹配 `EWEADN_FREQ_C_PRODUCTS` 或 `_is_eweadn_freq_c_proven` 的设备直接跳过（零打开、零写入 `0xF0` 或 `0x00 0x55`），旧款 MCHOSE G7 `AA 30` 路径保持不变。
- **#3504　雷蛇 `BlackShark V2 HyperSpeed` 有线/无线双卡折叠（`1532:056E` → `1532:0565`，`engine/server.py`）**：新增窄边界 `WIRED_RECEIVER_TWINS` 与 `fold_wired_receiver_twins()`，仅在有线侧为唯一 `current` 在线读数且无线接收器侧非 `current`（避免合并两副耳机）时，将 `1532:056E` 的最新百分比与时间折入原 `1532:0565` 卡片，并严格保持 `charging` 与 `chargingKnown` 来自协议实证（不虚构充电状态）。

### 2026-12-21 v2.0.0 (#3606, #3626, #3627)

- **#3606　玄派玄熊猫 P1（`3554:F5A9`，`engine/providers/pulsar.py` + `engine/topology.py`，Grade C 待实机验证）**：用户诊断显示 `"MpandaMouse"`（`ver=0120`，`Compx`）暴露 `MI_01 Col05 FF02:0002`（`i:08=17`, `o:08=17`），与已实证 `3554:F5A2` / `3554:F5AC` 同源。纳入 `MPANDA_STRICT_IDS` 与 `topology.py` 严格 17B Report `0x08` 描述符门控（未证明零发送、不开放 DPI、充电未知）。
- **#3627 / #3626　`RK2.4G Dongle`（`342D:E487` MI_02，`engine/providers/aula_keyboard.py`，Grade C 待实机验证）**：用户诊断显示 `342D:E487` `"RK2.4G Dongle"`（`Hangsheng`，`ver=2004`）的 `FF60:0061` 无编号 `33/33B` 报告位于 `MI_02`。保留 `RK_SONIX_INTERFACE = 1` 常量兼容旧单测并新增 `RK_SONIX_INTERFACES = frozenset({1, 2})`，仍严格门控精确产品名、有效 `physical_id` 与双方向 `33/33B` 报告证明。
- **#3626　`CROCIRIS T7 GT`（`36F9:F009`，`engine/families/builtin/xiberia_actions_4801.json` + `engine/families/__init__.py`，Grade C 待实机验证）**：用户诊断显示 `"crociris T7 GT"`（`Actions`）暴露 `MI_00 Col03 FF90:0001`（`i:55=64`, Constant-only `o:55=64`）与伴生 `FF82:0001`（忽略），与 `36F9:F039` / `36F9:C009` 完全同源。纳入 `xiberia_actions_4801` 并登记 `_RECEIVER_PARENTS`；保留 `10D6:4801` 仅限 `"XIBERIA K03S"` 的红线（`10D6:4801 S21GS` 仍严格排除）。

### HECATE G5 Wireless (`35BB:A008`, Grade D `observedUnsupported`)

- Real-hardware test reported in `#3716` (2026-12-21, Windows 11, same PID as `#3723`) confirms `35BB:A008` (`"HECATE G5无线版"`, Jieli Technology) matches the Grade D `35BB:A209` (`hecate_g2_35bb_a209_observed`) fingerprint with no readable 2.4G battery channel:
  - `MI_03` exposes `000C:0001` (In=3 consumer keys, verified active on 2.4G link), `FF02:0002` (In=64 / Out=64 / Feature=0, Report ID `0x02`), and `000C:0001` (In=2 / Out=2 / Feature=16, Report ID `0xED`).
  - Writing `02 35 BB 01 00` (+ 59 zero bytes) on `FF02:0002` yields 0 replies across 3 attempts (600 ms and 1500 ms windows); 300 s passive listen yields 0 frames.
  - Read-only `Feature 0xED` returns the identical static frame observed on `35BB:A209`: `ED 07 00 05 00 01 02 0A 0D 00 00 00 00 00 00 00`.
  - Vendor software (`HECATE Gaming Center`) exposes no battery page; only Bluetooth HFP (`DEVPKEY_Bluetooth_Battery`) exposes battery on this headset. Recorded in `engine/compatibility.json` `observedUnsupported` (Grade D, zero writes) to avoid duplicate effort unless official firmware adds 2.4G reporting. [Issue #3716](https://github.com/wushuai0802/myfinder-device-battery/issues/3716), [Issue #3723](https://github.com/wushuai0802/myfinder-device-battery/issues/3723)

### 2026-12-22 (#3314, #3627/#3651)

- **#3314　高斯 `GANSS GS3075T`（`05AC:024F` `"GS3075T 2.4G"`，`engine/providers/aula_keyboard.py` + `engine/topology.py`，Grade C 待实机验证）**：
  - 用户 `#3314` 诊断显示 `05AC:024F` `"GS3075T 2.4G"`（`ver=0138`）暴露 `MI_03 FF60:0061` 无编号双向 `33/33B`（`i:00=33/33`, `o:00=33/33`）与 `MI_04 FF59:0061` `65/65B`，并补充官方网页驱动入口 `https://ganss.driveall.cn/custom-keys`，与既有 `GS3104T-PRO` / `GS3108T-PRO` 完全同源。
  - 将 `"GS3075T 2.4G": "GANSS GS3075T"` 加入 `GANSS_PRODUCTS`（自动纳入 `F108_PRODUCTS` 与 `SONIX_AA1018_FALLBACK_PRODUCTS`，支持 `20 01` 与 `AA 10 18` 只读查询）及 `topology.py` `MI_03` 33B 描述符证明白名单；严禁打开 `MI_04 FF59:0061` `65B`。
- **#3627 / #3651　`RK2.4G Dongle`（`342D:E487`）`topology.py` `MI_02` 证明补漏**：
  - 对齐 `aula_keyboard.py` 的 `RK_SONIX_INTERFACES = frozenset({1, 2})`，将 `engine/topology.py` 中 `0x342D:0xE487` 的 `battery_caps` 描述符证明条件从 `interface_number == 1` 放宽为 `interface_number in (1, 2)`，防止 Windows 上 `MI_02` 漏走双向 `33/33B` 证明。

### 2026-12-22 wave 2 (#3771, #3774, #3781, #3767/#3768, #3783/#3788, #3795)

- **#3771　`IQUNIX Q101 MS`（`369B:0184`，`YSFB`，`engine/providers/machenike_iton.py`，Grade C 待实机验证）**：
  - 用户 `#3771` Windows 11 诊断暴露 `369B:0184 "IQUNIX Q101 MS"` 的 `col=05 FFA0:0002`（`i:A1=64/2`, `o:A0=64/2`）与伴生 `col=04 FFB1:0001`（`o:08=13/2`，忽略），与既有 `369B:0043/0044/0054/0304` 完全同构。
  - 将 `0x0184: "IQUNIX Q101"` 加入 `machenike_iton.PIDS`，沿用既有 `pnp:usb` 父设备校验、唯一 `FFA0:0002` 与 `hid_guard` 只读 `A0 50`/`A0 02` TLV `02 25` 门禁，保持 C 级待实机验证。
- **#3774　佐赫 `ZORNHER ZH980`（`05AC:024F` `"2.4G Dongle"`，`engine/providers/aula_keyboard.py`，Grade C 待实机验证）**：
  - 静态核查官方网页驱动 `https://zuohe.driveall.cn/`（`assets/layout-default-ZZbinxx1.js` + `assets/index-RrtoSWe3.js`）证实 `05AC:024F "2.4G Dongle"`（`ZH980` 2.4G）走 `GET_DEVICE_INFO = 0x10`，在 33B 无编号 `MI_03 FF60:0061` 通道发送 `[0x00, 0xAA, 0x10, 0x18, 0x00, ...]`，回包 `e[17]` = `reply[25]` 为百分比（与既有 `aula_keyboard.make_request()`/`parse_reply()` 一致）。
  - 仅在 `AulaF108ProProvider._pick()` 中对具有同父 `MI_04 FF60:0061 65/65B` 兄弟集合的 `"2.4G Dongle"` 置 `_allow_generic_aa1018 = True`，在 `20 01` 无应答时回退发一次只读 `AA 10 18 00`；单接口 `"2.4G Dongle"` 仍严禁回退 `AA 10 18 00`，保持 `charging_known = False` 与 C 级待实机验证。
- **#3781　前行者 `EWEADN X23SE` Scheme `"a"`（`A8A5:2255`，`engine/providers/mchose.py` + `engine/topology.py`，Grade C 待实机验证）**：
  - 复核官方 `EWEADN Hub`（`.ai/evidence/eweadn-e9-1124/main.cad5a43275d2ac4192ca.js` + `main.sdk-mouse-freq.1d901908b945290ad250.js`）证实 `X23SE` 存在双硬件版本：`x23se`（`sensor:"3311"`，Scheme `"a"`，无编号 Report `0x00/65B`，官方驱动调用 `getBatteryInfo()` 发送 `[0x00, 0x55, 0x30, 0x01, 0x0B, 0x2E, 0x01, 0x01, 0x01]`）与 `x23se2`（`sensor:"8925"`，`freqLinkHint:"c"`，Report `0xF0/64B`，官方跳过）；`#3781` 实机 `EWEADN X23SE` 暴露 `FF01:0010` `i/o:00=65/2`，而假 `100%` 的 `#2863`（E9）与 `#3523`（E11）均为 `i/o:F0=64/2`。
  - `topology.py` 将 `(0xA8A5, 0x2255, 0xFF01, 0x0010)` 描述符补证范围扩至 `caps.input == caps.output in (64, 65)`；`mchose.py` 新增 `EWEADN_FREQ_A_PRODUCTS`（仅限官方存在 Scheme `"a"` 变体的 X23 系列）与 `_is_eweadn_freq_a_proven`（严格 `0x00/65B` 且排除任何 `0xF0/64B`），按 `u(i, 48)` 接收偏移 `0/1` 的 `(0xAA|0xF0, 0x30)` 并拒绝请求回显；纯 freq-c 型号（E9/E11/X23 Pro/V3Pro 2.4G）与 `x23se2`（`0xF0/64B`）仍零打开零写入。
- **静态核查负向/观测归档**：
  - **#3795　`THS326`（`0E6A:0110`，`THI Headphone`）**：静态解包官网 `https://www.youtaidu.com/uploads/down/` 全部三个 THS326 驱动包（未执行任何二进制）。`刺骨` 与 `甲胄 1.0.0.2` SHA-256 相同（`DD64C2C6ADA0C5A66AC1E95AF12D45013C6180C8324630D23252CAE0AD165B6B`），仅绑定 `0D8C:035B`；`THS326 7.1`（`Taidu Gaming Headset_Setup_1.0.10.exe`）`CM002X1.Inf` 虽绑定 `0E6A:0110`，但 `CPL\` 全目录（`XearAudioCenter_x64.exe`、`ConfHIDDLL_X64.dll`、XML/XAML/INI）均无任何电量/电池查询字段或接口。保持零写入，严禁套用 `0D8C:035B` 的 `55 65 01`。
  - **#3767 / #3768　`RKR75`（`3554:FA09`，`Compx`）**：静态核查官方 `https://drive.rkgaming.com/assets/index-cht9xmwR.js`（未见 `BeiYing` 无线接收器 `getBattery`）及官网桌面包 `RK_Keyboard_Software_BY_Setup.exe`（99.3 MB，Inno Setup 5.3.3，未执行），确认 `Dev\0151\KB.ini` 对应 `#3768` 有线 `258A:0151 R75RGB`，`Dev\0227`/`0228` 引用 `VID_Wireless=0x3554` / `PID_Wireless=0xFA09`，但 `DeviceDriver.exe` 未暴露明文 `FA09`/`0x4A`/电量指令。`#3768` 描述符虽满足 `mchose_by_keyboard` 门禁但回报 `unavailable`，需用户补充唤醒态日志或 USBPcap 抓包确认 `0x05`/`0x4A` 行为。
  - **#3783 / #3788　`3554:FA09` 通用 `4A` 静态 `100%` 负向观测**：重力星球水星 `K1 life` 与 `Ausdom H87+` 均通过 `mchose_by_keyboard` 的通用 `4A` 路径长期返回固定 `100%`（未充电持续多天不变），暂保留归档待用户提供对应官方 PC/网页驱动或 USBPcap 抓包证据，不贸然收紧避免误伤既有已验证 `FA09` 设备。

### 2026-12-23 triage (#3878, #3901)

- **#3878　`VGN Dragonfly Y2 V2 Pro`（`391D:1A09`，`engine/providers/vgn_dragonfly3.py` + `engine/topology.py`，Grade C 待实机验证）**：
  - 官方 `VGN HUB` bundle（`.ai/evidence/vgnhub/index-ZngoA_qG.js`）显式映射 `{vendorId:14621 (0x391D), productId:6665 (0x1A09), usagePage:65281 (0xFF01), usage:16 (0x0010), customDeviceType:"yongjiaxin", productName:"2.4G Wireless Mouse", receiver:true, reportId:0}` 至 `vgn-df-y2V2Pro`，与 `391D:1A01/1A03` 同走 `55 30`（65B Output / 64B Input）；`#3878` 实机描述符 `MI_02 FF01:0010 i/o:00=65/2(single_id_caps_maximum)` 完全吻合。仅接入无线接收器 `0x1A09`（排除有线 `0x100A` 与 `FF05` 集合），充电未知。
- **#3901　`MCHOSE G3 V2 Pro`（`3837:4245`，`engine/providers/mchose_g3v2.py` + `engine/topology.py`，Grade C 待实机验证）**：
  - 官方 `M HUB` bundle（`.ai/evidence/mhub/main-DCRwBIvm.js`）在 `14391:16965`（`3837:4245`）的 `FF01:0010` 分支按 `productName.indexOf("G3 V2") !== -1` 路由至 G3 V2 协议；`#3901` 实机暴露 `3837:4245 "MCHOSE G3 V2 Pro" MI_02 FF01:0010 i/o:00=65/2(single_id_caps_maximum)`。将精确产品名 `"MCHOSE G3 V2 Pro"` 加入白名单，保持 C 级待实机验证。

### 2026-12-24 triage (#3894, #3992, #4000, #4001, #4006)

以下均为 Grade C 待实机验证，仅取协议事实，未复制第三方代码。

- **#3894　`AULA MINI60HE MAX`（`0C45:FEFC` `"MINI60HE MAX Dongle"`，`engine/providers/aula_f87v2c.py` + `engine/topology.py`）**：`#3894` 诊断（`ver=0113`）的 `FF80:0001` 双向 `33/33B` 位于 `MI_02`，`MI_03` 是 `FF70:0071`；`#2162`（`ver=0116`）位于 `MI_03`。同 VID:PID 的 F87ProV2 接收器也有相同分布（`#2478` rev 0113 为 `MI_02`，`#3279` rev 0116 为 `MI_03`）。仅对该精确产品名放行 `MI_02`/`MI_03`；T87 Ultra 与 NOVA98 仍只认 `MI_03`。查询帧不变。
- **#4000　狼途 `T87`（`0C45:FEFE` `"Langtu T87-2.4G"`，`engine/providers/aula_keyboard.py` + `engine/topology.py`）**：诊断（`ver=0138`）为 `MI_03 FF60:0061` 双向 `33/33B`，另有 `MI_04 FF59:0061` `65/65B`（不打开）。`BakulBd/OpenKey`（MIT，`packages/devices/src/maker-app.json`，数据取自厂商通用驱动）把该 VID:PID 与产品名列为 `sonix-aa55` 接收器，与本项目已支持的 `AULA F87ProV2D Dongle`、`MINI 60 HE PRO Dongle` 同表；其 `match.ts` 对已列名接收器允许使用 `FF60:0061`，`GET_DEVICE_INFO`（`AA 10`）第 17 字节为电量，即本项目 `AA 10 18 00` 应答的 `reply[25]`。OpenKey 自述该族未经其实机验证。只发一次查询，`0%` 视为休眠。
- **#4006　前行者 `EWEADN 8K`（`3554:F517`，`engine/providers/pulsar.py`）**：用户截图中本项目为 65%，官方为 89%。官方 EWEADN Hub 归档 `.ai/evidence/eweadn-e9-1124/main.994.0357d8577fed4418c6c0.js`（SHA256 `ad183e1ca7e45877c74d5436ce70d424b95c38a7a537968cc1259c3f61d631dd`）的 `_handleBatteryLevel` 在电压大于 0 时以 `y0(voltage)` 计算百分比，否则才用原始百分比；`main.cad5a43275d2ac4192ca.js` 的 8 个 `13652:62743 "EWEADN 8K"` 条目都走该 SDK。`y0` 的电压表与 VGN HUB `Ki/ji` 相同，但充电时没有 99% 上限。F517 与 Scyrox 共用，仅对精确产品名 `EWEADN 8K` 生效。用户没有提供电压，65% 与 89% 的对应关系尚无原始回包佐证。
- **#3992　雷蛇旋风黑鲨 V3 Xbox USB 直连（`1532:0A51`，`engine/families/builtin/razer_blackshark_v3_wired.json` + `engine/providers/razer.py`）**：诊断为 `MI_05 FF14:0001` Report `02` 双向 `64/64B`。`MoFeng2223/BrimDeck@5b2deaef`（Apache-2.0，`RazerBlackSharkV3.cs`）、`A1mAssist/OpenSynapse@6be25e00`（AGPL-3.0，`RazerValkyrieHeadsetService.cs`）、`Couiz/rztray@6518c4db`（MIT，`audio.rs`）均把 `0A51` 列为 `0A58` 的线缆 ID，帧相同、传输字节为 `00`。并入 `#3418` 的有线规格书，沿用 60 秒冷却；充电状态不推断。
- **#4001　雷柏 `VPR8 RT MASTER` 底座（`24AE:145A`，`engine/providers/rapoo.py` + `engine/topology.py`）**：诊断为 `MI_01 FF00:0002` Input `07` 恰 `19B`。归档 `.ai/evidence/rapoohub/index-cgGQw9wn.js`（SHA256 同上文雷柏条目）中 `productId:5210` 的驱动为 `VT_nrf54L_Base`，`input-report` 类型为 `retail`：Report `07` 首字节低 4 位为 `0` 时原样交给配对鼠标的 `Ik/dy` 解析，为 `2` 时视为鼠标断开。沿用纯被动监听、零写入，仅接受低 4 位为 `0` 的帧。官方清单把底座默认接口写为 `FF00:000E`，而实机描述符只在 `FF00:0002` 声明 `07`，故只打开后者；底座是否持续上报尚无抓包。

### 2026-12-25 WP-21: Razer polling rate, AULA layout/backlight, port gate

Pinned sources (protocol facts only, independent Python implementation, no upstream source copied):

| Source | Commit | Licence |
| --- | --- | --- |
| OpenMouse-Project/mouse-protocol | `da38edb512abda0cabde626f6f60c0aab914e8ae` | AGPL-3.0 |
| OpenMouse-Project/keyboard-protocol | `93160d97c15a0169440eac005f116e72a60f5742` | AGPL-3.0 |
| openrazer/openrazer (cross-check only) | `d2ef6275b0a4b8accc30df10993dd0c2ed7f26dd` | GPL-2.0-or-later (driver header) |

Everything below is Grade C: tested with in-memory devices, not yet on this project's hardware.

- **Family port gate** (`engine/families/spec.py`, `runner.py`): optional `excludeProductIds` (bootloader/IAP/DFU
  product IDs, never matched) and optional `inputReportLength` / `featureReportLength` per collection. A missing or
  different length is refused before any I/O. No builtin family uses them yet: no family has a cited bootloader ID.
- **Razer polling rate** (`razer.py`, `razer_v4.py`): legacy `00:85` / `00:05` (1000/500/125 Hz, argument
  `1000 / Hz`) and extended `00:C0` / `00:40` (125 to 8000 Hz, argument `8000 / Hz`). Extended models: `009F`, `00B3`,
  `00BE`, `00BF`, `00C1`, `00E2`, `00E3` and Viper V4 Pro `00E5` / `00E6`.
  - `00A6`, `00A8`, `00B0`: OpenRazer uses the legacy command, OpenMouse lists them as extended with a 1000 Hz
    ceiling. The legacy command is used; a mouse that refuses it is not offered a rate change.
  - V4 Pro: OpenMouse writes selector `01` only, OpenRazer writes `00` and then `01`. This project follows OpenMouse
    and reports success only when the mouse returns the new rate.
  - Not offered because the sources disagree or the row is an assumption: `009E`, `00C3`, `00F0`. Not offered because
    polling uses another transaction id than the battery query: `0044`, `0045`, `006F`, `0070`, `0086`, `0088`.
- **AULA MINI60HE MAX receiver** (`0C45:FEFC`, exact `MINI60HE MAX Dongle`, `FF80:0001`, 33/33B; helpers in
  `aula_keyboard.py`): layout block `11` / `21` (56 bytes, byte 6: 0 Windows, 1 macOS) and light block `13` / `23`
  (16 bytes, byte 9: brightness 0 to 5). Upstream checked these protocol operations on firmware 1.53, but lists its own
  `setGameMode` and standalone `setLighting` browser runs as still pending.
- **Keychron M6** (`3434:D060`) and **Link-KM Type C** (`3434:D029`): existing `B3 06` status as an Output report on
  `FFC1:0001`, only with proven 64-byte reports `B3` and `B4`/`B6`; never the interface 4 Feature fallback.
- **Ninjutso Sora V3** (`093A:EB02`): now needs the exact product name `Ninjutso Sora V3`, as reported in this
  project's #298, #573 and #3057. `093A:E010` is unchanged.

Reviewed and not added:

- Endgame Gear OP1w 4K / XM2w 4K: upstream reports no battery percentage. OP1we / XM2we send Feature `08` on one
  collection and answer Input `09` on another, which a declarative read cannot express.
- Keychron 1K (`FFxx` rule excludes page `008C`), 4K (receiver handshake) and 8K Nordic mice: not confirmed on hardware upstream.
- Hitscan XVI (`3770:0136`, `0194`, `0300`): upstream states that no hardware validation is implied.
- Rapoo wired `24AE:4622`: no evidence of the exact input report length.
- ATK `373B:1115`: a capture exists, but it needs an active query and an audited family or a `pulsar` change.
- MCHOSE layout: no hardware check of a Windows/Mac write upstream. ATK and Keychron keyboards: writes not exercised.

### 2026-12-29 v2.3.1 Issue Triage: GANSS FLX1.1 (`04F3:026F`, `#4336` / `#4268` / `#4155`)

- **Source & evidence**: Community contributor `@z65002` verified on Windows 11 Build 26300 (`#4336` attachments `FLX1.1-电量协议-实测.md`, `FLX电量读取.py`) that `"FLX 2.4G Receiver"` (`04F3:026F`) pushes the same 32-byte Input Report ID `0x04` every 5.00 s passively on `MI_01 Col05` (`000A:0000`, `input_report_length=32`, `input_report_sizes={"4": 32}`), while `MI_01 Col06` is feature-only (`len=[0,0,136]`).
- **Behavior**: Zero-write passive listener retained in `eweadn_x23` (`PASSIVE_READ_ONLY_PROVIDERS`, no `GET_FEATURE(5)` trigger sent). Selects the unique `MI_01` `000A:0000` collection proving Input Report ID `0x04` (32B). Validates `raw[1]` `linkStatus` (`0` = powered off -> marks offline/historical instead of online stale battery; `1` = online), filters transient `100%` spikes for `15s` after `linkStatus` `0 -> 1` while accepting `<100%` immediately, and rejects `0%` / invalid link values. Display name: `"GANSS FLX1.1"`. Grade C pending `v2.3.1` verification.

### 2026-12-29 Issue 实机排查与修复（#4472, #4509, #4518）

- **#4472 `MCHOSE A5 Ultra`（`3837:100C` `"A5 ultra"`，`engine/compatibility.json`）**：用户升级 `v2.3.1` 后实机验证 2.4G 无线读数正常（`86%`，含 `0x0BDA` 应答头与 `0x11` 21B/65B 回退），已登记至兼容性目录并维持 C 级。
- **#4509 `BETOP Zeus 2 (BTP-T9)`（`20BC:5073` / `20BC:5075`，`engine/providers/betop_t9.py`）**：`parse_report` 此前将 `raw[1] & 0x07 == 0` 映射为 `(0, 0)` 并输出在线 `约 0%（0/4 档）` 卡片（同时绕过空闲退避）；现将档位 `0` 视作离线/休眠返回 `None`，仅接受有效档位 `1..4`（`50/80/100/100%`），仍保持完全只读被动监听零写入。
- **#4518 狼蛛 `AULA F-NB98` 别名接收器（`05AC:024F` `"F-NB98 Dongle"`，`engine/providers/aula_keyboard.py` + `engine/topology.py`）**：实机 `ver=0130` 诊断证实其与 `#2322` `"KB98 Dongle"` 接口布局完全一致（`MI_03 FF60:0061` `33/33B` + `MI_04 FF60:0061` `65/65B`）。已将 `"F-NB98 Dongle"` 纳入精确产品名白名单、`SONIX_AA1018_FALLBACK_PRODUCTS` 及 `topology.py` `MI_03` 报告证明门控，仍严禁触碰 `MI_04` 与未列名 `05AC:024F` 设备；保持 C 级待实机验证。

### 2026-12-29 Stage-2 泛探扩展（Plan B：新增 8 组成熟品牌族 + 非 family 读取器自动避让）

- **自动避让机制（`engine/families/__init__.py`）**：新增离线静态索引缓存 `_reserved_non_family_pairs()`（调用 `known_ids.build_index(include_packs=False)` + AST 提取 `mchose.LEGACY_3837_PIDS`，避免循环导入或触发硬件枚举），在 `builtin_families()` 初始化时按 `(VID, PID)` 精确二元组写入各泛探族的 `probe_exclude_pairs`，彻底解除 `excludeProductIds` 64 项上限及跨 VID 误排（如 `3434:D028` 归 `keychron.py`，同时保留 `362D:D028` Stage-1）。
- **全部 12 组 Stage-2 `probeVendorIds` 泛探族（原 4 + 新增 8）**：
  - 原有 4 组：`rongyuan`（扩展为 `3151/374A/38EE/391D/39AB`）、`dareu_jm_24g_ext`（`260D`）、`mchose_qhw_wired`（`3837`）、`xiberia_actions_4801`（`36F9`）；
  - 新增 7 组现有族：`ajazz_aj200`（`363C`）、`aula_x5`（`38A6`）、`aula_headset_38a6`（仅 `38A6`，排除 `4C4A`）、`aula_g9`（`38A6` 纯被动监听）、`yjx_mouse_f0`（`A8A4/A8A7/A8A9`，刻意排除 `A8A5`）、`skn_ultralink_8k`（`3434/362D`，显式排除 Nordic `2801/D05B/D077/D078`）、`razer_blackshark_v3`（`1532` `FF14:0001`，自动避让 94 个非 family `1532` PID）；
  - 新增 `vgn_compx_24g.json`（`391D` `FF02:0002` `08/17B` 带在线门禁 `08 03` + 校验和 `0x55` + `byte[6]==0` 视作休眠）。注：ATK `373B` CompX 已由 `pulsar.py` 全 VID 覆盖，此处不重复加入 `373B` 以免冲突双卡。

### 2026-12-29 Stage-2 泛探二梯队扩展（累计 20 族）

- **新增 8 组专属 VID、单一协议的成熟家族**（保持 `builtinFamilyCount=71`）：
  - `vgn_ldms`（`391D`，`FFA0:0002` `A0/33B`）与 `vgn_ldms_64`（`391D`，`FFA0:0002` `A0/A1 64B`）；
  - `fifine_ht6`（`3142`，`FF90:0001` `55/64B`，对齐 BrimDeck `Fifine.cs`）；
  - `savage_sg`（`38C4`，`FF02:0001` `00/65B`）；
  - `royal_kludge_mg6`（`2E3C`，`FF00/FFF2:0001` `00/65B`）；
  - `akko_ff1c`（**仅 `38EE`**，`FF1C:0092` `04/64B`；公版 `320F` 维持精确白名单）；
  - `crociris_x7`（`36F9`，`FF0A:0001` `00/65B`，与 `xiberia_actions_4801` `FF90:0001` 正交）；
  - `bytech_mouse_uni`（`372E`，`MI_03` `FF04:0001` `08/64B` + 校验和在线门禁；所有非 family `372E` PID 由 `_reserved_non_family_pairs()` 自动避让）。
- **经源码复核后刻意保留精确匹配的 3 组**：
  - **SteelSeries（`1038`）**：不同型号共用 `FFC0` 与 `00 B0` 请求但回复字节布局互不兼容（Nova 7 / Nova 5 / Arctis 7+ / GameBuds / Nova Pro 各异），泛探会误读错字节或假电量；
  - **HyperX（`03F0` / `0951`）**：HP 与金士顿共用 `FF00:0001`，存在多种无关设备和不同报告格式，不适合整 VID 泛探；
  - **Nordic Semiconductor（`1915`）**：通用芯片商 VID，跨品牌混用严重，维持精确 PID 匹配。

### LANGTU L98 (`1A2C:484A` / `1A2C:7FFF`, Grade D `observedUnsupported`)

- **Real-hardware & static official-driver findings (2026-12-29, Windows 11 25H2 + MyFinder v2.4.1, #729 / #956)**:
  - **Bluetooth (`Fn + 1`, `LANGTU BT5.0_1`) works natively**: Standard BLE Battery Service GATT (`0x180F` / `0x2A19`) and MyFinder v2.4.1 both read live battery (`100%`, `liveVerified: true`, `provider: bluetooth`).
  - **USB wired (`Fn + 5` hold 3s, `1A2C:484A`, `"USB Gaming Keyboard"`, `bcdDevice 0110`)**: Exposes `MI_01 Col07` `FF01:0001` (Input 0B / Output 8B / Feature 8B, Report ID `0x07`). No standard HID battery usage page exists; a single read-only `GET_FEATURE(0x07)` returns `07` followed by 7 zero bytes.
  - **2.4G receiver (`Fn + 4`, `1A2C:7FFF`, `"2.4G Wireless Device"`, `bcdDevice 0000`)**: Exposes `MI_01 Col04` `FF01:FF01` (Input 4B, Report ID `0x06`, vendor button array) and `MI_02` `FF01:0001` (unnumbered 65B in/out). Passive listening received 0 frames; official `config.xml` binds only `MI_01`, not `MI_02`.
  - **Official driver reverse engineering (domestic & international identical)**: Both the Chinese official driver (`https://www.langtucn.com/cpqd/index.jhtml`, `7826e4f8ab5a_L98通用驱动.exe`) and the international package (`L98.exe`) share identical SHA-256 `f4f6330fc9fa252966a3a1c42cca6a539cda89ae1dea56f815f31a9784230717` (Inno Setup, internal model `L19` v1.0.4.4, `device_type="201"`, `kb-k600t`, bundled firmware updater `700N(0X3B4F)defineV9_20230316.exe` by SHENZHEN SHINETEK). Static disassembly of `app/DeviceDriver.exe` (SHA-256 `41b96d96b861fd2050aaf9cc53402d28cdda136b6b8f7603c6de64ca4bff3fc9`) confirms:
    1. Although `XYUI.dll` exports `BatteryCtrl::SetBatteryInfo(int, int)`, `DeviceDriver.exe` never imports it (importing only `SetBatteryIcon` and `SetVisible`), and `language/2052.lan` / `1033.lan` contain zero battery/charging strings.
    2. Across all 8 HID protocol functions (`0x43a5f0`–`0x43ab00`), `HidD_GetFeature` is resolved (`0x576fe8`) but never called, `ReadFile` is never called on HID handles, and only 2 functions read back from the keyboard via `IOCTL_HID_GET_FEATURE` (`0x000b0192`, 8 bytes): `0x43a940` (`07 FB 01` × 4 = 28B key/macro slots) and `0x43ab00` (`07 FD` = 16-bit firmware version `%x`). All other 6 HID functions are write-only (`HidD_SetFeature` 8B or `WriteFile` 65B for lighting, key remaps, macros, and audio sync).
    3. By contrast, newer Shinetek keyboards supported by `https://langtu.shinetek-ic.net/` (such as LANGTU T75/T98 `1A2C:8FFF` / `1A2C:A071` in `langtu_keyboard.json`) expose `FF02:0002` (65B in/out) and query `00 AA 55 CC 33 0E`. L98 (`700N` platform) lacks `FF02:0002` and must not be probed with `8FFF` commands.
  - Recorded in `engine/compatibility.json` `observedUnsupported` (Grade D, zero writes) strictly scoped to LANGTU L98 (`1A2C:484A`), leaving unrelated brands sharing `1A2C:7FFF` untouched. Standalone read-only diagnostic script and evidence guide live in `tools/evidence/langtu_l98.py` and `docs/evidence/langtu-l98.md`. [Issue #729](https://github.com/wushuai0802/myfinder-device-battery/issues/729) · [Issue #956](https://github.com/wushuai0802/myfinder-device-battery/issues/956)

### 2027-01-02 Issue batch fixes (#4450, #3391/#4870, #4885, #4887)

- **#4450　Ninjutso Sora V2 8K（`1915:AE8A` / `1915:AE8C`，`engine/providers/ninjutso_legacy.py` + `hid_guard.py`，Grade C 待实机验证）**：官方网页驱动 `https://ninjaforce.ninjutso.cn/`（`BI8LWALQ.js` `H(e)` 与 `BiYPX5p0.js` `q(e)`）对 `AE1C`/`AE8A`/`AE8C` 均先发 32B Feature Report `5` 状态查询 `05 15 00 00 01 00 00 04`（补零至 32B，15ms 等待，`reply[9]==0` 时单次重试），读 `reply[9]=level`、`reply[10]=charging`、`reply[11]=full`、`reply[12]=online`。现仅在 `MI_01 Col03/04` 且 `feature_report_proof` 已证、`input/output==0`、`sizes["4"]==74`、`sizes["5"]==32` 时启用该查询，`hid_guard._ninjutso_battery_feature` 精确放行该帧；离线/回显/失败时回退既有 74B 紧凑配置读取路径。
- **#3391 / #4870　ATK A9 Plus NK 有线模式（`373B:1300`，`engine/providers/pulsar.py` + `topology.py` + `server.py`，Grade C 待实机验证）**：官方 ATK HUB 归档证据（`filter-DJ0h7EXv.js`）登记 `{vendorId:14139, productId:4864 (0x1300), usagePage:65285 (0xFF05), usage:1, name:"ATK A9 Plus NK", mouseCidMid:"2,26", isNearlink:true}`。用户实机诊断确认 `373B:1300` `"ATK A9 PLUS 2.0 NK"` 暴露与 `373B:1216` 相同的 `MI_02 Col04 FF05:0001`（`i:08=64`, `o:08=64`）。已将 `0x1300` 纳入 `NANO_PIDS[0x373B]`、`NANO_WINDOWS_REPORT_IDS` 与 `topology.py` `HidP_InitializeReportForID` 确认分支，并将 `(0x373B, 0x1300) -> (0x373B, 0x1216)` 加入 `CHARGING_TWINS` 与 `WIRED_RECEIVER_TWINS`。
- **#4885　G-Wolves Fenrir Pro 8K Wireless Mouse-RS 有线模式（`33E4:3619`，`engine/providers/gwolves.py` + `topology.py`，Grade C 待实机验证）**：实机描述符确认 `33E4:3619`（`ver=0511`）暴露与 `33E4:3854`（`#3343`）相同的 `MI_01 Col05 FF02:0002`（`i:08=17`, `o:08=17`），无 65B Feature 报告。已扩展 `topology.py` 严格报告证明与 `gwolves.py` CompX 17B 轮询（有线优先，`via="usb"`，复用既有 `hid_guard` 白名单 `08 04 ... 49`）。
- **#4887　蓝牙音频设备豁免 `ExternalChargeSpikeGuard`（`engine/server.py`）**：蓝牙 TWS/耳机（`bluetooth`、`airpods_ble`、`blackshark_joybuds_ble` 且 `kind in ("headset", "earbuds", "speaker")`）因入仓/切耳/10% 步进偶发 `10%→100%` 跳变，避免误触发长达 67.5 分钟的「外接充电中 · 电压虚高」锁定。

### 2027-01-02 iKF-影刺 Pro (`38B1:3418`) LinkCodec 捕获 (#2909)

- 官方 iKF Hub 1.4.21（MSI 安装器，`iKF Hub.exe` 23,723,008 字节）的 HID 日志 `C:\Users\wzg\AppData\Roaming\ZHH\iKF Audio\logs\HidLog-2027-01-02.txt` 记录了 `38B1:3418`（`iKF-影刺 Pro`，USB\VID_38B1&PID_3418）在 `MI_04 Col03 FF00:0001`（输入 Report `0x03` = 64B / 输出 Report `0x02` = 64B；另有 `FF02:0002` 从未打开）上的完整问答：
  - 主机（Report `0x02`）：`02 55 80 00 06 00 FF <seq> 02 FA 0C AA` + 零填充至 64B，与 `ikf_headset.REQUEST`（`seq=0x00`）逐字节一致。
  - 设备（Report `0x03`）：`03 55 80 00 08 00 FF 2C 04 0C 64 00 00 AA ...`（00:17:27.684，100%）与 `03 55 80 00 08 00 FF 30 04 0C 5A 00 00 AA ...`（03:21:02.011，90%）。
  - 即属性 `0x0C` 直接应答 `<level> 00 00`：`ikf_headset.parse_reply` 的 `PROP_BATTERY` 分支（取 `vals[0]`）可读出 100 / 90。电量 00:17 起 100%，03:21 降到 90%，回复约每 30s 一次；说明同属 LinkCodec，请求/解析与 V11 Pro 相同。
- 改动：将 `0x3418: "iKF-影刺 Pro"` 加入 `engine/providers/ikf_headset.py` 的 `PIDS`；拓扑证明、`hid_guard` 精确只读帧白名单与 `FA 0C` 请求无需变化（`known_ids` 自动由 `PIDS` 生成），保留 C 级（`charging_known=False`）待本项目实机端点验证。相关 issue：#2909、#2008、#3577、#761（均报告 38B1:3418 无读数）。