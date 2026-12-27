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

Upstream attribution summaries are retained in `engine/upstream-credits.md` in
the release package. Full protocol research and model verification working notes
(`engine/upstream-protocols.md` and `engine/upstream-devices.md`) are maintained
in the public source repository rather than bundled into end-user packages. A
protocol implementation or a listed USB ID does not by itself establish hardware
validation.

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

- **2026-12-14 反馈补充**　VGN 蜻蜓王参考 battery-hub/battery-hub（MIT，`380f3ff5`）与 Octans（GPL-3.0，`498c9ba7`）。HECATE G2 MAX 无线版参考同一 Octans。AKG N9 Hybrid 参考 Octans、evren-oct/vigil-watt（MIT，`c97adc38`）及 MoFeng2223/BrimDeck（Apache-2.0，`ab230702`）。Ninjutso Sora V2 参考 ferloom/Wireless-Device-Battery-Monitor（GPL-3.0，`2137a340`）及 yunluoxincheng/Wireless-Battery-Center（GPL-3.0，`1e17372a`）。V7 Pro 满电回包参考 sdparklab/Voltide（MIT，`79df80ba`）和该项目 #64。SC580SE 参考 youmikk/X-Battery（GPL-3.0，`6477cead`）和公开设备样本。仅提取公开协议事实，独立实现和编写离线测试。厂商网页仅用于核对设备和协议，不分发厂商程序、脚本、SDK 或上游代码。[固定提交、文件与证据范围](engine/upstream-protocols.md#2026-12-14-issue-follow-up)。
- **2026-12-14 定向读取补充**：参考 [BrimDeck](https://github.com/MoFeng2223/BrimDeck/blob/ab23070250955c2282cf473e4fb6257d8b13561e/src/BrimDeck.Core/DeviceProtocols.cs#L1152-L1190)（Apache-2.0）、Octans（GPL-3.0，`498c9ba7`）中 K99 V3 有线设备记录，及 ASUS GearLink、Ulu Games WebDriver、Scyrox S-Center、迈从 M HUB 的公开协议行为。厂商软件未确认有开源许可；仅独立实现协议事实，不复制或分发源码、SDK、驱动或其他二进制。版本、哈希与适用范围见[来源表](engine/upstream-protocols.md#2026-12-14-static-driver-queries)。

- **2026-12-15 读取失败复核**：达尔优 EK75 接收器参考达尔优官方网页驱动 `dr.dareu.com` 的 `0042.json` 与 `js/device.js`。AKG N9 Hybrid 读取窗口参考 evren-oct/vigil-watt（MIT，`c97adc38`）。HECATE G2 MAX 参考 Octans（GPL-3.0，`498c9ba7`）。戴灵 G4 参考 [MouseDock](https://github.com/late-autumn-gif/mousedock/tree/16ae4a9e8e66ae27b09e5fc36e71f312c4191965)。HS6209 接收器鼠标参考 battery-hub（MIT，`679d47d1`）、[ferloom/Wireless-Device-Battery-Monitor](https://github.com/ferloom/Wireless-Device-Battery-Monitor/tree/48fbc8227766be839d123e6642cb097c55afd9c1)、[minghao680/mouse-battery-tray](https://github.com/minghao680/mouse-battery-tray/tree/c94144bdc24bfcabb01badbbcabcf36b30ecdfa3)（MIT）与 [ksanjeev284/acer-popgo-companion](https://github.com/ksanjeev284/acer-popgo-companion/tree/6a68a8d59cc68d70d33c198f4a503b6397183e6e)（MIT）。容源校验和回退、Glorious Model O Wireless、VGN V98Pro V3 有线与维咖 NUT21 参考 [BrimDeck](https://github.com/MoFeng2223/BrimDeck/tree/8a7ba42969811cd3b396adb8bfaf60811fc19aa7)（Apache-2.0）；MADLIONS MAD G 接收器参考 ferloom `src/drivers/mad_g.rs`。HECATE G5 Max 的 `ED 01` 限频唤醒参考 battery-hub（MIT，`679d47d1`，`table.js`/`tabled.js`）、ferloom `src/drivers/hecate.rs`（`48fbc822`）与 Octans（GPL-3.0，`a71ed0c`）。`1EA7:0064` 的控制传输发送方式参考 mouse-battery-tray（MIT，`c94144bd`）与 battery-hub `hs6209.js`。均只取协议事实，由本项目独立实现，未复制上游代码。

- **2026-12-14 接收器复核**：参考 [MouseDock](https://github.com/late-autumn-gif/mousedock/tree/16ae4a9e8e66ae27b09e5fc36e71f312c4191965)、[TeclaAPP](https://github.com/Klorenn/TeclaAPP/tree/9640525fe6b45ba52ddca1d3797ede2b0692d31c)、[dorsal](https://github.com/Zelozzzz/dorsal/tree/55f702fc70ce852228cf2c7d20173541e4f17420)、[PowerDock](https://github.com/jiazengp/powerdock/tree/1f9ad7272e3d037751db5eb1c7ee77623045bdc4)（均 MIT）、[nut108-driver](https://github.com/lie-jiu/nut108-driver/tree/b1f4dd576460eceafe0870cf7383ef91ff69d83b)（GPL-3.0）和 [nut108-signalrgb](https://github.com/lie-jiu/nut108-signalrgb/tree/70dce54935f8a81a3c2e906aa10d055f941aad31)（GPL-2.0）的设备标识、接口及电量报文事实。杜伽 Zeus Engine、SAVAGE Audio 和 iKF XearONE 仅作静态协议核对，无开源授权假设。独立实现，未复制、链接或分发外部代码、厂商二进制或固件。见[具体证据和边界](engine/upstream-protocols.md#2026-12-14-receiver-follow-up)。

- **[Sapd/HeadsetControl](https://github.com/Sapd/HeadsetControl)**（`GPL-3.0`）：仅参考公开 HID 协议事实，由本项目以 Python/C# 独立 Clean-Room 实现，未复制、链接或分发任何上游代码（涵盖如 Astro A50、Audeze Maxwell、EPOS H3PRO Hybrid、HyperX Cloud II Wireless、Logitech G522 / PRO X 2 / PRO X 3 LIGHTSPEED 等耳机协议参考，详见 `docs/upstream-licenses.md` 与 `engine/upstream-protocols.md`）。
- **`battery-hub`**（`MIT`，[battery-hub/battery-hub](https://github.com/battery-hub/battery-hub)）：部分国产键鼠协议事实交叉核对了社区 MIT 许可项目 `battery-hub` 的公开记录，由本项目独立实现并受限于运行时描述符证明与只读防火墙（对应来源标注保留在 `engine/families/builtin/` 各方案族 JSON 文件中）。
- **[ferloom/Wireless-Device-Battery-Monitor](https://github.com/ferloom/Wireless-Device-Battery-Monitor)**（BatteryHub v2.6，`GPL-3.0`，与本项目 `AGPL-3.0-only` 兼容）：仅作协议事实参考（包括敏感耳机接收器限频退避模型与外设公开 HID 协议事实，如 `1D57:FA65` 假 100% 防护、`0C45:FEF9` Sonix 33B/65B 设备信息帧、`372E:106C` 被动 `FE 05` 推送、AULA SC580SE `248D:5B5F`、BIGBIG WON `413D:2104`、MOJHON GALE2 `E2B7:122C`、GameSir `3537:1098/103E/0575/100B/10C6`、BenQ ZOWIE `04A5:800A/8008/8006/8005`、HyperX Cloud Flight 2 `03F0:0AC1` 被动监听、Sony INZONE H9/H7 `054C:0E53` 串口 HCI、CHERRY XTRFY M50 Wireless `046A:01D3` `FFA0:0002` `A0 02`→`A1 02` 帧、EWEADN GS01 `3151:5031` Rongyuan 映射、AULA A7Pro/X5/L5 `38A6:0001/28F9/2F1A`、BY-tech `372E` 鼠标族、SXS W910 `B6A4:4101`、Darmoshark M3 PRO/M3 Micro Pro/M2 PRO `1915:0725/0734/072D/073E/073F`、Royal Kludge MG6 Pro `2E3C:00A5/00A6/00E5/00E6`、LANGTU T75 `1A2C:A071`、Alienware AW610M `0461:4EC0/4E9D`、iKBC W200/W210 `1A81:1202`、`24AE:1205/1211` Rapoo 纯被动 `FF00:0002` `0xBB` 路由与 `1532:051E` Razer Nari Essential Feature `0xFF` 共享协议等）、Apple AirPods/Beats BLE Continuity 广播被动解码（亦交叉核对开源项目 `AirPodsDesktop` `AppleCP.h` 公开报文格式）以及 Windows Phone Link 开始菜单 Adaptive Card 只读解析规则，全部由本项目以 Python 独立实现并严格受限于本仓描述符证明与只读防火墙，未复制或分发任何上游源码（`1532:051E` / `051C` 报文亦参考 `Modzeleczek/RazerNariBatteryLevel` 与 `MoFeng2223/BrimDeck` `RazerHeadsets.cs` 公开抓包事实）。
- **[s0ng1v/Octans](https://github.com/s0ng1v/Octans)**（`GPL-3.0`，与本项目 `AGPL-3.0-only` 兼容）：以 Clean-Room 方式参考其公开 HID/串口协议事实（如 Edifier 花再 Halo Space D1 `2D99:E049` `2E/2F` 帧、HECATE GX03 Ultra TWS `35BB:A217` `0xD0` 双耳电量帧、HECATE G3/G4 Max 底座版与 G3M/G5M Ultra CompX 映射、Sony INZONE H9/H7 `054C:0E53` 串口 HCI 校验、VGN Siren V2 `391D:0010`、LeadJoy 天剑 Pro `4131:830A`、机械师 L8 系列 `369B:0043/0044/0054`、觅声 Alpha Pro `39A5:3FF1` 及 commit `d7a3fb0c` 御斧 ROYALAXE `25A7:2420` `0x83` BIT7 与传统荣源 `0xFB` 回退协议事实参考），全部由本项目以 Python 独立实现并严格受限于本仓运行时描述符证明与只读防火墙，未复制或分发任何上游源码。
- **[wch2012asd/BLPowerBattery](https://github.com/wch2012asd/BLPowerBattery)**（`MIT`，commit `1d682bdb2865471aff2ab037fa3d16d3b9a6d3aa`，`src/blpower/vendor_battery.py` 与 `docs/changelog.md`）：Clean-Room 提取机械师 L8 系列（VID `0x369B`，`FFA0:0002`，`A0 50 -> A1 50` 电量字节 `[8]` 协议事实与实机对照结论），独立实现于 `engine/providers/machenike_iton.py`，未复制源码。
- **[BruceZhang1993/open-inphic-driver](https://github.com/BruceZhang1993/open-inphic-driver)**（`MIT`，commit `834ee5f55630b14307abec76ed13e5c76ec805b0`，`open_inphic/hid.py` 与 `docs/x9-pro-protocol.en.md`）：仅提取 `32C2:0027`（OnMicro HS6219 / BYKC6239）接口 2 `FF0F:0001` Report `0x0E` 只读 `0E 20` 电量/充电/在线状态公开协议事实并独立实现于 `engine/families/builtin/inphic_hs6219.json`，未复制或分发任何上游源码。
- **[patyhank/linzone-hub](https://github.com/patyhank/linzone-hub)**（userspace 与技术文档为 `MIT`，`kernel/hid-inzone-battery-dkms/` 为 `GPL-2.0-only`，commit `d12fe2376193aecf9caec1a438369c75b1aa173a`）：仅作协议事实参考（`docs/INZONE_Hub_Technical_Reference.md`、`internal/protocol/kbm.go` 与 `hid_inzone_battery.c` 中公开的 Sony Protocol A 键鼠只读 HID 电量协议事实 `054C:0FAE`/`054C:0FAF` `0x03A0`/`0x04A0`/`0x09A0`），由本项目以 Python 独立实现并受限于运行时描述符证明与 `hid_guard` 只读白名单，未复制或分发任何上游源码。
- **[JMechan/wirebatt](https://github.com/JMechan/wirebatt)**（`MIT`，commit `1e81a5c2ea3f18dc12eb3b316b550485b4e01224` 与 `50d0ef07f662bbdd2274784a55b3dfffb97e4eec`）：以 Clean-Room 方式参考 `src/protocols/leadjoy_zhiwan.rs` 与 `src/devices/leadjoy.rs` 中公开的 LeadJoy 天剑 Pro / Xeno Pro（`4131:830A` `FF80:0001`）`zhiwan_usb` 只读 `0x0E` 帧格式与 MessagePack 字段定义，由本项目独立用 Python 实现并受限于本仓描述符证明与写防火墙，未复制任何上游源码。
- **[EvanRar/Volti](https://github.com/EvanRar/Volti)**（`GPL-3.0-or-later`，commit `868a7263947d65d731e73e18355a3aee70c6b6b7`，`crates/volt-core/src/protocols.rs`）：仅作协议事实参考（VGN Siren V2 `391D:0010` 公开 HID 电量协议事实），未复制或分发任何上游源码。
- **[1gcat/BatteryTool](https://github.com/1gcat/BatteryTool)**（`GPL-3.0`，commit `cd7dc1ad2efe1c3affba8bb781e5a18d001c4c94`，`BatteryTool.Core/BatteryProtocol.cs`）：仅作协议事实参考（CHERRY MX 2.0S `046A:01AC` Col04 `04 20 00 1A 06` 查询与错误状态字节），未复制或分发任何上游源码。
- **[OpenRazer](https://github.com/openrazer/openrazer/tree/a5b8804ffa90cbe2fdbbec4ce7c697dc0a8cbc17)**（`driver/razermouse_driver.c` 标注 `GPL-2.0-or-later`，PR #2975，commit `a5b8804ffa90cbe2fdbbec4ce7c697dc0a8cbc17`）。本项目参考 `driver/razermouse_driver.h`、`driver/razermouse_driver.c` 和 `driver/razerchromacommon.c` 中 Basilisk V4 Pro 设备编号、事务号与只读电量协议事实，独立实现 Python 读取器，未捆绑上游驱动或源码。
- **[yleshchuk/zowie-battery](https://github.com/yleshchuk/zowie-battery)**（`GPL-3.0`，commit `611828d66bb082c973d809ee514a48094b69992e`，`plasmoid/contents/code/zowie_daemon.py`）：仅作协议事实参考（BenQ ZOWIE EC-CW `04A5:8006`/`8005` 公开 HID 电量协议事实），未复制或分发任何上游源码。
- **[livvaa/AulaToolkit](https://github.com/livvaa/AulaToolkit)**（`GPL-3.0`，commit `db2f41924b70333738757c98c1582716c7c66992`，`src/shared/protocols/incott.ts`、`src/shared/models/sc900.ts`）：仅作协议事实参考（Incott / AULA SC900 `093A:522C`/`622C` Input `0x09` 打包电量协议事实），未复制或分发任何上游源码。
- **相关公开外设协议参考**：BIGBIG WON 手柄协议亦交叉参考 `deddroid/padtune`（`docs/PROTOCOL.md`），MOJHON GALE2（`E2B7:122C`）协议事实亦参考 `evren-oct/vigil-watt`（`MIT`，commit `c97adc389b60b0e945a62cddacbaaace39887723`），BenQ ZOWIE DW/U2 协议亦交叉参考 `IgnacioBarb/zowie-battery-tray`（`MIT`），HyperX Cloud Flight 2 被动帧亦交叉参考 `evren-oct/vigil-watt`，Sony INZONE H9/H7 串口 HCI 亦交叉参考 `janit88/InZoneH9Tray`，WLmouse 初代 Beast X 4K 有线版（`36A7:A888` `FF1C:0092` Report `0x04` `0x1A`）协议亦交叉参考 `Leonade112/battery-hub`（`GPL-3.0` `src/protocol/wlmouse.rs`）、`djnawara/mouse-gauge`（`GPL-3.0`）与 `OpenMouse-Project/mouse-protocol`（`MIT` `beast-x-4k.ts`；另 `AGPL-3.0` `93c4cc601d448ea481eb59d7b785eec75ae16ec2` 用于 GravaStar `3554:F54B` 与 Incott `093A:522C` 协议事实参考），北通阿修罗 2 Pro 星闪（`20BC:511C` `AsuraNs` `02 00 00 10`）协议事实亦交叉参考 `MoFeng2223/BrimDeck`（`Apache-2.0` `src/BrimDeck.Core/Brands/Betop.cs`），Razer BlackShark V3 Xbox（`1532:0A58` / 有线 `1532:0A51`）协议事实交叉参考 `MoFeng2223/BrimDeck`（`Apache-2.0` `src/BrimDeck.Core/Brands/RazerBlackSharkV3.cs`）、`A1mAssist/OpenSynapse`（`AGPL-3.0` `docs/HEADSET_TRANSPORT_MATRIX.md` 与 `RazerValkyrieHeadsetProtocol.cs`）与 `Couiz/rztray`（`MIT` `crates/rzproto/src/catalog/gen/audio.rs`），Langtu T87-2.4G（`0C45:FEFE` `sonix-aa55`）接收器映射与 `GET_DEVICE_INFO` 电量字节位置参考 `BakulBd/OpenKey`（`MIT`，`packages/devices/src/maker-app.json` 与 `match.ts`）；均仅提取公开协议事实并独立实现。
- **[OpenMouse-Project/mouse-protocol](https://github.com/OpenMouse-Project/mouse-protocol/tree/da38edb512abda0cabde626f6f60c0aab914e8ae)** (`AGPL-3.0`, commit `da38edb512abda0cabde626f6f60c0aab914e8ae`; `src/razer/codec.ts`, `src/razer/devices.ts`, `src/razer/v4.ts`, `src/drivers/razer/hid.ts`, `src/drivers/razer/viper-v4-pro-hid.ts`, `src/keychron/index.ts`): protocol facts for Razer polling-rate read/write and the Keychron M6 / Link-KM status report. Independently written in Python in `engine/providers/razer.py`, `razer_v4.py` and `keychron.py`; no upstream source is copied.
- **[OpenMouse-Project/keyboard-protocol](https://github.com/OpenMouse-Project/keyboard-protocol/tree/93160d97c15a0169440eac005f116e72a60f5742)** (`AGPL-3.0`, commit `93160d97c15a0169440eac005f116e72a60f5742`; `docs/aula-hfd-support.md`, `src/aula/transport.ts`, `src/aula/index.ts`, `src/drivers/aula/hid.ts`): protocol facts for the AULA MINI60HE MAX layout and backlight blocks. Independently written in `engine/providers/aula_keyboard.py`; no upstream source is copied.
- **[OpenRazer](https://github.com/openrazer/openrazer/tree/d2ef6275b0a4b8accc30df10993dd0c2ed7f26dd)** (`driver/razermouse_driver.c` is marked `GPL-2.0-or-later`, commit `d2ef6275b0a4b8accc30df10993dd0c2ed7f26dd`): used only to cross-check the Razer polling-rate commands, divisors and transaction ids above; no driver code is copied.

## Motion & Tactile Interaction References

- **[Qikasang/usb-checker](https://github.com/Qikasang/usb-checker)**（`MIT` License，© 2026 petter Q）：仅在概念与公开 Win32 USB Hub IOCTL 协议事实层面参考其免管理员读取 USB 端口速度/集线器层级/`bInterval` 中断端点轮询周期、前台输入高亮认亲以及回报率测试预热段/稳态稳定度思路，全部由本项目以 C# WinForms 独立 Clean-Room 实现（`scripts/UsbLinkInspector.cs`、`scripts/PeripheralHealthTesterDialog.cs`、`scripts/ControlCenterForm.Devices.cs`），未复制或捆绑上游 WPF/.NET 8 源码、图标或外部 `battery-hub` JS 包。
- **[xiaxia-motion/xiaxia-motion-library](https://github.com/xiaxia-motion/xiaxia-motion-library)**（`MIT` License）：本项目物理控件交互手感与弹簧阻尼参数（`21-diffuse-pass` 焦点态 3D 视差倾转与全息高光、`26-switch-apple` 开关按压微拉伸与释放回弹、`28-volume-braun` 静音键下沉阻尼反馈、`33-slider-snap` 离散档位磁吸阻尼与松手提交机制）仅在概念与物理参数层面参考该 MIT 许可项目，全部由本项目在 `scripts/SpringPhysics.cs`、`scripts/ControlCenterWidgets.cs`、`scripts/DesktopWidget.cs` 与 `scripts/SupporterHonorDialog.cs` 中以纯 C# WinForms / GDI+ 独立 Clean-Room 实现，未引入或分发任何 WebView2、WebGL、JavaScript/TypeScript 或 CSS 上游源码；已依据 MIT 条款在 AGPL-3.0-only 本项目中保留归属声明。

## Pixel Companion Sprites (v2.3 P7 voxel sheets)

The six P7 v5 pixel-companion sprite sheets shipped as `assets/ui-v2/p7-pet-<id>-voxel64-sheet.png`
(384x256 RGBA, 6 states x 4 frames, re-modelled as coarse 64x64 voxel renders with the Lospec
`Cyberpunk Neons` / `Endesga 32` / `Sweetie 16` palettes) are derivative works of the characters below.
Each keeps its upstream license; the project's AGPL-3.0-only license does not replace it.
Source record: P7 `ATTRIBUTION-V5.md` (2026-12-27).

| Sprite | Character | Upstream | License | Changes |
| --- | --- | --- | --- | --- |
| `slime` | Plasma slime | [Animated Slime](https://opengameart.org/content/animated-slime) by **Calciumtrice** (OpenGameArt) | [`CC-BY 3.0`](https://creativecommons.org/licenses/by/3.0/) | Re-voxelised (12x10x9), recoloured, re-rendered as a 6-state sprite sheet |
| `panda` | Neon panda | [tonybaloney/vscode-pets](https://github.com/tonybaloney/vscode-pets), artwork by **Jessie Ferris** | `MIT` | Re-voxelised (24x32x11), recoloured, re-rendered |
| `crab` | Rust crab | [tonybaloney/vscode-pets](https://github.com/tonybaloney/vscode-pets), artwork by **Marc Duiker** | `MIT` | Re-voxelised (23x11x7), recoloured, re-rendered |
| `dino` | Dungeon dino | [kaplayjs/kaplay](https://github.com/kaplayjs/kaplay), **KAPLAY Team** | `MIT` | Re-voxelised (15x19x10), recoloured, re-rendered |
| `felikit` | Ice-blue cat | [jieyefriic/mochi](https://github.com/jieyefriic/mochi) | `MIT` | Re-voxelised (26x29x10), recoloured, re-rendered |
| `drakling` | Ice-blue drakling | [jieyefriic/mochi](https://github.com/jieyefriic/mochi) | `MIT` | Re-voxelised (23x27x9), recoloured, re-rendered |

- **CC-BY 3.0 attribution** (`slime`): "Animated Slime" by Calciumtrice, https://opengameart.org/content/animated-slime,
  licensed under Creative Commons Attribution 3.0 (https://creativecommons.org/licenses/by/3.0/). Modified: converted to a
  voxel model, recoloured and re-rendered by this project. No endorsement by the author is implied.
- **MIT notice** (`panda`, `crab`, `dino`, `felikit`, `drakling`): the copyright lines of each upstream repository's
  `LICENSE` file apply to the derived sprites, together with the MIT permission notice:

  > Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
  > documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
  > rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
  > persons to whom the Software is furnished to do so, subject to the following conditions:
  >
  > The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
  > Software.
  >
  > THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
  > WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
  > COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
  > OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
