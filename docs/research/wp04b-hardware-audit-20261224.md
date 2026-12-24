# WP-03 / WP-04B 静态核查记录（2026-12-24）

只做静态分析：读仓库代码、`upstream-protocols.md`、归档证据 `E:\AIArchive\Paseo\myfinder-atk-battery\evidence`（原 `.ai/evidence`）。没有运行任何厂商二进制，没有新增 HID 写指令。

## WP-03 结论

### #4015 MCHOSE G3 A（3837:4245）40% ↔ 80% 跳变（`engine/providers/mchose_g3v2.py`）

- 原因判断：`_read_frame` 只校验 `AA 30` 两字节帧头。M HUB（或别的读取器）与本程序共用同一 FF01:0010 句柄时，输入队列里可能留着上一轮的 `AA 30` 回包。本程序写请求后读到这份旧帧，就会显示旧电量。
- 修改：每次写请求前，以 1 ms 超时最多读空 8 帧残留。8 帧仍未读空就不写、不出读数。诊断行记录丢弃的帧数和帧头。
- 帧校验：保留 `AA 30` 帧头、字节 8 必须在 `1..100`、字节 9 只能是 `0/1`。G7（#8）与 Acer OKR239（PR #2004）的同一请求，回包字节 2 为 `A5`、5..7 为 `01 01 01`。但目前没有 G3 V2/G3 A 的实机回包，所以这些字段只写入诊断（`bytes 2..7`），不作为门槛，避免误伤。
- 跳变：同一接收器相邻两次原始值相差超过 20 时，只记一条 `battery raw jumped … reading kept` 诊断，读数照常发布，不丢弃、不平滑。

### `mchose_g3v2.py` L161（现 L188）`min(100, max(10, ((raw + 5) // 10) * 10))` 审计

- 依据：官方 M HUB `index-DDwiMk0D.js`（SHA-256 `028e27ac…77f2286`）@1219 的 `se`/`ce` 映射为 `0-14→10, 15-24→20, …, 85-94→90, 95-100→100`。`main-DCRwBIvm.js`（SHA-256 `40510280…bd25a446`）@286417 的 `BATTERY_LEVEL_ICON_MAP` 档位相同，在 @4630350 由 `BATTERY_RANGE_TO_LEVEL[getRange(x)]` 用于显示数值。
- 逐值比对 1..100：公式与官方映射完全一致（`max(10, …)` 对应 1..4→10；`+5` 对应 95→100、94→90）。原始值 0 在进入公式前已作为"无读数"处理，不会显示 10%。
- 结论：L161 符合官方 M HUB 档位，**不修改**。#4015 中"官方 30%、本程序 80%"的差距来自读到旧帧，与取整公式无关；取整误差最多 ±5。

### #4030 ML MX301_2.4G（A8A5:2255）固定 100%（`engine/providers/mchose.py`）

- 新增 `G7_STATIC_FULL_PRODUCTS = {"ml mx301_2.4g"}`，只对这一个精确产品名（忽略大小写和首尾空格）零打开、零写入，诊断里写明原因。
- `#4030` 描述符为 MI_02 FF01:0010 `i/o:00=65`（无编号），不是 `0xF0/64B`。所以该设备本来就不在 freq-c 分支，Scheme C 的拦截逻辑保持原样，未改动。
- `MCHOSE G7`、`2.4G Wireless Receiver`、`ML MX301`、`ML MX301_2.4G Pro` 仍走 `AA 30` 读法（已有单测覆盖）。

### #4019 XIBERIA T10（36F9:F001）假 100%（`engine/providers/families.py`）

- 原因：`t10_status`（`55 10 01`）静默时会回退到旧读法 `battery`（`55 65 00 00`）。旧读法在该系列上会固定回 `55 65 00 64`（与 T7 #2259/#2817 同一现象），回退一次后被记成工作读法，从此一直显示 100%。
- 修改：精确匹配 `36F9:F001` 且产品名为 `XIBERIA T10 Wireless` 时，只计划 `t10_status`。旧 `family-memory.json` 里 working 或 retired 记为 `battery` 的条目会被清理（同时重置轮次，状态查询立即重试），并写一条诊断。
- 不影响 T7 F008、K03S F016、K06S F002，以及同 PID 但产品名不同的设备（已有单测覆盖）。

### #4012 3554:FA09 通用 4A（`engine/providers/mchose_by_keyboard.py`）

- `parse_generic_reply` 只接受完整 20 字节 `13 4A 01 00` 帧、拒绝请求回显，电量必须在 `1..100`。它会把固件回的 `0x64` 当成 100%，这是 VGN HUB `isBeiyingDongle → ds → getBatteryInternal` 对 FA09 不做型号门槛的同一解释。
- `#3783/#3788/#4012`（Ausdom H87+、重力星球 K1 life）是长期固定 100% 的负向观测，但没有任何官方驱动或抓包能区分"真满电"和"占位 0x64"。仓库里已有 18 款经实机验证的 FA09 键盘也走这条路径。
- 结论：证据不足，**不收紧**，记为待补官方驱动或 USBPcap。用户可以用下面的单设备开关自行停用。

### 单设备"此设备读数不准（停用实验性匹配）"开关

- 入口：设备卡片右键菜单（`ControlCenterForm.Devices.cs`，新增 4 行调用），只对引擎标记 `canDisable` 的方案族卡片显示。
- 实现：`ControlCenterWidgets.cs` 的 `FamilyInaccurateMenu`，复用现有 `TrayContext.StopFamilyDevice`。持久化走 `FamilyMemoryStore.RecordDisable`，按设备 memoryKey 写入 `family-memory.json` 的 `disabled`，可在"设置 → 已停止读取的设备"中恢复。
- busy 场景：其他方案族操作进行中时，弹出明确提示"另一项读取设置正在处理（busy），请稍后再试；本设备暂未停用"，不会静默无响应。
- 文案通过 `Localization.T(key, 中文兜底)` 内联，没有改 `TrayApp.cs` 和 `Localization.cs`。翻译键名：`menu.family_inaccurate`、`.busy`、`.title`、`.confirm`。
- 局限：开关只覆盖声明式方案族读取器（`families`）。`mchose_g3v2`、`mchose_by_keyboard` 等独立读取器的卡片不会出现这个菜单项；要覆盖它们，需要引擎侧新增按 provider 停读，属于后续工作。

## WP-04B 七项硬件静态核验

| 议题 | 设备 | 现状 | 结论 |
| --- | --- | --- | --- |
| #4028 | GANSS GS3101T-PRO 2.4G 0C45:FEFE ver 0147 | 没有读取器认领；MI_03 FF60:0061 33/33B 无编号，与 GS3075T（#3314）、狼途 T87 同布局 | 缺口：归档里没有 `ganss.driveall.cn` 的 bundle。FEFE 上 `20 01` 和 `AA 10 18 00` 两种接收器都有，无法确定这款用哪种，不盲写 |
| #4028 | INPHIC IN9v3 249A:5C2F | `aula_sc360se` 认领；`topology.py:1239` 要求 MI_02 双向 `{"0":33}`，#4028 的 MI_02 0001:0000 缺报告尺寸证明，所以零发送 | 官方 Inphic Mouse 1.0.2.8 `config.xml` 精确绑定 `VID_249A&PID_5C2F&MI_02`；但 `Inphic Mouse.exe` 未解包，`00 10`/`C0 01` 字节没有静态确认。登记 researching |
| #4028 | busy | 代码里只有 `isolation.py` 的 `reader_busy`（已有请求在途）和 Razer `busy_timeout`；#4028 诊断里没有 busy | UI 侧补了明确的 busy 提示（见上文开关） |
| #4024 | MINI 60 HE PRO Dongle 0C45:FEFE ver 0138 | `aula_keyboard` 发一次 `AA 10 18 00`，回包取 `reply[25]`，结果是"无有效回包" | AULA HUB `GET_DEVICE_INFO=16`、`t[17]` 与现有读法一致；没有 0138 的抓包，`20 01` 回退只是类比 X87 Pro/AK980。不改，静默也可能只是键盘休眠 |
| #4029 | HECATE G3 无线 35BB:A220 | 没有读取器认领；MI_03 Col03 FF02:0002 Report D0 64/64（G2 MAX 的 D0 在 Col02） | 布局与 G5 Max/G2 MAX 相似，但没有任何来源提到 A220；`hecate-1.2.0` 只解包了外壳。登记 researching，不盲写 |
| #4020 | XIBERIA K03S 进阶版 36F9:C010 | 没有方案族收录；FF90 只有输入，FF82 Report 41 64/64；用户实测三种查询都无回包，被动监听 8 秒 0 帧 | INF 里的 `SAMSfpu_36F9C010.dat` 是音频 APO 数据，与 HID 无关。登记 no-evidence，待 USBPcap |
| #4007 | MG68 MAX 3151:5038 | `rongyuan.json` 的 F7 只读电量，61% 读数正常 | EPOMAKER HUB 的 F7 帧定义没有充电位；充电只在 0x82 GET_BATTERY（`B[2]`），要走 F6/F7/FC 多次写代理链，语义只有 UI 推断。不改 |
| #4027 | 北通盘古 20BC:5162 | `betop.py` 有 5160/5163，没有 5162；该设备是 MI_04 FF80:0001 Report 02 64/64，与 `betop.py` 的 00FF/FF00:0003 不同 | 不能套用 `02/15` 查询。登记 no-evidence |
| #4009 | MelGeek PYRAMID_DONGLE 3854:0302 | 没有读取器认领；MI_02 FF60:0061 65/65（QMK raw HID 形态） | 缺 MelGeek Hive bundle。登记 no-evidence |
| #4010 | 狼蛛 SC680 1D57:FA60 ver 0108 | `fa6x_passive` 只被动监听 `03 {10|91} 40 01 <pct>`，结果是"没有有效电量通知" | 非 8K 版 SC680 的型号字节未知，`SOAI.exe` 不在归档。缺原始帧 |
| #4011 | RK R98（3554:FA09 Compx ver 2007） | 由 `mchose_by_keyboard` 通用 4A 认领，unavailable | 仓库里的 R98 Pro 只有 258A:01BB/0233，没有 RK 在 FA09 上的协议；RKR75 静态核查也没找到电量指令。缺口 |

本轮七项都没有拿到可直接实现的精确协议证据，所以没有新增 C 级读取器。249A:5C2F、35BB:A220 登记为 researching；36F9:C010、20BC:5162、3854:0302 登记为 no-evidence（`.github/triage/device-status.json`）。
