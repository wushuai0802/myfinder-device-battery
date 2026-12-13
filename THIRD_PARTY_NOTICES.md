# Third-party components

Original project code is licensed under [AGPL-3.0-only](LICENSE),
copyright 2026 wushuai0802. Each third-party component retains its own license.
Versions 1.3.4 and earlier were released under MIT; the change applies from
the next release and does not relicense those published versions.

The battery-query modules under `engine/providers` are adapted from
[HeyOkay/HaloBattery](https://github.com/HeyOkay/HaloBattery), commit
`2251f0534a8e886c9692ead42056059b4f69d8c0` (MIT).
Its copyright and permission notice is preserved in
`engine/licenses/HaloBattery-MIT.txt`. The adapted HaloBattery portions retain
that MIT notice; the project's AGPL license does not replace the upstream license.

The HyperX Cloud Flight provider is an independent implementation of protocol
facts documented by HeadsetControl and the MIT-licensed
[kondinskis/hyperx-cloud-flight](https://github.com/kondinskis/hyperx-cloud-flight).
No upstream application code is copied or bundled.

The upstream application, installer, updater, input hooks, controller mode
switches and user settings are not included. Provider imports are lazy; the
native ATK and HyperX adapters retain ownership of their existing device IDs.
Local changes include marking voltage-derived Logitech levels as estimates,
preserving source timestamps and measurement quality, isolating reader calls
and physical receivers, and binding child process lifetimes to their parent.

Upstream protocol references and model verification notes are retained in
`engine/upstream-protocols.md`, `engine/upstream-devices.md` and
`engine/upstream-credits.md`. A protocol implementation or a listed USB ID does
not by itself establish hardware validation.

The CHERRY battery-only provider is an independent project implementation.
Protocol facts reference [zcmk123/cherry-battery-state](https://github.com/zcmk123/cherry-battery-state/tree/af82d4d98cbad872a586302ba44e6a6b75ba65f4),
commit `af82d4d98cbad872a586302ba44e6a6b75ba65f4`, and contributor
[#482](https://github.com/wushuai0802/myfinder-device-battery/issues/482). No upstream
application code is copied for this adaptation. The supervisor's GitHub
contents check found an MIT License declaration in that commit's README but
no standalone root LICENSE file. This declaration is not verification of the
complete copyright and permission text. The reference does not assert that
an upstream license-text review or maintainer hardware acceptance has passed.

The Lingbao M1 Pro battery-only provider is an independent project implementation
based on user-contributed protocol frames and observations in this repository's
[#171](https://github.com/wushuai0802/myfinder-device-battery/issues/171), with related
request [#95](https://github.com/wushuai0802/myfinder-device-battery/issues/95).
No vendor application implementation is copied, and these issue references do
not originate from HaloBattery. Contributor evidence remains grade C pending
maintainer hardware acceptance; complete raw frames and synthetic table-based
test variants are distinguished in `docs/lingbao-m1pro.md`.

The ZG4 battery-only provider is an independent project implementation based
on protocol facts in ZhuAudio's official [Z HUB](https://drive.zhuaudio.cn/web/)
`main.dart.js`, SHA256
`04bee7a730669e758dd3e01df12e1823c18f262b2be4df43879595b6413bab3d`,
and the sanitized raw descriptor supplied in
[#459](https://github.com/wushuai0802/myfinder-device-battery/issues/459#issuecomment-6745518125).
The vendor JavaScript is read as inert text, not executed, copied into the
provider or distributed with it. No vendor license review or hardware
acceptance is asserted. Exact evidence and limitations: `docs/zhuaudio-zg4.md`.

The ROG OMNI mouse-only battery candidate is an independent project implementation
from protocol facts recorded in `docs/rog-omni-ghelper.md`, referencing
[seerge/g-helper](https://github.com/seerge/g-helper/tree/0bda6b55317f67c0ad68f3b5366a0e12a9096c53),
commit `0bda6b55317f67c0ad68f3b5366a0e12a9096c53` (GPL-3.0).
No G-Helper implementation is copied or bundled with this candidate. Only the
mouse battery exchange is used; pairing-table, Booster and keyboard commands
are excluded. Grade C, pending hardware validation; the reference does not
establish the underlying transport or cold-start independent-query behavior.

The Windows distribution bundles the official CPython embeddable runtime and
the `hidapi` Python wheel, with their original license files. Versions, original
download URLs and SHA256 hashes are pinned in `engine/dependencies.lock.json`.
No runtime download or package installation is performed on end-user PCs.

Bundled-license review for this change: CPython 3.14.8 uses PSF License v2
and preserves its bundled third-party notices in `engine/runtime/LICENSE.txt`
(including permissive BSD/MIT-style terms and Apache-2.0). Its Windows
Microsoft runtime conditions apply to Microsoft's code, not to Python scripts.
The hidapi 0.15.0 wheel offers alternative licenses; this distribution uses
its BSD-style option in
`engine/runtime/hidapi-0.15.0.dist-info/licenses/LICENSE-bsd.txt` and retains
all of its license files. These terms permit distribution alongside this
AGPL-3.0-only application; no incompatible component was identified in this
bundled-license review. No upstream license text has been changed.

Declarative device families (`engine/families/builtin/*.json`) record protocol
facts with their source in each file. The XIBERIA family's request and reply
layout comes from [MoFeng2223/BrimDeck](https://github.com/MoFeng2223/BrimDeck/blob/f1510d0/src/BrimDeck.Core/Brands/Xiberia.cs)
(Apache-2.0, revision `f1510d0`), which in turn cites Voltide's
`XiberiaT7Provider.cs` (MIT) derived from XIBERIA HUB. Only protocol facts are
used; the interpreter in `engine/families/` is an independent implementation.
The per-device read policy in `engine/families/memory.py` (bounded trial rounds,
remembered working read, retirement after anomalies, vendor-software
stand-aside) follows the behaviour BrimDeck documents in
`docs/zh-CN/devices.md`, reimplemented without copying code.

The optional desktop battery widget (`scripts/DesktopWidget.cs`,
`scripts/DesktopDisplayWatch.cs`, `scripts/LayeredSurface.cs`) conceptually
references [MoFeng2223/BrimDeck](https://github.com/MoFeng2223/BrimDeck)
(Apache-2.0) for user-facing compact forms, four-edge docking, and fullscreen/
maximized auto-hide behaviour, and is independently implemented in WinForms and
Win32 without copying WPF source code.

## Additional Clean-Room Protocol References

- **[Sapd/HeadsetControl](https://github.com/Sapd/HeadsetControl)**（`GPL-3.0`）：仅参考公开 HID 协议事实，由本项目以 Python/C# 独立 Clean-Room 实现，未复制、链接或分发任何上游代码（涵盖如 Astro A50、Audeze Maxwell、EPOS H3PRO Hybrid、HyperX Cloud II Wireless、Logitech G522 / PRO X 2 / PRO X 3 LIGHTSPEED 等耳机协议参考，详见 `docs/upstream-licenses.md` 与 `engine/upstream-protocols.md`）。
- **`battery-hub`**（`MIT`，[battery-hub/battery-hub](https://github.com/battery-hub/battery-hub)）：部分国产键鼠协议事实交叉核对了社区 MIT 许可项目 `battery-hub` 的公开记录，由本项目独立实现并受限于运行时描述符证明与只读防火墙（对应来源标注保留在 `engine/families/builtin/` 各方案族 JSON 文件中）。
- **[ferloom/Wireless-Device-Battery-Monitor](https://github.com/ferloom/Wireless-Device-Battery-Monitor)**（BatteryHub v2.6，`GPL-3.0`，与本项目 `AGPL-3.0-only` 兼容）：以 Clean-Room 方式参考其敏感耳机接收器限频退避模型（`ReceiverRateGate`）、部分外设公开 HID 协议事实（如 `1D57:FA65` 假 100% 防护、`0C45:FEF9` Sonix 33B/65B 设备信息帧、`372E:106C` 被动 `FE 05` 推送、AULA SC580SE `248D:5B5F`、BIGBIG WON `413D:2104`、GameSir `3537:1098/103E/0575/100B/10C6`、BenQ ZOWIE `04A5:800A/8008`、HyperX Cloud Flight 2 `03F0:0AC1` 被动监听、Sony INZONE H9/H7 `054C:0E53` 串口 HCI、CHERRY XTRFY M50 Wireless `046A:01D3` `FFA0:0002` `A0 02`→`A1 02` 帧、EWEADN GS01 `3151:5031` Rongyuan 映射、AULA A7Pro/X5 `38A6:0001/28F9`、BY-tech `372E` 鼠标族、SXS W910 `B6A4:4101`、Darmoshark M3 PRO `1915:0725/0734/072D`、Royal Kludge MG6 Pro `2E3C:00A5/00A6/00E5/00E6`、`24AE:1205/1211` Rapoo 纯被动 `FF00:0002` `0xBB` 路由与 `1532:051E` Razer Nari Essential Feature `0xFF` 共享协议等）、Apple AirPods/Beats BLE Continuity 广播被动解码（亦交叉核对开源项目 `AirPodsDesktop` `AppleCP.h` 公开报文格式）以及 Windows Phone Link 开始菜单 Adaptive Card 只读解析规则，全部由本项目以 Python 独立实现并严格受限于本仓描述符证明与只读防火墙，未复制或分发任何上游源码（`1532:051E` / `051C` 报文亦参考 `Modzeleczek/RazerNariBatteryLevel` 与 `MoFeng2223/BrimDeck` `RazerHeadsets.cs` 公开抓包事实）。
- **[s0ng1v/Octans](https://github.com/s0ng1v/Octans)**（`GPL-3.0`，与本项目 `AGPL-3.0-only` 兼容）：以 Clean-Room 方式参考其公开 HID/串口协议事实（如 Edifier 花再 Halo Space D1 `2D99:E049` `2E/2F` 帧、HECATE GX03 Ultra TWS `35BB:A217` `0xD0` 双耳电量帧、HECATE G3/G4 Max 底座版与 G3M/G5M Ultra CompX 映射、Sony INZONE H9/H7 `054C:0E53` 串口 HCI 校验），全部由本项目以 Python 独立实现并严格受限于本仓运行时描述符证明与只读防火墙，未复制或分发任何上游源码。
- **相关公开外设协议参考**：BIGBIG WON 手柄协议亦交叉参考 `deddroid/padtune`（`docs/PROTOCOL.md`），BenQ ZOWIE DW/U2 协议亦交叉参考 `IgnacioBarb/zowie-battery-tray`（`MIT`），HyperX Cloud Flight 2 被动帧亦交叉参考 `evren-oct/vigil-watt`，Sony INZONE H9/H7 串口 HCI 亦交叉参考 `janit88/InZoneH9Tray`，WLmouse 初代 Beast X 4K 有线版（`36A7:A888` `FF1C:0092` Report `0x04` `0x1A`）协议亦交叉参考 `Leonade112/battery-hub`（`GPL-3.0` `src/protocol/wlmouse.rs`）、`djnawara/mouse-gauge`（`GPL-3.0`）与 `OpenMouse-Project/mouse-protocol`（`MIT` `beast-x-4k.ts`），北通阿修罗 2 Pro 星闪（`20BC:511C` `AsuraNs` `02 00 00 10`）协议事实亦交叉参考 `MoFeng2223/BrimDeck`（`Apache-2.0` `src/BrimDeck.Core/Brands/Betop.cs`）；均仅提取公开协议事实并独立实现。
