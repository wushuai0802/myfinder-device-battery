using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using AtkBattery;

namespace AtkBatteryTray {
    // Generic HTTPS Webhook push notifier with strict SSRF protection, 8 built-in platform templates,
    // zero third-party relays, and masked URL diagnostics.
    internal static class WebhookNotifier {
        const SecurityProtocolType Tls12 = (SecurityProtocolType)3072;
        const int TimeoutMs = 6000;

        internal static bool IsBlockedIpAddress(IPAddress ip) {
            if (ip == null) return true;
            if (IPAddress.IsLoopback(ip)) return true;
            if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.IPv6None)) return true;
            if (ip.IsIPv4MappedToIPv6) {
                try { ip = ip.MapToIPv4(); } catch (Exception) { return true; }
            }
            byte[] b = ip.GetAddressBytes();
            if (b.Length == 4) {
                if (b[0] == 0) return true;                           // 0.0.0.0/8
                if (b[0] == 10) return true;                          // 10.0.0.0/8
                if (b[0] == 127) return true;                         // 127.0.0.0/8
                if (b[0] == 169 && b[1] == 254) return true;          // 169.254.0.0/16 link-local
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true; // 172.16.0.0/12
                if (b[0] == 192 && b[1] == 168) return true;          // 192.168.0.0/16
                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true; // CGNAT 100.64.0.0/10
                if (b[0] >= 224) return true;                         // multicast / reserved
                return false;
            }
            if (b.Length == 16) {
                if ((b[0] & 0xFE) == 0xFC) return true;               // fc00::/7 ULA
                if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true; // fe80::/10 link-local
                if (b[0] == 0xFF) return true;                        // ff00::/8 multicast
                return false;
            }
            return true;
        }

        internal static bool TryValidateWebhookUrl(string rawUrl, out Uri uri, out string error) {
            uri = null;
            error = null;
            if (String.IsNullOrWhiteSpace(rawUrl)) {
                error = "请先配置 HTTPS Webhook 地址。";
                return false;
            }
            string trimmed = rawUrl.Trim();
            if (trimmed.Length > 512) {
                error = "Webhook 地址过长（最多 512 字符）。";
                return false;
            }
            for (int i = 0; i < trimmed.Length; i++) {
                if (Char.IsControl(trimmed[i]) || DeviceSettings.IsBidiChar(trimmed[i])) {
                    error = "Webhook 地址包含非法控制字符。";
                    return false;
                }
            }
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out uri)) {
                error = "Webhook 地址格式无效。";
                return false;
            }
            if (!String.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) {
                error = "出于安全考虑，仅支持 https:// 开头的加密 Webhook 地址。";
                return false;
            }
            string host = (uri.Host ?? "").Trim().TrimEnd('.').ToLowerInvariant();
            if (host.Length == 0) {
                error = "Webhook 缺少有效域名。";
                return false;
            }
            if (host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal)
                || host.EndsWith(".local", StringComparison.Ordinal)
                || host.EndsWith(".internal", StringComparison.Ordinal)
                || host.EndsWith(".home.arpa", StringComparison.Ordinal)) {
                error = "不允许向本机或内网域名发送 Webhook 推送。";
                return false;
            }
            IPAddress literalIp;
            if (IPAddress.TryParse(host, out literalIp)) {
                if (IsBlockedIpAddress(literalIp)) {
                    error = "不允许向回环、内网或链路本地 IP 发送 Webhook 推送。";
                    return false;
                }
            }
            return true;
        }

        internal static string MaskUrlForDisplay(string rawUrl) {
            if (String.IsNullOrWhiteSpace(rawUrl)) return "未配置";
            Uri uri;
            string ignored;
            if (!TryValidateWebhookUrl(rawUrl, out uri, out ignored)) {
                return "地址需修正（仅支持公网 HTTPS）";
            }
            string pq = uri.PathAndQuery ?? "";
            if (pq.Length <= 8) return "https://" + uri.Host + "/…";
            string tail = pq.Substring(Math.Max(0, pq.Length - 4));
            return "https://" + uri.Host + "/…" + tail;
        }

        internal static string EscapeJson(string value) {
            if (String.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(value.Length + 8);
            for (int i = 0; i < value.Length; i++) {
                char c = value[i];
                switch (c) {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        internal static string BuildPayload(
            string template,
            string eventType,
            string title,
            string message,
            string deviceName,
            int? percent,
            bool charging,
            DateTime utcNow) {
            string tpl = WebhookAlertSettings.NormalizeTemplate(template);
            string safeTitle = EscapeJson(title ?? "MyFinder 电量提醒");
            string safeMsg = EscapeJson(message ?? "");
            string safeEvent = EscapeJson(eventType ?? "info");
            string safeDev = EscapeJson(deviceName ?? "");
            string pctJson = percent.HasValue ? percent.Value.ToString(CultureInfo.InvariantCulture) : "null";
            string isoTime = EscapeJson(utcNow.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));

            switch (tpl) {
                case "bark":
                    return "{\"title\":\"" + safeTitle + "\",\"body\":\"" + safeMsg + "\",\"group\":\"MyFinder\"}";
                case "serverchan":
                    return "{\"title\":\"" + safeTitle + "\",\"desp\":\"" + safeMsg + "\"}";
                case "pushplus":
                    return "{\"title\":\"" + safeTitle + "\",\"content\":\"" + safeMsg + "\",\"template\":\"txt\"}";
                case "feishu":
                    return "{\"msg_type\":\"text\",\"content\":{\"text\":\"" + safeTitle + "\\n" + safeMsg + "\"}}";
                case "dingtalk":
                    return "{\"msgtype\":\"text\",\"text\":{\"content\":\"" + safeTitle + "\\n" + safeMsg + "\"}}";
                case "wecom":
                    return "{\"msgtype\":\"text\",\"text\":{\"content\":\"" + safeTitle + "\\n" + safeMsg + "\"}}";
                case "telegram":
                    return "{\"text\":\"" + safeTitle + "\\n" + safeMsg + "\"}";
                default: // custom generic JSON
                    return "{\"event\":\"" + safeEvent + "\",\"title\":\"" + safeTitle + "\",\"message\":\"" + safeMsg
                        + "\",\"device\":\"" + safeDev + "\",\"percent\":" + pctJson
                        + ",\"charging\":" + (charging ? "true" : "false")
                        + ",\"timestamp\":\"" + isoTime + "\"}";
            }
        }

        internal static void SendAsync(
            WebhookAlertSettings cfg,
            string eventType,
            string title,
            string message,
            string deviceName,
            int? percent,
            bool charging,
            Action<bool, string> onDone) {
            if (cfg == null) {
                if (onDone != null) onDone(false, "Webhook 配置为空。");
                return;
            }
            string urlCopy = cfg.Url;
            string tplCopy = cfg.Template;
            Uri uri;
            string err;
            if (!TryValidateWebhookUrl(urlCopy, out uri, out err)) {
                if (onDone != null) onDone(false, err);
                return;
            }
            string json = BuildPayload(tplCopy, eventType, title, message, deviceName, percent, charging, DateTime.UtcNow);

            ThreadPool.QueueUserWorkItem(delegate {
                bool ok = false;
                string detail = null;
                try {
                    // Re-check resolved IP addresses against private/loopback ranges to mitigate DNS rebinding SSRF
                    IPAddress[] resolved = Dns.GetHostAddresses(uri.DnsSafeHost);
                    if (resolved == null || resolved.Length == 0) {
                        detail = "域名解析失败。";
                    } else {
                        for (int i = 0; i < resolved.Length; i++) {
                            if (IsBlockedIpAddress(resolved[i])) {
                                detail = "目标域名解析到内网或受限 IP，已拒绝推送。";
                                break;
                            }
                        }
                    }
                    if (detail == null) {
                        ServicePointManager.SecurityProtocol |= Tls12;
                        var req = (HttpWebRequest)WebRequest.Create(uri);
                        req.Method = "POST";
                        req.ContentType = "application/json; charset=utf-8";
                        req.UserAgent = "MyFinderDeviceBattery/" + AppRuntime.Version;
                        req.Timeout = TimeoutMs;
                        req.ReadWriteTimeout = TimeoutMs;
                        req.AllowAutoRedirect = false; // Prevent redirect-to-internal SSRF
                        byte[] body = Encoding.UTF8.GetBytes(json);
                        req.ContentLength = body.Length;
                        using (var rs = req.GetRequestStream()) rs.Write(body, 0, body.Length);
                        using (var resp = (HttpWebResponse)req.GetResponse()) {
                            int code = (int)resp.StatusCode;
                            if (code >= 200 && code < 300) {
                                ok = true;
                                detail = "推送成功（HTTP " + code + "）";
                            } else {
                                detail = "服务端返回状态码 HTTP " + code;
                            }
                        }
                    }
                } catch (WebException wex) {
                    var httpResp = wex.Response as HttpWebResponse;
                    detail = httpResp != null
                        ? ("推送失败（HTTP " + (int)httpResp.StatusCode + "）")
                        : ("网络请求失败：" + wex.Status.ToString());
                    if (httpResp != null) httpResp.Close();
                    SafeDiagnostic.Transition("webhook", "send_web_err:" + wex.Status.ToString());
                } catch (Exception ex) {
                    detail = "推送异常：" + ex.GetType().Name;
                    SafeDiagnostic.Transition("webhook", "send_err:" + ex.GetType().Name);
                }
                if (onDone != null) onDone(ok, detail);
            });
        }

        // "Unplug" is only said for a proven cable; docks, wireless pads and unknown sources get the other wording.
        internal static string FullChargeText(string name, bool wired) {
            return wired
                ? Localization.Format("alert.full_charge.wired", "{0} 已充满至 100%，可放心拔线。", name)
                : Localization.Format("alert.full_charge.dock", "{0} 已充满至 100%，可以停止充电或从充电底座取下。", name);
        }

        internal static string ChargeGuardText(string name, int? percent, bool wired) {
            string level = percent.HasValue ? percent.Value + "%" : Localization.T("alert.charge_guard.target", "目标电量");
            return wired
                ? Localization.Format("alert.charge_guard.wired", "{0} 已充至 {1}，建议及时拔线延长电池寿命。", name, level)
                : Localization.Format("alert.charge_guard.dock", "{0} 已充至 {1}，建议停止充电或从充电底座取下，延长电池寿命。", name, level);
        }

        internal static void SendForBatch(BatteryAlertBatch batch, WebhookAlertSettings cfg, Func<string, bool> isWired = null) {
            if (batch == null || batch.Items == null || batch.Items.Count == 0 || cfg == null || !cfg.Enabled) return;
            Uri unused;
            string err;
            if (!TryValidateWebhookUrl(cfg.Url, out unused, out err)) return;

            for (int i = 0; i < batch.Items.Count; i++) {
                var item = batch.Items[i];
                if (item == null) continue;
                bool shouldSend = false;
                string evType = "info";
                string title = "MyFinder 电量提醒";
                string msg = item.DisplayName + " " + (item.Percent.HasValue ? item.Percent.Value + "%" : "");
                if (item.Severity == BatteryAlertSeverity.Critical && cfg.NotifyCritical) {
                    shouldSend = true;
                    evType = "critical_low";
                    title = "外设电量严重不足";
                    msg = item.DisplayName + " 电量仅剩 " + item.Percent + "%，请立即充电！";
                } else if (item.Severity == BatteryAlertSeverity.Warning && cfg.NotifyLow) {
                    shouldSend = true;
                    evType = "low";
                    title = "外设电量较低";
                    msg = item.DisplayName + " 电量已降至 " + item.Percent + "%，建议准备充电。";
                } else if (item.Severity == BatteryAlertSeverity.FullCharge && cfg.NotifyFullCharge) {
                    shouldSend = true;
                    evType = "full_charge";
                    title = "外设已充满电";
                    msg = FullChargeText(item.DisplayName, isWired == null || isWired(item.DeviceKey));
                } else if (item.Severity == BatteryAlertSeverity.ChargeGuardTarget && cfg.NotifyFullCharge) {
                    shouldSend = true;
                    evType = "charge_guard";
                    title = "已达护电池目标电量";
                    msg = ChargeGuardText(item.DisplayName, item.Percent, isWired == null || isWired(item.DeviceKey));
                } else if (item.Severity == BatteryAlertSeverity.StartedCharging && cfg.NotifyCharging) {
                    shouldSend = true;
                    evType = "charging";
                    title = "外设开始充电";
                    msg = item.DisplayName + " 已接入电源开始充电" + (item.Percent.HasValue ? "（当前 " + item.Percent.Value + "%）" : "") + "。";
                }
                if (shouldSend) {
                    SendAsync(cfg, evType, title, msg, item.DisplayName, item.Percent, item.Charging, null);
                }
            }
        }
    }
}
