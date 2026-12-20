# MyFinder Device Battery

<img src="docs/images/app-icon.png" alt="MyFinder Device Battery 冰川蓝双卡图标" width="96" height="96">

Windows 10/11 x64 上的多品牌无线鼠标、键盘、耳机与手柄电量显示工具；原生适配 MyFinder / MyDockFinder，亦可作为独立系统托盘应用与桌面电量插件使用。

> **快速下载（正式版 `v1.4.4` · 最新测试版 `v1.4.5-beta.4` · 开源免费无广告）**
> - **版本更新说明**：[正式版 `v1.4.4`](https://github.com/wushuai0802/myfinder-device-battery/releases/tag/v1.4.4) ｜ [最新测试版 `v1.4.5-beta.4`](https://github.com/wushuai0802/myfinder-device-battery/releases/tag/v1.4.5-beta.4) ｜ [全部版本日志 (`Releases`)](https://github.com/wushuai0802/myfinder-device-battery/releases)（GitHub 仅发布文字说明与源码，不附带 `.zip` 安装包）
> - **国内高速网盘直下**（四大网盘目录均**同步保留最新版本文件夹（目标版本 `v1.4.5-beta.4`）**，直接下载完整文件夹即可，无需纠结选哪个）：
>   - **夸克网盘**：[点击下载](https://pan.quark.cn/s/830cd77d3acc)
>   - **百度网盘**：[点击下载](https://pan.baidu.com/s/1q1AgkUwLMsf8ohr4Asol8Q?pwd=w787)（提取码：`w787`）
>   - **UC 网盘**：[点击下载](https://drive.uc.cn/s/bb1c3997ffb14?public=1)
>   - **迅雷网盘**：[点击下载](https://pan.xunlei.com/s/VP9CvwNUiYxJtPMf2IFQ0f5YA1?pwd=uigr)（提取码：`uigr`）
> - **外设卡片透明图片素材库（可选 · V1.2 · 262 张免水印透明 PNG，四网盘同步）**：[夸克网盘](https://pan.quark.cn/s/018a9a78cdc8) ｜ [百度网盘](https://pan.baidu.com/s/1abpEt_Xmo9ompO5c0cfQpg?pwd=j358)（提取码：`j358`） ｜ [UC 网盘](https://drive.uc.cn/s/dfac4eaa66bb4?public=1) ｜ [迅雷网盘](https://pan.xunlei.com/s/VP9DghgphqGqpcv6IelIwHx9A1?pwd=8u8j)（提取码：`8u8j`）（含 16 张原创 3D 极简/赛博通用模板 + 246 款热门鼠/键/耳/手柄透明图，适配 `v1.4.4` 及以上版本，解压后直接拖入控制中心设备卡片即可换图）

当前源码版本 **1.4.5-beta.4**（最新正式版 **1.4.4**），适用于 Windows 10/11 x64。原生界面使用系统 .NET Framework，发行包内置设备读取组件，无需用户安装 Python、厂商驱动或填写 VID/PID。

`1.4.5-beta.4` 在 `1.4.5-beta.3` 基础上新增华硕 `ROG Azoth 96 HE` 有线模式（`0B05:1C10`，#3557）与 `EXX Alpha 6`（`3554:FB63`，#3558），修复雷蛇 `BlackShark V2 HyperSpeed` 有线+无线双卡折叠（`1532:056E` → `0565`，#3504）及停用前行者 `EWEADN` `A8A5:2255` 假 100% `freq-c` 分支（#3523/#2863），修复关闭「设备休眠 / 离线时隐藏」后超 300s 消失并新增右键隐藏设备子菜单（#3506），新增任务栏休眠 / 离线可选淡色显示上次电量（#3541），并同步升级外设卡片透明图片素材库至 **V1.2（262 张 / 246 款单品，界面文案 `260+`）**；`1.4.5-beta.3` 新增黑鲨 `Black Shark JoyBuds Plus`（`3654:4255`，#3493）纯 Python 进程内 WinRT 被动 BLE `0x05D6` 三电量读取（零外部 `.exe`、兼容 `bit7` 充电位）与赛钛客 / 美加狮 `Mad Catz R.A.T. 9`（`0738:1709`，#3347）原生 Saitek SST 只读 IOCTL 读取（零外部 DLL、`300ms` 双 `0` 防抖），并完善 `triage:awaiting-confirm` 14 天自动结案工作流；`1.4.5-beta.2` 新增觅声白羊座 Pro（`39A5:3D21`，#3464）声明式方案族、英菲克 `IN9 PRO`（`1D57:FA60` 型号 `0x42`，#3456）窄边界被动监听、达尔优 `A950 Air`（`260D:1175` `ver=0300`，#3477）内存只读 `HidP_InitializeReportForID` 报告证明、狼蛛 `SC680 Double 8K`（`0x91`）与 `FA60` 窄边界支持（#3481、#3460）、迈从 V3 退让诊断与 `MagDock`（`3837:1012`）静默忽略（#3459、#3468），并带来控制中心内置四网盘外设素材库入口（素材库同步扩充至 **V1.1 · 188 张**）、Win10 任务栏左侧防误判拥挤隐藏（#3462）、20% 低电量提醒边界与三模式联动（#3474）、支持者一键直连更新自动重试（#3466）及设备一键带信息反馈（#3469）；`1.4.4` 完整合卷 `1.4.4-beta.1` ~ `beta.4` 并带来自定义卡片真机图片、小眼睛 240ms 退场动画与未读设备解耦（完整列表见 [CHANGELOG](CHANGELOG.md)）。新增与调整的设备及 DPI 支持仍为 **C 级（待实机验证）**；同名设备可能使用不同接收器或固件。

---

## 核心亮点

| 维度 | 能力概览 |
| --- | --- |
| **开箱即用设备覆盖** | 内置 **134 个读取器** 与 **64 个声明式方案族**，叠加 AirPods BLE 原生 WinRT 三电量、Windows Phone Link 手机电量、蓝牙系统属性、XInput 手柄与标准 HID 电量字段；插入接收器或蓝牙配对即可识别，不虚报百分比。 |
| **安全只读防火墙（`P0-3`）** | `GuardedHidDevice` 运行时写防火墙 + 精确 VID/PID 与物理父设备隔离 + 运行时报告长度逐项证明；被动设备零写入，绝不发送配对、改键、灯效或固件指令。 |
| **多形态桌面呈现** | 环形 / 电量条 / 网格 3 种主面板布局（浅/深双色、4 套配色、Per-Monitor V2 高 DPI）；最多 4 个托盘分组图标；1–6 台任务栏左/右/顶/底电量浮层；透明桌面小组件与 `MyFinderSkinWidget.exe`（15 套内置皮肤）。 |
| **快捷音频与混音台** | 共用系统音量滑块、扬声器/耳机一键切换、麦克风静音、全局热键与 Per-App 应用级音量混音器，支持自定义绑定物理音频端点。 |
| **免账号反馈与签名网盘更新** | 程序内加密提交反馈并在「我的反馈」追踪回复（无需 GitHub 账号，双线故障转移 + 自动去 EXIF 截图）；更新检查拉取离线 RSA-3072 防回滚签名的 Manifest v2 清单并直达夸克 / 百度 / UC / 迅雷四网盘完整文件夹。 |

---

## 下载与三步上手

### 1. 获取发行包

- **GitHub 版本公告**：[正式版 `v1.4.4`](https://github.com/wushuai0802/myfinder-device-battery/releases/tag/v1.4.4) ｜ [最新测试版 `v1.4.5-beta.4`](https://github.com/wushuai0802/myfinder-device-battery/releases/tag/v1.4.5-beta.4) ｜ [历史版本 (`Releases`)](https://github.com/wushuai0802/myfinder-device-battery/releases)（仅发布更新说明，不提供二进制包下载）
- **国内网盘高速分发**（**仅保留最新版本（目标版本 `v1.4.5-beta.4`）**，请直接下载整个完整文件夹，内含最新版程序及《版本更新说明.txt》《使用教程.txt》）：
  - **夸克网盘**：[打开下载](https://pan.quark.cn/s/830cd77d3acc)
  - **百度网盘**：[打开下载](https://pan.baidu.com/s/1q1AgkUwLMsf8ohr4Asol8Q?pwd=w787)（提取码：`w787`）
  - **UC 网盘**：[打开下载](https://drive.uc.cn/s/bb1c3997ffb14?public=1)
  - **迅雷网盘**：[打开下载](https://pan.xunlei.com/s/VP9CvwNUiYxJtPMf2IFQ0f5YA1?pwd=uigr)（提取码：`uigr`）
- **外设卡片透明图片素材库（可选 · V1.2 · 262 张透明 PNG，四网盘同步）**：[夸克网盘](https://pan.quark.cn/s/018a9a78cdc8) ｜ [百度网盘](https://pan.baidu.com/s/1abpEt_Xmo9ompO5c0cfQpg?pwd=j358)（提取码：`j358`） ｜ [UC 网盘](https://drive.uc.cn/s/dfac4eaa66bb4?public=1) ｜ [迅雷网盘](https://pan.xunlei.com/s/VP9DghgphqGqpcv6IelIwHx9A1?pwd=8u8j)（提取码：`8u8j`）（按品类分包并提供一键全量包及深/浅控制中心实装预览，下载解压后拖入设备卡片即可一键换图）

### 2. 保存完整文件夹并选择运行方式

从任意国内网盘将整个 **`myfinder-device-battery-v1.4.5-beta.3-windows-x64`（或当前最新版本号对应）完整文件夹**下载到本地（务必完整保留 `outputs/`、`engine/`、`lang/`、`plugins/` 等目录，切勿只单独下载或移动 `.exe` / `.bat`）：

| 使用方式 | 操作步骤 | 适用场景与更新体验 |
| --- | --- | --- |
| **绿色便携模式** | 双击目录内的 `启动.bat`（或运行 `outputs/AtkMouseBattery.exe --show`） | 免安装体验，不开启系统自启；新版更新弹窗支持直达四网盘下载新版文件夹直接覆盖，或用新版 `--show --takeover` 平滑接管。 |
| **稳定安装与开机自启** | 双击目录内的 `一键安装自启.bat` | 复制到 `%LOCALAPPDATA%\Programs\MyFinderDeviceBattery` 并创建开始菜单与当前用户自启快捷方式（免管理员权限），支持全自动一键更新与跨目录迁移。 |

自定义稳定安装目录或卸载命令：

```powershell
# 自定义稳定安装路径
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Install-Startup.ps1 -InstallDirectory D:\Tools\MyFinderDeviceBattery

# 仅关闭开机自启（保留程序、开始菜单与配置）
.\一键卸载自启.bat

# 同时移除开始菜单、已安装程序与个人配置（先退出主程序）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Uninstall-Startup.ps1 -RemoveStartMenu -RemoveProgram -RemoveData
```

### 3. 连接外设并开始使用

1. 连接 2.4G 无线接收器或通过 Windows 系统设置配对蓝牙外设。
2. 左键点击托盘电量图标打开主面板（支持 7 天电量曲线、续航预估、低电/充满提醒，以及支持的鼠标 DPI 档位快捷切换）。
3. 如需抢先体验新硬件适配，可在 **「控制中心 → 设置」** 中开启 **「包含测试版更新」** 后检查更新；遇到未适配设备可通过 **「设备没显示？→ 反馈问题」** 一键提交脱敏诊断。

---

## 界面预览

| 布局 | 浅色（海蓝） | 深色（海蓝） |
| --- | --- | --- |
| 环形（默认） | <img src="docs/images/panel-ring-light.png" alt="默认环形布局，浅色模拟状态" width="260"> | <img src="docs/images/panel-ring-dark.png" alt="默认环形布局，深色模拟状态" width="260"> |
| 电量条 | <img src="docs/images/panel-bar-light.png" alt="电量条布局，浅色模拟状态" width="260"> | <img src="docs/images/panel-bar-dark.png" alt="电量条布局，深色模拟状态" width="260"> |
| 网格 | <img src="docs/images/panel-grid-light.png" alt="网格布局，浅色模拟状态" width="260"> | <img src="docs/images/panel-grid-dark.png" alt="网格布局，深色模拟状态" width="260"> |

<img src="docs/images/panel-layout-chooser.png" alt="布局选择页：环形、电量条和网格的迷你示意图" width="260">

> 以上截图由程序实际 C# 绘制代码配合模拟状态生成，用于展示布局与视觉层级，非实时硬件读数。

---

## 支持品牌速览

完整型号边界、精确 VID/PID 与验证等级（`A` 历史实机记录 / `C` 协议已接入待实机验证 / `D` 已确认不兼容）请查阅 **[完整兼容清单 (`docs/compatibility.md`)](docs/compatibility.md)**：

| 设备类别 | 典型支持范围（仅限清单内精确 VID/PID 与集合，不宣称全系列通用） |
| --- | --- |
| **无线鼠标** | Logitech（HID++ 1.0/2.0、Lightspeed / Unifying / Bolt、蓝牙 `046D:B000..BFFF`）、Razer（OpenRazer 型号表）、ATK / VGN / VXE（含 A9 Air+、蜻蜓 F1/F2/F3、Holtek 等）、MCHOSE 迈从、雷柏 Rapoo（VT9 / VT9 Air / VT3 / MT760 / MT560）、明基卓威 BenQ ZOWIE（DW / U2）、ASUS ROG / TUF、Pulsar、WLmouse、LAMZU、G-Wolves、达尔优、达摩鲨、前行者、狼蛛（含 SC580SE）、漫步者 HECATE（G3M / G5M）、英菲克、多彩、因科特 Incott、由刃 Lunafury、VAXEE、Angry Miao、Xiaomi 4 Pro、SKN、NZXT |
| **无线键盘** | ASUS ROG（夜魔 / 术士 / 游侠 2 96 / 魔导士等）、Razer（部分无线/有线变体）、Logitech、NuPhy IO、CHERRY（MX 2.0S / 3.0S / MW5500 / XTRFY）、AKKO / WOB Rainy75 V2 / PMO、黑爵 AK980 PRO、VGN（V98Pro V4 等）、狼蛛、迈从、前行者、达尔优（EK75 Pro / A98）、高斯 GANSS、Lofree、狼途、凌豹 |
| **无线耳机** | HyperX（Cloud Alpha / Flight / Flight 2 / Flight S / Cloud II / Cloud III / Stinger Core）、SteelSeries（Arctis / Nova / GameBuds）、Logitech / ASTRO（G PRO X 2 / G522 / PRO X 3 / G735 / G325 / A50 Gen 4 & 5 / A30）、Razer（Barracuda / BlackShark V2 & V3）、Corsair、Audeze Maxwell、EPOS H3PRO Hybrid、Sony（INZONE H9/H7/H5/H9 II/Buds / PULSE 3D）、JBL Quantum、ATK N9 / Mercury、迈从（V9 PRO / V9 Turbo / X9）、瓦尔基里 VK S1、西伯利亚、水月雨 GM01 Pro、漫步者（HECATE G3/G4/G5 Max & GX03 Ultra TWS / 花再 Halo Space D1）、Apple AirPods / Beats（BLE 广播三电量）、达尔优 EH925、竹林鸟 ZG4、iKF |
| **游戏手柄与通用协议** | Sony DualSense / DualSense Edge / DualShock 4（零写入被动监听）、Nintendo Switch Pro / Joy-Con、八位堂 8BitDo Ultimate 2/3、墨将 BIGBIG WON（彩虹 2 Pro / 迅击 2 等）、盖世小鸡 GameSir（超新星 / Nova 2 / 风行者 2 / G7 Pro 等）、飞智 APEX 5 / Vader 4/5 Pro、北通鲲鹏系列（含 20 / 40 / 70C）、Windows XInput 手柄、Windows 手机连接（Phone Link）、Windows 已连接蓝牙外设及声明标准电量字段的 HID 设备 |

---

## 核心功能与安全边界

- **主面板与控制中心**：支持托盘左键展开/收起、`Esc` 逐级返回、键盘焦点导航（`Tab` / 方向键 / `Enter`）；控制中心整合设备管理（隐藏/排序/置顶/别名/独立静音提醒）、7 天电量历史曲线、DPI 快捷切换、显示位置切换、桌面皮肤插件管理与状态诊断。
- **读取与写保护原则**：未知或休眠设备显示 `--` 或保留带原确认时间的历史缓存（90 秒新鲜度窗口，7 天重启缓存），不编造百分比、不用缓存声明设备在线。所有读取操作受 `GuardedHidDevice` 运行时写防火墙保护；DPI 仅面向明确支持且核对物理目标的鼠标开放易失性切换，不改写板载配置或固件。
- **桌面插件与托盘避让**：支持最多 4 个托盘分组图标（「数字」「设备图标」「设备+数字」样式）、左/右/顶/底任务栏电量浮层、零锁死鼠标穿透桌面小组件（`Ctrl+左Alt` 临时解锁），以及顶部任务栏 / MyDockFinder 顶栏托盘右键菜单自动下移避让。
- **音频与反馈隐私**：程序不读取账号、浏览器或密码管理器数据，不开启公网监听或额外常驻服务；仅在用户主动提交反馈时向反馈中转服务发送所填内容与脱敏诊断（无个人路径、序列号或设备别名）。 详见 [隐私说明](docs/privacy.md)。
- **软件更新验签与四网盘直达**：更新检查拉取 Cloudflare CDN 分发的 Manifest v2 清单并执行内置 RSA-3072 防回滚公钥验签（正式版仅提示正式版，测试版可接收 `-beta.N`），确认有新版本后在更新窗口和控制中心直接跳转夸克 / 百度 / UC / 迅雷网盘下载完整文件夹，不依赖 GitHub 二进制附件下载。

---

## 本地数据目录

配置与运行状态保存在 `%LOCALAPPDATA%\MyFinderDeviceBattery`（测试模式由环境变量隔离）：

| 文件 / 目录 | 用途 |
| --- | --- |
| `audio-settings.json` | 音源绑定、主题、别名、托盘、提醒及同步偏好 |
| `readings-cache.json` / `wireless-cache.json` | 最近 7 天的电量与原确认时间缓存（不用于声明设备在线） |
| `install.json` | 稳定安装目录、版本、配置 schema 与自有文件哈希清单 |
| `update-state.json` / `update-result.json` | 更新检查时间、限流等待、跳过版本与更新结果提示 |
| `updates\<版本>\` | 按次隔离的更新下载、验签与辅助脚本暂存（自动清理） |
| `status.json` | 本机运行诊断快照与写盘健康状态 |
| `feedback-v1.dat` | 本机 DPAPI 加密保存的「我的反馈」记录与补充凭证 |

---

## 源码构建与验证

源码仓库不包含预编译二进制。从源码构建与验证需在 Windows 上使用系统自带 x64 `.NET Framework` 编译器与 Python 运行库：

```powershell
# 1. 构建主程序并运行 C# 回归检查（或加 -OutputDirectory .\tmp\build 指定输出目录）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Build.ps1

# 2. 按锁定哈希准备便携 Python 读取组件
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Build-Backend.ps1 -OutputDirectory .\engine\runtime

# 3. 运行静态门禁与 Python 协议/桥接测试
python -I -B .\tools\check_code_hygiene.py
.\engine\runtime\python.exe -I -B -m unittest discover -s tests -p 'test_*.py'
.\engine\runtime\python.exe -I -B -m unittest discover -s engine/tests -p 'test_*.py'
```

打包与签名验证详情见 [验证范围与复验方法](docs/verification.md) 与 [防误报与验签说明](docs/antivirus.md)。 常见问题见 [杀软误报 FAQ](docs/antivirus-faq.md)。

---

## 开源许可与致谢

- 自有代码采用 **[AGPL-3.0-only](LICENSE)** 许可（1.3.4 及更早版本按 MIT 发布，新许可不回溯重许可历史版本）；应用内「状态与诊断」页可查看完整许可证与源码地址。
- 第三方组件与上游协议致谢见 **[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)**（涵盖 [HeyOkay/HaloBattery](https://github.com/HeyOkay/HaloBattery)、[Sapd/HeadsetControl](https://github.com/Sapd/HeadsetControl)、[MoFeng2223/BrimDeck](https://github.com/MoFeng2223/BrimDeck)、[seerge/g-helper](https://github.com/seerge/g-helper)、`battery-hub` 及 CPython / hidapi 等）。
- 参考资料：[ATK 官方 HUB](https://bpcdn.atkgear.com/hub-v3/production/3.2.27/static/index-F-MYsmWR.js) · [mouse_tray](https://github.com/Fan4Metal/mouse_tray) · [MyDockFinder](https://github.com/mydockfinder/mydockfinder-for-Win10-Win11) · [Apple HIG](https://developer.apple.com/design/human-interface-guidelines/materials)
