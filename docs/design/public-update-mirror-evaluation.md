# 公共更新源演进评估（Public Update Mirror Evaluation）

> **文档状态**：WP-11 架构与商业边界评估（不触发生产发布或代码改写）  
> **基准代码**：`scripts/UpdateManifestV2.cs`、`scripts/UpdateValidation.cs`、`scripts/UpdateClient.cs`、`scripts/UpdateUi.cs`、`scripts/SupporterBadge.cs`  
> **评估日期**：2026-12-25

---

## 1. 背景与现状架构

当前 **MyFinder Device Battery** 的软件更新体系采用「**离线 RSA 签名清单 + 双轨分发**」架构：

1. **权威签名清单（Manifest v2）**：
   - 客户端请求 `https://fb.ugnas.cc/update/v2/latest.signed.json`（及兼容的 `latest.json` + `latest.json.sig`），使用内置主公钥（`UpdateTrust.PrimaryKeyId = "primary"`）或备用 RSA-3072 公钥（`UpdateTrust.BackupKeyId = "backup"`）离线验签。
   - 清单校验严格执行单调递增防回滚（`seq >= minimumSeq`）、有效期校验（`published_at_utc < expires_at_utc` 且跨度 `<= 400d`）、以及严格域名白名单（`AllowedMirrorHosts`: 夸克 / 百度 / UC / 迅雷网盘）。
2. **双轨分发模型**：
   - **免费用户轨道（`CloudMirrorOnly = true`）**：清单下发四网盘镜像链接，用户下载发布包后可通过 `WP-06` 拖入本地 ZIP 完成离线 RSA + SHA-256 验签与原地热升级（核心功能与本地升级永久免费）。
   - **咖啡及以上支持者轨道（`SponsorDirectAvailable = true` 且 `SupporterEntitlements.CanUseR2DirectUpdate(badge)`）**：客户端附带 `X-MyFinder-Supporter` 与匿名本机哈希 `X-MyFinder-Device` 请求 `https://fb.ugnas.cc/update/v2/sponsor/<version>/<file>`，经 Cloudflare Worker 验签与设备租约核验后，由 Cloudflare R2 直出高速直连流，支持分段断点续传（`IChunkedUpdateTransport`）与一键自动升级。

随着活跃装机量增长，社区持续提出「能否为免费用户增加匿名公共高速直连源」的诉求。本评估系统分析 `CloudMirrorOnly` 清单演进、R2 匿名下载防刷与成本边界、与 `☕ 咖啡支持者` 的商业区隔，以及可控回滚方案。

---

## 2. `CloudMirrorOnly` 签名清单字段分析与演进方案

### 2.1 当前字段语义

在 `scripts/UpdateValidation.cs` 与 `scripts/UpdateManifestV2.cs` 中：
- `UpdateRelease.CloudMirrorOnly`（JSON: `cloud_mirror_only`）在 `UpdateManifestV2Validator.BuildRelease(...)` 中目前硬编码为 `true`。
- `UpdateRelease.SponsorDirectAvailable`（JSON: `sponsor_direct`）由 `channel.SponsorPackage != null` 驱动，资产 URL 严格限定在 `https://fb.ugnas.cc/update/v2/sponsor/<version>/<file>`。
- `UpdateClient.cs` 依据 `if (!release.CloudMirrorOnly || release.SponsorDirectAvailable)` 决定是否允许直连下载，且 `UpdateUi.cs` 依据 `isCloudMirrorMode = cloudMirrorMode || (release.CloudMirrorOnly && !useSponsorDirect)` 切换网盘引导与直连进度条。

### 2.2 面向公共源的可选清单扩展（Schema v2 向后兼容）

若未来决定试运行受控公共直连，**不应破坏现有 `schema: 2` 存量客户端**，建议采用「可选扩展字段 + 默认保守回落」设计：

| 字段路径 | 类型 | 语义说明 | 老版本客户端兼容性 |
| --- | --- | --- | --- |
| `channels.<ch>.cloud_mirror_only` | `bool`（默认 `true`） | 显式下发是否仅走网盘。老版客户端忽略该字段并仍按 `CloudMirrorOnly=true` 处理，保证 100% 零回归。 | 完全兼容 |
| `channels.<ch>.public_package` | `object?` | 与 `sponsor_package` 同构（`zip_size`, `sums_size`, `sig_size`），并增补 `route_prefix`（限定在 `UpdateTrust` 硬编码白名单内，禁止清单自由注入任意域名）。 | 老版忽略 |
| `channels.<ch>.public_policy` | `object?` | 声明匿名源限流策略：`mode`（`disabled` / `throttled` / `burst_window`）、`max_kbps`（客户端礼貌限速建议）、`min_release_age_hours`（如发版 72h 后开放，错峰保护 R2 与 Worker）。 | 老版忽略 |

> **安全红线**：无论公共源如何演进，**下载主机白名单必须继续编译期硬编码在 `UpdateTrust` / `UpdateNetwork`**，禁止通过清单动态扩展任意第三方 CDN 域名；且下载产物必须继续通过 `SHA256SUMS.txt` + `SHA256SUMS.txt.sig` 离线 RSA 双重验签，与下载来源解耦（不信任传输层，只信任签名）。

---

## 3. R2 匿名下载限流、防刷与成本测算

### 3.1 成本结构拆解（以单个完整发布包 ~45 MB 为基准）

| 成本项 | Cloudflare 定价模型 | 仅支持者直连（现状） | 全面开放匿名直连（风险测算） |
| --- | --- | --- | --- |
| **R2 出网流量（Egress）** | **$0 / GB** | $0 | $0（但若前置自定义 CDN/代理则需另计流量） |
| **R2 存储费用** | $0.015 / GB-月（10 GB 免费） | < 1 GB（$0） | < 2 GB（$0） |
| **R2 Class B 读取（GET）** | $0.36 / 百万次（1000 万次/月免费） | 极低（$0） | 若客户端按 2–4 MB 分片续传，10 万次升级 ≈ 120–240 万次请求；若遭脚本高频 Range 刷包，可迅速击穿免费额度 |
| **Workers 请求与 CPU** | 付费版 $5/月含 1000 万请求，超出 $0.30/百万次 | 极低，在基础包内 | 匿名端点一旦被爬虫/第三方下载站盗链，单日可达数百万次请求，直接产生不可控账单或触发账号限额，进而**波及同域 `fb.ugnas.cc` 反馈与支持者激活服务** |

### 3.2 匿名直连核心风险面

1. **盗链与聚合下载站滥用**：匿名 HTTPS 直链一旦暴露，极易被第三方软件站、搬运脚本直接引用，造成 Worker 突发账单与并发连接耗尽。
2. **故障域耦合风险**：当前 `fb.ugnas.cc` 同时承载反馈提交、感谢码激活/解绑、VIP 群 2FA 口令与支持者 R2 直连。若匿名下载与支持者接口共用同一 Worker 路由与配额，匿名洪峰将直接导致付费用户无法激活或直连超时。
3. **恶意 Range 放大攻击**：攻击者可反复请求 `Range: bytes=0-1` 消耗 Worker 次数与 R2 Class B 次数，即使流量极小仍产生高频请求计费。

### 3.3 必需的防刷与熔断护栏（准入前置条件）

若未来试点匿名公共源，**必须同时满足以下 5 项工程护栏**方可开启：
1. **故障域物理隔离**：使用独立二级域名（如 `dl-pub.ugnas.cc`）与独立 R2 Bucket / Worker，严禁与 `fb.ugnas.cc` 的支持者激活及反馈服务共用配额。
2. **边缘限流与 Range 最小粒度限制**：
   - Cloudflare WAF / Rate Limiting 按 `/24`（IPv4）与 `/56`（IPv6）限制每小时新建下载令牌数（如 `<= 3 次/小时`）；
   - 拒绝 `< 256 KB` 的碎片化 `Range` 探测（除尾段外），阻断 Range 请求放大。
3. **短时单次票据 + 延迟窗口**：
   - 发版后前 `48–72 小时` 匿名公共源保持 `mode = disabled`（仅支持者 R2 直连 + 免费网盘），避开发版脉冲峰值；
   - 公共源采用 5 分钟过期、绑定请求源 IP 前缀的短时签名 URL，阻断下载站静态盗链。
4. **客户端礼貌退避**：客户端收到 `HTTP 429 / 503` 时直接记录 `UpdateBackoffInfo` 并自动无缝切回「网盘镜像 + 本地 ZIP 拖入验签」引导，**禁止自动高频重试**。
5. **硬预算熔断开关**：Worker 维护日请求计数（KV/DO 或 Cloudflare Analytics Webhook），单日触及预算阈值（如 20 万次请求）自动返回 `503` 并由清单自动下发 `public_policy.mode = "disabled"`，零人工介入止血。

---

## 4. 与 `☕ 咖啡支持者` 一键高速直连的商业边界

依据项目四级权益阶梯（`free < supporter < coffee < founder`），**核心功能与本地安全升级永远免费**，但 **`☕ 咖啡支持者（¥9.90 推荐档）` 的核心实用转换锚点之一正是「一键高速 R2 直连热更新」**。因此公共源评估必须严守以下商业边界：

| 维度 | `free` / `supporter`（免费与基础支持） | `coffee`（¥9.90 推荐档） | `founder`（¥19.90 / ¥50 曜金顶配） |
| --- | --- | --- | --- |
| **更新获取方式** | 四网盘（夸克/百度/UC/迅雷）+ GitHub Release + **本地拖入 ZIP 离线验签热升级（WP-06）** | **软件内一键高速 R2 直连自动下载 + 断点续传 + 一键热升级** | 全享咖啡直连权益 + **R2 最高优先配额 + Beta 抢先体验渠道优先直连** |
| **发版窗口期（0–72h）** | 网盘 + GitHub Release（零等待延迟，但需手动跳转下载） | **发版即刻全速直连（0 延迟）** | **发版即刻最高优先级直连（含 Beta）** |
| **若未来开启公共源** | 仅限发版 72h 后、低速/排队/日配额熔断模式；**不提供软件内静默全自动无感更新**，熔断后自动回落网盘 | **独立高优先专线、不限速、不受公共源熔断影响** | **独立最高优配额、不限速、5 台设备绑定** |
| **设备数据包热更（`DevicePack`）** | 保持免费轻量直连（体积极小 `< 200 KB`，且覆盖全量设备兼容基本盘） | 免费同享 | 免费同享 |

**商业结论**：
- **切忌直接开放“免费全速无门槛软件内一键直连”**：这会直接抹平 `¥9.90 咖啡支持者` 最具感知的实用价值，导致服务器与维护成本失去可持续覆盖来源。
- **当前最优平衡点已经成立**：`WP-06` 落地了「免费用户从网盘/GitHub 下载 ZIP 拖入软件，1 秒离线验签原地升级（免手工解压覆盖）」，已经解决了免费用户 90% 的操作摩擦；而 `☕ 咖啡支持者` 保留「省去网盘跳转、软件内一键高速直连」的体验溢价，既体面又不锁核心功能。

---

## 5. 回滚与向后兼容策略

无论未来是**维持现状**还是**灰度开启受控公共源**，回滚必须做到 **1 分钟内生效、无需客户端发新版本**：

1. **服务端清单即时回滚（主开关）**：
   - 将签名清单 `latest.signed.json` 中 `cloud_mirror_only` 置回 `true`（并移除 `public_package` 或置 `public_policy.mode = "disabled"`），递增 `seq` 并用离线私钥重签发布。
   - 所有客户端在下一次检查更新时自动收敛回「四网盘 + 本地 ZIP 验签 / 支持者 R2 直连」双轨，无需代码热修。
2. **边缘网关熔断（秒级兜底）**：
   - 若公共源遭遇突发刷流量，直接在 Cloudflare Worker 将 `dl-pub` 路由切至 `503 Service Unavailable`（带 `Retry-After: 86400`）。
   - 客户端 `UpdateClient` 触发 `UpdateBackoffScope.Asset` 退避，UI 自动展示四网盘入口并提示「公共加速通道繁忙，可从下方网盘下载后直接拖入升级」。
3. **老版本客户端零兼容风险**：
   - 现有 `v2.0.9 ~ v2.1.0` 客户端的 `UpdateManifestV2Validator` 已通过 `DataContractJsonSerializer` 容错忽略未知 JSON 字段；只要保持 `schema = 2` 与现有必填字段不变，老客户端可平滑读取新清单且永远不会因新增公共源字段而验签或解析失败。
4. **密钥轮换兼容**：
   - 主备双公钥机制（`primary` + `backup`）已在 `UpdateTrust.cs` 落地，若任何边缘发布凭证泄露，可直接切换 `key_id = "backup"` 重签清单，无需等待用户手动重装。

---

## 6. 评估结论与阶段建议

| 阶段 | 推荐策略 | 触发条件 |
| --- | --- | --- |
| **当前阶段（v2.1.0，推荐维持）** | **暂不开放匿名 R2 公共安装包直连**；保持 `CloudMirrorOnly = true` + 四网盘 + 本地拖入 ZIP 验签升级 + `DevicePack` 免费轻量热更 + 咖啡/核心赞助者 R2 高速直连。 | 现有 `WP-06` 拖入升级已大幅降低免费用户升级门槛，且可保持零盗链风险与清晰商业阶梯。 |
| **观察阶段（v2.2.x 可选）** | 在 `docs/` 与反馈后台统计「免费用户网盘下载失败率 / 本地 ZIP 拖入成功率」；仅当网盘链路失效率显著上升且支持者收入可稳定覆盖 Cloudflare 付费 Workers 配额时，再立项试点独立域名的「72h 错峰 + 限速 + 硬预算熔断」公共源。 | 连续 2 个月统计网盘下载失败率 > 15%，且具备独立隔离域名与预算熔断告警。 |
