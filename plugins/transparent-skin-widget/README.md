# MyFinder 透明自定义皮肤桌面插件（独立伴生进程）

基于 MyFinder Device Battery **本机只读开放接口（`127.0.0.1` JSON-RPC 2.0 / SSE）** 开发的轻量独立桌面透明插件（纯 .NET Framework 4.x + Win32 `UpdateLayeredWindow`，零外部依赖，单 EXE 约 60–90 KB，不与主程序进程内链接）。

## 核心特性

- **零脚本安全声明式 JSON 皮肤（Schema v1）**：支持 `horizontal` / `vertical` / `grid` / `absolute` 布局与 `rect` / `pill` / `text` / `bar` / `ring` / `icon` / `image` 原语，自带 `skins/skin.schema.json`（VS Code 自动补全与校验）。
- **逐像素真透明与全壁纸防吃字**：采用 `CreateDIBSection` 32bpp 预乘 BGRA + `UpdateLayeredWindow`，支持 `0%` 完全无底板透明与 `haloColor` / `haloWidth` 5 向反差描边。
- **热重载与零崩溃回退**：直接编辑 `skins/*.json` 保存后 220ms 自动生效；若 JSON 语法有误，保留上次有效皮肤并在右上角提示「皮肤错误」。
- **鼠标穿透与零锁死设计**：
  - 支持 `WS_EX_TRANSPARENT` + `WM_NCHITTEST -> HTTRANSPARENT` 鼠标穿透；
  - 穿透状态下按住 **`Ctrl + 左 Alt`** 悬停在皮肤上可临时解锁拖动（自动排除 AltGr `VK_RMENU` 误触发）；
  - 独立插件托盘右键菜单可随时切换皮肤、解锁穿透、归位重置；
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
2. **推荐方式（控制中心一键管理）**：打开 MyFinder Device Battery **控制中心 → 设置 → 透明自定义皮肤插件（扩展）**，点击 **「一键启动」** 即可自动开启本机只读开放接口并拉起 `MyFinderSkinWidget.exe`，同时支持热切换皮肤、归位解锁、优雅停止与打开自定义皮肤目录。
3. **独立方式**：也可在「控制中心 → 设置」手动开启本机只读开放接口后，直接启动 `dist\MyFinderSkinWidget.exe`（内置 4 套开箱皮肤：`glass-minimal.json`、`neon-hud-rings.json`、`vertical-bars-card.json`、`desktop-corner-grid.json`）。
4. **自定义皮肤持久化目录**：将自制 `.json` 皮肤放入 `%LocalAppData%\MyFinderSkinWidget\skins`（通过控制中心或托盘菜单「打开自定义皮肤目录」直达），同名文件优先于内置皮肤且**主程序升级时不会被覆盖**。

### 命令行参数

- `--skin <filename.json>`：指定启动皮肤；若实例已在运行则热切换至该皮肤并立即刷新
- `--skins-dir <dir>`：指定自定义皮肤目录
- `--reset`：启动或二启时重置窗口位置至主屏并关闭鼠标穿透
- `--exit`：向已运行实例发送优雅退出广播
- `--preview <outDir>`：离线渲染所有皮肤在浅色/暗色/彩色壁纸下的预览对比图

## 编写自定义皮肤（`skin.json`）

在 `skins/` 目录复制任意内置 `.json` 文件即可开始定制，颜色统一使用 CSS 格式 `#RRGGBB` / `#RRGGBBAA`、`transparent` 或语义色（`auto` / `level` / `charging` / `low`）：

- **文本占位符**：`{name}`、`{shortName}`、`{percent}`、`{percentText}`（无读数时为 `--`）、`{kind}`、`{kindLabel}`、`{transport}`、`{status}`、`{chargingIcon}`（充电时 `⚡`）、`{deviceCount}`、`{appVersion}`；字面大括号用 `{{` / `}}` 转义。
- **条件显隐**：元素支持 `visibleWhen`（`any` / `online` / `offline` / `charging` / `notCharging` / `low`）。
- **电量分段色**：`bar` / `ring` / `text` 支持 `colorStops: [{ "at": 15, "color": "#EF4444FF" }, { "at": 100, "color": "#22C55EFF" }]`。
- **安全预算**：单皮肤 JSON `≤ 256 KiB`、元素模板 `≤ 64`、展开图元 `≤ 256`、`image` 仅允许皮肤目录内合法 PNG（无 `..`/重解析点/ADS，单图 `≤ 2 MiB`、`≤ 2048×2048`、总解码内存 `≤ 32 MB`）。
