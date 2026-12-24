# MyFinder 透明自定义皮肤桌面插件（独立伴生进程）

基于 MyFinder Device Battery **本机只读开放接口（`127.0.0.1` JSON-RPC 2.0 / SSE）** 开发的轻量独立桌面透明插件（纯 .NET Framework 4.x + Win32 `UpdateLayeredWindow`，零外部依赖，单 EXE 约 90 KB，不与主程序进程内链接）。

## 核心特性

- **零脚本安全声明式 JSON 皮肤（Schema v1 / 引擎 v1.1 兼容扩展）**：
  - 布局支持 `horizontal` / `vertical` / `grid` / `absolute`，支持 `headerHeight` / `footerHeight` 自适应卡片页眉页脚与四角锚点（`anchor: topLeft / topRight / bottomLeft / bottomRight`）。
  - 图元支持 `rect` / `pill` / `text` / `bar`（支持分段 `segments` + `segmentGap`）/ `ring`（支持机械刻度 `ticks`）/ `line` / `brackets`（HUD 四角取景框）/ `dots`（点阵纹理）/ `icon` / `image`，支持画布线性渐变（`backgroundEnd` / `gradientAngle`）与玻璃内高光描边（`innerHighlightColor`）。
  - 自带 `skins/skin.schema.json`（VS Code 自动补全与校验），严格 100% 向后兼容旧版 `schema: 1` 皮肤。
- **19 套内置开箱皮肤（13 套免费皮肤 + 6 套支持者典藏皮肤）**：免费皮肤为下列 8 套常驻桌面卡片与 5 套经典紧凑皮肤；另含 6 套 `supporter-*.json` 支持者典藏皮肤（`supporter-amber-glass` / `supporter-aurora-pulse` / `supporter-cyber-hud` / `supporter-obsidian-carbon` / `supporter-sakura-bloom` / `supporter-starlit-ink`）：
  - **常驻桌面卡片（8 套）**：
    1. `bento-glass.json`（液态玻璃便当盒 · 默认皮肤，macOS / Bento 2×2 卡片圆环）
    2. `daylight-glass.json`（晨雾浅色玻璃卡 · Fluent 浅色壁纸专属白玻璃进度条）
    3. `nothing-matrix.json`（点阵工业仪表卡 · Nothing OS 炭黑点阵 + 12 段工业条）
    4. `analog-rack.json`（博朗 / TE 机架仪 · 米白铝合金机械刻度表盘 + 信号橙指针）
    5. `cyber-telemetry.json`（战术遥测 HUD · 深空暗底 + 青色四角取景框与高反差遥测）
    6. `mond-minimal.json`（杂志排版海报 · 0% 纯透明无底板大字号壁纸融合排版）
    7. `pro-telemetry-dock.json`（全能遥测坞 · TWS 三电量与只读 DPI 纵向玻璃卡片）
    8. `tws-earbuds-studio.json`（TWS 声学舱 · 圆环图标 + 真无线左/右/充电仓三枚独立胶囊与只读 DPI）
  - **经典紧凑皮肤（5 套）**：`glass-minimal.json`、`neon-hud-rings.json`、`vertical-bars-card.json`、`desktop-corner-grid.json`、`obsidian-ultra-slim.json`（曜石极窄横向条）。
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

## 快速使用

1. 在本目录运行构建与自测脚本：
   ```powershell
   pwsh -File .\build.ps1
   ```
2. **推荐方式（控制中心「桌面插件」专页）**：打开 MyFinder Device Battery **控制中心 → 桌面插件**（左侧独立导航页，与「显示位置 → 桌面小组件」清晰分离），可一览 8 套常驻桌面卡片与 5 套经典紧凑皮肤的可视化画廊，一键启动/切换，并直接控制随主程序自启、锁定鼠标穿透、总在最前与整体不透明度。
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
