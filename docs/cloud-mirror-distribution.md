# 四网盘分发、Manifest v2 签名清单与反馈运维手册

本文档说明从 GitHub Release 附件分发向**云网盘官方直连 + 签名 Manifest v2 清单 + 去 GitHub 外跳中继反馈**迁移后的架构约束、发版作业流程、链接活性巡检以及后续私有反馈仓库迁移步骤。

## 1. 分发模型总览

- **主源码仓库**：保持公开并延续 `AGPL-3.0-only` 许可证与 GitHub Windows CI 构建（不产生私有仓 Windows Runner 计费）。
- **软件本体下载渠道**：统一通过四家国内网盘（默认优先级与自动切换顺序）：
  1. **夸克网盘 (`quark`)**：首选主线路，默认免提取码或按链接指引下载完整文件夹。
  2. **百度网盘 (`baidu`)**：备用线路，点击客户端按钮时自动将提取码（`w787`）写入剪贴板。
  3. **UC 网盘 (`uc`)**：备用线路。
  4. **迅雷网盘 (`xunlei`)**：备用线路，点击客户端按钮时自动将提取码（`uigr`）写入剪贴板（经 WS NAS CloudDrive2 FUSE `/volume3/docker/clouddrive2/CloudNAS/迅雷云盘/battery` 自动同步）。
- **更新发现机制**：客户端不再向 `api.github.com` 发起在线更新查询或自动下载 `.zip`；改为定时或手动向中继请求轻量 HTTPS 清单：
  - 清单：`https://fb.ugnas.cc/update/v2/latest.json`
  - 签名：`https://fb.ugnas.cc/update/v2/latest.json.sig`
- **应用内交互**：发现新版本后弹出**网盘直连更新窗口**，展示本次更新亮点与说明，并提供夸克（推荐主按钮）/ 百度（点击自动复制提取码）/ UC / 迅雷（点击自动复制提取码）四个直达按钮；控制中心「设置」页常驻「网盘下载」入口。
- **外设卡片透明图片素材库（可选独立目录，四网盘同步）**：已同步至四家网盘的独立 `battery-images` 目录（`/Quark/battery-images`、`/Baidu/battery-images`、`/UC/battery-images`、CloudDrive2 `迅雷云盘/battery-images`），以品类 ZIP + 实装预览图 + 说明 TXT 形式分发，与主程序四网盘 `/<Cloud>/battery` 完全隔离，避免触及单目录文件数上限且不影响主程序转存归因：
  1. 夸克网盘：`https://pan.quark.cn/s/018a9a78cdc8`
  2. 百度网盘：`https://pan.baidu.com/s/1abpEt_Xmo9ompO5c0cfQpg?pwd=j358`（提取码：`j358`）
  3. UC 网盘：`https://drive.uc.cn/s/dfac4eaa66bb4?public=1`
  4. 迅雷网盘：`https://pan.xunlei.com/s/VP9DghgphqGqpcv6IelIwHx9A1?pwd=8u8j`（提取码：`8u8j`）

---

## 2. Manifest v2 清单规范与客户端安全门禁

`scripts/UpdateManifestV2.cs`（`UpdateManifestV2Validator.VerifyAndParse`）对下载到的 `latest.json` 与 `latest.json.sig` 实施与自动更新包同级别的强校验：

| 字段 / 规则 | 约束说明 |
|---|---|
| UTF-8 与大小 | 清单无 UTF-8 BOM、有效 UTF-8 且 `<= 256 KB`；签名 `<= 16 KB` |
| RSA-SHA256 验签 | 使用客户端内嵌公钥（`UpdateTrust.ResolvePublicKey(key_id)`）逐字节验证 `latest.json` |
| `schema` / `app_id` | `schema == 2`，`app_id == "myfinder-device-battery"` |
| `seq` 防回滚 | 严格单调递增正整数（`>= 1` 且 `>= state.ManifestSeq`），拒绝回滚 |
| `expires_at_utc` | 必须为合法 UTC ISO-8601 时间且大于 `published_at_utc` 与当前时间（最长有效期 <= 400 天） |
| 域名白名单 | 网盘 URL 仅允许 HTTPS 默认端口（无凭据/片段/`..`），主机严格限定 `pan.quark.cn`、`pan.baidu.com`、`drive.uc.cn`、`yun.uc.cn`、`pan.xunlei.com`（旧版兼容红线：线上 `latest.json` 顶层 `mirrors` 仅放前 4 个旧主机，迅雷等新增主机通过可选 `extra_mirrors` 下发，旧版 `DataContractJsonSerializer` 自动忽略未知字段不断链，新版客户端自动合并校验并显示四网盘） |
| `channels.stable` / `beta` | 校验语义化版本；`stable` 通道禁止出现 prerelease 后缀；清洗 `highlights` / `notes` / `notice` |

> [!IMPORTANT]
> 切勿更改清单签名私钥权限边界：签名私钥仅保存在 `C:\Users\Administrator\.myfinder-release\` 离线使用，严禁提交到任何仓库、Workers 环境变量或 AI 会话上下文中。

### 示例 `latest.json` 结构

```json
{
  "schema": 2,
  "app_id": "myfinder-device-battery",
  "key_id": "primary",
  "seq": 42,
  "published_at_utc": "2026-12-10T12:00:00Z",
  "expires_at_utc": "2027-03-10T12:00:00Z",
  "min_supported_version": "1.4.2",
  "notice": "已启用国内四网盘直连分发，请下载完整文件夹（勿只下载单个 .bat/.exe）后运行安装或启动。",
  "mirrors": [
    { "id": "quark", "label": "夸克网盘", "url": "https://pan.quark.cn/s/830cd77d3acc" },
    { "id": "baidu", "label": "百度网盘", "url": "https://pan.baidu.com/s/1q1AgkUwLMsf8ohr4Asol8Q?pwd=w787", "extract_code": "w787" },
    { "id": "uc", "label": "UC 网盘", "url": "https://drive.uc.cn/s/bb1c3997ffb14?public=1" }
  ],
  "extra_mirrors": [
    { "id": "xunlei", "label": "迅雷网盘", "url": "https://pan.xunlei.com/s/VP9CvwNUiYxJtPMf2IFQ0f5YA1?pwd=uigr", "extract_code": "uigr" }
  ],
  "channels": {
    "stable": {
      "version": "1.4.3",
      "published_at_utc": "2026-12-10T12:00:00Z",
      "highlights": ["新增对星闪及多款无线外设电量读取支持"],
      "notes": "..."
    },
    "beta": {
      "version": "1.4.4-beta.1",
      "published_at_utc": "2026-12-10T12:00:00Z",
      "highlights": ["三网盘直连分发试运行"],
      "notes": "..."
    }
  }
}
```

---

## 3. 生成、签名与发布 Manifest v2 作业流

1. 完成构建打包与全量测试，并将解压版文件夹 + `版本更新说明.txt` + `使用教程.txt` 同步到夸克 / 百度 / UC / 迅雷四网盘（参考 `.ai/release/Sync-DomesticMirrors.ps1`）。
2. 使用离线签名脚本生成并发签 `latest.json` 与 `latest.json.sig`：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Sign-UpdateManifest.ps1 `
  -Version 1.4.3 `
  -BetaVersion 1.4.4-beta.1 `
  -Seq 10 `
  -Highlights @('四网盘直连更新与 5 项安装体验优化') `
  -NotesFile .ai\release\notes-1.4.3.md `
  -PrivateKeyPath C:\Users\Administrator\.myfinder-release\update-signing-private.xml `
  -OutputDirectory D:\AIWorkspace\ops\myfinder-update-stage
```

3. 人工核对生成的 `latest.json` 版本号、镜像 URL、提取码与 `seq` 递增无误后，将 `latest.json` 与 `latest.json.sig` 上传到 Cloudflare Worker / R2 对应 `/update/v2/latest.json` 与 `/update/v2/latest.json.sig` 路由（或直接运行本地 `.ai\release\Publish-UpdateManifestV2.ps1` 完成签名校验与 `wrangler r2 object put` 上传，默认 `Cache-Control: public, max-age=120`）。

---

## 4. 四网盘分享链接每日活性巡检（Worker / NAS Cron 方案）

由于网盘分享链接偶发过期或提取码异常，建议在 NAS 或独立巡检脚本中每日执行一次只读 HTTP 探测（不下载包体、不改写分享页）：

1. 拉取当前线上的 `https://fb.ugnas.cc/update/v2/latest.json`，解析 `mirrors` 与 `extra_mirrors` 数组（以及 `channels.*.mirrors` / `channels.*.extra_mirrors`）。
2. 对每个镜像发送 `HEAD` 或轻量 `GET`（5–10 秒超时，禁止跟随危险跨站重定向至非白名单域名）：
   - HTTP 状态异常（404 / 410 / 5xx）或页面正文匹配“分享已取消”“链接不存在”“已失效”时标为告警；
   - 连续 2 次检测失败即通过 `ayugram` / Telegram 通知维护者及时补档并递增 `seq` 重新签发清单。
3. 支持在服务端热调整 `mirrors` 数组顺序：若主网盘临时异常，可将可用线路调至首位（索引 0 自动成为弹窗默认主按钮）并在不发新版程序包的前提下重新签名下发清单。

---

## 5. 去“有毒 Issue”暴露与私有反馈仓平滑迁移手册

### 客户端与主仓当前已生效的收敛措施
- 客户端移除「在浏览器查看 Issue」按钮（`FeedbackForm.cs` 的 `ViewIssue` 与 `FeedbackHistoryUi.cs` 的 `OpenFeedbackWeb`），全部回复跟踪统一留在应用内「我的反馈」加密会话完成。
- `.github/ISSUE_TEMPLATE/config.yml` 设置 `blank_issues_enabled: false`，引导 GitHub 访问者通过应用内免账号反馈入口联系维护者。

### 独立私有反馈仓切换步骤（Cloudflare Worker 侧）
1. 在 GitHub 新建私有仓库（例如 `wushuai0802/myfinder-feedback-private`），维护者与巡检自动化工作流在该私有仓处理用户设备抓包与异常单。
2. 更新反馈中继（`fb.ugnas.cc` Cloudflare Worker）环境变量与 Fine-Grained PAT（仅授予私有反馈仓 `Issues: Read & Write` 最小权限，禁止授予公开主仓写权限）：
   - `GITHUB_OWNER=wushuai0802`
   - `GITHUB_REPO=myfinder-feedback-private`
   - 对公网只保留 `POST /feedback`、`POST /feedback/supplement`、`POST /feedback/replies` 与只读 `GET /update/v2/latest.json*`，屏蔽任何公开列表检索接口。
3. 验证提交回执仅对持有 `reply_key` 的提交方返回编号与维护者回复，客户端无需任何版本迁移即可无缝切换到私有后端处理流水线。

---

## 6. 支持者离线感谢码签发与典藏皮肤说明

- 客户端通过 `scripts/SupporterBadge.cs`（`SupporterBadgeVerifier`）对 **`MF-SUP1.<payload>.<sig>`** 离线感谢码进行 RSA-2048 SHA-256 验签，零服务器校验、换机可复用。
- 支持者激活后可获得**纯美学纪念权益**（所有支持者档位解锁完全一致的 4 款徽章样式与 2 套典藏桌面皮肤，不设功能/皮肤分级与付费门槛）：
  1. 控制中心左侧边栏精致支持者小勋章与关于页致谢横幅（支持 `✦ 星芒` / `☕ 咖啡` / `⚡ 闪电` / `♥ 爱心` 4 款切换与自由隐藏）；
  2. 解锁 2 套典藏透明桌面皮肤：`鎏金磨砂玻璃`（`supporter-amber-glass.json`）与 `极光流光条`（`supporter-aurora-pulse.json`）；
  3. 仅在称谓文案与纪念点缀上提供 3 档可选区分：`supporter`（「支持者」）、`coffee`（「咖啡支持者」）与 `founder`（「核心赞助者」，侧栏与致谢横幅带暖金点缀）。
- 离线签发单人或通用感谢码示例：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Sign-SupporterBadge.ps1 `
  -Nickname "胖子不会水" `
  -Badge star `
  -Tier supporter `
  -PrivateKeyPath C:\Users\Administrator\.myfinder-release\update-signing-private.xml
```

> 本地日常推荐使用交互式一键发码助手（仅本地运行，不入库）：`.ai\release\Issue-SupporterBadge.cmd`（输入昵称、档位与样式后自动签名、复制感谢码到剪贴板并追加本地脱敏台账）。
>
> 当前赞赏感谢码发放流程：由作者本地手动签发后，在**抖音私信**核对赞赏支付截图并直接私信发送给支持者（禁止引导用户在公开 GitHub Issue 上传包含完整交易单号或个人隐私的截图）。
>
> 若在爱发电或群内统一发放免客服通用感谢码，可将 `-Nickname` 设为通用称呼（如 `"感谢支持"`），用户随时可在控制中心关于页输入并切换勋章符号。

