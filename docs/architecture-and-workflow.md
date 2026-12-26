# MyFinder Device Battery 垂直模块架构与标准开发流程

> 适用版本：`v2.2.0+`｜生效日期：`2026-12-26`  
> 本文档固化本仓库的垂直模块化目录结构、跨模块依赖边界、自动化门禁与标准研发发布流程（SOP），避免多项目功能持续融合后再次出现扁平堆放、隐蔽暗疾、开关打架与发行包膨胀。

---

## 一、总体垂直架构图

```mermaid
flowchart TB
    subgraph Client["C# WinForms 客户端（scripts/src/ 10 大垂直模块）"]
        CC["ControlCenter/\n10 大页面 · 自定义控件 · 海报 · 体检台"]
        TR["Tray/\n托盘宿主 · 弹出面板 · 微拟音 · 场景联动"]
        OV["Overlays/\n桌面胶囊 · 任务栏浮层 · 本地 API · 皮肤协调"]
        SP["Supporter/\n四级徽章验签 · 双锚试摆 · 荣誉证 · 2FA"]
        FB["Feedback/\n工单提交 · 预检 · 回复轮询 · 证据采集"]
        UP["Updates/\n双密钥验签 · Orbit 8 源 · Manifest v2"]
        AU["Audio/\n端点控制 · 应用路由 · AudioBroker"]
        DV["Devices/\nHID/无线协议桥 · USB 体检 · 续航历史 · DevicePack"]
        VS["Visuals/\n调色板 · 弹簧物理 · 共享帧驱动 · 通用弹窗"]
        CR["Core/\n配置持久化 · i18n · 诊断日志 · 热键 · 系统采样"]
    end

    subgraph Engine["Python 协议引擎（engine/ 三层安全隔离）"]
        SRV["server.py\n调度与 IPC 契约"]
        GRD["hid_guard.py\nTier 0/1/2 写入防火墙"]
        PRV["providers/ + families/\n134 读取器 · 64 声明式方案族"]
        RT["runtime/\n便携精简 CPython 3.14"]
    end

    subgraph Plugin["独立桌面皮肤与伴生摆件进程（plugins/transparent-skin-widget/）"]
        PH["PluginHost.cs\nSSE 回环只读消费 · 独立写权限凭据"]
        REN["SkinRenderer / CompanionRenderers\n24 套昼夜自适应皮肤 · 4 大工业级伴生摆件"]
    end

    CC --> TR & OV & SP & FB & UP & AU & DV & VS & CR
    TR --> AU & DV & VS & CR
    OV --> DV & VS & CR
    SP --> VS & CR
    FB --> DV & VS & CR
    UP --> VS & CR
    AU --> CR
    DV --> CR
    VS --> CR
    DV <-->|stdin/stdout 有界 JSON IPC| SRV
    SRV --> GRD --> PRV --> RT
    OV <-->|127.0.0.1 Token + 独立 audioToken| PH
    PH --> REN
```

---

## 二、模块职责与依赖边界

| 路径 | 职责范围 | 依赖边界 / 维护红线 |
| --- | --- | --- |
| `scripts/*.ps1` | 构建、打包、安装、签名、数据包发布入口（**15 个 `.ps1` + `validate_device_pack.py` + `app.manifest`，共 17 个根目录工程文件**） | 保持根路径稳定，外部 CI / 文档 / `.bat` 依赖这些入口；通过 `Manifest.Common.ps1` 的 `Get-DeviceBatteryCSharpSources` 统一发现源码 |
| `scripts/src/Core/` | `AppRuntime`、`DeviceSettings`、`Diagnostics`、`Localization`、`GlobalHotkeys`、`ConfigBackupArchive`、`UserAssetPackArchive`、`SystemMonitorSampler` | **目标**：最底层基础设施（不反向依赖 UI）；**现状说明**：既有代码仍少量引用 `MicroAnimationEngine` 与 `SupporterBadgeVerifier`，后续随 `v2.3+` 渐进剥离。`MYFINDER_TESTS` 下强制沙盒隔离 `DataDirectory`，热路径视觉读取优先走 `ReadFastVisual()` |
| `scripts/src/Devices/` | HID/无线/耳机协议桥接、`UsbLinkInspector`、`BatteryHistory`、`DevicePack*`、`CardImagePackMatcher`、`CustomDevice*` | **目标**：仅依赖 `Core/`；**现状说明**：少量绘制辅助仍引用 `ThemePalette` / `VisualDesign`。任何主动写入必须走 `engine/hid_guard.py` 明确通道 |
| `scripts/src/Audio/` | 系统音频端点、应用音量路由、COM 事件监听、`AudioBroker` 独立进程 | 仅依赖 `Core/`；与托盘 UI 解耦 |
| `scripts/src/Visuals/` | `ThemePalette`、`VisualDesign`、`LayeredSurface`、`SpringPhysics`、`MicroAnimationEngine`、`BackdropColorSampler`、`Themed*` | **目标**：通用视觉与动效基座；**现状说明**：部分通用控件复用 `Tray/CompactRenderer`、`TrayGlyph` 与 `Supporter` 徽章类型（`v2.3+` 可将 `CompactRenderer` / `TrayGlyph` 下沉至 `Visuals/`）。动画策略统一走 `VisualTactilePolicy` / `PopupPages.Reduced` |
| `scripts/src/Tray/` | `TrayApp`、`CompactRenderer`、`PopupPages`、`BatteryAlertMedia`（微拟音 PCM）、`SceneAutomation`、`WebhookNotifier` | 托盘常驻进程不得无休止轮询；脱离父 Job Object 启动使用 `Start.ps1 -Detached` / WMI（存在 `MYFINDER_*` 环境变量覆盖时自动保留继承） |
| `scripts/src/ControlCenter/` | 控制中心 10 大页面、自定义控件库、`PeripheralHealthTesterDialog`、`DeskSetupPoster*`、`ShowcaseDialogs` | **新增对话框/页面控制单文件 `< 1,500 LOC`**；新用户可见文案 100% 走 `lang/*.lang`；付费流光动画移出每帧 RSA 验签并限制 ~30fps |
| `scripts/src/Overlays/` | `DesktopWidget`、`TaskbarBatteryOverlay`、`LocalApiServer`、`SkinPluginLauncher` | **目标**：独立浮层与本地回环桥接；**现状说明**：部分控件引用 `ControlCenterTokens`、`ControlCenterButton` 与 `CompactRenderer`。`LocalApiServer` 严格分离只读 `token` 与 `audioToken`；`visualPreferences` 输出统一生效的微动效布尔值 |
| `scripts/src/Supporter/` | 四级支持者徽章验签、双锚试摆账本、荣誉证、VIP 群离线 2FA、礼花特效 | 试摆态永不提权到永久权益；测试永不触碰真实 `supporter-trial.dat` 或注册表 |
| `scripts/src/Feedback/` | 反馈表单、预检、图片压缩、回复轮询、脱敏硬件证据采集 | `DraftPath` 统一复用 `DeviceSettings.DataDirectory` |
| `scripts/src/Updates/` | 双密钥 RSA 验签、Orbit 8 源并发测速下载器、Manifest v2、事务快照回滚 | 严禁重命名 `outputs\AtkMouseBattery.exe` 与 `MyFinder Device Battery.exe` |

> `scripts/launcher/MyFinderLauncher.cs` 与 `scripts/device-pack/PublishCheck.cs` 为独立可执行入口，保持原路径不参与主程序编译列表。

---

## 三、五阶段标准研发与多项目融合 SOP

### 阶段 1：需求与外部项目融合冲突预审
- **配置开关冲突矩阵**：凡新增设置项（动效、省电、全屏暂停、权限、音频等），先检索是否已有语义相近的旧开关，确定**单一事实源**与双向同步语义，禁止并存两套互相打架的开关。
- **HID 安全分级**：严格遵守 Tier 0（严禁盲写/固件刷写/后台轮询写入）、Tier 1（有协议证据的电池只读查询）、Tier 2（显式用户触发且有回读确认的非破坏性控制）。
- **开源合规**：融合外部开源项目时核查许可证并更新根目录 `THIRD_PARTY_NOTICES.md`，禁止将研发调研文档（`engine/research/`、`engine/upstream-protocols.md`）打进发行包。

### 阶段 2：垂直模块归位开发
- 新增 `.cs` 必须放入 `scripts/src/<Module>/` 对应垂直模块，禁止在 `scripts/` 根目录新建 `.cs`。
- 新增用户可见文本同步写入 `lang/zh-CN.lang` 与 `lang/en-US.lang`，运行 `tools/generate_localization.py` 生成 `scripts/src/Core/Localization.Generated.cs`。
- 禁止空 `catch {}`、禁止 `engine/providers/` 使用 `print()` 或裸 `hid.device()`。
- **动效三态统一**：任何过渡动画、微动效与音效统一查询 `VisualTactilePolicy.AreTransitionsReduced` / `AreMicroAnimationsEnabled`，并与 `ReducedMotion` 保持双向同步。

### 阶段 3：离线协议与边界回归单测
必跑检查清单：
```powershell
engine\runtime\python.exe -X utf8 -I -B tools\generate_localization.py --check
engine\runtime\python.exe -X utf8 -I -B tools\check_code_hygiene.py
engine\runtime\python.exe -X utf8 -I -B tools\validate_community_contributions.py --check-repo
engine\runtime\python.exe -X utf8 -I -B -m unittest discover -s ./engine/tests -q
engine\runtime\python.exe -X utf8 -I -B -m unittest discover -s ./tests -p "test_*.py" -q
```

### 阶段 4：多配置实屏视觉与交互门禁
- 禁止只测 `Visible == true` 或只看 `DrawToBitmap` 离屏图。
- 涉及浮层、下拉框、Toast、弹窗布局变更时，必须在真实屏幕合成下验证 **深色/浅色 × `ReducedMotion` 开/关 × `1023×666` 窄窗** 组合，断言控件 `Bounds` 落在合理视口内且无 `(0,0)` 错位或文字裁切。

### 阶段 5：发行包纯净度、稳定性门禁与实机稳态验收
1. 运行 `pwsh -NoProfile -File scripts\Build.ps1`（构建主程序、启动器、皮肤插件并执行全套 `tests/Run.ps1`）。
2. 运行 `pwsh -NoProfile -File tools\bench\run-gates.ps1`，校验：
   - 500 轮窗口打开/销毁 GDI/USER 句柄净增 ≤ 15；
   - 50 轮睡眠唤醒防抖与微拟音 PCM 缓存 ≤ 30 KB；
   - **真机 `%LocalAppData%\MyFinderDeviceBattery\` 零污染**（`diagnostics.log` 与 `supporter-trial.dat` 测试前后字节与 SHA-256 完全一致）。
3. 运行 `scripts\Package.ps1`，强制校验：
   - 包内不含 `engine/research/*`、`engine/upstream-protocols.md`、`docs/images/*`、`build-info.json`；
   - 最终 ZIP 体积 **< 10.0 MB**；
   - 精简后的 `engine/runtime` 通过 `--package-smoke --once` 全部读取器导入烟测。
4. 本地升级验收时使用 WMI / `Start.ps1 -Detached` 脱离命令 Job Object 启动，跨轮次确认 `AtkMouseBattery.exe` 存活、刷新 `status.json`，并用 `argus` / `GetGuiResources` 采样稳态内存、CPU 与 GDI/USER 句柄。
5. 未获维护者明确授权前，**严禁 `git push`、创建 Release、上传 R2/网盘或通知用户群**。

---

## 四、自动化门禁一览

| 门禁 | 执行命令 / 位置 | 拦截目标 |
| --- | --- | --- |
| 垂直模块门禁 | `tools/check_code_hygiene.py` (`check_vertical_module_layout`) | 阻止 `scripts/` 根目录散落 `.cs` 或新建未登记模块（当前校验目录布局，单向依赖约束将于 `v2.3+` 逐步收紧） |
| 异常与 HID 安全门禁 | `tools/check_code_hygiene.py` | 零空 `catch`、零静默 `except`、零裸 `hid.device()`、零 `print()` |
| i18n 单一事实源门禁 | `tools/generate_localization.py --check` + CJK 棘轮 | 双语键/占位符 1:1 齐平、生成文件零漂移、硬编码中文只减不增 |
| 版本与文档同步门禁 | `tools/check_code_hygiene.py` | `release.json` == `README.md` == `CHANGELOG.md`、内置皮肤数量一致、兼容表行一致 |
| 社区共创安全门禁 | `tools/validate_community_contributions.py --check-repo` | 校验声明式设备家族与 Schema v1.2 皮肤安全性 |
| 性能与真机隔离门禁 | `tools/bench/run-gates.ps1` | 句柄泄漏、唤醒风暴、微拟音体积、真机 `%LocalAppData%` 零污染 |
| 打包纯净度与体积门禁 | `scripts/Package.ps1` | 排除内部研发文档/截图、ZIP `< 10.0 MB`、便携 Python 烟测全通过 |
