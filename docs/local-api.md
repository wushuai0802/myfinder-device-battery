# 本机只读开放接口（JSON-RPC 2.0 / SSE）

MyFinder Device Battery 宿主进程提供可选的**本机只读开放接口**，供 MyDockFinder、Rainmeter、OBS Studio、Stream Deck、透明皮肤桌面挂件或自定义桌面工具读取实时外设电量与连接状态。

> 官方完整消费者参考实现见仓库内的 [`plugins/transparent-skin-widget/`](../plugins/transparent-skin-widget/README.md)（包含 `GetExtendedTcpTable` 进程归属校验、SSE 自动重连、快照/微事件解析与 JSON 皮肤渲染）。

---

## 1. 启用与会话发现

1. 接口**默认关闭**。在「MyFinder 控制中心 → 设置」中开启 **本机只读开放接口（JSON-RPC 2.0）**（可选指定端口 `1024–65535`，留空或 `0` 表示自动分配空闲环回端口）。
2. 启动后仅监听 `127.0.0.1`（永不绑定 `0.0.0.0` 或局域网地址），生成会话级 256-bit 随机 Bearer Token（64 位十六进制字符），并以**仅当前 Windows 用户可读写的私有 DACL** 写入会话文件：
   `%LocalAppData%\MyFinderDeviceBattery\api-session.json`
   （写入前校验路径不含符号链接/联接点，且在写入密钥字节前就已应用私有 ACL。）
3. 关闭接口、切换端口或退出程序时，宿主会自动停止监听、吊销旧令牌并删除 `api-session.json`。

`api-session.json` 示例：

```json
{
  "schema": 1,
  "host": "127.0.0.1",
  "port": 51234,
  "rpcUrl": "http://127.0.0.1:51234/rpc",
  "eventsUrl": "http://127.0.0.1:51234/events",
  "token": "<64-hex-chars>",
  "pid": 12345,
  "startedAtUtc": "2026-11-25T01:55:00.0000000Z"
}
```

---

## 2. 鉴权、安全约束与配额

### 服务端强制校验

| 规则 | 行为 | 失败响应 |
|---|---|---|
| 环回 `Host` 头校验（防 DNS Rebinding） | 仅允许 `127.0.0.1`、`localhost` 或对应 `:port` | HTTP `400` `{"error":"invalid_host"}` |
| 拒绝跨站浏览器请求 | 任意携带 `Origin` 请求头的请求直接拒绝 | HTTP `403` `{"error":"origin_forbidden"}` |
| 禁止 URL 传令牌 | Query 中包含 `token=`、`auth=`、`key=` 时拒绝 | HTTP `400` `{"error":"query_token_forbidden"}` |
| Bearer Token 鉴权 | 必须携带 `Authorization: Bearer <token>`（常量时间比对） | HTTP `401` `{"error":"unauthorized"}` |
| 请求大小与解析限制 | Header 上限 `8 KiB`，Body 上限 `16 KiB`，总读取超时 `5 s`；禁止 `Transfer-Encoding` 与重复 `Host`/`Content-Length` | HTTP `400` / `413` `{"error":"body_too_large"}` |
| 并发配额 | 最大并发连接 `8`；最大并发 SSE 订阅 `4`（每个 SSE 队列最多保留最新 `4` 帧） | 超出 SSE 上限时返回 HTTP `503` `{"error":"too_many_subscribers"}` |
| 未知路由 | 仅支持 `POST /rpc` 与 `GET /events` | HTTP `404` `{"error":"not_found"}` |

### 只读边界

- 接口**严格只读**：仅开放 `ping`、`getSnapshot`、`listDevices` 三个只读 RPC 方法。
- **永不暴露**：任何 HID 写入指令、DPI 切换接口、`targetToken`、设备底层 HID/USB 路径、设备序列号或内部异常堆栈。

### 客户端接入安全建议（重要）

1. **校验会话文件不是符号链接/联接点**：读取 `api-session.json` 前检查文件属性不含 `ReparsePoint`。
2. **校验端口归属 `pid` 再发送 Token**：在发送 `Authorization: Bearer <token>` 之前，先确认 `127.0.0.1:<port>` 的 `LISTEN` 套接字确实归属 `api-session.json` 中的 `pid`（防止宿主意外崩溃后残留的旧会话文件对应的端口被同机其他进程复用）。
3. **不要持久化或硬编码 Token**：每次宿主重启都会轮换新 Token 与端口，客户端应在连接失败或收到 `401` 时重新读取 `api-session.json`。
4. **不要在网页 / OBS 浏览器源中直连接口**：浏览器环境会自动附加 `Origin` 头（触发 `403`），且容易在页面或配置中泄露令牌；请使用下方推荐的本地文本桥接方案。

---

## 3. JSON-RPC 2.0 方法（`POST /rpc`）

请求体需为合法 JSON-RPC 2.0 对象（`Content-Type: application/json`）：

```json
{"jsonrpc": "2.0", "id": 1, "method": "getSnapshot"}
```

标准错误码：
- `-32700` `Parse error`（空请求体或非合法 JSON）
- `-32600` `Invalid Request`（缺少 `jsonrpc: "2.0"` 或 `method` 字段）
- `-32601` `Method not found`（未知方法名）

### 3.1 `ping`

健康检查，返回协议版本与宿主版本：

```json
{
  "jsonrpc": "2.0",
  "id": 1,
  "result": {
    "ok": true,
    "schema": 1,
    "appVersion": "2.0.0-beta.7"
  }
}
```

### 3.2 `getSnapshot`

返回完整的脱敏设备快照与视觉偏好：

```json
{
  "jsonrpc": "2.0",
  "id": 2,
  "result": {
    "schema": 1,
    "generatedAtUtc": "2026-12-09T09:00:00.0000000Z",
    "appVersion": "2.0.0-beta.7",
    "deviceCount": 2,
    "visualPreferences": {
      "style": "native",
      "semanticColorMode": "auto",
      "enableMicroAnimations": true,
      "taskbarSurfaceMode": "transparent",
      "widgetSurfaceMode": "transparent",
      "hideOfflineDevices": true,
      "taskbarScaleMode": "auto"
    },
    "devices": [
      {
        "id": "mouse:atk-f1",
        "name": "ATK F1 Extreme",
        "kind": "mouse",
        "transport": "2.4 GHz",
        "capability": "battery",
        "percent": 82,
        "fresh": true,
        "charging": false,
        "approximate": false,
        "low": false,
        "online": true,
        "connectionState": "connected",
        "confirmedAtUtc": "2026-12-09T08:59:45.0000000Z",
        "dpi": {
          "current": 1600
        }
      },
      {
        "id": "ble:airpods-pro",
        "name": "AirPods Pro",
        "kind": "earbuds",
        "transport": "BLE",
        "capability": "battery",
        "percent": 90,
        "fresh": true,
        "charging": false,
        "approximate": false,
        "low": false,
        "online": true,
        "connectionState": "connected",
        "confirmedAtUtc": "2026-12-09T08:59:50.0000000Z",
        "buds": {
          "left": 90,
          "right": 95,
          "case": 78,
          "leftCharging": false,
          "rightCharging": false,
          "caseCharging": true,
          "leftInCase": false,
          "rightInCase": false
        }
      }
    ]
  }
}
```

#### 字段说明

- **快照顶层**：
  - `schema` (`int`)：当前固定为 `1`。
  - `generatedAtUtc` (`string`)：ISO-8601 UTC 时间戳。
  - `appVersion` (`string`)：宿主版本号。
  - `deviceCount` (`int`)：`devices` 数组长度。
  - `visualPreferences` (`object`)：宿主视觉偏好摘要（`style`、`semanticColorMode`、`enableMicroAnimations`、`taskbarSurfaceMode`、`widgetSurfaceMode`、`hideOfflineDevices`、`taskbarScaleMode`）。
- **`devices[]` 单设备字段**：
  - `id` (`string`)：稳定脱敏设备标识（不含硬件序列号或设备路径）。
  - `name` (`string`)：显示名称（含用户自定义别名）。
  - `kind` (`string`)：设备品类，如 `mouse`、`keyboard`、`headset`、`earbuds`、`gamepad`、`audio`、`device` 等。
  - `transport` (`string`)：传输方式，如 `2.4 GHz`、`BLE`、`Bluetooth`、`USB`、`audio`、`wireless`。
  - `capability` (`string`)：`"battery"` 表示支持电量读取；`"none"` 表示仅音频/无电量能力的设备。
  - `percent` (`int | null`)：`0–100` 电量百分比；无读数或 `capability == "none"` 时为 `null`。
  - `fresh` (`bool`)：本次读数是否为新鲜确认值。
  - `charging` (`bool`)：是否处于充电状态。
  - `approximate` (`bool`)：是否为粗粒度/近似估测电量。
  - `low` (`bool`)：是否已触发该设备的低电量提醒阈值。
  - `online` (`bool`)：当前是否在线。
  - `connectionState` (`string`)：连接状态（如 `connected`、`sleeping`、`disconnected`、`unknown`）。
  - `confirmedAtUtc` (`string | null`)：最近一次确认读数的 UTC 时间戳，无确认记录时为 `null`。
  - `buds` (`object`，**可选**)：仅在真无线耳机（TWS）存在左耳/右耳/充电盒任一读数时输出，包含 `left`、`right`、`case`（`int | null`）以及 `leftCharging`、`rightCharging`、`caseCharging`、`leftInCase`、`rightInCase`（`bool`）。
  - `dpi` (`object`，**可选**)：仅当用户在设置中开启了鼠标 DPI 显示且当前存在有效 DPI 值时输出，结构固定为 `{"current": <int>}`（严格只读，不暴露任何写入令牌）。

### 3.3 `listDevices`

仅返回设备列表 `{ "devices": [...] }`，结构与 `getSnapshot` 中的 `devices` 完全一致：

```json
{
  "jsonrpc": "2.0",
  "id": 3,
  "result": {
    "devices": []
  }
}
```

---

## 4. 实时事件流（`GET /events`，SSE）

携带 `Authorization: Bearer <token>` 发起 `GET /events` 后，服务端返回 `Content-Type: text/event-stream; charset=utf-8` 长连接：

1. **首帧快照**：建立连接后立即推送一帧 `event: snapshot`，`data` 为与 `getSnapshot.result` 结构完全一致的单行 JSON。
2. **增量快照**：仅当 `devices` 或 `visualPreferences` 发生实际变化时推送新的 `event: snapshot`。
3. **微事件（`event: micro_event`）**：当设备出现关键状态跳变时推送，结构如下：

```text
event: micro_event
data: {"schema":1,"type":"charging_started","deviceId":"mouse:atk-f1","name":"ATK F1 Extreme","kind":"mouse","percent":82,"charging":true,"timestampUtc":"2026-12-09T09:05:12.0000000Z"}

```

`micro_event.type` 取值范围：
- `device_connected`：设备上线 / 重新连接
- `device_disconnected`：设备离线 / 断开
- `charging_started`：开始充电
- `battery_full`：电量达到 `100%`（排除瞬时外接充电毛刺）
- `first_adapted`：首次成功适配并读出新设备电量

4. **心跳保活**：空闲期间每 `15` 秒发送注释帧 `: keepalive\n\n`，用于检测断线。

---

## 5. 实用接入示例

### 5.1 PowerShell 单次查询（含端口归属校验）

将以下脚本保存为 `Get-MyFinderBattery.ps1` 直接运行（Windows PowerShell 5.1 与 PowerShell 7 均兼容）：

```powershell
$ErrorActionPreference = 'Stop'
$sessionPath = Join-Path $env:LOCALAPPDATA 'MyFinderDeviceBattery\api-session.json'

if (-not (Test-Path -LiteralPath $sessionPath)) {
    throw "未找到会话文件：$sessionPath（请确认已在控制中心开启本机只读开放接口）"
}
$item = Get-Item -LiteralPath $sessionPath -Force
if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw "拒绝读取符号链接/联接点：$sessionPath"
}

$session = Get-Content -LiteralPath $sessionPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($session.host -ne '127.0.0.1' -or [int]$session.port -lt 1024 -or [int]$session.port -gt 65535) {
    throw "会话文件中的监听地址无效"
}

# 发送 Bearer Token 前确认 127.0.0.1:<port> 确实归属会话中记录的 PID
$listener = Get-NetTCPConnection -LocalAddress '127.0.0.1' -LocalPort ([int]$session.port) -State Listen -ErrorAction SilentlyContinue |
    Where-Object { $_.OwningProcess -eq [int]$session.pid } |
    Select-Object -First 1
if (-not $listener) {
    throw "端口 $($session.port) 未由 PID $($session.pid) 监听，已中止发送令牌"
}

$uri = "http://127.0.0.1:$($session.port)/rpc"
$body = '{"jsonrpc":"2.0","id":1,"method":"getSnapshot"}'
$headers = @{ Authorization = "Bearer $($session.token)" }

$resp = Invoke-RestMethod -Method Post -Uri $uri -Headers $headers -ContentType 'application/json; charset=utf-8' -Body $body
foreach ($dev in $resp.result.devices) {
    $pct = if ($null -ne $dev.percent) { "$($dev.percent)%" } else { '--' }
    $chg = if ($dev.charging) { ' [充电中]' } else { '' }
    $extra = ''
    if ($dev.buds) {
        $l = if ($null -ne $dev.buds.left) { "L$($dev.buds.left)%" } else { 'L--' }
        $r = if ($null -ne $dev.buds.right) { "R$($dev.buds.right)%" } else { 'R--' }
        $c = if ($null -ne $dev.buds.case) { "盒$($dev.buds.case)%" } else { '盒--' }
        $extra += " ($l $r $c)"
    }
    if ($dev.dpi -and $dev.dpi.current) {
        $extra += " [$($dev.dpi.current) DPI]"
    }
    Write-Output "$($dev.name): $pct$chg$extra"
}
```

### 5.2 Python 3 SSE 实时监听客户端（零第三方依赖）

仅使用 Python 3 标准库订阅 `/events`，支持断线自动重读 `api-session.json` 并校验监听进程 PID：

```python
import ctypes
from ctypes import wintypes
import http.client
import json
import os
import time
from pathlib import Path

SESSION_PATH = Path(os.environ["LOCALAPPDATA"]) / "MyFinderDeviceBattery" / "api-session.json"
AF_INET = 2
TCP_TABLE_OWNER_PID_LISTENER = 3


class MIB_TCPROW_OWNER_PID(ctypes.Structure):
    _fields_ = [
        ("dwState", wintypes.DWORD),
        ("dwLocalAddr", wintypes.DWORD),
        ("dwLocalPort", wintypes.DWORD),
        ("dwRemoteAddr", wintypes.DWORD),
        ("dwRemotePort", wintypes.DWORD),
        ("dwOwningPid", wintypes.DWORD),
    ]


def verify_loopback_listener_pid(port: int, expected_pid: int) -> bool:
    """确认 127.0.0.1:<port> 的 LISTEN 套接字归属 expected_pid。"""
    iphlpapi = ctypes.WinDLL("iphlpapi", use_last_error=True)
    get_table = iphlpapi.GetExtendedTcpTable
    get_table.argtypes = [
        ctypes.c_void_p,
        ctypes.POINTER(wintypes.DWORD),
        wintypes.BOOL,
        wintypes.ULONG,
        wintypes.DWORD,
        wintypes.ULONG,
    ]
    get_table.restype = wintypes.DWORD
    size = wintypes.DWORD(0)
    get_table(None, ctypes.byref(size), False, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0)
    if size.value < 4:
        return False
    buf = (ctypes.c_ubyte * size.value)()
    if get_table(buf, ctypes.byref(size), False, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0) != 0:
        return False
    count = ctypes.cast(buf, ctypes.POINTER(wintypes.DWORD)).contents.value
    row_size = ctypes.sizeof(MIB_TCPROW_OWNER_PID)
    if 4 + count * row_size > size.value:
        return False
    for i in range(count):
        row = MIB_TCPROW_OWNER_PID.from_buffer(buf, 4 + i * row_size)
        local_port = ((row.dwLocalPort & 0xFF) << 8) | ((row.dwLocalPort >> 8) & 0xFF)
        # 127.0.0.1 in network byte order (little-endian DWORD): 0x0100007F
        if row.dwLocalAddr == 0x0100007F and local_port == port and row.dwOwningPid == expected_pid:
            return True
    return False


def load_session() -> dict:
    if SESSION_PATH.is_symlink():
        raise RuntimeError("Refusing to read symlinked session file")
    data = json.loads(SESSION_PATH.read_text(encoding="utf-8"))
    if data.get("host") != "127.0.0.1":
        raise RuntimeError("Unexpected non-loopback host")
    port = int(data["port"])
    pid = int(data["pid"])
    if not (1024 <= port <= 65535) or not verify_loopback_listener_pid(port, pid):
        raise RuntimeError(f"Port {port} is not owned by PID {pid}")
    return data


def format_snapshot(snap: dict) -> str:
    parts = []
    for dev in snap.get("devices", []):
        if not dev.get("online") or dev.get("percent") is None:
            continue
        mark = "+" if dev.get("charging") else ""
        parts.append(f"{dev['name']} {dev['percent']}%{mark}")
    return " | ".join(parts) if parts else "暂无在线设备"


def watch_events():
    while True:
        conn = None
        try:
            session = load_session()
            conn = http.client.HTTPConnection("127.0.0.1", int(session["port"]), timeout=30)
            conn.request(
                "GET",
                "/events",
                headers={
                    "Host": f"127.0.0.1:{session['port']}",
                    "Authorization": f"Bearer {session['token']}",
                    "Accept": "text/event-stream",
                },
            )
            resp = conn.getresponse()
            if resp.status != 200:
                raise RuntimeError(f"HTTP {resp.status}")

            event_name = None
            data_lines = []
            while True:
                raw = resp.fp.readline()
                if not raw:
                    break
                line = raw.decode("utf-8", errors="replace").rstrip("\r\n")
                if line == "":
                    if data_lines:
                        payload = json.loads("\n".join(data_lines))
                        if event_name == "snapshot":
                            print("[snapshot]", format_snapshot(payload), flush=True)
                        elif event_name == "micro_event":
                            print(f"[event:{payload.get('type')}] {payload.get('name')} -> {payload.get('percent')}%", flush=True)
                    event_name = None
                    data_lines = []
                elif line.startswith(":"):
                    continue  # keepalive
                elif line.startswith("event:"):
                    event_name = line[6:].strip()
                elif line.startswith("data:"):
                    data_lines.append(line[5:].lstrip())
        except Exception as exc:
            print(f"[reconnect] {exc}", flush=True)
            time.sleep(3)
        finally:
            if conn is not None:
                conn.close()


if __name__ == "__main__":
    watch_events()
```

### 5.3 OBS Studio 直播叠层接入（推荐：文本源 GDI+ 文件桥接）

由于服务端主动拦截带 `Origin` 头的浏览器跨站请求，且不建议在 OBS 浏览器源中暴露 Bearer Token，**推荐做法**是使用一个轻量本机脚本订阅 `/events`，把格式化后的纯文本原子写入本地文件，再由 OBS 的 **文本 (GDI+)** 源直接读取：

1. 在上方 Python 脚本的 `event_name == "snapshot"` 分支中，追加将文本原子写入 `%LocalAppData%\MyFinderDeviceBattery\obs-battery.txt` 的逻辑（不含任何 Token）：

```python
OBS_OUT = Path(os.environ["LOCALAPPDATA"]) / "MyFinderDeviceBattery" / "obs-battery.txt"

def write_obs_text(text: str) -> None:
    tmp = OBS_OUT.with_suffix(".tmp")
    tmp.write_text(text + "\n", encoding="utf-8")
    os.replace(tmp, OBS_OUT)
```

2. 在 OBS Studio 中：
   - 添加来源 → **文本 (GDI+)**；
   - 勾选 **从文件读取**，选择 `%LocalAppData%\MyFinderDeviceBattery\obs-battery.txt`；
   - 宿主电量变化时，SSE 推送会在毫秒级刷新文件，OBS 会自动热更新画面。

### 5.4 Rainmeter 桌面皮肤接入

与 OBS 同理，**不要把会动态轮换的 Token 写死在 `.ini` 文件中**。只需复用上面的本地桥接脚本把文本写入 `%LocalAppData%\MyFinderDeviceBattery\rainmeter-battery.txt`（每行一个设备），然后在 Rainmeter 皮肤中使用 `WebParser` 读取本地 `file://` 文件即可：

```ini
[Rainmeter]
Update=3000
DynamicWindowSize=1

[Variables]
BatteryFile=#LOCALAPPDATA#\MyFinderDeviceBattery\rainmeter-battery.txt

[MeasureBatteryText]
Measure=WebParser
URL=file://#BatteryFile#
RegExp=(?siU)^(.*)$
UpdateRate=1

[MeasureBatteryDisplay]
Measure=WebParser
URL=[MeasureBatteryText]
StringIndex=1

[MeterBattery]
Meter=String
MeasureName=MeasureBatteryDisplay
FontFace=Segoe UI
FontSize=11
FontColor=255,255,255,235
AntiAlias=1
Text=%1
```

> 提示：如果希望直接在桌面展示无边框半透明卡片、真无线三电量与 DPI 指示而无需配置第三方工具，也可以直接使用本仓库内置的独立插件 [`plugins/transparent-skin-widget/`](../plugins/transparent-skin-widget/README.md)，或参考 [`docs/skin-authoring.md`](./skin-authoring.md) 编写自定义 JSON 皮肤。
