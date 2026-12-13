# 中断、遗漏与待适配的 50 个编号复核（2026-12-14）

基线 `f62fcd4`，范围为 12 月 13 日调查中断的 6 项、漏查的 4 项及另外 40 项。计数单位是原反馈的 VID:PID 与使用情形，不是设备台数。此表是本地源码阶段记录，未发布，未做本轮实机测试。

- 第一轮至 `c84d26f` 覆盖 3 个原目标，另有同号的 Reload。第二轮复核剩余 47 个，新增 **4 个原目标 C 候选**（K330W、G4、TR50、G75 V2 有线），另有 **3 个条件分支**，不计作原反馈已覆盖。
- 按编号合计：**7 个原目标有候选，43 个仍未确认对应路径**。后者分为共用型号待核 1、其他固件 2、身份或是否有电池待核 5、缺协议 8、连接方式或芯片不符 12、有反证或已撤回 14、来源受阻 1。G4 不覆盖同号 G3；K330W 无推送就没有读数。没有任何一项因离线通过改标实机已验证。
- [第一轮协议依据](../upstream-protocols.md#2026-12-14-static-driver-queries) · [第二轮来源与边界](../upstream-protocols.md#2026-12-14-receiver-follow-up) · [主动查询回归](../tests/test_driver_queries.py) · [杜伽零写回归](../tests/test_durgod_passive.py) · [模拟 Windows 拓扑](../../tests/test_topology_cache.py)。

## 中断 6 项

| VID:PID | 设备或线索 | 结论 | 依据、边界或重启条件 |
| --- | --- | --- | --- |
| 2D99:A063 | 漫步者 Halo Soundbar | 核对身份 | TempoHub 1.3.4 产品表 `11673:41059`，说明书为 5V/1A 外部供电，未见电池规格。#2761/#1645 是同机其他设备反馈。除非证实有内置电池，不作电量适配。 |
| 2F68:8041 | 杜伽 Infinite Link / K330W | C 候选 | #632/#1840；仅 Infinite Link MI_02 FFC2:0002 的 64 字节上报，帧内须为 01C1、设备状态 1。无主动查询；是否脱离 Zeus 仍推送待实机。 |
| 32C2:FF00 | 黑峡谷 Q5 / Q5 Pro | 缺协议 | #1398/#2069/#2399；驱动中 Q5 = DK771。FFA0 与 FFB5 集合都在，尚无该键盘上 B5 电量字段或命令依据，不能用鼠标规则。 |
| 3554:FB35 | 红龙 G53 Ultra / Ulu Games Reload | 配对待核 | #1479 的 `2.4G Wireless 8K Receiver` 新增条件路径：同父接口、双向 08/17、前后配对型号一致且在线。尚不知 G53 Ultra 是否命中；独立的 `Reload` 电压估算不算原反馈。 |
| 3654:4255 | 戴灵 G3/G4 | C 候选 | #2812 的 DaiLingG4 限 MI_03、00/65 和同父 MI_04 旁证。#2818 的 G3、#2820 所涉 02/64 不走此路，不重试原失败命令。 |
| 36EB:1074 | 野蛮部落 TR50 | C 候选 | #2893；正常控制器 2/5 的静态调用均落在 02/64 同一读取函数。限制 GTAI、版本、产品名和两条正常模式集合；不接受升级身份与仅充电标志。 |

## 遗漏 4 项

| VID:PID | 设备或线索 | 结论 | 依据、边界或重启条件 |
| --- | --- | --- | --- |
| 1CA6:1C2C | 前行者 DK68 Pro | 核对身份 | #1303 同机出现，FFB0:0001 仅能证明存在，缺该连接模式有电池及可读证据。 |
| 362D:132B | SKN 有线 | 反证 | 见 [#717 复核](../../docs/pr-review-2026-11.md)。已见回显或无应答，缺有效电量回包，不借用其他 VID 的 132B 或鼠标指令。 |
| 38A6:2712 | 狼蛛 F87 Pro V2 C 有线 | 反证 | #2738/#2763：旧值恒为 16%，已退役；0C45:FEFC 是另一条无线路径，须有随电量变化的有线字段才重评。 |
| 395A:000A | Scyrox V12M Ultra 接收器 | C 候选 | #615 与 S-Center 1.0.49 对应。只认完整产品串、FF00:0002 和 08/64，核对电量、离线和充电标志。 |

## 其余 40 项

| VID:PID | 设备或线索 | 结论 | 依据、边界或重启条件 |
| --- | --- | --- | --- |
| 040B:F779 | 竹林鸟 ZG2 2.0 | 反证 | ZhuAudio 2.1.0 无该模式的电量路径。Octans 的同号记录是 VGN Siren V2，不向 ZG2 发送。 |
| 054C:0E4C | Sony INZONE H9/H7 | 模式不同 | #2217 的 PS5 档缺 PC 端串口。PC 档另走已有 054C:0E53；未证明同号 HID 读法。 |
| 05AC:0256 | 黑吉蛇 DK100 / DK84 | 缺协议 | #2065/#2531；缺对应固件的电量请求与已知百分比回复；不同于 024F。 |
| 062A:38CF | MosArt / 黑峡谷 X5、X3 | 缺协议 | #2223/#2888；FF41:FF41 29/4 字节，缺该接收器的指令或推送格式。 |
| 062A:4180 | 机械师 M7 | 模式不同 | #2698；两款官网包绑定 258A:002E/002F 且关闭电量项。需要实际 MOSART 版驱动或状态帧。 |
| 0B05:1A05 | ROG Strix Scope RX TKL | 模式不同 | #1668；G-Helper 与 HaloBattery 均排除有线 1A05，接收器 1A07 是另一编号。 |
| 0B05:1DB0 | ROG Gladius IV Ace USB | C 候选 | #1536；按 GearLink P729 USB 的鼠标电源查询，仅接受唯一且对应的双向报告。未证明哪种报告时零发送。 |
| 0C45:800A | 狼蛛 F98Pro V3 等有线 | 反证 | 厂商 1.0.0.1 只在模式 2 查询；Octans 的有线表项与厂商分支冲突，不用 05AC:024F 无线帧。 |
| 0D8C:0334 | iKF V11 Max | 其他固件 | #2917/#360 只有 02，仍不发送。仅给能证明 MI_03 FF02:0002 双向 55/64 的 iKF-V11 Max 增加 XearONE 读取候选；#871 与实际固件差异待核。 |
| 0D8C:0381 | 前行者 VX01 | 模式不同 | #2054；仅见消费控制 01、FD，缺驱动电量报告 55。 |
| 0E6A:0110 | iKF / THS326 等 | 模式不同 | #2577；现场无 55/64，不能按同名钛度 0D8C:035B 读取。 |
| 10D6:4801 | 西伯利亚 K03S 等 Actions 接收器 | 反证 | #2144/#2557；历史主动方案失效且撤销，保留 D 级零发送，须新固件协议证据。 |
| 1A2C:7680 | Semico / 狼蛛 S98 有线 | 反证 | S98 Beta 1.0.3.5 的有线路径只见配置切换等事件，未找到电量状态。 |
| 1A2C:7FFF | Semico / 狼蛛 S98 无线 | 反证 | #2802 的 AA 55 方案 11 次读取无响应；官方包未证实读取路径，需其他有效报文。 |
| 1A86:03AA | 沁恒 WCH 键盘接口 | 核对身份 | #159/#489；空产品串，与其他设备同时出现，需先证明所对应的无线外设。 |
| 2222:0059 | 未知复合接收器 | 核对身份 | #1154 同时有 1A2C:7FFF；未能唯一确认哪个是 S99，需分离设备身份。 |
| 248A:8373 | 京造 S2 / JZ M3 | 缺协议 | #1229；FF00:0000 与 FF01:0000，尚无可区分键盘和鼠标的独立读法。 |
| 258A:0112 | 柯芝 K75 有线 | 反证 | 官方配置未启用电量读取；需要不同驱动版本的实际电量调用。 |
| 25A7:FA70 | RK G68 / 红龙 TL84 等 | 模式不同 | #2064/#2267；只见 Feature 06 和输入 02，没有 battery-hub 分离读法需要的输出通道。 |
| 260D:0025 | 达尔优 A98 | 模式不同 | #2391/#2558；USB、经典蓝牙与 2.4G 接收器身份不同，当前驱动没有对应电量显示。 |
| 3151:3020 | 联想 M241 等 | 模式不同 | #2852 为 YICHIP FF00:000E，不是容源 FFFF:0002；ferloom 测试明确排除此 PID。 |
| 320F:5048 | IQUNIX Receiver | 缺协议 | #1484/#1803/#2455；FF1C:0092 不足以证明与其他 320F 键盘同协议。需该型号报告表和状态字段。 |
| 32C2:0018 | Acer OKB0A0 Plus 等 HS6209 | 缺协议 | #2696；FFB5:0001 为 8 字节 B5 接口，无该键盘查询证据，不移植鼠标指令。 |
| 342D:E51A | 维咖 NUT65 | 反证 | #2192；ferloom 的未验证 Sonix 名单与 LEKU 固件/VIA 证据冲突。需该固件正向电量样本，不按集合猜测。 |
| 342D:E554 | 维咖 NUT108 | 其他固件 | #2728 所见 NUT108 2.4G WIRELESS 只在现有 SignalRGB 状态扩展上支持。先确认类型，2E 仅收无线已连；原厂没有已证实的百分比路径，拒绝 USB 初始 100%。不改固件。 |
| 3554:FA08 | 狼蛛 M75 等蓝牙 | 模式不同 | #1483；蓝牙 13/20 缺可用系统电量或厂家读取证据，不能套 FA09 接收器。 |
| 35BB:A008 | 漫步者 HECATE G5 无线 | 缺协议 | Octans #71 未找到该型号 2.4G 读取；与 G5 Max 不同，不发送音效设置。 |
| 35BB:A009 | 漫步者 HECATE G2 Wireless | 反证 | #2253、battery-hub #380；驱动音效控制和被动无帧均未证明电量协议。 |
| 35BB:A209 | 漫步者 HECATE G2 另一版 | 反证 | 兼容清单 hecate_g2_35bb_a209_observed 已退役，保留零发送。 |
| 362D:D101 | SKN Wireless Link | 反证 | #2059/#2170；ferloom 含未实测条目，实机及原厂 VIA 路径未证实可读。与 D028 不同，不发 Sonix 或鼠标查询。 |
| 36B0:300E | EVO80 有线 | 模式不同 | 有线 VIA V3 无已知电量入口；无线模块内部有值不代表主机可读。 |
| 374A:A280 | 瓦尔基里 VK 99 Max V2 有线 | 反证 | #1998；VK HUB USB 分支直接写死 100%，不当成读数。A281 无线另有实现。 |
| 37D7:2814 | 飞智黑武士 5S Pro | 缺协议 | #1961；需 FFA0:0001 的实际报告及回包，不能拿 5 Pro 的分级算法或 APEX5 的格式替代。 |
| 3837:2020 | 迈从 K99 V3 有线 | C 候选 | #1415；只读 GLW 05 首块。M HUB 有线界面隐藏百分比；待确认 config[32] 是否随键盘电量变化。 |
| 3837:3016 | 迈从 G75 V2 | C 候选 | #380/#1346；PowerDock 提供精确型号、接口和上游 99% 回包。只选 FF00:0001 中 I/O/F = 8/0/520 的唯一端点，校验完整 06 87 回复头。3033 无线仍走 GLW。 |
| 38A6:273B | 狼蛛 NOVA98 有线 | 反证 | #2763；旧元数据路径已退役，不按固定字节读电量。 |
| 39A5:3D21 | 觅声白羊座 Pro | 模式不同 | #2744/#2842/#2964 为 Actions，实测 FF82 可见双向 41，FF90 只有输入 55 的编号证明，不是已支持的 XMOS。需要该版的电量事务证据，不按列表移植。 |
| 3A95:3EE3 | 觅声天蝎座底座版 | 模式不同 | #2255/#2880 为杰理 FF02，与已支持的 XMOS 版不符。两款觅声的厂商包原先遭系统隔离，未绕过防护。 |
| 9975:7000 | 英菲克 IN9 星闪 | 来源受阻 | #1209；精确版本下载返回 403，独立公开包和网页不含该编号。待可正常获取的对应版本或抓包。 |
| C216:0301 | 空名复合接口 | 核对身份 | #1945；不能据同机外设推断为怒喵，需先确定设备身份。 |

## 核查依据

交叉参考固定版本的公开实现与文档（只检索相关源码/资料，不代表已审计每个仓库的全部代码）：[s0ng1v/Octans@498c9ba7](https://github.com/s0ng1v/Octans/tree/498c9ba7b75b4e161818599ae7f31ebab4475171)、[ferloom/Wireless-Device-Battery-Monitor@2137a340](https://github.com/ferloom/Wireless-Device-Battery-Monitor/tree/2137a340ff11eed3028332d1a55cd2fdfa0ade3e)、[MoFeng2223/BrimDeck@ab230702](https://github.com/MoFeng2223/BrimDeck/tree/ab23070250955c2282cf473e4fb6257d8b13561e)、[OpenMouse-Project/mouse-protocol@bddd6c2a](https://github.com/OpenMouse-Project/mouse-protocol/tree/bddd6c2af7a1a22c38e24dc2a15a2cac08121bf9)、[Sapd/HeadsetControl@34831c9a](https://github.com/Sapd/HeadsetControl/tree/34831c9a8fe8bc05116f62025865802deeb128d1)、[battery-hub/battery-hub@380f3ff5](https://github.com/battery-hub/battery-hub/tree/380f3ff50d93180f4c17914bd7cb6097de326c77)、[EvanRar/Volti@868a7263](https://github.com/EvanRar/Volti/tree/868a7263947d65d731e73e18355a3aee70c6b6b7)、[HeyOkay/HaloBattery@3c325277](https://github.com/HeyOkay/HaloBattery/tree/3c325277767f73c5fe8ed639d0428bb901940454)、[seerge/g-helper@ddece35f](https://github.com/seerge/g-helper/tree/ddece35f5cb3b19b46ad88db1e06d3db036f511f)。型号表、未验证 PR、驱动有电量控件，都不是该接口读数有效的证明。表内无来源前缀的工单号指本项目。

对旧记录保留反证：[QMK/VIA 边界](qmk-via-battery.md)、[SKN 复核](../../docs/pr-review-2026-11.md)、[狼蛛旧有线路径退役](../providers/aula_f87v2c.py)。另核实 [英菲克公开实现](https://github.com/MRXie-zf/InphicBatteryTray-IN9/tree/b03cec796be91e42dca4eee7469094c857dd9d88) 仅能证明 248A:5B2E/5B2F；[飞智协议资料](https://github.com/Zeruh31/batterybar/blob/20c3eca797ee028797dd1144120932e8d03da3b9/docs/flydigi-protocol.md) 不覆盖 28xx；[HECATE 实现](https://github.com/yunluoxincheng/Wireless-Battery-Center/tree/1e17372a8f29ea6e63005c5d094d8cb81a32419a) 未支持 G5。未绕过访问拦截或系统隔离。
