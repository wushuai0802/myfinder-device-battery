# MyFinder Device Battery

<img src="docs/images/app-icon.png" alt="MyFinder Device Battery 冰川蓝双卡图标" width="96" height="96">

Windows 10/11 x64 上的多品牌无线鼠标、键盘、耳机与手柄电量显示工具；原生适配 MyFinder / MyDockFinder，亦可作为独立系统托盘应用与桌面电量插件使用。

> **快速下载（正式版 `v2.4.9` · 开源免费无广告）**
> - **版本更新说明**：[正式版 `v2.4.9`（Latest）](https://github.com/wushuai0802/myfinder-device-battery/releases/tag/v2.4.9) ｜ [全部版本日志 (`Releases`)](https://github.com/wushuai0802/myfinder-device-battery/releases)（GitHub 仅发布文字说明与源码，不附带 `.zip` / `.exe` 安装包）
> - **国内高速网盘直下（4 文件极速交付）**（四大网盘目录均**同步提供单文件安装压缩包 `MyFinderDeviceBattery-Setup-v2.4.9-x64.zip` 与内置 RSA-3072 离线签名的绿色便携包 `myfinder-device-battery-v2.4.9-portable-x64.zip`**，任选其一即可）：
>   - **夸克网盘**：[点击下载](https://pan.quark.cn/s/830cd77d3acc)
>   - **百度网盘**：[点击下载](https://pan.baidu.com/s/1q1AgkUwLMsf8ohr4Asol8Q?pwd=w787)（提取码：`w787`）
>   - **UC 网盘**：[点击下载](https://drive.uc.cn/s/bb1c3997ffb14?public=1)
>   - **迅雷网盘**：[点击下载](https://pan.xunlei.com/s/VP9CvwNUiYxJtPMf2IFQ0f5YA1?pwd=uigr)（提取码：`uigr`）
> - **外设与硬件卡片透明图片素材库（可选 · V2.4 · 490 张免水印透明 PNG，四网盘同步）**：[夸克网盘](https://pan.quark.cn/s/018a9a78cdc8) ｜ [百度网盘](https://pan.baidu.com/s/1abpEt_Xmo9ompO5c0cfQpg?pwd=j358)（提取码：`j358`） ｜ [UC 网盘](https://drive.uc.cn/s/dfac4eaa66bb4?public=1) ｜ [迅雷网盘](https://pan.xunlei.com/s/VP9DghgphqGqpcv6IelIwHx9A1?pwd=8u8j)（提取码：`8u8j`）（含 28 张原创 3D 通用模板 + 热门鼠标/键盘/耳机/手柄/麦克风/音箱/显示器/显卡/桌搭配件透明图，支持一键自动匹配，不占主程序体积）

当前源码版本 **2.4.9 正式版**，适用于 Windows 10/11 x64。原生界面使用系统 .NET Framework，发行包内置设备读取组件，无需用户安装 Python、厂商驱动或填写 VID/PID。

`2.4.9` 正式版为 **体验修复、渲染性能优化与外设适配扩展版本**，修复夸克网盘等播放器前台原地全屏任务栏浮层未隐藏、控制中心滚轮卡线闪屏、损坏缓存异常保护与任务栏网速槽显示，接入 `iKF-影刺 Pro`（`38B1:3418`）C 级协议支持，并将托盘弹出面板 `200%` DPI P95 渲染耗时优化至 `6.09ms`（内置 **134 个读取器、71 个声明式方案族、1,498 双语键**，在线热更设备包 **`DevicePack v2 #2027010202`** 已扩至 6 家族 12 设备）：

- **`v2.4.9` 重点修复**：修复夸克网盘等播放器前台原地全屏时任务栏电量浮层未自动隐藏及控件栏弹层误恢复问题（`#4930`，保持静止 `0%` CPU）；消除控制中心鼠标滚轮滚动卡线/闪屏（`#4847`）；全零损坏缓存自动清理与解析异常保护（`#2759`）；任务栏网速槽加宽至 `78/82px`（大字体 `88/92px`）并左对齐（`#4925`）；接入 `iKF-影刺 Pro`（`38B1:3418`）LinkCodec 电量读取（PR `#4899` / `#2909`，C 级待本项目实机验证，感谢 `@64luo`）；`CompactRenderer` ClearType LRU 缓存与圆角三角查找表优化（`R-07`，`200%` DPI 6 设备 P95 `14.33ms → 6.09ms`）。

- **`v2.4.8` 重点修复**：接入 `Ninjutso Sora V2 8K`（`1915:AE8A`/`AE8C`）官方 32B Feature Report 5 状态查询（`#4450`，C 级待实机验证）；补录 `ATK A9 PLUS 2.0 NK` 星闪有线（`373B:1300`）与 NANO 接收器（`373B:1216`）并接入充电双卡折叠（`#3391`/`#4870`，C 级待实机验证）；支持 `G-Wolves Fenrir Pro 8K Wireless Mouse-RS` 有线（`33E4:3619`）CompX 17B 读取（`#4885`，C 级待实机验证）；修复 `EDIFIER X Clip` 等蓝牙音频设备误触发 `ExternalChargeSpikeGuard`（`#4887`）；国内四网盘启用 4 文件极速交付（`R-01`）。

- **`v2.4.7` 重点修复**：彻底修复控制中心拖拽右侧细滚动条时出现的竖向卡线/条形码拖影问题（`#4847`）；修复 `ATK A9 Air` 经共享 8K 接收器（`373B:11D9`）被误识别为「ATK 烈空 F1 V2 / 魂 Ghost」及与有线模式（`373B:120A`）充电双卡并存问题（`#4816`）；内建更新器新增目标目录防降级保护，杜绝便携旧版或过期缓存意外将已安装的更高版本覆盖降级。

- **`v2.4.6` 重点修复**：Razer Viper V4 Pro（`1532:00E5`/`00E6`）新增 `0x07/0x84` 充电状态查询（`#4786`，C 级待实机复验）；无线耳机自动切源加固（音频事件联动无线刷新、离线耳机 12s 快速探测、未绑定端点不吞边沿、设置页未绑定提醒及脱敏诊断，`#4701`）；蓝牙音箱独立图标识别与托盘侧边图标、控制中心「⋯ → 设备图标类型」手动覆盖（`#4763`）；同步上线 `xiaomi_mouse` 与 `BatteryHidProvider` 诊断摘要投影（`#4722`）、`LayeredSurface` 零拷贝渲染与 `ShellAssetCache` 预乘缓存优化。

- **`v2.4.5` 重点修复**：任务栏浮层背景采样防遮挡与极性反转二次确认（`#4683`）；全透明模式 `alpha=1` 可命中底衬防点击穿透（`#4685`）；补全 18 个无线/混合耳机 Provider 修复自动切音源（`#4701`）；罗技 G933s 分型号放电曲线与充电跳升锚定平滑（`#4679`）；右键「刷新」移至倒数第二项（`#4708`）；Lunafury TYPE33EVO 解除 `unconfirmed` 恢复低电提醒（`#4647`）；Ninjutso Sora V3 乱码前缀清洗（`#4710`）；Sonix `0C45:FEF9` 空电量回退 `AA 10 38` 与诊断（`#4689`/`#4675`），并登记 `ZhuAudio ZG2 2.0`（`040B:F779`）D 级。

- **`v2.4.4` 重点优化**：批量化 HID 厂商快照枚举与方案族选型预索引、预编译诊断投影正则并加固快照脱敏哨兵；原生蓝牙监听容忍 `cfgmgr32` 瞬时枚举缺失（`PNP_RETRY_LIMIT=5`）；对话框按钮、轻提示按钮及分段控件接入 `SharedMotionDriver` 弹簧微动效（静止 0% CPU）；补充 `LANGTU L98` D 级实机证据与只读诊断脚本并改进测试跨平台兼容性。

- **`v2.4.3` 重点修复**：修复 `v2.4.2` 单文件 `.exe` 安装包在中文 Windows 下误按 ANSI/GBK 写入 `install.json` 导致中文脚本路径（如 `一键安装自启.bat`）乱码并影响识别安装态的问题（改用 Inno Setup 原生 `UTF8Decode` / `UTF8Encode`）；已运行 `v2.4.2` `.exe` 的用户直接覆盖安装 `v2.4.3` 即可自动修复。

- **`v2.4.2` 重点修复**：彻底修复 Windows PowerShell 5.1 `[Nullable[DateTime]]` 拆箱导致启动健康握手必然失败并回滚旧版的问题，并兼容旧版更新器使 `v2.3.0`–`v2.4.1` 可直接在线直升 `v2.4.2`（`#4574` / `#4532`）；同步修复 `v2.4.0`/`v2.4.1` `.exe` 安装包写出 `Schema: 1` 导致原位更新中止的问题（新版直写 `Schema: 2` 且兼容 `Schema: 1` 回滚快照）；新增 `Corsair HS80 RGB Wireless` 接收器（`1B1C:0A73`，`#4589`）与 `VXE V87 2.4G dongle`（`3554:FA09`，`#4537`）只读候选（C 级待实机验证），记录 `AKG N9 Hybrid`（`0ECB:20D9`，`#2578` / `#4586`）实机对照一致。

- **`v2.4.1` 重点修复**：修复外观页后台轮询频闪与窗口切宽闪退（`#4530` / `#4532`，PR `#4547`）；将「实体棚拍表壳」限定在「纯平卡片」模式以恢复「自动融合」半透明任务栏/桌面浮层（`#4531`，PR `#4550`）；加固原生蓝牙桥快照解析与慢响应节奏（PR `#4549`）；优化快照脱敏与设备去重性能（提速 2–7 倍，PR `#4565`）；为主题色卡与皮肤画廊补上缓动悬停/按压微动效并补齐工程/测试兼容（PR `#4566` / `#4567` / `#4568`）。

- **`v2.4.0` 三大升级**：新增原生 .NET 蓝牙桥 `MyFinderBtBridge.exe`（替代常驻 PowerShell 监听）；新增用户态 Inno Setup `.exe` 一键安装包（免管理员权限，默认保留数据，与绿色版双轨并存）；全部 59 个旧 `_PollFloor` 轮询策略清零、草稿启用本机 DPAPI 加密，英文词典扩充至 **1,371 键**。
- **`v2.4.0` 探测扩展与修复**：自动按 `(VID, PID)` 隔离专有读取器后放开 **20 个专用 VID 单协议方案族**第二阶段探测；修复北通鲲鹏 20 EB（`20BC:5191`，`#4182`）`&IG_` 归组、西伯利亚 T10（`36F9:F001`，`#4528`）安全回退查询、内置 `HIDI2C Device` 触控板过滤（`#4529` / `#4382`）、狼蛛 `F-NB98`（`#4518`）备用接收器名与北通宙斯 2（`#4509`）零档离线识别。
- **延续 `v2.3.1` 重点修复**：`GANSS FLX1.1`（`04F3:026F`，`#4336`）零写入被动读电与 `MCHOSE A5 Ultra`（`3837:100C`，`#4472`）`0x0BDA` / 21B 回退读取（实机验证 `86%`）；`GUID_CONSOLE_DISPLAY_STATE` 息屏暂停后台轮询（`#4429`）；任务栏电量浮层锚点刷新与诊断增强（`#4450`）。

- **共享 `ThemeTokens6` 与 `assets/ui-v2/` 壳体体系**：主程序与插件共用零额外 DLL 基础层（`6` 套冻结主题 × 昼夜自适应、`60` 枚 `VectorIconRegistry` 纯矢量图标、`NoActivateMenuHost` 顶栏避让与外部点击关闭、12 张实拍日/夜主题预览图与六套主题全链路右键菜单/弹窗/Toast 联动、P1–P7 实拍拟物壳体与 6 角色 `voxel64` 体素伙伴、P3 24 套 Schema v1.3 皮肤全面重构），包门禁设为 `13.5 MB` 预警 / `16.0 MB` 硬上限（当前成品约 `10.01 MB`）。
- **待机 `0%` CPU、D2 窄窗与 D3 信号条**：控制中心支持 `560px` 窄窗折叠侧栏与视口内搜索框，事件驱动停表收敛待机 CPU，并修复插件穿透态 `Ctrl + 左 Alt` 临时解锁唤醒。
- **设备适配与可靠性跃升**：修复西伯利亚 `36F9` index-01 假 100%、`A8A5:2255` YJX 分流、BLE 休眠卡片保活（`#3959`）、2.4G 耳机自动切源（`#4241`）、厂商驱动默认共存（`#3416`）与充电稳定重采（`#4244`），启用两阶段安全 `probeVendorIds` 与 `loader=2` 热更链路，过滤内置 ELAN 触控板（`#4225`），并将 VGN ZHOU（`372E:10BB`）升为 A 级（`#4175`）。
- **延续 `v2.2.0` 硬件智控与健康体检**：罗技 `0x8100` 板载与回报率切换、低电省电联动、USB 链路体检、零写入键鼠健康体检台、插件与更新弹窗中英双语（`1,149` 键）以及跨进程全屏硬冻结与 Tier-0 地板黑名单。

完整列表见 [CHANGELOG](CHANGELOG.md)。新增与调整的设备支持仍为 **C 级（待实机验证）**；同名设备可能使用不同接收器或固件。

> **电竞反作弊友好声明**：**零内核驱动 / 零 DLL 注入 / 零全局鼠标钩子 / 全屏自动冻结**。程序仅以普通用户权限运行，不安装驱动、不向任何游戏或其他进程注入代码、不挂全局鼠标钩子；全屏独占或无边框游戏期间自动冻结主动 HID 轮询（「设置 → 全屏游戏时暂停主动轮询」），退回桌面后自动刷新。

---

## 核心亮点

| 维度 | 能力概览 |
| --- | --- |
| **开箱即用设备覆盖** | 内置 **134 个读取器** 与 **71 个声明式方案族**，叠加 AirPods BLE 原生 WinRT 三电量、Windows Phone Link 手机电量、蓝牙系统属性、XInput 手柄与标准 HID 电量字段；插入接收器或蓝牙配对即可识别，不虚报百分比。仅就**日常查看电量与快捷音频切换**场景而言，可不再常驻厂商驱动“全家桶”；改键、灯效、宏与固件升级仍请使用官方驱动。 |
| **安全只读防火墙（`P0-3`）** | `GuardedHidDevice` 运行时写防火墙 + 精确 VID/PID 与物理父设备隔离 + 运行时报告长度逐项证明；被动设备零写入，绝不发送配对、改键、灯效或固件指令。 |
| **多形态桌面呈现** | 环形 / 电量条 / 网格 3 种主面板布局（浅/深双色、6 套主题配色、Per-Monitor V2 高 DPI）；最多 4 个托盘分组图标；1–6 台任务栏左/右/顶/底电量浮层；透明桌面小组件与 `MyFinderSkinWidget.exe`（24 套内置皮肤：Schema v1.3 昼夜自适应，14 套免费 + 10 套支持者典藏，另有 4 个桌面伴生摆件）；任务栏右键菜单精简为 4 项，完整浮层设置集中在控制中心「任务栏」页。 |
| **快捷音频与混音台** | 共用系统音量滑块、扬声器/耳机一键切换、麦克风静音、全局热键与 Per-App 应用级音量混音器，支持自定义绑定物理音频端点。 |
| **视觉触感与微拟音** | 极简 / 标准 / 炫彩三档动效；5 种内存合成 PCM 微拟音合计不到 30 KB，不附带音频文件，默认关闭，全屏时静音。减少动态效果或极简模式下不运行动画计时器。 |
| **四级支持者权益** | 免费 → 支持者 → 咖啡 → 曜金逐级递进，读取器、基础界面与本地 `.zip` 升级始终免费；未解锁的皮肤与摆件可先体验 5 分钟试摆（每日 1 次，每个大版本共 3 次）。 |
| **社区共创校验** | 提供设备方案与 Schema v1.2 皮肤两类投稿模板，CI 自动拒绝 HID 写指令、脚本、外链与重复 ID；协议与皮肤贡献者可获免费「开源共创贡献者荣誉证」。 |
| **单一语言源** | 简体中文与 English 文案只在 `lang/*.lang` 维护，构建时生成内置兜底词典；单独运行 EXE 也有完整文案。 |
| **免账号反馈与签名网盘更新** | 程序内加密提交反馈并在「我的反馈」追踪回复（无需 GitHub 账号，双线故障转移 + 自动去 EXIF 截图）；更新检查拉取离线 RSA-3072 防回滚签名的 Manifest v2 清单并直达夸克 / 百度 / UC / 迅雷四网盘完整文件夹。 |

---

## 下载与三步上手

### 1. 获取发行包

- **GitHub 版本公告**：[正式版 `v2.4.9`（Latest）](https://github.com/wushuai0802/myfinder-device-battery/releases/tag/v2.4.9) ｜ [历史版本 (`Releases`)](https://github.com/wushuai0802/myfinder-device-battery/releases)（仅发布更新说明，不提供二进制包下载）
- **国内网盘高速分发（4 文件极速交付）**（**同步提供单文件安装压缩包 `MyFinderDeviceBattery-Setup-v2.4.9-x64.zip` 与绿色便携离线签名包 `myfinder-device-battery-v2.4.9-portable-x64.zip`**，连同《版本更新说明.txt》《使用教程.txt》共 4 个主文件）：
  - **夸克网盘**：[打开下载](https://pan.quark.cn/s/830cd77d3acc)
  - **百度网盘**：[打开下载](https://pan.baidu.com/s/1q1AgkUwLMsf8ohr4Asol8Q?pwd=w787)（提取码：`w787`）
  - **UC 网盘**：[打开下载](https://drive.uc.cn/s/bb1c3997ffb14?public=1)
  - **迅雷网盘**：[打开下载](https://pan.xunlei.com/s/VP9CvwNUiYxJtPMf2IFQ0f5YA1?pwd=uigr)（提取码：`uigr`）
- **外设与硬件卡片透明图片素材库（可选 · V2.4 · 490 张透明 PNG，四网盘同步）**：[夸克网盘](https://pan.quark.cn/s/018a9a78cdc8) ｜ [百度网盘](https://pan.baidu.com/s/1abpEt_Xmo9ompO5c0cfQpg?pwd=j358)（提取码：`j358`） ｜ [UC 网盘](https://drive.uc.cn/s/dfac4eaa66bb4?public=1) ｜ [迅雷网盘](https://pan.xunlei.com/s/VP9DghgphqGqpcv6IelIwHx9A1?pwd=8u8j)（提取码：`8u8j`）（按品类分包并提供一键全量包及深/浅控制中心实装预览，下载解压后拖入设备卡片或点击一键自动匹配）

### 2. 下载并选择运行方式

从任意国内网盘下载 **`MyFinderDeviceBattery-Setup-v2.4.9-x64.zip`** 解压后双击 **`MyFinderDeviceBattery-Setup-v2.4.9-x64.exe`** 一键安装，或下载内置 RSA-3072 离线签名的绿色便携包 **`myfinder-device-battery-v2.4.9-portable-x64.zip`**（完整解压到本地目录，勿只单独移动 `.exe` / `.bat`，已装旧版用户也可直接将该 `.zip` 拖入旧版「更新窗口」一键离线验签升级）：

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
- **读取与写保护原则**：未知或休眠设备显示 `--` 或保留带原确认时间的历史缓存（90 秒新鲜度窗口，7 天重启缓存），不编造百分比、不用缓存声明设备在线。日常后台轮询严格只读，受 `GuardedHidDevice` 运行时写防火墙保护；DPI、回报率、键盘布局/背光、低电量省电及经防呆预检的板载模式/DPI 保存，仅在用户主动操作（或手动开启省电开关）并持有 90 秒目标租约时执行，配对、改键、宏与固件扇区始终硬拦截。
- **桌面插件与托盘避让**：支持最多 4 个托盘分组图标（「数字」「设备图标」「设备+数字」样式）、左/右/顶/底任务栏电量浮层、零锁死鼠标穿透桌面小组件（`Ctrl + 左 Alt` 临时解锁），以及顶部任务栏 / MyDockFinder 顶栏托盘右键菜单自动下移避让；任务栏浮层右键菜单自 `2.0.9` 起由 15 项精简为「立即刷新电量 / 打开控制中心 / 任务栏样式与显示设置 / 退出」4 项（`#3994`），其余选项统一在控制中心独立「任务栏」页调整。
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

打包与签名验证详情见 [验证范围与复验方法](docs/verification.md)、[防误报与验签说明](docs/antivirus.md) 与 [代码签名策略](docs/code-signing-policy.md)。 常见问题见 [杀软误报 FAQ](docs/antivirus-faq.md)。

---

## 开源许可与致谢

- 自有代码采用 **[AGPL-3.0-only](LICENSE)** 许可（1.3.4 及更早版本按 MIT 发布，新许可不回溯重许可历史版本）；应用内「状态与诊断」页可查看完整许可证与源码地址。
- 第三方组件与上游协议致谢见 **[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)**（涵盖 [HeyOkay/HaloBattery](https://github.com/HeyOkay/HaloBattery)、[Sapd/HeadsetControl](https://github.com/Sapd/HeadsetControl)、[MoFeng2223/BrimDeck](https://github.com/MoFeng2223/BrimDeck)、[seerge/g-helper](https://github.com/seerge/g-helper)、`battery-hub` 及 CPython / hidapi 等）。
- 参考资料：[ATK 官方 HUB](https://bpcdn.atkgear.com/hub-v3/production/3.2.27/static/index-F-MYsmWR.js) · [mouse_tray](https://github.com/Fan4Metal/mouse_tray) · [MyDockFinder](https://github.com/mydockfinder/mydockfinder-for-Win10-Win11) · [Apple HIG](https://developer.apple.com/design/human-interface-guidelines/materials)
