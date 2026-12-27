# MyFinder 透明自定义皮肤桌面插件（独立伴生进程）

基于 MyFinder Device Battery **本机开放接口（`127.0.0.1` JSON-RPC 2.0 / SSE，设备侧只读；仅「声学微控台」可经严格校验的端点切换静音与音量）** 开发的轻量独立桌面透明插件（纯 .NET Framework 4.x + Win32 `UpdateLayeredWindow`，零外部依赖，单 EXE 约 720 KB，含内置展示图，不与主程序进程内链接）。

> **版本兼容**：随主程序 `v2.3.0` 发布，包含 24 套内置皮肤与 4 个桌面伴生摆件，全部随昼夜外观自动切换。皮肤使用 Schema v1.3，兼容 v1.0–v1.2。声学微控台的音频控制与晶透装备展匣的真机图依赖主程序 `v2.1.0`+ 新增的本机端点，`output_toggle` 切源依赖 `v2.3.0`（contract v6）。

## 核心特性

- **昼夜自适应外观**：皮肤、伴生摆件、Air-Pop 滑卡与菜单使用同一个判断。默认跟随主程序的主题；主程序未运行时读取其保存的主题设置，再退回 Windows 应用主题。右键菜单「外观与不透明度」可改为始终浅色或始终深色。只在收到系统通知且结果确实变化时重绘一次，不轮询。
- **零脚本安全声明式 JSON 皮肤（Schema v1.3 · 100% 向下兼容 v1.0–v1.2）**：
  - 吸纳 OpenUI **语义化设计令牌（`tokens` + `$token` 引用）**与**前向容错降级**（未知未来扩展字段与元素类型静默忽略不崩窗、超界尺寸/透明度自动安全钳位）。
  - 布局支持 `horizontal` / `vertical` / `grid` / `absolute`，支持 `headerHeight` / `footerHeight` 自适应卡片页眉页脚与四角锚点（`anchor: topLeft / topRight / bottomLeft / bottomRight`）。
  - 图元支持 `rect` / `pill` / `text` / `bar`（支持分段 `segments` + `segmentGap`）/ `ring`（支持机械刻度 `ticks`）/ `line` / `brackets`（HUD 四角取景框）/ `dots`（点阵纹理）/ `icon` / `image`，支持 `0.5f` 半像素对齐、双层玻璃内外高光缘（`innerHighlightColor` / `innerRimColor`）与**静态预合成纹理底纹缓存**（`noise` / `ceramic` / `brushedMetal` / `carbon` / `acousticMesh` / `splitFlap`，静置 0% CPU）。
  - v1.3 新增：`lightTokens` / `darkTokens` 昼夜令牌、`track` / `halo` 令牌、`canvas.borderGradient` 渐变描边、`haze` 柔光、`innerShadow` + `lip` 内凹质感、`barStyle`（`flat` / `tube` / `segments`）与 `valueSource`（单独显示左耳 / 右耳 / 充电仓电量）。
  - 典藏高阶纹理、棱镜边框与特效受 `LocalApiServer` 内存态会话票据门控（支持支持者永久态与 5 分钟 `典藏试装 · MM:SS` 试摆态），无票据复制改名自动降级为基础静态玻璃样式。
  - 自带 `skins/skin.schema.json`（VS Code 自动补全与校验），严格 100% 向后兼容旧版 `schema: 1` 皮肤。
- **Air-Pop 真机灵动开盖/插线滑卡 v1**：仅在设备连接/插线微事件时于屏幕边缘滑入，非顶部常驻灵动岛，默认 `3.5s` 自动收起且隐藏时 0 计时器唤醒；复用透明真机图并支持 TWS 左/右/仓三环；支持 W3C `open-ui` `Collision Flip & Shift` 多屏/负坐标/MyDockFinder 安全夹紧、`Pause-on-Hover`（移出后 `1.2s` 收起）与微小 `×` 关闭热区。
- **24 套内置昼夜自适应皮肤（14 套免费皮肤 + 10 套支持者典藏皮肤）**：免费皮肤包含 9 套常驻桌面卡片（含 2 套免费旗舰）与 5 套经典紧凑皮肤；另含 10 套 `supporter-*.json` 支持者典藏皮肤（`supporter-amber-glass` / `supporter-aurora-pulse` / `supporter-cyber-hud` / `supporter-obsidian-carbon` / `supporter-sakura-bloom` / `supporter-starlit-ink` / `supporter-champagne-acoustic` / `supporter-holo-prism` / `supporter-split-flap` / `supporter-neo-brutal`）：
  - **常驻桌面卡片（9 套免费）**：
    1. `bento-glass.json`（液态玻璃便当盒 · 默认皮肤，macOS / Bento 2×2 卡片圆环）
    2. `ink-crystal.json`（墨晶 / 冰川悬浮坞 · 免费旗舰，白昼为冰川柔光玻璃，暗夜为墨晶高光玻璃 + 管状电量条）
    3. `braun-ceramic.json`（博朗昼夜陶瓷 · 免费旗舰，暖白釉面与哑光黑两套外观 + 机械刻度表盘）
    4. `nothing-matrix.json`（点阵工业仪表卡 · Nothing OS 炭黑点阵 + 12 段工业条）
    5. `analog-rack.json`（博朗 / TE 机架仪 · 米白铝合金机械刻度表盘 + 信号橙指针）
    6. `cyber-telemetry.json`（战术遥测 HUD · 深空暗底 + 青色四角取景框与高反差遥测）
    7. `mond-minimal.json`（杂志排版海报 · 0% 纯透明无底板大字号壁纸融合排版）
    8. `pro-telemetry-dock.json`（全能玻璃遥测坞 · 白昼为晨雾陶瓷玻璃，暗夜为深海遥测玻璃；TWS 三电量与只读 DPI）
    9. `tws-earbuds-studio.json`（TWS 声学舱 · 圆环图标 + 真无线左/右/充电仓三枚独立胶囊与只读 DPI）
  - **经典紧凑皮肤（5 套免费）**：`glass-minimal.json`、`neon-hud-rings.json`、`vertical-bars-card.json`、`desktop-corner-grid.json`、`obsidian-ultra-slim.json`（极窄状态条）。
  - **旧皮肤名**：`ice-neumorph.json` 已并入 `ink-crystal.json`，`daylight-glass.json` 已并入 `pro-telemetry-dock.json`；原来的选择会自动跳转。自定义目录里若有同名文件，仍优先使用你的文件。
  - **高定支持者典藏（10 套 · 四级递进 `free < supporter < coffee < founder`）**：
    - `minTier: "supporter"`（老支持者 100% 零缩水，共 6 套）：`supporter-obsidian-carbon.json`、`supporter-aurora-pulse.json`、`supporter-sakura-bloom.json`、`supporter-cyber-hud.json`、`supporter-amber-glass.json`、`supporter-starlit-ink.json`。
    - `minTier: "coffee"`（咖啡档位解锁 +2 套，共 22 套）：`supporter-split-flap.json`（机械翻页牌）、`supporter-neo-brutal.json`（新粗野主义海报）。
    - `minTier: "founder"`（曜金档位独占 +2 套，共 24 套）：`supporter-champagne-acoustic.json`（香槟声学殿堂）、`supporter-holo-prism.json`（全息棱镜矩阵）。
- **逐像素真透明与全壁纸防吃字**：采用 `CreateDIBSection` 32bpp 预乘 BGRA + `UpdateLayeredWindow`，支持 `0%` 完全无底板透明与 `haloColor` / `haloWidth` 5 向反差描边。
- **热重载与零崩溃回退**：直接编辑 `skins/*.json` 保存后 220ms 自动生效；若 JSON 语法有误，保留上次有效皮肤并在右上角提示「皮肤错误」。
- **鼠标穿透与零锁死设计**：
  - 支持 `WS_EX_TRANSPARENT` + `WM_NCHITTEST -> HTTRANSPARENT` 鼠标穿透；
  - 穿透状态下按住 **`Ctrl + 左 Alt`** 悬停在皮肤上可临时解锁拖动（自动排除 AltGr `VK_RMENU` 误触发）；
  - 控制中心「桌面插件」页与插件托盘菜单双向实时同步（穿透、置顶、不透明度、切换皮肤、归位解锁、停止）；
  - 再次启动 `MyFinderSkinWidget.exe`（或传 `--reset`）自动向已运行实例发送归位解锁广播。
- **高安全环回对接与冷启动引导**：
  - 仅连接 `127.0.0.1`，发送 Bearer Token 前通过 `GetExtendedTcpTable` 核验监听端口确实归属 `api-session.json` 中的存活主程序 PID，防止陈旧会话文件被端口抢占劫持；
  - 主程序未开启本机只读开放接口时展示半透明冷启动引导卡片并监听会话目录，开启后 1–3 秒自动连接；
  - 系统休眠唤醒、锁屏解锁或令牌轮换后自动断线重连并恢复最新快照。

## 桌面伴生摆件（4 大新形态）

四个摆件与皮肤卡片同在一个 `MyFinderSkinWidget.exe` 进程内，可在控制中心「桌面插件 → 桌面伴生摆件（4 大新形态）」或插件托盘菜单「桌面伴生摆件」中分别启用，默认全部关闭。

| 形态（`Id`） | 免费可用 | 支持者解锁 | 咖啡解锁 | 曜金独占 |
| --- | --- | --- | --- | --- |
| 翻页时钟 · 双针电量表（`flip-clock-vu`） | 陶瓷极简数字钟 + 主外设电量条 | 徕卡银黑宽版翻页钟壳体 | 胡桃木宽版翻页钟壳体 | 黑曜石宽版翻页钟壳体 |
| 晶透装备展匣（`figurine-pedestal`） | 博朗暖白瓷展匣 | 钛金属拟物展匣 | 胡桃木拟物展匣 | 黑曜石声学展匣（氛围光随系统音量变化） |
| 声学微控台（`acoustic-console`） | 系统 / 麦克风双静音键 | 阳极银五腔微控台（推子 / 滚轮 1% / 切源） | 胡桃木五腔微控台 | 黑曜石五腔微控台 |
| 像素能量伙伴（`pixel-companion`） | 史莱姆 / 熊猫 / 螃蟹（点击切换） | 新增小恐龙（`dino`） | 新增小猫（`felikit`） | 全量 6 角色，新增小龙（`drakling`） |

- **档位只认内存票据**：每次渲染都校验主程序下发的会话票据、有效期与连接状态，任一不满足即回到免费形态；`settings.json` 只保存开关、位置与角色，改动它不会解锁档位。试摆期间显示 `典藏试装 · MM:SS` 水印。
- **静置功耗**：隐藏或被全屏窗口冻结时没有任何活动计时器；可见时钟只有一个对齐到下一分钟的单次计时器，翻页动画 220 ms 后停止；试摆倒计时期间每秒刷新一次。展匣合成为静态位图并缓存。
- **真机图**：仅在主程序开启「优先显示设备真机图」时读取。插件只接受本机磁盘（非网络盘）上的绝对路径 PNG / JPG / BMP 图片，拒绝重解析点、目录穿越、备用数据流与超过 8 MiB 的文件，读取失败时使用矢量剪影。
- **穿透例外**：开启鼠标穿透后声学微控台仍可点击，否则按键无法使用。

### 相关本机端点（`/api/v1/*`）

两个端点都要求 `Authorization: Bearer <会话令牌>`，`Host` 必须为 `127.0.0.1:<端口>` 或 `[::1]:<端口>`，带 `Origin` 或 `Referer` 的请求一律返回 `403`。

- `POST /api/v1/audio-action`：`Content-Type: application/json`，正文不超过 4096 字节，只接受 `{"action":"mute_toggle"}`、`{"action":"mic_mute_toggle"}`、`{"action":"set_volume","volume":0..100}`。
- `GET /api/v1/device-image-path?id=<设备 id>`：返回该设备卡片图的本机路径，仅在开启真机图时可用。快照与 JSON-RPC 不包含任何路径。

## 快速使用

1. 在本目录运行构建与自测脚本：
   ```powershell
   pwsh -File .\build.ps1
   ```
2. **推荐方式（控制中心「桌面插件」专页）**：打开 MyFinder Device Battery **控制中心 → 桌面插件**（左侧独立导航页，与「显示位置 → 桌面小组件」清晰分离），可一览 9 套免费常驻桌面卡片、5 套经典紧凑皮肤与 10 套高定典藏皮肤的可视化画廊，支持「复制 AI 皮肤生成提示词」与「从剪贴板导入皮肤」，并直接控制随主程序自启、锁定鼠标穿透、总在最前与整体不透明度。
3. **独立方式**：也可在「控制中心 → 设置」手动开启本机只读开放接口后，直接启动 `dist\MyFinderSkinWidget.exe`。
4. **自定义皮肤持久化目录**：将自制 `.json` 皮肤放入 `%LocalAppData%\MyFinderSkinWidget\skins`（通过控制中心或托盘菜单「打开自定义皮肤目录」直达），同名文件优先于内置皮肤且**主程序升级时不会被覆盖**。

### 命令行参数

- `--skin <filename.json>`：指定启动皮肤；若实例已在运行则热切换至该皮肤并立即刷新
- `--skins-dir <dir>`：指定自定义皮肤目录
- `--reset`：启动或二启时重置窗口位置至主屏并关闭鼠标穿透
- `--exit`：向已运行实例发送优雅退出广播
- `--preview <outDir>`：离线渲染 6 套常驻桌面卡片（`phase2-v11-6cards-showcase.png`）与经典皮肤多壁纸对比图

## 编写自定义皮肤（`skin.json`）

在 `skins/` 目录复制任意内置 `.json` 文件即可开始定制，颜色统一使用 CSS 格式 `#RRGGBB` / `#RRGGBBAA`、`transparent` 或语义色（`auto` / `level` / `charging` / `low`）：

- **文本占位符**：
  - 设备级：`{name}`、`{shortName}`、`{nameUpper}`、`{percent}`、`{percentText}`（无读数时为 `--`）、`{kind}`、`{kindLabel}`、`{kindUpper}`、`{transport}`、`{transportShort}`、`{status}`、`{chargingIcon}`（充电时 `⚡`）、`{budsLeft}`、`{budsRight}`、`{budsCase}`、`{budsSummary}`（TWS 三电量摘要）、`{dpi}`、`{dpiText}`（只读当前 DPI）、`{detailLine}`（自动优先显示 TWS 三电量或 `传输 · DPI` 副标题）、`{index}`（`01..08`）
  - 全局级：`{deviceCount}`、`{onlineCount}`、`{onlineCount2}`、`{chargingCount}`、`{minPercentText}`、`{appVersion}`；字面大括号用 `{{` / `}}` 转义。
- **条件显隐**：元素支持 `visibleWhen`（`any` / `online` / `offline` / `charging` / `notCharging` / `low` / `notFirst` / `hasBuds` / `noBuds` / `hasDpi` / `noDpi`）。
- **电量分段色**：`bar` / `ring` / `text` 支持 `colorStops: [{ "at": 15, "color": "#EF4444FF" }, { "at": 100, "color": "#22C55EFF" }]`。
- **安全预算**：单皮肤 JSON `≤ 256 KiB`、元素模板 `≤ 64`、展开图元 `≤ 256`、展开子图元（分段条/刻度/点阵/取景框）总预算 `≤ 1024`、所有数值坐标严禁 `NaN/Infinity`；`image` 仅允许皮肤目录内合法 PNG（无 `..`/重解析点/ADS，单图 `≤ 2 MiB`、`≤ 2048×2048`、总解码内存 `≤ 32 MB`）。
