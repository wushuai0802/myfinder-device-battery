# 透明皮肤插件创作与自定义指南（Skin Authoring Guide）

> 适用对象：`MyFinderSkinWidget.exe`（`plugins/transparent-skin-widget/`），对应 Schema v1（含 v1.1 兼容扩展）。  
> 全部皮肤均为**零脚本声明式 JSON**，通过主程序本机只读开放接口（`127.0.0.1` JSON-RPC 2.0 / SSE，见 [`docs/local-api.md`](./local-api.md)）获取实时快照，不执行任何脚本、不涉及任何硬件写入。

---

## 1. 快速上手与热重载工作流

1. **打开用户自定义皮肤目录**（推荐）：
   - 在 MyFinder **控制中心 → 桌面插件 → 自定义皮肤目录 → 打开目录**，或直接前往：
     ```text
     %LocalAppData%\MyFinderSkinWidget\skins\
     ```
   - 放入该目录的 `.json` 皮肤**在主程序升级时不会被覆盖**；若文件名与内置皮肤同名，则优先加载你的自定义版本。
2. **从最小模板开始**：
   - 将本目录中的任一内置 `.json` 皮肤复制一份到用户目录并重命名（如 `my-custom-card.json`），修改顶层 `id` 与 `name`。
3. **220ms 实时热重载**：
   - 保存文件后，运行中的 `MyFinderSkinWidget.exe` 会在 **约 220ms** 内自动重新解析并刷新画面；
   - 若 JSON 存在语法错误或超出安全预算，窗口会保留上一次有效皮肤并在右上角提示「皮肤错误」，绝不崩溃。
4. **离线多壁纸预览（开发者可选）**：
   ```powershell
   pwsh -File .\plugins\transparent-skin-widget\build.ps1
   .\plugins\transparent-skin-widget\dist\MyFinderSkinWidget.exe --preview .\tmp\skin-preview
   ```

---

## 2. 最小可用皮肤模板（Schema v1）

以下模板可直接保存为 `%LocalAppData%\MyFinderSkinWidget\skins\starter-card.json` 使用，支持鼠标只读 DPI 标签与 TWS 真无线耳机三电量自动切换：

```json
{
  "$schema": "./skin.schema.json",
  "schema": 1,
  "id": "starter-card",
  "name": "入门示例卡片",
  "category": "card",
  "tag": "示例模板",
  "author": "Community",
  "description": "最小声明式自定义皮肤示例，支持自动语义色、TWS 三电量与鼠标只读 DPI。",
  "canvas": {
    "padding": 12,
    "cornerRadius": 16,
    "background": "#121826E2",
    "borderColor": "#FFFFFF24",
    "borderWidth": 1.0,
    "shadowOpacity": 48
  },
  "layout": {
    "mode": "vertical",
    "itemWidth": 248,
    "itemHeight": 54,
    "gap": 8,
    "headerHeight": 26,
    "maxDevices": 4,
    "emptyText": "暂无在线外设"
  },
  "elements": [
    {
      "type": "text",
      "x": 14,
      "y": 9,
      "width": 120,
      "height": 18,
      "text": "外设电量",
      "fontFamily": "Segoe UI",
      "fontSize": 11.5,
      "bold": true,
      "align": "left",
      "color": "#F8FAFCFF"
    },
    {
      "type": "text",
      "anchor": "topRight",
      "x": 14,
      "y": 9,
      "width": 100,
      "height": 18,
      "text": "{onlineCount} 台在线",
      "fontFamily": "Segoe UI",
      "fontSize": 10,
      "align": "right",
      "color": "#94A3B8FF"
    }
  ],
  "deviceTemplate": [
    {
      "type": "rect",
      "x": 0,
      "y": 0,
      "width": 248,
      "height": 54,
      "cornerRadius": 12,
      "fill": "#FFFFFF14",
      "stroke": "#FFFFFF1E",
      "strokeWidth": 1.0
    },
    {
      "type": "icon",
      "icon": "auto",
      "x": 10,
      "y": 10,
      "width": 16,
      "height": 16,
      "color": "auto"
    },
    {
      "type": "text",
      "x": 32,
      "y": 8,
      "width": 148,
      "height": 18,
      "text": "{name}",
      "fontFamily": "Segoe UI",
      "fontSize": 11,
      "bold": true,
      "align": "left",
      "color": "#F8FAFCFF"
    },
    {
      "type": "text",
      "x": 184,
      "y": 7,
      "width": 54,
      "height": 18,
      "text": "{chargingIcon}{percentText}",
      "fontFamily": "Segoe UI",
      "fontSize": 12,
      "bold": true,
      "align": "right",
      "color": "#F8FAFCFF",
      "colorStops": [
        { "at": 15, "color": "#FB7185FF" }
      ]
    },
    {
      "type": "text",
      "x": 32,
      "y": 26,
      "width": 206,
      "height": 14,
      "text": "{detailLine}",
      "fontFamily": "Segoe UI",
      "fontSize": 9.5,
      "align": "left",
      "color": "#94A3B8EB"
    },
    {
      "type": "bar",
      "x": 32,
      "y": 43,
      "width": 206,
      "height": 5,
      "cornerRadius": 2.5,
      "trackColor": "#FFFFFF1C",
      "fill": "auto"
    }
  ]
}
```

---

## 3. 顶层结构与布局模式

| 字段 | 必填 | 说明 |
|---|---|---|
| `schema` | 是 | 固定为整数 `1` |
| `id` | 是 | 皮肤唯一标识（1–48 字符） |
| `name` | 是 | 控制中心画廊与托盘菜单展示名称（1–48 字符） |
| `category` | 否 | `"card"`（常驻桌面卡片，默认）或 `"compact"`（紧凑浮标/窄条） |
| `tag` / `author` / `description` | 否 | 画廊角标（≤32）、作者（≤64）、简介（≤160） |
| `canvas` | 是 | 画布内边距、圆角、背景/渐变（`background` / `backgroundEnd` / `gradientAngle`）、内高光（`innerHighlightColor`）、边框与阴影 |
| `layout` | 是 | 布局模式与设备卡片尺寸：`mode` 可选 `horizontal` / `vertical` / `grid` / `absolute`；支持 `headerHeight` / `footerHeight`、`columns`（1–4）、`maxDevices`（1–8）、`filterKinds` |
| `elements` | 否 | 皮肤级静态或全局汇总图元（最多 64 个），支持 `anchor`: `topLeft` / `topRight` / `bottomLeft` / `bottomRight` |
| `deviceTemplate` | 否 | 按在线设备逐项展开的模板图元（最多 64 个） |

---

## 4. 支持的 10 种声明式图元

| `type` | 用途与关键属性 |
|---|---|
| `rect` | 圆角/直角矩形；支持 `cornerRadius`、`fill`、`fillEnd`、`gradientAngle`、`stroke`、`strokeWidth` |
| `pill` | 全圆角胶囊（高度一半自动为圆角）；常用于状态徽章、DPI 胶囊、TWS 左/右/仓小标 |
| `text` | 文本标签；支持占位符、`fontFamily`、`fontSize`（7–96）、`bold`、`align`（`left`/`center`/`right`）、`haloColor`/`haloWidth`（全壁纸防吃字描边） |
| `bar` | 电量进度条；支持 `direction`（`ltr`/`rtl`/`btt`）、`segments`（0–32 分段工业条）、`segmentGap`、`trackColor`、`fill` |
| `ring` | 电量圆环/仪表盘；支持 `startAngle`、`sweepAngle`、`strokeWidth`、`ticks`（0–60 机械刻度）、`trackColor`、`fill` |
| `line` | 分割线或装饰线；用于横向窄条的设备分隔（配合 `visibleWhen: "notFirst"`） |
| `brackets` | HUD 四角取景框装饰；支持 `armLength`（4–48）、`stroke`、`strokeWidth` |
| `dots` | 点阵背景纹理；支持 `cols`（1–24）、`rows`（1–16）、`dotSize`、`dotGap`、`color` |
| `icon` | 内置矢量图标；`icon` 可选 `auto` / `mouse` / `keyboard` / `headset` / `speaker` / `gamepad` / `bolt` / `device` |
| `image` | 皮肤目录内相对路径 PNG（`src`）；严禁 `..`、盘符、UNC、NTFS ADS 或符号链接 |

---

## 5. 文本占位符、条件显隐与颜色语义

### 5.1 文本占位符

- **设备级（用于 `deviceTemplate`）**：
  - 基础：`{name}`、`{shortName}`、`{nameUpper}`、`{percent}`、`{percentText}`（无读数时为 `--`）、`{kind}`、`{kindLabel}`、`{kindUpper}`、`{transport}`、`{transportShort}`、`{status}`、`{chargingIcon}`（充电时为 `⚡`）、`{index}`（`01`..`08`）
  - 真无线三电量（TWS）：`{budsLeft}`、`{budsRight}`、`{budsCase}`、`{budsSummary}`（如 `L85⚡ R75 C60`）
  - 只读鼠标 DPI：`{dpi}`（如 `1600`）、`{dpiText}`（如 `1600 DPI`）
  - 智能副标题：`{detailLine}`（有 TWS 三电量优先展示三电量摘要；有 DPI 展示 `传输 · DPI`；否则展示 `传输 · 状态`）
- **全局级（用于 `elements` 或 `deviceTemplate`）**：
  - `{deviceCount}`、`{onlineCount}`、`{onlineCount2}`、`{chargingCount}`、`{minPercentText}`、`{appVersion}`
- **字面大括号转义**：使用 `{{` 和 `}}` 输出单个 `{` 或 `}`。

### 5.2 条件显隐（`visibleWhen`）

| 值 | 触发条件 |
|---|---|
| `any` | 始终显示（默认） |
| `online` / `offline` | 设备在线 / 离线 |
| `charging` / `notCharging` | 设备充电中 / 未充电 |
| `low` | 设备处于低电量状态 |
| `notFirst` | 索引 `>= 1`（常用于第 2 台及之后设备的分割线） |
| `hasBuds` / `noBuds` | 设备包含 / 不包含 TWS 左/右/充电仓读数 |
| `hasDpi` / `noDpi` | 设备包含 / 不包含只读 `dpi.current` |

### 5.3 颜色格式与分段着色

- **颜色字面量**：CSS 格式 `#RRGGBB` 或 `#RRGGBBAA`（Alpha 在后），或 `transparent`。
- **语义令牌**：`auto` / `level` / `charging` / `low`（自动同步主程序「电量语义色」设置：中性静谧 / 经典三色 / 极简单色）。
- **自定义阈值分段（`colorStops`）**：按 `at`（0–100）升序匹配首个 `>= percent` 的颜色，例如低电标红：
  ```json
  "colorStops": [
    { "at": 15, "color": "#FB7185FF" },
    { "at": 100, "color": "#F8FAFCFF" }
  ]
  ```

---

## 6. 安全边界与资源预算

为确保皮肤插件在常驻桌面时零崩溃、零安全风险且静置占用接近 0% CPU，`SkinLoader` 与 `SkinSecurity` 强制校验以下红线：

- **文件体积**：单个 `.json` 皮肤文件 `≤ 256 KiB`（UTF-8）。
- **图元预算**：`elements ≤ 64`、`deviceTemplate ≤ 64`、展开总图元 `≤ 256`、展开子图元（分段条 `segments` / 圆环刻度 `ticks` / 点阵 `dots` / 取景框 `brackets`）总计 `≤ 1024`。
- **数值校验**：所有坐标与尺寸严禁 `NaN` / `Infinity`。
- **本地图片安全**：`image.src` 仅允许皮肤目录内相对路径 PNG，拒绝路径穿越（`..`）、重解析点/符号链接、NTFS 备用数据流（`:`）和 Windows 保留设备名；单张 PNG `≤ 2 MiB`、尺寸 `≤ 2048×2048`（在 GDI+ 解码前预校验 IHDR 防解压炸弹），总解码内存 `≤ 32 MB`。
- **防穿透锁死**：鼠标穿透状态下按住 **`Ctrl + 左 Alt`** 悬停在皮肤上即可临时解锁拖动，也可在控制中心或托盘菜单点击「归位解锁」。
