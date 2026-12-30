# 代码签名策略（Code Signing Policy）

> **声明 / Attribution**：`Free code signing provided by SignPath.io, certificate by SignPath Foundation.`  
> **当前状态 / Status**：SignPath Foundation 开源免费代码签名接入就绪（申请中）。正式启用后，每个发行版的 Windows Authenticode 签名状态均以对应 Release 说明与 `release-lock.json` 的 `authenticode` 字段为准；历史版本及未启用前的构建仍受项目内置离线 RSA-3072 签名链保护。

本文档公开说明 **MyFinder Device Battery**（仓库：[wushuai0802/myfinder-device-battery](https://github.com/wushuai0802/myfinder-device-battery)，开源协议：`AGPL-3.0-only`）的 Windows 代码签名范围、构建溯源、私钥隔离、团队审批角色及本地核验方式。

---

## 1. 签名范围（Scope of Signed Artifacts）

仅对本项目自有源码在 CI 中构建的以下 Windows 可执行文件与安装程序进行 Authenticode 签名：

| 类型 | 发行包内路径 | 说明 |
| --- | --- | --- |
| 启动器 / 稳定跳板 | `MyFinder Device Battery.exe` | 根品牌启动器与并行槽跳板 |
| 主程序 | `outputs/AtkMouseBattery.exe` | 托盘宿主、控制中心与更新校验器 |
| 原生蓝牙桥 | `outputs/MyFinderBtBridge.exe` | Windows 原生蓝牙电量读取辅助进程 |
| 桌面皮肤插件 | `plugins/transparent-skin-widget/MyFinderSkinWidget.exe` | 独立进程透明桌面小组件 |
| 一键安装程序 | `MyFinderDeviceBattery-Setup-v<version>-x64.exe` | Inno Setup 用户态安装包（`PrivilegesRequired=lowest`） |

**不包含**：随包分发的便携 CPython 运行时与第三方上游依赖（如 `hidapi` 等）保留上游原始状态与锁定 SHA-256 哈希，不以本项目身份重新签名。本项目不含商业双授权或闭源组件。

---

## 2. 双轨独立信任链（Dual Independent Trust Chains）

本项目维护两条互相独立、互不替代的安全验证链：

1. **Windows Authenticode（SignPath Foundation）**：负责操作系统层面的发布者身份验证与 SmartScreen 信誉积累。
2. **内置离线 RSA-3072 签名链**：负责应用内更新清单（Manifest v2）、`SHA256SUMS.txt`、离线更新包及 `DevicePack` 的完整性与防回滚验证。

两者独立保管、独立验签；任一链失效均不得自动降级跳过校验。

---

## 3. 构建溯源与私钥隔离（Build Provenance & Key Isolation）

- 所有待签名二进制文件均在公开仓库的 **GitHub Actions 官方托管节点**（`windows-latest`，禁用 self-hosted runner）上从公开、可审计的源码直接构建（见 [`.github/workflows/signpath-release.yml`](../.github/workflows/signpath-release.yml)）。
- 签名私钥安全托管于 **SignPath HSM**，项目维护者与贡献者均无法访问、查看或导出私钥。
- 工作流仅声明 `permissions: contents: read`，并通过 `scripts/Import-SignedBinaries.ps1` 与 `scripts/Verify-Authenticode.ps1` 对回灌产物执行版本、证书主题、时间戳与全量 `package-manifest.json` 哈希校验。

---

## 4. 团队角色与多因素认证（Team Roles & MFA）

- **Committers / Reviewers**：通过 Pull Request 提交代码，合入 `main` 前须经过代码审查与 GitHub Actions `ci.yml` 全量门禁（`protocols`、`windows-build`、`windows-tests-core`、`windows-tests-ui`、`windows-tests-scripts`）。
- **Approvers**：项目维护者 `wushuai0802` 在 SignPath 控制台对每次正式版签名请求进行人工核验与批准。
- **MFA**：所有拥有仓库写入或 SignPath 审批权限的账号均强制启用多因素认证（MFA）。

---

## 5. 用户如何核验签名（Verification）

1. **Windows 属性页**：右键下载的 `.exe` →「属性」→「数字签名」，确认签名者为 `SignPath Foundation`（或发布说明标明的证书主题），且包含有效时间戳。
2. **只读 PowerShell 验签**：

```powershell
Get-AuthenticodeSignature -LiteralPath .\MyFinderDeviceBattery-Setup-v<version>-x64.exe |
    Format-List Status, SignerCertificate, TimeStamperCertificate
```

或使用仓库内置只读验收脚本（校验全部 4 个自研 EXE 与可选安装包）：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Verify-Authenticode.ps1 `
    -StageDirectory .\myfinder-device-battery-v<version>-windows-x64 `
    -InstallerPath .\MyFinderDeviceBattery-Setup-v<version>-x64.exe `
    -ExpectedSubjectContains 'SignPath Foundation' `
    -RequireTimestamp
```

离线 RSA-3072 清单验签方法见 [杀软误报与官方包核验](antivirus.md)。

---

## 6. 隐私与网络行为（Privacy Disclosure）

本程序**零遥测**，不收集或上传账号、浏览器、密码管理器或个人设备序列号数据；仅在更新检查或用户主动提交反馈时联网。完整说明见 [隐私说明](privacy.md) 与 [杀软误报 FAQ](antivirus-faq.md)。
