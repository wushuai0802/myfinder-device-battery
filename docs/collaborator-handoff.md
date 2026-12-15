# MyFinder Device Battery — GitHub 协助者工程交接与协作指南

> **同步基线**：`2026-12-09` ｜ **仓库**：`wushuai0802/myfinder-device-battery`（AGPL-3.0）  
> **当前版本**：正式版 **`v1.4.2`**（GitHub Latest）｜ 最新公开测试版 **`v1.4.3-beta.6`** ｜ 主干 `main` @ `5e866f2`（0 个开放 PR，下一测试版起跳 **`1.4.3-beta.7`**）

欢迎加入 **MyFinder Device Battery** 项目协作！这份交接文档汇总了项目当前基线、**UI / Plugin / Devices / Release** 四条并行工作线的最新同步进度、技术执行方案、安全与质量红线、本地验证命令以及推荐上手切入点，帮助你快速对齐上下文并安全高效地提交 PR。

---

## 一、项目全景与代码地图

MyFinder Device Battery 是一款面向 Windows 10/11 x64 的轻量开源外设电量与快捷控制托盘工具，采用 **「原生 .NET Framework 4.x WinForms 宿主 + 嵌入式 Python 3.14 设备读取引擎 + 独立伴生透明皮肤插件」** 三层解耦架构，发行包保持约 **`8.5 MB`**，用户无需安装 Python、厂商驱动或手工配置 VID/PID。

```mermaid
flowchart LR
    subgraph Host["宿主进程 (.NET Framework 4.x · scripts/)"]
        Tray["TrayApp / TaskbarOverlay / DesktopWidget"]
        CC["ControlCenterForm / PopupPages / AudioBroker"]
        API["LocalApiServer (127.0.0.1 只读 JSON-RPC/SSE)"]
        Guard["更新验签 / 型号数据包校验 / 自启诊断"]
    end

    subgraph Engine["嵌入式读取引擎 (Python 3.14 · engine/)"]
        Srv["server.py 协议调度 & 状态投影"]
        Topo["topology.py + battery_hid.py 描述符证明"]
        HGuard["hid_guard.py 分级写门禁防火墙"]
        Prov["providers/*.py (124 读取器) + families/builtin/*.json (49 方案族)"]
    end

    subgraph Plugin["独立伴生进程 (plugins/transparent-skin-widget/)"]
        Skin["MyFinderSkinWidget.exe (UpdateLayeredWindow JSON 皮肤)"]
    end

    Host -- "stdin/stdout JSON 协议" --> Engine
    Engine -- "只读/受控 HID · BLE WinRT · 串口 · XInput" --> HW["外设硬件 (1,075 静态索引设备)"]
    API -- "127.0.0.1 Bearer Token 只读推送" --> Skin
```

### 关键目录职责

| 目录 / 文件 | 职责说明 |
|---|---|
| `scripts/*.cs` / `scripts/*.ps1` | Windows 原生 WinForms 宿主 UI、任务栏浮层、悬浮卡、控制中心、音频控制、本机只读开放接口、构建与打包脚本 |
| `engine/providers/*.py` | 独立设备协议读取器（HID / BLE / 串口 / XInput / Phone Link 等） |
| `engine/families/builtin/*.json` | 声明式协议方案族（JSON 配置驱动，免写样板代码，优先使用） |
| `engine/topology.py` / `battery_hid.py` / `hid_guard.py` | Windows HID 描述符报告长度证明、USB 父设备拓扑绑定、分级写门禁防火墙 |
| `engine/compatibility.json` / `engine/upstream-protocols.md` | 兼容目录真源与协议证据库；运行 `engine/catalog.py --sync-docs` 自动同步 `docs/compatibility.md` |
| `plugins/transparent-skin-widget/` | 独立伴生透明桌面皮肤插件（纯 .NET 4.x，10 套内置 JSON 皮肤与 Schema） |
| `lang/` | 轻量外部语言包（`zh-CN.lang`、`en-US.lang`） |
| `devices/` | 远程型号数据包源文件与校验快照（见 `docs/device-pack.md`） |
| `engine/tests/` & `tests/` | Python 离线协议单测（2,100+）与跨端引擎/拓扑缓存/C# 宿主回归测试（730+） |
| `docs/` | 架构设计（`docs/design/architecture-v2.md`）、本机 API 规范（`docs/local-api.md`）、验证规范（`docs/verification.md`）、上游许可证记录（`docs/upstream-licenses.md`） |

---

## 二、四条并行工作线实时进度与边界

项目长期按 **UI / Plugin / Devices / Release** 四条主线并行推进，各自职责边界清晰、通过双轨 CI 合入 `main`。

### 1. UI 工作线（`scripts/*.cs`、`lang/*.lang`）

- **当前同步进度（截至 `v1.4.3-beta.6`）**：
  - 2026-12-08/09 近期反馈的 UI 缺陷与需求已**全部清零合并**（0 个开放 UI PR），当前进入社区浸泡观察阶段。
  - **近期已落地核心能力**：
    - **悬浮卡交互**：鼠标内联切 DPI 档位与自定义 1–6 档位改值及即时同步（`#1985`）；单应用音频输出路由切换（`#1984`）；默认音频输入（麦克风）一键切换（同步系统/媒体/通讯三角色并带回读与原子回滚，`#2239`）；可选主面板常驻活跃应用音量滑条（吸收社区 PR `#2222`）。
    - **任务栏与桌面体验**：支持 Windows 自动隐藏任务栏唤出跟随显示与收起即隐（`#2256`/`#2341`）；消除全屏切窗口任务栏浮层闪烁与恢复桌面小组件外观调节（`#2154`）；补齐网格外接充与任务栏 TWS 内联充电闪电（`#2229`）；支持窄版排版、拥挤分级退避、多屏独立与单设备自定义图标持久化（`#2006`）。
    - **续航、提醒与自启**：按「日常使用习惯 / 连续活跃耗电」双模式估算续航（`#2195`）；7 天历史 `START` 断点与 4 档粗粒度低电校准；XInput 手柄低电震动与自定义 `.wav` 音效；修复空闲跳过轮询导致无线键盘 150 秒假休眠抖动（`#2250`）；启动时自动修复移动绿色目录后的失效自启快捷方式并检测 `RUNASADMIN` 提权拦截自启（`#2325`）。
    - **多语言与外部扩展**：轻量 `key = value` 外部语言包机制（`lang/zh-CN.lang`、`lang/en-US.lang`），支持设置页一键检查更新（`#1912`）。
- **执行方案与开发边界**：
  - **零外部运行时依赖**：仅使用 Windows 自带 .NET Framework 4.x 与 Win32 P/Invoke，**禁止引入外部 NuGet 包或重型 UI 框架**。
  - **UI 线程零阻塞**：任何 HID/DPI 请求、音频端点切换、网络更新检查必须在后台队列执行（如 `AudioBroker` 单飞队列），绝不在 WinForms UI 线程同步等待。
  - **配置向后兼容**：`DeviceSettings.cs` 新增字段必须严格递增 `Order` 序号、提供安全 `Defaults()`/`Validate()` 归一化，不能破坏老版本用户 `settings.json`。
  - **静态卫生门禁**：`tools/check_code_hygiene.py` 强制约束 C# 空 `catch` 数量不得突破上限（当前 `129/151`），新增代码严禁吞异常静默失败。
  - **性能与内存红线**：任何渲染/动画改动必须通过 `tests/Run-Performance.ps1 -Animate`，禁止常驻高频率轮询定时器或无界 GDI 句柄泄漏。

---

### 2. Plugin 工作线（`plugins/transparent-skin-widget/` & `scripts/LocalApiServer.cs`）

- **当前同步进度**：
  - 独立透明皮肤伴生进程 `MyFinderSkinWidget.exe` 已具备完整生产可用能力，处于**稳定运行与生态扩展期**（0 个开放 Plugin PR）。
  - **已落地核心能力**：
    - **独立零侵入架构**：纯 .NET Framework 4.x + Win32 `UpdateLayeredWindow`（32bpp 预乘 BGRA 真透明 + PerMonitorV2 DPI），单 EXE 约 90 KB，不与主程序进程内链接。
    - **10 套内置 JSON 皮肤**：6 套常驻桌面卡片（`bento-glass` 默认、`daylight-glass`、`nothing-matrix`、`analog-rack`、`cyber-telemetry`、`mond-minimal`）+ 4 套经典紧凑皮肤，自带 `skins/skin.schema.json` 与 220ms 热重载、错误零崩溃回退。
    - **穿透与控制中心联动**：支持 `WS_EX_TRANSPARENT` 鼠标穿透 + `Ctrl + 左 Alt` 临时悬停解锁拖动；与主程序「控制中心 → 桌面插件」页双向状态同步；自定义皮肤存放在 `%LocalAppData%\MyFinderSkinWidget\skins`，主程序升级不覆盖。
    - **高安全本机只读开放接口（`LocalApiServer.cs`）**：默认关闭，开启后仅监听 `127.0.0.1`，通过私有 ACL `api-session.json` + 256-bit Bearer Token + `GetExtendedTcpTable` 核验主程序存活 PID 鉴权；已支持 `getSnapshot` / `listDevices`、`visualPreferences` 同步、SSE `micro_event` 有限微动效、TWS `buds` 三电量以及只读 `dpi.current`。
- **执行方案与开发边界**：
  - **严格只读接口红线（`docs/local-api.md`）**：`LocalApiServer` **永久禁止**绑定非环回地址、禁止接收 URL Query 传 Token、拒绝一切带 `Origin` 头的跨站请求；**严禁暴露任何 HID 写入、DPI 修改、`targetToken`、设备底层路径或序列号**。
  - **零脚本安全声明式皮肤**：皮肤仅允许声明式 JSON 图元（`rect` / `pill` / `text` / `bar` / `ring` / `line` / `brackets` / `dots` / `icon` / `image`），**禁止引入 JS/Lua/脚本解释器或任意反射执行**；保持 100% 向后兼容 `schema: 1`。
  - **渲染与资源预算**：单皮肤 JSON `≤ 256 KiB`、模板 `≤ 64`、展开图元 `≤ 256`、子图元 `≤ 1024`、坐标严禁 `NaN/Infinity`；`image` 仅限皮肤目录内合法 PNG（防 `..`/重解析点/ADS，`≤ 2 MiB`、`≤ 2048×2048`、总解码内存 `≤ 32 MB`）。
  - **独立构建与自测**：改动插件需在 `plugins/transparent-skin-widget/` 运行 `pwsh -File .\build.ps1` 并确保 `SkinWidgetTests.cs` 全绿。

---

### 3. Devices 工作线（`engine/`、`devices/`）

- **当前同步进度（截至 `main@5e866f2`）**：
  - **硬件覆盖规模**：**124 个内置读取器** + **49 个声明式方案族** + **1,075 台静态索引设备**，叠加 AirPods BLE 原生 WinRT 三电量、Phone Link 手机电量、蓝牙系统属性、XInput 手柄及标准 HID 电量字段。
  - **最新合入（`beta.6` 之后今日首轮 Wave 1，PR `#2379` @ `5e866f2`）**：新增黑爵 AJ159 星闪版（`7768:6426` 零写入被动监听）、赛睿 Arctis Nova 7 WoW Edition（`1038:22AB`）& Rival 650 Wireless（`1038:1726/172B`）、西伯利亚 K03S（`36F9:C009`），并登记狼蛛 AULA G9（`#2368`）与阿斯盾 G04 Pro（`#2367`）用户实机验证。
  - **近期关键架构成果**：
    - 狼蛛 AULA G9（`38A6:0021/0030`）P0 修复，切纯被动零写入杜绝误关空间音频；
    - 罗技 HID++ `0x2202` 多页/多段 DPI 与 GPW4 板载 `0x8100 fn 12` 易失切档完整打通；
    - AirPods BLE 彻底改为纯 Python `ctypes` WinRT COM 进程内扫描（零 PowerShell 子进程）；
    - ATK 战斧手柄移除闭源 DLL 改为纯 Python 64B 只读解码；
    - 声明式引擎支持受限 `prelude` 预热帧 + `120s` 单调时钟冷却（已验证西伯利亚 T10 冷启动）；
    - 敏感 2.4G 耳机（雷蛇 Barracuda / HyperX 等）统一接入 `ReceiverRateGate` 限频退避防干扰音频。
- **执行方案（开源优先 Clean-Room 流程）**：
  1. **先搜成熟开源方案**：遇到缺失协议或新硬件，先主动检索维护活跃、许可证兼容的开源驱动与社区资料（如 Solaar、OpenMouse、OpenRazer、HeadsetControl、OpenLinkHub、BrimDeck、Octans、Wireless-Device-Battery-Monitor、battery-hub、SDL 等）及公开官方网页驱动协议事实，避免重复造轮子。
  2. **Clean-Room 独立实现与署名**：绝不直接复制不兼容许可证代码，更**严禁将任何厂商闭源 DLL 或二进制程序提交进仓库**；以独立 Clean-Room Python/JSON 重写后，如实登记协议来源、证据与许可证至 `engine/upstream-protocols.md`、`engine/compatibility.json` 与 `THIRD_PARTY_NOTICES.md`。
  3. **静态分析红线**：对厂商驱动安装包或程序仅允许**静态分析**，绝不执行来源不明或高风险外部脚本。
  4. **声明式优先**：标准一问一答或纯监听协议优先新增 `engine/families/builtin/<brand>.json`；仅在需要多通道状态机、串口/BLE 或复杂去重时编写独立 `engine/providers/<name>.py` 并在 `engine/server.py` 注册。
- **不可妥协的分级 HID 安全边界（Tier 0 / Tier 1 / Tier 2）**：
  - **Tier 0（硬红线，永不放松）**：
    - 严禁发送出厂重置、配对/解绑、固件刷写/Bootloader 或无依据盲写指令；
    - 后台定时 `poll` **绝对禁止**发送任何设备配置写入命令；
    - 所有新增读取器必须使用 `hid_guard.open_device()`，**严禁新增裸 `hid.device()`**（CI 门禁 `raw_hid_device <= 91`）。
  - **Tier 1（文档化只读电量查询）**：
    - 设备支持主动推送电量时，**优先零写入被动监听**（并登记至 `PASSIVE_READ_ONLY_PROVIDERS`）；
    - 需要主动查询时，必须具备精确 `VID:PID` + Usage Page/Usage + 报告长度证明（在 `topology.py` / `battery_hid.py` 补齐描述符证明）与严格响应特征校验。
  - **Tier 2（用户显式非破坏控制，如悬浮卡 DPI 切档/改值）**：
    - 必须走 `engine/hid_guard.py` 独立的 `explicit_user_control` 通道，与后台 `poll` 严格物理隔离；
    - 强制设备身份令牌绑定、安全范围/步进校验（`100–20000`）、单次点击写预算及写后回读确认（板载只读锁定优雅提示，绝不写 Flash）。
  - **验证分级与隐私红线**：
    - 新读取器统一标为 **C 级（待实机验证）**（除非项目维护者在真实硬件上验收）；用户实机回报后可标注「用户实机验证，#N」但仍保持 C 级；
    - 诊断日志与 `provider.diagnostics()` **严禁打印设备原始路径（`\\?\`）或序列号**，不得出现裸 `print()`（CI 门禁 `provider_prints == 0`）。

---

### 4. Release & CI 工作线（`.github/workflows/`、`release.json`）

- **当前同步进度**：
  - 正式版（GitHub Latest）：**`v1.4.2`**（保持稳定，不轻易覆盖）。
  - 测试版（Prerelease）：已完成 `v1.4.3-beta.1` → **`v1.4.3-beta.6`** 共 6 轮高频测试版迭代；当前 `main@5e866f2` 已领先 `beta.6` 1 个设备 PR（`#2379`），下一测试版号为 **`1.4.3-beta.7`**。
  - 自动化工作流：
    - `ci.yml`：双轨强制校验（`protocols` Ubuntu 10 分钟 + `windows` Windows 全量构建/性能/打包/隔离冒烟 20 分钟）。
    - `issue-triage.yml` & `close-stale-needs-info.yml`：程序内反馈自动分类打标、固定首次回复、14 天无补充自动关闭。
- **发版节奏与协作分工边界**：
  - **何时发测试版**：当经过双轨 CI 验证的 `engine/` 或 `scripts/` 实质修复/适配合入 `main` 后，即可按需切测试版（`--prerelease --latest=false`）；纯文档/测试/工作流改动不单独触发发版。
  - **何时转正正式版**：仅当近期测试版经社区浸泡至少一轮巡检、确认无新增回归缺陷时，由维护者统一转正发布 `v1.4.3` 稳定版（切换 `Latest`）。
  - **职责边界**：
    - **协助者负责**：特性/修复分支开发、补齐离线单测与文档同步、发起 PR 并确保双轨 CI 全绿、参与 Issue 协议调研与代码 Review；**PR 中不要擅自修改 `release.json` 版本号**。
    - **项目维护者负责**：PR 最终合入、版本提交与 `v*` 标签、离线 RSA-2048 签名与更新器验签门禁、GitHub Release 发布、国内镜像同步及安全敏感处置。

---

## 三、本地开发、验证与 PR 提交流程

### 1. Python / 协议侧必跑校验（对应 CI `protocols` 作业，Linux / Windows 通用）

修改任何 `engine/`、`devices/` 或 `docs/compatibility.md` 后，提交 PR 前请务必全部跑绿：

```bash
# 1. 同步兼容目录表格（切勿手工编辑 docs/compatibility.md 自动生成段落）
python engine/catalog.py --sync-docs

# 2. 校验型号数据包与完整快照
python -I -B scripts/validate_device_pack.py

# 3. 静态卫生与版本/门禁对齐检查（含 raw_hid_device / py_silent_except / cs_empty_catch / THIRD_PARTY_NOTICES）
python -I -B tools/check_code_hygiene.py

# 4. 运行两套完整 Python 离线单测（均无需真实 hidapi 硬件）
python -I -B -m unittest discover -s engine/tests -q
python -I -B -m unittest discover -s tests -p "test_*.py" -q
```

### 2. Windows 宿主构建与性能验证（对应 CI `windows` 作业，修改 `scripts/` 或 `plugins/` 时必跑）

```powershell
# 构建宿主并运行全量 C# 单元测试（Build.ps1 内部已自动调用 tests/Run.ps1）
pwsh -File ./scripts/Build.ps1 -OutputDirectory ./tmp/build

# 运行渲染与重复交互生命周期性能基准
pwsh -File ./tests/Run-Performance.ps1 -OutputDirectory ./tmp/perf -Animate

# 如修改透明皮肤插件，额外运行插件构建与单测
pwsh -File ./plugins/transparent-skin-widget/build.ps1
```

### 3. PR 与社区沟通规范

- **分支与提交**：从最新 `main` 切出清晰命名的独立分支（如 `feat/device-xxx`、`fix/ui-xxx`、`feat/plugin-xxx`），**每个 PR 聚焦单一主题**，避免 UI 与无关设备改动混杂；合入后自动采用 Squash Merge 并保留 `Co-Authored-By` 贡献者署名。
- **测试要求**：任何新设备读取器、协议分支、描述符回退或 UI 修复都必须附带对应的离线回归测试（Mock HID 响应 / 拓扑描述符 / C# 单元测试），并在 PR 描述中附上精确的协议依据或关联 Issue 号。
- **Issue 回复原则**：
  - 使用简明、非技术化的中文（尽量 ≤ 3 句、每次只提一个清晰诉求）；
  - **在 PR 真正合并并发布新版本之前，严禁向用户承诺「下版必带/已修复」**（统一表述为「正在研究/已有线索」）；
  - 新版本发布后回访设备工单时，明确标注「C 级待实机验证」并请用户核对与官方软件的电量是否一致，不要夸大未收录 PID 的覆盖范围。
- **安全提醒（防供应链与恶意评论投毒）**：
  - 近期 GitHub 公共 Issue 出现伪装成热心用户的 ClickFix 机器人评论（诱导打开 PowerShell 执行混淆的 `iex (irm ...)` 远程木马脚本）。**切勿执行 Issue 评论中的陌生命令行或下载非官方可疑链接**；若在巡检中发现此类恶意评论，请第一时间通知维护者删除。

### 4. 加固类 PR 的红线（2026-12-15 起执行）

最近两轮共审了 71 个加固 PR，其中 24 个因同一类问题需要返工。**首要原则：任何加固都不能让今天能读到的设备、能打开的数据变得读不到。** 只拦截明显非法的输入（类型错误、越界、畸形清单条目）可以；收紧对真实设备、真实路径的接受范围不行。

**红线一：写入失败时，不能比 `main` 更早放弃。**

- 写入是否失败的判定，统一用 `type(n) is not int or n <= 0 or n < len(request)`。Windows hidapi 会把短写补齐到报告长度并返回补齐后的长度，所以**不要用 `!=` 或 `== len(...)`**，除非缓冲区本身已是完整报告长度。
- 先看 `main` 在写失败时怎么做，再保持同样的结果（加一条诊断日志没问题）：
  - `main` 是 `continue`（重试）→ PR 也必须继续重试，不能改成 `return None`；
  - `main` 是 `break` 进入更完整的备用查询 → 备用查询必须还能走到；
  - `main` 忽略写入返回值、照样读 → PR 记日志后**照样读**；
  - 可选的前置写入（探测、读型号名、唤醒）失败 → **跳过这一步，电量查询照样发**。
- 典型反例：#3042 达尔优（A980 有线会偶发返回 -1，第一次失败就放弃会让它读不到）、#3029 漫步者、#3030 BigBigWon、#3012 Keychron、#2992 Audeze。
- 新增读取轮数上限时，必须比 `main` 的超时窗口宽松得多（例如 1 秒窗口至少给 1000 次以上），不能在超时到达前截断真实回包。

**红线二：文件和路径检查，不能让用户现有的数据、设置读不到或写不进。**

- 不要因为**上级目录**是 junction、符号链接、挂载点而拒绝读写：很多用户把 AppData、音乐、文档迁到了其他盘再用 junction 指回。只检查目标文件本身是不是重解析点即可（OneDrive 云占位文件要放行）。
- 不要因为是映射网络盘、或 `GetFinalPathNameByHandle` 拿不到路径就拒绝：程序可能就运行在网络盘上。
- 读取时的共享模式保持 `FileShare.ReadWrite | FileShare.Delete`，不要收窄为 `FileShare.Read`，否则别的进程占用时会读失败、随后被空数据覆盖。
- Unicode 过滤只拦控制字符、`\u2028/\u2029` 和双向控制符（`\u061C`、`\u200E/\u200F`、`\u202A–\u202E`、`\u2066–\u2069`）；**不要整类拒绝 `UnicodeCategory.Format`**，波斯语等用户名里的 ZWNJ/ZWJ 是合法字符。
- 典型反例：#3047（存档写入遇到 junction 就拒绝，所有数据都存不了）、#3000、#3045、#3046、#3053、#3086、#3087。

**测试要求补充：** 新测试不能断言上面这些回退行为（比如断言"写失败后只发了 1 次""经 junction 读取失败"）。请为写失败的路径写"仍然重试/照样读/备用查询仍会执行"的测试。

**提交节奏：** 同一类加固请合并成少量 PR，每个 PR 合入前先本地跑完第三节的全部校验；C# 改动跑 `Build.ps1` 时每次使用全新的 `-OutputDirectory`（部分测试会在输出目录留状态），`TrayInteractionTests` 的计时检查在 `main` 上也会偶发失败，重跑确认后再判断。

---

## 四、协助者推荐上手切入清单

如果不确定第一周从哪里切入，以下是三个**低耦合、边界清晰、收益直观**的推荐方向，可按你的专长任选其一开第一个 PR：

| 方向 | 推荐起步任务 | 涉及目录 | 验收标准 |
|---|---|---|---|
| **Devices（硬件适配）** | 认领 `triage:pack-candidate` 中带完整 HID 描述符摘要且已有公开开源/网页驱动线索的设备，优先写成声明式 `engine/families/builtin/*.json` | `engine/families/builtin/`、`engine/compatibility.json`、`engine/upstream-protocols.md`、`engine/tests/` | `catalog --sync-docs` + `check_code_hygiene` + 两套单测 + 双轨 CI 全绿 |
| **Plugin（皮肤与生态）** | 新增高颜值声明式桌面皮肤（如支持 TWS `buds` 三电量或只读 `dpi.current` 展示的新卡片），或补充 OBS / Rainmeter / Stream Deck 对接示例文档 | `plugins/transparent-skin-widget/skins/`、`plugins/transparent-skin-widget/tests/`、`docs/` | `skin.schema.json` 校验通过 + `build.ps1` 单测全绿 + 严守资源与只读预算 |
| **UI（界面与国际化）** | 完善 `lang/en-US.lang` / `lang/zh-CN.lang` 近期新功能文案覆盖，或打磨控制中心/悬浮卡在高 DPI（125%/150%/200%）及多屏场景下的细节布局 | `scripts/*.cs`、`lang/*.lang`、`tests/` | `Build.ps1` + `Run-Performance.ps1` + 双轨 CI 全绿，不破坏 `DeviceSettings` 兼容性 |

---

## 五、参考文档索引（仓库内直达）

- 架构与设计原则：`docs/design/architecture-v2.md`
- 本机只读开放接口（JSON-RPC 2.0 / SSE）：`docs/local-api.md`
- 透明皮肤插件开发手册：`plugins/transparent-skin-widget/README.md`
- 型号数据包规范：`docs/device-pack.md`
- 硬件支持总表（自动生成）：`docs/compatibility.md`
- 协议证据与反汇编/开源记录：`engine/upstream-protocols.md`
- 验证规范与杀软误报说明：`docs/verification.md`、`docs/antivirus.md`
- 上游开源许可证汇总：`THIRD_PARTY_NOTICES.md`、`docs/upstream-licenses.md`
