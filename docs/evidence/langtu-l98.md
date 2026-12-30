# 狼途 L98：USB / 2.4G 逆向定论与只读取证工具

`tools/evidence/langtu_l98.py` 是独立的 Windows 只读诊断工具，不是电量读取器。它不在托盘进程中运行，不会修改设备、配对或休眠设置。不要仅凭 `1A2C:7FFF` 认定键盘型号：其他品牌（如 SEMICO K98、AOC GK210、狼蛛 S100 等）也共用这个 PID。只有确认手里的键盘和接收器属于同一套设备后，才把采样归入该型号。

## 实机与官方驱动逆向结论（#729 / #956）

- **蓝牙模式（原生可用）**：短按顶部数字行 `Fn + 1` 切回蓝牙后，`LANGTU BT5.0_1` 通过标准 BLE GATT 电量服务（`0x180F` / `0x2A19`）与 MyFinder v2.4.1 均可直接读取实时电量（实测 `100%`，`liveVerified: true`）。切换模式后不得沿用上次蓝牙读数。
- **USB / 2.4G 官方驱动静态核验（国内外逐字节一致）**：
  - 国内官网（[狼途驱动下载中心](https://www.langtucn.com/cpqd/index.jhtml) → `L98通用驱动`，`7826e4f8ab5a_L98通用驱动.exe`）与[国际下载页](https://langtustore.com/pages/drivers-downloads)的 [L98 包](https://cdn.shopify.com/s/files/1/0533/3719/4668/files/L98.exe?v=1728551794) SHA-256 完全一致，均为 `f4f6330fc9fa252966a3a1c42cca6a539cda89ae1dea56f815f31a9784230717`（Inno Setup，内部型号 `L19`、`device_type="201"`、版本 `1.0.4.4`，捆绑 `700N(0X3B4F)defineV9_20230316.exe`，未运行安装器或安装过滤驱动）。
  - 解包后 `app/config.xml` 仅将 USB 与 2.4G 绑定至下列两个 PID 的 `MI_01`（未绑定 `MI_02`）。
  - 对主程序 `app/DeviceDriver.exe`（SHA-256 `41b96d96b861fd2050aaf9cc53402d28cdda136b6b8f7603c6de64ca4bff3fc9`）静态反汇编核验：
    1. `XYUI.dll` 虽导出 `BatteryCtrl::SetBatteryInfo(int, int)`，但 `DeviceDriver.exe` **完全未导入该函数**（仅导入界面初始化用的 `SetBatteryIcon` 与显隐切换用的 `SetVisible`），且中英文语言包 `language/2052.lan`、`1033.lan` 全文无任何电量/电池/充电文案。
    2. 全部 8 个 HID 通信函数（`0x43a5f0`–`0x43ab00`）中，`HidD_GetFeature` 指针仅解析从未调用，`ReadFile` 从未用于 HID，仅有 2 个函数通过 `IOCTL_HID_GET_FEATURE`（`0x000b0192`，8 字节）从键盘读回数据：`0x43a940` 发送 `07 FB 01` 循环 4 次读取 28 字节改键/宏槽位，`0x43ab00` 发送 `07 FD` 读取 16 位固件版本号（`%x`）；其余 6 个均为只写（灯效、改键、宏、实时律动）。
    3. 对照同厂新代网页驱动（`https://langtu.shinetek-ic.net/`），支持 USB/2.4G 读电量的狼途 T75 / T98（`1A2C:8FFF` / `1A2C:A071`）走的是 `FF02:0002` 65 字节双向通道（`00 AA 55 CC 33 0E`）。L98（700N 方案）硬件中不存在该集合，严禁将 `8FFF` 查询帧发给本样本。

本次样本在 Windows HID 描述符中没有标准电量字段：

| 连接 | 产品串、版本 | 接口和用途页:用途 | Windows 输入/输出/特征字节数（含 ID） | 操作 |
| --- | --- | --- | --- | --- |
| `1A2C:484A` USB | `USB Gaming Keyboard`，`0110` | MI_01 Col07 `FF01:0001` | 0/8/8 | 只请求一次 Feature `07` |
| `1A2C:7FFF` 接收器 | `2.4G Wireless Device`，`0000` | MI_01 Col04 `FF01:FF01` | 4/0/0 | 输入 `06`，只计数 |
| 同一接收器 | 同上 | MI_02 `FF01:0001` | 65/65/0 | 无编号输入，Windows hidapi 去掉首个零 ID 后为 64 字节 |

一次有线 GET 返回 ID `07`，后面 7 字节全零；多次接收器被动监听均未收到帧。两者均不能换算成百分比，已在 `engine/compatibility.json` 归入 D 级 `observedUnsupported`。若后续新版固件或不同硬件批次在非满电/充放电状态下出现新的回报帧，可用下方独立取证工具复核。

## 在源码根目录运行

先按 README 准备 `engine/runtime`。只保留一套待测设备。按键以实物标识为准，本样本用字母上方的数字行，不是 F 键。

- 有线：接数据线，按住 `Fn + 5` 约 3 秒，等 USB 枚举完成再执行第一条诊断命令。
- 无线：接收器保持插入，短按 `Fn + 4` 并确认在拔掉数据线后仍可输入。用鼠标启动第二条命令，在监听期间唤醒键盘或切换回无线。无需输入实际内容。

```powershell
.\engine\runtime\python.exe -I -B tools/evidence/langtu_l98.py --usb-get
.\engine\runtime\python.exe -I -B tools/evidence/langtu_l98.py --receiver 60
```

接收器监听限 1–180 秒。只打开指定厂商集合，不打开普通键盘输入集合，不发 Output 或 SET_REPORT，不打印原始帧、设备路径或序列号。USB GET 是一次主动只读请求；无线只读输入流。退出码 0 表示采样完成，不代表有电量。缺失、重复、接口不完整、描述符不符、异常报告或读失败返回非零；不会自动重试。

`interfaces` 按 MI 编号汇总。`reports: 0` 是没收到帧，`zero_payload` 是收到了全零负载，`button_array` 只统计厂商按钮报告。`battery`、`charging` 始终为 `null`。接收器在线不代表键盘在线，也无法仅据静默判断是否休眠。

只有另有**同时**可见且可靠的电量值时才可选加 `--reference 77`（例值，范围 1–100）。`common_reference_offsets` 仅指所有非零负载报告中恰好等于该值的公共下标，从 hidapi 返回缓冲区下标 0 计，跳过非零报告 ID。巧合匹配不是协议证据；应在不同电量、断连、充电与非充电时复核，并确认帧类型、设备身份与无效值，再考虑新增读取器。

离线回归（不依赖接入实机）：

```powershell
.\engine\runtime\python.exe -I -B -m unittest discover -s tools/evidence/tests -p test_langtu_l98.py -v
```
