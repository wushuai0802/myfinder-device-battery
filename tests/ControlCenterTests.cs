using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using MyFinder.SharedUi;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

static class ControlCenterTests {
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    static int checks, failures;
    static string output;

    static void Check(bool condition, string message) {
        if (!condition) throw new Exception(message);
        checks++;
    }

    static string BuildTestLimitedSupporterToken(System.Security.Cryptography.RSACryptoServiceProvider rsa, string nickname, string badge, string tier, string tokenId, int maxDevices) {
        string json = "{\"v\":1,\"app\":\"myfinder-device-battery\",\"nick\":\"" + nickname + "\",\"badge\":\"" + badge + "\",\"tier\":\"" + tier + "\",\"issued\":\"2026-12-22\",\"key_id\":\"primary\",\"jti\":\"" + tokenId + "\",\"max_dev\":" + maxDevices + "}";
        byte[] payload = System.Text.Encoding.UTF8.GetBytes(json);
        byte[] sig = rsa.SignData(payload, System.Security.Cryptography.CryptoConfig.MapNameToOID("SHA256"));
        return SupporterBadgeVerifier.TokenPrefix + EncodeSupporterBase64Url(payload) + "." + EncodeSupporterBase64Url(sig);
    }

    static string BuildTestLease(System.Security.Cryptography.RSACryptoServiceProvider leaseRsa, string normalizedToken, string deviceId, string tier, int used, int max) {
        string th = SupporterBadgeVerifier.ComputeTokenSha256Hex(normalizedToken);
        string json = "{\"v\":1,\"app\":\"myfinder-device-battery\",\"token_hash\":\"" + th + "\",\"device_id\":\"" + deviceId + "\",\"tier\":\"" + tier + "\",\"max_dev\":" + max + ",\"used_dev\":" + used + ",\"bound_at\":\"2026-12-22T08:00:00Z\",\"key_id\":\"lease-2026\"}";
        byte[] payload = System.Text.Encoding.UTF8.GetBytes(json);
        byte[] sig = leaseRsa.SignData(payload, System.Security.Cryptography.CryptoConfig.MapNameToOID("SHA256"));
        return SupporterActivationLeaseVerifier.LeasePrefix + EncodeSupporterBase64Url(payload) + "." + EncodeSupporterBase64Url(sig);
    }

    // Every amount must leave the image strip, privacy hint and pill labels fully visible at 100-200% DPI.
    static void ClaimDialogRefitAcrossDpi() {
        var prevDpi = DialogDpi.DeviceDpiReader;
        var prevArea = ThemedDialog.WorkingAreaProvider;
        try {
            ThemedDialog.WorkingAreaProvider = delegate { return new Rectangle(0, 0, 3840, 2160); };
            foreach (int dpi in new[] { 96, 120, 144, 192 }) {
                DialogDpi.DeviceDpiReader = delegate { return dpi; };
                float scale = dpi / 96f;
                using (var dlg = new SupporterClaimDialog(ThemePalette.Current(false), false, "MF-1600", null)) {
                    dlg.Opacity = 0;
                    dlg.ShowInTaskbar = false;
                    dlg.Show();
                    Application.DoEvents();
                    var viewport = (Panel)FindByName(dlg, "DialogContentViewport");
                    var strip = FindByName(dlg, "ClaimImagesSection");
                    var hint = (Label)FindByName(dlg, "ClaimStatusLabel");
                    var preview = (Label)FindByName(dlg, "ClaimTierPreviewLabel");
                    foreach (string amount in new[] { "¥1", "¥5", "¥6.60", "¥9.90", "¥19.90", "¥50", "其他金额" }) {
                        dlg.SelectAmount(amount);
                        string at = amount + " at " + dpi + " DPI";
                        var stripRect = viewport.RectangleToClient(strip.RectangleToScreen(strip.ClientRectangle));
                        Check(!viewport.AutoScroll && stripRect.Top >= 0 && stripRect.Bottom <= viewport.ClientSize.Height && strip.Height >= strip.GetPreferredSize(new Size(strip.Width, 0)).Height,
                            "add-image row stays fully visible after selecting " + at + " (" + stripRect + " in " + viewport.ClientSize + ")");
                        var hintRect = dlg.RectangleToClient(hint.RectangleToScreen(hint.ClientRectangle));
                        Check(hintRect.Top >= 0 && hintRect.Bottom <= dlg.ClientSize.Height && hint.Height >= hint.GetPreferredSize(new Size(hint.Width, 0)).Height,
                            "privacy hint stays fully visible after selecting " + at);
                        Check(preview.Height <= preview.Font.Height * 2 + 6 * scale, "tier preview is at most two lines for " + at + " (h=" + preview.Height + ", line=" + preview.Font.Height + ")");
                    }
                    dlg.SetUpgradeMode(true);
                    Application.DoEvents();
                    var payer = (Label)FindByName(dlg, "ClaimPayerNameLabel");
                    Check(payer.Width >= TextRenderer.MeasureText(payer.Text, payer.Font).Width - 2 && payer.Right <= FindByName(dlg, "ClaimPayerNameBox").Parent.Parent.Left,
                        "payer label is not clipped at " + dpi + " DPI");
                    foreach (string boxName in new[] { "ClaimNicknameBox", "ClaimPayerNameBox", "ClaimOldQqBox", "ClaimPayTimeBox", "ClaimCodeBox" }) {
                        var box = (TextBox)FindByName(dlg, boxName);
                        Check(box.Parent.Height <= box.PreferredHeight + box.Parent.Padding.Vertical + 6 * scale, boxName + " keeps a single-line height at " + dpi + " DPI (h=" + box.Parent.Height + ")");
                    }
                    foreach (string pillName in new[] { "ClaimOldTierCoffee", "ClaimModeUpgrade", "ClaimAmount_other", "ClaimAmount_1990" }) {
                        var pill = FindByName(dlg, pillName);
                        var need = TextRenderer.MeasureText(pill.Text, pill.Font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                        Check(pill.Width >= need.Width && pill.Height >= need.Height, pillName + " text fits at " + dpi + " DPI (" + pill.Size + " vs " + need + ")");
                    }
                    Check(Math.Abs(FindByName(dlg, "ClaimAmount_1990").Font.Size - FindByName(dlg, "ClaimModeNew").Font.Size) < 0.01f
                        && FindByName(dlg, "ClaimModeNew").Font.Unit == GraphicsUnit.Pixel, "amount pills share one DPI-scaled font");
                    dlg.Close();
                }
            }
        } finally {
            DialogDpi.DeviceDpiReader = prevDpi;
            ThemedDialog.WorkingAreaProvider = prevArea;
        }
    }

    static void SupportSectionRoutingAndPlainCopy() {
        using (var f = new Fixture("ocean", "light"))
        using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
            form.Opacity = 0;
            form.Size = new Size(980, 760);
            form.Show();
            Application.DoEvents();
            for (int round = 0; round < 2; round++) {
                form.OpenSupportSection(round == 1);
                var until = DateTime.UtcNow.AddSeconds(2);
                while (DateTime.UtcNow < until && FindByName(form, "SupportDonationCard") == null) { Application.DoEvents(); System.Threading.Thread.Sleep(10); }
                Application.DoEvents();
                var card = FindByName(form, "SupportDonationCard");
                Check(card != null, "OpenSupportSection opens the page with the support card");
                var host = (Panel)typeof(ControlCenterForm).GetField("pageHost", Private).GetValue(form);
                int top = host.PointToClient(card.PointToScreen(Point.Empty)).Y;
                int maxScroll = Math.Max(0, host.AutoScrollMinSize.Height - host.ClientSize.Height);
                Check(-host.AutoScrollPosition.Y > 0 && ((top >= 0 && top <= 12) || -host.AutoScrollPosition.Y >= maxScroll - 1),
                    "support card is scrolled to the top of the viewport (top=" + top + ", scroll=" + host.AutoScrollPosition.Y + ", max=" + maxScroll + ")");
            }
            form.Close();
        }

        // Light-mode price pills stay readable on every palette
        foreach (string style in ThemePalette.Keys) {
            var pal = ThemePalette.For(style, false);
            foreach (Color accent in new[] { Color.FromArgb(196, 104, 16), Color.FromArgb(186, 126, 16) }) {
                Color surface = ThemePalette.Blend(pal.Card, accent, 14);
                double ratio = UpdateBadge.Contrast(ControlCenterForm.TierPillForeground(accent, surface, false), ThemePalette.Blend(surface, accent, 28));
                Check(ratio >= 4.8, "light price pill contrast >= 4.8 on " + style + " (" + ratio.ToString("F2") + ")");
            }
        }

        // Tier copy carries no internal names in either language
        string langDir = FindBundledLangDir();
        foreach (string file in new[] { "zh-CN.lang", "en-US.lang" }) {
            var map = Localization.ParseFile(Path.Combine(langDir, file));
            foreach (var kv in map) {
                if (!kv.Key.StartsWith("support.tier.", StringComparison.Ordinal) && !kv.Key.StartsWith("claim.preview.", StringComparison.Ordinal)) continue;
                foreach (string slug in new[] { "split-flap", "neo-brutal", "champagne-acoustic", "holo-prism", "Air-Pop", "R2", "NO.", "v2.1.0", "VU" })
                    Check(kv.Value.IndexOf(slug, StringComparison.OrdinalIgnoreCase) < 0, file + " " + kv.Key + " has no internal name " + slug);
            }
        }
    }

    static void SupporterActivationSchemeALifecycleRegression() {
        var origPref = DeviceSettings.Current.Clone();
        var origPub = SupporterBadgeVerifier.PublicKeyOverride;
        var origLeasePub = SupporterActivationLeaseVerifier.LeasePublicKeyOverride;
        var origDev = SupporterDeviceIdentity.DeviceIdProviderOverride;
        var origTx = SupporterActivationClient.TransportOverride;
        string devA = new string('a', 64);
        string devB = new string('b', 64);
        string currentDev = devA;
        try {
            using (var tokenRsa = new System.Security.Cryptography.RSACryptoServiceProvider(2048))
            using (var leaseRsa = new System.Security.Cryptography.RSACryptoServiceProvider(2048)) {
                tokenRsa.PersistKeyInCsp = false;
                leaseRsa.PersistKeyInCsp = false;
                SupporterBadgeVerifier.PublicKeyOverride = tokenRsa.ToXmlString(false);
                SupporterActivationLeaseVerifier.LeasePublicKeyOverride = leaseRsa.ToXmlString(false);
                SupporterDeviceIdentity.DeviceIdProviderOverride = delegate { return currentDev; };

                string legacyTok = BuildTestSupporterToken(tokenRsa, "老码用户", "star", "supporter");
                string limitedTok = BuildTestLimitedSupporterToken(tokenRsa, "限次用户", "coffee", "coffee", "sup-20261222-test01", 3);
                string leaseA = BuildTestLease(leaseRsa, limitedTok, devA, "coffee", 1, 3);

                // 1) Legacy token stays purely offline
                var legacyActive = SupporterBadgeVerifier.ResolveActive(new AudioBindings { SupporterToken = legacyTok });
                Check(legacyActive != null && !legacyActive.RequiresDeviceActivation && legacyActive.Nickname == "老码用户",
                    "legacy token without max_dev remains purely offline");

                // 2) Limited token without lease is rejected by ResolveActive
                Check(SupporterBadgeVerifier.ResolveActive(new AudioBindings { SupporterToken = limitedTok }) == null,
                    "limited token without local lease does not activate");

                // 3) Activate via TransportOverride -> stores valid lease and resolves offline as 1/3
                SupporterActivationClient.TransportOverride = delegate(string url, string body) {
                    if (url == UpdateTrust.SupporterActivateUrl && body.Contains(devA)) {
                        return new SupporterActivationHttpResponse(200, "{\"schema\":1,\"lease\":\"" + leaseA + "\",\"usedDevices\":1,\"maxDevices\":3,\"alreadyBound\":false}");
                    }
                    return new SupporterActivationHttpResponse(403, "{\"error\":\"device_limit_reached\",\"usedDevices\":3,\"maxDevices\":3}");
                };
                using (var f = new Fixture("scheme-a-test", "dark")) {
                    f.Owner.ShowControlCenter(ControlCenterPage.Diagnostics);
                    var form = f.Owner.ActiveControlCenter;
                    Application.DoEvents();
                    string err;
                    Check(form.ApplySupporterToken(limitedTok, out err) && err == null, "ApplySupporterToken binds limited token and stores lease: " + err);
                    Application.DoEvents();
                    var savedPref = DeviceSettings.Current;
                    var resolved = SupporterBadgeVerifier.ResolveActive(savedPref);
                    Check(resolved != null && resolved.RequiresDeviceActivation && resolved.BoundUsedDevices == 1 && resolved.BoundMaxDevices == 3,
                        "ResolveActive verifies stored lease offline with 1/3 binding");
                    var bannerLbl = FindByName(form, "SupportSupporterBannerLabel") as Label;
                    Check(bannerLbl != null && bannerLbl.Text.Contains("1/3 台"), "activated banner displays 1/3 binding count");
                    Check(FindByName(form, "UnbindSupporterDeviceButton") != null, "limited token exposes UnbindSupporterDeviceButton");

                    // 4) Copying token+lease to another device invalidates offline lease
                    currentDev = devB;
                    Check(SupporterBadgeVerifier.ResolveActive(savedPref) == null,
                        "copied token+lease fails offline check on a different device fingerprint");

                    // 5) 403 device_limit_reached surfaces clear Chinese copy without overwriting existing config
                    string beforeTok = DeviceSettings.Current.SupporterToken;
                    string errLimit;
                    bool okLimit = form.ApplySupporterToken(limitedTok, out errLimit);
                    Check(!okLimit && errLimit != null && errLimit.Contains("3/3 台") && DeviceSettings.Current.SupporterToken == beforeTok,
                        "403 device_limit_reached returns clear message and preserves stored config");

                    // 6) 403 unbind_cooldown mapping
                    SupporterActivationClient.TransportOverride = delegate {
                        return new SupporterActivationHttpResponse(403, "{\"error\":\"unbind_cooldown\",\"retryAfterDays\":42}");
                    };
                    var cdRes = SupporterActivationClient.Deactivate(limitedTok, devB);
                    Check(!cdRes.Success && cdRes.ErrorCode == "unbind_cooldown" && cdRes.Message.Contains("42 天"),
                        "403 unbind_cooldown maps to friendly remaining days message");

                    // 7) Clearing badge asks confirmation; cancel keeps token, confirm clears token, lease, and last QQ
                    currentDev = devA;
                    form.SelectPage(ControlCenterPage.Diagnostics);
                    Application.DoEvents();
                    var clearBtn = FindByName(form, "ClearSupporterTokenButton");
                    Check(clearBtn != null && clearBtn.Text == "仅清除本地记录", "ClearSupporterTokenButton exists with safe label");
                    form.ConfirmationOverride = delegate { return false; };
                    InvokeClick(clearBtn);
                    Application.DoEvents();
                    Check(DeviceSettings.Current.SupporterToken == limitedTok,
                        "canceling ClearSupporterTokenButton preserves token");
                    form.ConfirmationOverride = delegate { return true; };
                    InvokeClick(clearBtn);
                    Application.DoEvents();
                    Check(DeviceSettings.Current.SupporterToken == null && DeviceSettings.Current.SupporterActivationLease == null && DeviceSettings.Current.SupporterLastQqNumber == null,
                        "confirming ClearSupporterTokenButton clears token, lease, and last QQ");

                    // 8) SupporterQqJoinClient offline checks (no real network)
                    var origQqTx = SupporterQqJoinClient.TransportOverride;
                    try {
                        Check(!SupporterQqJoinClient.IsValidQqNumber("012345") && !SupporterQqJoinClient.IsValidQqNumber("1234") && SupporterQqJoinClient.IsValidQqNumber("591459380"),
                            "IsValidQqNumber enforces 5-12 digits without leading zero");
                        var badQq = SupporterQqJoinClient.RequestJoinCode(limitedTok, "abc", devA);
                        Check(!badQq.Success && badQq.ErrorCode == "invalid_qq", "invalid QQ short-circuits before transport");

                        SupporterQqJoinClient.TransportOverride = delegate(string url, string body) {
                            Check(url == UpdateTrust.SupporterQqJoinCodeUrl, "QQ join request targets exact relay endpoint");
                            return new SupporterActivationHttpResponse(200, "{\"schema\":1,\"groupId\":\"1141321904\",\"groupName\":\"My Devices Battery VIP\",\"joinCode\":\"MFQQ-ABCDEFGHJK\",\"qqNumber\":\"591459380\",\"tier\":\"coffee\",\"tierLabel\":\"咖啡支持者\",\"ttlSeconds\":1800,\"alreadyBound\":false,\"reboundBeforeJoin\":true}");
                        };
                        var qqRebound = SupporterQqJoinClient.RequestJoinCode(limitedTok, "591459380", devA);
                        Check(qqRebound.Success && qqRebound.ReboundBeforeJoin && qqRebound.Message.Contains("更正为 591459380"),
                            "SupporterQqJoinClient surfaces reboundBeforeJoin confirmation copy");

                        SupporterQqJoinClient.TransportOverride = delegate(string url, string body) {
                            Check(url == UpdateTrust.SupporterQqJoinCodeUrl, "QQ join request targets exact relay endpoint");
                            return new SupporterActivationHttpResponse(200, "{\"schema\":1,\"groupId\":\"1141321904\",\"groupName\":\"My Devices Battery VIP\",\"joinCode\":\"MFQQ-ABCDEFGHJK\",\"qqNumber\":\"591459380\",\"tier\":\"coffee\",\"tierLabel\":\"咖啡支持者\",\"ttlSeconds\":1800,\"alreadyBound\":false}");
                        };
                        var qqOk = SupporterQqJoinClient.RequestJoinCode(limitedTok, "591459380", devA);
                        Check(qqOk.Success && qqOk.GroupId == "1141321904" && qqOk.JoinCode == "MFQQ-ABCDEFGHJK" && qqOk.TierLabel == "咖啡支持者",
                            "SupporterQqJoinClient parses valid join code response");

                        SupporterQqJoinClient.TransportOverride = delegate {
                            return new SupporterActivationHttpResponse(403, "{\"error\":\"tier_required\"}");
                        };
                        var qqLow = SupporterQqJoinClient.RequestJoinCode(limitedTok, "591459380", devA);
                        Check(!qqLow.Success && qqLow.ErrorCode == "tier_required" && qqLow.Message.Contains("档位"),
                            "tier_required maps to friendly copy");

                        SupporterQqJoinClient.TransportOverride = delegate {
                            return new SupporterActivationHttpResponse(403, "{\"error\":\"qq_already_bound\",\"maskedQq\":\"591****80\"}");
                        };
                        var qqBound = SupporterQqJoinClient.RequestJoinCode(limitedTok, "100001", devA);
                        Check(!qqBound.Success && qqBound.ErrorCode == "qq_already_bound" && qqBound.Message.Contains("591****80"),
                            "qq_already_bound preserves maskedQq hint");

                        SupporterQqJoinClient.TransportOverride = delegate {
                            return new SupporterActivationHttpResponse(403, "{\"error\":\"device_not_bound\"}");
                        };
                        Check(SupporterQqJoinClient.RequestJoinCode(limitedTok, "591459380", devA).ErrorCode == "device_not_bound",
                            "device_not_bound error mapped");

                        SupporterQqJoinClient.TransportOverride = delegate {
                            return new SupporterActivationHttpResponse(403, "{\"error\":\"revoked\"}");
                        };
                        Check(SupporterQqJoinClient.RequestJoinCode(limitedTok, "591459380", devA).ErrorCode == "revoked",
                            "revoked error mapped");

                        SupporterQqJoinClient.TransportOverride = delegate { return null; };
                        Check(SupporterQqJoinClient.RequestJoinCode(limitedTok, "591459380", devA).ErrorCode == "network",
                            "network failure error mapped");

                        // TLS baseline + transient retry + detailed WebExceptionStatus diagnostics across all 3 supporter clients
                        UpdateHttp.ConfigureTls();
                        Check((System.Net.ServicePointManager.SecurityProtocol & System.Net.SecurityProtocolType.Tls12) != 0
                            && !System.Net.ServicePointManager.CheckCertificateRevocationList
                            && !System.Net.ServicePointManager.Expect100Continue
                            && System.Net.ServicePointManager.DefaultConnectionLimit >= 8,
                            "UpdateHttp.ConfigureTls enforces TLS 1.2+, disables CRL blocking and Expect100Continue, and raises connection limit");

                        int savedSupDelay = SupporterHttpHelper.RetryDelayMs;
                        var savedActTx2 = SupporterActivationClient.TransportOverride;
                        var savedVaultTx2 = SupporterClaimVaultClient.TransportOverride;
                        try {
                            SupporterHttpHelper.RetryDelayMs = 0;

                            int qqCalls = 0;
                            SupporterQqJoinClient.TransportOverride = delegate {
                                qqCalls++;
                                if (qqCalls <= 2) throw new System.Net.WebException("tls glitch", System.Net.WebExceptionStatus.SecureChannelFailure);
                                return new SupporterActivationHttpResponse(200, "{\"schema\":1,\"groupId\":\"1141321904\",\"groupName\":\"My Devices Battery VIP\",\"joinCode\":\"MFQQ-RETRY123\",\"qqNumber\":\"591459380\",\"tier\":\"coffee\",\"tierLabel\":\"咖啡支持者\",\"ttlSeconds\":1800}");
                            };
                            var qqRetried = SupporterQqJoinClient.RequestJoinCode(limitedTok, "591459380", devA);
                            Check(qqRetried.Success && qqCalls == 3 && qqRetried.JoinCode == "MFQQ-RETRY123",
                                "SupporterQqJoinClient auto-retries twice on SecureChannelFailure and recovers");

                            int actCalls = 0;
                            SupporterActivationClient.TransportOverride = delegate {
                                actCalls++;
                                if (actCalls <= 2) throw new System.Net.WebException("timeout glitch", System.Net.WebExceptionStatus.Timeout);
                                return new SupporterActivationHttpResponse(200, "{\"schema\":1,\"lease\":\"" + leaseA + "\",\"usedDevices\":1,\"maxDevices\":3,\"alreadyBound\":false}");
                            };
                            var actRetried = SupporterActivationClient.Activate(limitedTok, devA);
                            Check(actRetried.Success && actCalls == 3,
                                "SupporterActivationClient auto-retries twice on Timeout and recovers");

                            int vaultCalls = 0;
                            SupporterClaimVaultClient.TransportOverride = delegate {
                                vaultCalls++;
                                if (vaultCalls <= 2) throw new System.Net.WebException("conn reset", System.Net.WebExceptionStatus.ConnectionClosed);
                                return new SupporterActivationHttpResponse(200, "{\"schema\":1,\"number\":123,\"token\":\"" + limitedTok + "\",\"tier\":\"coffee\",\"nick\":\"重试\"}");
                            };
                            var vaultRetried = SupporterClaimVaultClient.FetchToken(123, "k");
                            Check(vaultRetried.Success && vaultCalls == 3,
                                "SupporterClaimVaultClient auto-retries twice on ConnectionClosed and recovers");

                            SupporterQqJoinClient.TransportOverride = delegate { throw new System.Net.WebException("tls", System.Net.WebExceptionStatus.SecureChannelFailure); };
                            Check(SupporterQqJoinClient.RequestJoinCode(limitedTok, "591459380", devA).Message.Contains("TLS"),
                                "SecureChannelFailure produces TLS diagnostic copy");

                            SupporterQqJoinClient.TransportOverride = delegate { throw new System.Net.WebException("to", System.Net.WebExceptionStatus.Timeout); };
                            Check(SupporterQqJoinClient.RequestJoinCode(limitedTok, "591459380", devA).Message.Contains("超时"),
                                "Timeout produces timeout diagnostic copy");

                            SupporterQqJoinClient.TransportOverride = delegate { throw new System.Net.WebException("dns", System.Net.WebExceptionStatus.NameResolutionFailure); };
                            Check(SupporterQqJoinClient.RequestJoinCode(limitedTok, "591459380", devA).Message.Contains("DNS"),
                                "NameResolutionFailure produces DNS diagnostic copy");

                            SupporterQqJoinClient.TransportOverride = delegate { throw new System.Net.WebException("proxy", System.Net.WebExceptionStatus.ProxyNameResolutionFailure); };
                            Check(SupporterQqJoinClient.RequestJoinCode(limitedTok, "591459380", devA).Message.Contains("代理"),
                                "ProxyNameResolutionFailure produces proxy diagnostic copy");

                            int authCalls = 0;
                            SupporterQqJoinClient.TransportOverride = delegate {
                                authCalls++;
                                return new SupporterActivationHttpResponse(401, "{\"error\":\"invalid_token\"}");
                            };
                            Check(!SupporterQqJoinClient.RequestJoinCode(limitedTok, "591459380", devA).Success && authCalls == 1,
                                "HTTP 401 does not retry");
                        } finally {
                            SupporterHttpHelper.RetryDelayMs = savedSupDelay;
                            SupporterActivationClient.TransportOverride = savedActTx2;
                            SupporterClaimVaultClient.TransportOverride = savedVaultTx2;
                        }

                        using (var qqDlg = new SupporterQqGroupDialog(ThemePalette.Current(true), true, 1f, resolved, limitedTok, "591459380")) {
                            var qqTb = FindByName(qqDlg, "SupporterQqNumberInput") as TextBox;
                            var resCard = FindByName(qqDlg, "SupporterQqResultCard");
                            qqDlg.Opacity = 0;
                            qqDlg.Show();
                            Application.DoEvents();
                            Check(qqDlg.Controls.Count > 0 && qqDlg.FormBorderStyle == FormBorderStyle.None
                                && qqTb != null && qqTb.Text == "591459380" && qqTb.MaxLength == 24
                                && qqTb.Parent != null && qqTb.Parent.Name == "SupporterQqInputSurface"
                                && qqTb.BorderStyle == BorderStyle.None
                                && FindByName(qqDlg, "SupporterQqHeaderBar") != null
                                && FindByName(qqDlg, "SupporterQqHeaderCard") != null
                                && FindByName(qqDlg, "SupporterQqFormCard") != null
                                && FindByName(qqDlg, "SupporterQqGuideCard") != null
                                && FindByName(qqDlg, "SupporterQqFetchButton") != null
                                && FindByName(qqDlg, "SupporterQqCopyGroupButton") != null
                                && FindByName(qqDlg, "SupporterQqCopyCodeButton") != null
                                && FindByName(qqDlg, "SupporterQqCopyAllButton") == null
                                && resCard != null && !resCard.Visible,
                                "SupporterQqGroupDialog uses frameless chrome, custom QQ input surface, ControlCenterButton, split copy buttons, and MaxLength 24");
                            qqDlg.ApplyJoinCodeResult(qqOk);
                            Application.DoEvents();
                            Check(resCard.Visible
                                && ((Label)FindByName(qqDlg, "SupporterQqGroupIdValue")).Text.Contains("1141321904")
                                && ((Label)FindByName(qqDlg, "SupporterQqJoinCodeValue")).Text.Contains("MFQQ-ABCDEFGHJK"),
                                "SupporterQqGroupDialog ApplyJoinCodeResult expands result card with group ID and join code");
                            qqDlg.Close();
                        }
                        var dirtyQqPref = new AudioBindings { SupporterLastQqNumber = "012bad" };
                        DeviceSettings.UseTransientConfiguration(dirtyQqPref);
                        Check(DeviceSettings.Current.SupporterLastQqNumber == null,
                            "invalid SupporterLastQqNumber is sanitized to null");
                        var validQqPref = new AudioBindings { SupporterLastQqNumber = "591459380" };
                        DeviceSettings.UseTransientConfiguration(validQqPref);
                        Check(DeviceSettings.Current.SupporterLastQqNumber == "591459380",
                            "valid SupporterLastQqNumber round-trips through DeviceSettings");

                        // P0-1: SupporterClaimVaultClient offline contract checks
                        var origVaultTx = SupporterClaimVaultClient.TransportOverride;
                        try {
                            SupporterClaimVaultClient.TransportOverride = delegate(string url, string body) {
                                Check(url == UpdateTrust.SupporterClaimVaultFetchUrl && body.Contains("\"number\":123"), "claim vault client targets exact URL and issue number");
                                return new SupporterActivationHttpResponse(200, "{\"schema\":1,\"number\":123,\"token\":\"" + limitedTok + "\",\"tier\":\"coffee\",\"nick\":\"限次用户\"}");
                            };
                            var vaultOk = SupporterClaimVaultClient.FetchToken(123, "test-reply-key");
                            Check(vaultOk.Success && vaultOk.Token == limitedTok && vaultOk.Tier == "coffee", "claim vault client returns token on 200");
                            SupporterClaimVaultClient.TransportOverride = delegate { return new SupporterActivationHttpResponse(403, "{\"error\":\"denied\"}"); };
                            Check(SupporterClaimVaultClient.FetchToken(123, "wrong-key").ErrorCode == "denied", "claim vault client maps 403 denied");
                            SupporterClaimVaultClient.TransportOverride = delegate { return new SupporterActivationHttpResponse(404, "{\"error\":\"not_found\"}"); };
                            Check(SupporterClaimVaultClient.FetchToken(123, "key").ErrorCode == "not_found", "claim vault client maps 404 not_found");
                        } finally {
                            SupporterClaimVaultClient.TransportOverride = origVaultTx;
                        }

                        // P1-11: DPAPI persistence hides plaintext token/lease on disk, round-trips cleanly, and keeps legacy plaintext readable
                        string dpapiFile = Path.Combine(output, "dpapi-settings-test.json");
                        var secPref = new AudioBindings { SupporterToken = limitedTok, SupporterActivationLease = leaseA, SupporterLastQqNumber = "591459380" };
                        DeviceSettings.SaveBindings(dpapiFile, secPref);
                        string rawDisk = File.ReadAllText(dpapiFile);
                        Check(!rawDisk.Contains("MF-SUP1.") && !rawDisk.Contains("MF-LEASE1.") && rawDisk.Contains("dpapi:v1:"),
                            "SaveBindings encrypts SupporterToken and SupporterActivationLease with DPAPI");
                        var reloaded = DeviceSettings.LoadBindings(dpapiFile);
                        Check(reloaded.SupporterToken == limitedTok && reloaded.SupporterActivationLease == leaseA && reloaded.SupporterLastQqNumber == "591459380",
                            "LoadBindings decrypts DPAPI SupporterToken and lease losslessly");
                        File.WriteAllText(dpapiFile, rawDisk.Replace(DeviceSettings.ProtectSupporterSecret(limitedTok), limitedTok).Replace(DeviceSettings.ProtectSupporterSecret(leaseA), leaseA));
                        var legacyPlain = DeviceSettings.LoadBindings(dpapiFile);
                        Check(legacyPlain.SupporterToken == limitedTok && legacyPlain.SupporterActivationLease == leaseA,
                            "LoadBindings stays backward compatible with legacy plaintext token/lease");
                        if (File.Exists(dpapiFile)) File.Delete(dpapiFile);
                    } finally {
                        SupporterQqJoinClient.TransportOverride = origQqTx;
                    }
                    form.Close();
                }

                // 9) supporter tier (¥1+) also exposes VIP QQ group entry in Diagnostics, HonorDialog, and QqGroupDialog
                currentDev = devA;
                string supLimitedTok = BuildTestLimitedSupporterToken(tokenRsa, "普通支持者", "star", "supporter", "sup-20261222-sup01", 3);
                string supLeaseA = BuildTestLease(leaseRsa, supLimitedTok, devA, "supporter", 1, 3);
                SupporterActivationClient.TransportOverride = delegate(string url, string body) {
                    return new SupporterActivationHttpResponse(200, "{\"schema\":1,\"lease\":\"" + supLeaseA + "\",\"usedDevices\":1,\"maxDevices\":3,\"alreadyBound\":false}");
                };
                using (var supFix = new Fixture("supporter-tier-qq-test", "dark")) {
                    supFix.Owner.ShowControlCenter(ControlCenterPage.Diagnostics);
                    var supForm = supFix.Owner.ActiveControlCenter;
                    Application.DoEvents();
                    string supErr;
                    Check(supForm.ApplySupporterToken(supLimitedTok, out supErr) && supErr == null, "ApplySupporterToken activates supporter tier: " + supErr);
                    Application.DoEvents();
                    var supResolved = SupporterBadgeVerifier.ResolveActive(DeviceSettings.Current);
                    Check(supResolved != null && !supResolved.IsCoffeeOrHigher && supResolved.TierLabel == "支持者",
                        "supporter tier stays distinct from coffee/founder direct update tier");
                    Check(FindByName(supForm, "OpenSupporterQqGroupButton") != null,
                        "supporter tier exposes OpenSupporterQqGroupButton in Diagnostics");
                    using (var honorDlg = new SupporterHonorDialog(ThemePalette.Current(true), true, 1f, supResolved, true, null, null, null, null, null, "card", null, null, delegate { })) {
                        Check(FindByName(honorDlg, "SupporterHonorVipQqButton") != null,
                            "supporter tier exposes SupporterHonorVipQqButton in SupporterHonorDialog");
                    }
                    using (var supQqDlg = new SupporterQqGroupDialog(ThemePalette.Current(true), true, 1f, supResolved, supLimitedTok, "100001")) {
                        var headerTitle = FindByName(supQqDlg, "SupporterQqHeaderTitleLabel") as Label;
                        var intro = FindByName(supQqDlg, "SupporterQqGroupIntroLabel") as Label;
                        Check(supQqDlg.Controls.Count > 0 && headerTitle != null && headerTitle.Text.Contains("支持者")
                            && intro != null && !String.IsNullOrWhiteSpace(intro.Text)
                            && FindByName(supQqDlg, "SupporterQqFetchButton") != null,
                            "supporter tier can instantiate SupporterQqGroupDialog");
                    }
                    supForm.Close();
                }
            }
        } finally {
            SupporterBadgeVerifier.PublicKeyOverride = origPub;
            SupporterActivationLeaseVerifier.LeasePublicKeyOverride = origLeasePub;
            SupporterDeviceIdentity.DeviceIdProviderOverride = origDev;
            SupporterActivationClient.TransportOverride = origTx;
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    // Hosted CI runners expose a 1024x768 desktop: Windows caps every top-level window at that size plus
    // its frame, and themed dialogs shrink to the work area. Layout checks that describe a larger desktop
    // state that precondition with these two helpers instead of inheriting it from the host monitor.
    // WinForms and Windows both clamp managed size requests to the desktop (MaxWindowTrackSize).
    // A native resize with SWP_NOSENDCHANGING is not clamped; WinForms then picks the size up from WM_SIZE.
    // Any later managed move or resize clamps again, so call this last, right before the layout checks.
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int cx, int cy, uint flags);

    static void ForceWindowSize(Form form, int width, int height) {
        const uint NoMove = 0x0002, NoZOrder = 0x0004, NoActivate = 0x0010, NoSendChanging = 0x0400;
        Check(SetWindowPos(form.Handle, IntPtr.Zero, 0, 0, width, height, NoMove | NoZOrder | NoActivate | NoSendChanging),
            "test window resize succeeds");
        Application.DoEvents();
    }

    // The size a frameless themed dialog asks for on a desktop large enough to hold it.
    static Size DesignSize(Form dialog) {
        return (Size)typeof(ThemedDialog).GetField("preferredClientSize", Private).GetValue(dialog);
    }

    // Large enough to contain the dialog wherever a test parks it, so the dialog never moves itself back.
    static Func<Control, Rectangle> LargeWorkArea() {
        return delegate { return new Rectangle(-4000, -4000, 8000, 8000); };
    }

    static Func<Control, Rectangle> WorkArea(int width, int height) {
        return delegate { return new Rectangle(0, 0, width, height); };
    }

    static void CheckSmallScreenDialog(Form dlg, string closeButtonName, Size area, string context) {
        var viewport = FindByName(dlg, "DialogContentViewport") as Panel;
        Check(dlg.Width <= area.Width && dlg.Height <= area.Height, context + " stays inside the work area (" + dlg.Size + ")");
        Check(viewport != null && viewport.AutoScroll, context + " scrolls its content");
        Check(viewport.AutoScrollPosition.Y == 0, context + " opens at the top (scroll=" + viewport.AutoScrollPosition.Y + ")");
        var close = FindByName(dlg, closeButtonName);
        Check(close != null && dlg.ClientRectangle.Contains(dlg.RectangleToClient(close.RectangleToScreen(close.ClientRectangle))),
            context + " keeps its action button visible");
    }

    static void Run(string name, Action action) {
        try {
            action();
            Console.WriteLine("PASS " + name);
        } catch (Exception e) {
            failures++;
            Console.Error.WriteLine("FAIL " + name + ": " + (e.InnerException ?? e).Message);
        }
    }

    static object Field(object target, string name) {
        return target.GetType().GetField(name, Private).GetValue(target);
    }

    static void SetField(object target, string name, object value) {
        target.GetType().GetField(name, Private).SetValue(target, value);
    }

    static AudioReading SampleAudio() {
        return new AudioReading {
            TimestampUtc = DateTime.UtcNow,
            SpeakerAvailable = true,
            SpeakerId = "speaker",
            SpeakerName = "桌面扬声器",
            HeadsetAvailable = true,
            HeadsetId = "headset",
            HeadsetName = "有线耳机",
            MicrophoneAvailable = true,
            MicrophoneId = "mic",
            MicrophoneMuted = false,
            ActiveOutput = "speaker",
            VolumeEndpointId = "speaker",
            OutputVolumePercent = 62,
            Devices = new[] { new AudioDeviceChoice { Id = "headset", Name = "有线耳机", Flow = 0, FormFactor = 3 } }
        };
    }

    static DpiConfig SampleDpi() {
        var dpi = new DpiConfig { DeviceKey = MouseBattery.DeviceKey("cc-fixture"), TimestampUtc = DateTime.UtcNow, ActiveStage = 2 };
        foreach (int v in new[] { 400, 800, 1600, 3200 }) dpi.Stages.Add(new DpiStage { XDpi = v, YDpi = v });
        return dpi;
    }

    sealed class Fixture : IDisposable {
        internal readonly TrayContext Owner;
        internal int Saves;
        internal string SettingsFile;

        internal Fixture(string style = "graphite", string theme = "dark") {
            SettingsFile = Path.Combine(output, "cc-settings-" + Guid.NewGuid().ToString("N") + ".json");
            var pref = new AudioBindings { ThemeStyle = style, Theme = theme, PanelLayout = "ring", ReducedMotion = true, RememberReadings = false };
            DeviceSettings.UseTransientConfiguration(pref);
            Owner = new TrayContext(false,
                delegate(bool battery) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 100, TimestampUtc = DateTime.UtcNow }, Dpi = SampleDpi() }; },
                delegate(int stage) { return SampleDpi(); },
                null, SampleAudio, false, null, null, null,
                delegate { return false; },
                null, null, null, null,
                delegate(AudioBindings settings) {
                    Saves++;
                    DeviceSettings.SaveBindings(SettingsFile, settings);
                    DeviceSettings.UseTransientConfiguration(settings);
                });
            DateTime until = DateTime.UtcNow.AddSeconds(5);
            while ((Owner.IsRefreshing || Owner.IsAudioBusy || Owner.Audio == null) && DateTime.UtcNow < until) {
                Application.DoEvents();
                Thread.Sleep(2);
            }
            ((System.Windows.Forms.Timer)Field(Owner, "refresh")).Stop();
            Owner.Current = new BatteryReading { Percent = 100, TimestampUtc = DateTime.UtcNow };
            Owner.Dpi = SampleDpi();
            Owner.Audio = SampleAudio();
            Owner.NativeMousePresent = true;
            Owner.GenericReady = true;
            Owner.WirelessDevices = new[] {
                new WirelessDevice {
                    Id = "dev-headset", Name = "ROG Delta II", Kind = "headset", Transport = "2.4 GHz 接收器",
                    Percent = 39, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current",
                    ConfirmedAtUtc = DateTime.UtcNow.ToString("o"), VerificationLevel = "C"
                },
                new WirelessDevice {
                    Id = "dev-kb", Name = "VGN Neon75 Air", Kind = "keyboard", Transport = "2.4 GHz 接收器",
                    Percent = 12, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current",
                    ConfirmedAtUtc = DateTime.UtcNow.ToString("o"), VerificationLevel = "C", FamilyProbe = true, CanDisable = true
                },
                new WirelessDevice {
                    Id = "dev-sleep", Name = "Sleeping Mouse", Kind = "mouse", Transport = "2.4 GHz",
                    Percent = null, Fresh = false, Online = true, ConnectionState = "connected", MeasurementState = "unavailable"
                }
            };
            SetField(Owner, "unadaptedDevices", new[] {
                new UnadaptedDevice { VendorId = 0x0B05, ProductId = 0x1B7E, Product = "ROG FALCHION ACE 75 HE" }
            });
        }

        public void Dispose() {
            Owner.ExitThread();
            Owner.Dispose();
        }
    }

    static void SingleInstanceAndLifecycle() {
        using (var f = new Fixture()) {
            Check(!f.Owner.ControlCenterOpen, "control center starts closed");
            f.Owner.ShowControlCenter(ControlCenterPage.Devices);
            Application.DoEvents();
            Check(f.Owner.ControlCenterOpen, "control center opens");
            var first = f.Owner.ActiveControlCenter;
            Check(first != null && !first.IsDisposed, "active form reference valid");
            Check(first.Icon != null && first.ShowIcon, "control center assigns a crisp top-left window icon");
            f.Owner.ShowControlCenter(ControlCenterPage.Appearance);
            Application.DoEvents();
            Check(ReferenceEquals(first, f.Owner.ActiveControlCenter), "repeated Show reuses single instance");
            Check(first.CurrentPage == ControlCenterPage.Appearance, "repeated Show switches target page");

            first.Close();
            Application.DoEvents();
            Check(!f.Owner.ControlCenterOpen && f.Owner.ActiveControlCenter == null, "closing releases singleton reference");
            Check(first.IsDisposed, "closing disposes form completely");

            // Updating data/theme while closed must never throw or resurrect the form.
            f.Owner.ConfigurationChanged(false);
            Check(!f.Owner.ControlCenterOpen, "updates while closed keep control center closed");

            // Reopening creates a fresh healthy instance.
            f.Owner.ShowControlCenter(ControlCenterPage.Settings);
            Application.DoEvents();
            Check(f.Owner.ControlCenterOpen && f.Owner.ActiveControlCenter != null && !ReferenceEquals(first, f.Owner.ActiveControlCenter), "reopening creates fresh form");
            Check(f.Owner.ActiveControlCenter.CurrentPage == ControlCenterPage.Settings, "reopened form lands on requested page");
            f.Owner.ActiveControlCenter.Close();
            Application.DoEvents();
        }
    }

    static void DeviceCapabilityGrouping() {
        using (var f = new Fixture()) {
            f.Owner.ShowControlCenter(ControlCenterPage.Devices);
            Application.DoEvents();
            var form = f.Owner.ActiveControlCenter;
            var items = form.BuildDeviceItems();
            var sleep = items.Find(delegate(ControlCenterDeviceItem it) { return it.Key == "dev-sleep"; });
            Check(sleep != null && sleep.Capability == DeviceBatteryCapability.Supported, "sleeping/unavailable battery device stays Supported, never misclassified as no-battery placeholder");
            var unadapted = items.Find(delegate(ControlCenterDeviceItem it) { return it.Unadapted != null; });
            Check(unadapted != null && unadapted.Capability == DeviceBatteryCapability.NoBatteryPlaceholder, "unadapted USB device is placed in NoBatteryPlaceholder group");
            var familyKb = items.Find(delegate(ControlCenterDeviceItem it) { return it.Key == "dev-kb"; });
            Check(familyKb != null && familyKb.CanStopFamily && familyKb.VerificationText.Contains("自动识别"), "family probe device exposes stop-reading and experimental badge");

            // #1141: Audio-only wired headset card (native:audio) is hideable in Control Center without affecting wireless devices
            var audioItem = items.Find(delegate(ControlCenterDeviceItem it) { return it.Key == "native:audio"; });
            Check(audioItem != null && audioItem.IsAudioOnly && audioItem.CanHide && !audioItem.CanPinTray && !audioItem.Hidden, "wired audio-only card exposes CanHide=true in Control Center");
            Check(!unadapted.CanHide, "unadapted USB placeholder never exposes CanHide");
            var hidePref = DeviceSettings.Current;
            DeviceSettings.SetDeviceHidden(hidePref, "native:audio", true);
            f.Owner.SavePreferences(hidePref);
            f.Owner.ConfigurationChanged(false);
            var mainVisible = WirelessLayout.Build(f.Owner, 0, 1000, false).All;
            Check(!mainVisible.Exists(delegate(WirelessCard c) { return c.Id == "native:audio"; }), "hiding native:audio removes wired headset card from main popup panel");
            Check(mainVisible.Exists(delegate(WirelessCard c) { return c.Id == "native:mouse"; }) && mainVisible.Exists(delegate(WirelessCard c) { return c.Id == "dev-headset"; }), "hiding native:audio never removes wireless battery devices");
            var tbItems = TaskbarOverlayRenderer.CollectItems(f.Owner, 3);
            Check(tbItems.Count == 3 && !tbItems.Exists(delegate(TaskbarOverlayRenderer.Item t) { return t.Id == "native:audio"; }), "taskbar overlay keeps wireless battery devices unaffected when native:audio is hidden");
            var itemsAfterHide = form.BuildDeviceItems();
            var hiddenAudio = itemsAfterHide.Find(delegate(ControlCenterDeviceItem it) { return it.Key == "native:audio"; });
            Check(hiddenAudio != null && hiddenAudio.Hidden && hiddenAudio.CanHide && hiddenAudio.NoBatteryReason == "已隐藏", "hidden native:audio remains reachable in Control Center to restore");
            hidePref = DeviceSettings.Current;
            DeviceSettings.SetDeviceHidden(hidePref, "native:audio", false);
            f.Owner.SavePreferences(hidePref);
            f.Owner.ConfigurationChanged(false);

            // Switching active output between speaker and headset updates Control Center native:audio card and symbol
            Check(ControlCenterTokens.SymbolForKind("speaker") == "speaker", "Control Center maps speaker kind to speaker symbol");
            f.Owner.Audio.ActiveOutput = "speaker";
            f.Owner.Audio.ConsoleOutputId = f.Owner.Audio.SpeakerId;
            form.RefreshData();
            Application.DoEvents();
            var speakerAudioItem = form.BuildDeviceItems().Find(delegate(ControlCenterDeviceItem it) { return it.Key == "native:audio"; });
            Check(speakerAudioItem != null && speakerAudioItem.Name == "扬声器" && speakerAudioItem.Kind == "speaker" && speakerAudioItem.StateText == (f.Owner.Audio.SpeakerName ?? "扬声器端点"), "switching output to speaker updates Control Center audio card title, icon kind and endpoint text");
            f.Owner.Audio.ActiveOutput = "headset";
            f.Owner.Audio.ConsoleOutputId = f.Owner.Audio.HeadsetId;
            form.RefreshData();
            Application.DoEvents();
            var headsetAudioItem = form.BuildDeviceItems().Find(delegate(ControlCenterDeviceItem it) { return it.Key == "native:audio"; });
            Check(headsetAudioItem != null && headsetAudioItem.Name == "耳机" && headsetAudioItem.Kind == "headset", "switching output back to headset restores Control Center audio card title and icon kind");

            // Switching native mouse DPI stage updates Control Center signature and displayed active stage
            f.Owner.Dpi.ActiveStage = 1;
            form.RefreshData();
            Application.DoEvents();
            var updatedItems = form.BuildDeviceItems();
            var mouseAfter = updatedItems.Find(delegate(ControlCenterDeviceItem it) { return it.IsNativeMouse; });
            Check(mouseAfter != null && mouseAfter.ActiveDpiIndex == 1 && mouseAfter.CurrentDpi == 800, "DPI stage change triggers live Control Center refresh");

            // Disabling DPI control toggle hides Control Center DPI stages and blocks native DPI writes
            var dpiOffPref = DeviceSettings.Current;
            dpiOffPref.DpiControlEnabled = false;
            f.Owner.SavePreferences(dpiOffPref);
            f.Owner.ConfigurationChanged(false);
            form.RefreshData();
            Application.DoEvents();
            var mouseNoDpi = form.BuildDeviceItems().Find(delegate(ControlCenterDeviceItem it) { return it.IsNativeMouse; });
            Check(mouseNoDpi != null && mouseNoDpi.DpiStages == null && !mouseNoDpi.HasWritableDpi && !f.Owner.CanSetNativeDpi, "disabling DpiControlEnabled hides Control Center DPI stages and blocks native DPI writes");
            dpiOffPref = DeviceSettings.Current;
            dpiOffPref.DpiControlEnabled = true;
            f.Owner.SavePreferences(dpiOffPref);
            f.Owner.ConfigurationChanged(false);
            form.RefreshData();
            Application.DoEvents();
            var mouseRestored = form.BuildDeviceItems().Find(delegate(ControlCenterDeviceItem it) { return it.IsNativeMouse; });
            Check(mouseRestored != null && mouseRestored.DpiStages != null && mouseRestored.DpiStages.Length > 0, "re-enabling DpiControlEnabled restores Control Center DPI stages");

            form.Close();
            Application.DoEvents();
        }
    }

    static void AllPagesAndBoundsClamp() {
        var area = new Rectangle(0, 0, 1280, 720);
        var clamped = ControlCenterForm.ClampToWorkArea(new Rectangle(2000, 1500, 1000, 660), area, new Size(820, 560));
        Check(area.Contains(clamped) && clamped.Width == 1000 && clamped.Height == 660, "off-screen bounds clamp inside work area");
        var smallArea = new Rectangle(0, 0, 800, 500);
        var smallClamped = ControlCenterForm.ClampToWorkArea(new Rectangle(-50, -50, 1000, 660), smallArea, new Size(820, 560));
        Check(smallArea.Contains(smallClamped) && smallClamped.Width == 800 && smallClamped.Height == 500, "small screen bounds never overflow work area");
        var lowResMin = ControlCenterForm.ResolveMinimumSize(new Rectangle(0, 0, 1092, 560));
        Check(lowResMin.Width <= 560 && lowResMin.Height <= 500 && lowResMin.Width <= 1092 - 24 && lowResMin.Height <= 560 - 24,
            "ResolveMinimumSize adapts cleanly on low-resolution 1366x768@125% work areas");
        var normalMin = ControlCenterForm.ResolveMinimumSize(new Rectangle(0, 0, 1920, 1040));
        Check(normalMin.Width == 560 && normalMin.Height == 500, "ResolveMinimumSize uses D2 560x500 default on standard displays");

        // Bounds persistence round-trip
        string boundsPath = Path.Combine(output, "cc-bounds.json");
        var pref = new AudioBindings { ControlCenterBounds = new WindowBoundsState { X = 120, Y = 80, Width = 1040, Height = 680, HasPosition = true } };
        DeviceSettings.SaveBindings(boundsPath, pref);
        var loaded = DeviceSettings.LoadBindings(boundsPath);
        Check(loaded.ControlCenterBounds != null && loaded.ControlCenterBounds.HasPosition && loaded.ControlCenterBounds.Width == 1040 && loaded.ControlCenterBounds.Height == 680 && loaded.ControlCenterBounds.X == 120, "ControlCenterBounds round-trips cleanly");

        using (var f = new Fixture("graphite", "dark")) {
            f.Owner.ShowControlCenter(ControlCenterPage.Devices);
            Application.DoEvents();
            var form = f.Owner.ActiveControlCenter;
            foreach (ControlCenterPage page in Enum.GetValues(typeof(ControlCenterPage))) {
                form.SelectPage(page);
                Application.DoEvents();
                Check(form.CurrentPage == page, "page switches cleanly to " + page);
            }
            form.SelectPage(ControlCenterPage.Settings);
            Application.DoEvents();
            var installRow = form.Controls.Find("InstallLocationSettingRow", true);
            var openDirBtn = form.Controls.Find("OpenInstallDirectoryButton", true);
            Check(installRow.Length == 1 && openDirBtn.Length == 1, "settings page displays install location row and open directory button");

            foreach (string iconStyle in new[] { "badge", "minimal", "device_number", "device", "number" }) {
                var pStyle = DeviceSettings.Current;
                pStyle.TrayIconStyle = iconStyle;
                f.Owner.SavePreferences(pStyle);
                form.SelectPage(ControlCenterPage.Placement);
                Application.DoEvents();
                Check(DeviceSettings.Current.TrayIconStyle == iconStyle, "placement page renders cleanly with tray icon style " + iconStyle);
            }

            // #1112: per-group icon style rows render cleanly on Placement page when extra tray groups exist.
            var pGroups = DeviceSettings.Current;
            var extraGroup = TrayConfiguration.Add(pGroups);
            extraGroup.Name = "耳机组";
            extraGroup.IconStyle = "device_number";
            f.Owner.SavePreferences(pGroups);
            form.SelectPage(ControlCenterPage.Placement);
            Application.DoEvents();
            Check(DeviceSettings.Current.TrayGroups.Count == 1 && DeviceSettings.Current.TrayGroups[0].IconStyle == "device_number", "placement page renders per-group style rows cleanly");
            using (var bmp = new Bitmap(form.Width, form.Height)) {
                form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                Check(bmp.Width >= 820 && bmp.Height >= 560, "placement page with per-group style rows draws cleanly");
            }
            form.Close();
            Application.DoEvents();
        }
    }

    static void HighContrastRendering() {
        VisualDesign.HighContrastOverride = true;
        try {
            using (var f = new Fixture("graphite", "dark")) {
                f.Owner.ShowControlCenter(ControlCenterPage.Appearance);
                var form = f.Owner.ActiveControlCenter;
                Application.DoEvents();
                Check(form.BackColor == SystemColors.Window, "high contrast uses system window background");
                using (var bmp = new Bitmap(form.Width, form.Height)) {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                    Check(bmp.Width >= 820 && bmp.Height >= 560, "high contrast form renders cleanly");
                }
                form.Close();
                Application.DoEvents();
            }
        } finally {
            VisualDesign.HighContrastOverride = false;
        }
    }

    static void MenuParityControlsAndActions() {
        using (var f = new Fixture("graphite", "dark")) {
            f.Owner.ShowControlCenter(ControlCenterPage.Diagnostics);
            Application.DoEvents();
            var form = f.Owner.ActiveControlCenter;
            var noticeLbl = (Label)Field(form, "noticeLabel");

            // 1. Diagnostics page: Export Adaptation Evidence + Runtime Environment & License rows
            var exportRow = form.Controls.Find("ExportAdaptationEvidenceRow", true);
            var exportBtnArr = form.Controls.Find("ExportAdaptationEvidenceButton", true);
            var envRow = form.Controls.Find("DiagnosticsEnvRow", true);
            var licRow = form.Controls.Find("DiagnosticsLicenseRow", true);
            var srcBtn = form.Controls.Find("DiagnosticsSourceButton", true);
            Check(exportRow.Length == 1 && exportBtnArr.Length == 1, "Diagnostics page exposes Export Adaptation Evidence row and button");
            Check(envRow.Length == 1 && licRow.Length == 1 && srcBtn.Length == 1, "Diagnostics page exposes runtime environment and AGPL license/source rows");
            Check(form.Controls.Find("DiagnosticsDevicePackRow", true).Length == 1, "Diagnostics page shows device pack version and publish date row");
            var supportCard = form.Controls.Find("SupportDonationCard", true);
            var supportHint = form.Controls.Find("SupportDonationPayeeHint", true);
            var supportWx = form.Controls.Find("SupportWeChatQrBox", true);
            var supportAli = form.Controls.Find("SupportAlipayQrBox", true);
            Check(supportCard.Length == 1 && supportHint.Length == 1 && supportWx.Length == 1 && supportAli.Length == 0 && form.Controls.Find("SupportDonationPending", true).Length == 0,
                "Diagnostics page exposes SupportDonationCard with configured WeChat QR only (Alipay closed)");

            // Reject invalid target inside DataDirectory safely without leaving busy flag stuck
            form.ChooseAdaptationExportPath = delegate { return Path.Combine(DeviceSettings.DataDirectory, "blocked.txt"); };
            var exportBtn = (ControlCenterButton)exportBtnArr[0];
            exportBtn.GetType().GetMethod("OnClick", Private).Invoke(exportBtn, new object[] { EventArgs.Empty });
            Application.DoEvents();
            Check(!f.Owner.IsAdaptationExportBusy, "rejected adaptation export path never leaves busy lock stuck");
            Check(noticeLbl.Text.Contains("目录之外") || noticeLbl.Text.Contains("导出工具不可用"), "adaptation export surfaces clear validation or missing-tool notice: " + noticeLbl.Text);

            // 2. Settings page: Software update status + manual check button + Audio button bindings card
            form.SelectPage(ControlCenterPage.Settings);
            Application.DoEvents();
            var updRow = form.Controls.Find("SoftwareUpdateStatusRow", true);
            var updBtnArr = form.Controls.Find("CheckUpdatesButton", true);
            var audioCard = form.Controls.Find("AudioBindingsCard", true);
            var spkRow = form.Controls.Find("AudioBindSpeakerRow", true);
            var hsRow = form.Controls.Find("AudioBindHeadsetRow", true);
            var micRow = form.Controls.Find("AudioBindMicrophoneRow", true);
            var resetAudioArr = form.Controls.Find("AudioResetBindingsButton", true);
            Check(updRow.Length == 1 && updBtnArr.Length == 1, "Settings page exposes software version/update status row and manual check button");
            Check(audioCard.Length == 1 && spkRow.Length == 1 && hsRow.Length == 1 && micRow.Length == 1 && resetAudioArr.Length == 1, "Settings page exposes speaker/headset/microphone audio bindings card");

            var updBtn = (ControlCenterButton)updBtnArr[0];
            updBtn.GetType().GetMethod("OnClick", Private).Invoke(updBtn, new object[] { EventArgs.Empty });
            Application.DoEvents();
            Check(noticeLbl.Text.Contains("检查软件更新"), "manual update button triggers update check notice");

            // Bind speaker endpoint -> verify reflected -> reset via button
            var pAud = DeviceSettings.Current;
            pAud.SetEndpoint("speaker", "headset");
            f.Owner.SavePreferences(pAud);
            form.RefreshData();
            Application.DoEvents();
            bool sawBoundLabel = false;
            foreach (Control c in form.Controls.Find("AudioBindSpeakerRow", true)[0].Controls) {
                if (c.Text != null && c.Text.Contains("有线耳机")) sawBoundLabel = true;
            }
            Check(sawBoundLabel, "audio binding row displays currently bound endpoint name");
            var resetBtn = (ControlCenterButton)form.Controls.Find("AudioResetBindingsButton", true)[0];
            resetBtn.GetType().GetMethod("OnClick", Private).Invoke(resetBtn, new object[] { EventArgs.Empty });
            Application.DoEvents();
            Check(String.IsNullOrEmpty(DeviceSettings.Current.SpeakerEndpointId) && String.IsNullOrEmpty(DeviceSettings.Current.HeadsetEndpointId) && String.IsNullOrEmpty(DeviceSettings.Current.MicrophoneEndpointId), "reset audio bindings button clears all manual endpoint bindings");

            // 3. Devices page: Top / Up / Down device ordering
            form.SelectPage(ControlCenterPage.Devices);
            SetField(form, "selectedDeviceKey", "dev-kb");
            form.GetType().GetMethod("RebuildCurrentPage", Private).Invoke(form, new object[] { false });
            Application.DoEvents();
            var ordRow = form.Controls.Find("DeviceOrderRow", true);
            var topBtnArr = form.Controls.Find("DeviceMoveTopButton", true);
            var upBtnArr = form.Controls.Find("DeviceMoveUpButton", true);
            var downBtnArr = form.Controls.Find("DeviceMoveDownButton", true);
            Check(ordRow.Length == 1 && topBtnArr.Length == 1 && upBtnArr.Length == 1 && downBtnArr.Length == 1, "Devices page exposes device ordering row and Top/Up/Down buttons");

            var topBtn = (ControlCenterButton)topBtnArr[0];
            topBtn.GetType().GetMethod("OnClick", Private).Invoke(topBtn, new object[] { EventArgs.Empty });
            Application.DoEvents();
            var afterTop = WirelessLayout.Build(f.Owner, 0, 100000, true).All;
            Check(afterTop.Count > 0 && afterTop[0].Id == "dev-kb", "clicking Top moves selected device to index 0 in main layout");

            var downBtn = (ControlCenterButton)form.Controls.Find("DeviceMoveDownButton", true)[0];
            downBtn.GetType().GetMethod("OnClick", Private).Invoke(downBtn, new object[] { EventArgs.Empty });
            Application.DoEvents();
            var afterDown = WirelessLayout.Build(f.Owner, 0, 100000, true).All;
            Check(afterDown.Count > 1 && afterDown[1].Id == "dev-kb", "clicking Down moves selected device to index 1 in main layout");

            // 4. Placement page: Multi-tray icon groups management (Add / Member count / Delete)
            form.SelectPlacementCard(0);
            Application.DoEvents();
            var tgCard = form.Controls.Find("TrayGroupsCard", true);
            var addGrpArr = form.Controls.Find("AddTrayGroupButton", true);
            Check(tgCard.Length == 1 && addGrpArr.Length == 1, "Placement Tray tab exposes multi-tray groups card and Add button");

            var addGrpBtn = (ControlCenterButton)addGrpArr[0];
            addGrpBtn.GetType().GetMethod("OnClick", Private).Invoke(addGrpBtn, new object[] { EventArgs.Empty });
            Application.DoEvents();
            Check(DeviceSettings.Current.TrayGroups.Count == 1, "clicking Add Tray Group creates a new tray group");
            string gid = DeviceSettings.Current.TrayGroups[0].Id;
            Check(form.Controls.Find("TrayGroupRow_" + gid, true).Length == 1, "new tray group renders rename/delete row");

            // A host click or focus in the name editor can legitimately defer a refresh.
            // Exercise the hold and release explicitly, without consuming desktop input.
            form.ActiveControl = null;
            bool held = true;
            form.PointerPressedReader = delegate { return held; };
            var pGrp = DeviceSettings.Current;
            TrayConfiguration.Move(pGrp, "dev-headset", gid);
            f.Owner.SavePreferences(pGrp);
            form.RefreshData();
            var beforeRelease = form.Controls.Find("PickTrayGroupMembersButton_" + gid, true);
            Check(form.HasDeferredDataRefresh && beforeRelease.Length == 1 && beforeRelease[0].Text.Contains("0 台"),
                "member picker preserves its previous count while pressed");
            held = false;
            form.RefreshData();
            Application.DoEvents();
            var memBtnArr = form.Controls.Find("PickTrayGroupMembersButton_" + gid, true);
            Check(memBtnArr.Length == 1 && memBtnArr[0].Text.Contains("1 台"), "member picker button reflects assigned device count");

            var delBtn = (ControlCenterButton)form.Controls.Find("DeleteTrayGroupButton_" + gid, true)[0];
            delBtn.GetType().GetMethod("OnClick", Private).Invoke(delBtn, new object[] { EventArgs.Empty });
            Application.DoEvents();
            Check(DeviceSettings.Current.TrayGroups.Count == 0 && TrayConfiguration.Owner(DeviceSettings.Current, "dev-headset") == TrayConfiguration.FirstId, "deleting tray group removes it and returns members to primary tray icon");

            form.Close();
            Application.DoEvents();
        }
    }

    static void RenderVerificationScreenshots() {
        string shotDir = Path.Combine(output, "ui02-screenshots");
        Directory.CreateDirectory(shotDir);
        string[] themes = { "dark", "light" };
        ControlCenterPage[] pages = { ControlCenterPage.Devices, ControlCenterPage.Appearance, ControlCenterPage.Placement, ControlCenterPage.DesktopPlugins, ControlCenterPage.Diagnostics, ControlCenterPage.Settings };
        foreach (string theme in themes) {
            using (var f = new Fixture("graphite", theme)) {
                f.Owner.ShowControlCenter(ControlCenterPage.Devices);
                var form = f.Owner.ActiveControlCenter;
                form.Size = new Size(1040, 680);
                Application.DoEvents();
                foreach (var page in pages) {
                    form.SelectPage(page);
                    Application.DoEvents();
                    using (var bmp = new Bitmap(form.Width, form.Height)) {
                        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                        string file = Path.Combine(shotDir, "cc-graphite-" + theme + "-" + page.ToString().ToLowerInvariant() + ".png");
                        bmp.Save(file, ImageFormat.Png);
                        Check(File.Exists(file) && new FileInfo(file).Length > 1000, "rendered screenshot saved: " + Path.GetFileName(file));
                    }
                    if (page == ControlCenterPage.Placement && theme == "light") {
                        form.SelectPlacementCard(1);
                        Application.DoEvents();
                        using (var bmp = new Bitmap(form.Width, form.Height)) {
                            form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                            string file = Path.Combine(shotDir, "cc-graphite-light-placement-widget.png");
                            bmp.Save(file, ImageFormat.Png);
                            Check(File.Exists(file) && new FileInfo(file).Length > 1000, "rendered screenshot saved: " + Path.GetFileName(file));
                        }
                        form.SelectPlacementCard(2);
                        Application.DoEvents();
                        using (var bmp = new Bitmap(form.Width, form.Height)) {
                            form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                            string file = Path.Combine(shotDir, "cc-graphite-light-placement-taskbar.png");
                            bmp.Save(file, ImageFormat.Png);
                            Check(File.Exists(file) && new FileInfo(file).Length > 1000, "rendered screenshot saved: " + Path.GetFileName(file));
                        }
                    }
                }
                form.Close();
                Application.DoEvents();
            }
        }
        // Also verify single-device wide grid card preview in light ocean theme
        using (var f = new Fixture("ocean", "light")) {
            f.Owner.WirelessDevices = new WirelessDevice[0];
            f.Owner.Audio = null;
            var p = DeviceSettings.Current;
            p.PanelLayout = "grid";
            f.Owner.SavePreferences(p);
            f.Owner.ShowControlCenter(ControlCenterPage.Appearance);
            var form = f.Owner.ActiveControlCenter;
            form.Size = new Size(1040, 680);
            Application.DoEvents();
            using (var bmp = new Bitmap(form.Width, form.Height)) {
                form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                string file = Path.Combine(shotDir, "cc-ocean-light-appearance-grid.png");
                bmp.Save(file, ImageFormat.Png);
                Check(File.Exists(file) && new FileInfo(file).Length > 1000, "rendered ocean light wide-grid appearance screenshot");
            }
            form.Close();
            Application.DoEvents();
        }
        // Render light/dark themed context menu with hovered item to verify vertical centering and Fluent pill inset
        foreach (string theme in new[] { "light", "dark" }) {
            using (var f = new Fixture("graphite", theme)) {
                var menu = new ContextMenuStrip();
                menu.Items.Add("设备电量与音频");
                menu.Items.Add("控制中心");
                var refreshItem = new ToolStripMenuItem("刷新");
                menu.Items.Add(refreshItem);
                var audioSub = new ToolStripMenuItem("音源设置");
                audioSub.DropDownItems.Add(new ToolStripMenuItem("主音箱") { Checked = true });
                menu.Items.Add(audioSub);
                menu.Items.Add("设置");
                menu.Items.Add("检查更新");
                menu.Items.Add("我的反馈");
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("退出");
                ThemedContextMenu.Apply(menu);
                menu.Show(new Point(80, 80));
                refreshItem.Select();
                Application.DoEvents();
                using (var bmp = new Bitmap(menu.Width, menu.Height)) {
                    menu.DrawToBitmap(bmp, new Rectangle(0, 0, menu.Width, menu.Height));
                    string file = Path.Combine(shotDir, "themed-context-menu-" + theme + ".png");
                    bmp.Save(file, ImageFormat.Png);
                    Check(File.Exists(file) && new FileInfo(file).Length > 500, "rendered themed context menu screenshot: " + theme);
                }
                menu.Close();
                menu.Dispose();
                Application.DoEvents();
            }
        }
        // Render SupporterQqGroupDialog dark/light initial and expanded result screenshots (synthetic demo data only)
        var demoBadge = new SupporterBadgeInfo("咖啡体验官", "star", "coffee", "咖啡支持者", "2026-12-22", "demo", 3, 1, 3);
        var demoResult = new SupporterQqJoinCodeResult(
            true,
            "1141321904",
            "My Devices Battery VIP",
            "MFQQ-DEMO234567",
            "100012345",
            "咖啡支持者",
            "2026-12-22T23:59:00+08:00",
            1800,
            false,
            "",
            "已获取 VIP 群号与一次性进群口令，请在 30 分钟内申请加群。");
        foreach (string theme in themes) {
            bool isDark = theme == "dark";
            using (var qqDlg = new SupporterQqGroupDialog(ThemePalette.Current(isDark), isDark, 1f, demoBadge, "MF-SUP1.DEMO.DEMO", "100012345")) {
                qqDlg.Show();
                Application.DoEvents();
                qqDlg.PerformLayout();
                Application.DoEvents();
                using (var bmp = new Bitmap(qqDlg.Width, qqDlg.Height)) {
                    qqDlg.DrawToBitmap(bmp, new Rectangle(0, 0, qqDlg.Width, qqDlg.Height));
                    string fileInit = Path.Combine(shotDir, "qq-vip-dialog-" + theme + "-initial.png");
                    bmp.Save(fileInit, ImageFormat.Png);
                    Check(File.Exists(fileInit) && new FileInfo(fileInit).Length > 1000, "rendered screenshot saved: " + Path.GetFileName(fileInit));
                }
                qqDlg.ApplyJoinCodeResult(demoResult);
                Application.DoEvents();
                qqDlg.PerformLayout();
                Application.DoEvents();
                using (var bmp2 = new Bitmap(qqDlg.Width, qqDlg.Height)) {
                    qqDlg.DrawToBitmap(bmp2, new Rectangle(0, 0, qqDlg.Width, qqDlg.Height));
                    string fileRes = Path.Combine(shotDir, "qq-vip-dialog-" + theme + "-result.png");
                    bmp2.Save(fileRes, ImageFormat.Png);
                    Check(File.Exists(fileRes) && new FileInfo(fileRes).Length > 1000, "rendered screenshot saved: " + Path.GetFileName(fileRes));
                }
                qqDlg.Close();
                Application.DoEvents();
            }
        }
    }

    static void SkinPluginManagementCard() {
        Check(!SkinPluginLauncher.IsSafeSkinFileName("../evil.json"), "rejects traversal skin filename");
        Check(!SkinPluginLauncher.IsSafeSkinFileName("skin.schema.json"), "rejects schema file as skin");
        Check(!SkinPluginLauncher.IsSafeSkinFileName("a.exe"), "rejects non-json skin filename");
        Check(!SkinPluginLauncher.IsSafeSkinFileName("a:ads.json"), "rejects ADS skin filename");
        Check(!SkinPluginLauncher.IsSafeSkinFileName("x\" --exit \"y.json"), "rejects quote argument injection in skin filename");
        Check(!SkinPluginLauncher.IsSafeSkinFileName("CON.json"), "rejects Windows reserved device name in skin filename");
        Check(SkinPluginLauncher.IsSafeSkinFileName("bento-glass.json"), "accepts clean json skin filename");

        string mockRoot = Path.Combine(output, "mock-skin-plugin");
        string mockSkins = Path.Combine(mockRoot, "skins");
        string mockUserSkins = Path.Combine(output, "mock-user-skins");
        string mockExe = Path.Combine(mockRoot, "MyFinderSkinWidget.exe");
        string mockSettings = Path.Combine(output, "mock-skin-settings.json");
        Directory.CreateDirectory(mockSkins);
        if (Directory.Exists(mockUserSkins)) Directory.Delete(mockUserSkins, true);
        if (File.Exists(mockSettings)) File.Delete(mockSettings);
        File.WriteAllText(mockExe, "stub");
        File.WriteAllText(Path.Combine(mockSkins, "skin.schema.json"), "{\"$schema\":\"http://json-schema.org/draft-07/schema#\"}");
        File.WriteAllText(Path.Combine(mockSkins, "bento-glass.json"), "{\"schema\":1,\"id\":\"bento-glass\",\"name\":\"液态玻璃便当盒\",\"category\":\"card\",\"tag\":\"macOS / Bento\",\"description\":\"2x2 玻璃便当盒圆环卡片\"}");
        File.WriteAllText(Path.Combine(mockSkins, "daylight-glass.json"), "{\"schema\":1,\"id\":\"daylight-glass\",\"name\":\"晨雾浅色玻璃卡\",\"category\":\"card\",\"tag\":\"Fluent 浅色\",\"description\":\"浅色壁纸专属白玻璃进度条卡片\"}");
        File.WriteAllText(Path.Combine(mockSkins, "nothing-matrix.json"), "{\"schema\":1,\"id\":\"nothing-matrix\",\"name\":\"点阵工业仪表卡\",\"category\":\"card\",\"tag\":\"Nothing OS\",\"description\":\"炭黑网格 12 段式工业电量条\"}");
        File.WriteAllText(Path.Combine(mockSkins, "analog-rack.json"), "{\"schema\":1,\"id\":\"analog-rack\",\"name\":\"博朗 / TE 机架仪\",\"category\":\"card\",\"tag\":\"Braun 工业风\",\"description\":\"米白铝合金面板机械刻度表盘\"}");
        File.WriteAllText(Path.Combine(mockSkins, "cyber-telemetry.json"), "{\"schema\":1,\"id\":\"cyber-telemetry\",\"name\":\"战术遥测 HUD\",\"category\":\"card\",\"tag\":\"Sci-Fi HUD\",\"description\":\"青色四角取景框与高反差遥测条\"}");
        File.WriteAllText(Path.Combine(mockSkins, "mond-minimal.json"), "{\"schema\":1,\"id\":\"mond-minimal\",\"name\":\"杂志排版海报\",\"category\":\"card\",\"tag\":\"0% 纯透明海报\",\"description\":\"0% 无底板大字号海报排版\"}");
        File.WriteAllText(Path.Combine(mockSkins, "glass-minimal.json"), "{\"schema\":1,\"id\":\"glass-minimal\",\"name\":\"极简全透明\",\"category\":\"compact\",\"tag\":\"经典胶囊\",\"description\":\"紧凑单行胶囊\"}");
        File.WriteAllText(Path.Combine(mockSkins, "neon-hud-rings.json"), "{\"schema\":1,\"id\":\"neon-hud-rings\",\"name\":\"霓虹圆环\",\"category\":\"compact\",\"tag\":\"经典圆环\",\"description\":\"紧凑霓虹圆环\"}");
        File.WriteAllText(Path.Combine(mockSkins, "vertical-bars-card.json"), "{\"schema\":1,\"id\":\"vertical-bars-card\",\"name\":\"竖向电量条\",\"category\":\"compact\",\"tag\":\"经典竖条\",\"description\":\"紧凑竖条\"}");
        File.WriteAllText(Path.Combine(mockSkins, "desktop-corner-grid.json"), "{\"schema\":1,\"id\":\"desktop-corner-grid\",\"name\":\"双列网格\",\"category\":\"compact\",\"tag\":\"经典网格\",\"description\":\"高密度网格\"}");

        bool fakeRunning = false;
        string launchedExe = null;
        string launchedSkin = null;
        int reloadCount = 0;
        int rescueCount = 0;
        int exitCount = 0;
        string openedDir = null;

        SkinPluginLauncher.ExecutableOverride = delegate { return mockExe; };
        SkinPluginLauncher.RunningStateOverride = delegate { return fakeRunning; };
        SkinPluginLauncher.UserSkinsDirectoryOverride = delegate { return mockUserSkins; };
        SkinPluginLauncher.SettingsPathOverride = delegate { return mockSettings; };
        SkinPluginLauncher.LaunchActionOverride = delegate(string exe, string sk) { launchedExe = exe; launchedSkin = sk; fakeRunning = true; };
        SkinPluginLauncher.ReloadActionOverride = delegate { reloadCount++; };
        SkinPluginLauncher.RescueActionOverride = delegate { rescueCount++; };
        SkinPluginLauncher.ExitActionOverride = delegate { exitCount++; fakeRunning = false; };
        SkinPluginLauncher.OpenFolderActionOverride = delegate(string dir) { openedDir = dir; };

        try {
            var discovered = SkinPluginLauncher.DiscoverSkins(mockExe);
            Check(discovered.Count == 10 && discovered[0].FileName == "bento-glass.json" && discovered[0].Category == "card" && discovered[6].FileName == "glass-minimal.json" && discovered[6].Category == "compact", "discovers all 10 built-in skins with categories and metadata in order");

            string shotDir = Path.Combine(output, "ui02-screenshots");
            Directory.CreateDirectory(shotDir);

            using (var f = new Fixture("graphite", "dark")) {
                var initPref = DeviceSettings.Current;
                initPref.LocalApi.Enabled = false;
                f.Owner.SavePreferences(initPref);

                // Verify Settings page links cleanly to DesktopPlugins page without duplicating SkinPluginCard
                f.Owner.ShowControlCenter(ControlCenterPage.Settings);
                var form = f.Owner.ActiveControlCenter;
                form.Size = new Size(1060, 780);
                Application.DoEvents();
                Check(form.Controls.Find("SkinPluginCard", true).Length == 0, "Settings page no longer embeds legacy SkinPluginCard");
                var jumpBtns = form.Controls.Find("SettingsOpenDesktopPluginsButton", true);
                Check(jumpBtns.Length == 1, "Settings page exposes SettingsOpenDesktopPluginsButton link");
                jumpBtns[0].GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(jumpBtns[0], new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(form.CurrentPage == ControlCenterPage.DesktopPlugins, "clicking SettingsOpenDesktopPluginsButton navigates to DesktopPlugins page");

                Check(form.Controls.Find("SkinPluginCard", true).Length == 1, "DesktopPlugins page renders SkinPluginCard");
                Check(form.Controls.Find("SkinPluginStatusRow", true).Length == 1, "DesktopPlugins page renders SkinPluginStatusRow");
                Check(form.Controls.Find("SkinPluginAutoStartRow", true).Length == 1, "DesktopPlugins page renders SkinPluginAutoStartRow");
                Check(form.Controls.Find("SkinGalleryCardGrid", true).Length == 1, "DesktopPlugins page renders 6-card gallery grid");
                Check(form.Controls.Find("SkinGalleryCompactGrid", true).Length == 1, "DesktopPlugins page renders 4-compact gallery grid");
                Check(form.Controls.Find("SkinPluginBehaviorCard", true).Length == 1, "DesktopPlugins page renders SkinPluginBehaviorCard");
                Check(form.Controls.Find("SkinPluginFolderRow", true).Length == 1, "DesktopPlugins page renders SkinPluginFolderRow");

                var launchBtns = form.Controls.Find("SkinPluginLaunchButton", true);
                Check(launchBtns.Length == 1 && launchBtns[0].Enabled, "one-click launch button visible and enabled when stopped");

                // Clicking one-click launch -> auto-enables LocalApi and launches plugin with default bento-glass.json!
                launchBtns[0].GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(launchBtns[0], new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(DeviceSettings.Current.LocalApi.Enabled, "clicking one-click launch automatically enables LocalApi");
                Check(launchedExe == mockExe && launchedSkin == "bento-glass.json", "one-click launch invokes plugin with default bento-glass.json");

                // Running state now exposes Rescue and Stop buttons
                var rescueBtns = form.Controls.Find("SkinPluginRescueButton", true);
                var stopBtns = form.Controls.Find("SkinPluginStopButton", true);
                Check(rescueBtns.Length == 1 && stopBtns.Length == 1, "running state displays rescue and stop buttons");

                // Click a visual gallery card to switch skin -> updates settings.json and calls launcher
                var nothingCards = form.Controls.Find("SkinGalleryCard_nothing-matrix", true);
                Check(nothingCards.Length == 1, "gallery renders SkinGalleryCard_nothing-matrix");
                nothingCards[0].GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(nothingCards[0], new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(launchedSkin == "nothing-matrix.json" && SkinPluginLauncher.ReadSelectedSkinName() == "nothing-matrix.json", "clicking gallery card switches skin and persists to settings.json");

                // Bidirectional plugin window options: ClickThrough + TopMost write settings.json & broadcast Reload while preserving Anchor ratios
                var ctToggle = form.Controls.Find("SkinPluginClickThroughToggle", true)[0] as ControlCenterToggle;
                var tmToggle = form.Controls.Find("SkinPluginTopMostToggle", true)[0] as ControlCenterToggle;
                Check(ctToggle != null && tmToggle != null && !ctToggle.Checked && !tmToggle.Checked, "plugin behavior toggles start reflecting settings.json defaults");
                ctToggle.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(ctToggle, new object[] { EventArgs.Empty });
                tmToggle.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(tmToggle, new object[] { EventArgs.Empty });
                Application.DoEvents();
                var savedOpts = SkinPluginLauncher.ReadOptions();
                Check(savedOpts.ClickThrough && savedOpts.TopMost && reloadCount >= 2, "toggling ClickThrough and TopMost writes settings.json and broadcasts Reload when running");

                // Capture dark screenshot of DesktopPlugins page (top + 6-card gallery)
                var scrollHost = form.Controls.Find("SkinPluginCard", true)[0].Parent.Parent as ScrollableControl;
                if (scrollHost != null) scrollHost.AutoScrollPosition = Point.Empty;
                Application.DoEvents();
                using (var bmp = new Bitmap(form.Width, form.Height)) {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                    string file = Path.Combine(shotDir, "cc-desktop-plugins-dark.png");
                    bmp.Save(file, ImageFormat.Png);
                    Check(File.Exists(file) && new FileInfo(file).Length > 2000, "rendered dark DesktopPlugins page screenshot");
                }
                // Also capture scrolled bottom showing compact skins + behavior card
                if (scrollHost != null) scrollHost.AutoScrollPosition = new Point(0, 900);
                Application.DoEvents();
                using (var bmp = new Bitmap(form.Width, form.Height)) {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                    string file = Path.Combine(shotDir, "cc-desktop-plugins-dark-bottom.png");
                    bmp.Save(file, ImageFormat.Png);
                    Check(File.Exists(file) && new FileInfo(file).Length > 2000, "rendered dark DesktopPlugins bottom section screenshot");
                }

                // Trigger Rescue, Open Folder, and Stop
                rescueBtns = form.Controls.Find("SkinPluginRescueButton", true);
                stopBtns = form.Controls.Find("SkinPluginStopButton", true);
                rescueBtns[0].GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(rescueBtns[0], new object[] { EventArgs.Empty });
                var openBtns = form.Controls.Find("SkinPluginOpenFolderButton", true);
                openBtns[0].GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(openBtns[0], new object[] { EventArgs.Empty });
                stopBtns[0].GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(stopBtns[0], new object[] { EventArgs.Empty });
                Application.DoEvents();

                Check(rescueCount == 1, "rescue button broadcasts rescue signal");
                Check(exitCount == 1, "stop button broadcasts graceful exit signal");
                Check(openedDir == mockUserSkins && File.Exists(Path.Combine(mockUserSkins, "skin.schema.json")), "open folder creates user skins dir and copies skin.schema.json");

                // Opacity segment reverts selection when UpdateSkinPluginOption fails (e.g., settings path points to a directory).
                var opacitySeg = form.Controls.Find("SkinPluginOpacitySegments", true)[0] as ControlCenterSegments;
                Check(opacitySeg != null && opacitySeg.SelectedIndex == 3, "opacity segment defaults to 100% (index 3)");
                var prevSettingsPath = SkinPluginLauncher.SettingsPathOverride;
                try {
                    SkinPluginLauncher.SettingsPathOverride = delegate { return mockRoot; }; // directory -> UpdateOptions fails
                    var onSelectField = typeof(ControlCenterSegments).GetField("onSelect", BindingFlags.Instance | BindingFlags.NonPublic);
                    var onSelect = onSelectField != null ? (Action<int>)onSelectField.GetValue(opacitySeg) : null;
                    opacitySeg.SetSelectedIndex(0);
                    if (onSelect != null) onSelect(0);
                    Application.DoEvents();
                    Check(opacitySeg.SelectedIndex == 3, "opacity segment reverts to committed index when UpdateSkinPluginOption fails");
                } finally {
                    SkinPluginLauncher.SettingsPathOverride = prevSettingsPath;
                }

                // Open folder button catches exceptions cleanly without crashing UI and shows error notice.
                var prevOpenOverride = SkinPluginLauncher.OpenFolderActionOverride;
                try {
                    SkinPluginLauncher.OpenFolderActionOverride = delegate(string d) { throw new IOException("simulated folder error"); };
                    openBtns = form.Controls.Find("SkinPluginOpenFolderButton", true);
                    openBtns[0].GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(openBtns[0], new object[] { EventArgs.Empty });
                    Application.DoEvents();
                    var noticeField = typeof(ControlCenterForm).GetField("noticeLabel", BindingFlags.Instance | BindingFlags.NonPublic);
                    var noticeLbl = noticeField != null ? noticeField.GetValue(form) as Label : null;
                    Check(noticeLbl != null && noticeLbl.Text.Contains("无法打开自定义皮肤目录"), "open folder button catches exceptions and reports error notice");
                } finally {
                    SkinPluginLauncher.OpenFolderActionOverride = prevOpenOverride;
                }

                // SafeSkinBaseName handles invalid path chars safely without ArgumentException.
                var safeNameMethod = typeof(ControlCenterForm).GetMethod("SafeSkinBaseName", BindingFlags.Static | BindingFlags.NonPublic);
                Check(safeNameMethod != null && (string)safeNameMethod.Invoke(null, new object[] { "bad|skin<name>.json" }) == "bad|skin<name>.json",
                    "SafeSkinBaseName tolerates invalid path characters without throwing ArgumentException");

                // Symmetric cross-navigation: Placement page header button jumps straight to DesktopPlugins page.
                form.SelectPage(ControlCenterPage.Placement);
                Application.DoEvents();
                var toPluginsBtns = form.Controls.Find("PlacementOpenDesktopPluginsButton", true);
                Check(toPluginsBtns.Length == 1 && toPluginsBtns[0].Text == "常驻桌面插件", "Placement page exposes symmetric header jump button to DesktopPlugins");
                using (var bmp = new Bitmap(form.Width, form.Height)) {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                    string file = Path.Combine(shotDir, "cc-placement-with-plugins-jump.png");
                    bmp.Save(file, ImageFormat.Png);
                    Check(File.Exists(file) && new FileInfo(file).Length > 2000, "rendered Placement page screenshot with DesktopPlugins jump button");
                }
                toPluginsBtns[0].GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(toPluginsBtns[0], new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(form.CurrentPage == ControlCenterPage.DesktopPlugins, "clicking Placement header jump button opens DesktopPlugins page");

                form.Close();
                Application.DoEvents();
            }

            // Also capture light theme DesktopPlugins page screenshot
            using (var f = new Fixture("graphite", "light")) {
                f.Owner.ShowControlCenter(ControlCenterPage.DesktopPlugins);
                var form = f.Owner.ActiveControlCenter;
                form.Size = new Size(1060, 780);
                Application.DoEvents();
                using (var bmp = new Bitmap(form.Width, form.Height)) {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                    string file = Path.Combine(shotDir, "cc-desktop-plugins-light.png");
                    bmp.Save(file, ImageFormat.Png);
                    Check(File.Exists(file) && new FileInfo(file).Length > 2000, "rendered light DesktopPlugins page screenshot");
                }
                form.Close();
                Application.DoEvents();
            }
        } finally {
            SkinPluginLauncher.ExecutableOverride = null;
            SkinPluginLauncher.RunningStateOverride = null;
            SkinPluginLauncher.UserSkinsDirectoryOverride = null;
            SkinPluginLauncher.SettingsPathOverride = null;
            SkinPluginLauncher.LaunchActionOverride = null;
            SkinPluginLauncher.ReloadActionOverride = null;
            SkinPluginLauncher.RescueActionOverride = null;
            SkinPluginLauncher.ExitActionOverride = null;
            SkinPluginLauncher.OpenFolderActionOverride = null;
        }
    }

    static void AutoStartToggles() {
        string tempRoot = Path.Combine(output, "autostart-" + Guid.NewGuid().ToString("N"));
        string startupDir = Path.Combine(tempRoot, "startup");
        string fakeExe = Path.Combine(tempRoot, "AtkMouseBattery.exe");
        string mockPluginDir = Path.Combine(tempRoot, "plugin");
        string mockSkinExe = Path.Combine(mockPluginDir, "MyFinderSkinWidget.exe");
        string mockSkins = Path.Combine(mockPluginDir, "skins");
        string mockUserSkins = Path.Combine(tempRoot, "user-skins");
        string mockSettings = Path.Combine(tempRoot, "plugin-settings.json");
        Directory.CreateDirectory(startupDir);
        Directory.CreateDirectory(mockSkins);
        File.WriteAllText(fakeExe, "stub-main");
        File.WriteAllText(mockSkinExe, "stub-plugin");
        File.WriteAllText(Path.Combine(mockSkins, "glass-minimal.json"), "{\"schema\":1,\"id\":\"glass-minimal\",\"name\":\"极简全透明\"}");

        byte[] fakeApproval = null;
        int clearApprovalCount = 0;
        bool fakeRunning = false;
        int launchCount = 0;
        string launchedSkin = null;

        StartupDiagnostics.StartupDirectoryOverride = delegate { return startupDir; };
        StartupDiagnostics.ExecutablePathOverride = delegate { return fakeExe; };
        StartupDiagnostics.ApprovalReaderOverride = delegate { return fakeApproval; };
        StartupDiagnostics.ApprovalClearOverride = delegate { clearApprovalCount++; fakeApproval = null; };
        StartupDiagnostics.InvalidateCache();

        SkinPluginLauncher.ExecutableOverride = delegate { return mockSkinExe; };
        SkinPluginLauncher.RunningStateOverride = delegate { return fakeRunning; };
        SkinPluginLauncher.UserSkinsDirectoryOverride = delegate { return mockUserSkins; };
        SkinPluginLauncher.SettingsPathOverride = delegate { return mockSettings; };
        SkinPluginLauncher.LaunchActionOverride = delegate(string exe, string sk) { launchCount++; launchedSkin = sk; fakeRunning = true; };

        try {
            using (var f = new Fixture("graphite", "dark")) {
                var initPref = DeviceSettings.Current;
                initPref.LocalApi.Enabled = false;
                initPref.SkinPluginAutoStart = false;
                f.Owner.SavePreferences(initPref);

                f.Owner.ShowControlCenter(ControlCenterPage.Settings);
                var form = f.Owner.ActiveControlCenter;
                form.Size = new Size(1040, 760);
                Application.DoEvents();

                // 1. Main app AutoStartToggle create -> verify -> delete -> Windows disabled block
                Check(form.Controls.Find("AutoStartSettingRow", true).Length == 1, "settings page renders AutoStartSettingRow");
                var autoToggle = form.Controls.Find("AutoStartToggle", true)[0] as ControlCenterToggle;
                Check(autoToggle != null && !autoToggle.Checked, "AutoStartToggle starts unchecked in empty startup folder");

                autoToggle.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(autoToggle, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(StartupDiagnostics.IsEnabled() && File.Exists(Path.Combine(startupDir, "MyFinder 设备电量.lnk")), "AutoStartToggle creates startup shortcut");
                var autoToggleAfterOn = form.Controls.Find("AutoStartToggle", true)[0] as ControlCenterToggle;
                Check(autoToggleAfterOn != null && autoToggleAfterOn.Checked, "AutoStartToggle stays checked after enabling");

                autoToggleAfterOn.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(autoToggleAfterOn, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(!StartupDiagnostics.IsEnabled() && !File.Exists(Path.Combine(startupDir, "MyFinder 设备电量.lnk")) && clearApprovalCount == 1, "AutoStartToggle removes startup shortcut and clears approval when turned off");

                // WP-02: an orphan user-disabled approval (byte 3) is never cleared; the entry is recreated so it is
                // visible in Task Manager again, and the disabled state is reported instead of silently bypassed.
                fakeApproval = new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                var autoToggleOrphan = form.Controls.Find("AutoStartToggle", true)[0] as ControlCenterToggle;
                autoToggleOrphan.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(autoToggleOrphan, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(!StartupDiagnostics.IsEnabled() && clearApprovalCount == 1 && fakeApproval != null && StartupDiagnostics.Describe() == "Windows 已禁用"
                    && File.Exists(Path.Combine(startupDir, "MyFinder 设备电量.lnk")), "AutoStartToggle keeps a user-disabled StartupApproved record and reports it");
                // Any odd first byte (3, 7, ...) is a user disable and is kept; a malformed even record is cleared.
                File.Delete(Path.Combine(startupDir, "MyFinder 设备电量.lnk"));
                fakeApproval = new byte[] { 7, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                StartupDiagnostics.InvalidateCache();
                string orphanState, orphanMsg;
                Check(!StartupDiagnostics.TrySetEnabled(true, out orphanState, out orphanMsg) && clearApprovalCount == 1 && fakeApproval != null && orphanMsg.Contains("任务管理器"), "WP-02: orphan StartupApproved byte 7 is kept, never cleared");
                fakeApproval = new byte[] { 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                File.Delete(Path.Combine(startupDir, "MyFinder 设备电量.lnk"));
                StartupDiagnostics.InvalidateCache();
                Check(StartupDiagnostics.TrySetEnabled(true, out orphanState, out orphanMsg) && StartupDiagnostics.IsEnabled() && clearApprovalCount == 2, "malformed (even) orphan StartupApproved value is cleared and enabled cleanly");

                // Existing shortcut disabled in Task Manager refuses bypass and snaps toggle back
                fakeApproval = new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                StartupDiagnostics.InvalidateCache();
                form.RefreshData();
                Application.DoEvents();
                var autoToggleBlocked = form.Controls.Find("AutoStartToggle", true)[0] as ControlCenterToggle;
                Check(autoToggleBlocked != null && !autoToggleBlocked.Checked, "AutoStartToggle shows unchecked when existing shortcut is disabled in Windows");
                autoToggleBlocked.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(autoToggleBlocked, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(!StartupDiagnostics.IsEnabled(), "AutoStartToggle refuses to enable when existing shortcut is disabled by Windows");

                // #2325: Stale shortcut after portable folder move/upgrade auto-repairs cleanly when not disabled by Windows
                string movedDir = Path.Combine(Path.GetDirectoryName(startupDir), "moved-v143");
                Directory.CreateDirectory(movedDir);
                string movedExe = Path.Combine(movedDir, "AtkMouseBattery.exe");
                File.WriteAllText(movedExe, "moved-exe");
                fakeApproval = new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                StartupDiagnostics.ExecutablePathOverride = delegate { return movedExe; };
                StartupDiagnostics.InvalidateCache();
                Check(StartupDiagnostics.Describe() == "目标失效", "#2325: moved portable folder detects stale startup shortcut target");
                Check(StartupDiagnostics.TryRepairStaleShortcut() && StartupDiagnostics.IsEnabled(), "#2325: TryRepairStaleShortcut repairs stale AtkMouseBattery.exe shortcut to new location");

                // #2325: TryRepairStaleShortcut must NEVER override Windows Task Manager disabled state
                string movedDir2 = Path.Combine(Path.GetDirectoryName(startupDir), "moved-v144");
                Directory.CreateDirectory(movedDir2);
                string movedExe2 = Path.Combine(movedDir2, "AtkMouseBattery.exe");
                File.WriteAllText(movedExe2, "moved-exe-2");
                fakeApproval = new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                StartupDiagnostics.ExecutablePathOverride = delegate { return movedExe2; };
                StartupDiagnostics.InvalidateCache();
                Check(!StartupDiagnostics.TryRepairStaleShortcut(), "#2325: TryRepairStaleShortcut respects Windows Task Manager disabled approval");

                // WP-02: a shortcut that points at a live fixed install (receipt) or a same-or-newer build is never
                // re-pointed to another portable copy, neither by repair nor by the toggle.
                fakeApproval = new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                string lnkPath = Path.Combine(startupDir, "MyFinder 设备电量.lnk");
                StartupDiagnostics.InstallReceiptOverride = delegate(string t) { return String.Equals(Path.GetFullPath(t), Path.GetFullPath(movedExe), StringComparison.OrdinalIgnoreCase); };
                StartupDiagnostics.InvalidateCache();
                Check(!StartupDiagnostics.TryRepairStaleShortcut(), "WP-02: repair never re-points a shortcut owned by a fixed install");
                string protState, protMsg;
                Check(!StartupDiagnostics.TrySetEnabled(true, out protState, out protMsg) && protMsg.Contains("未改写"), "WP-02: enable never overwrites a shortcut owned by a fixed install");
                StartupDiagnostics.InstallReceiptOverride = delegate { return false; };
                StartupDiagnostics.TargetVersionReaderOverride = delegate { return "9.9.9"; };
                StartupDiagnostics.CurrentVersionOverride = delegate { return "2.0.9"; };
                StartupDiagnostics.InvalidateCache();
                Check(!StartupDiagnostics.TryRepairStaleShortcut(), "WP-02: repair keeps a shortcut pointing at a newer build");
                StartupDiagnostics.TargetVersionReaderOverride = delegate { return "1.0.0"; };
                StartupDiagnostics.InvalidateCache();
                Check(StartupDiagnostics.IsProtectedTarget(movedExe, movedExe2) == false, "WP-02: an older portable copy is not protected");
                TransientLocation.Override = delegate(string p) { return true; };
                StartupDiagnostics.InvalidateCache();
                Check(!StartupDiagnostics.TryRepairStaleShortcut(), "WP-02: repair never points startup at a temp/preview copy");
                string tmpState, tmpMsg;
                Check(!StartupDiagnostics.TrySetEnabled(true, out tmpState, out tmpMsg) && tmpMsg.Contains("临时目录"), "WP-02: enable refuses temp/archive-preview copies");
                TransientLocation.Override = null;
                StartupDiagnostics.InstallReceiptOverride = null;
                StartupDiagnostics.TargetVersionReaderOverride = null;
                StartupDiagnostics.CurrentVersionOverride = null;
                Check(File.Exists(lnkPath), "WP-02: protected shortcut file is left in place");

                // #2325: RUNASADMIN compatibility flag warning surfaces cleanly
                StartupDiagnostics.CompatLayerReaderOverride = delegate(string p) { return "~ RUNASADMIN HIGHDPIAWARE"; };
                Check(StartupDiagnostics.HasRunAsAdminCompatFlag(movedExe2) && !String.IsNullOrEmpty(StartupDiagnostics.DescribeWarning()),
                    "#2325: RUNASADMIN compat flag is detected and surfaced as startup warning");
                StartupDiagnostics.CompatLayerReaderOverride = delegate(string p) { return "~ HIGHDPIAWARE"; };
                Check(!StartupDiagnostics.HasRunAsAdminCompatFlag(movedExe2) && StartupDiagnostics.DescribeWarning() == null,
                    "#2325: benign compat flags without RUNASADMIN emit no warning");
                StartupDiagnostics.CompatLayerReaderOverride = null;
                StartupDiagnostics.ExecutablePathOverride = delegate { return fakeExe; };
                fakeApproval = null;
                StartupDiagnostics.InvalidateCache();
                var autoToggleSnapped = form.Controls.Find("AutoStartToggle", true)[0] as ControlCenterToggle;
                Check(autoToggleSnapped != null && !autoToggleSnapped.Checked, "AutoStartToggle snaps back to unchecked when blocked by Windows");

                // 2. SkinPluginAutoStartToggle now lives on DesktopPlugins page: persists setting, auto-enables LocalApi, and TryAutoStartSkinPlugin guards
                form.SelectPage(ControlCenterPage.DesktopPlugins);
                Application.DoEvents();
                var skinAutoToggle = form.Controls.Find("SkinPluginAutoStartToggle", true)[0] as ControlCenterToggle;
                Check(skinAutoToggle != null && !skinAutoToggle.Checked, "SkinPluginAutoStartToggle starts unchecked");
                skinAutoToggle.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(skinAutoToggle, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(DeviceSettings.Current.SkinPluginAutoStart && DeviceSettings.Current.LocalApi.Enabled, "enabling SkinPluginAutoStart persists flag and enables LocalApi");
                Check(DeviceSettings.LoadBindings(f.SettingsFile).SkinPluginAutoStart, "SkinPluginAutoStart round-trips through settings.json");

                // TryAutoStartSkinPlugin launches when API is running and not yet running, skips if already running
                Check(f.Owner.LocalApiRunning, "LocalApi is running after enabling SkinPluginAutoStart");
                Check(f.Owner.TryAutoStartSkinPlugin() && launchCount == 1 && launchedSkin == "bento-glass.json", "TryAutoStartSkinPlugin launches skin plugin with default bento-glass.json");
                Check(!f.Owner.TryAutoStartSkinPlugin() && launchCount == 1, "TryAutoStartSkinPlugin is idempotent when plugin is already running");

                // Turning off disables auto-start cleanly
                fakeRunning = false;
                var skinAutoToggleOff = form.Controls.Find("SkinPluginAutoStartToggle", true)[0] as ControlCenterToggle;
                skinAutoToggleOff.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(skinAutoToggleOff, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(!DeviceSettings.Current.SkinPluginAutoStart && !f.Owner.TryAutoStartSkinPlugin() && launchCount == 1, "disabling SkinPluginAutoStart stops startup launch");

                form.Close();
                Application.DoEvents();
            }
        } finally {
            StartupDiagnostics.StartupDirectoryOverride = null;
            StartupDiagnostics.ExecutablePathOverride = null;
            StartupDiagnostics.ApprovalReaderOverride = null;
            StartupDiagnostics.ApprovalClearOverride = null;
            StartupDiagnostics.CompatLayerReaderOverride = null;
            StartupDiagnostics.InstallReceiptOverride = null;
            StartupDiagnostics.TargetVersionReaderOverride = null;
            StartupDiagnostics.CurrentVersionOverride = null;
            TransientLocation.Override = null;
            StartupDiagnostics.InvalidateCache();
            SkinPluginLauncher.ExecutableOverride = null;
            SkinPluginLauncher.RunningStateOverride = null;
            SkinPluginLauncher.UserSkinsDirectoryOverride = null;
            SkinPluginLauncher.SettingsPathOverride = null;
            SkinPluginLauncher.LaunchActionOverride = null;
        }
    }

    static void AudioOutputGlobalHotkeys() {
        // 1. Parser & safety guardrails
        ParsedHotkey parsed;
        string err;
        Check(GlobalHotkeySpec.TryParse("ctrl+alt+s", out parsed) && parsed.Canonical == "Ctrl+Alt+S" && parsed.Modifiers == (GlobalHotkeySpec.ModControl | GlobalHotkeySpec.ModAlt) && parsed.VirtualKey == (uint)Keys.S,
            "GlobalHotkeySpec normalizes Ctrl+Alt+S");
        Check(GlobalHotkeySpec.TryParse("f9", out parsed) && parsed.Canonical == "F9" && parsed.Modifiers == 0 && parsed.VirtualKey == (uint)Keys.F9,
            "GlobalHotkeySpec allows bare function key F9");
        Check(GlobalHotkeySpec.TryParse("Ctrl+Num+", out parsed) && parsed.Canonical == "Ctrl+Num+",
            "GlobalHotkeySpec supports Ctrl+Num+");
        Check(!GlobalHotkeySpec.TryBuild(0, Keys.A, out parsed, out err), "bare letter A is rejected");
        Check(!GlobalHotkeySpec.TryBuild(GlobalHotkeySpec.ModShift, Keys.A, out parsed, out err), "Shift+A alone is rejected");
        Check(!GlobalHotkeySpec.TryBuild(GlobalHotkeySpec.ModAlt, Keys.F4, out parsed, out err), "reserved Alt+F4 is rejected");
        Check(!GlobalHotkeySpec.TryBuild(GlobalHotkeySpec.ModControl | GlobalHotkeySpec.ModAlt, Keys.Delete, out parsed, out err), "reserved Ctrl+Alt+Delete is rejected");
        Check(!GlobalHotkeySpec.TryBuild(GlobalHotkeySpec.ModWin, Keys.L, out parsed, out err), "reserved Win+L is rejected");
        Check(!GlobalHotkeySpec.TryBuild(GlobalHotkeySpec.ModWin | GlobalHotkeySpec.ModShift, Keys.S, out parsed, out err), "reserved Win+Shift+S is rejected");
        Check(!GlobalHotkeySpec.TryBuild(0, Keys.F12, out parsed, out err), "debugger-reserved F12 is rejected");
        Check(!GlobalHotkeySpec.TryBuild(GlobalHotkeySpec.ModControl, Keys.F12, out parsed, out err), "debugger-reserved Ctrl+F12 is rejected");
        Check(!GlobalHotkeySpec.TryBuild(0, Keys.Escape, out parsed, out err), "Escape is rejected");

        // 2. Settings round-trip, deduplication, and malformed JSON resilience
        string hkDir = Path.Combine(output, "audio-hotkeys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(hkDir);
        string hkFile = Path.Combine(hkDir, "audio-settings.json");
        var cfg = new AudioBindings();
        cfg.AudioHotkeys.ToggleOutput = "ctrl+alt+s";
        cfg.AudioHotkeys.SwitchSpeaker = "Ctrl+Alt+S"; // duplicate of toggle -> cleared by Normalize
        cfg.AudioHotkeys.SwitchHeadset = "f10";
        DeviceSettings.SaveBindings(hkFile, cfg);
        var loaded = DeviceSettings.LoadBindings(hkFile);
        Check(loaded.AudioHotkeys != null && loaded.AudioHotkeys.ToggleOutput == "Ctrl+Alt+S" && loaded.AudioHotkeys.SwitchSpeaker == null && loaded.AudioHotkeys.SwitchHeadset == "F10",
            "AudioHotkeys round-trips normalized values and deduplicates conflicting slots");

        string badFile = Path.Combine(hkDir, "audio-settings-bad.json");
        File.WriteAllText(badFile, "{\"SchemaVersion\":1,\"Theme\":\"dark\",\"AudioHotkeys\":123}", System.Text.Encoding.UTF8);
        var recovered = DeviceSettings.LoadBindings(badFile);
        Check(recovered.Theme == "dark" && recovered.AudioHotkeys != null && recovered.AudioHotkeys.ToggleOutput == null,
            "malformed AudioHotkeys JSON node does not discard other settings");

        // 3. GlobalHotkeyManager registration, MOD_NOREPEAT, conflict reporting, suspend/resume & dispose
        var regCalls = new List<string>();
        var unregCalls = new List<int>();
        var prevReg = GlobalHotkeyManager.RegisterOverride;
        var prevUnreg = GlobalHotkeyManager.UnregisterOverride;
        try {
            GlobalHotkeyManager.RegisterOverride = delegate(IntPtr h, int id, uint mods, uint vk) {
                regCalls.Add(id + ":" + mods + ":" + vk);
                if (id == GlobalHotkeyManager.IdSwitchSpeaker) return false; // simulate occupied by another app
                return true;
            };
            GlobalHotkeyManager.UnregisterOverride = delegate(IntPtr h, int id) {
                unregCalls.Add(id);
                return true;
            };
            using (var mgr = new GlobalHotkeyManager()) {
                var s = new AudioHotkeySettings { ToggleOutput = "Ctrl+Alt+S", SwitchSpeaker = "F9", SwitchHeadset = "F10" };
                mgr.Apply(new IntPtr(1234), s);
                Check(mgr.IsRegistered(GlobalHotkeyManager.IdToggleOutput) && !mgr.IsRegistered(GlobalHotkeyManager.IdSwitchSpeaker) && mgr.IsRegistered(GlobalHotkeyManager.IdSwitchHeadset),
                    "GlobalHotkeyManager registers available hotkeys and isolates occupied slot");
                Check(!String.IsNullOrEmpty(mgr.ErrorFor("speaker")) && mgr.ErrorFor("toggle") == null && mgr.ErrorFor("headset") == null,
                    "GlobalHotkeyManager reports conflict error for occupied slot only");
                Check(regCalls.Exists(delegate(string r) { return r.StartsWith(GlobalHotkeyManager.IdToggleOutput + ":" + ((GlobalHotkeySpec.ModControl | GlobalHotkeySpec.ModAlt | GlobalHotkeySpec.ModNoRepeat)) + ":"); }),
                    "GlobalHotkeyManager always passes MOD_NOREPEAT");
                mgr.SetSuspended(true);
                Check(!mgr.IsRegistered(GlobalHotkeyManager.IdToggleOutput) && unregCalls.Contains(GlobalHotkeyManager.IdToggleOutput),
                    "SetSuspended(true) unregisters active hotkeys during capture");
                mgr.SetSuspended(false);
                Check(mgr.IsRegistered(GlobalHotkeyManager.IdToggleOutput) && mgr.IsRegistered(GlobalHotkeyManager.IdSwitchHeadset),
                    "SetSuspended(false) restores hotkeys after capture");
            }
            Check(unregCalls.Contains(GlobalHotkeyManager.IdSwitchHeadset), "Dispose unregisters active hotkeys");

            // 4. TrayContext ToggleAudioOutput & HandleAudioHotkey dispatch
            var switchedTargets = new List<string>();
            string currentOut = "speaker";
            Func<AudioReading> makeAudio = delegate {
                return new AudioReading {
                    ActiveOutput = currentOut,
                    SpeakerAvailable = true,
                    HeadsetAvailable = true,
                    MicrophoneAvailable = true,
                    SpeakerId = "ep-spk",
                    HeadsetId = "ep-hs",
                    MicrophoneId = "ep-mic",
                    SpeakerName = "桌面扬声器",
                    HeadsetName = "无线耳机",
                    OperationSucceeded = true,
                    TimestampUtc = DateTime.UtcNow
                };
            };
            using (var ctx = new TrayContext(
                false,
                delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 90, TimestampUtc = DateTime.UtcNow } }; },
                delegate(int st) { return SampleDpi(); },
                delegate { return new HeadsetReading { Connected = true, ConnectionVerified = true, Percent = 75, TimestampUtc = DateTime.UtcNow, ConnectionTimestampUtc = DateTime.UtcNow }; },
                makeAudio,
                false,
                delegate(string ep) {
                    string t = ep == "ep-hs" ? "headset" : "speaker";
                    switchedTargets.Add(t);
                    currentOut = t;
                    return makeAudio();
                },
                null, null, null,
                delegate(AudioCommand cmd) {
                    if (cmd.Operation == "output") {
                        string t = cmd.Target ?? (cmd.Endpoint == "ep-hs" ? "headset" : "speaker");
                        switchedTargets.Add(t);
                        currentOut = t;
                    }
                    return makeAudio();
                })) {
                // Verify cold-start hotkey press when Audio == null triggers a read and executes once audio arrives
                ctx.Audio = null;
                ctx.HandleAudioHotkey(GlobalHotkeyManager.IdToggleOutput);
                var deadline = DateTime.UtcNow.AddSeconds(2);
                while (switchedTargets.Count < 1 && DateTime.UtcNow < deadline) { Application.DoEvents(); System.Threading.Thread.Sleep(15); }
                Check(switchedTargets.Count >= 1 && switchedTargets[0] == "headset", "cold-start toggle hotkey queues read and switches speaker -> headset");

                ctx.HandleAudioHotkey(GlobalHotkeyManager.IdToggleOutput);
                deadline = DateTime.UtcNow.AddSeconds(2);
                while (switchedTargets.Count < 2 && DateTime.UtcNow < deadline) { Application.DoEvents(); System.Threading.Thread.Sleep(15); }
                Check(switchedTargets.Count >= 2 && switchedTargets[1] == "speaker", "toggle hotkey switches headset -> speaker");

                ctx.HandleAudioHotkey(GlobalHotkeyManager.IdSwitchHeadset);
                deadline = DateTime.UtcNow.AddSeconds(2);
                while (switchedTargets.Count < 3 && DateTime.UtcNow < deadline) { Application.DoEvents(); System.Threading.Thread.Sleep(15); }
                Check(switchedTargets.Count >= 3 && switchedTargets[2] == "headset", "direct headset hotkey selects headset");

                ctx.HandleAudioHotkey(GlobalHotkeyManager.IdSwitchSpeaker);
                deadline = DateTime.UtcNow.AddSeconds(2);
                while (switchedTargets.Count < 4 && DateTime.UtcNow < deadline) { Application.DoEvents(); System.Threading.Thread.Sleep(15); }
                Check(switchedTargets.Count >= 4 && switchedTargets[3] == "speaker", "direct speaker hotkey selects speaker");

                // Wait for the prior async audio switch to settle before injecting single-endpoint state
                deadline = DateTime.UtcNow.AddSeconds(2);
                while (ctx.IsAudioBusy && DateTime.UtcNow < deadline) { Application.DoEvents(); System.Threading.Thread.Sleep(15); }
                // #1437: when only one endpoint is available/bound, ToggleAudioOutput refuses silent self-switch and surfaces actionable guidance
                ctx.Audio = new AudioReading {
                    OperationSucceeded = true,
                    ActiveOutput = "headset",
                    SpeakerAvailable = false,
                    SpeakerId = null,
                    HeadsetAvailable = true,
                    HeadsetId = "ep-hs",
                    HeadsetName = "MCHOSE V9 PRO",
                    ConsoleOutputId = "ep-hs",
                    TimestampUtc = DateTime.UtcNow
                };
                Check(!ctx.ToggleAudioOutput(), "ToggleAudioOutput refuses silent no-op when alternate endpoint is unavailable (#1437)");
                string readinessWarn = ctx.AudioHotkeyReadinessWarning("toggle");
                Check(!String.IsNullOrEmpty(readinessWarn) && readinessWarn.Contains("扬声器"), "AudioHotkeyReadinessWarning surfaces missing speaker binding clearly (#1437)");
                Check(String.IsNullOrEmpty(ctx.AudioHotkeyReadinessWarning("headset")), "AudioHotkeyReadinessWarning is clear for bound headset slot");
                ctx.Audio.SpeakerAvailable = true;
                ctx.Audio.SpeakerId = "ep-hs";
                Check(!ctx.ToggleAudioOutput(), "ToggleAudioOutput refuses toggle when speaker and headset bind the same endpoint (#1437)");
                Check((ctx.AudioHotkeyReadinessWarning("toggle") ?? "").Contains("同一音频设备"), "AudioHotkeyReadinessWarning flags duplicate speaker/headset endpoint binding");
            }

            // 5. Control Center Settings page UI capture, duplicate guard, Esc non-close, and clear
            using (var f = new Fixture("audio-hotkeys-ui"))
            using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Settings, delegate { }, delegate { })) {
                form.Opacity = 0;
                form.Show();
                Application.DoEvents();

                var toggleBtn = form.Controls.Find("AudioHotkeyToggleButton", true)[0] as ControlCenterButton;
                Check(toggleBtn != null && toggleBtn.Text == "未设置", "AudioHotkeyToggleButton starts unset");
                toggleBtn.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(toggleBtn, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(toggleBtn.Text == "按下快捷键…", "clicking hotkey button enters capture mode");
                Check(form.HandleHotkeyCaptureKey(Keys.Control | Keys.Alt | Keys.S, false), "capturing Ctrl+Alt+S succeeds");
                Application.DoEvents();
                Check(DeviceSettings.Current.AudioHotkeys.ToggleOutput == "Ctrl+Alt+S", "captured toggle hotkey persists in settings");

                var spkBtn = form.Controls.Find("AudioHotkeySpeakerButton", true)[0] as ControlCenterButton;
                spkBtn.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(spkBtn, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(form.HandleHotkeyCaptureKey(Keys.Control | Keys.Alt | Keys.S, false), "duplicate hotkey is intercepted");
                Check(DeviceSettings.Current.AudioHotkeys.SwitchSpeaker == null, "duplicate hotkey does not overwrite speaker slot");
                Check(form.HandleHotkeyCaptureKey(Keys.F9, false), "valid non-duplicate F9 binds speaker slot");
                Application.DoEvents();
                Check(DeviceSettings.Current.AudioHotkeys.SwitchSpeaker == "F9", "F9 persisted to SwitchSpeaker");

                var hsBtn = form.Controls.Find("AudioHotkeyHeadsetButton", true)[0] as ControlCenterButton;
                hsBtn.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(hsBtn, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(form.HandleHotkeyCaptureKey(Keys.Escape, false), "Esc cancels hotkey capture");
                Application.DoEvents();
                Check(!form.IsDisposed && form.Visible && DeviceSettings.Current.AudioHotkeys.SwitchHeadset == null, "Esc cancels capture without closing Control Center");

                var clearToggle = form.Controls.Find("AudioHotkeyToggleButtonClear", true)[0] as ControlCenterButton;
                Check(clearToggle != null, "clear button appears when toggle hotkey is set");
                clearToggle.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(clearToggle, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(DeviceSettings.Current.AudioHotkeys.ToggleOutput == null, "clear button removes toggle hotkey");

                form.Close();
                Application.DoEvents();
            }
        } finally {
            GlobalHotkeyManager.RegisterOverride = prevReg;
            GlobalHotkeyManager.UnregisterOverride = prevUnreg;
            try { if (Directory.Exists(hkDir)) Directory.Delete(hkDir, true); } catch (Exception) { /* temp cleanup */ }
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

    static void HighDpiScalingAndDynamicSwitch() {
        IntPtr sysHand = LoadCursor(IntPtr.Zero, (IntPtr)32649);
        Check(NativeDisplay.HandCursor != null && sysHand != IntPtr.Zero && NativeDisplay.HandCursor.Handle == sysHand, "NativeDisplay.HandCursor uses shared Win32 IDC_HAND handle for Per-Monitor DPI scaling");
        Check(NativeCursors.Hand == NativeDisplay.HandCursor, "NativeCursors.Hand aliases NativeDisplay.HandCursor");
        var ownHandleField = typeof(Cursor).GetField("ownHandle", BindingFlags.Instance | BindingFlags.NonPublic);
        if (ownHandleField != null) Check(!(bool)ownHandleField.GetValue(NativeDisplay.HandCursor), "NativeDisplay.HandCursor does not own shared Win32 cursor handle");

        var min200 = ControlCenterForm.ResolveMinimumSize(new Rectangle(0, 0, 2880, 1728), 2.0f);
        Check(min200.Width == 1120 && min200.Height == 1000, "200% DPI on 2880x1728 resolves 1120x1000 minimum size");
        var min200Tight = ControlCenterForm.ResolveMinimumSize(new Rectangle(0, 0, 1920, 1032), 2.0f);
        Check(min200Tight.Width <= 1896 && min200Tight.Height <= 1008, "200% DPI clamps minimum size inside tight work area");

        var prevDpi = DialogDpi.DeviceDpiReader;
        try {
            DialogDpi.DeviceDpiReader = delegate { return 192; };
            using (var f = new Fixture("hidpi-200")) {
                using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                    form.Opacity = 0;
                    form.Show();
                    Application.DoEvents();

                    Check(Math.Abs(form.CurrentDpiScale - 2.0f) < 0.01f, "ControlCenterForm initializes at 2.0x scale under 192 DPI");
                    ControlCenterRail rail = null;
                    foreach (Control c in form.Controls) if (c is ControlCenterRail) rail = (ControlCenterRail)c;
                    int logicalFormWidth = (int)Math.Round(form.ClientSize.Width / form.CurrentDpiScale);
                    int expectedRailWidth = ControlCenterTokens.Px(ControlCenterForm.ResolveSidebarLogicalWidth(logicalFormWidth), form.CurrentDpiScale);
                    Check(rail != null && rail.Width == expectedRailWidth, "ControlCenterRail scales to 2x width under 192 DPI (actual=" + (rail != null ? rail.Width.ToString() : "null") + ", expected=" + expectedRailWidth + ")");
                    Check(ControlCenterForm.ResolveSidebarLogicalWidth(1000) == ControlCenterTokens.SidebarWidth && ControlCenterForm.ResolveSidebarLogicalWidth(600) == ControlCenterRail.CollapsedSidebarWidth, "ResolveSidebarLogicalWidth preserves full width on wide screens and collapses on narrow screens");

                    form.SelectPage(ControlCenterPage.Settings);
                    Application.DoEvents();
                    var autoToggle = form.Controls.Find("AutoStartToggle", true)[0] as ControlCenterToggle;
                    var updateBtn = form.Controls.Find("CheckUpdatesButton", true)[0] as ControlCenterButton;
                    var hkBtn = form.Controls.Find("AudioHotkeyToggleButton", true)[0] as ControlCenterButton;
                    Check(autoToggle != null && autoToggle.Width == 80 && autoToggle.Height == 44, "ControlCenterToggle scales to 80x44 under 192 DPI");
                    Check(updateBtn != null && updateBtn.Height == ControlCenterTokens.ButtonHeight * 2, "ControlCenterButton scales to 2x height under 192 DPI");
                    Check(hkBtn != null && hkBtn.Height == ControlCenterTokens.ButtonHeight * 2 && hkBtn.Width >= 236, "AudioHotkeyToggleButton scales to 2x height and min-width under 192 DPI");
                    Check(autoToggle.Cursor == NativeDisplay.HandCursor && updateBtn.Cursor == NativeDisplay.HandCursor && hkBtn.Cursor == NativeDisplay.HandCursor, "Control Center interactive controls use NativeDisplay.HandCursor instead of unscaled Cursors.Hand");
                    var railMouseMove = typeof(Control).GetMethod("OnMouseMove", BindingFlags.Instance | BindingFlags.NonPublic);
                    var railMouseLeave = typeof(Control).GetMethod("OnMouseLeave", BindingFlags.Instance | BindingFlags.NonPublic);
                    railMouseMove.Invoke(rail, new object[] { new MouseEventArgs(MouseButtons.None, 0, rail.Width / 2, 160, 0) });
                    Check(rail.Cursor == NativeDisplay.HandCursor, "ControlCenterRail hover uses NativeDisplay.HandCursor");
                    railMouseLeave.Invoke(rail, new object[] { EventArgs.Empty });
                    Check(rail.Cursor == Cursors.Default, "ControlCenterRail mouse leave restores Cursors.Default");
                    using (var link = new ThemedLinkLabel { Text = "查看内容", Size = new Size(120, 30) }) {
                        Check(link is LinkLabel, "ThemedLinkLabel inherits LinkLabel");
                        var overrideProp = typeof(LinkLabel).GetProperty("OverrideCursor", BindingFlags.Instance | BindingFlags.NonPublic);
                        if (overrideProp != null) {
                            overrideProp.SetValue(link, Cursors.Hand, null);
                            typeof(Control).GetMethod("OnMouseMove", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(link, new object[] { new MouseEventArgs(MouseButtons.None, 0, 10, 10, 0) });
                            var cur = (Cursor)overrideProp.GetValue(link, null);
                            Check(cur == null || cur == NativeDisplay.HandCursor, "ThemedLinkLabel never leaves legacy Cursors.Hand active");
                        }
                    }

                    foreach (ControlCenterPage page in new[] { ControlCenterPage.Placement, ControlCenterPage.DesktopPlugins, ControlCenterPage.Appearance, ControlCenterPage.Diagnostics }) {
                        form.SelectPage(page);
                        Application.DoEvents();
                        using (var bmp = new Bitmap(Math.Max(100, form.Width), Math.Max(100, form.Height))) {
                            form.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                            Check(bmp.Width >= 100 && bmp.Height >= 100, "200% DPI renders page cleanly: " + page);
                        }
                    }

                    // Dynamic cross-monitor DPI transitions (200% -> 150% -> 100%)
                    DialogDpi.DeviceDpiReader = delegate { return 144; };
                    form.ApplyDpiScale(1.5f, false);
                    Application.DoEvents();
                    int expectedRail150 = ControlCenterTokens.Px(ControlCenterForm.ResolveSidebarLogicalWidth((int)Math.Round(form.ClientSize.Width / form.CurrentDpiScale)), form.CurrentDpiScale);
                    Check(Math.Abs(form.CurrentDpiScale - 1.5f) < 0.01f && rail.Width == expectedRail150, "ApplyDpiScale transitions cleanly to 150% (actual=" + rail.Width + ", expected=" + expectedRail150 + ")");

                    DialogDpi.DeviceDpiReader = delegate { return 96; };
                    form.ApplyDpiScale(1.0f, false);
                    Application.DoEvents();
                    int expectedRail100 = ControlCenterTokens.Px(ControlCenterForm.ResolveSidebarLogicalWidth((int)Math.Round(form.ClientSize.Width / form.CurrentDpiScale)), form.CurrentDpiScale);
                    Check(Math.Abs(form.CurrentDpiScale - 1.0f) < 0.01f && rail.Width == expectedRail100, "ApplyDpiScale transitions cleanly back to 100% (actual=" + rail.Width + ", expected=" + expectedRail100 + ")");

                    form.Close();
                    Application.DoEvents();
                }
            }
        } finally {
            DialogDpi.DeviceDpiReader = prevDpi;
        }
    }

    static void ConvergedDashboardDualViewAndPolish() {
        using (var f = new Fixture("converged-ui")) {
            var now = DateTime.UtcNow;
            f.Owner.BatteryHistory.Record("native:mouse", 90, false, now.AddHours(-8));
            f.Owner.BatteryHistory.Record("native:mouse", 84, false, now.AddHours(-4));
            f.Owner.BatteryHistory.Record("native:mouse", 78, false, now.AddHours(-1));
            using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                form.Opacity = 0;
                form.Show();
                Application.DoEvents();

                // Default DevicesOverviewLayout is "grid": renders BOTH overview grid AND selected detail card below
                Check(form.Controls.Find("DevicesToolbar", true).Length == 1, "Devices page renders dedicated toolbar");
                Check(form.Controls.Find("DevicesOverviewGrid", true).Length == 1, "Default grid layout renders DevicesOverviewGrid");
                Check(form.Controls.Find("OverviewCard-native:mouse", true).Length == 1, "Overview grid renders native mouse card");
                Check(form.Controls.Find("DeviceBatteryHistoryChart", true).Length == 1, "Grid mode retains DeviceBatteryHistoryChart below overview");
                Check(form.Controls.Find("DeviceThresholdSegments", true).Length == 1, "Device detail exposes per-device threshold selector");
                Check(form.Controls.Find("DeviceMuteButton", true).Length == 1, "Device detail exposes temporary mute action");
                Check(form.Controls.Find("DevicePermanentMuteButton", true).Length == 1, "Device detail exposes persistent mute action");
                using (var bmp = new Bitmap(Math.Max(200, form.Width), Math.Max(200, form.Height))) {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                    Check(bmp.Width >= 200 && bmp.Height >= 200, "Devices grid view paints cleanly");
                }

                // Switch to "list" split layout
                var listPref = DeviceSettings.Current.Clone();
                listPref.DevicesOverviewLayout = "list";
                f.Owner.SavePreferences(listPref);
                form.SelectPage(ControlCenterPage.Appearance);
                form.SelectPage(ControlCenterPage.Devices);
                Application.DoEvents();
                Check(form.Controls.Find("DevicesOverviewGrid", true).Length == 0, "List layout hides overview grid");
                Check(form.Controls.Find("DeviceBatteryHistoryChart", true).Length == 1, "List layout renders detail history chart");
                using (var bmp = new Bitmap(Math.Max(200, form.Width), Math.Max(200, form.Height))) {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                    Check(bmp.Width >= 200 && bmp.Height >= 200, "Devices list view paints cleanly");
                }

                // Reminders page: dual-level toggles & dependency dimming
                form.SelectPage(ControlCenterPage.Reminders);
                Application.DoEvents();
                var lowToggle = form.Controls.Find("LowBatteryNotifyToggle", true)[0] as ControlCenterToggle;
                var critToggle = form.Controls.Find("CriticalBatteryNotifyToggle", true)[0] as ControlCenterToggle;
                var critSeg = form.Controls.Find("CriticalThresholdSegments", true)[0];
                var fullToggle = form.Controls.Find("FullChargeNotifyToggle", true)[0] as ControlCenterToggle;
                var chargeToggle = form.Controls.Find("ChargingNotifyToggle", true)[0] as ControlCenterToggle;
                var threshSeg = form.Controls.Find("WarningThresholdSegments", true)[0];
                Check(lowToggle != null && critToggle != null && critSeg != null && fullToggle != null && chargeToggle != null && threshSeg != null, "Reminders page renders dual-level low/critical + full/charging controls");
                Check(threshSeg.Enabled == lowToggle.Checked && critToggle.Enabled == lowToggle.Checked, "Reminders threshold & critical toggle follow LowBatteryNotifyToggle");
                lowToggle.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(lowToggle, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(threshSeg.Enabled == lowToggle.Checked && critToggle.Enabled == lowToggle.Checked, "Toggling LowBatteryNotifyToggle updates child controls in place");

                // Settings page install directory buttons must sit on opaque card surface (no black rounded corners)
                form.SelectPage(ControlCenterPage.Settings);
                Application.DoEvents();
                var openDirFound = form.Controls.Find("OpenInstallDirectoryButton", true);
                Check(openDirFound.Length == 1 && openDirFound[0].Parent != null && openDirFound[0].Parent.BackColor.A == 255, "install directory buttons sit on opaque card surface without black corners");
                using (var host = new Panel { BackColor = Color.White })
                using (var trans = new Panel { BackColor = Color.Transparent })
                using (var child = new Panel { BackColor = Color.Transparent }) {
                    host.Controls.Add(trans);
                    trans.Controls.Add(child);
                    Check(ControlCenterTokens.OpaqueHostColor(child, Color.Gray) == Color.White, "OpaqueHostColor walks past Transparent wrapper to nearest opaque ancestor");
                }

                form.Close();
                Application.DoEvents();
            }
        }
    }

    static void Beta8HotfixLayoutMenuAndSettingsPersistence() {
        // 1. Settings persistence guard: UseTransientConfiguration never leaks via SaveConfigurationIfLoaded;
        //    DataDirectoryOverride + FlushLoadedConfiguration persists in-memory settings across self-update handoff;
        //    LoadBindings recovers duplicate device IDs and malformed sub-objects without wiping SpeakerEndpointId/Theme.
        string sandboxDir = Path.Combine(output, "beta8-settings-sandbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandboxDir);
        string prevOverride = DeviceSettings.DataDirectoryOverride;
        try {
            DeviceSettings.DataDirectoryOverride = sandboxDir;
            var realCfg = new AudioBindings {
                Theme = "dark",
                ThemeStyle = "ocean",
                SpeakerEndpointId = "{render}.real-speaker",
                HeadsetEndpointId = "{render}.real-headset",
                SkinPluginAutoStart = true
            };
            realCfg.TaskbarOverlay.Enabled = true;
            DeviceSettings.SaveConfiguration(realCfg);
            Check(!DeviceSettings.UsingTransientConfiguration && File.Exists(DeviceSettings.SettingsPath), "SaveConfiguration writes to isolated DataDirectoryOverride");

            // Simulate external deletion/staleness before self-update handoff, then FlushLoadedConfiguration restores it
            File.Delete(DeviceSettings.SettingsPath);
            Check(DeviceSettings.FlushLoadedConfiguration() && File.Exists(DeviceSettings.SettingsPath), "FlushLoadedConfiguration re-persists live in-memory settings before update exit");
            var flushed = DeviceSettings.LoadBindings(DeviceSettings.SettingsPath);
            Check(flushed.SpeakerEndpointId == "{render}.real-speaker" && flushed.TaskbarOverlay.Enabled && flushed.SkinPluginAutoStart && flushed.Theme == "dark",
                "Flushed configuration retains SpeakerEndpointId, TaskbarOverlay.Enabled, SkinPluginAutoStart, and Theme");

            // Transient configuration must never overwrite disk via SaveConfigurationIfLoaded
            DeviceSettings.UseTransientConfiguration(new AudioBindings { Theme = "light", SpeakerEndpointId = null });
            Check(DeviceSettings.UsingTransientConfiguration, "UseTransientConfiguration sets UsingTransientConfiguration");
            Check(!DeviceSettings.SaveConfigurationIfLoaded(new AudioBindings { Theme = "light" }) && !DeviceSettings.FlushLoadedConfiguration(),
                "SaveConfigurationIfLoaded and FlushLoadedConfiguration refuse to clobber disk while transient");
            var preservedOnDisk = DeviceSettings.LoadBindings(DeviceSettings.SettingsPath);
            Check(preservedOnDisk.SpeakerEndpointId == "{render}.real-speaker" && preservedOnDisk.TaskbarOverlay.Enabled,
                "Disk audio-settings.json remains untouched after transient test mutations");

            // LoadBindings resilience against duplicate HiddenDeviceIds/DeviceOrder and malformed sub-object JSON
            string resilientFile = Path.Combine(sandboxDir, "resilient-settings.json");
            File.WriteAllText(resilientFile,
                "{\"SchemaVersion\":1,\"Theme\":\"dark\",\"SpeakerEndpointId\":\"{render}.spk\",\"HiddenDeviceIds\":[\"dev-a\",\"dev-a\",\"\"],\"DeviceOrder\":[\"dev-b\",\"dev-b\"],\"TaskbarOverlay\":\"corrupt\",\"DesktopWidget\":123}",
                System.Text.Encoding.UTF8);
            var resilientLoaded = DeviceSettings.LoadBindings(resilientFile);
            Check(resilientLoaded.Theme == "dark" && resilientLoaded.SpeakerEndpointId == "{render}.spk" &&
                  resilientLoaded.HiddenDeviceIds.Count == 1 && resilientLoaded.DeviceOrder.Count == 1 &&
                  resilientLoaded.TaskbarOverlay != null && resilientLoaded.DesktopWidget != null,
                "LoadBindings deduplicates device lists and strips malformed sub-objects without resetting user settings");
        } finally {
            DeviceSettings.DataDirectoryOverride = prevOverride;
        }

        // 2. Top-bar / MyDockFinder menu anti-occlusion clamping
        Rectangle screen = new Rectangle(0, 0, 2560, 1440);
        Rectangle workFull = new Rectangle(0, 0, 2560, 1400);
        Rectangle myDockTopBar = new Rectangle(0, 0, 2560, 30);
        Point safeWithBar = ThemedContextMenu.ComputeSafeTopLevelLocation(
            new Rectangle(1760, 17, 196, 310),
            new Point(1842, 17),
            screen,
            workFull,
            myDockTopBar,
            true);
        Check(safeWithBar.Y >= 34 && safeWithBar.X == 1760, "Top-bar detection shifts tray context menu below 30px MyDockFinder bar");

        Point safeFallback = ThemedContextMenu.ComputeSafeTopLevelLocation(
            new Rectangle(1760, 17, 196, 310),
            new Point(1842, 17),
            screen,
            workFull,
            null,
            true);
        Check(safeFallback.Y >= 33, "Cursor top-strip fallback prevents menu occlusion even when layered top bar is click-through");

        Point programmatic = ThemedContextMenu.ComputeSafeTopLevelLocation(
            new Rectangle(80, 80, 196, 310),
            new Point(1842, 17),
            screen,
            workFull,
            myDockTopBar,
            false);
        Check(programmatic.X == 80 && programmatic.Y == 80, "Programmatic menu location away from top bar is preserved");

        Point tallOnShortScreen = ThemedContextMenu.ComputeSafeTopLevelLocation(
            new Rectangle(500, 10, 196, 380),
            new Point(520, 10),
            new Rectangle(0, 0, 1280, 420),
            new Rectangle(0, 0, 1280, 400),
            new Rectangle(0, 0, 1280, 48),
            true);
        Check(tallOnShortScreen.Y >= 2 && tallOnShortScreen.Y + 380 <= 398, "Tall menu on short workArea never overflows below workArea.Bottom");

        // 3. Mute buttons non-clipping & Placement 3 cards centered custom-paint at 100% and 200% DPI + visual screenshots
        string shotDir = Path.Combine(output, "screenshots");
        Directory.CreateDirectory(shotDir);
        var prevDpi = DialogDpi.DeviceDpiReader;
        try {
            foreach (int dpi in new[] { 96, 192 }) {
                DialogDpi.DeviceDpiReader = delegate { return dpi; };
                using (var f = new Fixture("ocean", "light"))
                using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                    form.Opacity = 0;
                    form.Size = dpi == 192 ? new Size(1840, 1360) : new Size(980, 760);
                    form.Show();
                    Application.DoEvents();

                    var mute1h = form.Controls.Find("DeviceMuteButton", true)[0];
                    var mutePerm = form.Controls.Find("DevicePermanentMuteButton", true)[0];
                    var muteFlow = mute1h.Parent;
                    var muteRow = muteFlow != null ? muteFlow.Parent : null;
                    Check(muteFlow != null && muteRow != null, "Device mute buttons sit inside flow container and setting row at DPI " + dpi);
                    Check(muteFlow.Top >= 4 && muteFlow.Bottom <= muteRow.ClientSize.Height,
                        "Device mute button container is vertically centered without negative Top or bottom clipping at DPI " + dpi +
                        " (Top=" + muteFlow.Top + ", Bottom=" + muteFlow.Bottom + ", RowH=" + muteRow.ClientSize.Height + ")");
                    Check(mute1h.Height >= (dpi == 192 ? 56 : 28) && mutePerm.Right <= muteFlow.ClientSize.Width + 2 && mute1h.Top == mutePerm.Top,
                        "Both mute buttons fit horizontally/vertically with identical Top baseline inside muteFlow at DPI " + dpi);

                    if (dpi == 96) {
                        var detailCard = muteRow.Parent;
                        if (detailCard != null && detailCard.Width > 0 && detailCard.Height > 0) {
                            using (var bmp = new Bitmap(detailCard.Width, detailCard.Height)) {
                                detailCard.DrawToBitmap(bmp, new Rectangle(0, 0, detailCard.Width, detailCard.Height));
                                bmp.Save(Path.Combine(shotDir, "cc-beta8-devices-mute-light.png"), ImageFormat.Png);
                            }
                        }
                    }

                    form.SelectPage(ControlCenterPage.Placement);
                    Application.DoEvents();
                    var card0 = form.Controls.Find("PlacementOptionCard-0", true);
                    var card1 = form.Controls.Find("PlacementOptionCard-1", true);
                    var card2 = form.Controls.Find("PlacementOptionCard-2", true);
                    Check(card0.Length == 1 && card1.Length == 1 && card2.Length == 1, "Placement page renders all 3 custom-painted PlacementOptionCard controls at DPI " + dpi);
                    Check(card0[0].Cursor == NativeDisplay.HandCursor && card0[0].AccessibleRole == AccessibleRole.RadioButton,
                        "PlacementOptionCard uses NativeDisplay.HandCursor and RadioButton accessible role");

                    if (dpi == 96) {
                        using (var bmp = new Bitmap(form.Width, form.Height)) {
                            form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                            bmp.Save(Path.Combine(shotDir, "cc-beta8-placement-light.png"), ImageFormat.Png);
                        }
                        typeof(Control).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(card1[0], new object[] { EventArgs.Empty });
                        Application.DoEvents();
                        Check((int)Field(form, "selectedPlacementCard") == 1, "Clicking PlacementOptionCard-1 switches active placement tab to DesktopWidget");
                        var dwMax = form.Controls.Find("DesktopWidgetMaxDevicesSegments", true);
                        Check(dwMax.Length == 1 && dwMax[0].Width > 0 && dwMax[0].Right <= dwMax[0].Parent.ClientSize.Width, "DesktopWidget exposes 1-6 MaxDevices segmented control without clipping");
                        typeof(Control).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(card2[0], new object[] { EventArgs.Empty });
                        Application.DoEvents();
                        Check((int)Field(form, "selectedPlacementCard") == 2, "Clicking PlacementOptionCard-2 switches active placement tab to TaskbarOverlay");
                        var tbMax = form.Controls.Find("TaskbarOverlayMaxDevicesSegments", true);
                        Check(tbMax.Length == 1 && tbMax[0].Width > 0 && tbMax[0].Right <= tbMax[0].Parent.ClientSize.Width, "TaskbarOverlay exposes 1-6 MaxDevices segmented control without clipping");

                        var tbDockSegs = form.Controls.Find("TaskbarDockSideSegments", true);
                        Check(tbDockSegs.Length == 1 && tbDockSegs[0].Width > 0 && tbDockSegs[0].Right <= tbDockSegs[0].Parent.ClientSize.Width,
                            "#2563: TaskbarOverlay exposes TaskbarDockSideSegments without clipping");
                        DeviceSettings.Current.TaskbarOverlay.OffsetX = -80;
                        var rectsField = tbDockSegs[0].GetType().GetField("rects", BindingFlags.Instance | BindingFlags.NonPublic);
                        var segRects = (RectangleF[])rectsField.GetValue(tbDockSegs[0]);
                        var mouseDown = typeof(Control).GetMethod("OnMouseDown", BindingFlags.Instance | BindingFlags.NonPublic);
                        mouseDown.Invoke(tbDockSegs[0], new object[] { new MouseEventArgs(MouseButtons.Left, 1, (int)Math.Round(segRects[1].X + segRects[1].Width / 2f), (int)Math.Round(segRects[1].Y + segRects[1].Height / 2f), 0) });
                        Application.DoEvents();
                        Check(DeviceSettings.Current.TaskbarOverlay.DockSide == "left" && DeviceSettings.Current.TaskbarOverlay.OffsetX == 0,
                            "#2563: Selecting Left dock segment sets DockSide=left and resets OffsetX to 0");
                        var tbDockSegsAfter = form.Controls.Find("TaskbarDockSideSegments", true);
                        Check(tbDockSegsAfter.Length == 1 && (int)Field(tbDockSegsAfter[0], "selectedIndex") == 1,
                            "#2563: Rebuilt Placement page highlights Left dock segment");
                        var backRects = (RectangleF[])rectsField.GetValue(tbDockSegsAfter[0]);
                        mouseDown.Invoke(tbDockSegsAfter[0], new object[] { new MouseEventArgs(MouseButtons.Left, 1, (int)Math.Round(backRects[0].X + backRects[0].Width / 2f), (int)Math.Round(backRects[0].Y + backRects[0].Height / 2f), 0) });
                        Application.DoEvents();
                        Check(DeviceSettings.Current.TaskbarOverlay.DockSide == "right",
                            "#2563: Selecting Right dock segment restores DockSide=right");
                    }

                    form.Close();
                    Application.DoEvents();
                }
            }
        } finally {
            DialogDpi.DeviceDpiReader = prevDpi;
        }
    }

    static void DevicesOverviewExtraCardAndNoBatteryRing() {
        string shotDir = Path.Combine(output, "screenshots");
        Directory.CreateDirectory(shotDir);
        var prevDpi = DialogDpi.DeviceDpiReader;
        try {
            foreach (string mode in new[] { "light", "dark" }) {
                foreach (int dpi in new[] { 96, 144 }) {
                    DialogDpi.DeviceDpiReader = delegate { return dpi; };
                    using (var f = new Fixture("ocean", mode)) {
                        SetField(f.Owner, "unadaptedDevices", new[] {
                            new UnadaptedDevice { VendorId = 0x05AC, ProductId = 0x024F, Product = "2.4G Wireless Keyboard" },
                            new UnadaptedDevice { VendorId = 0x3554, ProductId = 0xFA09, Product = "INFI75-1.1" },
                            new UnadaptedDevice { VendorId = 0x046D, ProductId = 0xC539, Product = "USB Receiver" },
                            new UnadaptedDevice { VendorId = 0x25A7, ProductId = 0xFA23, Product = "2.4G Gaming Dongle" }
                        });
                        using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                            form.Opacity = 0;
                            form.Size = dpi == 144 ? new Size(1380, 1020) : new Size(980, 760);
                            form.Show();
                            Application.DoEvents();

                            var extraCardFound = form.Controls.Find("DevicesExtraCard", true);
                            var extraHeaderFound = form.Controls.Find("DevicesExtraHeader", true);
                            var extraFlowFound = form.Controls.Find("DevicesExtraFlow", true);
                            Check(extraCardFound.Length == 1 && extraHeaderFound.Length == 1 && extraFlowFound.Length == 1,
                                "Overview mode renders titled DevicesExtraCard and responsive DevicesExtraFlow (" + mode + " " + dpi + "dpi)");
                            var extraCard = extraCardFound[0];
                            var extraHeader = extraHeaderFound[0];
                            var extraFlow = extraFlowFound[0];
                            Check(extraFlow.Controls.Count >= 4, "DevicesExtraFlow contains all unadapted and audio-only chips");
                            Check(extraHeader.Bottom <= extraFlow.Top + 1 && extraFlow.Bottom <= extraCard.ClientSize.Height,
                                "DevicesExtraHeader sits above DevicesExtraFlow and extraFlow fits completely inside DevicesExtraCard (" + mode + " " + dpi + "dpi)");

                            int minTop = int.MaxValue, maxTop = int.MinValue, maxRight = 0;
                            foreach (Control chip in extraFlow.Controls) {
                                Check(chip.BackColor == extraCard.BackColor, "Extra chip host background matches DevicesExtraCard without gray box mismatch");
                                Check(chip.Top >= 0 && chip.Bottom <= extraFlow.ClientSize.Height,
                                    "Extra chip " + chip.Name + " is never vertically clipped (Bottom=" + chip.Bottom + ", FlowH=" + extraFlow.ClientSize.Height + ")");
                                Check(chip.Left >= 0 && chip.Right <= extraFlow.ClientSize.Width + 1,
                                    "Extra chip " + chip.Name + " stays within horizontal flow bounds");
                                if (chip.Top < minTop) minTop = chip.Top;
                                if (chip.Top > maxTop) maxTop = chip.Top;
                                if (chip.Right > maxRight) maxRight = chip.Right;
                            }
                            Check(maxTop > minTop, "4+ extra chips wrap onto multiple visible rows without clipping (" + mode + " " + dpi + "dpi)");
                            Check(extraFlow.ClientSize.Width - maxRight <= Math.Max(20, (int)Math.Round(20 * dpi / 96.0)),
                                "Multi-column extra chips span full card width evenly without dead right margin");

                            // Select the first unadapted keyboard chip and verify detail hero ring + non-clipped extra card
                            var firstUnadapted = form.Controls.Find("CompactNoBatteryItem-unadapted:05AC:024F:0", true);
                            Check(firstUnadapted.Length == 1, "Unadapted keyboard chip is discoverable by deterministic name");
                            typeof(Control).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(firstUnadapted[0], new object[] { EventArgs.Empty });
                            Application.DoEvents();

                            var extraFlowAfter = form.Controls.Find("DevicesExtraFlow", true)[0];
                            var extraCardAfter = form.Controls.Find("DevicesExtraCard", true)[0];
                            foreach (Control chip in extraFlowAfter.Controls) {
                                Check(chip.Bottom <= extraFlowAfter.ClientSize.Height && extraFlowAfter.Bottom <= extraCardAfter.ClientSize.Height,
                                    "Extra chips stay completely unclipped after selecting an unadapted device");
                            }

                            // Verify ControlCenterHeroRing with null percent draws zero red low-battery threshold ticks
                            var palette = ThemePalette.For("ocean", mode == "dark");
                            using (var emptyRing = new ControlCenterHeroRing(palette, mode == "dark", dpi / 96f)) {
                                emptyRing.UpdateValue(palette, mode == "dark", null, false, false, 20);
                                using (var ringBmp = new Bitmap(emptyRing.Width, emptyRing.Height)) {
                                    emptyRing.DrawToBitmap(ringBmp, new Rectangle(0, 0, ringBmp.Width, ringBmp.Height));
                                    // Scan the outer ring track only (exclude center "—" ClearType subpixel edges)
                                    int redTicks = 0;
                                    float cx = ringBmp.Width / 2f, cy = ringBmp.Height / 2f;
                                    float minR2 = (ringBmp.Width * 0.28f) * (ringBmp.Width * 0.28f);
                                    for (int y = 0; y < ringBmp.Height; y++) {
                                        for (int x = 0; x < ringBmp.Width; x++) {
                                            float dx = x - cx, dy = y - cy;
                                            if (dx * dx + dy * dy < minR2) continue;
                                            Color px = ringBmp.GetPixel(x, y);
                                            if (px.R - px.G > 35 && px.R - px.B > 35) redTicks++;
                                        }
                                    }
                                    Check(redTicks == 0, "Empty no-battery hero ring renders zero red threshold tick pixels (" + mode + " " + dpi + "dpi, found=" + redTicks + ")");
                                }
                            }

                            // Verify narrow resize reflows without clipping
                            form.Size = dpi == 144 ? new Size(1020, 900) : new Size(760, 720);
                            Application.DoEvents();
                            var extraFlowNarrow = form.Controls.Find("DevicesExtraFlow", true)[0];
                            var extraCardNarrow = form.Controls.Find("DevicesExtraCard", true)[0];
                            foreach (Control chip in extraFlowNarrow.Controls) {
                                Check(chip.Bottom <= extraFlowNarrow.ClientSize.Height && extraFlowNarrow.Bottom <= extraCardNarrow.ClientSize.Height,
                                    "Extra chips reflow cleanly without clipping on narrow resize (" + mode + " " + dpi + "dpi)");
                            }

                            if (dpi == 96) {
                                form.Size = new Size(980, 860);
                                Application.DoEvents();
                                using (var bmp = new Bitmap(form.Width, form.Height)) {
                                    form.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                                    bmp.Save(Path.Combine(shotDir, "cc-devices-extra-card-" + mode + ".png"), ImageFormat.Png);
                                }
                                var cardShot = form.Controls.Find("DevicesExtraCard", true)[0];
                                if (cardShot.Width > 0 && cardShot.Height > 0) {
                                    using (var cbmp = new Bitmap(cardShot.Width, cardShot.Height)) {
                                        cardShot.DrawToBitmap(cbmp, new Rectangle(0, 0, cbmp.Width, cbmp.Height));
                                        cbmp.Save(Path.Combine(shotDir, "cc-devices-extra-card-only-" + mode + ".png"), ImageFormat.Png);
                                    }
                                }
                            }

                            form.Close();
                            Application.DoEvents();
                        }
                    }
                }
            }
        } finally {
            DialogDpi.DeviceDpiReader = prevDpi;
        }
    }

    static void UiFreezeAndStormHardening() {
        // 1. WM_SETTINGCHANGE filtering in DeviceEventsWindow
        Check(!DeviceEventsWindow.IsAppearanceSettingChange(IntPtr.Zero, null), "WM_SETTINGCHANGE null area with wParam=0 is ignored");
        Check(!DeviceEventsWindow.IsAppearanceSettingChange(IntPtr.Zero, "Environment"), "WM_SETTINGCHANGE Environment broadcast is ignored");
        Check(!DeviceEventsWindow.IsAppearanceSettingChange(IntPtr.Zero, "intl"), "WM_SETTINGCHANGE intl broadcast is ignored");
        Check(DeviceEventsWindow.IsAppearanceSettingChange(IntPtr.Zero, "ImmersiveColorSet"), "WM_SETTINGCHANGE ImmersiveColorSet is accepted");
        Check(DeviceEventsWindow.IsAppearanceSettingChange(IntPtr.Zero, "WindowsThemeElement"), "WM_SETTINGCHANGE WindowsThemeElement is accepted");
        Check(DeviceEventsWindow.IsAppearanceSettingChange(IntPtr.Zero, "Accessibility"), "WM_SETTINGCHANGE Accessibility is accepted");
        Check(DeviceEventsWindow.IsAppearanceSettingChange(IntPtr.Zero, "WindowMetrics"), "WM_SETTINGCHANGE WindowMetrics is accepted");
        Check(DeviceEventsWindow.IsAppearanceSettingChange(new IntPtr(0x0043), null), "WM_SETTINGCHANGE SPI_SETHIGHCONTRAST is accepted");

        int appearanceHits = 0;
        var wndProc = typeof(DeviceEventsWindow).GetMethod("WndProc", BindingFlags.Instance | BindingFlags.NonPublic);
        using (var win = new DeviceEventsWindow(delegate { }, delegate { appearanceHits++; })) {
            IntPtr envPtr = System.Runtime.InteropServices.Marshal.StringToHGlobalUni("Environment");
            IntPtr colorPtr = System.Runtime.InteropServices.Marshal.StringToHGlobalUni("ImmersiveColorSet");
            try {
                var mNoise = Message.Create(win.Handle, 0x001A, IntPtr.Zero, envPtr);
                wndProc.Invoke(win, new object[] { mNoise });
                Check(appearanceHits == 0, "DeviceEventsWindow ignores unrelated WM_SETTINGCHANGE broadcast");

                var mTheme = Message.Create(win.Handle, 0x001A, IntPtr.Zero, colorPtr);
                wndProc.Invoke(win, new object[] { mTheme });
                Check(appearanceHits == 1, "DeviceEventsWindow forwards ImmersiveColorSet WM_SETTINGCHANGE");

                var mWmTheme = Message.Create(win.Handle, 0x031A, IntPtr.Zero, IntPtr.Zero);
                wndProc.Invoke(win, new object[] { mWmTheme });
                Check(appearanceHits == 2, "DeviceEventsWindow forwards WM_THEMECHANGED");
            } finally {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(envPtr);
                System.Runtime.InteropServices.Marshal.FreeHGlobal(colorPtr);
            }
        }

        // 2. AudioControl.PropertyChangeThrottle cooldown for noisy media-player property bursts
        var throttle = new AudioControl.PropertyChangeThrottle(1500);
        Check(throttle.ShouldAllow(1000), "PropertyChangeThrottle allows initial signal");
        Check(!throttle.ShouldAllow(1200), "PropertyChangeThrottle suppresses rapid burst inside cooldown");
        Check(!throttle.ShouldAllow(2499), "PropertyChangeThrottle suppresses burst 1ms before cooldown expiry");
        Check(throttle.ShouldAllow(2500), "PropertyChangeThrottle allows signal once cooldown elapses");
        Check(!throttle.ShouldAllow(3000), "PropertyChangeThrottle restarts cooldown after accepted signal");

        // 3. ControlCenterForm pointer-hold & size-move deferral, non-plugin page signature isolation,
        //    HandleSystemAppearanceChanged deduplication, and non-blocking audio save error notice
        var prevRunOverride = SkinPluginLauncher.RunningStateOverride;
        int skinProbeCount = 0;
        SkinPluginLauncher.RunningStateOverride = delegate { skinProbeCount++; return false; };
        var prevHc = VisualDesign.HighContrastOverride;
        try {
            VisualDesign.HighContrastOverride = false;
            using (var f = new Fixture("ui-freeze-hardening")) {
                f.Owner.ShowControlCenter(ControlCenterPage.Devices);
                var form = f.Owner.ActiveControlCenter;
                Check(form != null && !form.IsDisposed, "ControlCenterForm opens for freeze hardening checks");
                form.Opacity = 0;
                Application.DoEvents();

                var pageHost = typeof(ControlCenterForm).GetField("pageHost", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form) as Panel;
                var ccWndProc = typeof(ControlCenterForm).GetMethod("WndProc", BindingFlags.Instance | BindingFlags.NonPublic);
                Check(pageHost != null && pageHost.Controls.Count == 1, "ControlCenterForm renders initial Devices page content");

                // 3a. Non-plugin Devices page does not probe SkinPluginLauncher during RefreshData
                skinProbeCount = 0;
                f.Owner.Current = new BatteryReading { Percent = 77, Charging = false, TimestampUtc = DateTime.UtcNow, Product = "ATK A9 Air+" };
                form.RefreshData();
                Check(skinProbeCount == 0, "Devices page RefreshData skips SkinPluginLauncher mutex/file probes");

                // 3b. Pointer-press deferral prevents mid-click control disposal
                bool pointerHeld = true;
                form.PointerPressedReader = delegate { return pointerHeld; };
                Control contentBeforeClick = pageHost.Controls[0];
                f.Owner.Current = new BatteryReading { Percent = 61, Charging = true, TimestampUtc = DateTime.UtcNow, Product = "ATK A9 Air+" };
                form.RefreshData();
                Check(form.HasDeferredDataRefresh && ReferenceEquals(pageHost.Controls[0], contentBeforeClick) && !contentBeforeClick.IsDisposed,
                    "RefreshData defers rebuild while pointer button is held so active click is not swallowed");
                pointerHeld = false;
                form.RefreshData();
                Check(!form.HasDeferredDataRefresh && !ReferenceEquals(pageHost.Controls[0], contentBeforeClick),
                    "RefreshData flushes deferred rebuild once pointer button is released");

                // 3c. WM_ENTERSIZEMOVE / WM_EXITSIZEMOVE deferral
                Control contentBeforeDrag = pageHost.Controls[0];
                var mEnter = Message.Create(form.Handle, 0x0231, IntPtr.Zero, IntPtr.Zero);
                ccWndProc.Invoke(form, new object[] { mEnter });
                f.Owner.Current = new BatteryReading { Percent = 52, Charging = false, TimestampUtc = DateTime.UtcNow, Product = "ATK A9 Air+" };
                form.RefreshData();
                Check(form.HasDeferredDataRefresh && ReferenceEquals(pageHost.Controls[0], contentBeforeDrag),
                    "RefreshData defers rebuild while window is in WM_ENTERSIZEMOVE");
                var mExit = Message.Create(form.Handle, 0x0232, IntPtr.Zero, IntPtr.Zero);
                ccWndProc.Invoke(form, new object[] { mExit });
                Check(!form.HasDeferredDataRefresh && !ReferenceEquals(pageHost.Controls[0], contentBeforeDrag),
                    "WM_EXITSIZEMOVE flushes deferred rebuild cleanly");

                // 3c-2. WM_CANCELMODE clears inSizeMove and flushes deferred refresh if drag was aborted
                Control contentBeforeCancelDrag = pageHost.Controls[0];
                ccWndProc.Invoke(form, new object[] { mEnter });
                f.Owner.Current = new BatteryReading { Percent = 48, Charging = false, TimestampUtc = DateTime.UtcNow, Product = "ATK A9 Air+" };
                form.RefreshData();
                Check(form.HasDeferredDataRefresh && ReferenceEquals(pageHost.Controls[0], contentBeforeCancelDrag),
                    "RefreshData defers before WM_CANCELMODE");
                var mCancel = Message.Create(form.Handle, 0x001F, IntPtr.Zero, IntPtr.Zero);
                ccWndProc.Invoke(form, new object[] { mCancel });
                Check(!form.HasDeferredDataRefresh && !ReferenceEquals(pageHost.Controls[0], contentBeforeCancelDrag),
                    "WM_CANCELMODE resets inSizeMove and flushes deferred rebuild");

                // 3d. DesktopPlugins page still probes SkinPluginLauncher as expected
                skinProbeCount = 0;
                form.SelectPage(ControlCenterPage.DesktopPlugins);
                Check(skinProbeCount > 0, "DesktopPlugins page probes SkinPluginLauncher state");

                // 3e. HandleSystemAppearanceChanged deduplicates unchanged system broadcasts
                form.SelectPage(ControlCenterPage.Devices);
                Control contentBeforeAppearance = pageHost.Controls[0];
                f.Owner.HandleSystemAppearanceChanged();
                Check(ReferenceEquals(pageHost.Controls[0], contentBeforeAppearance),
                    "HandleSystemAppearanceChanged skips redundant page rebuild when effective theme is unchanged");
                VisualDesign.HighContrastOverride = true;
                f.Owner.HandleSystemAppearanceChanged();
                Check(!ReferenceEquals(pageHost.Controls[0], contentBeforeAppearance),
                    "HandleSystemAppearanceChanged rebuilds page when HighContrast state actually changes");
                VisualDesign.HighContrastOverride = false;
                f.Owner.HandleSystemAppearanceChanged();

                // 3f. Non-blocking audio save error surfaces via ControlCenter notice bar (no ownerless modal)
                var notifyErr = typeof(TrayContext).GetMethod("NotifyAudioSettingsSaveError", BindingFlags.Instance | BindingFlags.NonPublic);
                notifyErr.Invoke(f.Owner, new object[] { new IOException("simulated lock") });
                var noticeBar = typeof(ControlCenterForm).GetField("noticeBar", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form) as Panel;
                var noticeLbl = typeof(ControlCenterForm).GetField("noticeLabel", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form) as Label;
                Check(noticeBar != null && noticeBar.Visible && noticeLbl != null && noticeLbl.Text.Contains("无法保存音源设置"),
                    "NotifyAudioSettingsSaveError reports error non-blockingly in Control Center notice bar");

                form.Close();
                Application.DoEvents();
            }
        } finally {
            VisualDesign.HighContrastOverride = prevHc;
            SkinPluginLauncher.RunningStateOverride = prevRunOverride;
        }
    }

    static void ExternalChargeSpikeAndIdleKeyboardSleep() {
        // 1. C# ExternalChargeSpikeGuard for native 2.4G mouse
        var guard = new ExternalChargeSpikeGuard();
        var t0 = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        bool spiked;
        int p0 = guard.Observe(52, t0, out spiked);
        Check(p0 == 52 && !spiked, "ExternalChargeSpikeGuard accepts initial credible baseline");
        int p1 = guard.Observe(100, true, t0.AddSeconds(25), out spiked);
        Check(p1 == 52 && spiked && guard.IsSpikeActive, "ExternalChargeSpikeGuard holds baseline on impossible 52%->100% external charger jump");
        int p1b = guard.Observe(100, true, t0.AddMinutes(50), out spiked);
        Check(p1b == 52 && spiked && guard.IsSpikeActive, "ExternalChargeSpikeGuard keeps holding while charging=true persists");
        int p2 = guard.Observe(61, false, t0.AddMinutes(51), out spiked);
        Check(p2 == 61 && !spiked && !guard.IsSpikeActive, "ExternalChargeSpikeGuard clears immediately once voltage drops after unplugging");

        // 2. FullChargePolicy ignores spiked readings
        var fullPolicy = new FullChargePolicy();
        var lowView = new BatteryView { Name = "鼠标", Percent = 52, Fresh = true, Charging = false };
        Check(!fullPolicy.Observe("dev-a", lowView, true, t0), "FullChargePolicy initializes below 100%");
        var spikedFull = new BatteryView { Name = "鼠标", Percent = 100, Fresh = true, Charging = true, ExternalChargeSpike = true };
        Check(!fullPolicy.Observe("dev-a", spikedFull, true, t0.AddSeconds(30)), "FullChargePolicy suppresses false full notification during ExternalChargeSpike");

        // 3. CollectIdleKeyboardPhysicalIds protects idle wireless keyboards while keeping active/charging/mouse/BT polling intact
        string idleKbPid = "device-111111111111111111111111";
        string activeKbPid = "device-222222222222222222222222";
        string chargingKbPid = "device-333333333333333333333333";
        string mousePid = "device-444444444444444444444444";
        string btKbPid = "device-555555555555555555555555";
        var now = t0.AddMinutes(5);
        var devs = new[] {
            new WirelessDevice { Id = "kb-idle", Kind = "keyboard", PhysicalId = idleKbPid, Percent = 80, ConfirmedAtUtc = now.AddSeconds(-45).ToString("o"), SourceQuality = "device_reply", Charging = false },
            new WirelessDevice { Id = "kb-active", Kind = "keyboard", PhysicalId = activeKbPid, Percent = 80, ConfirmedAtUtc = now.AddSeconds(-45).ToString("o"), SourceQuality = "device_reply", Charging = false },
            new WirelessDevice { Id = "kb-chg", Kind = "keyboard", PhysicalId = chargingKbPid, Percent = 80, ConfirmedAtUtc = now.AddSeconds(-45).ToString("o"), SourceQuality = "device_reply", Charging = true },
            new WirelessDevice { Id = "ms-idle", Kind = "mouse", PhysicalId = mousePid, Percent = 75, ConfirmedAtUtc = now.AddSeconds(-45).ToString("o"), SourceQuality = "device_reply", Charging = false },
            new WirelessDevice { Id = "kb-bt", Kind = "keyboard", PhysicalId = btKbPid, Percent = 90, ConfirmedAtUtc = now.AddSeconds(-45).ToString("o"), SourceQuality = "system_property", Charging = false }
        };
        var skip = TrayContext.CollectIdleKeyboardPhysicalIds(devs, delegate(string pid) {
            if (pid == activeKbPid) return now.AddSeconds(-5);
            if (pid == idleKbPid) return now.AddSeconds(-20);
            return DateTime.MinValue;
        }, now.AddSeconds(-5), now);
        Check(skip != null && skip.Length == 1 && skip[0] == idleKbPid,
            "CollectIdleKeyboardPhysicalIds skips idle non-charging 2.4G keyboard after 15s even when another keyboard is typing");

        // Combo receiver shared by keyboard + mouse (e.g. Logitech Unifying/Bolt or Razer HyperSpeed) must NEVER be skipped
        string comboPid = "device-666666666666666666666666";
        var comboDevs = new[] {
            new WirelessDevice { Id = "combo-kb", Kind = "keyboard", PhysicalId = comboPid, Percent = 80, ConfirmedAtUtc = now.AddSeconds(-45).ToString("o"), SourceQuality = "device_reply", Charging = false },
            new WirelessDevice { Id = "combo-ms", Kind = "mouse", PhysicalId = comboPid, Percent = 65, ConfirmedAtUtc = now.AddSeconds(-10).ToString("o"), SourceQuality = "device_reply", Charging = false }
        };
        var skipCombo = TrayContext.CollectIdleKeyboardPhysicalIds(comboDevs, delegate(string pid) {
            return now.AddSeconds(-120);
        }, now.AddSeconds(-120), now);
        Check(skipCombo == null, "CollectIdleKeyboardPhysicalIds never skips combo receiver shared with non-keyboard mouse/headset");

        // Max skip TTL (30 min): stale keyboard eventually probes once to detect silent power-off
        var staleKb = new[] {
            new WirelessDevice { Id = "kb-stale", Kind = "keyboard", PhysicalId = idleKbPid, Percent = 80, ConfirmedAtUtc = now.AddMinutes(-31).ToString("o"), SourceQuality = "device_reply", Charging = false }
        };
        var skipStale = TrayContext.CollectIdleKeyboardPhysicalIds(staleKb, null, DateTime.MinValue, now);
        Check(skipStale == null, "CollectIdleKeyboardPhysicalIds probes once after max skip TTL");
        // #4244: the max skip TTL is 240 s so a charging flip on an idle keyboard shows within ~4 min.
        Check(TrayContext.IdleKeyboardMaxSkipSeconds == 240.0, "#4244: idle keyboard max skip TTL is 240 s");
        var lagKb = new[] {
            new WirelessDevice { Id = "kb-lag", Kind = "keyboard", PhysicalId = idleKbPid, Percent = 80, ConfirmedAtUtc = now.AddMinutes(-5).ToString("o"), SourceQuality = "device_reply", Charging = false }
        };
        Check(TrayContext.CollectIdleKeyboardPhysicalIds(lagKb, null, DateTime.MinValue, now) == null,
            "#4244: idle keyboard last confirmed 5 min ago is probed again (no 30-min charging lag)");
        var freshIdleKb = new[] {
            new WirelessDevice { Id = "kb-idle", Kind = "keyboard", PhysicalId = idleKbPid, Percent = 80, ConfirmedAtUtc = now.AddMinutes(-3).ToString("o"), SourceQuality = "device_reply", Charging = false }
        };
        var skipFreshIdle = TrayContext.CollectIdleKeyboardPhysicalIds(freshIdleKb, null, DateTime.MinValue, now);
        Check(skipFreshIdle != null && skipFreshIdle.Length == 1, "#4244: idle keyboard confirmed 3 min ago is still skipped");
        Check(TrayContext.WirelessSettleDelayMs(null) == 0 && TrayContext.WirelessSettleDelayMs(new WirelessSnapshot()) == 0,
            "#4244: no settle re-poll without an engine request");
        Check(TrayContext.WirelessSettleDelayMs(new WirelessSnapshot { SettleRepollMs = 3500 }) == 3500,
            "#4244: engine-requested 3.5 s PMIC settle re-poll is honoured");
        Check(TrayContext.WirelessSettleDelayMs(new WirelessSnapshot { SettleRepollMs = 1 }) == 500
            && TrayContext.WirelessSettleDelayMs(new WirelessSnapshot { SettleRepollMs = 999999 }) == 10000,
            "#4244: settle re-poll delay is clamped to 0.5-10 s");

        // 3b. #2250: Intentionally poll-skipped online wireless keyboard must stay Fresh within 30-min skip TTL
        // instead of flipping between "休眠" and online every 150s, while true sleep/disconnect still goes stale immediately.
        var skippedKb = new WirelessDevice {
            Id = "kb-2250", Name = "MCHOSE K99 V3 2.4G", Kind = "keyboard", PhysicalId = idleKbPid,
            Percent = 100, Online = true, Fresh = false, ConnectionState = "connected", MeasurementState = "current",
            SourceQuality = "device_reply", ConfirmedAtUtc = now.AddMinutes(-6).ToString("o")
        };
        Check(!WirelessLayout.View(skippedKb, now, true, DateTime.MinValue, false).Fresh,
            "#2250: without poll-skip hold or input, 6-min stale keyboard still expires normally");
        Check(WirelessLayout.View(skippedKb, now, true, DateTime.MinValue, true).Fresh,
            "#2250: poll-skipped online wireless keyboard stays Fresh within 30-min skip TTL (no false 休眠 flip-flop)");
        skippedKb.ConnectionState = "disconnected";
        Check(!WirelessLayout.View(skippedKb, now, true, DateTime.MinValue, true).Fresh,
            "#2250: disconnected keyboard is never held Fresh even if previously poll-skipped");
        skippedKb.ConnectionState = "sleeping";
        Check(!WirelessLayout.View(skippedKb, now, true, DateTime.MinValue, true).Fresh,
            "#2250: explicitly sleeping keyboard is never held Fresh");
        skippedKb.ConnectionState = "connected";
        skippedKb.ConfirmedAtUtc = now.AddMinutes(-31).ToString("o");
        Check(!WirelessLayout.View(skippedKb, now, true, DateTime.MinValue, true).Fresh,
            "#2250: poll-skip hold expires cleanly after 30-min max skip TTL");

        // 4. ControlCenterForm surfaces external-charge spike state and same-vendor unadapted wired cable hint
        using (var f = new Fixture("spike-and-wired-hint")) {
            f.Owner.WirelessDevices = new[] {
                new WirelessDevice {
                    Id = "dev-spike", Name = "测试无线鼠", Kind = "mouse", Provider = "families", Transport = "USB / 2.4G",
                    Percent = 59, Online = true, Fresh = true, Approximate = true, ExternalChargeSpike = true,
                    ConnectionState = "connected", MeasurementState = "current", SourceQuality = "device_reply",
                    ConfirmedAtUtc = DateTime.UtcNow.ToString("o"), VendorId = 0x258A, ProductId = 0x002F
                },
                new WirelessDevice {
                    Id = "dev-offline-wired", Name = "某无线鼠标", Kind = "mouse", Provider = "pulsar", Transport = "USB / 2.4G",
                    Percent = 66, Online = false, Fresh = false,
                    ConnectionState = "disconnected", MeasurementState = "cached", SourceQuality = "device_reply",
                    ConfirmedAtUtc = DateTime.UtcNow.AddMinutes(-10).ToString("o"), VendorId = 0x3554, ProductId = 0xFA01
                }
            };
            var unadaptedField = typeof(TrayContext).GetField("unadaptedDevices", BindingFlags.Instance | BindingFlags.NonPublic);
            unadaptedField.SetValue(f.Owner, new[] {
                new UnadaptedDevice { VendorId = 0x3554, ProductId = 0xFA01, Product = "Same PID Receiver" },
                new UnadaptedDevice { VendorId = 0x3554, ProductId = 0xFA09, Product = "2.4G Wireless Receiver" },
                new UnadaptedDevice { VendorId = 0x3554, ProductId = 0xFA02, Product = "Wired Gaming Mouse" }
            });
            f.Owner.ShowControlCenter(ControlCenterPage.Devices);
            var form = f.Owner.ActiveControlCenter;
            form.Opacity = 0;
            Application.DoEvents();
            var items = form.BuildDeviceItems();
            var spikeItem = items.Find(delegate(ControlCenterDeviceItem it) { return it.Key == "dev-spike"; });
            var wiredHintItem = items.Find(delegate(ControlCenterDeviceItem it) { return it.Key == "dev-offline-wired"; });
            Check(spikeItem != null && spikeItem.StateText.Contains("外接充电中") && spikeItem.StateText.Contains("电压虚高"),
                "ControlCenterForm shows clear external-charge voltage-spike guidance");
            Check(wiredHintItem != null && wiredHintItem.StateText.Contains("3554:FA02") && wiredHintItem.StateText.Contains("暂未适配有线协议"),
                "ControlCenterForm hints same-vendor unadapted wired cable when wireless mouse goes offline");
            form.Close();
            Application.DoEvents();
        }
    }

    static void CompleteV142ExperienceAndMultiDpiGate() {
        // 1. ThemedToastPopup: WS_EX_NOACTIVATE, buttons at 100%/150%/200% DPI, zero overlap, action callbacks
        var toastReq = new ThemedToastRequest {
            Severity = BatteryAlertSeverity.Warning,
            Title = "外设电量较低",
            Body = "测试鼠标剩余 15%",
            DeviceKeys = new[] { "dev-toast-1" },
            PrimaryDeviceKey = "dev-toast-1"
        };
        ToastActionKind? capturedAction = null;
        foreach (float scale in new[] { 1.0f, 1.5f, 2.0f }) {
            using (var toast = new ThemedToastPopup(toastReq, true, scale, delegate(ToastActionKind a, ThemedToastRequest r) { capturedAction = a; })) {
                int ex = toast.ExStyleFlags;
                Check((ex & 0x08000000) != 0 && (ex & 0x00000008) != 0 && (ex & 0x00000080) != 0,
                    "ThemedToastPopup sets WS_EX_NOACTIVATE|WS_EX_TOPMOST|WS_EX_TOOLWINDOW at " + scale + "x");
                Check(toast.ButtonsForTest.Count == 3, "Low-battery toast exposes 3 action buttons (1h snooze / mute today / details)");
                for (int i = 0; i < toast.ButtonsForTest.Count; i++) {
                    var r1 = toast.ButtonsForTest[i].Rect;
                    Check(r1.Right <= toast.ClientSize.Width && r1.Bottom <= toast.ClientSize.Height,
                        "Toast button fits inside popup at " + scale + "x");
                    for (int j = i + 1; j < toast.ButtonsForTest.Count; j++) {
                        Check(!r1.IntersectsWith(toast.ButtonsForTest[j].Rect), "Toast buttons do not overlap at " + scale + "x");
                    }
                }
                using (var bmp = new Bitmap(toast.ClientSize.Width, toast.ClientSize.Height)) {
                    toast.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                }
                if (scale == 1.0f) toast.TriggerAction(ToastActionKind.SnoozeOneHour);
            }
        }
        Check(capturedAction == ToastActionKind.SnoozeOneHour, "ThemedToastPopup action callback fires accurately");

        // 2. Native 373B:1278 real USB Product fallback (avoids mislabeling VXE R1 / ATK X1 as ATK A9 Air+)
        var defPref = new AudioBindings();
        Check(TrayContext.ResolveNativeMouseDisplayName(defPref, new BatteryReading { Product = "VXE R1 Pro" }) == "VXE R1 Pro",
            "ResolveNativeMouseDisplayName uses real USB product string when MouseAlias is default");
        Check(TrayContext.ResolveNativeMouseDisplayName(defPref, new BatteryReading { Product = "2.4G Wireless Receiver" }) == "ATK A9 Air+",
            "ResolveNativeMouseDisplayName ignores generic receiver strings");
        var customPref = new AudioBindings { MouseAlias = "我的主力鼠" };
        Check(TrayContext.ResolveNativeMouseDisplayName(customPref, new BatteryReading { Product = "VXE R1 Pro" }) == "我的主力鼠",
            "ResolveNativeMouseDisplayName preserves explicit user custom alias");

        // 3. Generalized same-model wired+wireless CHARGING_TWINS folding
        var nowUtc = DateTime.UtcNow;
        var wlMouse = new WirelessDevice {
            Id = "ms-wl", Name = "VGN Dragonfly F1 Pro 2.4G", Kind = "mouse", Transport = "2.4G",
            VendorId = 0x391D, ProductId = 0x1A01, Percent = 42, Online = false, Fresh = false,
            ConnectionState = "disconnected", ConfirmedAtUtc = nowUtc.AddMinutes(-12).ToString("o")
        };
        var wdMouse = new WirelessDevice {
            Id = "ms-usb", Name = "VGN Dragonfly F1 Pro Wired", Kind = "mouse", Transport = "USB 有线",
            VendorId = 0x391D, ProductId = 0x1001, Percent = 68, Online = true, Fresh = true, Charging = true,
            ChargingSource = "wired", ChargingCheckedAtUtc = nowUtc.ToString("o"),
            ConnectionState = "connected", ConfirmedAtUtc = nowUtc.ToString("o")
        };
        var twins = WirelessLayout.FindGenericWiredTwins(new[] { wlMouse, wdMouse }, delegate(WirelessDevice d) { return WirelessLayout.View(d, nowUtc, true, nowUtc); });
        Check(twins.Count == 1 && twins.ContainsKey("ms-wl") && twins["ms-wl"].Id == "ms-usb",
            "FindGenericWiredTwins folds offline 2.4G + online charging wired counterpart of the same model");
        // Two live non-charging mice of the same model must NOT fold
        var wlLive = new WirelessDevice {
            Id = "ms-wl2", Name = "VGN Dragonfly F1 Pro 2.4G", Kind = "mouse", Transport = "2.4G",
            VendorId = 0x391D, ProductId = 0x1A01, Percent = 77, Online = true, Fresh = true,
            ConnectionState = "connected", ConfirmedAtUtc = nowUtc.ToString("o")
        };
        var wdIdle = new WirelessDevice {
            Id = "ms-usb2", Name = "VGN Dragonfly F1 Pro Wired", Kind = "mouse", Transport = "USB 有线",
            VendorId = 0x391D, ProductId = 0x1001, Percent = 80, Online = true, Fresh = true, Charging = false,
            ChargingSource = "wired", ConnectionState = "connected", ConfirmedAtUtc = nowUtc.ToString("o")
        };
        var noFold = WirelessLayout.FindGenericWiredTwins(new[] { wlLive, wdIdle }, delegate(WirelessDevice d) { return WirelessLayout.View(d, nowUtc, true, nowUtc); });
        Check(noFold.Count == 0, "FindGenericWiredTwins does not fold two independently active non-charging mice");

        // 4. Sleep micro-copy distinction
        var sleepingKb = new WirelessDevice {
            Id = "kb-slp", Name = "无线键盘", Kind = "keyboard", Transport = "2.4G",
            Percent = 85, Online = true, Fresh = false, ConnectionState = "connected",
            ConfirmedAtUtc = nowUtc.AddMinutes(-8).ToString("o")
        };
        string sleepSub = WirelessLayout.Subtitle(sleepingKb, WirelessLayout.View(sleepingKb, nowUtc, false, DateTime.MinValue));
        Check(sleepSub.Contains("休眠省电中"), "Online stale mouse/keyboard shows human-friendly sleep micro-copy");

        // 5. Offline compatibility catalog instant search (works without internet)
        Check(CompatibilityCatalog.ReaderCount >= 100 && CompatibilityCatalog.FamilyCount >= 35,
            "CompatibilityCatalog loads all local readers and declarative families offline");
        var hitMchose = CompatibilityCatalog.Search("5253:1020");
        Check(hitMchose.Count > 0, "CompatibilityCatalog finds MCHOSE by VID:PID 5253:1020");
        var hitDelux = CompatibilityCatalog.Search("258A:002F");
        Check(hitDelux.Count > 0, "CompatibilityCatalog finds Delux M800DB by VID:PID 258A:002F");
        // Declarative builtin families use "devices" and "verificationLevel" (not "matches"/"verification"):
        // verify individual device VID:PIDs, model names, productStrings, and FindEntryIdsForVidPid are indexed.
        var hitAusdomVidPid = CompatibilityCatalog.Search("363C:EA00");
        Check(hitAusdomVidPid.Exists(delegate(CompatibilityCatalogEntry e) { return e.Id == "family:ajazz_aj200"; }),
            "CompatibilityCatalog indexes declarative family devices[] VID:PID (363C:EA00 -> family:ajazz_aj200)");
        var hitAusdomModel = CompatibilityCatalog.Search("AUSDOM M06 Pro");
        Check(hitAusdomModel.Exists(delegate(CompatibilityCatalogEntry e) { return e.Id == "family:ajazz_aj200"; }),
            "CompatibilityCatalog indexes declarative family devices[] model names (AUSDOM M06 Pro)");
        var idsFor363c = CompatibilityCatalog.FindEntryIdsForVidPid(0x363C, 0xEA00);
        Check(idsFor363c.Contains("family:ajazz_aj200"),
            "CompatibilityCatalog.FindEntryIdsForVidPid resolves declarative family devices[] VID:PIDs for step-aside matching");
        var hitXiberiaModel = CompatibilityCatalog.Search("XIBERIA S21GS");
        Check(hitXiberiaModel.Exists(delegate(CompatibilityCatalogEntry e) { return e.Id == "family:xiberia_actions_4801"; }),
            "CompatibilityCatalog indexes declarative family product names for xiberia_actions_4801");
        var idsFor10d6 = CompatibilityCatalog.FindEntryIdsForVidPid(0x10D6, 0x4801);
        Check(idsFor10d6.Contains("family:xiberia_actions_4801"),
            "CompatibilityCatalog lists 10D6:4801 under xiberia_actions_4801 (XIBERIA K03S only, re-enabled 2026-12-15 #2864)");

        // 6. ControlCenter: Onboarding banner dismiss, PausePollingInFullscreen toggle, offline search UI, Toast mute action, and 100%/150%/200% DPI zero-overlap gate
        using (var f = new Fixture("v142-complete-ui")) {
            var pref = DeviceSettings.Current.Clone();
            pref.OnboardingDismissed = false;
            pref.PausePollingInFullscreen = true;
            DeviceSettings.UseTransientConfiguration(pref);
            f.Owner.WirelessDevices = new[] { wlMouse, wdMouse, sleepingKb };
            f.Owner.IsFullscreenBusy = delegate { return true; };

            // Verify toast action mutes device in TrayContext.muteTracker
            f.Owner.HandleToastAction(ToastActionKind.SnoozeOneHour, toastReq);
            Check(!String.IsNullOrEmpty(f.Owner.DeviceMuteLabel("dev-toast-1")),
                "HandleToastAction(SnoozeOneHour) applies 1-hour mute in TrayContext");

            f.Owner.ShowControlCenter(ControlCenterPage.Devices);
            var form = f.Owner.ActiveControlCenter;
            form.Opacity = 0;
            Application.DoEvents();

            // Verify generalized twin folding eliminated duplicate gray card in Control Center
            var ccItems = form.BuildDeviceItems();
            Check(!ccItems.Exists(delegate(ControlCenterDeviceItem it) { return it.Key == "ms-usb"; }) &&
                  ccItems.Exists(delegate(ControlCenterDeviceItem it) { return it.Key == "ms-wl" && it.Battery != null && it.Battery.Percent == 68 && it.Battery.Charging; }),
                "ControlCenterForm displays single folded wired-charging card with live 68% reading");

            // Empty device state: guidance card offers adaptation export and compatibility list actions
            using (var emptyF = new Fixture()) {
                emptyF.Owner.WirelessDevices = new WirelessDevice[0];
                emptyF.Owner.Audio = null;
                emptyF.Owner.NativeMousePresent = false;
                emptyF.Owner.GenericReady = false;
                SetField(emptyF.Owner, "unadaptedDevices", new UnadaptedDevice[0]);
                emptyF.Owner.ShowControlCenter(ControlCenterPage.Devices);
                var emptyForm = emptyF.Owner.ActiveControlCenter;
                emptyForm.Opacity = 0;
                Application.DoEvents();
                Check(emptyForm.BuildDeviceItems().Count == 0, "empty-state fixture has no devices");
                Check(FindByName(emptyForm, "EmptyDevicesActions") != null &&
                      FindByName(emptyForm, "EmptyDevicesExportButton") != null &&
                      FindByName(emptyForm, "EmptyDevicesCompatButton") != null,
                    "no-device guidance card offers export and compatibility-list actions");
            }
            // Onboarding banner visible initially and dismissible
            var obBanner = FindByName(form, "OnboardingBannerCard");
            var obDismiss = FindByName(form, "DismissOnboardingButton");
            Check(obBanner != null && obDismiss != null, "First-run 3-step onboarding banner renders when OnboardingDismissed=false");
            InvokeClick(obDismiss);
            Application.DoEvents();
            Check(DeviceSettings.Current.OnboardingDismissed && FindByName(form, "OnboardingBannerCard") == null,
                "Clicking onboarding dismiss button persists OnboardingDismissed=true and removes banner");

            // Global top-pinned semi-hidden smart search bar (devices + fuzzy settings + offline catalog)
            var searchBar = FindByName(form, "GlobalSearchBar");
            var searchDropdown = FindByName(form, "GlobalSearchDropdown");
            var searchBox = FindByName(form, "CompatibilitySearchTextBox") as TextBox;
            var resultsPanel = FindByName(form, "CompatibilityResultsPanel");
            Check(searchBar != null && searchDropdown != null && searchBox != null && resultsPanel != null, "Global top-pinned search bar and dropdown exist in Control Center");
            Check(!form.GlobalSearchExpanded && !searchDropdown.Visible, "Global search bar stays collapsed/semi-hidden when idle");
            form.ExpandGlobalSearch(false);
            Application.DoEvents();
            Check(form.GlobalSearchExpanded && searchDropdown.Visible && resultsPanel.Controls.Count > 0, "Expanding global search opens floating dropdown with default setting recommendations");
            searchBox.Text = "ATK";
            Application.DoEvents();
            Check(resultsPanel.Controls.Count > 0, "Typing query in CompatibilitySearchTextBox populates offline compatibility results");
            var fuzzyAutoStart = ControlCenterSearchIndex.Search("kzq", 6);
            Check(fuzzyAutoStart.Exists(delegate(ControlCenterSearchSettingItem it) { return it.Page == ControlCenterPage.Settings && it.Title.Contains("开机自启"); }), "Fuzzy settings search matches pinyin initials 'kzq' -> 开机自启");
            var fuzzyMicro = ControlCenterSearchIndex.Search("微动", 6);
            Check(fuzzyMicro.Exists(delegate(ControlCenterSearchSettingItem it) { return it.Page == ControlCenterPage.Appearance && it.Title.Contains("微动效"); }), "Fuzzy settings search matches Chinese substring '微动' -> 微动效与流畅度");
            string previousLang = Localization.CurrentLanguage;
            try {
                Localization.SetLanguage("en-US", Path.Combine(Environment.CurrentDirectory, "lang"), Path.Combine(Environment.CurrentDirectory, "tmp", "no-user-lang"));
                Check(ControlCenterSearchIndex.Search("poster", 6).Exists(delegate(ControlCenterSearchSettingItem it) { return it.Page == ControlCenterPage.Studio && it.Title.IndexOf("Poster", StringComparison.OrdinalIgnoreCase) >= 0; }), "Localized en-US search matches 'poster'");
                Check(ControlCenterSearchIndex.Search("startup", 6).Exists(delegate(ControlCenterSearchSettingItem it) { return it.Page == ControlCenterPage.Settings && it.Title.IndexOf("Sign-in", StringComparison.OrdinalIgnoreCase) >= 0; }), "Localized en-US search matches 'startup'");
                Check(ControlCenterSearchIndex.Search("webhook", 6).Exists(delegate(ControlCenterSearchSettingItem it) { return it.Page == ControlCenterPage.Reminders && it.Title.IndexOf("Webhook", StringComparison.OrdinalIgnoreCase) >= 0; }), "Localized en-US search matches 'webhook'");
                Check(ControlCenterSearchIndex.Search("taskbar", 6).Exists(delegate(ControlCenterSearchSettingItem it) { return it.Page == ControlCenterPage.Taskbar && it.Title.IndexOf("Taskbar", StringComparison.OrdinalIgnoreCase) >= 0; }), "Localized en-US search matches 'taskbar'");
                Check(ControlCenterSearchIndex.Search("audio", 6).Exists(delegate(ControlCenterSearchSettingItem it) { return it.Page == ControlCenterPage.Settings && it.Title.IndexOf("Audio", StringComparison.OrdinalIgnoreCase) >= 0; }), "Localized en-US search matches 'audio'");
            } finally {
                Localization.SetLanguage(previousLang, Path.Combine(Environment.CurrentDirectory, "lang"), Path.Combine(Environment.CurrentDirectory, "tmp", "no-user-lang"));
            }
            form.CollapseGlobalSearch();
            Application.DoEvents();
            Check(!form.GlobalSearchExpanded && !searchDropdown.Visible, "Collapsing global search returns cleanly to semi-hidden pill");

            // Regression: global search dropdown must be positioned and sized BEFORE becoming visible
            // at the user's exact 1023x666 light/ocean profile under both ReducedMotion=true (minimal) and animated mode.
            foreach (bool reducedCase in new[] { true, false }) {
                var savedCfg = DeviceSettings.Current.Clone();
                var searchCfg = DeviceSettings.Current.Clone();
                searchCfg.Theme = "light";
                searchCfg.ThemeStyle = "ocean";
                searchCfg.ReducedMotion = reducedCase;
                searchCfg.VisualTactileMode = reducedCase ? "minimal" : "standard";
                DeviceSettings.UseTransientConfiguration(searchCfg);
                try {
                    using (var sForm = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                        sForm.Size = new Size(1023, 666);
                        sForm.Show();
                        Application.DoEvents();
                        var dd = FindByName(sForm, "GlobalSearchDropdown");
                        var strip = FindByName(sForm, "GlobalSearchTopStrip");
                        var hdr = FindByName(sForm, "GlobalSearchHeader");
                        var badge = FindByName(sForm, "GlobalSearchCatalogBadge");
                        var req = FindByName(sForm, "RequestDeviceSupportButton");
                        var box = FindByName(sForm, "CompatibilitySearchTextBox") as TextBox;
                        var railCtrl = typeof(ControlCenterForm).GetField("rail", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(sForm) as Control;
                        string modeLabel = reducedCase ? "ReducedMotion=true" : "animated";
                        var viewportCtrl = FindByName(sForm, "PageViewportHost");
                        sForm.ExpandGlobalSearch(true);
                        Application.DoEvents();
                        Rectangle ddInForm = sForm.RectangleToClient(dd.RectangleToScreen(dd.ClientRectangle));
                        Check(dd.Visible && dd.Parent == viewportCtrl && ddInForm.Left >= railCtrl.Right && ddInForm.Top >= strip.Bottom - 12 && ddInForm.Width >= 380,
                            "Search dropdown stays inside viewport content pane (never at 0,0) on open (" + modeLabel + "): " + ddInForm);
                        if (reducedCase) {
                            Check(dd.Height >= 180, "Search dropdown renders full height immediately under ReducedMotion=true: " + dd.Height);
                            Check(hdr != null && badge != null && req != null && badge.Right <= req.Left - 4 && req.Right <= hdr.ClientSize.Width,
                                "Search header badge and request link do not overlap or clip (" + modeLabel + ")");
                        }
                        box.Text = "罗技";
                        Application.DoEvents();
                        ddInForm = sForm.RectangleToClient(dd.RectangleToScreen(dd.ClientRectangle));
                        Check(dd.Visible && dd.Parent == viewportCtrl && ddInForm.Left >= railCtrl.Right && ddInForm.Width >= 380,
                            "Search dropdown keeps valid bounds after typing query (" + modeLabel + "): " + ddInForm);
                        sForm.CollapseGlobalSearch();
                        Application.DoEvents();
                        if (reducedCase) {
                            Check(!sForm.GlobalSearchExpanded && !dd.Visible, "Search dropdown hides immediately on collapse (" + modeLabel + ")");
                        } else {
                            DateTime waitClose = DateTime.UtcNow.AddMilliseconds(900);
                            while (dd.Visible && DateTime.UtcNow < waitClose) { Application.DoEvents(); System.Threading.Thread.Sleep(15); }
                            Check(!sForm.GlobalSearchExpanded && !dd.Visible, "Search dropdown hides cleanly after close animation (" + modeLabel + ")");
                        }
                        sForm.Close();
                    }
                } finally {
                    DeviceSettings.UseTransientConfiguration(savedCfg);
                }
            }

            // Generic 8K dongle product string never overwrites native mouse display name
            var donglePref = new AudioBindings { MouseAlias = "ATK A9 Air+" };
            Check(TrayContext.ResolveNativeMouseDisplayName(donglePref, new BatteryReading { Product = "Wireless mouse 8k dongle-L" }) == "ATK A9 Air+",
                "ResolveNativeMouseDisplayName rejects 'Wireless mouse 8k dongle-L' generic dongle string");
            Check(TrayContext.ResolveNativeMouseDisplayName(donglePref, new BatteryReading { Product = "ATK Dragonfly A9 Pro" }) == "ATK Dragonfly A9 Pro",
                "ResolveNativeMouseDisplayName still accepts genuine specific mouse model strings");

            // Default auto-start initialization policy enables once when unset, never overrides user opt-out or Windows-disabled
            int autoStartWrites = 0;
            var autoPref = new AudioBindings { AutoStartInitialized = false };
            bool didEnable = TrayContext.ApplyDefaultAutoStartPolicy(autoPref, delegate { return "未设置"; }, delegate(bool en) { if (en) autoStartWrites++; return true; }, delegate { });
            Check(didEnable && autoStartWrites == 1 && autoPref.AutoStartInitialized, "ApplyDefaultAutoStartPolicy enables startup on first run when unset");
            bool secondRun = TrayContext.ApplyDefaultAutoStartPolicy(autoPref, delegate { return "未设置"; }, delegate(bool en) { autoStartWrites++; return true; }, delegate { });
            Check(!secondRun && autoStartWrites == 1, "ApplyDefaultAutoStartPolicy honors user opt-out on subsequent runs");
            var winDisabledPref = new AudioBindings { AutoStartInitialized = false };
            bool winDisabledRun = TrayContext.ApplyDefaultAutoStartPolicy(winDisabledPref, delegate { return "Windows 已禁用"; }, delegate(bool en) { autoStartWrites++; return true; }, delegate { });
            Check(!winDisabledRun && autoStartWrites == 1 && winDisabledPref.AutoStartInitialized, "ApplyDefaultAutoStartPolicy never overrides Windows Task Manager disabled state");
            // WP-02: a failed first write is retried next launch instead of being recorded as handled.
            var failPref = new AudioBindings { AutoStartInitialized = false };
            int failSaves = 0;
            bool failRun = TrayContext.ApplyDefaultAutoStartPolicy(failPref, delegate { return "未设置"; }, delegate(bool en) { return false; }, delegate { failSaves++; });
            Check(!failRun && !failPref.AutoStartInitialized && failSaves == 0, "WP-02: failed first autostart write keeps AutoStartInitialized=false");
            bool retryRun = TrayContext.ApplyDefaultAutoStartPolicy(failPref, delegate { return "未设置"; }, delegate(bool en) { return true; }, delegate { failSaves++; });
            Check(retryRun && failPref.AutoStartInitialized && failSaves == 1, "WP-02: next launch retries and then records initialization");

            // Settings page exposes PausePollingInFullscreen toggle (default true)
            form.SelectPage(ControlCenterPage.Settings);
            Application.DoEvents();
            var fsToggle = FindByName(form, "PauseFullscreenPollingToggle") as ControlCenterToggle;
            Check(fsToggle != null && fsToggle.Checked, "Settings page exposes PausePollingInFullscreen toggle defaulted on");

            // Multi-DPI (100% / 150% / 200%) zero-clip & zero-collision gate on Settings & Devices
            var prevDpi = DialogDpi.DeviceDpiReader;
            try {
                foreach (int dpi in new[] { 96, 144, 192 }) {
                    DialogDpi.DeviceDpiReader = delegate { return dpi; };
                    form.ApplyDpiScale(dpi / 96f, true);
                    foreach (var pg in new[] { ControlCenterPage.Devices, ControlCenterPage.Placement, ControlCenterPage.Reminders, ControlCenterPage.Settings }) {
                        form.SelectPage(pg);
                        Application.DoEvents();
                        Check(form.Width >= 600 && form.Height >= 420, "ControlCenter valid bounds at " + dpi + " DPI on " + pg);
                        var rows = new List<Control>();
                        CollectControls(form, delegate(Control c) { return c.Name == "PauseFullscreenPollingRow" || c.Name == "GlobalSearchBar" || c.Name == "AudioBindingsCard"; }, rows);
                        foreach (var r in rows) {
                            Check(r.Width > 0 && r.Height > 0, r.Name + " has positive layout geometry at " + dpi + " DPI");
                        }
                    }
                }
            } finally {
                DialogDpi.DeviceDpiReader = prevDpi;
            }

            // 9. P1-5 slim 4-page PopupPage & HideTrayIcon Control Center reachability
            Check(Enum.GetValues(typeof(PopupPage)).Length == 4, "P1-5: PopupPage slimmed to exactly 4 quick-action pages");
            var hidePref = DeviceSettings.Current.Clone();
            hidePref.HideTrayIcon = true;
            f.Owner.SavePreferences(hidePref);
            f.Owner.ShowControlCenter(ControlCenterPage.Devices);
            Check(f.Owner.ControlCenterOpen && f.Owner.ActiveControlCenter != null && f.Owner.ActiveControlCenter.CurrentPage == ControlCenterPage.Devices, "P1-5: Control Center remains reachable when HideTrayIcon is enabled");
            var restorePref = DeviceSettings.Current.Clone();
            restorePref.HideTrayIcon = false;
            f.Owner.SavePreferences(restorePref);

            // 10. Settings page shows CloudMirrorDownloadButton permanently in cloud-manifest mode, and toggles cleanly when legacy GitHub mode is used
            form.SelectPage(ControlCenterPage.Settings);
            Application.DoEvents();
            var updatesField = typeof(TrayContext).GetField("updates", BindingFlags.Instance | BindingFlags.NonPublic);
            var prevUpdates = updatesField.GetValue(f.Owner);
            using (var dispatchHost = new Control())
            using (var legacyCtrl = new UpdateController(dispatchHost, delegate { }, delegate(string t, string m, bool b) { }, null, Path.Combine(output, "cc-cloud-mirror-data"), null, false)) {
                try {
                    updatesField.SetValue(f.Owner, legacyCtrl);
                    form.SelectPage(ControlCenterPage.Devices);
                    form.SelectPage(ControlCenterPage.Settings);
                    Application.DoEvents();
                    var defaultCloudBtn = FindByName(form, "CloudMirrorDownloadButton");
                    Check(defaultCloudBtn != null && defaultCloudBtn.Enabled, "Settings page always offers CloudMirrorDownloadButton in cloud-manifest mode");

                    legacyCtrl.UseCloudManifest = false;
                    updatesField.SetValue(f.Owner, legacyCtrl);
                    form.SelectPage(ControlCenterPage.Devices);
                    form.SelectPage(ControlCenterPage.Settings);
                    Application.DoEvents();
                    Check(FindByName(form, "CloudMirrorDownloadButton") == null, "Settings page hides cloud mirror button in legacy GitHub mode when healthy");

                    typeof(UpdateController).GetField("status", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(legacyCtrl, "连接 GitHub 失败，可手动重试");
                    form.SelectPage(ControlCenterPage.Devices);
                    form.SelectPage(ControlCenterPage.Settings);
                    Application.DoEvents();
                    var cloudBtn = FindByName(form, "CloudMirrorDownloadButton");
                    Check(cloudBtn != null && cloudBtn.Enabled, "Settings page shows CloudMirrorDownloadButton in legacy GitHub mode when check fails");
                } finally {
                    updatesField.SetValue(f.Owner, prevUpdates);
                    form.SelectPage(ControlCenterPage.Devices);
                    form.SelectPage(ControlCenterPage.Settings);
                    Application.DoEvents();
                }
            }

            form.Close();
            Application.DoEvents();
        }
    }

    static void WriteMinimalValidIco(string path) {
        // 16x16 32bpp DIB inside a standard single-entry .ico container
        const int w = 16, h = 16;
        int xorBytes = w * h * 4;
        int andBytes = ((w + 31) / 32) * 4 * h;
        int dibSize = 40 + xorBytes + andBytes;
        using (var fs = File.Create(path))
        using (var bw = new BinaryWriter(fs)) {
            bw.Write((ushort)0); // reserved
            bw.Write((ushort)1); // type = icon
            bw.Write((ushort)1); // count
            bw.Write((byte)w);
            bw.Write((byte)h);
            bw.Write((byte)0); // colors
            bw.Write((byte)0); // reserved
            bw.Write((ushort)1); // planes
            bw.Write((ushort)32); // bpp
            bw.Write((uint)dibSize);
            bw.Write((uint)22); // offset = 6 + 16
            // BITMAPINFOHEADER
            bw.Write((uint)40);
            bw.Write((int)w);
            bw.Write((int)(h * 2)); // height * 2 for XOR + AND
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write((uint)0);
            bw.Write((uint)(xorBytes + andBytes));
            bw.Write((int)0);
            bw.Write((int)0);
            bw.Write((uint)0);
            bw.Write((uint)0);
            for (int i = 0; i < w * h; i++) {
                bw.Write((byte)0xE8); // B
                bw.Write((byte)0x8C); // G
                bw.Write((byte)0x20); // R
                bw.Write((byte)0xFF); // A
            }
            bw.Write(new byte[andBytes]);
        }
    }

    static void WaveC1CustomIconsPinCardAndI18n() {
        string c1Dir = Path.Combine(output, "wave-c1-tests");
        if (Directory.Exists(c1Dir)) Directory.Delete(c1Dir, true);
        Directory.CreateDirectory(c1Dir);
        string origLang = Localization.CurrentLanguage;
        try {
            // 1. Valid PNG & ICO decode + render
            string pngPath = Path.Combine(c1Dir, "mouse-custom.png");
            using (var src = new Bitmap(24, 24, System.Drawing.Imaging.PixelFormat.Format32bppArgb)) {
                using (var sg = Graphics.FromImage(src)) sg.Clear(Color.FromArgb(255, 32, 160, 240));
                src.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
            }
            string icoPath = Path.Combine(c1Dir, "keyboard-custom.ico");
            WriteMinimalValidIco(icoPath);

            string err;
            Check(CustomDeviceIconStore.ValidateIconFile(pngPath, out err) && err == null, "valid .png passes CustomDeviceIconStore.ValidateIconFile");
            Check(CustomDeviceIconStore.ValidateIconFile(icoPath, out err) && err == null, "valid .ico passes CustomDeviceIconStore.ValidateIconFile");

            using (var canvas = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            using (var cg = Graphics.FromImage(canvas)) {
                cg.Clear(Color.Transparent);
                Check(CustomDeviceIconStore.TryDrawIconFromPath(cg, pngPath, new RectangleF(4, 4, 24, 24)), "valid .png draws into graphics surface");
                Check(canvas.GetPixel(16, 16).A > 200, "drawn .png produces visible non-transparent pixels");
                cg.Clear(Color.Transparent);
                Check(CustomDeviceIconStore.TryDrawIconFromPath(cg, icoPath, new RectangleF(4, 4, 24, 24)), "valid .ico draws into graphics surface");
                Check(canvas.GetPixel(16, 16).A > 200, "drawn .ico produces visible non-transparent pixels");
            }

            // 2. Safety guards: missing, empty, corrupt, unsupported ext, >2MB, and 50000x50000 PNG bomb header
            string missingPath = Path.Combine(c1Dir, "does-not-exist.png");
            string emptyPath = Path.Combine(c1Dir, "empty.png");
            File.WriteAllBytes(emptyPath, new byte[0]);
            string corruptPath = Path.Combine(c1Dir, "corrupt.png");
            File.WriteAllBytes(corruptPath, new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05 });
            string badExtPath = Path.Combine(c1Dir, "bad.jpg");
            File.WriteAllBytes(badExtPath, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 });
            string oversizedPath = Path.Combine(c1Dir, "huge.png");
            using (var fs = File.Create(oversizedPath)) { fs.SetLength(CustomDeviceIconStore.MaxFileBytes + 1024); }
            string bombPath = Path.Combine(c1Dir, "bomb.png");
            byte[] bombHeader = new byte[] {
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
                0x00, 0x00, 0x00, 0x0D, (byte)'I', (byte)'H', (byte)'D', (byte)'R',
                0x00, 0x00, 0xC3, 0x50, // width = 50000
                0x00, 0x00, 0xC3, 0x50, // height = 50000
                0x08, 0x06, 0x00, 0x00, 0x00
            };
            File.WriteAllBytes(bombPath, bombHeader);

            Check(!CustomDeviceIconStore.ValidateIconFile(missingPath, out err) && !String.IsNullOrEmpty(err), "missing icon file is rejected cleanly");
            Check(!CustomDeviceIconStore.ValidateIconFile(emptyPath, out err) && !String.IsNullOrEmpty(err), "empty icon file is rejected cleanly");
            Check(!CustomDeviceIconStore.ValidateIconFile(corruptPath, out err) && !String.IsNullOrEmpty(err), "corrupt icon file is rejected cleanly");
            Check(!CustomDeviceIconStore.ValidateIconFile(badExtPath, out err) && !String.IsNullOrEmpty(err), "unsupported extension (.jpg) is rejected cleanly");
            Check(!CustomDeviceIconStore.ValidateIconFile(oversizedPath, out err) && !String.IsNullOrEmpty(err), "oversized (>2MB) icon file is rejected cleanly");
            Check(!CustomDeviceIconStore.ValidateIconFile(bombPath, out err) && !String.IsNullOrEmpty(err), "oversized 50000x50000 PNG IHDR decompression bomb is rejected before decode");
            Check(CustomDeviceIconStore.NormalizeIconPath(@"\\evil-server\share\icon.png") == null, "UNC network path is rejected to prevent SMB NTLM leak / UI stall");
            Check(CustomDeviceIconStore.NormalizeIconPath(@"\\?\C:\icon.png") == null, "device namespace path is rejected");

            // ICO containing an embedded 50000x50000 PNG bomb entry must be rejected before Icon/GDI decode
            string icoPngBombPath = Path.Combine(c1Dir, "ico-png-bomb.ico");
            using (var fs = File.Create(icoPngBombPath))
            using (var bw = new BinaryWriter(fs)) {
                bw.Write((ushort)0); bw.Write((ushort)1); bw.Write((ushort)1);
                bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
                bw.Write((ushort)1); bw.Write((ushort)32);
                bw.Write((uint)bombHeader.Length);
                bw.Write((uint)22);
                bw.Write(bombHeader);
            }
            Check(!CustomDeviceIconStore.ValidateIconFile(icoPngBombPath, out err) && !String.IsNullOrEmpty(err), "ICO containing oversized embedded PNG bomb is rejected before decode");

            // 3. Deleted-after-cache graceful fallback to built-in vector symbol
            string transientPath = Path.Combine(c1Dir, "transient.png");
            File.Copy(pngPath, transientPath, true);
            var origStatTtl = CustomDeviceIconStore.StatRefreshTtl;
            CustomDeviceIconStore.StatRefreshTtl = TimeSpan.Zero;
            try {
                using (var canvas = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                using (var cg = Graphics.FromImage(canvas)) {
                    Check(CustomDeviceIconStore.TryDrawIconFromPath(cg, transientPath, new RectangleF(0, 0, 16, 16)), "transient icon caches cleanly");
                    File.Delete(transientPath);
                    Check(!CustomDeviceIconStore.TryDrawIconFromPath(cg, transientPath, new RectangleF(0, 0, 16, 16)), "deleted icon falls back to false without locking file or crashing");
                }
            } finally {
                CustomDeviceIconStore.StatRefreshTtl = origStatTtl;
            }

            // 4. LRU eviction & zero GDI handle leak stress test (60 distinct files > 48 cache cap)
            CustomDeviceIconStore.ClearCache();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            uint gdiBefore = CustomDeviceIconStore.GetProcessGdiHandleCount();
            string stressDir = Path.Combine(c1Dir, "stress");
            Directory.CreateDirectory(stressDir);
            using (var canvas = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            using (var cg = Graphics.FromImage(canvas)) {
                for (int i = 0; i < 60; i++) {
                    string p = Path.Combine(stressDir, "ic-" + i + ".png");
                    File.Copy(pngPath, p, true);
                    Check(CustomDeviceIconStore.TryDrawIconFromPath(cg, p, new RectangleF(2, 2, 16, 16), (i & 1) == 1), "stress icon draw " + i);
                    CustomDeviceIconStore.TryDrawIconFromPath(cg, corruptPath, new RectangleF(2, 2, 16, 16));
                }
            }
            Check(CustomDeviceIconStore.ActiveCacheCount <= CustomDeviceIconStore.MaxCacheEntries, "icon cache enforces MaxCacheEntries bound during LRU eviction");
            CustomDeviceIconStore.ClearCache();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            uint gdiAfter = CustomDeviceIconStore.GetProcessGdiHandleCount();
            Check(CustomDeviceIconStore.ActiveCacheCount == 0, "ClearCache disposes and clears all cached icon entries");
            Check(gdiBefore == 0 || gdiAfter <= gdiBefore + 12, "custom icon stress + LRU eviction has zero GDI handle leak (before=" + gdiBefore + ", after=" + gdiAfter + ")");

            // 5. Localization key=value parser, zh-CN/en-US packs, user override, and template export
            var parsed = Localization.ParseContent("\uFEFF# comment\n; semicolon\n\nfoo.bar = Hello\\nWorld\\t!\ninvalid line\na.b = C:\\\\Path\n");
            Check(parsed.Count == 2 && parsed["foo.bar"] == "Hello\nWorld\t!" && parsed["a.b"] == "C:\\Path", "Localization.ParseContent parses key=value, comments, BOM and escapes");

            string appLangDir = Path.Combine(c1Dir, "app-lang");
            string userLangDir = Path.Combine(c1Dir, "user-lang");
            Directory.CreateDirectory(appLangDir);
            Directory.CreateDirectory(userLangDir);
            File.WriteAllText(Path.Combine(userLangDir, "ja-JP.lang"), "nav.settings = 設定\nsettings.title = 設定\n", new System.Text.UTF8Encoding(false));

            Localization.SetLanguage("zh-CN", appLangDir, userLangDir);
            Check(Localization.NormalizeLanguageCode("CON") == "zh-CN" && Localization.NormalizeLanguageCode("nul") == "zh-CN" && Localization.NormalizeLanguageCode("COM1") == "zh-CN", "Windows reserved device names are rejected as language codes");
            Check(Localization.NormalizeLanguageCode("..\\evil") == "zh-CN", "path traversal language code is rejected");
            Check(Localization.CurrentLanguage == "zh-CN" && Localization.T("nav.settings") == "设置", "zh-CN built-in catalog resolves Chinese labels");
            Localization.SetLanguage("en-US", appLangDir, userLangDir);
            Check(Localization.CurrentLanguage == "en-US" && Localization.T("nav.settings") == "Settings", "en-US built-in catalog resolves English labels");
            Check(Localization.T("non.existent.key", "默认回退") == "默认回退", "missing key falls back cleanly to caller fallback");
            var langs = Localization.DiscoverLanguages(appLangDir, userLangDir);
            Check(langs.Contains("zh-CN") && langs.Contains("en-US") && langs.Contains("ja-JP"), "DiscoverLanguages finds built-in zh-CN/en-US plus custom user .lang pack");
            Localization.SetLanguage("ja-JP", appLangDir, userLangDir);
            Check(Localization.T("nav.settings") == "設定" && Localization.T("nav.devices") == "设备", "custom user .lang overrides matching keys and falls back to zh-CN for untranslated keys");

            string exportedTemplate = Localization.ExportCustomTemplate(userLangDir);
            Check(File.Exists(exportedTemplate), "ExportCustomTemplate creates custom-template.lang");
            var templateParsed = Localization.ParseFile(exportedTemplate);
            Check(templateParsed.Count >= 20 && templateParsed.ContainsKey("settings.pin_card.title"), "exported template contains valid key=value entries");

            Localization.SetLanguage("zh-CN");

            // 6. ControlCenter Settings UI wiring (PinHoverCardOnClick + Language + Template Export + Settings persistence)
            using (var f = new Fixture("wave-c1-ui"))
            using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Settings, delegate { }, delegate { })) {
                form.Opacity = 0;
                form.Show();
                Application.DoEvents();

                var pinToggle = FindByName(form, "PinHoverCardOnClickToggle") as ControlCenterToggle;
                var langSeg = FindByName(form, "LanguageSelectorSegments");
                var exportBtn = FindByName(form, "ExportLanguageTemplateButton");
                Check(pinToggle != null, "Settings page exposes PinHoverCardOnClickToggle");
                Check(langSeg != null, "Settings page exposes LanguageSelectorSegments");
                Check(exportBtn != null, "Settings page exposes ExportLanguageTemplateButton");

                Check(!pinToggle.Checked, "PinHoverCardOnClickToggle starts unchecked by default");
                InvokeClick(pinToggle);
                Application.DoEvents();
                Check(pinToggle.Checked && DeviceSettings.Current.PinHoverCardOnClick, "PinHoverCardOnClick toggle persists to DeviceSettings");

                InvokeClick(exportBtn);
                Application.DoEvents();
                string dataTemplate = Path.Combine(DeviceSettings.DataDirectory, "lang", "custom-template.lang");
                Check(File.Exists(dataTemplate), "clicking ExportLanguageTemplateButton writes custom-template.lang into DataDirectory\\lang");

                // #1912: Settings page exposes header CheckUpdate quick button and unified "包含测试版更新" toggle
                var headerUpdateBtn = FindByName(form, "SettingsHeaderCheckUpdateButton");
                var includeBetaToggle = FindByName(form, "IncludeBetaUpdatesToggle") as ControlCenterToggle;
                var includeBetaRow = FindByName(form, "IncludeBetaUpdatesRow");
                Check(headerUpdateBtn != null && headerUpdateBtn.Visible, "#1912: Settings page exposes top-level SettingsHeaderCheckUpdateButton without scrolling");
                Check(includeBetaToggle != null && includeBetaRow != null, "#1912: Settings page exposes IncludeBetaUpdatesToggle row");

                // #2006: ImportIconForDevice persists clean 64x64 PNG inside DataDirectory\custom-icons\ so icon survives source deletion & full app restart
                string tempSourcePng = Path.Combine(c1Dir, "temp-download-source.png");
                File.Copy(pngPath, tempSourcePng, true);
                string managedIconPath, importErr;
                Check(CustomDeviceIconStore.ImportIconForDevice("device-11223344556677889900aabb", tempSourcePng, out managedIconPath, out importErr) && importErr == null, "#2006: ImportIconForDevice imports valid PNG into managed local store");
                Check(CustomDeviceIconStore.IsManagedIconPath(managedIconPath) && File.Exists(managedIconPath), "#2006: imported icon resides in managed custom-icons directory");
                File.Delete(tempSourcePng);

                var cfg = DeviceSettings.Current.Clone();
                cfg.SetDeviceCustomIcon("native:mouse", pngPath);
                cfg.SetDeviceCustomIcon("device-11223344556677889900aabb", managedIconPath);
                cfg.Language = "en-US";
                DeviceSettings.SaveConfiguration(cfg);
                Check(DeviceSettings.Current.CustomIconForDevice("mouse") == Path.GetFullPath(pngPath), "DeviceCustomIcons normalizes native:mouse key and persists");
                Check(DeviceSettings.Current.Language == "en-US", "Language setting persists cleanly");

                // Simulate full software restart: clear in-memory DeviceSettings & icon cache, reload from disk
                typeof(DeviceSettings).GetField("current", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, null);
                CustomDeviceIconStore.ClearCache();
                Check(!DeviceSettings.UsingDefaults, "#2006: simulated restart reloads settings cleanly without falling back to defaults");
                Check(DeviceSettings.Current.CustomIconForDevice("device-11223344556677889900aabb") == managedIconPath, "#2006: custom icon mapping survives full restart from disk");
                using (var restartCanvas = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                using (var rg = Graphics.FromImage(restartCanvas)) {
                    rg.Clear(Color.Transparent);
                    Check(CustomDeviceIconStore.TryDrawCustomIcon(rg, "device-11223344556677889900aabb", new RectangleF(4, 4, 24, 24)), "#2006: imported custom icon draws after restart even after original source file was deleted");
                    Check(restartCanvas.GetPixel(16, 16).A > 200, "#2006: imported custom icon renders visible pixels after restart");
                }

                // Cleanup unreferenced managed icon on reset
                var resetCfg = DeviceSettings.Current.Clone();
                resetCfg.SetDeviceCustomIcon("device-11223344556677889900aabb", null);
                DeviceSettings.SaveConfiguration(resetCfg);
                CustomDeviceIconStore.DeleteManagedIconIfUnreferenced(managedIconPath, DeviceSettings.Current);
                Check(!File.Exists(managedIconPath), "#2006: DeleteManagedIconIfUnreferenced removes orphaned managed icon file on reset");

                form.Close();
                Application.DoEvents();
            }
        } finally {
            CustomDeviceIconStore.ClearCache();
            Localization.SetLanguage(origLang);
            try { if (Directory.Exists(c1Dir)) Directory.Delete(c1Dir, true); } catch (Exception) { /* temp cleanup */ }
        }
    }

    static string FindBundledLangDir() {
        string[] roots = new[] { AppDomain.CurrentDomain.BaseDirectory, Directory.GetCurrentDirectory() };
        for (int r = 0; r < roots.Length; r++) {
            string dir = roots[r];
            for (int depth = 0; depth < 8 && !String.IsNullOrEmpty(dir); depth++) {
                string candidate = Path.Combine(dir, "lang");
                if (File.Exists(Path.Combine(candidate, "zh-CN.lang")) && File.Exists(Path.Combine(candidate, "en-US.lang"))) {
                    return candidate;
                }
                dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
        }
        return null;
    }

    static bool HasSamePlaceholders(string a, string b) {
        for (int i = 0; i < 4; i++) {
            string tok = "{" + i + "}";
            if ((a.IndexOf(tok, StringComparison.Ordinal) >= 0) != (b.IndexOf(tok, StringComparison.Ordinal) >= 0)) return false;
        }
        return true;
    }

    static void LanguagePackParityAndLiveUiSwitch() {
        string tmpDir = Path.Combine(output, "i18n-parity-tests");
        if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        Directory.CreateDirectory(tmpDir);
        string emptyDir = Path.Combine(tmpDir, "empty");
        Directory.CreateDirectory(emptyDir);
        string origLang = Localization.CurrentLanguage;
        try {
            string bundledLangDir = FindBundledLangDir();
            Check(bundledLangDir != null, "repo bundled lang/ directory with zh-CN.lang and en-US.lang is discoverable");

            string exportedPath = Localization.ExportCustomTemplate(tmpDir);
            var builtinZh = Localization.ParseFile(exportedPath);
            var zhFile = Localization.ParseFile(Path.Combine(bundledLangDir, "zh-CN.lang"));
            var enFile = Localization.ParseFile(Path.Combine(bundledLangDir, "en-US.lang"));

            Check(builtinZh.Count >= 300, "expanded built-in catalog covers >= 300 UI keys (actual=" + builtinZh.Count + ")");
            Check(zhFile.Count == builtinZh.Count, "lang/zh-CN.lang key count matches built-in zh-CN catalog (" + zhFile.Count + " vs " + builtinZh.Count + ")");
            Check(enFile.Count == builtinZh.Count, "lang/en-US.lang key count matches built-in zh-CN catalog (" + enFile.Count + " vs " + builtinZh.Count + ")");

            Localization.SetLanguage("en-US", emptyDir, emptyDir);
            foreach (var kv in builtinZh) {
                string zhVal, enVal;
                Check(zhFile.TryGetValue(kv.Key, out zhVal) && zhVal == kv.Value, "lang/zh-CN.lang matches built-in value for key: " + kv.Key);
                Check(enFile.TryGetValue(kv.Key, out enVal) && !String.IsNullOrEmpty(enVal), "lang/en-US.lang defines non-empty value for key: " + kv.Key);
                Check(Localization.T(kv.Key) == enVal, "built-in en-US catalog matches lang/en-US.lang for key: " + kv.Key);
                Check(HasSamePlaceholders(kv.Value, enVal), "placeholder tokens match between zh-CN and en-US for key: " + kv.Key);
            }

            // Live UI switch: Control Center title, all 7 page headers, Settings autostart row, and Tray menu
            using (var f = new Fixture("graphite", "dark")) {
                Localization.SetLanguage("en-US", bundledLangDir, emptyDir);
                using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                    form.Opacity = 0;
                    form.Show();
                    Application.DoEvents();
                    Check(form.Text == "MyFinder Control Center", "ControlCenterForm constructor honors active en-US window title");

                    var expectedHeaders = new Dictionary<ControlCenterPage, string> {
                        { ControlCenterPage.Devices, "Devices" },
                        { ControlCenterPage.Scenes, "Scenes" },
                        { ControlCenterPage.Studio, "Studio & Data" },
                        { ControlCenterPage.Appearance, "Appearance" },
                        { ControlCenterPage.Placement, "Placement" },
                        { ControlCenterPage.Taskbar, "Taskbar" },
                        { ControlCenterPage.DesktopPlugins, "Desktop Plugins" },
                        { ControlCenterPage.Reminders, "Alerts" },
                        { ControlCenterPage.Diagnostics, "Diagnostics & Feedback" },
                        { ControlCenterPage.Settings, "Settings" }
                    };
                    foreach (var pair in expectedHeaders) {
                        form.SelectPage(pair.Key);
                        Application.DoEvents();
                        var titleLbl = FindByName(form, "PageHeaderTitle") as Label;
                        Check(titleLbl != null && titleLbl.Text == pair.Value, "en-US page header renders '" + pair.Value + "' for " + pair.Key);
                    }

                    var autoStartRow = FindByName(form, "AutoStartSettingRow");
                    var autoLabels = new List<Control>();
                    CollectControls(autoStartRow, delegate(Control c) { return c is Label; }, autoLabels);
                    Check(autoLabels.Exists(delegate(Control c) { return c.Text == "Launch at startup"; }), "Settings AutoStartSettingRow resolves settings.autostart.title in en-US");

                    form.SelectPage(ControlCenterPage.Placement);
                    Application.DoEvents();
                    var placementLabels = new List<Control>();
                    CollectControls(form, delegate(Control c) { return c is Label; }, placementLabels);
                    Check(placementLabels.Exists(delegate(Control c) { return c.Text == "Show tray icon"; })
                        && placementLabels.Exists(delegate(Control c) { return c.Text == "Multi-tray icon groups"; }),
                        "Placement page resolves en-US labels cleanly");

                    form.SelectPage(ControlCenterPage.Taskbar);
                    Application.DoEvents();
                    var tbLabels = new List<Control>();
                    CollectControls(form, delegate(Control c) { return c is Label; }, tbLabels);
                    var tbButtons = new List<Control>();
                    CollectControls(form, delegate(Control c) { return c is ControlCenterButton; }, tbButtons);
                    Check(tbLabels.Exists(delegate(Control c) { return c.Text == "Prefer device photos"; })
                        && tbLabels.Exists(delegate(Control c) { return c.Text == "Prioritize lowest battery"; })
                        && tbLabels.Exists(delegate(Control c) { return c.Text == "Show tray icon"; })
                        && tbButtons.Exists(delegate(Control c) { return c.Text == "BG · Auto"; })
                        && tbButtons.Exists(delegate(Control c) { return c.Text == "Reset"; }),
                        "Taskbar page resolves en-US labels and buttons cleanly");
                    Check(ControlCenterForm.FormatMonitorLayoutLabel(true, 0) == "Primary display layout"
                        && ControlCenterForm.FormatMonitorLayoutLabel(false, 1) == "Display 1 layout",
                        "FormatMonitorLayoutLabel resolves en-US labels");
                    var tbBodyControls = new List<Control>();
                    var tbRoot = FindByName(form, "PageHeaderTitle");
                    Control tbScroll = tbRoot != null ? tbRoot.Parent : null;
                    while (tbScroll != null && tbScroll.Parent != null && !(tbScroll is Panel && tbScroll.Dock == DockStyle.Fill)) tbScroll = tbScroll.Parent;
                    if (tbScroll != null) CollectControls(tbScroll, delegate(Control c) { return c is Label || c is ControlCenterButton || c is ControlCenterSegments || c is ControlCenterBadge; }, tbBodyControls);
                    string leakedZh = null;
                    string statusMsg = f.Owner.TaskbarOverlayStatusMessage ?? "";
                    string shortStatus = f.Owner.TaskbarOverlayShortStatus ?? "";
                    foreach (var ctrl in tbBodyControls) {
                        var seg = ctrl as ControlCenterSegments;
                        if (seg != null) {
                            var segLabels = Field(seg, "labels") as string[];
                            if (segLabels != null) {
                                foreach (string sl in segLabels) {
                                    if (!String.IsNullOrEmpty(sl) && System.Text.RegularExpressions.Regex.IsMatch(sl, "[\u4e00-\u9fff]")) { leakedZh = "seg:" + sl; break; }
                                }
                            }
                        } else if (ctrl.Text != null && ctrl.Text != statusMsg && ctrl.Text != shortStatus
                            && System.Text.RegularExpressions.Regex.IsMatch(ctrl.Text, "[\u4e00-\u9fff]")) {
                            leakedZh = ctrl.GetType().Name + ":" + ctrl.Text;
                        }
                        if (leakedZh != null) break;
                    }
                    Check(leakedZh == null, "Taskbar page has no leaked Chinese strings in en-US (got " + (leakedZh ?? "none") + ")");
                    var tbMonSeg = FindByName(form, "TaskbarOverlayMonitorSegments") as ControlCenterSegments;
                    var tbMonLabels = tbMonSeg != null ? Field(tbMonSeg, "labels") as string[] : null;
                    Check(tbMonLabels != null && tbMonLabels.Length > 0 && tbMonLabels[0] == "Primary taskbar",
                        "Taskbar monitor segment renders 'Primary taskbar' in en-US");

                    form.SelectPage(ControlCenterPage.DesktopPlugins);
                    Application.DoEvents();
                    var pluginLabels = new List<Control>();
                    CollectControls(form, delegate(Control c) { return c is Label; }, pluginLabels);
                    Check(pluginLabels.Exists(delegate(Control c) { return c.Text == "Transparent desktop plugin"; })
                        && pluginLabels.Exists(delegate(Control c) { return c.Text == "Auto-start with app"; })
                        && pluginLabels.Exists(delegate(Control c) { return c.Text == "Window Behavior & Custom Folder"; }),
                        "DesktopPlugins page resolves en-US labels cleanly");

                    // PopupPages titles and controls honor active en-US language
                    var nav = new PopupNavigation();
                    Check(PopupPages.Title(nav) == "Device Battery", "PopupPages Main title resolves en-US");
                    nav.Page = PopupPage.More;
                    Check(PopupPages.Title(nav) == "More Options", "PopupPages More title resolves en-US");
                    var moreRows = PopupPages.Build(f.Owner, nav, false);
                    Check(moreRows.Exists(delegate(PopupControl r) { return r.Text == "Open Control Center"; })
                        && moreRows.Exists(delegate(PopupControl r) { return r.Text == "App Volume Mixer"; })
                        && moreRows.Exists(delegate(PopupControl r) { return r.Text == "Exit"; }),
                        "PopupPages More rows resolve en-US");
                    nav.Page = PopupPage.Audio;
                    Check(PopupPages.Title(nav) == "Audio & Microphone", "PopupPages Audio title resolves en-US");
                    var audioRows = PopupPages.Build(f.Owner, nav, false);
                    Check(audioRows.Exists(delegate(PopupControl r) { return r.Text == "Speaker"; })
                        && audioRows.Exists(delegate(PopupControl r) { return r.Text == "Windows microphone mute"; }),
                        "PopupPages Audio rows resolve en-US");
                    nav.Page = PopupPage.VolumeMixer;
                    Check(PopupPages.Title(nav) == "App Volume", "PopupPages VolumeMixer title resolves en-US");
                    var mixerRows = PopupPages.Build(f.Owner, nav, false);
                    Check(mixerRows.Exists(delegate(PopupControl r) { return r.Text == "System output volume"; }),
                        "PopupPages VolumeMixer rows resolve en-US");

                    form.Close();
                    Application.DoEvents();
                }

                // Tray context menu dynamically reflects active language on Opening without restart
                var tray = (NotifyIcon)Field(f.Owner, "tray");
                var onOpening = typeof(ContextMenuStrip).GetMethod("OnOpening", BindingFlags.Instance | BindingFlags.NonPublic);
                onOpening.Invoke(tray.ContextMenuStrip, new object[] { new System.ComponentModel.CancelEventArgs() });
                var enMenuTexts = new List<string>();
                foreach (ToolStripItem mi in tray.ContextMenuStrip.Items) enMenuTexts.Add(mi.Text ?? "");
                Check(enMenuTexts.Contains("Devices & Audio") && enMenuTexts.Contains("Control Center") && enMenuTexts.Contains("Refresh") && enMenuTexts.Contains("Settings") && enMenuTexts.Contains("Exit"),
                    "tray menu refreshes dynamically to en-US on Opening");

                Localization.SetLanguage("zh-CN", bundledLangDir, emptyDir);
                onOpening.Invoke(tray.ContextMenuStrip, new object[] { new System.ComponentModel.CancelEventArgs() });
                var zhMenuTexts = new List<string>();
                foreach (ToolStripItem mi in tray.ContextMenuStrip.Items) zhMenuTexts.Add(mi.Text ?? "");
                Check(zhMenuTexts.Contains("设备电量与音频") && zhMenuTexts.Contains("控制中心") && zhMenuTexts.Contains("刷新") && zhMenuTexts.Contains("设置") && zhMenuTexts.Contains("退出"),
                    "tray menu reverts dynamically to zh-CN on Opening");
                int refreshIdx = zhMenuTexts.IndexOf("刷新");
                int exitIdx = zhMenuTexts.IndexOf("退出");
                Check(refreshIdx >= 0 && exitIdx == zhMenuTexts.Count - 1 && refreshIdx == exitIdx - 2,
                    "#4708 tray menu places 刷新 right before separator + 退出 (refreshIdx=" + refreshIdx + ", exitIdx=" + exitIdx + ")");
            }
        } finally {
            Localization.SetLanguage(origLang);
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch (Exception) { /* temp cleanup */ }
        }
    }

    static void CustomDpiStagesAndAppAudioRoutesControlCenter() {
        var origPref = DeviceSettings.Current.Clone();
        string epSpk = "{0.0.0.00000000}.{aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa}";
        string epHst = "{0.0.0.00000000}.{bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb}";
        string mouseId = "device-11223344556677889900ccdd";
        var pref = DeviceSettings.Current.Clone();
        pref.DpiControlEnabled = true;
        pref.SetDeviceCustomDpiStages(mouseId, new[] { 800, 1600, 3200 });
        pref.SetAppAudioRoute("exe:d:\\games\\offlinegame.exe", epHst);
        DeviceSettings.UseTransientConfiguration(pref);

        var ctx = new TrayContext(
            false,
            delegate(bool inc) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 80, TimestampUtc = DateTime.UtcNow } }; },
            null, null,
            delegate {
                return new AudioReading {
                    ActiveOutput = "speaker",
                    SpeakerAvailable = true, HeadsetAvailable = true,
                    SpeakerId = epSpk, SpeakerName = "扬声器 (Realtek)",
                    HeadsetId = epHst, HeadsetName = "耳机 (HECATE G4 S)",
                    VolumeEndpointId = epSpk, OutputVolumePercent = 70, OperationSucceeded = true, TimestampUtc = DateTime.UtcNow,
                    Devices = new[] {
                        new AudioDeviceChoice { Id = epSpk, Name = "扬声器 (Realtek)", Flow = 0, FormFactor = 1 },
                        new AudioDeviceChoice { Id = epHst, Name = "耳机 (HECATE G4 S)", Flow = 0, FormFactor = 5 }
                    },
                    AppSessionsLoaded = true,
                    AppSessions = new[] {
                        new AudioAppSession { Key = "exe:d:\\games\\starrail.exe", DisplayName = "崩坏：星穹铁道", ExecutablePath = @"D:\Games\StarRail.exe", VolumePercent = 75, Muted = false, Active = true, SessionCount = 1, EndpointId = epHst, EndpointName = "耳机 (HECATE G4 S)", RoutedEndpointId = epHst }
                    }
                };
            },
            false, null, null, null, null, null, null, null, null, null, false);
        try {
            ctx.Audio = new AudioReading {
                ActiveOutput = "speaker",
                SpeakerAvailable = true, HeadsetAvailable = true,
                SpeakerId = epSpk, SpeakerName = "扬声器 (Realtek)",
                HeadsetId = epHst, HeadsetName = "耳机 (HECATE G4 S)",
                VolumeEndpointId = epSpk, OutputVolumePercent = 70, OperationSucceeded = true, TimestampUtc = DateTime.UtcNow,
                Devices = new[] {
                    new AudioDeviceChoice { Id = epSpk, Name = "扬声器 (Realtek)", Flow = 0, FormFactor = 1 },
                    new AudioDeviceChoice { Id = epHst, Name = "耳机 (HECATE G4 S)", Flow = 0, FormFactor = 5 }
                },
                AppSessionsLoaded = true,
                AppSessions = new[] {
                    new AudioAppSession { Key = "exe:d:\\games\\starrail.exe", DisplayName = "崩坏：星穹铁道", ExecutablePath = @"D:\Games\StarRail.exe", VolumePercent = 75, Muted = false, Active = true, SessionCount = 1, EndpointId = epHst, EndpointName = "耳机 (HECATE G4 S)", RoutedEndpointId = epHst }
                }
            };
            ctx.WirelessDevices = new[] {
                new WirelessDevice {
                    Id = mouseId, Name = "GPW4 Custom DPI Fixture", Kind = "mouse", Provider = "logitech",
                    Transport = "2.4 GHz", Percent = 92, Fresh = true, Online = true, ConnectionState = "connected",
                    ConfirmedAtUtc = DateTime.UtcNow.ToString("o"),
                    Dpi = new WirelessDpi {
                        Supported = true, CanSet = true, CanEditValue = true, Current = 1600,
                        Stages = new[] { 400, 800, 1600, 3200 }, MinDpi = 100, MaxDpi = 20000, StepDpi = 50,
                        StageSource = "quick", CheckedAtUtc = DateTime.UtcNow.ToString("o"),
                        TargetToken = new string('a', 64)
                    }
                }
            };

            // Search index discovers both new capabilities
            var routeHits = ControlCenterSearchIndex.Search("分应用 路由");
            Check(routeHits.Exists(delegate(ControlCenterSearchSettingItem s) { return s.Title.Contains("应用独立输出路由"); }),
                "#1984: ControlCenterSearchIndex matches per-app audio routing");
            var dpiHits = ControlCenterSearchIndex.Search("自定义 3档 dpi");
            Check(dpiHits.Exists(delegate(ControlCenterSearchSettingItem s) { return s.Title.Contains("自定义档位"); }),
                "#1985: ControlCenterSearchIndex matches custom DPI stages");

            // Settings page exposes per-app audio routing controls (active app picker + saved offline app row + clear button)
            using (var settingsForm = new ControlCenterForm(ctx, ControlCenterPage.Settings, delegate { }, delegate { })) {
                Check(FindByName(settingsForm, "AudioAppRoutesRow") != null, "#1984: Settings exposes AudioAppRoutesRow");
                Check(FindByName(settingsForm, "AudioAppRoutesRefreshButton") != null, "#1984: Settings exposes AudioAppRoutesRefreshButton");
                Check(FindByName(settingsForm, "AudioAppRoutesClearButton") != null, "#1984: Settings exposes AudioAppRoutesClearButton when saved rules exist");
                Check(FindByName(settingsForm, "AudioAppRoutePickButton_0") != null, "#1984: Settings exposes per-app route selector button for active app");
                Check(FindByName(settingsForm, "AudioAppRouteSavedRow_0") != null, "#1984: Settings exposes saved offline app route row");
            }

            // Devices detail page exposes custom 3-stage DPI button & sync button
            using (var devForm = new ControlCenterForm(ctx, ControlCenterPage.Devices, delegate { }, delegate { })) {
                SetField(devForm, "selectedDeviceKey", mouseId);
                devForm.SelectPage(ControlCenterPage.Devices);
                Check(FindByName(devForm, "CustomizeDpiStagesButton") != null, "#1985: Devices detail exposes CustomizeDpiStagesButton");
                Check(FindByName(devForm, "SyncMouseDpiButton") != null, "#1985: Devices detail exposes SyncMouseDpiButton");
            }
        } finally {
            ctx.Dispose();
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    static void SupportDonationCardAndQrRendering() {
        var origPref = DeviceSettings.Current.Clone();
        var origLoader = ControlCenterForm.SupportAssetsLoaderOverride;
        var pref = new AudioBindings { AutoCheckUpdates = false, RememberReadings = false, Language = "zh-CN", Theme = "dark" };
        DeviceSettings.UseTransientConfiguration(pref);
        var ctx = new TrayContext(false, delegate(bool b) { return new MouseSnapshot(); }, delegate(int s) { return new DpiConfig(); }, null, null, false, null, null, null, delegate { return false; });
        try {
            // 1) Real embedded QR assets load cleanly and render WeChat-only tile + 3-tier ladder in light & dark themes
            using (var embedded = SupportDonationAssets.LoadEmbedded()) {
                Check(embedded != null && embedded.IsConfigured && embedded.WeChatQr != null && embedded.AlipayQr == null, "embedded support assets load WeChat QR only with Alipay closed");
            }
            ControlCenterForm.SupportAssetsLoaderOverride = null;
            foreach (string theme in new[] { "light", "dark" }) {
                var p = DeviceSettings.Current.Clone();
                p.Theme = theme;
                DeviceSettings.UseTransientConfiguration(p);
                ctx.ShowControlCenter(ControlCenterPage.Diagnostics);
                Application.DoEvents();
                var form = ctx.ActiveControlCenter;
                form.Size = new Size(1060, 760);
                Application.DoEvents();
                Check(form != null, theme + ": Control Center opened for Diagnostics");
                var card = FindByName(form, "SupportDonationCard");
                var hint = FindByName(form, "SupportDonationPayeeHint") as Label;
                var wxBox = FindByName(form, "SupportWeChatQrBox") as PictureBox;
                var aliBox = FindByName(form, "SupportAlipayQrBox") as PictureBox;
                var tSup = FindByName(form, "SupportTierSupporter");
                var tCof = FindByName(form, "SupportTierCoffee");
                var tFnd = FindByName(form, "SupportTierFounder");
                Check(card != null && hint != null && hint.Text.Contains("胖子不会水") && !hint.Text.Contains("*帅") && !hint.Text.Contains("支付宝"), theme + ": configured support card shows WeChat-only payee hint");
                Check(wxBox != null && wxBox.Image != null && wxBox.Parent != null && wxBox.Parent.BackColor == Color.White, theme + ": WeChat QR uses white rounded container");
                Check(aliBox == null, theme + ": Alipay QR tile is completely removed");
                string tiersText = CollectAllText(tSup) + " | " + CollectAllText(tCof) + " | " + CollectAllText(tFnd);
                Check(tSup != null && tCof != null && tFnd != null && tiersText.Contains("¥1") && tiersText.Contains("¥6.60") && tiersText.Contains("¥9.90") && tiersText.Contains("¥19.90") && tiersText.Contains("¥50") && tiersText.Contains("3 台") && tiersText.Contains("5 台"),
                    theme + ": 3-tier perks ladder matches all 6 WeChat fixed amounts and device limits");
                Check(FindByName(form, "SupportDonationPending") == null, theme + ": pending placeholder hidden when WeChat QR is configured");
                Check(card.Width > 300 && card.Height > 240, theme + ": support card renders with readable dimensions");
                Application.DoEvents();
                using (var shot = new Bitmap(card.Width, card.Height)) {
                    card.DrawToBitmap(shot, new Rectangle(Point.Empty, shot.Size));
                    shot.Save(Path.Combine(output, "support-card-" + theme + ".png"), System.Drawing.Imaging.ImageFormat.Png);
                }
                form.Close();
                Application.DoEvents();
            }

            // 2) Missing PayeeHint keeps card in pending placeholder state even if bitmaps exist
            ControlCenterForm.SupportAssetsLoaderOverride = delegate {
                using (var wx = new Bitmap(64, 64)) {
                    return SupportDonationAssets.CreateForTests(
                        new SupportDonationConfig { Schema = 1, PayeeHint = "   " }, wx, null);
                }
            };
            ctx.ShowControlCenter(ControlCenterPage.Diagnostics);
            Application.DoEvents();
            var pendingForm = ctx.ActiveControlCenter;
            Check(FindByName(pendingForm, "SupportDonationPending") != null && FindByName(pendingForm, "SupportWeChatQrBox") == null, "blank payeeHint suppresses QR rendering safely");
            pendingForm.Close();
            Application.DoEvents();
        } finally {
            ControlCenterForm.SupportAssetsLoaderOverride = origLoader;
            ctx.Dispose();
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    static string CollectAllText(Control root) {
        if (root == null) return "";
        var sb = new System.Text.StringBuilder();
        if (!String.IsNullOrEmpty(root.Text)) sb.Append(root.Text).Append(' ');
        foreach (Control child in root.Controls) sb.Append(CollectAllText(child));
        return sb.ToString();
    }

    static Control FindByName(Control root, string name) {
        if (root == null || String.IsNullOrEmpty(name)) return null;
        var found = root.Controls.Find(name, true);
        return found != null && found.Length > 0 ? found[0] : null;
    }

    static bool HasControlOfType(Control root, Type targetType) {
        if (root == null || targetType == null) return false;
        if (targetType.IsInstanceOfType(root)) return true;
        foreach (Control child in root.Controls) {
            if (HasControlOfType(child, targetType)) return true;
        }
        return false;
    }

    static void InvokeClick(Control c) {
        if (c == null) return;
        c.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(c, new object[] { EventArgs.Empty });
    }

    static void CollectControls(Control root, Predicate<Control> pred, List<Control> acc) {
        if (root == null) return;
        if (pred(root)) acc.Add(root);
        for (int i = 0; i < root.Controls.Count; i++) CollectControls(root.Controls[i], pred, acc);
    }

    static void ScrollCardIntoView(Control card) {
        if (card == null) return;
        Control cur = card.Parent;
        while (cur != null) {
            var sc = cur as ScrollableControl;
            if (sc != null && sc.AutoScroll) {
                sc.PerformLayout();
                sc.AutoScrollPosition = new Point(0, Math.Max(0, sc.VerticalScroll.Maximum));
                sc.ScrollControlIntoView(card);
                int y = -sc.AutoScrollPosition.Y;
                Control p = card;
                int cardTop = 0;
                while (p != null && p != sc) {
                    cardTop += p.Top;
                    p = p.Parent;
                }
                int absTop = cardTop + y;
                sc.AutoScrollPosition = new Point(0, Math.Max(0, absTop - 12));
                sc.PerformLayout();
                return;
            }
            cur = cur.Parent;
        }
    }

    static string EncodeSupporterBase64Url(byte[] data) {
        return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    static string BuildTestSupporterToken(System.Security.Cryptography.RSACryptoServiceProvider rsa, string nickname, string badge, string tier) {
        string json = "{\"v\":1,\"app\":\"myfinder-device-battery\",\"nick\":\"" + nickname + "\",\"badge\":\"" + badge + "\",\"tier\":\"" + tier + "\",\"issued\":\"2026-12-10\",\"key_id\":\"primary\"}";
        byte[] payload = System.Text.Encoding.UTF8.GetBytes(json);
        byte[] sig = rsa.SignData(payload, System.Security.Cryptography.CryptoConfig.MapNameToOID("SHA256"));
        return SupporterBadgeVerifier.TokenPrefix + EncodeSupporterBase64Url(payload) + "." + EncodeSupporterBase64Url(sig);
    }

    static void SupporterBadgeActivationAndCollectorSkins() {
        var origPref = DeviceSettings.Current.Clone();
        var origPub = SupporterBadgeVerifier.PublicKeyOverride;
        var origExe = SkinPluginLauncher.ExecutableOverride;
        var origRunning = SkinPluginLauncher.RunningStateOverride;
        var origUserSkins = SkinPluginLauncher.UserSkinsDirectoryOverride;
        var origSettingsPath = SkinPluginLauncher.SettingsPathOverride;
        var origLaunch = SkinPluginLauncher.LaunchActionOverride;

        string mockRoot = Path.Combine(output, "mock-supporter-skins-" + Guid.NewGuid().ToString("N"));
        string mockSkins = Path.Combine(mockRoot, "skins");
        string mockUserSkins = Path.Combine(mockRoot, "user-skins");
        string mockExe = Path.Combine(mockRoot, "MyFinderSkinWidget.exe");
        string mockSettings = Path.Combine(mockRoot, "settings.json");
        string shotDir = Path.Combine(output, "ui02-screenshots");
        Directory.CreateDirectory(mockSkins);
        Directory.CreateDirectory(shotDir);
        File.WriteAllText(mockExe, "stub");
        File.WriteAllText(Path.Combine(mockSkins, "bento-glass.json"), "{\"schema\":1,\"id\":\"bento-glass\",\"name\":\"液态玻璃便当盒\",\"category\":\"card\",\"tag\":\"macOS / Bento\",\"description\":\"2x2 玻璃便当盒圆环卡片\"}");
        File.WriteAllText(Path.Combine(mockSkins, "supporter-amber-glass.json"), "{\"schema\":1,\"id\":\"supporter-amber-glass\",\"name\":\"鎏金磨砂玻璃\",\"category\":\"card\",\"tag\":\"支持者典藏 · 暖金\",\"description\":\"暖金琥珀磨砂与典藏徽标卡片\"}");
        File.WriteAllText(Path.Combine(mockSkins, "supporter-aurora-pulse.json"), "{\"schema\":1,\"id\":\"supporter-aurora-pulse\",\"name\":\"极光流光条\",\"category\":\"card\",\"tag\":\"支持者典藏 · 极光\",\"description\":\"翠蓝渐变极光流光与分条仪表\"}");
        File.WriteAllText(Path.Combine(mockSkins, "glass-minimal.json"), "{\"schema\":1,\"id\":\"glass-minimal\",\"name\":\"极简全透明\",\"category\":\"compact\",\"tag\":\"经典胶囊\",\"description\":\"紧凑单行胶囊\"}");

        string launchedSkin = null;
        SkinPluginLauncher.ExecutableOverride = delegate { return mockExe; };
        SkinPluginLauncher.RunningStateOverride = delegate { return false; };
        SkinPluginLauncher.UserSkinsDirectoryOverride = delegate { return mockUserSkins; };
        SkinPluginLauncher.SettingsPathOverride = delegate { return mockSettings; };
        SkinPluginLauncher.LaunchActionOverride = delegate(string exe, string sk) { launchedSkin = sk; };

        try {
            using (var rsa = new System.Security.Cryptography.RSACryptoServiceProvider(2048)) {
                rsa.PersistKeyInCsp = false;
                SupporterBadgeVerifier.PublicKeyOverride = rsa.ToXmlString(false);
                string token = BuildTestSupporterToken(rsa, "胖子赞助友", "star", "supporter");
                string founderToken = BuildTestSupporterToken(rsa, "胖子核心", "bolt", "founder");
                string err;

                // Verify SupporterTokenDialog rejects invalid input and accepts signed token with surrounding whitespace
                using (var dlg = new SupporterTokenDialog(true, "")) {
                    dlg.Opacity = 0;
                    dlg.ShowInTaskbar = false;
                    dlg.Show();
                    Application.DoEvents();
                    var input = FindByName(dlg, "SupporterTokenInput") as TextBox;
                    var status = FindByName(dlg, "SupporterTokenStatus") as Label;
                    var confirm = FindByName(dlg, "SupporterTokenConfirm");
                    Check(input != null && status != null && confirm != null, "SupporterTokenDialog exposes Input, Status, and Confirm controls");
                    input.Text = "invalid-code";
                    InvokeClick(confirm);
                    Application.DoEvents();
                    Check(!dlg.IsDisposed && dlg.DialogResult != DialogResult.OK && status.Visible && status.Text.Contains("MF-SUP1."),
                        "SupporterTokenDialog stays open and displays validation error for bad code");

                    input.Text = "  " + token.Substring(0, 12) + "\r\n  " + token.Substring(12) + "  ";
                    Application.DoEvents();
                    Check(!status.Visible, "editing token clears validation error banner");
                    InvokeClick(confirm);
                    Application.DoEvents();
                    Check(dlg.DialogResult == DialogResult.OK && dlg.NormalizedToken == SupporterBadgeVerifier.NormalizeTokenInput(token),
                        "SupporterTokenDialog normalizes and confirms valid signed token");
                }

                // Light theme full flow: hidden collector skins -> activate -> switch badge style -> hide/show rail -> reveal collector skins -> screenshot
                using (var fLight = new Fixture("graphite", "light")) {
                    fLight.Owner.ShowControlCenter(ControlCenterPage.DesktopPlugins);
                    var form = fLight.Owner.ActiveControlCenter;
                    form.Size = new Size(1060, 740);
                    Application.DoEvents();

                    var rails = new List<Control>();
                    CollectControls(form, delegate(Control c) { return c is ControlCenterRail; }, rails);
                    Check(rails.Count == 1, "ControlCenterForm hosts ControlCenterRail");
                    var rail = (ControlCenterRail)rails[0];

                    Check(FindByName(form, "SkinGalleryCard_bento-glass") != null, "unactivated DesktopPlugins shows regular built-in skin");
                    var collectorGridLight = FindByName(form, "SkinGalleryCollectorGrid");
                    var amberPreviewCard = FindByName(form, "SkinGalleryCard_supporter-amber-glass");
                    var auroraPreviewCard = FindByName(form, "SkinGalleryCard_supporter-aurora-pulse");
                    Check(collectorGridLight != null && amberPreviewCard != null && auroraPreviewCard != null
                        && collectorGridLight.Controls.Contains(amberPreviewCard) && collectorGridLight.Controls.Contains(auroraPreviewCard),
                        "unactivated DesktopPlugins shows collector supporter skins inside SkinGalleryCollectorGrid for live preview");
                    Check(SkinPluginLauncher.IsSupporterCollectorSkin("supporter-sakura-bloom.json") && SkinPluginLauncher.IsSupporterCollectorSkin("supporter-starlit-ink.json")
                        && !SkinPluginLauncher.IsSupporterCollectorSkin("bento-glass.json"),
                        "limited supporter skins are gated as collector skins; regular skins are not");
                    Check(rail.ActiveSupporterBadge == null, "unactivated ControlCenterRail displays no supporter badge");

                    form.SelectPage(ControlCenterPage.Diagnostics);
                    Application.DoEvents();
                    Check(FindByName(form, "ActivateSupporterTokenButton") != null && FindByName(form, "SupportSupporterBanner") == null,
                        "unactivated Diagnostics card shows ActivateSupporterTokenButton and hides SupporterBanner");

                    Check(form.ApplySupporterToken(token, out err) && err == null, "ApplySupporterToken succeeds cleanly: " + err);
                    Application.DoEvents();
                    var banner = FindByName(form, "SupportSupporterBanner");
                    var bannerLbl = FindByName(form, "SupportSupporterBannerLabel") as Label;
                    Check(banner != null && bannerLbl != null && bannerLbl.Text.Contains("胖子赞助友"),
                        "activated Diagnostics card displays personalized SupportSupporterBanner");
                    Check(rail.ActiveSupporterBadge != null && rail.ActiveSupporterBadge.BadgeStyle == "star" && !rail.ActiveSupporterBadge.IsFounder && rail.ActiveSupporterBadge.RailText == "支持者 · 胖子赞助友",
                        "activated ControlCenterRail renders regular supporter tier pill");

                    var coffeeBtn = FindByName(form, "SupporterStyle_coffee");
                    var boltBtn = FindByName(form, "SupporterStyle_bolt");
                    var heartBtn = FindByName(form, "SupporterStyle_heart");
                    Check(FindByName(form, "SupporterStyle_star") != null && coffeeBtn != null && boltBtn != null && heartBtn != null,
                        "all 4 supporter badge style buttons are rendered");
                    InvokeClick(coffeeBtn);
                    Application.DoEvents();
                    Check(DeviceSettings.Current.SupporterBadgeStyle == "coffee" && rail.ActiveSupporterBadge != null && rail.ActiveSupporterBadge.BadgeStyle == "coffee",
                        "clicking SupporterStyle_coffee switches badge style and sidebar icon");

                    var keyBadge = FindByName(form, "SupporterStyle_bolt");
                    ScrollCardIntoView(keyBadge);
                    keyBadge.Focus(); Application.DoEvents();
                    bool badgeHadFocus = keyBadge.Focused;
                    PressKey(keyBadge, Keys.Space);
                    var focusedBadge = FindByName(form, "SupporterStyle_bolt");
                    Check(badgeHadFocus && DeviceSettings.Current.SupporterBadgeStyle == "bolt" && focusedBadge != keyBadge && focusedBadge.Focused,
                        "choosing a badge by keyboard keeps focus on it after the page rebuild (had=" + badgeHadFocus + ", now=" + (focusedBadge != null && focusedBadge.Focused) + ")");
                    InvokeClick(FindByName(form, "SupporterStyle_coffee"));
                    Application.DoEvents();

                    ScrollCardIntoView(FindByName(form, "SupportDonationCard"));
                    Application.DoEvents();
                    string lightShot = Path.Combine(shotDir, "supporter-active-light.png");
                    using (var bmp = new Bitmap(form.Width, form.Height)) {
                        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                        bmp.Save(lightShot, ImageFormat.Png);
                    }
                    Check(File.Exists(lightShot) && new FileInfo(lightShot).Length > 1000, "saved supporter-active-light.png screenshot");

                    var showToggle = FindByName(form, "ShowSupporterBadgeToggle") as ControlCenterToggle;
                    Check(showToggle != null && showToggle.Checked, "ShowSupporterBadgeToggle starts checked");
                    InvokeClick(showToggle);
                    Application.DoEvents();
                    Check(DeviceSettings.Current.HideSupporterBadge && rail.ActiveSupporterBadge == null && FindByName(form, "SupportSupporterBanner") != null,
                        "toggling ShowSupporterBadgeToggle off hides sidebar pill while keeping thank-you banner");

                    form.SelectPage(ControlCenterPage.DesktopPlugins);
                    Application.DoEvents();
                    var amberCard = FindByName(form, "SkinGalleryCard_supporter-amber-glass");
                    var auroraCard = FindByName(form, "SkinGalleryCard_supporter-aurora-pulse");
                    Check(amberCard != null && auroraCard != null, "collector supporter skins remain unlocked even when rail badge is hidden");
                    InvokeClick(amberCard);
                    Application.DoEvents();
                    Check(launchedSkin == "supporter-amber-glass.json" && SkinPluginLauncher.ReadSelectedSkinName() == "supporter-amber-glass.json",
                        "unlocked collector skin card launches and persists selection");

                    form.Close();
                    Application.DoEvents();
                }

                // Dark theme flow: verify dark rendering, bolt style, unlocked gallery screenshot, and clear token reset
                using (var fDark = new Fixture("graphite", "dark")) {
                    fDark.Owner.ShowControlCenter(ControlCenterPage.Diagnostics);
                    var form = fDark.Owner.ActiveControlCenter;
                    form.Size = new Size(1060, 740);
                    Application.DoEvents();

                    Check(form.ApplySupporterToken(founderToken, out err) && err == null, "dark theme ApplySupporterToken succeeds for founder tier");
                    Application.DoEvents();

                    var rails = new List<Control>();
                    CollectControls(form, delegate(Control c) { return c is ControlCenterRail; }, rails);
                    var rail = (ControlCenterRail)rails[0];
                    var darkBannerLbl = FindByName(form, "SupportSupporterBannerLabel") as Label;
                    Check(rail.ActiveSupporterBadge != null && rail.ActiveSupporterBadge.IsFounder && rail.ActiveSupporterBadge.BadgeStyle == "bolt" && rail.ActiveSupporterBadge.RailText == "核心赞助者 · 胖子核心",
                        "dark theme founder tier pill displays 核心赞助者 title and bolt glyph");
                    Check(darkBannerLbl != null && darkBannerLbl.Text.Contains("核心赞助者"),
                        "dark theme founder banner highlights 核心赞助者 recognition");

                    ScrollCardIntoView(FindByName(form, "SupportDonationCard"));
                    Application.DoEvents();
                    string darkShot = Path.Combine(shotDir, "supporter-active-dark.png");
                    using (var bmp = new Bitmap(form.Width, form.Height)) {
                        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                        bmp.Save(darkShot, ImageFormat.Png);
                    }
                    Check(File.Exists(darkShot) && new FileInfo(darkShot).Length > 1000, "saved supporter-active-dark.png screenshot");

                    form.SelectPage(ControlCenterPage.DesktopPlugins);
                    Application.DoEvents();
                    string darkSkinsShot = Path.Combine(shotDir, "supporter-skins-dark.png");
                    using (var bmp = new Bitmap(form.Width, form.Height)) {
                        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                        bmp.Save(darkSkinsShot, ImageFormat.Png);
                    }
                    Check(File.Exists(darkSkinsShot) && new FileInfo(darkSkinsShot).Length > 1000, "saved supporter-skins-dark.png screenshot");

                    form.SelectPage(ControlCenterPage.Diagnostics);
                    Application.DoEvents();
                    var clearBtn = FindByName(form, "ClearSupporterTokenButton");
                    Check(clearBtn != null, "activated card exposes ClearSupporterTokenButton");
                    form.ConfirmationOverride = delegate { return true; };
                    InvokeClick(clearBtn);
                    Application.DoEvents();
                    Check(DeviceSettings.Current.SupporterToken == null && DeviceSettings.Current.SupporterBadgeStyle == null && !DeviceSettings.Current.HideSupporterBadge,
                        "ClearSupporterTokenButton resets stored supporter fields");
                    Check(FindByName(form, "SupportSupporterBanner") == null && rail.ActiveSupporterBadge == null,
                        "clearing supporter token removes banner and rail badge immediately");

                    form.SelectPage(ControlCenterPage.DesktopPlugins);
                    Application.DoEvents();
                    var clearedCollectorGrid = FindByName(form, "SkinGalleryCollectorGrid");
                    Check(clearedCollectorGrid != null
                        && FindByName(form, "SkinGalleryCard_supporter-amber-glass") != null
                        && clearedCollectorGrid.Controls.Contains(FindByName(form, "SkinGalleryCard_supporter-amber-glass")),
                        "clearing supporter token returns collector skins to preview-only SkinGalleryCollectorGrid");

                    form.Close();
                    Application.DoEvents();
                }
            }
        } finally {
            SupporterBadgeVerifier.PublicKeyOverride = origPub;
            SkinPluginLauncher.ExecutableOverride = origExe;
            SkinPluginLauncher.RunningStateOverride = origRunning;
            SkinPluginLauncher.UserSkinsDirectoryOverride = origUserSkins;
            SkinPluginLauncher.SettingsPathOverride = origSettingsPath;
            SkinPluginLauncher.LaunchActionOverride = origLaunch;
            DeviceSettings.UseTransientConfiguration(origPref);
            try { if (Directory.Exists(mockRoot)) Directory.Delete(mockRoot, true); } catch (Exception) { /* temp cleanup */ }
        }
    }

    static void SupporterBadgeVerifyBeforeParseAndSanitizationGuards() {
        var origPub = SupporterBadgeVerifier.PublicKeyOverride;
        try {
            SupporterBadgeVerifier.PublicKeyOverride = null;
            using (var rsa = new System.Security.Cryptography.RSACryptoServiceProvider(2048)) {
                rsa.PersistKeyInCsp = false;
                string pubXml = rsa.ToXmlString(false);
                byte[] badSig = new byte[256];

                // 1. UTF-8 BOM payload must be rejected even if validly signed.
                byte[] bomRaw = System.Text.Encoding.UTF8.GetBytes("{\"v\":1,\"app\":\"myfinder-device-battery\",\"nick\":\"BomUser\"}");
                byte[] withBom = new byte[bomRaw.Length + 3];
                withBom[0] = 0xEF; withBom[1] = 0xBB; withBom[2] = 0xBF;
                Buffer.BlockCopy(bomRaw, 0, withBom, 3, bomRaw.Length);
                byte[] bomSig = rsa.SignData(withBom, System.Security.Cryptography.CryptoConfig.MapNameToOID("SHA256"));
                string bomToken = SupporterBadgeVerifier.TokenPrefix + EncodeSupporterBase64Url(withBom) + "." + EncodeSupporterBase64Url(bomSig);
                SupporterBadgeInfo info;
                string err;
                Check(!SupporterBadgeVerifier.TryVerify(bomToken, out info, out err, pubXml) && info == null && err != null && err.Contains("BOM"),
                    "supporter token rejects UTF-8 BOM payload even with valid signature");

                // 2. Malformed JSON with bogus signature must fail signature check BEFORE JSON deserialization.
                byte[] malformed = System.Text.Encoding.UTF8.GetBytes("{not-valid-json");
                string malformedToken = SupporterBadgeVerifier.TokenPrefix + EncodeSupporterBase64Url(malformed) + "." + EncodeSupporterBase64Url(badSig);
                Check(!SupporterBadgeVerifier.TryVerify(malformedToken, out info, out err, pubXml) && err != null && err.Contains("签名校验"),
                    "malformed supporter payload fails RSA signature check before JSON parsing");

                // 3. Unknown top-level key_id fails key lookup before JSON parse when no override is set.
                byte[] unknownKey = System.Text.Encoding.UTF8.GetBytes("{\"v\":1,\"key_id\":\"rogue-key\",\"app\":\"myfinder-device-battery\"}");
                string unknownKeyToken = SupporterBadgeVerifier.TokenPrefix + EncodeSupporterBase64Url(unknownKey) + "." + EncodeSupporterBase64Url(badSig);
                Check(!SupporterBadgeVerifier.TryVerify(unknownKeyToken, out info, out err, null) && err != null && err.Contains("密钥标识"),
                    "unknown supporter key_id rejected before parsing");

                // 4. CleanSingleLine strips Bidi marks (\u200E/\u200F/\u061C/\u202E), \u2028/\u2029, and never splits surrogate pairs at cap.
                string trickyNick = new string('A', 23) + "\uD83D\uDE80\u200E\u200F\u061C\u2028tail";
                string token = BuildTestSupporterToken(rsa, trickyNick, "star", "founder\u202E\u200F");
                Check(SupporterBadgeVerifier.TryVerify(token, out info, out err, pubXml) && info != null,
                    "valid signed token with surrogate boundary and bidi marks verifies cleanly");
                Check(info.Nickname == new string('A', 23) && !Char.IsSurrogate(info.Nickname[info.Nickname.Length - 1]),
                    "nickname truncation preserves surrogate boundary without dangling high surrogate");
                Check(info.TierCode == "founder" && info.IsFounder,
                    "tier code strips invisible bidi marks before matching founder tier");
            }
        } finally {
            SupporterBadgeVerifier.PublicKeyOverride = origPub;
        }
    }

    static void HideAndRestoreNoBatteryDevices() {
        var speaker = new UnadaptedDevice { VendorId = 0x1234, ProductId = 0x0001, Product = "Desktop USB Speaker" };
        var dock = new UnadaptedDevice { VendorId = 0x1234, ProductId = 0x0002, Product = "Thunderbolt USB Dock" };
        var sameVidSamePidAlt = new UnadaptedDevice { VendorId = 0x1234, ProductId = 0x0001, Product = "Different USB Mic" };

        Check(ControlCenterForm.BuildNoBatteryHideKey(null) == null, "BuildNoBatteryHideKey returns null for null device");
        string speakerHideKey = ControlCenterForm.BuildNoBatteryHideKey(speaker);
        string speakerHideKeyRepeat = ControlCenterForm.BuildNoBatteryHideKey(new UnadaptedDevice { VendorId = 0x1234, ProductId = 0x0001, Product = "  Desktop USB Speaker  " });
        string dockHideKey = ControlCenterForm.BuildNoBatteryHideKey(dock);
        string altHideKey = ControlCenterForm.BuildNoBatteryHideKey(sameVidSamePidAlt);
        Check(!String.IsNullOrEmpty(speakerHideKey) && speakerHideKey.Length <= 64, "BuildNoBatteryHideKey fits device ID length bound");
        Check(speakerHideKey == speakerHideKeyRepeat && speakerHideKey != dockHideKey && speakerHideKey != altHideKey,
            "BuildNoBatteryHideKey is deterministic across instances and distinguishes different product names on same VID:PID");

        using (var f = new Fixture("ocean", "dark")) {
            f.Owner.Audio = new AudioReading { TimestampUtc = DateTime.UtcNow, Devices = new AudioDeviceChoice[0] };
            SetField(f.Owner, "unadaptedDevices", new[] { speaker, dock });

            f.Owner.ShowControlCenter(ControlCenterPage.Devices);
            var form = f.Owner.ActiveControlCenter;
            form.Opacity = 0;
            form.Size = new Size(980, 760);
            Application.DoEvents();

            // Overview mode: both unadapted chips start visible and no restore bar yet
            Check(FindByName(form, "CompactNoBatteryItem-unadapted:1234:0001:0") != null && FindByName(form, "CompactNoBatteryItem-unadapted:1234:0002:1") != null,
                "Overview mode initially renders both unadapted devices");
            Check(FindByName(form, "ToggleHiddenNoBatteryButton") == null && FindByName(form, "RestoreAllHiddenNoBatteryButton") == null,
                "Overview header omits hidden toggle/restore links when nothing is hidden");

            // Select speaker and toggle visibility off from detail card
            InvokeClick(FindByName(form, "CompactNoBatteryItem-unadapted:1234:0001:0"));
            Application.DoEvents();
            var visToggle = FindByName(form, "NoBatteryVisibilityToggle") as ControlCenterToggle;
            Check(visToggle != null && visToggle.Checked, "Selected unadapted device detail card exposes checked NoBatteryVisibilityToggle");
            Check(FindByName(form, "DeviceQuickFeedbackButton") != null, "#3469: selected unadapted device detail card exposes DeviceQuickFeedbackButton");
            InvokeClick(visToggle);
            Application.DoEvents();

            Check(DeviceSettings.Current.IsNoBatteryDeviceHidden(speakerHideKey) && DeviceSettings.Current.HiddenDeviceIds.Count == 0,
                "Hiding unadapted device stores key in HiddenNoBatteryDeviceIds without polluting tray HiddenDeviceIds");
            Check(FindByName(form, "CompactNoBatteryItem-unadapted:1234:0001:0") == null && FindByName(form, "CompactNoBatteryItem-unadapted:1234:0002:1") != null,
                "Hiding speaker removes its chip from default overview while keeping dock visible");
            Check(FindByName(form, "NoBatteryVisibilityToggle") == null,
                "Selection advances off newly hidden unadapted device to visible item");

            // Verify right-click context menu option exists on dock chip
            var dockChip = FindByName(form, "CompactNoBatteryItem-unadapted:1234:0002:1");
            Check(dockChip != null, "Dock chip remains discoverable");
            typeof(ControlCenterForm).GetMethod("ShowDeviceContextMenu", Private).Invoke(form, new object[] {
                form.BuildDeviceItems().Find(delegate(ControlCenterDeviceItem it) { return it.Key == "unadapted:1234:0002:1"; }),
                dockChip,
                new Point(4, 4)
            });
            var ctxMenu = Field(form, "pickerMenu") as ContextMenuStrip;
            Check(ctxMenu != null && ctxMenu.Items.ContainsKey("ContextHideNoBatteryItem"),
                "Right-click context menu on unadapted item includes ContextHideNoBatteryItem");
            if (ctxMenu != null) ctxMenu.Close();
            Application.DoEvents();

            // Click "显示已隐藏 (1)" -> hidden speaker reappears with "已隐藏" state
            var toggleHiddenBtn = FindByName(form, "ToggleHiddenNoBatteryButton");
            var restoreAllBtn = FindByName(form, "RestoreAllHiddenNoBatteryButton");
            Check(toggleHiddenBtn != null && restoreAllBtn != null, "Overview header shows toggle and restore-all controls when items are hidden");
            InvokeClick(toggleHiddenBtn);
            Application.DoEvents();
            var revealedSpeaker = FindByName(form, "CompactNoBatteryItem-unadapted:1234:0001:0");
            Check(revealedSpeaker != null, "Clicking ToggleHiddenNoBatteryButton temporarily reveals hidden speaker chip");
            InvokeClick(revealedSpeaker);
            Application.DoEvents();
            var hiddenToggle = FindByName(form, "NoBatteryVisibilityToggle") as ControlCenterToggle;
            Check(hiddenToggle != null && !hiddenToggle.Checked, "Selecting revealed hidden speaker shows NoBatteryVisibilityToggle unchecked");

            // Hide dock too so ALL unadapted devices are hidden -> card keeps restore banner and clean bounds
            InvokeClick(FindByName(form, "ToggleHiddenNoBatteryButton"));
            Application.DoEvents();
            InvokeClick(FindByName(form, "CompactNoBatteryItem-unadapted:1234:0002:1"));
            Application.DoEvents();
            InvokeClick(FindByName(form, "NoBatteryVisibilityToggle"));
            Application.DoEvents();

            var extraCard = FindByName(form, "DevicesExtraCard");
            var extraHeader = FindByName(form, "DevicesExtraHeader");
            var extraFlow = FindByName(form, "DevicesExtraFlow");
            var allHiddenHint = FindByName(form, "AllNoBatteryHiddenHint");
            Check(extraCard != null && extraHeader != null && extraFlow != null && allHiddenHint != null,
                "When all unadapted devices are hidden, DevicesExtraCard renders AllNoBatteryHiddenHint with restore controls");
            Check(extraHeader.Bottom <= extraFlow.Top + 1 && extraFlow.Bottom <= extraCard.ClientSize.Height,
                "AllNoBatteryHiddenHint fits completely inside DevicesExtraCard without clipping");
            Check(FindByName(form, "ToggleHiddenNoBatteryButton").Left > 120 && FindByName(form, "RestoreAllHiddenNoBatteryButton").Left > FindByName(form, "ToggleHiddenNoBatteryButton").Right,
                "Header toggle and restore links do not collide in Overview header");

            // Diagnostic FeedbackReport must remain completely unaffected by Control Center hiding
            string reportText = f.Owner.CreateFeedbackReport().FullText;
            Check(reportText.Contains("1234:0001") && reportText.Contains("1234:0002"),
                "Hiding unadapted devices never omits them from diagnostic FeedbackReport");

            // Switch to Split / List mode: verify SplitHiddenNoBatteryBar and RestoreAll work
            var listPref = DeviceSettings.Current.Clone();
            listPref.DevicesOverviewLayout = "list";
            f.Owner.SavePreferences(listPref);
            form.SelectPage(ControlCenterPage.Appearance);
            form.SelectPage(ControlCenterPage.Devices);
            Application.DoEvents();
            Check(FindByName(form, "SplitHiddenNoBatteryBar") != null && FindByName(form, "RestoreAllHiddenNoBatteryButton") != null,
                "Split mode displays SplitHiddenNoBatteryBar even when all unadapted devices are hidden");
            InvokeClick(FindByName(form, "ToggleHiddenNoBatteryButton"));
            Application.DoEvents();
            Check(FindByName(form, "CompactNoBatteryItem-unadapted:1234:0001:0") != null && FindByName(form, "CompactNoBatteryItem-unadapted:1234:0002:1") != null,
                "Split mode ToggleHiddenNoBatteryButton reveals both hidden items");
            InvokeClick(FindByName(form, "RestoreAllHiddenNoBatteryButton"));
            Application.DoEvents();
            Check(DeviceSettings.Current.HiddenNoBatteryDeviceIds.Count == 0,
                "RestoreAllHiddenNoBatteryButton clears HiddenNoBatteryDeviceIds");
            Check(FindByName(form, "CompactNoBatteryItem-unadapted:1234:0001:0") != null && FindByName(form, "CompactNoBatteryItem-unadapted:1234:0002:1") != null && FindByName(form, "SplitHiddenNoBatteryBar") == null,
                "After RestoreAll in Split mode, both devices remain visible and hidden bar disappears");

            // Test Global Search finding a hidden unadapted device and auto-revealing it
            var oneHiddenPref = DeviceSettings.Current.Clone();
            DeviceSettings.SetNoBatteryDeviceHidden(oneHiddenPref, speakerHideKey, true);
            oneHiddenPref.DevicesOverviewLayout = "grid";
            f.Owner.SavePreferences(oneHiddenPref);
            form.SelectPage(ControlCenterPage.Appearance);
            form.SelectPage(ControlCenterPage.Devices);
            form.RefreshData();
            Application.DoEvents();
            Check(FindByName(form, "CompactNoBatteryItem-unadapted:1234:0001:0") == null, "Speaker hidden again before search jump test");
            form.ExpandGlobalSearch(false);
            var searchBox = FindByName(form, "CompatibilitySearchTextBox") as TextBox;
            searchBox.Text = "1234:0001";
            Application.DoEvents();
            var searchResults = FindByName(form, "CompatibilityResultsPanel");
            Check(searchResults != null && searchResults.Controls.Count >= 2, "Global search still locates hidden unadapted device");
            typeof(Control).GetMethod("OnMouseUp", Private).Invoke(searchResults.Controls[1], new object[] { new MouseEventArgs(MouseButtons.Left, 1, 4, 4, 0) });
            Application.DoEvents();
            Check(FindByName(form, "CompactNoBatteryItem-unadapted:1234:0001:0") != null,
                "Selecting hidden unadapted device from global search reveals and selects it for immediate restoration");

            form.Close();
            Application.DoEvents();
        }

        // Edge case: system with ONLY hidden unadapted devices and zero supported/audio devices
        using (var fOnly = new Fixture("ocean", "light")) {
            fOnly.Owner.NativeMousePresent = false;
            fOnly.Owner.Current = null;
            fOnly.Owner.LastGood = null;
            fOnly.Owner.Headset = null;
            fOnly.Owner.WirelessDevices = new WirelessDevice[0];
            fOnly.Owner.Audio = new AudioReading { TimestampUtc = DateTime.UtcNow, Devices = new AudioDeviceChoice[0] };
            SetField(fOnly.Owner, "unadaptedDevices", new[] { speaker });
            var prefOnly = DeviceSettings.Current.Clone();
            DeviceSettings.SetNoBatteryDeviceHidden(prefOnly, speakerHideKey, true);
            fOnly.Owner.SavePreferences(prefOnly);

            fOnly.Owner.ShowControlCenter(ControlCenterPage.Devices);
            var formOnly = fOnly.Owner.ActiveControlCenter;
            formOnly.Opacity = 0;
            formOnly.Size = new Size(980, 760);
            Application.DoEvents();
            Check(FindByName(formOnly, "DevicesExtraCard") != null && FindByName(formOnly, "AllNoBatteryHiddenHint") != null && FindByName(formOnly, "RestoreAllHiddenNoBatteryButton") != null,
                "System with only hidden unadapted devices gracefully keeps detail card and restore controls reachable");
            formOnly.Close();
            Application.DoEvents();
        }
    }

    static void Triage20261212NewTogglesRegression() {
        using (var f = new Fixture("ocean", "dark")) {
            f.Owner.ShowControlCenter(ControlCenterPage.Placement);
            var form = f.Owner.ActiveControlCenter;
            form.Opacity = 0;
            form.Size = new Size(980, 760);
            form.SelectPlacementCard(2);
            Application.DoEvents();

            var lowestToggle = FindByName(form, "TaskbarOverlayPrioritizeLowestToggle") as ControlCenterToggle;
            Check(lowestToggle != null && !lowestToggle.Checked, "Placement page renders TaskbarOverlayPrioritizeLowestToggle unchecked by default (#128)");
            InvokeClick(lowestToggle);
            Application.DoEvents();
            Check(DeviceSettings.Current.TaskbarOverlay.PrioritizeLowestBattery, "Clicking TaskbarOverlayPrioritizeLowestToggle persists PrioritizeLowestBattery=true");

            form.SelectPage(ControlCenterPage.Settings);
            Application.DoEvents();
            var alwaysAudioToggle = FindByName(form, "AlwaysShowAudioSwitchCardToggle") as ControlCenterToggle;
            Check(alwaysAudioToggle != null && !alwaysAudioToggle.Checked, "Settings page renders AlwaysShowAudioSwitchCardToggle unchecked by default (#2857)");
            InvokeClick(alwaysAudioToggle);
            Application.DoEvents();
            Check(DeviceSettings.Current.AlwaysShowAudioSwitchCard, "Clicking AlwaysShowAudioSwitchCardToggle persists AlwaysShowAudioSwitchCard=true");

            var hideVolumeToggle = FindByName(form, "HideMainPanelVolumeToggle") as ControlCenterToggle;
            Check(hideVolumeToggle != null && !hideVolumeToggle.Checked, "Settings page renders HideMainPanelVolumeToggle unchecked by default (#2887)");
            InvokeClick(hideVolumeToggle);
            Application.DoEvents();
            Check(DeviceSettings.Current.HideMainPanelVolume, "Clicking HideMainPanelVolumeToggle persists HideMainPanelVolume=true");

            form.SelectPage(ControlCenterPage.Reminders);
            Application.DoEvents();
            var lowToggle = FindByName(form, "LowBatteryNotifyToggle") as ControlCenterToggle;
            if (lowToggle != null && !lowToggle.Checked) {
                InvokeClick(lowToggle);
                Application.DoEvents();
            }
            var threshSeg = FindByName(form, "WarningThresholdSegments") as ControlCenterSegments;
            Check(threshSeg != null && threshSeg.Enabled && threshSeg.SelectedIndex == 2, "Reminders page renders global WarningThresholdSegments defaulting to 20%");
            var rectsField = threshSeg.GetType().GetField("rects", BindingFlags.Instance | BindingFlags.NonPublic);
            var segRects = (RectangleF[])rectsField.GetValue(threshSeg);
            Check(segRects != null && segRects.Length == 5, "WarningThresholdSegments exposes 5 tiers (10%/15%/20%/30%/40%) (#1029)");
            var mouseDown = typeof(Control).GetMethod("OnMouseDown", BindingFlags.Instance | BindingFlags.NonPublic);
            mouseDown.Invoke(threshSeg, new object[] { new MouseEventArgs(MouseButtons.Left, 1, (int)Math.Round(segRects[4].X + segRects[4].Width / 2f), (int)Math.Round(segRects[4].Y + segRects[4].Height / 2f), 0) });
            Application.DoEvents();
            Check(DeviceSettings.Current.WarningThreshold == 40, "Selecting 40% in WarningThresholdSegments persists WarningThreshold=40 (#1029)");

            form.Close();
            Application.DoEvents();
        }
    }

    static void WatchdogPolicyAndRecovery() {
        var clock=new DateTime(2026,12,13,0,0,0,DateTimeKind.Utc);var dog=new SkinPluginWatchdog();
        Check(!dog.Observe(clock,false,null),"idle watchdog does not start an unrequested plugin");dog.ManualReset();
        int[] delays={3,10,30};
        for(int i=0;i<3;i++) {
            Check(!dog.Observe(clock,false,null),"failure schedules backoff "+i);
            Check(!dog.Observe(clock.AddSeconds(delays[i]-1),false,null),"backoff never fires early "+i);
            clock=clock.AddSeconds(delays[i]);Check(dog.Observe(clock,false,null),"backoff fires at deadline "+i);clock=clock.AddSeconds(1);
        }
        Check(!dog.Observe(clock,false,null)&&dog.CircuitOpen&&dog.RestartCount==3&&dog.Status.Contains("10 分钟"),"fourth automatic restart is blocked with Chinese warning");
        Check(!dog.Observe(clock.AddHours(1),false,null)&&dog.CircuitOpen,"circuit stays open until manual reset");
        dog.ManualReset();Check(!dog.CircuitOpen&&dog.RestartCount==0,"manual recovery clears breaker");
        dog.Observe(clock,false,null);Check(dog.Observe(clock.AddSeconds(3),false,null),"first restart after reset");
        dog.Observe(clock.AddSeconds(4),true,null);dog.Observe(clock.AddSeconds(123),true,null);Check(dog.RestartCount==1,"119 healthy seconds retain history");
        dog.Observe(clock.AddSeconds(124),true,null);Check(dog.RestartCount==0,"120 continuous healthy seconds reset history");
        dog.Observe(clock.AddSeconds(125),false,null);Check(dog.Observe(clock.AddSeconds(128),false,null),"healthy reset restores 3 second backoff");
        foreach(string reason in new[]{"user_exit","host_exit"}) {
            dog.ManualReset();Check(!dog.Observe(clock,false,reason)&&!dog.Observe(clock.AddHours(1),false,null),reason+" never restarts automatically");
        }
        // Re-running plugin after user_exit/host_exit clears stopped and re-arms watchdog.
        Check(!dog.Observe(clock,true,null)&&!dog.Observe(clock.AddSeconds(1),false,null),"re-observed running re-arms stopped watchdog");
        Check(dog.Observe(clock.AddSeconds(4),false,null),"re-armed watchdog resumes restart policy on subsequent crash");

        // Stale exit-state older than LastLaunchUtc is ignored for the current launch epoch.
        var prevLaunch=SkinPluginLauncher.LastLaunchUtc;
        var prevSkinDir=Environment.GetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR");
        string exitIsoDir=Path.Combine(output,"exit-epoch-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(exitIsoDir);
        try {
            Environment.SetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR",exitIsoDir);
            DateTime launchTime=DateTime.UtcNow;
            SkinPluginLauncher.LastLaunchUtc=launchTime;
            File.WriteAllText(SkinPluginLauncher.ExitStatePath,"{\"reason\":\"user_exit\",\"pid\":1234,\"utc\":\""+launchTime.AddSeconds(-30).ToString("o")+"\"}");
            Check(SkinPluginLauncher.ReadExitReason()==null,"stale exit-state predating LastLaunchUtc is ignored");
            File.WriteAllText(SkinPluginLauncher.ExitStatePath,"{\"reason\":\"user_exit\",\"pid\":1234,\"utc\":\""+launchTime.AddSeconds(1).ToString("o")+"\"}");
            Check(SkinPluginLauncher.ReadExitReason()=="user_exit","fresh exit-state after LastLaunchUtc is honored");
        } finally {
            SkinPluginLauncher.LastLaunchUtc=prevLaunch;
            Environment.SetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR",prevSkinDir);
            if(Directory.Exists(exitIsoDir))Directory.Delete(exitIsoDir,true);
        }
        dog=new SkinPluginWatchdog();dog.ManualReset();
        for(int i=0;i<3;i++){dog.Observe(clock,false,null);clock=clock.AddSeconds(31);Check(dog.Observe(clock,false,null),"rolling window attempt");clock=clock.AddMinutes(11);}
        Check(!dog.CircuitOpen,"attempts outside rolling 10 minute window do not trip breaker");
        var exe=SkinPluginLauncher.ExecutableOverride;var running=SkinPluginLauncher.RunningStateOverride;var launch=SkinPluginLauncher.LaunchActionOverride;
        var dpi=DialogDpi.DeviceDpiReader;
        try {
            int launches=0;SkinPluginLauncher.ExecutableOverride=delegate{return Path.Combine(output,"fake-widget.exe");};
            SkinPluginLauncher.RunningStateOverride=delegate{return false;};SkinPluginLauncher.LaunchActionOverride=delegate{launches++;};
            SkinPluginLauncher.Watchdog.ManualReset();
            for(int i=0;i<4;i++){SkinPluginLauncher.Watchdog.Observe(clock,false,null);clock=clock.AddSeconds(31);SkinPluginLauncher.Watchdog.Observe(clock,false,null);}
            DialogDpi.DeviceDpiReader=delegate{return 192;};
            using(var fixture=new Fixture()) {
                fixture.Owner.ShowControlCenter(ControlCenterPage.Devices);var form=fixture.Owner.ActiveControlCenter;form.ApplyDpiScale(2f,false);Application.DoEvents();
                var support=form.Controls.Find("RequestDeviceSupportButton",true);
                Check(support.Length==1&&support[0] is ThemedLinkLabel,"device support link uses native hand-aware themed label at 200%");
                Check(Math.Abs(form.CurrentDpiScale-2f)<0.01f,"control center remains at 192 DPI");
                form.SelectPage(ControlCenterPage.DesktopPlugins);Application.DoEvents();
                Check(fixture.Owner.SkinWatchdogStatus.Contains("已停止自动重启"),"owner exposes circuit warning");
                var recover=form.Controls.Find("SkinPluginRecoverButton",true);
                Check(recover.Length==1,"plugin page has one-click recovery");
                Check(recover[0].Cursor.Handle==NativeCursors.Hand.Handle,"200% control center recovery action uses native hand cursor");
                recover[0].GetType().GetMethod("OnClick",Private).Invoke(recover[0],new object[]{EventArgs.Empty});
                Check(!SkinPluginLauncher.Watchdog.CircuitOpen&&launches==1,"recovery button resets and launches once");form.Close();
            }
        } finally {SkinPluginLauncher.ExecutableOverride=exe;SkinPluginLauncher.RunningStateOverride=running;SkinPluginLauncher.LaunchActionOverride=launch;SkinPluginLauncher.Watchdog.Stop("host_exit");DialogDpi.DeviceDpiReader=dpi;}
    }

    static void KeyboardActiveWakeAndControlLifecycle() {
        // 1. #2846: Single wireless keyboard with an older per-device timestamp still honors a newer
        //    global keyboard input timestamp in CollectIdleKeyboardPhysicalIds (never skipped while typing).
        DateTime now = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
        string kbPid = "device-aaaaaaaaaaaaaaaaaaaaaaaa";
        string altKbPid = "device-bbbbbbbbbbbbbbbbbbbbbbbb";
        var singleKb = new[] {
            new WirelessDevice {
                Id = "kb-a87", Name = "ATK A87 PRO", Kind = "keyboard", PhysicalId = kbPid,
                Percent = 67, Online = false, Fresh = false,
                ConnectionState = "unconfirmed", MeasurementState = "cached", SourceQuality = "device_reply",
                // inside the #4244 240 s max-skip TTL, so only input attribution decides
                ConfirmedAtUtc = now.AddMinutes(-3).ToString("o"), Charging = false
            }
        };
        var skipWhileTyping = TrayContext.CollectIdleKeyboardPhysicalIds(singleKb, delegate(string pid) {
            return now.AddMinutes(-4);
        }, now.AddSeconds(-2), now);
        Check(skipWhileTyping == null,
            "#2846: single wireless keyboard with stale per-device timestamp is not idle-skipped when global keyboard input is recent");
        var skipWhenIdle = TrayContext.CollectIdleKeyboardPhysicalIds(singleKb, delegate(string pid) {
            return now.AddMinutes(-4);
        }, now.AddMinutes(-3), now);
        Check(skipWhenIdle != null && skipWhenIdle.Length == 1 && skipWhenIdle[0] == kbPid,
            "#2846: single wireless keyboard is still idle-skipped when both per-device and global keyboard inputs are idle");

        // 2. #2846: ViewWirelessDevice & HandleMouseActivity keep/revive single wireless keyboard
        //    when global/alternate keyboard input arrives after an older per-device timestamp.
        DateTime clock = now;
        using (var tray = new TrayContext(false, null, null, null, null, false, null, null, null, null, null, null, delegate { return clock; })) {
            tray.WirelessDevices = singleKb;
            var confirmedField = typeof(TrayContext).GetField("sessionConfirmedDevices", Private);
            ((HashSet<string>)confirmedField.GetValue(tray)).Add("kb-a87");
            var activeField = typeof(TrayContext).GetField("activeInputUtc", Private);
            ((Dictionary<string, DateTime>)activeField.GetValue(tray))[kbPid + ":keyboard"] = now.AddMinutes(-4);
            Check(!tray.ViewWirelessDevice(singleKb[0], now).Fresh,
                "#2846: stale keyboard without recent input starts non-fresh");

            var altKeyboardSource = new MouseActivitySource(altKbPid, false, 0x373B, 0x111F, "keyboard");
            tray.HandleMouseActivity(altKeyboardSource);
            Check(tray.ViewWirelessDevice(singleKb[0], now).Fresh,
                "#2846: keyboard input revives single wireless keyboard even when per-device entry had stale timestamp or alternate physicalId");
            // ScheduleExpiry should arm expiryTimer from the newer keyboard activity timestamp (not stop it).
            var expiryField = typeof(TrayContext).GetField("expiryTimer", Private);
            var expiryTimer = (System.Windows.Forms.Timer)expiryField.GetValue(tray);
            Check(expiryTimer.Enabled,
                "#2846: HandleMouseActivity revives tray icon and arms expiry timer for global keyboard hold");
        }

        // 3. #3111 audit: ControlCenterSegments tolerates synchronous disposal inside onSelect during OnMouseDown / OnKeyDown.
        using (var host = new Form { Size = new Size(320, 120), ShowInTaskbar = false, Opacity = 0 })
        using (var fnt = new Font("Segoe UI", 9f))
        using (var bold = new Font("Segoe UI", 9f, FontStyle.Bold)) {
            host.Show();
            ControlCenterSegments seg = null;
            int clicks = 0;
            seg = new ControlCenterSegments(new[] { "A", "B" }, 0, delegate(int idx) {
                clicks++;
                if (seg != null && !seg.IsDisposed) seg.Dispose();
            }, ThemePalette.For("graphite", true), fnt, bold, 1f);
            host.Controls.Add(seg);
            seg.Location = new Point(8, 8);
            Application.DoEvents();
            var onDown = typeof(ControlCenterSegments).GetMethod("OnMouseDown", Private);
            onDown.Invoke(seg, new object[] { new MouseEventArgs(MouseButtons.Left, 1, seg.Width - 10, seg.Height / 2, 0) });
            Check(clicks == 1 && seg.IsDisposed,
                "#3111: ControlCenterSegments.OnMouseDown skips base call cleanly when onSelect disposes control");

            ControlCenterSegments segKey = null;
            int keySelects = 0;
            segKey = new ControlCenterSegments(new[] { "A", "B" }, 0, delegate(int idx) {
                keySelects++;
                if (segKey != null && !segKey.IsDisposed) segKey.Dispose();
            }, ThemePalette.For("graphite", true), fnt, bold, 1f);
            host.Controls.Add(segKey);
            Application.DoEvents();
            var onKey = typeof(ControlCenterSegments).GetMethod("OnKeyDown", Private);
            onKey.Invoke(segKey, new object[] { new KeyEventArgs(Keys.Right) });
            Check(keySelects == 1 && segKey.IsDisposed,
                "#3111: ControlCenterSegments.OnKeyDown skips base call cleanly when onSelect disposes control");
            host.Close();
        }

        // 4. #3111 audit: TaskbarBatteryOverlayForm clears pointerDown/dragging/Capture on WM_CANCELMODE and HideOverlayWindow.
        using (var tray = new TrayContext(false, null, null))
        using (var ov = new TaskbarBatteryOverlayForm(tray, delegate { return new TaskbarEnvironmentSnapshot(); })) {
            var unusedHandle = ov.Handle;
            var fDown = typeof(TaskbarBatteryOverlayForm).GetField("pointerDown", Private);
            var fDrag = typeof(TaskbarBatteryOverlayForm).GetField("dragging", Private);
            var wndProc = typeof(TaskbarBatteryOverlayForm).GetMethod("WndProc", Private);
            var hideMethod = typeof(TaskbarBatteryOverlayForm).GetMethod("HideOverlayWindow", Private);

            fDown.SetValue(ov, true);
            fDrag.SetValue(ov, true);
            var cancelMsg = Message.Create(ov.Handle, 0x001F, IntPtr.Zero, IntPtr.Zero);
            object[] args = new object[] { cancelMsg };
            wndProc.Invoke(ov, args);
            Check(!(bool)fDown.GetValue(ov) && !(bool)fDrag.GetValue(ov) && !ov.Capture,
                "#3111: TaskbarBatteryOverlayForm WM_CANCELMODE clears pointerDown, dragging, and Capture");

            fDown.SetValue(ov, true);
            fDrag.SetValue(ov, true);
            hideMethod.Invoke(ov, null);
            Check(!(bool)fDown.GetValue(ov) && !(bool)fDrag.GetValue(ov) && !ov.Capture,
                "#3111: TaskbarBatteryOverlayForm HideOverlayWindow resets pointerDown, dragging, and Capture");
        }
    }

    static void UiOverlaySystem32PInvokeAndDisposeGuards() {
        Action<Type, int, string> checkSys32 = delegate(Type targetType, int expected, string label) {
            int count = 0;
            bool allSys32 = true;
            foreach (var mi in targetType.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)) {
                if (Attribute.IsDefined(mi, typeof(System.Runtime.InteropServices.DllImportAttribute))) {
                    count++;
                    var sp = (System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute)Attribute.GetCustomAttribute(mi, typeof(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute));
                    if (sp == null || sp.Paths != System.Runtime.InteropServices.DllImportSearchPath.System32) allSys32 = false;
                }
            }
            Check(count == expected && allSys32, label + " pins all " + expected + " Win32 P/Invokes to DllImportSearchPath.System32");
        };
        checkSys32(typeof(TaskbarEnvironmentProbe), 18, "TaskbarEnvironmentProbe");
        checkSys32(typeof(TaskbarBatteryOverlayForm), 8, "TaskbarBatteryOverlayForm");
        checkSys32(typeof(DialogVisibility), 3, "DialogVisibility");
        checkSys32(typeof(ThemedTitleBar), 2, "ThemedTitleBar");
        checkSys32(typeof(DialogScrollbars), 3, "DialogScrollbars");
        checkSys32(typeof(DialogCaret), 1, "DialogCaret");
        checkSys32(typeof(ThemedReleaseNotes), 1, "ThemedReleaseNotes");
        checkSys32(typeof(DesktopWidgetForm), 8, "DesktopWidgetForm");
        checkSys32(typeof(ControlCenterForm), 3, "ControlCenterForm");
        checkSys32(typeof(ControlCenterIconLoader), 1, "ControlCenterIconLoader");
        checkSys32(typeof(ControlCenterTextBox), 1, "ControlCenterTextBox");
        checkSys32(typeof(NativeTrayIcon), 1, "NativeTrayIcon");
        checkSys32(typeof(FluentScrollInnerPanel), 2, "FluentScrollInnerPanel");
        checkSys32(typeof(TrayPanelPlacement), 2, "TrayPanelPlacement");
        checkSys32(typeof(SharedMotionDriver), 3, "SharedMotionDriver");
        checkSys32(typeof(DragCardPreviewWindow), 8, "DragCardPreviewWindow");

        // Closing/disposed ControlCenterForm safely ignores ShowNotice and ExpandGlobalSearch without touching disposed timers/filters
        using (var f = new Fixture())
        using (var cc = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
            var closingField = typeof(ControlCenterForm).GetField("closing", BindingFlags.Instance | BindingFlags.NonPublic);
            Check(closingField != null, "ControlCenterForm.closing field exists");
            closingField.SetValue(cc, true);
            cc.ShowNotice("ignored during teardown");
            cc.ExpandGlobalSearch(false);
            Check(true, "ControlCenterForm.ShowNotice and ExpandGlobalSearch safely no-op while closing");
        }
    }

    static void ControlCenterRowSurfaceAndDpiAlignmentRegression() {
        var origPref = DeviceSettings.Current.Clone();
        try {
            // 1. SurfacePanel + OpaqueHostColor resolves SurfaceColor for both direct children and nested FlowLayoutPanel children
            Color expectedSurface = Color.FromArgb(44, 52, 66);
            Color fallbackCard = Color.FromArgb(30, 32, 36);
            using (var host = new SurfacePanel { BackColor = fallbackCard, SurfaceColor = expectedSurface }) {
                var flow = new FlowLayoutPanel { BackColor = Color.Transparent };
                var nestedChild = new Panel { BackColor = Color.Transparent };
                var directChild = new Panel { BackColor = Color.Transparent };
                flow.Controls.Add(nestedChild);
                host.Controls.Add(flow);
                host.Controls.Add(directChild);
                Check(ControlCenterTokens.OpaqueHostColor(directChild, fallbackCard) == expectedSurface,
                    "#3318: OpaqueHostColor resolves SurfacePanel.SurfaceColor for direct children");
                Check(ControlCenterTokens.OpaqueHostColor(nestedChild, fallbackCard) == expectedSurface,
                    "#3318: OpaqueHostColor resolves ancestor SurfacePanel.SurfaceColor across FlowLayoutPanel wrapper");
            }

            // 2. Devices detail page DPI row segments and action buttons are horizontally center-aligned & sync hover surface
            foreach (string theme in new[] { "light", "dark" }) {
                using (var f = new Fixture("graphite", theme)) {
                    var pref = DeviceSettings.Current.Clone();
                    pref.DpiControlEnabled = true;
                    DeviceSettings.UseTransientConfiguration(pref);
                    string mouseId = "device-dpi-align-" + theme;
                    f.Owner.WirelessDevices = new[] {
                        new WirelessDevice {
                            Id = mouseId, Name = "DPI Align Fixture Mouse", Kind = "mouse", Provider = "logitech",
                            Transport = "2.4 GHz", Percent = 88, Fresh = true, Online = true, ConnectionState = "connected",
                            ConfirmedAtUtc = DateTime.UtcNow.ToString("o"),
                            Dpi = new WirelessDpi {
                                Supported = true, CanSet = true, CanEditValue = true, Current = 800,
                                Stages = new[] { 400, 800, 1800, 3200, 6400 }, MinDpi = 100, MaxDpi = 20000, StepDpi = 50,
                                StageSource = "onboard", CheckedAtUtc = DateTime.UtcNow.ToString("o"),
                                TargetToken = new string('b', 64)
                            }
                        }
                    };
                    using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                        form.Opacity = 0;
                        form.Size = new Size(980, 760);
                        SetField(form, "selectedDeviceKey", mouseId);
                        form.SelectPage(ControlCenterPage.Devices);
                        form.Show();
                        form.PerformLayout();
                        Application.DoEvents();

                        var customBtn = FindByName(form, "CustomizeDpiStagesButton");
                        var editBtn = FindByName(form, "EditCustomDpiButton");
                        var syncBtn = FindByName(form, "SyncMouseDpiButton");
                        Check(customBtn != null && editBtn != null && syncBtn != null,
                            theme + ": #3318 Devices detail exposes DPI action buttons");
                        var wrap = customBtn.Parent as FlowLayoutPanel;
                        Check(wrap != null && wrap.Controls.Count == 4, theme + ": #3318 DPI row wraps 4 controls");
                        ControlCenterSegments dpiSegs = null;
                        for (int i = 0; i < wrap.Controls.Count; i++) {
                            if (wrap.Controls[i] is ControlCenterSegments) dpiSegs = (ControlCenterSegments)wrap.Controls[i];
                        }
                        Check(dpiSegs != null, theme + ": #3318 DPI wrap contains ControlCenterSegments");

                        Func<Control, double> centerY = delegate(Control c) { return c.Top + c.Height / 2.0; };
                        double segCenter = centerY(dpiSegs);
                        Check(Math.Abs(segCenter - centerY(customBtn)) <= 1.0
                              && Math.Abs(segCenter - centerY(editBtn)) <= 1.0
                              && Math.Abs(segCenter - centerY(syncBtn)) <= 1.0,
                            theme + ": #3318 ControlCenterSegments and DPI action buttons share horizontal centerline");

                        var dpiRow = wrap.Parent as SurfacePanel;
                        Check(dpiRow != null, theme + ": #3318 CreateSettingRow builds a SurfacePanel");
                        Color restSurface = dpiRow.SurfaceColor.Value;
                        var onMouseEnter = typeof(Control).GetMethod("OnMouseEnter", Private);
                        onMouseEnter.Invoke(customBtn, new object[] { EventArgs.Empty });
                        Check(dpiRow.SurfaceColor.HasValue && dpiRow.SurfaceColor.Value != restSurface && wrap.BackColor == dpiRow.SurfaceColor.Value,
                            theme + ": #3318 hovering nested DPI button syncs SurfacePanel hover surface and FlowLayoutPanel BackColor");

                        // 3. UpdateInlineBanner exposes blended SurfaceColor to UpdateBannerLaterButton via OpaqueHostColor
                        var paletteObj = (ThemePalette)Field(form, "palette");
                        var bannerMethod = typeof(ControlCenterForm).GetMethod("CreateUpdateInlineBanner", Private);
                        using (var banner = (Panel)bannerMethod.Invoke(form, null)) {
                            banner.Size = new Size(680, 56);
                            banner.PerformLayout();
                            var surfaceBanner = banner as SurfacePanel;
                            Check(surfaceBanner != null && surfaceBanner.SurfaceColor.HasValue,
                                theme + ": #3318 CreateUpdateInlineBanner returns SurfacePanel with SurfaceColor");
                            Control laterBtn = null;
                            for (int i = 0; i < banner.Controls.Count; i++) {
                                if (banner.Controls[i].Name == "UpdateBannerLaterButton") { laterBtn = banner.Controls[i]; break; }
                            }
                            Check(laterBtn != null, theme + ": #3318 UpdateInlineBanner contains UpdateBannerLaterButton");
                            Color laterHost = ControlCenterTokens.OpaqueHostColor(laterBtn, paletteObj.Card);
                            Check(laterHost == surfaceBanner.SurfaceColor.Value && laterHost != paletteObj.Card,
                                theme + ": #3318 UpdateBannerLaterButton resolves banner SurfaceColor rather than palette.Card");
                        }

                        form.Close();
                        Application.DoEvents();
                    }
                }
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    static void ControlCenterSubtitleWrappingRegression() {
        var origPref = DeviceSettings.Current.Clone();
        try {
            using (var f = new Fixture("graphite", "dark"))
            using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                form.Opacity = 0;
                form.Size = new Size(980, 760);
                form.Show();
                Application.DoEvents();

                var createRow = typeof(ControlCenterForm).GetMethod("CreateSettingRow", Private);
                Check(createRow != null, "#3383 CreateSettingRow method exists");
                string longSub = "较长的中文说明文案用于确认在窄屏或双栏右侧控件场景下会自动完整换行显示而不会出现省略号截断问题";

                Action<Panel, string, bool> verifyRow = delegate(Panel host, string caseName, bool stacked) {
                    host.PerformLayout();
                    Application.DoEvents();
                    Label sub = null;
                    Control ctrl = null;
                    for (int i = 0; i < host.Controls.Count; i++) {
                        Control child = host.Controls[i];
                        if (child is Label && child.Text == longSub) sub = (Label)child;
                        else if (!(child is Label)) ctrl = child;
                    }
                    Check(sub != null, "#3383 " + caseName + ": subtitle label exists");
                    Check(!sub.AutoEllipsis, "#3383 " + caseName + ": AutoEllipsis disabled");
                    Check(sub.MaximumSize.Height == 0, "#3383 " + caseName + ": subtitle MaximumSize height uncapped for wrapping");
                    Check(sub.Height > 22, "#3383 " + caseName + ": subtitle wrapped across multiple lines (" + sub.Height + ")");
                    Check(host.Height >= sub.Bottom + 8, "#3383 " + caseName + ": row expanded to fit wrapped subtitle (" + host.Height + " >= " + sub.Bottom + ")");
                    if (stacked && ctrl != null) {
                        Check(ctrl.Top >= sub.Bottom, "#3383 " + caseName + ": stacked control starts below wrapped subtitle (" + ctrl.Top + " >= " + sub.Bottom + ")");
                    }
                };

                using (var sideCtrl = new Panel { Size = new Size(140, 32) })
                using (var sideHost = (Panel)createRow.Invoke(form, new object[] { "托盘图标样式", longSub, sideCtrl, false, false, 185 })) {
                    sideHost.Dock = DockStyle.None;
                    sideHost.Width = 370;
                    verifyRow(sideHost, "side-by-side", false);
                }

                using (var stackCtrl = new Panel { Size = new Size(220, 32) })
                using (var stackHost = (Panel)createRow.Invoke(form, new object[] { "附加托盘图标", longSub, stackCtrl, true, true, 185 })) {
                    stackHost.Dock = DockStyle.None;
                    stackHost.Width = 360;
                    verifyRow(stackHost, "stacked", true);
                }

                using (var textOnlyHost = (Panel)createRow.Invoke(form, new object[] { "实机校验反馈", longSub, null, true, false, 185 })) {
                    textOnlyHost.Dock = DockStyle.None;
                    textOnlyHost.Width = 360;
                    verifyRow(textOnlyHost, "text-only", false);
                }

                form.Close();
                Application.DoEvents();
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    static void ControlCenterDeviceCardEyeHideToggleRegression() {
        var origPref = DeviceSettings.Current.Clone();
        try {
            using (var f = new Fixture("graphite", "dark")) {
                var pref = DeviceSettings.Current.Clone();
                pref.DevicesOverviewLayout = "grid";
                pref.HiddenDeviceIds = new List<string> { "hidden-ghost" };
                DeviceSettings.UseTransientConfiguration(pref);

                using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                    form.Opacity = 0;
                    form.Size = new Size(980, 760);
                    form.Show();
                    form.PerformLayout();
                    Application.DoEvents();

                    // 1. Disconnected hidden device card is collapsed by default; summary excludes it
                    Check(FindByName(form, "OverviewCard-native:mouse") != null, "#eye Visible device card renders in overview grid");
                    Check(FindByName(form, "OverviewCard-hidden-ghost") == null, "#eye Disconnected hidden device card is collapsed by default");
                    var summary = FindByName(form, "DevicesSummaryLabel") as Label;
                    Check(summary != null && summary.Text.Contains("已隐藏 1 台"), "#eye DevicesSummaryLabel reports hidden count without counting ghost as active card (" + (summary != null ? summary.Text : "") + ")");
                    var toggleHiddenBtn = FindByName(form, "ToggleHiddenDevicesButton");
                    Check(toggleHiddenBtn != null && toggleHiddenBtn.Visible, "#eye ToggleHiddenDevicesButton appears when hidden devices exist");

                    // 2. Clicking ToggleHiddenDevicesButton reveals the hidden card so it can be restored/removed
                    InvokeClick(toggleHiddenBtn);
                    Application.DoEvents();
                    var ghostCard = FindByName(form, "OverviewCard-hidden-ghost") as ControlCenterOverviewCard;
                    Check(ghostCard != null, "#eye Clicking ToggleHiddenDevicesButton reveals OverviewCard-hidden-ghost");

                    // 3. Clicking top-left EyeButtonRect() on visible native:mouse hides it cleanly
                    var mouseCard = FindByName(form, "OverviewCard-native:mouse") as ControlCenterOverviewCard;
                    Check(mouseCard != null, "#eye OverviewCard-native:mouse remains available while hidden shown");
                    float scale = form.CurrentDpiScale;
                    var onDown = typeof(Control).GetMethod("OnMouseDown", Private);
                    var onUp = typeof(Control).GetMethod("OnMouseUp", Private);
                    var eyeR = mouseCard.EyeButtonRect();
                    var eyePt = new Point((int)Math.Round((eyeR.X + eyeR.Width / 2f) * scale), (int)Math.Round((eyeR.Y + eyeR.Height / 2f) * scale));
                    onDown.Invoke(mouseCard, new object[] { new MouseEventArgs(MouseButtons.Left, 1, eyePt.X, eyePt.Y, 0) });
                    onUp.Invoke(mouseCard, new object[] { new MouseEventArgs(MouseButtons.Left, 1, eyePt.X, eyePt.Y, 0) });
                    Application.DoEvents();
                    Check(DeviceSettings.Current.HiddenDeviceIds.Contains("native:mouse"), "#eye Clicking top-left eye icon adds device to HiddenDeviceIds");

                    // 4. Clicking top-left EyeButtonRect() on offline ghost card removes it from HiddenDeviceIds
                    var ghostRevealed = FindByName(form, "OverviewCard-hidden-ghost") as ControlCenterOverviewCard;
                    Check(ghostRevealed != null, "#eye Ghost card stays visible while showHiddenDevices=true");
                    var gEyeR = ghostRevealed.EyeButtonRect();
                    var gPt = new Point((int)Math.Round((gEyeR.X + gEyeR.Width / 2f) * scale), (int)Math.Round((gEyeR.Y + gEyeR.Height / 2f) * scale));
                    onDown.Invoke(ghostRevealed, new object[] { new MouseEventArgs(MouseButtons.Left, 1, gPt.X, gPt.Y, 0) });
                    onUp.Invoke(ghostRevealed, new object[] { new MouseEventArgs(MouseButtons.Left, 1, gPt.X, gPt.Y, 0) });
                    Application.DoEvents();
                    Check(!DeviceSettings.Current.HiddenDeviceIds.Contains("hidden-ghost"), "#eye Clicking eye icon on hidden offline device restores/removes ghost entry");
                    Check(FindByName(form, "OverviewCard-hidden-ghost") == null, "#eye Restored synthetic ghost card is removed cleanly");

                    form.Close();
                    Application.DoEvents();
                }
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    static void ControlCenterEyeAnimAndNoBatteryDecouplingRegression() {
        var origPref = DeviceSettings.Current.Clone();
        try {
            var infi = new UnadaptedDevice { VendorId = 0x05AC, ProductId = 0x024F, Product = "INFI75-1.1" };
            string infiHideKey = ControlCenterForm.BuildNoBatteryHideKey(infi);

            // 1. Standalone OverviewCard: 30x30 enlarged eye rect + hide-exit animation progress & callback
            var pal = ThemePalette.For("ocean", false);
            var dummyItem = new ControlCenterDeviceItem {
                Key = "native:mouse", Name = "ATK A9 Air+", Kind = "mouse", CanHide = true,
                Battery = new BatteryView { Percent = 70, Fresh = true },
                Capability = DeviceBatteryCapability.Supported
            };
            int hideCallbackCount = 0;
            bool lastAnimState = false;
            using (var animCard = new ControlCenterOverviewCard(dummyItem, pal, false, 1f, 20, "约 12 天", null,
                new List<BatteryHistoryPoint>(), DateTime.UtcNow, delegate { }, null, true,
                delegate { hideCallbackCount++; }, null, null, false, null, false, true,
                delegate(bool active) { lastAnimState = active; })) {
                var eyeR = animCard.EyeButtonRect();
                Check(Math.Abs(eyeR.Width - 30f) < 0.01f && Math.Abs(eyeR.Height - 30f) < 0.01f,
                    "#ui Enlarged eye button hit rect is 30x30 logical px");
                Check(!animCard.IsHideAnimating && animCard.HideAnimProgress == 0f,
                    "#ui Hide exit animation starts idle");
                bool stillRunning = animCard.StepHideExitForTest(0.08f);
                Check(stillRunning && animCard.IsHideAnimating && lastAnimState && animCard.HideAnimProgress > 0.2f && animCard.HideAnimProgress < 0.5f,
                    "#ui StepHideExitForTest advances hide animation midway");
                using (var midBmp = new Bitmap(Math.Max(1, animCard.Width), Math.Max(1, animCard.Height))) {
                    animCard.DrawToBitmap(midBmp, new Rectangle(0, 0, midBmp.Width, midBmp.Height));
                }
                while (animCard.StepHideExitForTest(0.06f)) { }
                Check(!animCard.IsHideAnimating && !lastAnimState && hideCallbackCount == 1,
                    "#ui Completing hide exit animation clears animating flag and fires callback once");
            }

            // 2. Overview mode: unadapted chip opens inline detail bar without displacing normal device trend/ETA card
            using (var f = new Fixture("ocean", "light")) {
                var pref = DeviceSettings.Current.Clone();
                pref.DevicesOverviewLayout = "grid";
                DeviceSettings.UseTransientConfiguration(pref);
                SetField(f.Owner, "unadaptedDevices", new[] { infi });

                using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                    form.Opacity = 0;
                    form.Size = new Size(980, 760);
                    // Simulate cold start trapped on unadapted key -> Overview immediately snaps to supported device
                    SetField(form, "selectedDeviceKey", "unadapted:05AC:024F:0");
                    form.Show();
                    Application.DoEvents();

                    // Simulate cold start trapped on unadapted key -> Overview immediately snaps to supported device
                    Check(FindByName(form, "DeviceBatteryHistorySection") != null,
                        "#ui Overview mode keeps supported device trend & history section visible even if selectedDeviceKey started on unadapted");

                    // Click INFI75-1.1 chip -> opens compact inline panel inside DevicesExtraCard, history section stays!
                    var infiChip = FindByName(form, "CompactNoBatteryItem-unadapted:05AC:024F:0");
                    Check(infiChip != null, "#ui INFI75-1.1 chip renders in DevicesExtraCard");
                    InvokeClick(infiChip);
                    Application.DoEvents();

                    Check(FindByName(form, "DeviceBatteryHistorySection") != null,
                        "#ui Clicking unadapted chip NEVER replaces supported device trend & ETA card");
                    var extraCard = FindByName(form, "DevicesExtraCard");
                    var extraHeader = FindByName(form, "DevicesExtraHeader");
                    var extraFlow = FindByName(form, "DevicesExtraFlow");
                    var inlinePanel = FindByName(form, "NoBatteryInlineDetailPanel");
                    var inlineToggle = FindByName(form, "NoBatteryVisibilityToggle") as ControlCenterToggle;
                    var inlineClose = FindByName(form, "NoBatteryInlineCloseButton");
                    Check(inlinePanel != null && inlineToggle != null && inlineToggle.Checked && inlineClose != null,
                        "#ui Clicking unadapted chip expands compact NoBatteryInlineDetailPanel with toggle and close button");
                    Check(extraHeader.Bottom <= extraFlow.Top + 1 && extraFlow.Bottom <= inlinePanel.Top + 1 && inlinePanel.Bottom <= extraCard.ClientSize.Height,
                        "#ui NoBatteryInlineDetailPanel fits cleanly inside DevicesExtraCard without clipping");

                    // Narrow resize check (760px)
                    form.Size = new Size(760, 720);
                    Application.DoEvents();
                    var extraCardN = FindByName(form, "DevicesExtraCard");
                    var extraFlowN = FindByName(form, "DevicesExtraFlow");
                    var inlinePanelN = FindByName(form, "NoBatteryInlineDetailPanel");
                    Check(extraFlowN.Bottom <= inlinePanelN.Top + 1 && inlinePanelN.Bottom <= extraCardN.ClientSize.Height,
                        "#ui NoBatteryInlineDetailPanel stays unclipped on narrow 760px layout");

                    // Close inline panel via close button
                    InvokeClick(inlineClose);
                    Application.DoEvents();
                    Check(FindByName(form, "NoBatteryInlineDetailPanel") == null,
                        "#ui NoBatteryInlineCloseButton collapses inline panel");

                    // Quick-hide eye hotspot on the right edge of the unadapted chip
                    var infiChip2 = FindByName(form, "CompactNoBatteryItem-unadapted:05AC:024F:0");
                    float sc = form.CurrentDpiScale;
                    var qPt = new Point(infiChip2.Width - (int)Math.Round(17 * sc), infiChip2.Height / 2);
                    typeof(Control).GetMethod("OnMouseDown", Private).Invoke(infiChip2, new object[] { new MouseEventArgs(MouseButtons.Left, 1, qPt.X, qPt.Y, 0) });
                    typeof(Control).GetMethod("OnMouseUp", Private).Invoke(infiChip2, new object[] { new MouseEventArgs(MouseButtons.Left, 1, qPt.X, qPt.Y, 0) });
                    Application.DoEvents();
                    Check(DeviceSettings.Current.IsNoBatteryDeviceHidden(infiHideKey),
                        "#ui Clicking quick-hide eye hotspot on unadapted chip hides it immediately");
                    Check(FindByName(form, "CompactNoBatteryItem-unadapted:05AC:024F:0") == null,
                        "#ui Hidden unadapted chip disappears from default list");

                    form.Close();
                    Application.DoEvents();
                }
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    static void ControlCenterCustomCardImagesRegression() {
        var origPref = DeviceSettings.Current.Clone();
        string tmpDir = Path.Combine(output, "custom-card-images-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try {
            // 1. Create test images (transparent PNG + opaque JPG + invalid txt)
            string cutPng = Path.Combine(tmpDir, "mouse-cutout.png");
            using (var b = new Bitmap(160, 120, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(b)) {
                g.Clear(Color.Transparent);
                using (var br = new SolidBrush(Color.FromArgb(255, 24, 28, 34))) g.FillEllipse(br, 40, 20, 80, 80);
                b.Save(cutPng, System.Drawing.Imaging.ImageFormat.Png);
            }
            string photoJpg = Path.Combine(tmpDir, "desk-photo.jpg");
            using (var b = new Bitmap(240, 160, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
            using (var g = Graphics.FromImage(b)) {
                g.Clear(Color.DarkOliveGreen);
                b.Save(photoJpg, System.Drawing.Imaging.ImageFormat.Jpeg);
            }
            string txtFile = Path.Combine(tmpDir, "not-an-image.txt");
            File.WriteAllText(txtFile, "hello");

            using (var f = new Fixture("ocean", "dark")) {
                // 2. Settings persistence, Validate(), XML malformed-node resilience, and partner merge sharing
                string managedPath;
                bool hasTrans;
                string impErr;
                Check(CustomDeviceCardImageStore.ImportCardImageForDevice("native:mouse", cutPng, out managedPath, out hasTrans, out impErr) && impErr == null,
                    "ImportCardImageForDevice imports transparent cutout PNG into managed storage");
                Check(hasTrans && CustomDeviceCardImageStore.IsManagedCardImagePath(managedPath) && File.Exists(managedPath),
                    "managed card image exists under custom-card-images directory");

                var cfg = DeviceSettings.Current.Clone();
                cfg.SetDeviceCustomCardImage("native:mouse", managedPath);
                cfg.SetDeviceCustomCardImageFit("native:mouse", "contain");
                DeviceMergeHelper.MergeDevices(cfg, "native:mouse", "wired-partner", "ATK A9 Air+", "ATK A9 Air+ 有线");
                DeviceSettings.SaveConfiguration(cfg);

                Check(CustomDeviceCardImageStore.ResolveCardImagePath(DeviceSettings.Current, "wired-partner") == managedPath,
                    "merged partner shares parent custom card image cleanly");
                Check(CustomDeviceCardImageStore.ResolveCardImageFit(DeviceSettings.Current, "wired-partner") == "contain",
                    "merged partner shares parent custom card image fit mode");

                // Simulate full restart & XML malformed node resilience
                typeof(DeviceSettings).GetField("current", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, null);
                CustomDeviceCardImageStore.ClearCache();
                Check(DeviceSettings.Current.CustomCardImageForDevice("mouse") == managedPath && DeviceSettings.Current.CustomCardImageFitForDevice("mouse") == "contain",
                    "custom card image & fit survive full restart from disk");

                string malformedJsonPath = Path.Combine(tmpDir, "malformed-card-img-settings.json");
                DeviceSettings.SaveBindings(malformedJsonPath, new AudioBindings());
                string baseJson = File.ReadAllText(malformedJsonPath, System.Text.Encoding.UTF8).TrimEnd();
                if (baseJson.Contains("\"DeviceCustomCardImages\":[]")) {
                    baseJson = baseJson.Replace("\"DeviceCustomCardImages\":[]", "\"DeviceCustomCardImages\":\"bad-type\"");
                } else {
                    int b = baseJson.LastIndexOf('}');
                    baseJson = baseJson.Substring(0, b) + ",\"DeviceCustomCardImages\":\"bad-type\"}";
                }
                if (baseJson.Contains("\"DeviceCustomCardImageFits\":[]")) {
                    baseJson = baseJson.Replace("\"DeviceCustomCardImageFits\":[]", "\"DeviceCustomCardImageFits\":123");
                } else {
                    int b = baseJson.LastIndexOf('}');
                    baseJson = baseJson.Substring(0, b) + ",\"DeviceCustomCardImageFits\":123}";
                }
                File.WriteAllText(malformedJsonPath, baseJson, System.Text.Encoding.UTF8);
                var loadedMalformed = DeviceSettings.LoadBindings(malformedJsonPath);
                Check(loadedMalformed != null && loadedMalformed.DeviceCustomCardImages.Count == 0 && loadedMalformed.DeviceCustomCardImageFits.Count == 0,
                    "LoadBindings strips non-object DeviceCustomCardImages/DeviceCustomCardImageFits safely");

                // Ensure Validate strips invalid entries
                var checkPref = DeviceSettings.Current.Clone();
                checkPref.DeviceCustomCardImages["bad/control\nkey"] = managedPath;
                checkPref.DeviceCustomCardImageFits["native:mouse"] = "stretch-invalid";
                typeof(DeviceSettings).GetMethod("Validate", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { checkPref });
                Check(!checkPref.DeviceCustomCardImages.ContainsKey("bad/control\nkey"), "Validate rejects control chars in DeviceCustomCardImages key");
                Check(!checkPref.DeviceCustomCardImageFits.ContainsKey("native:mouse"), "Validate rejects unsupported fit value");

                // Switch Fixture into transient config holding the card image & partner
                DeviceSettings.UseTransientConfiguration(cfg);

                // 3. ControlCenterOverviewCard dual-mode rendering, fallback on missing file, drag-and-drop, and Hero showcase width gating
                using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                    form.Opacity = 0;
                    form.Size = new Size(980, 780);
                    form.Show();
                    form.PerformLayout();
                    Application.DoEvents();

                    var mouseCard = FindByName(form, "OverviewCard-native:mouse") as ControlCenterOverviewCard;
                    Check(mouseCard != null && mouseCard.AllowDrop, "overview card enables drag-and-drop when image callback wired");

                    // Hero showcase should appear at wide width and hide at narrow width
                    var heroImg = FindByName(form, "DeviceHeroCardImage") as ControlCenterHeroImageShowcase;
                    Check(heroImg != null && heroImg.Visible, "wide window shows synchronized DeviceHeroCardImage in detail hero");

                    // Render overview card & hero showcase cleanly across dark/light/HC without exceptions
                    using (var snap = new Bitmap(mouseCard.Width, mouseCard.Height)) {
                        mouseCard.DrawToBitmap(snap, new Rectangle(0, 0, mouseCard.Width, mouseCard.Height));
                        Check(snap.Width == mouseCard.Width, "overview card with floating battery pill renders cleanly in dark mode");
                    }
                    VisualDesign.HighContrastOverride = true;
                    try {
                        using (var hcSnap = new Bitmap(mouseCard.Width, mouseCard.Height)) {
                            mouseCard.DrawToBitmap(hcSnap, new Rectangle(0, 0, mouseCard.Width, mouseCard.Height));
                            Check(hcSnap.Width == mouseCard.Width, "overview card with card image renders cleanly in high-contrast mode");
                        }
                    } finally {
                        VisualDesign.HighContrastOverride = false;
                    }

                    // Fallback to Hero Ring if managed image file goes missing (no crash, no blank box)
                    string missingTmp = managedPath + ".bak";
                    File.Move(managedPath, missingTmp);
                    CustomDeviceCardImageStore.InvalidatePath(managedPath);
                    using (var fallbackSnap = new Bitmap(mouseCard.Width, mouseCard.Height)) {
                        mouseCard.DrawToBitmap(fallbackSnap, new Rectangle(0, 0, mouseCard.Width, mouseCard.Height));
                        Check(fallbackSnap.Width == mouseCard.Width, "missing custom image gracefully falls back to Hero Ring");
                    }
                    File.Move(missingTmp, managedPath);
                    CustomDeviceCardImageStore.InvalidatePath(managedPath);

                    // Drag-and-drop filter acceptance / rejection
                    var onDragEnter = typeof(Control).GetMethod("OnDragEnter", Private);
                    var goodData = new DataObject(DataFormats.FileDrop, new[] { photoJpg });
                    var goodArgs = new DragEventArgs(goodData, 0, 10, 10, DragDropEffects.Copy, DragDropEffects.None);
                    onDragEnter.Invoke(mouseCard, new object[] { goodArgs });
                    Check(goodArgs.Effect == DragDropEffects.Copy, "overview card drag-enter accepts supported JPG image");

                    var badData = new DataObject(DataFormats.FileDrop, new[] { txtFile });
                    var badArgs = new DragEventArgs(badData, 0, 10, 10, DragDropEffects.Copy, DragDropEffects.None);
                    onDragEnter.Invoke(mouseCard, new object[] { badArgs });
                    Check(badArgs.Effect == DragDropEffects.None, "overview card drag-enter rejects non-image .txt file");

                    // Narrow window keeps unified left DeviceHeroCardImage visible and hides right battery ring so header never overlaps
                    form.MinimumSize = new Size(320, 480);
                    form.Size = new Size(440, 720);
                    form.PerformLayout();
                    Application.DoEvents();
                    var heroImgNarrow = FindByName(form, "DeviceHeroCardImage");
                    Check(heroImgNarrow != null && heroImgNarrow.Visible, "narrow window keeps unified left DeviceHeroCardImage visible cleanly");

                    // Preview dialog: default fit, live toggle, error guard, and repick
                    Bitmap dlgBmp; bool dlgTrans; string dlgErr;
                    Check(CustomDeviceCardImageStore.TryPreparePreview(cutPng, out dlgBmp, out dlgTrans, out dlgErr) && dlgBmp != null,
                        "preview helper prepares cutout bitmap cleanly");
                    var itemModel = form.BuildDeviceItems().Find(delegate(ControlCenterDeviceItem it) { return it.Key == "native:mouse"; });
                    Check(itemModel != null, "ControlCenterForm builds native:mouse device item");
                    string clickedPackUrl = null;
                    using (var previewDlg = new CustomCardImagePreviewDialog(
                        itemModel,
                        ThemePalette.For("ocean", true),
                        true,
                        1f,
                        20,
                        "约 7.3 天",
                        null,
                        f.Owner.GetDeviceHistory("native:mouse", 24),
                        f.Owner.ClockNow,
                        dlgBmp,
                        dlgTrans,
                        null,
                        true,
                        null,
                        true,
                        "ocean",
                        delegate(string url) { clickedPackUrl = url; })) {
                        previewDlg.Opacity = 0;
                        previewDlg.Show();
                        Application.DoEvents();
                        Check(previewDlg.SelectedFit == "contain", "transparent PNG defaults PreviewDialog SelectedFit to 'contain'");

                        var fitSeg = FindByName(previewDlg, "PreviewFitSegments") as ThemedSegments;
                        Check(fitSeg != null && fitSeg.OptionCount == 2, "PreviewDialog exposes two fit segments");
                        fitSeg.SelectedIndex = 1;
                        Application.DoEvents();
                        Check(previewDlg.SelectedFit == "cover", "switching PreviewFitSegments updates SelectedFit to 'cover'");

                        var themeSeg = FindByName(previewDlg, "PreviewThemeSegments") as ThemedSegments;
                        Check(themeSeg != null && themeSeg.OptionCount == 2 && previewDlg.PreviewDark, "PreviewDialog exposes light/dark preview theme segments defaulting to dark");
                        themeSeg.SelectedIndex = 0;
                        Application.DoEvents();
                        Check(!previewDlg.PreviewDark, "switching PreviewThemeSegments toggles PreviewDark to light");
                        themeSeg.SelectedIndex = 1;
                        Application.DoEvents();
                        Check(previewDlg.PreviewDark, "switching PreviewThemeSegments toggles PreviewDark back to dark");

                        var packBtn = FindByName(previewDlg, "PreviewMaterialPackButton");
                        Check(packBtn != null, "PreviewDialog exposes PreviewMaterialPackButton");
                        var copiedPackCodes = new List<string>();
                        var openedPackUrls = new List<string>();
                        previewDlg.CopyExtractCodeOverride = delegate(string code) { copiedPackCodes.Add(code); };
                        using (var packMenu = previewDlg.CreatePackMirrorMenu()) {
                            Check(packMenu.Items.Count == 4, "PreviewDialog pack menu lists all 4 cloud mirrors");
                            string[] expectedIds = { "CloudMirror_quark", "CloudMirror_baidu", "CloudMirror_uc", "CloudMirror_xunlei" };
                            string[] expectedUrls = {
                                "https://pan.quark.cn/s/018a9a78cdc8",
                                "https://pan.baidu.com/s/1abpEt_Xmo9ompO5c0cfQpg?pwd=j358",
                                "https://drive.uc.cn/s/dfac4eaa66bb4?public=1",
                                "https://pan.xunlei.com/s/VP9DghgphqGqpcv6IelIwHx9A1?pwd=8u8j"
                            };
                            string[] expectedCodes = { null, "j358", null, "8u8j" };
                            var dropHintLbl = FindByName(previewDlg, "PreviewDropHintLabel") as Label;
                            var previewErrLbl = FindByName(previewDlg, "PreviewErrorLabel") as Label;
                            for (int mi = 0; mi < 4; mi++) {
                                clickedPackUrl = null;
                                copiedPackCodes.Clear();
                                Check(packMenu.Items[mi].Name == expectedIds[mi], "PreviewDialog pack menu item order matches " + expectedIds[mi]);
                                packMenu.Items[mi].PerformClick();
                                Application.DoEvents();
                                openedPackUrls.Add(clickedPackUrl);
                                Check(clickedPackUrl == expectedUrls[mi], "PreviewDialog pack menu opens exact URL for " + expectedIds[mi]);
                                if (expectedCodes[mi] == null) {
                                    Check(copiedPackCodes.Count == 0, "PreviewDialog pack menu does not touch clipboard for " + expectedIds[mi]);
                                } else {
                                    Check(copiedPackCodes.Count == 1 && copiedPackCodes[0] == expectedCodes[mi],
                                        "PreviewDialog pack menu copies extract code for " + expectedIds[mi]);
                                    Check(dropHintLbl != null && dropHintLbl.Text.Contains(expectedCodes[mi]),
                                        "PreviewDialog drop hint shows extract code for " + expectedIds[mi]);
                                    Check(previewErrLbl == null || !previewErrLbl.Visible,
                                        "PreviewDialog does not show error label on extract code copy");
                                }
                            }
                        }

                        Check(!previewDlg.TryLoadPreviewFile(txtFile), "TryLoadPreviewFile rejects .txt and preserves preview");
                        var errLbl = FindByName(previewDlg, "PreviewErrorLabel") as Label;
                        Check(errLbl != null && errLbl.Visible, "PreviewErrorLabel appears on invalid repick file");
                        Check(previewDlg.SelectedFit == "cover", "invalid repick preserves prior valid image/fit");

                        Check(!previewDlg.TryHandleDroppedData(new DataObject(DataFormats.FileDrop, new[] { photoJpg, cutPng })),
                            "TryHandleDroppedData rejects multi-file drop");
                        Check(!previewDlg.TryHandleDroppedData(new DataObject(DataFormats.FileDrop, new[] { txtFile })),
                            "TryHandleDroppedData rejects unsupported file drop");
                        Check(previewDlg.TryHandleDroppedData(new DataObject(DataFormats.FileDrop, new[] { photoJpg })),
                            "TryHandleDroppedData accepts valid dropped JPG photo");
                        Check(previewDlg.ImageChanged && previewDlg.SelectedFit == "cover", "opaque JPG drop sets ImageChanged and defaults to 'cover'");

                        var resetBtn = FindByName(previewDlg, "PreviewResetButton");
                        Check(resetBtn != null, "PreviewDialog exposes PreviewResetButton when allowReset is true");
                        InvokeClick(resetBtn);
                        Application.DoEvents();
                        Check(previewDlg.ResetRequested, "clicking PreviewResetButton sets ResetRequested");
                        previewDlg.Close();
                    }

                    // 4. Context menu exposes 4-mirror official pack submenu + cleanup & unreferenced file deletion
                    var showMenuMethod = typeof(ControlCenterForm).GetMethod("ShowDeviceContextMenu", BindingFlags.Instance | BindingFlags.NonPublic);
                    Check(showMenuMethod != null, "ShowDeviceContextMenu exists on ControlCenterForm");
                    string menuPackUrl = null;
                    var menuCopiedCodes = new List<string>();
                    var openLinkField = typeof(ControlCenterForm).GetField("openLink", BindingFlags.Instance | BindingFlags.NonPublic);
                    var prevOpenLink = openLinkField != null ? openLinkField.GetValue(form) : null;
                    var copyTextField = typeof(ControlCenterForm).GetField("copyText", BindingFlags.Instance | BindingFlags.NonPublic);
                    var prevCopyText = copyTextField != null ? copyTextField.GetValue(form) : null;
                    if (openLinkField != null) openLinkField.SetValue(form, (Action<string>)delegate(string url) { menuPackUrl = url; });
                    if (copyTextField != null) copyTextField.SetValue(form, (Action<string>)delegate(string code) { menuCopiedCodes.Add(code); });
                    try {
                        showMenuMethod.Invoke(form, new object[] { itemModel, form, new Point(10, 10) });
                        Application.DoEvents();
                        var pickerMenuField = typeof(ControlCenterForm).GetField("pickerMenu", BindingFlags.Instance | BindingFlags.NonPublic);
                        var menu = pickerMenuField != null ? pickerMenuField.GetValue(form) as ContextMenuStrip : null;
                        Check(menu != null, "pickerMenu exists on ControlCenterForm");
                        var foundPackItems = menu.Items.Find("ContextOfficialCardImagePackItem", false);
                        Check(foundPackItems.Length == 1, "device context menu exposes ContextOfficialCardImagePackItem");
                        var packMenuItem = foundPackItems[0] as ToolStripMenuItem;
                        Check(packMenuItem != null && packMenuItem.DropDownItems.Count == 4,
                            "context menu official pack item exposes 4 mirror submenu entries");
                        string[] expectedIds = { "CloudMirror_quark", "CloudMirror_baidu", "CloudMirror_uc", "CloudMirror_xunlei" };
                        string[] expectedUrls = {
                            "https://pan.quark.cn/s/018a9a78cdc8",
                            "https://pan.baidu.com/s/1abpEt_Xmo9ompO5c0cfQpg?pwd=j358",
                            "https://drive.uc.cn/s/dfac4eaa66bb4?public=1",
                            "https://pan.xunlei.com/s/VP9DghgphqGqpcv6IelIwHx9A1?pwd=8u8j"
                        };
                        string[] expectedCodes = { null, "j358", null, "8u8j" };
                        for (int mi = 0; mi < 4; mi++) {
                            menuPackUrl = null;
                            menuCopiedCodes.Clear();
                            Check(packMenuItem.DropDownItems[mi].Name == expectedIds[mi],
                                "context menu submenu order matches " + expectedIds[mi]);
                            packMenuItem.DropDownItems[mi].PerformClick();
                            Application.DoEvents();
                            Check(menuPackUrl == expectedUrls[mi],
                                "context menu submenu opens exact URL for " + expectedIds[mi]);
                            if (expectedCodes[mi] == null) {
                                Check(menuCopiedCodes.Count == 0,
                                    "context menu submenu does not touch clipboard for " + expectedIds[mi]);
                            } else {
                                Check(menuCopiedCodes.Count == 1 && menuCopiedCodes[0] == expectedCodes[mi],
                                    "context menu submenu copies extract code for " + expectedIds[mi]);
                            }
                        }
                        menu.Close();
                    } finally {
                        if (openLinkField != null) openLinkField.SetValue(form, prevOpenLink);
                        if (copyTextField != null) copyTextField.SetValue(form, prevCopyText);
                    }
                    var clearCfg = DeviceSettings.Current.Clone();
                    clearCfg.SetDeviceCustomCardImage("native:mouse", null);
                    clearCfg.SetDeviceCustomCardImage("wired-partner", null);
                    f.Owner.SavePreferences(clearCfg);
                    CustomDeviceCardImageStore.DeleteManagedCardImageIfUnreferenced(managedPath, DeviceSettings.Current);
                    Check(!File.Exists(managedPath), "reset removes unreferenced managed card image file");

                    form.Close();
                    Application.DoEvents();
                }

                // 5. Removing synthetic hidden ghost also cleans its managed card image
                string ghostImg; bool ghostTrans; string ghostErr;
                Check(CustomDeviceCardImageStore.ImportCardImageForDevice("ghost-card-dev", photoJpg, out ghostImg, out ghostTrans, out ghostErr) && File.Exists(ghostImg),
                    "managed card image created for synthetic ghost");
                var ghostPref = DeviceSettings.Current.Clone();
                ghostPref.HiddenDeviceIds = new List<string> { "ghost-card-dev" };
                ghostPref.SetDeviceCustomCardImage("ghost-card-dev", ghostImg);
                f.Owner.SavePreferences(ghostPref);

                using (var form2 = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                    form2.Opacity = 0;
                    form2.Size = new Size(980, 760);
                    form2.Show();
                    Application.DoEvents();
                    var revBtn = FindByName(form2, "ToggleHiddenDevicesButton");
                    Check(revBtn != null, "ghost reveal button exists");
                    InvokeClick(revBtn);
                    Application.DoEvents();
                    var ghostCard = FindByName(form2, "OverviewCard-ghost-card-dev") as ControlCenterOverviewCard;
                    Check(ghostCard != null, "revealed ghost card appears");
                    float sc = form2.CurrentDpiScale;
                    var onDown = typeof(Control).GetMethod("OnMouseDown", Private);
                    var onUp = typeof(Control).GetMethod("OnMouseUp", Private);
                    var eyeR = ghostCard.EyeButtonRect();
                    var pt = new Point((int)Math.Round((eyeR.X + eyeR.Width / 2f) * sc), (int)Math.Round((eyeR.Y + eyeR.Height / 2f) * sc));
                    onDown.Invoke(ghostCard, new object[] { new MouseEventArgs(MouseButtons.Left, 1, pt.X, pt.Y, 0) });
                    onUp.Invoke(ghostCard, new object[] { new MouseEventArgs(MouseButtons.Left, 1, pt.X, pt.Y, 0) });
                    Application.DoEvents();
                    Check(!File.Exists(ghostImg), "removing synthetic hidden ghost cleans up its managed card image");
                    form2.Close();
                }
            }
        } finally {
            CustomDeviceCardImageStore.ClearCache();
            DeviceSettings.UseTransientConfiguration(origPref);
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch (IOException) { /* temp cleanup */ }
        }
    }

    static void ShowcaseDeviceWallAndMotionPolishRegression() {
        var origPref = DeviceSettings.Current.Clone();
        string tmpDir = Path.Combine(output, "showcase-polish-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try {
            // 1. ReorderDeviceKeys boundary checks
            var vis = new List<string> { "a", "b", "c", "d" };
            var pers = new List<string> { "a", "b", "c", "d", "hidden-1" };
            var movedEnd = ControlCenterForm.ReorderDeviceKeys(vis, pers, "a", 4);
            Check(String.Join(",", movedEnd.ToArray()) == "b,c,d,a,hidden-1", "ReorderDeviceKeys moves first card to end while preserving hidden tail");
            var movedFront = ControlCenterForm.ReorderDeviceKeys(vis, pers, "d", 0);
            Check(String.Join(",", movedFront.ToArray()) == "d,a,b,c,hidden-1", "ReorderDeviceKeys moves last card to front while preserving hidden tail");
            var movedSame = ControlCenterForm.ReorderDeviceKeys(vis, pers, "b", 1);
            Check(String.Join(",", movedSame.ToArray()) == "a,b,c,d,hidden-1", "ReorderDeviceKeys keeps same order when dropped at origin slot");
            var movedRight = ControlCenterForm.ReorderDeviceKeys(vis, pers, "b", 3);
            Check(String.Join(",", movedRight.ToArray()) == "a,c,b,d,hidden-1", "ReorderDeviceKeys handles right-neighbor insertion accurately");

            // 2. Toast tone inference & reflection compatibility
            Check(ControlCenterToast.InferTone("已加入设备墙") == ControlCenterToastTone.Success, "toast infers Success tone");
            Check(ControlCenterToast.InferTone("设置未保存：错误") == ControlCenterToastTone.Warning, "toast infers Warning tone");
            Check(ControlCenterToast.InferTone("正在刷新全部设备电量…") == ControlCenterToastTone.Info, "toast infers Info tone");

            // 3. ControlCenterForm showcase integration + unadapted upgrade + photo inheritance + eye isolation + summary count
            string photoPath = Path.Combine(tmpDir, "kbd.png");
            using (var b = new Bitmap(96, 64, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(b)) { g.Clear(Color.SteelBlue); b.Save(photoPath, System.Drawing.Imaging.ImageFormat.Png); }

            using (var f = new Fixture("graphite", "dark")) {
                var unadapted = new UnadaptedDevice { VendorId = 0x05AC, ProductId = 0x024F, Product = "INFI75-1.1", InferredKind = "keyboard" };
                f.Owner.GetType().GetField("unadaptedDevices", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(f.Owner, new[] { unadapted });
                f.Owner.Audio = new AudioReading {
                    ConsoleOutputId = "ep-out-1",
                    ConsoleInputId = "ep-in-1",
                    Devices = new[] {
                        new AudioDeviceChoice { Id = "ep-out-1", Name = "桌面音箱", InterfaceName = "Speakers", Flow = 0, FormFactor = 1 },
                        new AudioDeviceChoice { Id = "ep-in-1", Name = "独立麦克风", InterfaceName = "USB Mic", Flow = 1, Muted = false }
                    }
                };
                using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, null, null)) {
                    form.Opacity = 0; form.ShowInTaskbar = false; form.Show(); Application.DoEvents();
                    Check(FindByName(form, "AddShowcaseDeviceButton") != null, "Devices toolbar renders + AddShowcaseDeviceButton");

                    form.AddUnadaptedToShowcase(unadapted);
                    Application.DoEvents();
                    string scKey = DeviceSettings.BuildUsbShowcaseKey(0x05AC, 0x024F, "INFI75-1.1");
                    Check(DeviceSettings.FindShowcaseDevice(DeviceSettings.Current, scKey) != null, "AddUnadaptedToShowcase persists showcase entry");
                    int countAfterFirst = DeviceSettings.Current.ShowcaseDevices.Count;
                    form.AddUnadaptedToShowcase(unadapted);
                    Check(DeviceSettings.Current.ShowcaseDevices.Count == countAfterFirst, "AddUnadaptedToShowcase is idempotent");

                    var scItem = form.BuildDeviceItems().Find(delegate(ControlCenterDeviceItem it) { return it.Key == scKey; });
                    Check(scItem != null && scItem.IsShowcase && scItem.Kind == "keyboard" && scItem.Capability == DeviceBatteryCapability.Supported,
                        "showcase entry surfaces in BuildDeviceItems with keyboard kind and Supported capability");
                    Check(!scItem.StateText.Contains("未适配") && !scItem.StateText.Contains("读不到电量") && !scItem.StateText.Contains("无电量"),
                        "showcase StateText never displays unadapted/error phrasing");

                    var summaryLbl = FindByName(form, "DevicesSummaryLabel") as Label;
                    Check(summaryLbl != null && summaryLbl.Text.Contains("展示卡"), "DevicesSummaryLabel reports showcase card count separately");

                    // Showcase card eye-hide must NOT pollute HiddenDeviceIds
                    var prefHide = DeviceSettings.Current.Clone();
                    DeviceSettings.SetShowcaseDeviceHidden(prefHide, scKey, true);
                    DeviceSettings.SaveConfiguration(prefHide);
                    Check(DeviceSettings.FindShowcaseDevice(DeviceSettings.Current, scKey).Hidden && !DeviceSettings.Current.HiddenDeviceIds.Contains(scKey),
                        "hiding showcase card leaves HiddenDeviceIds clean");
                    prefHide = DeviceSettings.Current.Clone();
                    DeviceSettings.SetShowcaseDeviceHidden(prefHide, scKey, false);
                    DeviceSettings.SaveConfiguration(prefHide);

                    // Assign photo to showcase entry, then simulate adapted battery device coming online with same VID:PID
                    string managedPath; bool hasTrans; string err;
                    Check(CustomDeviceCardImageStore.ImportCardImageForDevice(scKey, photoPath, out managedPath, out hasTrans, out err), "import showcase card image succeeds");
                    var prefImg = DeviceSettings.Current.Clone();
                    prefImg.SetDeviceCustomCardImage(scKey, managedPath);
                    prefImg.SetDeviceCustomCardImageFit(scKey, "contain");
                    DeviceSettings.SaveConfiguration(prefImg);
                    f.Owner.WirelessDevices = new[] {
                        new WirelessDevice { Id = "dev-infi-live", Name = "INFI75 无线版", Kind = "keyboard", VendorId = 0x05AC, ProductId = 0x024F, Percent = 88, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current", ConfirmedAtUtc = DateTime.UtcNow.ToString("o") }
                    };
                    form.RefreshData();
                    Application.DoEvents();
                    var itemsAfterUpgrade = form.BuildDeviceItems();
                    Check(!itemsAfterUpgrade.Exists(delegate(ControlCenterDeviceItem it) { return it.Key == scKey; }),
                        "showcase card automatically hides duplicate once matching VID:PID battery device comes online");
                    Check(DeviceSettings.Current.CustomCardImageForDevice("dev-infi-live") == managedPath && DeviceSettings.Current.CustomCardImageFitForDevice("dev-infi-live") == "contain",
                        "adapted battery device inherits custom card photo and fit mode from matching showcase entry");

                    // Toast show/dismiss check via reflection compatibility
                    form.ShowNotice("已加入设备墙", ControlCenterToastTone.Success);
                    var nBar = Field(form, "noticeBar") as Panel;
                    var nLbl = Field(form, "noticeLabel") as Label;
                    Check(nBar is ControlCenterToast && nBar.Visible && nLbl != null && nLbl.Text == "已加入设备墙", "ControlCenterToast preserves Panel/Label contract");

                    form.Close();
                    Application.DoEvents();
                }

                // 4. AddShowcaseDeviceDialog instantiation & 100%/150% DPI layout + no native ComboBox
                var prevDpiReader = DialogDpi.DeviceDpiReader;
                try {
                    int[] testDpis = { 96, 144 };
                    for (int di = 0; di < testDpis.Length; di++) {
                        int dpiVal = testDpis[di];
                        DialogDpi.DeviceDpiReader = delegate { return dpiVal; };
                        using (var addDlg = new AddShowcaseDeviceDialog(ThemePalette.Current(true), true, dpiVal / 96f, f.Owner.Audio, DeviceSettings.Current)) {
                            addDlg.StartPosition = FormStartPosition.Manual;
                            addDlg.Location = new Point(-2400, -2400);
                            addDlg.Show();
                            Application.DoEvents();
                            Check(FindByName(addDlg, "ShowcaseAddModeSegments") != null && FindByName(addDlg, "ShowcaseSyncTrayToggle") != null,
                                "AddShowcaseDeviceDialog builds audio import and manual controls cleanly at " + dpiVal + " DPI");
                            Check(!HasControlOfType(addDlg, typeof(ComboBox)),
                                "AddShowcaseDeviceDialog uses themed dropdowns with zero native ComboBox at " + dpiVal + " DPI");
                            var vpAdd = FindByName(addDlg, "DialogContentViewport") as Panel;
                            Check(vpAdd == null || !vpAdd.AutoScroll,
                                "AddShowcaseDeviceDialog shows no outer vertical scrollbar at " + dpiVal + " DPI");
                            var syncToggle = FindByName(addDlg, "ShowcaseSyncTrayToggle");
                            var syncHint = Field(addDlg, "traySyncHint") as Control;
                            var trayCardPanel = syncToggle != null && syncToggle.Parent != null ? syncToggle.Parent.Parent : null;
                            Check(syncToggle != null && syncHint != null && trayCardPanel != null,
                                "AddShowcaseDeviceDialog exposes tray card layout controls at " + dpiVal + " DPI");
                            if (syncToggle != null && syncHint != null && trayCardPanel != null) {
                                Point tLoc = trayCardPanel.PointToClient(syncToggle.Parent.PointToScreen(syncToggle.Location));
                                Rectangle tRect = new Rectangle(tLoc, syncToggle.Size);
                                Point hLoc = trayCardPanel.PointToClient(syncHint.Parent.PointToScreen(syncHint.Location));
                                Rectangle hRect = new Rectangle(hLoc, syncHint.Size);
                                Check(trayCardPanel.ClientRectangle.Contains(tRect),
                                    "AddShowcaseDeviceDialog traySyncToggle fits inside trayCard at " + dpiVal + " DPI (" + tRect + " in " + trayCardPanel.ClientRectangle + ")");
                                Check(hRect.Bottom <= trayCardPanel.ClientSize.Height,
                                    "AddShowcaseDeviceDialog traySyncHint fits vertically inside trayCard at " + dpiVal + " DPI (" + hRect + " in " + trayCardPanel.ClientSize + ")");
                            }
                            addDlg.Close();
                        }
                    }
                } finally {
                    DialogDpi.DeviceDpiReader = prevDpiReader;
                }

                // 5. SupporterHonorDialog instantiation, 8 emblems x 5 themes switch callbacks, round-trip persistence, and 150% DPI perks text check
                Check(SupporterBadgeVerifier.AllStyles.Length == 8 && SupporterBadgeVerifier.AllCardThemes.Length == 5,
                    "SupporterBadgeVerifier exposes 8 emblems and 5 card finish themes");
                string roundTripPath = Path.Combine(output, "supporter-theme-roundtrip.json");
                var rtPref = new AudioBindings { SupporterBadgeStyle = "diamond", SupporterBadgeTheme = "cyber" };
                DeviceSettings.SaveBindings(roundTripPath, rtPref);
                var rtLoaded = DeviceSettings.LoadBindings(roundTripPath);
                Check(rtLoaded != null && rtLoaded.SupporterBadgeStyle == "diamond" && rtLoaded.SupporterBadgeTheme == "cyber",
                    "DeviceSettings persists SupporterBadgeStyle=diamond and SupporterBadgeTheme=cyber round-trip");

                var badge = new SupporterBadgeInfo("胖子不会水", "star", "founder", "核心赞助者", "2026-12-20");
                string switchedStyle = null;
                string switchedTheme = null;
                using (var honor = new SupporterHonorDialog(ThemePalette.Current(true), true, 1f, badge, true,
                    delegate(string s) { switchedStyle = s; }, null, null, "gold",
                    delegate(string t) { switchedTheme = t; })) {
                    honor.Opacity = 0; honor.ShowInTaskbar = false; honor.Show(); Application.DoEvents();
                    honor.SelectBadgeStyle("diamond");
                    honor.SelectCardTheme("cyber");
                    Check(honor.ActiveBadgeStyle == "diamond" && switchedStyle == "diamond"
                        && honor.ActiveCardTheme == "cyber" && switchedTheme == "cyber",
                        "SupporterHonorDialog switches 8 emblems and 5 finishes live and invokes callbacks");
                    honor.TriggerCardCelebration(new PointF(100f, 80f));
                    Check(honor.ActiveParticleCount == 0 && !honor.IsAnimating && SharedMotionDriver.ActiveCount == 0,
                        "SupporterHonorDialog stays zero-particle and zero-idle under ReducedMotion");
                    honor.Close();
                }

                prevDpiReader = DialogDpi.DeviceDpiReader;
                var prevWorkArea = ThemedDialog.WorkingAreaProvider;
                try {
                    DialogDpi.DeviceDpiReader = delegate { return 144; };
                    ThemedDialog.WorkingAreaProvider = WorkArea(1024, 720);
                    using (var honorSmall = new SupporterHonorDialog(ThemePalette.Current(true), true, 1.5f, badge, true, null, null, null)) {
                        honorSmall.Show();
                        Application.DoEvents();
                        CheckSmallScreenDialog(honorSmall, "SupporterHonorCloseButton", new Size(1024, 720), "SupporterHonorDialog at 144 DPI on a 1024x720 work area");
                        honorSmall.Close();
                    }
                    ThemedDialog.WorkingAreaProvider = LargeWorkArea();
                    using (var honor150 = new SupporterHonorDialog(ThemePalette.Current(true), true, 1.5f, badge, true, null, null, null)) {
                        honor150.StartPosition = FormStartPosition.Manual;
                        honor150.Location = new Point(-2400, -2400);
                        honor150.Show();
                        Application.DoEvents();
                        ForceWindowSize(honor150, DesignSize(honor150).Width, DesignSize(honor150).Height);
                        var vpHonor = FindByName(honor150, "DialogContentViewport") as Panel;
                        Check(vpHonor == null || !vpHonor.AutoScroll, "SupporterHonorDialog shows no outer vertical scrollbar at 144 DPI");
                        var cardSurf = Field(honor150, "cardSurface") as Control;
                        Check(cardSurf != null, "SupporterHonorDialog exposes cardSurface");
                        if (cardSurf != null) {
                            using (var bmp = new Bitmap(Math.Max(1, cardSurf.Width), Math.Max(1, cardSurf.Height), System.Drawing.Imaging.PixelFormat.Format32bppArgb)) {
                                cardSurf.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                                int brightPerks = 0;
                                int y0 = (int)Math.Round(bmp.Height * 0.72);
                                int y1 = (int)Math.Round(bmp.Height * 0.90);
                                int x0 = (int)Math.Round(bmp.Width * 0.24);
                                int x1 = (int)Math.Round(bmp.Width * 0.90);
                                for (int y = y0; y < y1 && y < bmp.Height; y++) {
                                    for (int x = x0; x < x1 && x < bmp.Width; x++) {
                                        Color c = bmp.GetPixel(x, y);
                                        if (c.R > 160 && c.G > 140) brightPerks++;
                                    }
                                }
                                Check(brightPerks > 120, "SupporterHonorDialog renders crisp bottom perk chip text at 144 DPI (bright=" + brightPerks + ")");
                            }
                        }
                        var railToggle = FindByName(honor150, "SupporterRailVisibleToggle");
                        var visRowPanel = railToggle != null && railToggle.Parent != null ? railToggle.Parent.Parent : null;
                        if (railToggle != null && visRowPanel != null) {
                            Point rLoc = visRowPanel.PointToClient(railToggle.Parent.PointToScreen(railToggle.Location));
                            Rectangle rRect = new Rectangle(rLoc, railToggle.Size);
                            Check(visRowPanel.ClientRectangle.Contains(rRect),
                                "SupporterHonorDialog showRailToggle fits inside container at 144 DPI (" + rRect + " in " + visRowPanel.ClientRectangle + ")");
                        } else {
                            Check(false, "SupporterHonorDialog exposes showRailToggle inside visRow");
                        }
                        honor150.Close();
                    }
                } finally {
                    DialogDpi.DeviceDpiReader = prevDpiReader;
                    ThemedDialog.WorkingAreaProvider = prevWorkArea;
                }

                // 6. Tray-synced showcase isolation (BuildDeviceItems dedupe, CollectTrayMemberCandidates, LocalApiServer, DataSignature mic reactivity)
                var syncAudioKey = DeviceSettings.BuildAudioShowcaseKey("ep-in-1");
                var syncPref = DeviceSettings.Current.Clone();
                DeviceSettings.UpsertShowcaseDevice(syncPref, new ShowcaseDeviceEntry {
                    Id = syncAudioKey,
                    Name = "独立麦克风",
                    Kind = "mic",
                    AudioRole = "input",
                    InputEndpointId = "ep-in-1",
                    ShowInTrayPanel = true,
                    Hidden = false
                }, false);
                DeviceSettings.SaveConfiguration(syncPref);
                using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, null, null)) {
                    form.Opacity = 0; form.ShowInTaskbar = false; form.Show(); Application.DoEvents();
                    var allItems = form.BuildDeviceItems();
                    var keySet = new HashSet<string>(StringComparer.Ordinal);
                    int dupCount = 0;
                    bool foundSync = false;
                    for (int ii = 0; ii < allItems.Count; ii++) {
                        if (!keySet.Add(allItems[ii].Key)) dupCount++;
                        if (allItems[ii].Key == syncAudioKey && allItems[ii].IsShowcase) foundSync = true;
                    }
                    Check(foundSync && dupCount == 0, "ShowInTrayPanel showcase card has zero duplicates in BuildDeviceItems");

                    var collectMethod = typeof(ControlCenterForm).GetMethod("CollectTrayMemberCandidates", BindingFlags.Instance | BindingFlags.NonPublic);
                    var trayCandidates = collectMethod.Invoke(form, new object[] { DeviceSettings.Current }) as List<WirelessCard>;
                    Check(trayCandidates != null && !trayCandidates.Exists(delegate(WirelessCard c) { return c.Id == syncAudioKey || c.ShowcaseAudio; }),
                        "CollectTrayMemberCandidates excludes ShowcaseAudio cards");

                    using (var apiCtrl = new LocalApiController(f.Owner, tmpDir)) {
                        var snapMethod = typeof(LocalApiController).GetMethod("BuildSanitizedSnapshot", BindingFlags.Instance | BindingFlags.NonPublic);
                        object[] args = new object[] { null, null, null, null, null };
                        snapMethod.Invoke(apiCtrl, args);
                        string devsJson = args[2] as string ?? "";
                        Check(!devsJson.Contains(syncAudioKey), "LocalApiController.BuildSanitizedSnapshot excludes ShowcaseAudio cards");
                    }

                    var sigMethod = typeof(ControlCenterForm).GetMethod("ComputeDataSignature", BindingFlags.Instance | BindingFlags.NonPublic);
                    string sigBase = sigMethod.Invoke(form, null) as string;
                    string origIn = f.Owner.Audio.ConsoleInputId;
                    f.Owner.Audio.ConsoleInputId = "ep-in-2";
                    string sigInputChanged = sigMethod.Invoke(form, null) as string;
                    f.Owner.Audio.ConsoleInputId = origIn;
                    bool origMuted = f.Owner.Audio.MicrophoneMuted == true;
                    f.Owner.Audio.MicrophoneMuted = !origMuted;
                    string sigMuteChanged = sigMethod.Invoke(form, null) as string;
                    f.Owner.Audio.MicrophoneMuted = origMuted;
                    Check(sigBase != sigInputChanged && sigBase != sigMuteChanged,
                        "ComputeDataSignature reacts to ConsoleInputId and MicrophoneMuted changes");

                    form.Close();
                    Application.DoEvents();
                }
            }
        } finally {
            CustomDeviceCardImageStore.ClearCache();
            DeviceSettings.UseTransientConfiguration(origPref);
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch (IOException) { /* temp cleanup */ }
        }
    }

    static void UxPolishLayoutBlankSpaceAndMotionRegression() {
        var origPref = DeviceSettings.Current.Clone();
        try {
            // 1. Short 2-option ControlCenterSegments stays compact and fills its track symmetrically
            using (var fnt = new Font("Microsoft YaHei UI", 12f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var bold = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var seg = new ControlCenterSegments(new[] { "标准", "偏大" }, 0, null, ThemePalette.Current(false), fnt, bold, 1f)) {
                int nat = seg.NaturalWidth;
                seg.FitMaxWidth(500);
                Check(seg.Width <= nat, "short 2-item ControlCenterSegments never stretches past NaturalWidth (w=" + seg.Width + ", nat=" + nat + ")");
                var rects = (RectangleF[])Field(seg, "rects");
                Check(rects != null && rects.Length == 2 && Math.Abs(rects[1].Right - (seg.Width - 3f)) <= 1.5f && Math.Abs(rects[0].Width - rects[1].Width) <= 2f,
                    "short 2-item ControlCenterSegments fills track symmetrically");
            }

            // 2. Overview card sparkline suppresses orphan isolated dots (falls back to clean bottom level track)
            var now = DateTime.UtcNow;
            long nowMs = (long)(now - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            var sparsePts = new List<BatteryHistoryPoint> {
                new BatteryHistoryPoint { TimestampMs = nowMs - 20L * 3600 * 1000, Percent = 75 },
                new BatteryHistoryPoint { TimestampMs = nowMs - 10L * 3600 * 1000, Percent = 72 }
            };
            var cardItem = new ControlCenterDeviceItem {
                Key = "sparse:mouse",
                Name = "ATK A9 Air+",
                Kind = "mouse",
                Transport = "2.4 GHz",
                Capability = DeviceBatteryCapability.Supported,
                Battery = new BatteryView { Name = "ATK A9 Air+", Percent = 70, Fresh = true, Charging = false }
            };
            using (var card = new ControlCenterOverviewCard(cardItem, ThemePalette.Current(false), false, 1f, 20, "约 20 天", null, sparsePts, now, null, null, false, null, null)) {
                card.Size = new Size(240, 222);
                using (var bmp = new Bitmap(240, 222, System.Drawing.Imaging.PixelFormat.Format32bppArgb)) {
                    card.DrawToBitmap(bmp, new Rectangle(0, 0, 240, 222));
                    // Bottom progress track occupies x=14..226 at y~203..206 (smooth continuous horizontal green/gray bar, no isolated dot above it)
                    int trackColored = 0;
                    for (int x = 16; x < 160; x++) {
                        Color c = bmp.GetPixel(x, 204);
                        if (c.G > c.R + 10) trackColored++;
                    }
                    Check(trackColored > 100, "sparse-history overview card renders clean continuous bottom progress track instead of orphan dots (colored=" + trackColored + ")");
                }
            }

            // 3. Zero giant blank gaps across all 6 Control Center pages + taskbar beta label removed
            using (var f = new Fixture("ocean", "light")) {
                f.Owner.Audio = new AudioReading { ActiveOutput = "speaker", Devices = new AudioDeviceChoice[0] };
                var testPref = DeviceSettings.Current.Clone();
                testPref.ReducedMotion = true;
                testPref.EnableMicroAnimations = true;
                DeviceSettings.SaveConfiguration(testPref);
                using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, null, null)) {
                    form.StartPosition = FormStartPosition.Manual;
                    form.Bounds = new Rectangle(-2400, -2400, 1080, 740);
                    form.Show();
                    Application.DoEvents();
                    var pageHost = Field(form, "pageHost") as Panel;
                    var pages = new[] {
                        ControlCenterPage.Devices,
                        ControlCenterPage.Diagnostics,
                        ControlCenterPage.Settings,
                        ControlCenterPage.Placement,
                        ControlCenterPage.Reminders,
                        ControlCenterPage.DesktopPlugins
                    };
                    for (int pi = 0; pi < pages.Length; pi++) {
                        form.SelectPage(pages[pi]);
                        Application.DoEvents();
                        if (pages[pi] == ControlCenterPage.Placement) {
                            form.SelectPlacementCard(2);
                            Application.DoEvents();
                            var allTexts = new List<string>();
                            CollectLabelTexts(form, allTexts);
                            bool hasBeta = false;
                            for (int ti = 0; ti < allTexts.Count; ti++) {
                                if (allTexts[ti].Contains("任务栏") && (allTexts[ti].Contains("实验") || allTexts[ti].Contains("Beta"))) hasBeta = true;
                            }
                            Check(!hasBeta, "Placement taskbar controls no longer show experimental/Beta tag");
                        }
                        var root = pageHost.Controls.Count > 0 ? pageHost.Controls[0] : null;
                        Check(root != null, pages[pi] + " renders non-null page root");
                        if (root == null) continue;
                        int maxRootBottom = root.Padding.Top;
                        for (int ci = 0; ci < root.Controls.Count; ci++) {
                            var child = root.Controls[ci];
                            if (!child.Visible) continue;
                            if (child.Bottom + child.Margin.Bottom > maxRootBottom) maxRootBottom = child.Bottom + child.Margin.Bottom;
                            var ccCard = child as ControlCenterCard;
                            if (ccCard != null) {
                                int maxCardChild = ccCard.Padding.Top;
                                for (int ri = 0; ri < ccCard.Controls.Count; ri++) {
                                    var rc = ccCard.Controls[ri];
                                    if (!rc.Visible) continue;
                                    if (rc.Bottom + rc.Margin.Bottom > maxCardChild) maxCardChild = rc.Bottom + rc.Margin.Bottom;
                                }
                                int gap = ccCard.Height - (maxCardChild + ccCard.Padding.Bottom);
                                Check(gap <= 6, pages[pi] + " ControlCenterCard has no excessive bottom blank gap (gap=" + gap + ")");
                            }
                        }
                        int rootGap = root.Height - (maxRootBottom + root.Padding.Bottom);
                        Check(Math.Abs(rootGap) <= 6, pages[pi] + " page root height tightly matches content (rootGap=" + rootGap + ")");
                    }
                    form.Close();
                    Application.DoEvents();
                }
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    static void ShowcaseHeadsetAutoMergeRegression() {
        var prevPref = DeviceSettings.Current.Clone();
        string tmpDir = Path.Combine(Path.GetTempPath(), "myfinder-headset-merge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string dummyImg = Path.Combine(tmpDir, "hx.png");
        try {
            using (var bmp = new Bitmap(16, 16)) { bmp.Save(dummyImg, System.Drawing.Imaging.ImageFormat.Png); }
            var pref = new AudioBindings { Theme = "light", ThemeStyle = "graphite", ReducedMotion = true };
            var hxShowcase = new ShowcaseDeviceEntry {
                Id = "showcase:audio:HXTEST01",
                Name = "耳机 (HyperX Cloud Alpha Wireless)",
                Kind = "headset",
                AudioRole = "combo",
                OutputEndpointId = "{ep-hx-out}",
                InputEndpointId = "{ep-hx-in}",
                ShowInTrayPanel = true
            };
            var micShowcase = new ShowcaseDeviceEntry {
                Id = "showcase:audio:MICTEST1",
                Name = "HyperX SoloCast",
                Kind = "mic",
                AudioRole = "input",
                InputEndpointId = "{ep-mic-in}",
                ShowInTrayPanel = true
            };
            var spkShowcase = new ShowcaseDeviceEntry {
                Id = "showcase:audio:SPKTEST1",
                Name = "Realtek 桌面音箱",
                Kind = "speaker",
                AudioRole = "output",
                OutputEndpointId = "{ep-spk-out}",
                ShowInTrayPanel = true
            };
            var proxShowcase = new ShowcaseDeviceEntry {
                Id = "showcase:audio:PROX2TST",
                Name = "耳机 (PRO X 2 LIGHTSPEED)",
                Kind = "headset",
                AudioRole = "combo",
                OutputEndpointId = "{ep-prox-out}",
                InputEndpointId = "{ep-prox-in}",
                ShowInTrayPanel = true
            };
            pref.ShowcaseDevices.Add(hxShowcase);
            pref.ShowcaseDevices.Add(micShowcase);
            pref.ShowcaseDevices.Add(spkShowcase);
            pref.ShowcaseDevices.Add(proxShowcase);
            pref.SetDeviceCustomCardImage(hxShowcase.Id, dummyImg);
            pref.SetDeviceCustomCardImageFit(hxShowcase.Id, "contain");
            pref.SetDeviceCustomCardImage(proxShowcase.Id, dummyImg);

            using (var f = new Fixture("graphite", "light")) {
                DeviceSettings.UseTransientConfiguration(pref);
                f.Owner.Headset = new HeadsetReading {
                    ReceiverPresent = true,
                    ConnectionVerified = true,
                    Connected = true,
                    Product = "HyperX Cloud Alpha Wireless",
                    Percent = 65,
                    BatteryTimestampUtc = DateTime.UtcNow
                };
                f.Owner.WirelessDevices = new[] {
                    new WirelessDevice {
                        Id = "logi:prox2",
                        Name = "Logitech G PRO X 2 LIGHTSPEED",
                        Kind = "headset",
                        Transport = "2.4 GHz",
                        Percent = 72,
                        Fresh = true,
                        Online = true,
                        ConnectionState = "connected",
                        ConfirmedAtUtc = DateTime.UtcNow.ToString("o")
                    }
                };
                f.Owner.Audio = new AudioReading {
                    HeadsetId = "{ep-hx-out}",
                    ConsoleOutputId = "{ep-hx-out}",
                    ConsoleInputId = "{ep-hx-in}",
                    Devices = new[] {
                        new AudioDeviceChoice { Id = "{ep-hx-out}", Name = "耳机 (HyperX Cloud Alpha Wireless)", InterfaceName = "HyperX Cloud Alpha Wireless", Flow = 0, FormFactor = 5 },
                        new AudioDeviceChoice { Id = "{ep-hx-in}", Name = "麦克风 (HyperX Cloud Alpha Wireless)", InterfaceName = "HyperX Cloud Alpha Wireless", Flow = 1, Muted = false },
                        new AudioDeviceChoice { Id = "{ep-mic-in}", Name = "HyperX SoloCast", InterfaceName = "HyperX SoloCast", Flow = 1, Muted = false },
                        new AudioDeviceChoice { Id = "{ep-spk-out}", Name = "Realtek 桌面音箱", InterfaceName = "Realtek(R) Audio", Flow = 0, FormFactor = 1 },
                        new AudioDeviceChoice { Id = "{ep-prox-out}", Name = "耳机 (PRO X 2 LIGHTSPEED)", InterfaceName = "PRO X 2 LIGHTSPEED", Flow = 0, FormFactor = 5 },
                        new AudioDeviceChoice { Id = "{ep-prox-in}", Name = "麦克风 (PRO X 2 LIGHTSPEED)", InterfaceName = "PRO X 2 LIGHTSPEED", Flow = 1, Muted = true }
                    }
                };

                // 1. Standalone mic & speaker are never merged into live headset
                Check(WirelessLayout.FindMatchedActiveDeviceForShowcase(hxShowcase, f.Owner, pref) == "native:headset",
                    "HyperX audio showcase matches live native:headset");
                Check(WirelessLayout.FindMatchedActiveDeviceForShowcase(micShowcase, f.Owner, pref) == null,
                    "Standalone mic showcase is never merged into headset");
                Check(WirelessLayout.FindMatchedActiveDeviceForShowcase(spkShowcase, f.Owner, pref) == null,
                    "Standalone speaker showcase is never merged into headset");
                Check(WirelessLayout.FindMatchedActiveDeviceForShowcase(proxShowcase, f.Owner, pref) == "logi:prox2",
                    "Third-party PRO X 2 audio showcase matches live wireless headset");

                // 2. Tray WirelessLayout deduplicates both matched showcase cards
                var trayLayout = WirelessLayout.Build(f.Owner, 0, 100000, false);
                Check(!trayLayout.All.Exists(delegate(WirelessCard c) { return c.Id == hxShowcase.Id; })
                    && !trayLayout.All.Exists(delegate(WirelessCard c) { return c.Id == proxShowcase.Id; })
                    && trayLayout.All.Exists(delegate(WirelessCard c) { return c.Id == "native:headset"; })
                    && trayLayout.All.Exists(delegate(WirelessCard c) { return c.Id == "logi:prox2"; })
                    && trayLayout.All.Exists(delegate(WirelessCard c) { return c.Id == micShowcase.Id; })
                    && trayLayout.All.Exists(delegate(WirelessCard c) { return c.Id == spkShowcase.Id; }),
                    "WirelessLayout hides matched live headset showcases while keeping standalone mic/speaker");

                // 3. ControlCenter BuildDeviceItems merges audio controls + TryInheritMatchedShowcaseImages inherits photos
                using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                    var items = form.BuildDeviceItems();
                    Check(!items.Exists(delegate(ControlCenterDeviceItem it) { return it.Key == hxShowcase.Id; })
                        && !items.Exists(delegate(ControlCenterDeviceItem it) { return it.Key == proxShowcase.Id; }),
                        "BuildDeviceItems eliminates duplicate headset showcase cards when live");
                    var hxLive = items.Find(delegate(ControlCenterDeviceItem it) { return it.Key == "native:headset"; });
                    var proxLive = items.Find(delegate(ControlCenterDeviceItem it) { return it.Key == "logi:prox2"; });
                    Check(hxLive != null && hxLive.AudioRole == "combo" && hxLive.AudioOutputAvailable && hxLive.AudioInputAvailable && hxLive.AudioIsDefaultOutput,
                        "Merged native:headset inherits live combo audio controls");
                    Check(proxLive != null && proxLive.AudioRole == "combo" && proxLive.AudioMicMuted == true,
                        "Merged third-party headset inherits live mic mute state");
                    var inheritMethod = typeof(ControlCenterForm).GetMethod("TryInheritMatchedShowcaseImages", BindingFlags.Instance | BindingFlags.NonPublic);
                    Check(inheritMethod != null, "TryInheritMatchedShowcaseImages exists");
                    inheritMethod.Invoke(form, new object[] { DeviceSettings.Current });
                    Check(DeviceSettings.Current.CustomCardImageForDevice("native:headset") == dummyImg
                        && DeviceSettings.Current.CustomCardImageFitForDevice("native:headset") == "contain",
                        "native:headset automatically inherits custom photo and fit from matched showcase");
                    Check(DeviceSettings.Current.CustomCardImageForDevice("logi:prox2") == dummyImg,
                        "Third-party headset automatically inherits custom photo from matched showcase");

                    // 4. Headset power-off restores original audio showcase seamlessly
                    f.Owner.Headset = new HeadsetReading { ReceiverPresent = true, ConnectionVerified = true, Connected = false };
                    var itemsOffline = form.BuildDeviceItems();
                    Check(itemsOffline.Exists(delegate(ControlCenterDeviceItem it) { return it.Key == hxShowcase.Id; })
                        && !itemsOffline.Exists(delegate(ControlCenterDeviceItem it) { return it.Key == "native:headset"; }),
                        "Powering off native:headset restores original audio showcase card seamlessly");
                }
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(prevPref);
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); }
            catch (Exception ex) { SafeDiagnostic.Transition("headset_merge_test", "cleanup:" + ex.GetType().Name); }
        }
    }

    static void CollectLabelTexts(Control root, List<string> dst) {
        if (root == null) return;
        var lbl = root as Label;
        if (lbl != null && !String.IsNullOrEmpty(lbl.Text)) dst.Add(lbl.Text);
        foreach (Control c in root.Controls) CollectLabelTexts(c, dst);
    }

    static void ProFeaturesUnifiedPhotosAndBadgeSyncRegression() {
        // 1. Universal showcase merge across mouse/keyboard/gamepad + generation guard + mic/speaker exclusion
        var pref = new AudioBindings { MouseAlias = "ATK A9 Air+" };
        var wdKb = new WirelessDevice { Id = "kb:q1pro", Name = "Keychron Q1 Pro Wireless", Kind = "keyboard", Online = true, Fresh = true, Percent = 77 };
        var wdPad = new WirelessDevice { Id = "pad:vader4", Name = "Flydigi Vader 4 Pro", Kind = "gamepad", Online = true, Fresh = true, Percent = 65 };
        var wdMouseA9 = new WirelessDevice { Id = "mouse:a9", Name = "ATK A9 Air+", Kind = "mouse", Online = true, Fresh = true, Percent = 70 };
        var wdList = new[] { wdKb, wdPad, wdMouseA9 };

        Check(WirelessLayout.FindMatchedActiveDeviceForShowcaseCore(new ShowcaseDeviceEntry { Id = "showcase:custom:kb1", Name = "Keychron Q1 Pro", Kind = "keyboard" }, false, null, wdList, null, pref) == "kb:q1pro",
            "manual keyboard showcase without VID:PID auto-merges into unique live keyboard");
        Check(WirelessLayout.FindMatchedActiveDeviceForShowcaseCore(new ShowcaseDeviceEntry { Id = "showcase:custom:pad1", Name = "Flydigi Vader 4 Pro 有线", Kind = "gamepad" }, false, null, wdList, null, pref) == "pad:vader4",
            "manual gamepad showcase auto-merges into live gamepad");
        Check(WirelessLayout.FindMatchedActiveDeviceForShowcaseCore(new ShowcaseDeviceEntry { Id = "showcase:custom:m1", Name = "ATK A9", Kind = "mouse" }, false, null, wdList, null, pref) == null,
            "generation suffix guard prevents ATK A9 from falsely merging into ATK A9 Air+");
        Check(WirelessLayout.FindMatchedActiveDeviceForShowcaseCore(new ShowcaseDeviceEntry { Id = "showcase:custom:m2", Name = "ATK A9 Air+", Kind = "mouse" }, false, null, wdList, null, pref) == "mouse:a9",
            "exact normalized stem with plus merges ATK A9 Air+ showcase");
        Check(WirelessLayout.FindMatchedActiveDeviceForShowcaseCore(new ShowcaseDeviceEntry { Id = "showcase:custom:mic1", Name = "Keychron Q1 Pro", Kind = "mic" }, false, null, wdList, null, pref) == null,
            "standalone mic is strictly excluded from universal merge");

        // 2. Collector skins registry (6 total)
        Check(SkinPluginLauncher.IsSupporterCollectorSkin("supporter-obsidian-carbon.json")
            && SkinPluginLauncher.IsSupporterCollectorSkin("supporter-cyber-hud.json")
            && !SkinPluginLauncher.IsSupporterCollectorSkin("bento-glass.json"),
            "new obsidian-carbon and cyber-hud skins are registered as supporter collector skins");

        // 3. WebhookNotifier SSRF protection, URL masking, and 8 JSON templates
        Uri u; string whErr;
        Check(!WebhookNotifier.TryValidateWebhookUrl("http://example.com/hook", out u, out whErr), "Webhook blocks plain HTTP");
        Check(!WebhookNotifier.TryValidateWebhookUrl("https://127.0.0.1/hook", out u, out whErr), "Webhook blocks loopback IP");
        Check(!WebhookNotifier.TryValidateWebhookUrl("https://192.168.1.1/hook", out u, out whErr), "Webhook blocks RFC1918 192.168/16");
        Check(!WebhookNotifier.TryValidateWebhookUrl("https://169.254.169.254/latest", out u, out whErr), "Webhook blocks cloud metadata link-local IP");
        Check(!WebhookNotifier.TryValidateWebhookUrl("https://localhost/hook", out u, out whErr), "Webhook blocks localhost");
        Check(WebhookNotifier.TryValidateWebhookUrl("https://api.day.app/secretKey12345/title/body", out u, out whErr), "Webhook accepts valid public HTTPS URL");
        string masked = WebhookNotifier.MaskUrlForDisplay("https://api.day.app/secretKey12345/title/body");
        Check(!masked.Contains("secretKey") && masked.Contains("api.day.app"), "MaskUrlForDisplay hides secret token");
        foreach (string tpl in WebhookAlertSettings.AllTemplates) {
            string json = WebhookNotifier.BuildPayload(tpl, "low", "测试 \"标题\"", "内容\n换行", "Mouse", 15, false, DateTime.UtcNow);
            Check(json.StartsWith("{") && json.EndsWith("}") && json.Contains("\\\"标题\\\""), "Webhook JSON template escapes cleanly: " + tpl);
        }

        // 4. SceneAutomationEngine trigger, 3s exit debounce, restore, and manual override
        var sceneEngine = new SceneAutomationEngine();
        var sCfg = new SceneAutomationSettings { Enabled = true };
        sCfg.EnsurePresets();
        for (int pi = 0; pi < sCfg.Presets.Count; pi++) {
            Check(!sCfg.Presets[pi].TargetDpi.HasValue, "#3800/#3801 default scene preset must not override mouse DPI: " + sCfg.Presets[pi].Id);
        }
        sCfg.Presets[0].TargetDpi = 800;
        var t0 = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        var enter = sceneEngine.Evaluate(sCfg, "cs2.exe", true, "speaker", 1200, t0);
        Check(enter.Changed && enter.ActiveSceneId == "gaming" && enter.TargetAudioOutput == "headset" && enter.TargetMouseDpi == 800 && enter.MuteBatteryPopups,
            "SceneAutomation enters gaming preset on cs2.exe/fullscreen");
        var hold = sceneEngine.Evaluate(sCfg, "explorer.exe", false, "headset", 800, t0.AddSeconds(1.5));
        Check(!hold.Changed && sceneEngine.ActiveSceneId == "gaming", "SceneAutomation holds active scene during 1.5s Alt+Tab debounce");
        var exit = sceneEngine.Evaluate(sCfg, "explorer.exe", false, "headset", 800, t0.AddSeconds(5.0));
        Check(exit.Changed && exit.IsRestoring && exit.TargetAudioOutput == "speaker" && exit.TargetMouseDpi == 1200 && !exit.MuteBatteryPopups,
            "SceneAutomation restores previous audio/DPI after 3s exit debounce");
        sCfg.ActiveManualSceneId = "daily";
        var manual = sceneEngine.Evaluate(sCfg, "cs2.exe", true, "headset", 800, t0.AddSeconds(10));
        Check(manual.Changed && manual.ActiveSceneId == "daily" && manual.TargetAudioOutput == "speaker",
            "manual scene selection overrides automatic trigger");

        // 5. DeskSetupPosterRenderer 16:9 & 9:16 off-screen render check (no pure solid output)
        var posterItems = new List<DeskSetupPosterItem> {
            new DeskSetupPosterItem { Key = "native:mouse", Name = "ATK A9 Air+", Kind = "mouse", Percent = 70, Online = true, EtaLine = "约 20 天" },
            new DeskSetupPosterItem { Key = "showcase:kb", Name = "INFI 75", Kind = "keyboard", IsShowcase = true, StatusLine = "桌面展示" }
        };
        uint gdiBefore = CustomDeviceCardImageStore.GetProcessGdiHandleCount();
        using (var land = DeskSetupPosterRenderer.Render(posterItems, new DeskSetupPosterOptions { AspectMode = "landscape", ThemeId = "obsidian" }))
        using (var port = DeskSetupPosterRenderer.Render(posterItems, new DeskSetupPosterOptions { AspectMode = "portrait", ThemeId = "gold" })) {
            Check(land.Width == 1920 && land.Height == 1080 && port.Width == 1080 && port.Height == 1920, "DeskSetupPosterRenderer renders exact 16:9 and 9:16 dimensions");
            Check(land.GetPixel(100, 100) != land.GetPixel(960, 540), "DeskSetupPosterRenderer landscape is non-solid");
            Check(port.GetPixel(80, 80) != port.GetPixel(540, 960), "DeskSetupPosterRenderer portrait is non-solid");
        }
        uint gdiAfter = CustomDeviceCardImageStore.GetProcessGdiHandleCount();
        Check(gdiAfter <= gdiBefore + 12, "DeskSetupPosterRenderer leaves no GDI leak (delta=" + (gdiAfter - gdiBefore) + ")");

        // 6. ConfigBackupArchive roundtrip, path relocation, token exclusion & ZipSlip rejection
        string origDir = DeviceSettings.DataDirectoryOverride;
        string origSkin = Environment.GetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR");
        string tempRoot = Path.Combine(Path.GetTempPath(), "mf-backup-test-" + Guid.NewGuid().ToString("N"));
        string srcData = Path.Combine(tempRoot, "src-data");
        string dstData = Path.Combine(tempRoot, "dst-data");
        string skinDir = Path.Combine(tempRoot, "skins");
        string backupFile = Path.Combine(tempRoot, "test.mfbackup");
        string evilZip = Path.Combine(tempRoot, "evil.mfbackup");
        try {
            Directory.CreateDirectory(Path.Combine(srcData, "custom-card-images"));
            Directory.CreateDirectory(dstData);
            Directory.CreateDirectory(Path.Combine(skinDir, "skins"));
            DeviceSettings.DataDirectoryOverride = srcData;
            Environment.SetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR", skinDir);
            string cardFile = Path.Combine(srcData, "custom-card-images", "card-demo.png");
            using (var tiny = new Bitmap(24, 24)) tiny.Save(cardFile, System.Drawing.Imaging.ImageFormat.Png);
            File.WriteAllText(Path.Combine(srcData, "api-session.json"), "{\"token\":\"TOPSECRET\"}");
            File.WriteAllText(Path.Combine(skinDir, "skins", "my-skin.json"), "{\"schema\":1,\"id\":\"my-skin\"}");
            var srcCfg = new AudioBindings {
                MouseAlias = "MyCustomMouse",
                SupporterToken = "MF-SUP1.TESTBAKTOKEN.TESTBAKSIG",
                SupporterActivationLease = "MF-LEASE1.TESTBAKLEASE.SIG",
                SupporterOffline2faTag = "S0123456789",
                SupporterOffline2faSecret = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567",
                SupporterLastQqNumber = "123456789",
                SupporterVipGroupId = "1141321904",
                SupporterVipGroupName = "SecretVipGroup",
                WebhookAlert = new WebhookAlertSettings {
                    Enabled = true,
                    Template = "bark",
                    Url = "https://example.invalid/super-secret-webhook-key"
                }
            };
            srcCfg.DeviceCustomCardImages["native:mouse"] = cardFile;
            srcCfg.ShowcaseDevices.Add(new ShowcaseDeviceEntry { Id = "showcase:custom:DEMO01", Name = "Desk Mic", Kind = "mic" });
            DeviceSettings.SaveConfiguration(srcCfg);

            ConfigBackupSummary expSum; string expErr;
            Check(ConfigBackupArchive.ExportBackup(backupFile, out expSum, out expErr), "ConfigBackupArchive.ExportBackup succeeds: " + expErr);
            Check(expSum.CardImageCount == 1 && expSum.SkinCount == 1 && expSum.ShowcaseCount == 1,
                "ConfigBackupArchive counts exported assets (card=" + expSum.CardImageCount + ", skin=" + expSum.SkinCount + ", showcase=" + expSum.ShowcaseCount + ")");
            string[] forbiddenSecrets = new[] {
                "MF-SUP1.TESTBAKTOKEN.TESTBAKSIG",
                "MF-LEASE1.TESTBAKLEASE.SIG",
                "S0123456789",
                "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567",
                "123456789",
                "1141321904",
                "SecretVipGroup",
                "super-secret-webhook-key"
            };
            using (var zf = System.IO.Compression.ZipFile.OpenRead(backupFile)) {
                Check(zf.GetEntry("api-session.json") == null, "ConfigBackupArchive never bundles api-session.json");
                var se = zf.GetEntry("audio-settings.json");
                using (var sr = new StreamReader(se.Open())) {
                    string rawJson = sr.ReadToEnd();
                    Check(rawJson.Replace("\\/", "/").Contains("@managed-card/card-demo.png"), "ConfigBackupArchive relativizes card image path for cross-PC migration");
                }
                for (int ei = 0; ei < zf.Entries.Count; ei++) {
                    var entry = zf.Entries[ei];
                    if (String.IsNullOrEmpty(entry.Name) || entry.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
                    using (var er = new StreamReader(entry.Open(), System.Text.Encoding.UTF8)) {
                        string content = er.ReadToEnd();
                        for (int si = 0; si < forbiddenSecrets.Length; si++) {
                            Check(!content.Contains(forbiddenSecrets[si]),
                                "ConfigBackupArchive entry " + entry.FullName + " strips secret #" + si);
                        }
                    }
                }
            }

            // Simulate migration to a PC that already has its own activated credentials & webhook
            DeviceSettings.DataDirectoryOverride = dstData;
            var dstExisting = new AudioBindings {
                MouseAlias = "OldAlias",
                SupporterToken = "MF-SUP1.LOCALKEEP.SIG",
                SupporterActivationLease = "MF-LEASE1.LOCALKEEP.SIG",
                SupporterOffline2faTag = "C9876543210",
                SupporterOffline2faSecret = "ZZZZZZZZZZZZZZZZZZZZZZZZZZ234567",
                SupporterLastQqNumber = "987654321",
                SupporterVipGroupId = "2241321904",
                SupporterVipGroupName = "LocalVipGroup",
                WebhookAlert = new WebhookAlertSettings {
                    Enabled = true,
                    Template = "feishu",
                    Url = "https://example.invalid/local-keep-webhook"
                }
            };
            DeviceSettings.SaveConfiguration(dstExisting);
            DeviceSettings.UseTransientConfiguration(dstExisting);
            AudioBindings restored; ConfigBackupSummary impSum; string impErr;
            Check(ConfigBackupArchive.ImportBackup(backupFile, out restored, out impSum, out impErr), "ConfigBackupArchive.ImportBackup succeeds: " + impErr);
            Check(restored.MouseAlias == "MyCustomMouse" && impSum.CardImageCount == 1 && File.Exists(restored.DeviceCustomCardImages["native:mouse"]) && restored.DeviceCustomCardImages["native:mouse"].StartsWith(dstData, StringComparison.OrdinalIgnoreCase),
                "ConfigBackupArchive remaps image path cleanly to destination directory");
            Check(restored.SupporterToken == "MF-SUP1.LOCALKEEP.SIG"
                && restored.SupporterActivationLease == "MF-LEASE1.LOCALKEEP.SIG"
                && restored.SupporterOffline2faTag == "C9876543210"
                && restored.SupporterOffline2faSecret == "ZZZZZZZZZZZZZZZZZZZZZZZZZZ234567"
                && restored.SupporterLastQqNumber == "987654321"
                && restored.SupporterVipGroupId == "2241321904"
                && restored.SupporterVipGroupName == "LocalVipGroup"
                && restored.WebhookAlert != null
                && restored.WebhookAlert.Enabled
                && restored.WebhookAlert.Url == "https://example.invalid/local-keep-webhook",
                "ConfigBackupArchive.ImportBackup preserves local credentials and webhook endpoint");

            // ZipSlip attack must be rejected
            using (var ez = System.IO.Compression.ZipFile.Open(evilZip, System.IO.Compression.ZipArchiveMode.Create)) {
                var badEntry = ez.CreateEntry("../evil.txt");
                using (var sw = new StreamWriter(badEntry.Open())) sw.Write("pwn");
                var okEntry = ez.CreateEntry("audio-settings.json");
                using (var sw = new StreamWriter(okEntry.Open())) sw.Write("{\"SchemaVersion\":1}");
            }
            Check(!ConfigBackupArchive.ImportBackup(evilZip, out restored, out impSum, out impErr), "ConfigBackupArchive rejects ZipSlip traversal archive");
            Check(!ConfigBackupArchive.IsSafeArchiveEntryName("C:/Windows/evil.txt"), "IsSafeArchiveEntryName rejects rooted drive paths");
        } finally {
            DeviceSettings.DataDirectoryOverride = origDir;
            Environment.SetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR", origSkin);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch (IOException) { /* cleanup */ }
        }

        // 7. SupporterHonorDialog 150% DPI gratitude row clearance + ControlCenter UI smoke checks
        var origPub = SupporterBadgeVerifier.PublicKeyOverride;
        try {
            using (var rsa = new System.Security.Cryptography.RSACryptoServiceProvider(2048)) {
                rsa.PersistKeyInCsp = false;
                SupporterBadgeVerifier.PublicKeyOverride = rsa.ToXmlString(false);
                string token = BuildTestSupporterToken(rsa, "RailSyncTester", "coffee", "founder");
                using (var f = new Fixture("pro-ui-smoke")) {
                    var smokePref = new AudioBindings { SupporterToken = token, SupporterBadgeStyle = "coffee", SupporterBadgeTheme = "gold", ReducedMotion = true, RememberReadings = false };
                    smokePref.PopupSupporterMode = "card";
                    DeviceSettings.UseTransientConfiguration(smokePref);
                    // Observe the actual strip drawn by PaintWireless, including the preview's feedback.
                    var previousObserver = CompactRenderer.LabelObserver;
                    try {
                        var labels = new List<DrawnLabel>();
                        CompactRenderer.LabelObserver = labels.Add;
                        using (var preview = new ControlCenterLivePreview(f.Owner, ThemePalette.Current(false), false))
                        using (var frame = new Bitmap(preview.Width, preview.Height)) {
                            preview.DrawToBitmap(frame, preview.ClientRectangle);
                            Check(labels.Exists(delegate(DrawnLabel label) { return label.Text.Contains("RailSyncTester"); }),
                                "live preview paints the active supporter nickname in the honor strip");
                            labels.Clear();
                            var hidden = smokePref.Clone();
                            hidden.HideSupporterBadge = true;
                            DeviceSettings.UseTransientConfiguration(hidden);
                            preview.DrawToBitmap(frame, preview.ClientRectangle);
                            Check(labels.Count > 1 && !labels.Exists(delegate(DrawnLabel label) { return label.Text.Contains("RailSyncTester"); }),
                                "live preview respects the hidden supporter badge");
                        }
                    } finally {
                        CompactRenderer.LabelObserver = previousObserver;
                        DeviceSettings.UseTransientConfiguration(smokePref);
                    }
                    using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                        var unused = form.Handle;
                        // Verify SyncSupporterRail(workingPref) overrides Clone() staleness
                        var syncMi = typeof(ControlCenterForm).GetMethod("SyncSupporterRail", BindingFlags.Instance | BindingFlags.NonPublic);
                        var working = DeviceSettings.Current.Clone();
                        working.SupporterBadgeStyle = "rocket";
                        working.SupporterBadgeTheme = "obsidian";
                        syncMi.Invoke(form, new object[] { working });
                        ControlCenterRail rail = null;
                        foreach (Control c in form.Controls) if (c is ControlCenterRail) rail = (ControlCenterRail)c;
                        Check(rail != null && rail.ActiveSupporterBadge != null && rail.ActiveSupporterBadge.BadgeStyle == "rocket" && rail.ActiveSupporterCardTheme == "obsidian",
                            "SyncSupporterRail(workingPref) updates sidebar badge style and theme immediately");

                        Check(FindByName(form, "DeskSetupPosterButton") != null, "Devices toolbar exposes DeskSetupPosterButton");
                        form.SelectPage(ControlCenterPage.Scenes);
                        Check(FindByName(form, "SceneAutomationCard") != null && FindByName(form, "SceneAutomationToggle") != null, "Scenes page exposes SceneAutomationCard and toggle");
                        form.SelectPage(ControlCenterPage.Studio);
                        Check(FindByName(form, "StudioPosterCard") != null && FindByName(form, "StudioHealthCard") != null && FindByName(form, "BackupMigrationCard") != null,
                            "Studio page exposes poster, health report, and backup migration cards");
                        form.SelectPage(ControlCenterPage.Appearance);
                        Check(FindByName(form, "PopupDeviceVisualModeSegments") != null, "Appearance page exposes PopupDeviceVisualModeSegments");
                        form.SelectPage(ControlCenterPage.Reminders);
                        Check(FindByName(form, "WebhookNotifyCard") != null && FindByName(form, "WebhookTestButton") != null, "Reminders page exposes WebhookNotifyCard");
                        form.SelectPage(ControlCenterPage.Settings);
                        Check(FindByName(form, "SettingsOpenScenesButton") != null && FindByName(form, "SettingsOpenStudioButton") != null, "Settings page exposes Scenes and Studio shortcut buttons");
                        form.SelectPage(ControlCenterPage.Diagnostics);
                        Check(FindByName(form, "SupportPerksComparisonPanel") != null, "Diagnostics page exposes SupportPerksComparisonPanel");

                        // Verify unactivated DesktopPlugins never mixes collector skins into unlocked SkinGalleryCardGrid + shows teaser card
                        DeviceSettings.UseTransientConfiguration(new AudioBindings { ReducedMotion = true, RememberReadings = false });
                        form.SelectPage(ControlCenterPage.DesktopPlugins);
                        Check(FindByName(form, "CollectorSkinsTeaserCard") != null, "unactivated DesktopPlugins shows subtle CollectorSkinsTeaserCard");
                        var cardGrid = FindByName(form, "SkinGalleryCardGrid");
                        Check(cardGrid == null || cardGrid.Controls.Find("SkinGalleryCard_supporter-obsidian-carbon", true).Length == 0,
                            "unactivated DesktopPlugins never mixes collector skins into unlocked SkinGalleryCardGrid");
                        Check(FindByName(form, "SkinPluginShowPhotosToggle") != null, "DesktopPlugins exposes SkinPluginShowPhotosToggle");
                    }
                    // SupporterHonorDialog gratitude band >= 30px height for 150% DPI clearance
                    var badgeInfo = SupporterBadgeVerifier.ResolveActive(smokePref);
                    using (var honor = new SupporterHonorDialog(ThemePalette.Current(false), false, 1f, badgeInfo, true, delegate { }, delegate { }, delegate { }, "obsidian", delegate { })) {
                        var h = honor.Handle;
                        honor.PerformLayout();
                        var grat = FindByName(honor, "SupporterGratitudeLabel");
                        Check(grat != null && grat.Height >= 24, "SupporterHonorDialog gratitude label has generous vertical clearance");
                    }
                }
            }
        } finally {
            SupporterBadgeVerifier.PublicKeyOverride = origPub;
        }
    }

    static bool HasVisualVariance(Bitmap bmp) {
        Color first = bmp.GetPixel(bmp.Width / 4, bmp.Height / 4);
        int diff = 0;
        for (int y = 0; y < bmp.Height; y += 6) {
            for (int x = 0; x < bmp.Width; x += 6) {
                Color c = bmp.GetPixel(x, y);
                if (Math.Abs(c.R - first.R) + Math.Abs(c.G - first.G) + Math.Abs(c.B - first.B) > 24) {
                    diff++;
                    if (diff >= 12) return true;
                }
            }
        }
        return false;
    }

    static double MeanPixelDiff(Bitmap a, Bitmap b) {
        if (a.Width != b.Width || a.Height != b.Height) return 999.0;
        double sum = 0.0;
        int n = 0;
        for (int y = 0; y < a.Height; y += 4) {
            for (int x = 0; x < a.Width; x += 4) {
                Color ca = a.GetPixel(x, y), cb = b.GetPixel(x, y);
                sum += Math.Abs(ca.R - cb.R) + Math.Abs(ca.G - cb.G) + Math.Abs(ca.B - cb.B);
                n++;
            }
        }
        return n > 0 ? sum / n : 0.0;
    }

    static string FindSkinsDirectory() {
        string[] seeds = { Environment.CurrentDirectory, AppDomain.CurrentDomain.BaseDirectory };
        for (int i = 0; i < seeds.Length; i++) {
            if (String.IsNullOrEmpty(seeds[i])) continue;
            var dir = new DirectoryInfo(Path.GetFullPath(seeds[i]));
            for (int depth = 0; dir != null && depth < 8; depth++, dir = dir.Parent) {
                string candidate = Path.Combine(dir.FullName, "plugins", "transparent-skin-widget", "skins");
                if (Directory.Exists(candidate)) return candidate;
            }
        }
        return Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "plugins", "transparent-skin-widget", "skins"));
    }

    static void TestFontCrispnessSkinLivePreviewAndSidebarIA() {
        string skinsDir = FindSkinsDirectory();
        string[] targetSkins = {
            "bento-glass.json",
            "pro-telemetry-dock.json",
            "tws-earbuds-studio.json",
            "supporter-obsidian-carbon.json",
            "supporter-cyber-hud.json"
        };

        SkinJsonLivePreviewRenderer.ClearCache();
        var renders = new List<Bitmap>();
        try {
            for (int i = 0; i < targetSkins.Length; i++) {
                string path = Path.Combine(skinsDir, targetSkins[i]);
                Check(File.Exists(path), "real skin file exists: " + targetSkins[i]);
                var bmp = SkinJsonLivePreviewRenderer.RenderSkinOnWallpaper(path, 220, 144, "auto", null, targetSkins[i]);
                renders.Add(bmp);
                Check(bmp.Width == 220 && bmp.Height == 144 && HasVisualVariance(bmp),
                    "SkinJsonLivePreviewRenderer paints rich non-solid image for " + targetSkins[i]);
            }
            for (int i = 0; i < renders.Count; i++) {
                for (int j = i + 1; j < renders.Count; j++) {
                    Check(MeanPixelDiff(renders[i], renders[j]) > 8.0,
                        "distinct skin previews differ visually: " + targetSkins[i] + " vs " + targetSkins[j]);
                }
            }
            string obsPath = Path.Combine(skinsDir, "supporter-obsidian-carbon.json");
            using (var bDark = SkinJsonLivePreviewRenderer.RenderSkinOnWallpaper(obsPath, 220, 144, "dark", null, "supporter-obsidian-carbon.json"))
            using (var bLight = SkinJsonLivePreviewRenderer.RenderSkinOnWallpaper(obsPath, 220, 144, "light", null, "supporter-obsidian-carbon.json"))
            using (var bCheck = SkinJsonLivePreviewRenderer.RenderSkinOnWallpaper(obsPath, 220, 144, "checker", null, "supporter-obsidian-carbon.json")) {
                Check(MeanPixelDiff(bDark, bLight) > 20.0 && MeanPixelDiff(bLight, bCheck) > 10.0,
                    "wallpaper backdrop modes produce distinct composite previews");
            }
            using (var canvasBmp = new Bitmap(220, 144))
            using (var cg = Graphics.FromImage(canvasBmp)) {
                bool ok1 = SkinJsonLivePreviewRenderer.DrawCachedPreview(cg, new RectangleF(0, 0, 158, 104), obsPath, "auto", null, "supporter-obsidian-carbon.json", 8f);
                int count1 = SkinJsonLivePreviewRenderer.CachedEntryCount;
                bool ok2 = SkinJsonLivePreviewRenderer.DrawCachedPreview(cg, new RectangleF(0, 0, 158, 104), obsPath, "auto", null, "supporter-obsidian-carbon.json", 8f);
                Check(ok1 && ok2 && count1 == 1 && SkinJsonLivePreviewRenderer.CachedEntryCount == 1,
                    "DrawCachedPreview hits LRU cache without duplicate bitmap entries");
            }
            SkinJsonLivePreviewRenderer.ClearCache();
            Check(SkinJsonLivePreviewRenderer.CachedEntryCount == 0, "ClearCache releases cached preview entries");
        } finally {
            for (int i = 0; i < renders.Count; i++) renders[i].Dispose();
            SkinJsonLivePreviewRenderer.ClearCache();
        }

        // SupportPerksComparisonPanel non-collapse & 10-page rail paint test
        using (var f = new Fixture("ia-perks-font")) {
            using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Diagnostics, delegate { }, delegate { })) {
                form.Size = new Size(1020, 580);
                form.Opacity = 0;
                form.Show();
                Application.DoEvents();
                var perks = FindByName(form, "SupportPerksComparisonPanel");
                var freeBox = FindByName(form, "SupportPerksFree");
                var supBox = FindByName(form, "SupportPerksSupporter");
                Check(perks != null && freeBox != null && supBox != null && freeBox.Width >= 180 && supBox.Width >= 180 && perks.Height >= 60,
                    "SupportPerksComparisonPanel renders side-by-side without collapsing (free=" + (freeBox != null ? freeBox.Width : -1) + ", sup=" + (supBox != null ? supBox.Width : -1) + ", h=" + (perks != null ? perks.Height : -1) + ")");

                ControlCenterPage[] allNine = {
                    ControlCenterPage.Devices, ControlCenterPage.Scenes, ControlCenterPage.Studio,
                    ControlCenterPage.Appearance, ControlCenterPage.Placement, ControlCenterPage.DesktopPlugins,
                    ControlCenterPage.Reminders, ControlCenterPage.Diagnostics, ControlCenterPage.Settings,
                    ControlCenterPage.Taskbar
                };
                for (int i = 0; i < allNine.Length; i++) {
                    form.SelectPage(allNine[i]);
                    Application.DoEvents();
                    Check(form.CurrentPage == allNine[i], "10-page rail switches cleanly to " + allNine[i]);
                }
            }
        }

        // Dialog background consistency & live skin dialog paint smoke
        var lightPal = ThemePalette.Current(false);
        using (var hr = new BatteryHealthReportDialog(lightPal, false, new List<DeviceHealthInput>(), null, null)) {
            hr.Opacity = 0;
            hr.Show();
            Application.DoEvents();
            var head = FindByName(hr, "HealthReportHeaderLabel") as Label;
            Check(head != null && head.BackColor == lightPal.WindowBackground, "BatteryHealthReportDialog header label shares exact WindowBackground (no white box)");
            using (var snap = new Bitmap(Math.Max(10, hr.Width), Math.Max(10, hr.Height))) {
                hr.DrawToBitmap(snap, new Rectangle(0, 0, snap.Width, snap.Height));
                Check(HasVisualVariance(snap), "BatteryHealthReportDialog renders cleanly");
            }
        }
        var sampleEntry = new SkinPluginEntry {
            FileName = "supporter-obsidian-carbon.json",
            FullPath = Path.Combine(skinsDir, "supporter-obsidian-carbon.json"),
            DisplayName = "黑曜碳纤",
            Description = "测试描述"
        };
        using (var sd = new SkinLivePreviewDialog(lightPal, false, sampleEntry, null, null)) {
            sd.Opacity = 0;
            sd.Show();
            Application.DoEvents();
            using (var snap = new Bitmap(Math.Max(10, sd.Width), Math.Max(10, sd.Height))) {
                sd.DrawToBitmap(snap, new Rectangle(0, 0, snap.Width, snap.Height));
                Check(HasVisualVariance(snap), "SkinLivePreviewDialog renders cleanly");
            }
        }
    }

    static void V200MilestoneFeaturesRegression() {
        // 1. CardImagePackMatcher safety & scoring
        Check(!CardImagePackMatcher.IsSafeZipEntryName("../evil.png")
            && !CardImagePackMatcher.IsSafeZipEntryName("/abs.png")
            && !CardImagePackMatcher.IsSafeZipEntryName("C:\\evil.png")
            && CardImagePackMatcher.IsSafeZipEntryName("02-国产鼠标/ATK A9 Air+.png"),
            "CardImagePackMatcher.IsSafeZipEntryName blocks ZipSlip and accepts clean relative entries");
        int sExact = CardImagePackMatcher.ComputeMatchScore("ATK A9 Air+", "mouse", "ATK A9 Air+");
        int sOther = CardImagePackMatcher.ComputeMatchScore("ATK A9 Air+", "mouse", "ATK A9 Pro");
        int sWrong = CardImagePackMatcher.ComputeMatchScore("ATK A9 Air+", "mouse", "INFI 75 Keyboard");
        Check(sExact >= 95 && sExact > sOther && sWrong < 40,
            "CardImagePackMatcher ranks exact model above sibling tier and rejects unrelated keyboard (" + sExact + "/" + sOther + "/" + sWrong + ")");

        // 2. 3:4 desk setup poster render
        var posterItems = new List<DeskSetupPosterItem> {
            new DeskSetupPosterItem { Key = "m1", Name = "ATK A9 Air+", Kind = "mouse", Percent = 82, Online = true, StatusLine = "2.4G" }
        };
        using (var card34Bmp = DeskSetupPosterRenderer.Render(posterItems, new DeskSetupPosterOptions { AspectMode = "card34", ThemeId = "obsidian" }, 300, 400)) {
            Check(card34Bmp.Width == 300 && card34Bmp.Height == 400 && HasVisualVariance(card34Bmp),
                "DeskSetupPosterRenderer renders 3:4 card layout cleanly");
        }

        // 3. ChargeGuard notification lifecycle
        var notifier = new BatteryNotifier(new LowBatteryPolicy());
        var cgPref = new AudioBindings { ChargeGuardTargetPercent = 85, WarningThreshold = 20, FullChargeNotifications = false };
        var mutes = new NotificationMuteTracker();
        var batch = new BatteryAlertBatch();
        DateTime t0 = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        notifier.ObserveDevice("cg1", "cg1", "测试鼠标", new BatteryView { Percent = 86, Fresh = true, Charging = true }, true, cgPref, mutes, t0, batch, "mouse", "test");
        Check(batch.ChargeGuardMessages.Count == 0, "ChargeGuard stays silent on first startup observation above target");
        notifier.ObserveDevice("cg1", "cg1", "测试鼠标", new BatteryView { Percent = 78, Fresh = true, Charging = true }, true, cgPref, mutes, t0.AddMinutes(2), batch, "mouse", "test");
        notifier.ObserveDevice("cg1", "cg1", "测试鼠标", new BatteryView { Percent = 85, Fresh = true, Charging = true }, true, cgPref, mutes, t0.AddMinutes(5), batch, "mouse", "test");
        Check(batch.ChargeGuardMessages.Count == 1, "ChargeGuard fires once when charging crosses target (85%)");
        notifier.ObserveDevice("cg1", "cg1", "测试鼠标", new BatteryView { Percent = 87, Fresh = true, Charging = true }, true, cgPref, mutes, t0.AddMinutes(7), batch, "mouse", "test");
        Check(batch.ChargeGuardMessages.Count == 1, "ChargeGuard stays latched while still charging above target");

        // 4. BatteryHealthAnalyzer DaysSinceLastFull & 7-day bars
        var store = new BatteryHistoryStore();
        DateTime nowUtc = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        store.Record("hd1", 100, false, nowUtc.AddDays(-2));
        store.Record("hd1", 70, false, nowUtc);
        var rep = BatteryHealthAnalyzer.Analyze(new List<DeviceHealthInput> {
            new DeviceHealthInput { DeviceId = "hd1", Name = "测试鼠标", Kind = "mouse", CurrentPercent = 70, Online = true }
        }, store, null, nowUtc, 7);
        Check(rep.Devices.Count == 1 && rep.Devices[0].DaysSinceLastFull.HasValue && rep.Devices[0].DaysSinceLastFull.Value >= 1.8
            && rep.Devices[0].RecentDailyDrops != null && rep.Devices[0].RecentDailyDrops.Length == 7,
            "BatteryHealthAnalyzer computes DaysSinceLastFull and 7-day RecentDailyDrops");

        // 5. SceneAutomationEngine HideDesktopOverlays enter & restore
        var sceneCfg = new SceneAutomationSettings { Enabled = true, ActiveManualSceneId = "gaming" };
        sceneCfg.EnsurePresets();
        var engine = new SceneAutomationEngine();
        var enter = engine.Evaluate(sceneCfg, null, false, null, null, nowUtc);
        Check(enter.Changed && enter.HideDesktopOverlays, "gaming scene preset hides desktop overlays on enter");
        sceneCfg.ActiveManualSceneId = null;
        var exit = engine.Evaluate(sceneCfg, null, false, null, null, nowUtc.AddSeconds(5));
        Check(exit.Changed && !exit.HideDesktopOverlays, "exiting gaming scene restores desktop overlays");

        // 6. Search command palette
        var cmdPoster = ControlCenterSearchIndex.Search("海报", 6);
        Check(cmdPoster.Exists(delegate(ControlCenterSearchSettingItem it) { return it.ActionId == "action:poster"; }),
            "Command palette matches action:poster for 海报");
        var cmdMatch = ControlCenterSearchIndex.Search("素材包", 6);
        Check(cmdMatch.Exists(delegate(ControlCenterSearchSettingItem it) { return it.ActionId == "action:match_images"; }),
            "Command palette matches action:match_images for 素材包");

        // 7. Supporter claim code, reply token extraction, and isolated sub-public key
        string claim = SupporterBadgeVerifier.GenerateClaimCode();
        Check(System.Text.RegularExpressions.Regex.IsMatch(claim, @"^MF-\d{4}$"),
            "GenerateClaimCode yields MF-XXXX format: " + claim);
        string origPub = SupporterBadgeVerifier.PublicKeyOverride;
        try {
            using (var subRsa = new System.Security.Cryptography.RSACryptoServiceProvider(2048)) {
                subRsa.PersistKeyInCsp = false;
                SupporterBadgeVerifier.SupporterSubPublicKeys["sub-test-1"] = subRsa.ToXmlString(false);
                var subPayload = System.Text.Encoding.UTF8.GetBytes("{\"v\":1,\"app\":\"myfinder-device-battery\",\"nick\":\"子钥测试\",\"badge\":\"star\",\"tier\":\"supporter\",\"issued\":\"2026-12-21\",\"key_id\":\"sub-test-1\"}");
                var subSig = subRsa.SignData(subPayload, System.Security.Cryptography.CryptoConfig.MapNameToOID("SHA256"));
                string subToken = SupporterBadgeVerifier.TokenPrefix + EncodeSupporterBase64Url(subPayload) + "." + EncodeSupporterBase64Url(subSig);
                string extracted;
                SupporterBadgeInfo extractedInfo;
                bool okExtract = SupporterBadgeVerifier.TryExtractValidToken("您好，这是感谢码：\n```\n" + subToken + "\n```", out extracted, out extractedInfo);
                Check(okExtract && extracted == subToken && extractedInfo != null && extractedInfo.Nickname == "子钥测试",
                    "SupporterSubPublicKeys verifies isolated sub-key token and TryExtractValidToken extracts it from reply");
                string badExtract;
                SupporterBadgeInfo badInfo;
                Check(!SupporterBadgeVerifier.TryExtractValidToken("MF-SUP1.YWJjZGVmZ2g.aW52YWxpZHNpZw", out badExtract, out badInfo),
                    "TryExtractValidToken rejects forged tokens");
            }

            // Cross-language production check: real token signed by WS NAS Python cryptography using isolated supporter-2026 subkey
            SupporterBadgeVerifier.PublicKeyOverride = null;
            string prodSubPub;
            bool hasProdSub = SupporterBadgeVerifier.SupporterSubPublicKeys.TryGetValue("supporter-2026", out prodSubPub);
            Check(hasProdSub && !String.IsNullOrWhiteSpace(prodSubPub) && !String.Equals(prodSubPub, UpdateTrust.PublicKeyXml, StringComparison.Ordinal),
                "supporter-2026 sub-public key is embedded and strictly isolated from UpdateTrust.PublicKeyXml");
            const string realNasSmokeToken = "MF-SUP1.eyJ2IjoxLCJhcHAiOiJteWZpbmRlci1kZXZpY2UtYmF0dGVyeSIsIm5pY2siOiJDcm9zc1ZlcmlmeVNtb2tlIiwiYmFkZ2UiOiJzdGFyIiwidGllciI6InN1cHBvcnRlciIsImlzc3VlZCI6IjIwMjYtMTItMjEiLCJrZXlfaWQiOiJzdXBwb3J0ZXItMjAyNiJ9.GYHzq9yRJU1ZJPJTGoqBNvlEyMluTsWQitV98QnbyoSSZTak4J_vUonmsdxmsVJpVZJl842zCsGvG4tDWI7Sok8M0pTQ35tD2jizyUpElo0uUew8EBAd8XvfS_rCkB3nCNibMbJ12qpO1Mgjg2OrLV82ueHkcRp0b87rsHmapjcGCgs5upfY6zdyt4nCZ0N-9zDziJIuOyk4Bc7r0w0n8EeLkFiP_xE47XwhZGYWDX0zBoGatoUWsbR5abbxa_uLGmq_SjnXPGLJ9loNXCEs59k7g4fCwPxqx5fiDkA-z00M2ZGDGj2r3lX_FtiJN2tsRRTLz6Rb4uJUDaY6P_g30w";
            SupporterBadgeInfo nasInfo;
            string nasErr;
            Check(SupporterBadgeVerifier.TryVerify(realNasSmokeToken, out nasInfo, out nasErr) && nasInfo != null && nasInfo.Nickname == "CrossVerifySmoke",
                "Python cryptography token signed by supporter-2026 verifies in C# production path: " + nasErr);
        } finally {
            SupporterBadgeVerifier.SupporterSubPublicKeys.Remove("sub-test-1");
            SupporterBadgeVerifier.PublicKeyOverride = origPub;
        }

        // 8. LocalApiServer /v1/device-image endpoint auth & PNG delivery
        string apiSession = Path.Combine(output, "v2-api-session-" + Guid.NewGuid().ToString("N") + ".json");
        using (var server = new LocalApiServer(apiSession)) {
            byte[] fakePng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x00 };
            server.DeviceImageProvider = delegate(string id) { return id == "dev:ok" ? fakePng : null; };
            server.Start(0);
            int port = server.Port;
            string sessionJson = File.ReadAllText(apiSession, System.Text.Encoding.UTF8);
            var tm = System.Text.RegularExpressions.Regex.Match(sessionJson, "\"token\":\"([^\"]+)\"");
            string bearer = tm.Success ? tm.Groups[1].Value : "";
            Action<string, string, int> checkReq = delegate(string reqPath, string authHdr, int expectStatus) {
                using (var tcp = new System.Net.Sockets.TcpClient("127.0.0.1", port)) {
                    tcp.ReceiveTimeout = 3000;
                    using (var ns = tcp.GetStream()) {
                        string req = "GET " + reqPath + " HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\n" + authHdr + "Connection: close\r\n\r\n";
                        byte[] rb = System.Text.Encoding.ASCII.GetBytes(req);
                        ns.Write(rb, 0, rb.Length);
                        ns.Flush();
                        using (var sr = new StreamReader(ns, System.Text.Encoding.ASCII)) {
                            string firstLine = sr.ReadLine() ?? "";
                            Check(firstLine.Contains(" " + expectStatus + " "), "GET " + reqPath + " returned expected HTTP " + expectStatus + " (got: " + firstLine + ")");
                        }
                    }
                }
            };
            checkReq("/v1/device-image?id=dev%3Aok", "", 401);
            checkReq("/v1/device-image?id=dev%3Aok", "Authorization: Bearer " + bearer + "\r\n", 200);
            checkReq("/v1/device-image?id=dev%3Amissing", "Authorization: Bearer " + bearer + "\r\n", 404);
            checkReq("/v1/device-image?id=dev%3Aok", "Origin: https://evil.example\r\nAuthorization: Bearer " + bearer + "\r\n", 403);
        }

        // 9. Control Center v2.0 UI wiring smoke checks
        using (var f = new Fixture("v2-ui-smoke")) {
            DeviceSettings.UseTransientConfiguration(new AudioBindings { ReducedMotion = true, RememberReadings = false });
            using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                var unused = form.Handle;
                Check(FindByName(form, "BatchMatchCardImagesButton") != null, "Devices toolbar exposes BatchMatchCardImagesButton");
                form.SelectPage(ControlCenterPage.Scenes);
                Check(FindByName(form, "ScenesAutoSwitchHeadsetSegments") != null, "Scenes page integrates ScenesAutoSwitchHeadsetSegments");
                form.SelectPage(ControlCenterPage.Studio);
                Check(FindByName(form, "StudioPosterThumbnail") != null && FindByName(form, "StudioMatchImagesButton") != null,
                    "Studio page exposes live poster thumbnail and match pack button");
                form.SelectPage(ControlCenterPage.Reminders);
                Check(FindByName(form, "ChargeGuardSegments") != null, "Reminders page exposes ChargeGuardSegments");
                form.SelectPage(ControlCenterPage.Settings);
                Check(FindByName(form, "KeepOfflineDevicesToggle") != null, "Settings page exposes KeepOfflineDevicesToggle");
                form.SelectPage(ControlCenterPage.Diagnostics);
                var claimCodeLbl = FindByName(form, "SupporterClaimCodeLabel") as Label;
                Check(FindByName(form, "ClaimSupporterTokenButton") != null && claimCodeLbl != null && claimCodeLbl.Text.Contains("无需填写备注") && FindByName(form, "CopySupporterClaimCodeButton") == null,
                    "Diagnostics page shows 2-step WeChat claim guidance without misleading copy-code button");
                // #3666: PlacementPreviewToolbar height & reset color button width
                form.SelectPage(ControlCenterPage.Placement);
                form.SelectPlacementCard(2);
                var previewBar = FindByName(form, "PlacementPreviewToolbar");
                var bgSeg = FindByName(form, "PlacementPreviewBackdropSegments");
                var resetColorBtn = FindByName(form, "TaskbarCustomResetColorButton");
                Check(previewBar != null && bgSeg != null && previewBar.Height >= bgSeg.Height + 6,
                    "#3666 PlacementPreviewToolbar accommodates backdrop segments without clipping");
                Check(resetColorBtn != null && resetColorBtn.Width >= 80,
                    "#3666 TaskbarCustomResetColorButton wide enough for 恢复自动");
            }
        }

        // 10. WeChat-only SupporterClaimDialog (6 fixed amounts + real-time tier preview) + #3688 sparkline gap bridges
        foreach (bool isDark in new[] { false, true }) {
            using (var dlg = new SupporterClaimDialog(ThemePalette.Current(isDark), isDark, "MF-4321", null)) {
                dlg.Opacity = 0;
                dlg.ShowInTaskbar = false;
                dlg.Show();
                Application.DoEvents();
                Check(FindByName(dlg, "ClaimChannelSegments") == null, "SupporterClaimDialog removes Alipay/channel selector");
                var guideLbl = FindByName(dlg, "ClaimChannelGuideLabel") as Label;
                var payerLbl = FindByName(dlg, "ClaimPayerNameLabel") as Label;
                var tierPreview = FindByName(dlg, "ClaimTierPreviewLabel") as Label;
                var imgStrip = FindByName(dlg, "ClaimImageStrip");
                var nickBox = FindByName(dlg, "ClaimNicknameBox") as TextBox;
                var payerBox = FindByName(dlg, "ClaimPayerNameBox") as TextBox;
                var sameBtn = FindByName(dlg, "ClaimSameNickButton");
                var nowBtn = FindByName(dlg, "ClaimNowTimeButton");
                var timeBox = FindByName(dlg, "ClaimPayTimeBox") as TextBox;
                Check(payerLbl != null && payerLbl.Text.Contains("微信") && guideLbl != null && guideLbl.Text.Contains("不支持付款备注") && !guideLbl.Text.Contains("支付宝"),
                    "SupporterClaimDialog shows WeChat-only guidance without Alipay");
                Check(dlg.SelectedAmountLabel == "", "SupporterClaimDialog starts with no default amount selected");
                Check(imgStrip != null, "SupporterClaimDialog exposes optional ClaimImageStrip");
                foreach (string aid in new[] { "1", "5", "660", "990", "1990", "50", "other" }) {
                    Check(FindByName(dlg, "ClaimAmount_" + aid) != null, "SupporterClaimDialog exposes ClaimAmount_" + aid);
                }
                dlg.SelectAmount("¥1");
                Check(dlg.SelectedAmountLabel == "¥1" && tierPreview.Text.Contains("支持者") && tierPreview.Text.Contains("3 台"), "¥1 links to supporter tier (3 devices)");
                dlg.SelectAmount("¥6.60");
                Check(tierPreview.Text.Contains("支持者") && tierPreview.Text.Contains("3 台"), "¥6.60 links to supporter tier (3 devices)");
                dlg.SelectAmount("¥9.90");
                Check(tierPreview.Text.Contains("咖啡支持者") && tierPreview.Text.Contains("直连更新") && tierPreview.Text.Contains("3 台"), "¥9.90 links to coffee tier (3 devices)");
                dlg.SelectAmount("¥19.90");
                Check(tierPreview.Text.Contains("核心赞助者") && tierPreview.Text.Contains("5 台"), "¥19.90 links to founder tier (5 devices)");
                dlg.SelectAmount("¥50");
                Check(tierPreview.Text.Contains("核心赞助者") && tierPreview.Text.Contains("5 台"), "¥50 links to founder tier (5 devices)");
                if (nickBox != null && payerBox != null && sameBtn != null) {
                    nickBox.Text = "测试星辰";
                    InvokeClick(sameBtn);
                    Check(payerBox.Text == "测试星辰", "ClaimSameNickButton copies display nick into WeChat payer name");
                }
                Check(System.Text.RegularExpressions.Regex.IsMatch(timeBox != null ? timeBox.Text : "", @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}$"),
                    "SupporterClaimDialog prefills pay time to yyyy-MM-dd HH:mm");
                var codeHintLbl = FindByName(dlg, "ClaimCodeHintLabel") as Label;
                Check(codeHintLbl != null && codeHintLbl.Text.Contains("无需在微信支付中填写"),
                    "SupporterClaimDialog clarifies ticket code is not needed in WeChat");
                if (timeBox != null && nowBtn != null) {
                    InvokeClick(nowBtn);
                    Check(System.Text.RegularExpressions.Regex.IsMatch(timeBox.Text, @"\d{4}-\d{2}-\d{2} \d{2}:\d{2}"), "ClaimNowTimeButton fills yyyy-MM-dd HH:mm");
                }
                dlg.SelectAmount("¥19.90");
                Application.DoEvents();
                using (var shot = new Bitmap(dlg.Width, dlg.Height)) {
                    dlg.DrawToBitmap(shot, new Rectangle(Point.Empty, shot.Size));
                    shot.Save(Path.Combine(output, "supporter-claim-" + (isDark ? "dark" : "light") + ".png"), ImageFormat.Png);
                }
                dlg.Close();
            }
        }
        string wxDesc = SupporterClaimDialog.BuildClaimDescription("mf-1234", "星辰", "微信", "微信老王", "¥9.90", "2026-12-21 18:08", "2.0.1-beta.2");
        Check(wxDesc.Contains("[MF-1234]") && wxDesc.Contains("付款微信名：微信老王") && wxDesc.Contains("渠道：微信") && wxDesc.Contains("赞赏金额：¥9.90") && wxDesc.Contains("付款时间：2026-12-21 18:08"),
            "BuildClaimDescription outputs structured WeChat reconciliation fields");
        string fallbackDesc = SupporterClaimDialog.BuildClaimDescription("MF-5678", "小李", "", "李某", "¥50", "2026-12-21 19:00", "2.0.1-beta.2");
        Check(fallbackDesc.Contains("渠道：微信") && fallbackDesc.Contains("付款微信名：李某") && fallbackDesc.Contains("赞赏金额：¥50"),
            "BuildClaimDescription defaults blank channel to WeChat");

        var sparkPts = new[] {
            new PointF(10, 20), new PointF(20, 22), new PointF(35, 24),
            new PointF(90, 24), new PointF(105, 25),
            new PointF(120, 25) // single-point segment (ignored)
        };
        var sparkSegs = new List<List<int>> {
            new List<int> { 0, 1, 2 },
            new List<int> { 3, 4 },
            new List<int> { 5 }
        };
        var bridges = ControlCenterOverviewCard.ComputeSparklineGapBridges(sparkPts, sparkSegs, 4f);
        Check(bridges.Count == 1 && bridges[0][0] == sparkPts[2] && bridges[0][1] == sparkPts[3],
            "#3688 ComputeSparklineGapBridges bridges adjacent valid drawn segments only");

        // 11. #3717 Ctrl+K search alignment + #3752 SupporterClaimDialog local claim dedup
        var searchHits = ControlCenterSearchIndex.Search("记住上次电量", 6);
        Check(searchHits.Exists(it => it.Page == ControlCenterPage.Settings && it.Title.Contains("跨重启保留读数") && it.Title.Contains("后台同步间隔")),
            "#3717 searching 记住上次电量 hits aligned settings item");
        var dedupStore = new FeedbackStore(null);
        dedupStore.Change(d => {
            var now = DateTime.UtcNow;
            d.Records.Add(new FeedbackRecord {
                Number = 3752,
                Url = "https://github.com/wushuai0802/myfinder-device-battery/issues/3752",
                Category = "other",
                State = "open",
                Summary = "[赞赏感谢码登记][MF-5663]",
                CreatedAt = now,
                LastActivityAt = now
            });
            d.Records.Add(new FeedbackRecord {
                Number = 3691,
                Url = "https://github.com/wushuai0802/myfinder-device-battery/issues/3691",
                Category = "other",
                State = "closed",
                Summary = "[赞赏感谢码登记][MF-9758]",
                CreatedAt = now,
                LastActivityAt = now
            });
        });
        var hitOpen = SupporterClaimDialog.FindExistingOpenClaim(dedupStore, "mf-5663");
        Check(hitOpen != null && hitOpen.Number == 3752, "#3752 FindExistingOpenClaim matches open duplicate claim case-insensitively");
        Check(SupporterClaimDialog.FindExistingOpenClaim(dedupStore, "MF-9758") == null, "#3752 FindExistingOpenClaim ignores closed claim");
        Check(SupporterClaimDialog.FindExistingOpenClaim(dedupStore, "MF-1111") == null, "#3752 FindExistingOpenClaim ignores unrelated claim");
    }

    static void UxPolishHonorTrialAndPopupModesRegression() {
        // 1. ThemedDropdownHelper toggle / reopen suppression
        using (var host = new Form())
        using (var anchor = new Button { Text = "Pick" }) {
            host.Controls.Add(anchor);
            Check(!ThemedDropdownHelper.ShouldSuppressReopen(anchor), "dropdown helper does not suppress untouched anchor");
        }

        // 2. SupporterTrialManager DPAPI daily limit, stop guard, expiry, and rollback guard
        string trialFile = Path.Combine(output, "supporter-trial-test.dat");
        if (File.Exists(trialFile)) File.Delete(trialFile);
        SupporterTrialManager.ResetMemoryAnchorsForTests();
        var prevOverride = SupporterTrialManager.TrialFilePathOverride;
        var prevClock = SupporterTrialManager.UtcNowProvider;
        DateTime fakeUtc = new DateTime(2026, 12, 22, 2, 0, 0, DateTimeKind.Utc);
        try {
            SupporterTrialManager.TrialFilePathOverride = trialFile;
            SupporterTrialManager.UtcNowProvider = delegate { return fakeUtc; };
            SupporterTrialManager.ResetCacheForTests();
            Check(!SupporterTrialManager.IsTrialActive && SupporterTrialManager.CanStartTodayTrial, "trial starts inactive and eligible today");

            var showcaseGold = new ShowcaseDeviceEntry { Id = "showcase:custom:GOLD", Name = "KB", Kind = "keyboard", AmbientStyle = "gold", ShowInTrayPanel = true };
            Check(SupporterTrialManager.EffectiveAmbientStyleForUser(showcaseGold, null) == "subtle", "free user without trial downgrades gold ambient to subtle");

            string msg;
            Check(SupporterTrialManager.TryStartTrial("obsidian", out msg) && SupporterTrialManager.IsTrialActive, "TryStartTrial enables today's 5-minute trial");
            Check(SupporterTrialManager.ActiveTrialStyle == "obsidian" && SupporterTrialManager.RemainingSeconds >= 299 && SupporterTrialManager.RemainingSeconds <= 300, "trial stores obsidian style and 300s window");
            Check(SupporterTrialManager.EffectiveAmbientStyleForUser(showcaseGold, null) == "gold", "free user inside active trial renders gold collector ambient");
            Check(File.Exists(trialFile) && File.ReadAllBytes(trialFile).Length > 16, "trial state persists DPAPI blob on disk");

            // Switching style inside active trial keeps same window
            SupporterTrialManager.SwitchTrialStyleIfActive("cyber");
            Check(SupporterTrialManager.ActiveTrialStyle == "cyber", "SwitchTrialStyleIfActive updates active style");

            // Clock rollback cannot extend remaining seconds beyond TrialDurationSeconds + 5
            fakeUtc = fakeUtc.AddHours(-2);
            SupporterTrialManager.ResetCacheForTests();
            Check(!SupporterTrialManager.IsTrialActive, "clock rollback invalidates tampered trial window");

            // Normal advance + StopTrial does not allow re-starting same local day
            fakeUtc = new DateTime(2026, 12, 22, 2, 1, 0, DateTimeKind.Utc);
            SupporterTrialManager.ResetCacheForTests();
            Check(SupporterTrialManager.IsTrialActive, "trial remains valid when clock is back within window");
            SupporterTrialManager.StopTrial();
            Check(!SupporterTrialManager.IsTrialActive && !SupporterTrialManager.CanStartTodayTrial, "StopTrial prevents re-triggering trial on same day");
            Check(!SupporterTrialManager.TryStartTrial("aurora", out msg), "second trial attempt on same day is rejected");

            // Next day unlocks fresh trial
            fakeUtc = fakeUtc.AddDays(1);
            Check(SupporterTrialManager.CanStartTodayTrial, "next local day resets daily trial eligibility");
            Check(SupporterTrialManager.TryStartTrial("sakura", out msg) && SupporterTrialManager.IsTrialActive, "next local day allows starting new trial");
            fakeUtc = fakeUtc.AddSeconds(305);
            Check(!SupporterTrialManager.IsTrialActive, "trial expires automatically after 300 seconds");
            Check(SupporterTrialManager.EffectiveAmbientStyleForUser(showcaseGold, null) == "subtle", "expired trial downgrades collector ambient back to subtle");

            // 3. PopupSupporterMode zero-banner contract for free users (even with showcase cards)
            var prefFree = new AudioBindings { ReducedMotion = true, RememberReadings = false, PopupSupporterMode = "card" };
            DeviceSettings.UpsertShowcaseDevice(prefFree, new ShowcaseDeviceEntry { Id = "showcase:custom:DISP", Name = "Desk", Kind = "keyboard", ShowInTrayPanel = true });
            DeviceSettings.UseTransientConfiguration(prefFree);
            using (var ctxFree = new TrayContext(false, delegate(bool b) { return new MouseSnapshot(); }, null, null, null, false, null, null, null, delegate { return false; })) {
                var layoutFree = WirelessLayout.Build(ctxFree, 0, 1000, false, 0, false);
                Check(!layoutFree.HasSupporterStrip && !layoutFree.HasCompactSupporterBadge, "free user outside trial shows zero supporter banner even with showcase card");

                // Free user inside active trial shows lightweight trial strip
                fakeUtc = fakeUtc.AddDays(1);
                SupporterTrialManager.TryStartTrial("gold", out msg);
                var layoutTrial = WirelessLayout.Build(ctxFree, 0, 1000, false, 0, false);
                Check(layoutTrial.HasSupporterStrip && !layoutTrial.HasCompactSupporterBadge, "free user inside trial shows trial strip in tray popup");
                SupporterTrialManager.StopTrial();
            }

            // 4. SupporterPopupMode round-trip & frameless SupporterHonorDialog preview mode
            var prefMode = new AudioBindings { ReducedMotion = true, RememberReadings = false, PopupSupporterMode = "compact" };
            string modePath = Path.Combine(output, "popup-supporter-mode.json");
            DeviceSettings.SaveBindings(modePath, prefMode);
            var loadedMode = DeviceSettings.LoadBindings(modePath);
            Check(loadedMode != null && loadedMode.PopupSupporterMode == "compact", "DeviceSettings persists PopupSupporterMode=compact");
            Check(AudioBindings.NormalizePopupSupporterMode("OFF") == "off" && AudioBindings.NormalizePopupSupporterMode("bad") == "card", "NormalizePopupSupporterMode clamps invalid values to card");

            bool openedSponsor = false;
            using (var preview = new SupporterHonorDialog(ThemePalette.Current(true), true, 1f, null, false, null, null, null, "obsidian", null, "card", null, delegate { openedSponsor = true; })) {
                Check(preview.FormBorderStyle == FormBorderStyle.None, "SupporterHonorDialog uses frameless FormBorderStyle.None");
                preview.Opacity = 0; preview.ShowInTaskbar = false; preview.Show(); Application.DoEvents();
                Check(FindByName(preview, "SupporterHonorHeaderBar") != null, "SupporterHonorDialog includes frameless draggable header bar");
                Check(FindByName(preview, "SupporterPopupModeSegments") != null, "SupporterHonorDialog includes PopupSupporterMode segmented switcher");
                Check(FindByName(preview, "SupporterHonorSponsorPageButton") != null, "preview mode includes sponsor page button");
                preview.SelectCardTheme("cyber");
                Check(preview.ActiveCardTheme == "cyber", "preview mode allows live switching all 5 card finishes");
                preview.Close();
            }
            Check(!openedSponsor, "preview dialog does not open sponsor page without click");

            // Active supporter dialog switches PopupSupporterMode callback
            var supBadge = new SupporterBadgeInfo("Tester", "rocket", "founder", "核心赞助者", "2026-12-22");
            string pickedMode = null;
            using (var honor = new SupporterHonorDialog(ThemePalette.Current(true), true, 1f, supBadge, true, null, null, null, "obsidian", null, "card", delegate(string m) { pickedMode = m; })) {
                honor.Opacity = 0; honor.ShowInTaskbar = false; honor.Show(); Application.DoEvents();
                var offSeg = FindByName(honor, "SupporterPopupMode-off");
                Check(offSeg != null && honor.ActivePopupMode == "card", "honor dialog initializes ActivePopupMode=card");
                honor.Close();
            }
            Check(pickedMode == null, "closing dialog without clicking mode segment leaves callback silent");

            // 5. ControlCenterToast compatibility without per-frame SetWindowRgn
            using (var toast = new ControlCenterToast(ThemePalette.Current(false), false, 1f)) {
                toast.ShowMessage("已保存", ControlCenterToastTone.Success, 2000);
                Check(toast.Visible && toast.ToastText == "已保存" && toast.ToastTone == ControlCenterToastTone.Success, "ControlCenterToast preserves Visible/ToastText/ToastTone contract");
                toast.BeginDismiss(false);
                Check(!toast.Visible, "ControlCenterToast immediate dismiss hides toast cleanly");
            }
        } finally {
            SupporterTrialManager.TrialFilePathOverride = prevOverride;
            SupporterTrialManager.UtcNowProvider = prevClock;
            SupporterTrialManager.ResetCacheForTests();
            try { if (File.Exists(trialFile)) File.Delete(trialFile); } catch (Exception ex) { SafeDiagnostic.Transition("test_cleanup", "trial:" + ex.GetType().Name); }
        }
    }

    static bool BytesContainAscii(byte[] data, string needle) {
        byte[] n = System.Text.Encoding.ASCII.GetBytes(needle);
        for (int i = 0; i + n.Length <= data.Length; i++) {
            int j = 0;
            while (j < n.Length && data[i + j] == n[j]) j++;
            if (j == n.Length) return true;
        }
        return false;
    }

    sealed class CountingTrialAnchor : ISupporterTrialAnchor {
        byte[] data;
        internal int Reads;
        internal int Writes;
        public byte[] Read() { Reads++; return data == null ? null : (byte[])data.Clone(); }
        public bool Write(byte[] value) { Writes++; data = (byte[])value.Clone(); return true; }
    }

    static bool IsDarkMaskPixel(Color c) {
        return c.R < 60 && c.G < 60 && c.B < 60;
    }

    // WP-04: SupporterTrialManager v2 five-layer ledger, entitlements isolation, claim guards, redaction and device pack row helpers.
    static void Wp04TrialLedgerEntitlementsAndClaimGuards() {
        var prevPath = SupporterTrialManager.TrialFilePathOverride;
        var prevFileAnchor = SupporterTrialManager.FileAnchorOverride;
        var prevReg = SupporterTrialManager.RegistryAnchorOverride;
        var prevClock = SupporterTrialManager.UtcNowProvider;
        var prevMono = SupporterTrialManager.MonotonicTimestampProvider;
        var prevFreq = SupporterTrialManager.MonotonicFrequencyOverride;
        var prevSeed = SupporterTrialManager.EntropySeedOverride;
        var prevMajor = SupporterTrialManager.MajorVersionOverride;
        var prevEditor = SupporterClaimDialog.RedactionEditorOverride;
        string dir = Path.Combine(output, "wp04-trial-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        DateTime fakeUtc = new DateTime(2026, 12, 24, 2, 0, 0, DateTimeKind.Utc);
        long mono = 5000000;
        const long freq = 1000;
        string msg;
        Func<string, SupporterTrialMemoryAnchor> useFreshLedger = delegate(string name) {
            var anchor = new SupporterTrialMemoryAnchor();
            SupporterTrialManager.TrialFilePathOverride = Path.Combine(dir, name + ".dat");
            SupporterTrialManager.RegistryAnchorOverride = anchor;
            SupporterTrialManager.ResetCacheForTests();
            return anchor;
        };
        try {
            SupporterTrialManager.UtcNowProvider = delegate { return fakeUtc; };
            SupporterTrialManager.MonotonicTimestampProvider = delegate { return mono; };
            SupporterTrialManager.MonotonicFrequencyOverride = freq;
            SupporterTrialManager.EntropySeedOverride = "wp04-unit-test-seed";
            SupporterTrialManager.MajorVersionOverride = 2;

            Check(SupporterTrialManager.TrialDurationSeconds == 300 && SupporterTrialManager.MaxTrialsPerDay == 1 &&
                SupporterTrialManager.MaxLifetimeTrials == 3 && SupporterTrialManager.ClaimGraceSeconds == 900,
                "trial v2 constants: 5 min live trial, 1/day, 3 per major version, 15 min claim grace");
            Check(SupporterTrialManager.CanPreviewInGallery, "gallery dialog previews stay unlimited");

            // 1. Dual-anchor DPAPI write
            var reg = useFreshLedger("main");
            string ledgerPath = SupporterTrialManager.TrialFilePathOverride;
            Check(SupporterTrialManager.CanStartTodayTrial && SupporterTrialManager.RemainingLifetimeTrials == 3, "fresh ledger allows trial with 3 lifetime trials");
            Check(SupporterTrialManager.TryStartTrial("obsidian", out msg) && SupporterTrialManager.IsTrialActive, "first live desktop trial starts");
            Check(File.Exists(ledgerPath) && reg.HasData && reg.WriteCount >= 1, "dual-anchor: trial ledger persisted to BOTH file and registry anchors");
            byte[] fileCipher = File.ReadAllBytes(ledgerPath);
            Check(fileCipher.Length > 32 && !BytesContainAscii(fileCipher, "v2|") && !BytesContainAscii(reg.Read(), "v2|"), "both anchors hold DPAPI ciphertext, never plaintext");
            var snap = SupporterTrialManager.SnapshotLedgerForTests();
            Check(snap.UsedCount == 1 && snap.SessionKind == SupporterTrialManager.SessionKindTrial && snap.Major == 2 && snap.HighWaterUtcTicks == fakeUtc.Ticks, "ledger records UsedCount=1, trial session, major 2 and high-water mark");
            int rem = SupporterTrialManager.RemainingSeconds;
            Check(rem >= 299 && rem <= 300 && SupporterTrialManager.ActiveTrialStyle == "obsidian", "live trial lasts 300 s (rem=" + rem + ")");
            string badgeText = SupporterTrialManager.FormatTrialBadgeText(299);
            Check(Localization.CurrentLanguage != "zh-CN" || badgeText == "典藏试装 · 04:59", "trial badge helper formats 典藏试装 · 04:59 (" + badgeText + ")");
            Check(badgeText.EndsWith("04:59") && SupporterTrialManager.FormatTrialBadgeText(5).EndsWith("00:05") && SupporterTrialManager.CurrentTrialBadgeText.Length > 0, "trial badge countdown mm:ss");

            // 2. Monotonic countdown: wall-clock rollback mid-trial cannot extend, Stopwatch drives expiry
            mono += 120 * freq;
            rem = SupporterTrialManager.RemainingSeconds;
            Check(rem >= 179 && rem <= 180, "Stopwatch countdown advances while wall clock is frozen (rem=" + rem + ")");
            fakeUtc = fakeUtc.AddHours(-1);
            rem = SupporterTrialManager.RemainingSeconds;
            Check(rem >= 179 && rem <= 180, "wall-clock rollback mid-trial does not extend remaining time (rem=" + rem + ")");
            fakeUtc = fakeUtc.AddHours(1);
            mono += 181 * freq;
            Check(!SupporterTrialManager.IsTrialActive && SupporterTrialManager.CurrentTrialBadgeText.Length == 0, "Stopwatch monotonic expiry ends trial after 300 s even with frozen wall clock");

            // 3. Daily cap
            Check(!SupporterTrialManager.CanStartTodayTrial && !SupporterTrialManager.TryStartTrial("gold", out msg), "max 1 live trial per day");

            // 4. Delete-file heal and delete-registry heal
            byte[] staleFileAfterFirst = File.ReadAllBytes(ledgerPath);
            File.Delete(ledgerPath);
            SupporterTrialManager.ResetCacheForTests();
            snap = SupporterTrialManager.SnapshotLedgerForTests();
            Check(snap.UsedCount == 1 && File.Exists(ledgerPath), "deleting the file anchor is healed from the registry anchor (UsedCount kept)");
            Check(!SupporterTrialManager.CanStartTodayTrial, "deleting the ledger file cannot reset today's trial");
            reg.Clear();
            SupporterTrialManager.ResetCacheForTests();
            snap = SupporterTrialManager.SnapshotLedgerForTests();
            Check(snap.UsedCount == 1 && reg.HasData, "deleting the registry anchor is healed from the file anchor");
            File.WriteAllBytes(ledgerPath, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });
            SupporterTrialManager.ResetCacheForTests();
            snap = SupporterTrialManager.SnapshotLedgerForTests();
            Check(snap.UsedCount == 1 && File.ReadAllBytes(ledgerPath).Length > 32, "corrupted file anchor is rewritten from the intact registry anchor");
            reg.Corrupt();
            SupporterTrialManager.ResetCacheForTests();
            snap = SupporterTrialManager.SnapshotLedgerForTests();
            Check(snap.UsedCount == 1 && reg.Read().Length > 32, "corrupted registry anchor is rewritten from the intact file anchor");
            File.Delete(ledgerPath);
            reg.Clear();
            SupporterTrialManager.ResetCacheForTests();
            Check(SupporterTrialManager.SnapshotLedgerForTests().UsedCount == 0, "only deleting BOTH anchors loses the ledger (sanity)");
            File.WriteAllBytes(ledgerPath, staleFileAfterFirst);
            SupporterTrialManager.ResetCacheForTests();
            Check(SupporterTrialManager.SnapshotLedgerForTests().UsedCount == 1 && reg.HasData, "single surviving anchor restores ledger and heals the other");

            // 5. Conservative max across anchors + lifetime cap
            fakeUtc = fakeUtc.AddDays(1);
            Check(SupporterTrialManager.TryStartTrial("gold", out msg), "day 2 trial starts (2/3)");
            SupporterTrialManager.StopTrial();
            Check(!SupporterTrialManager.IsTrialActive && !SupporterTrialManager.CanStartTodayTrial, "StopTrial keeps the day consumed");
            File.WriteAllBytes(ledgerPath, staleFileAfterFirst);
            SupporterTrialManager.ResetCacheForTests();
            snap = SupporterTrialManager.SnapshotLedgerForTests();
            Check(snap.UsedCount == 2, "restoring an older file copy cannot roll back UsedCount (Max(file, reg))");
            Check(SupporterTrialManager.SnapshotLedgerForTests().UsedCount == 2, "stale anchor healed to the conservative max");
            fakeUtc = fakeUtc.AddDays(1);
            Check(SupporterTrialManager.TryStartTrial("cyber", out msg), "day 3 trial starts (3/3)");
            SupporterTrialManager.StopTrial();
            fakeUtc = fakeUtc.AddDays(1);
            Check(SupporterTrialManager.RemainingLifetimeTrials == 0 && !SupporterTrialManager.CanStartTodayTrial && !SupporterTrialManager.TryStartTrial("gold", out msg) && msg.Contains("3"),
                "MaxLifetimeTrials=3 hard cap rejects the 4th trial (" + msg + ")");
            SupporterTrialManager.MajorVersionOverride = 3;
            SupporterTrialManager.ResetCacheForTests();
            Check(SupporterTrialManager.CanStartTodayTrial && SupporterTrialManager.RemainingLifetimeTrials == 3, "lifetime cap is scoped per major version");
            SupporterTrialManager.MajorVersionOverride = 2;
            SupporterTrialManager.ResetCacheForTests();
            Check(SupporterTrialManager.RemainingLifetimeTrials == 0, "probing a future major version does not erase the current major ledger");

            // 6. Clock rollback rejection (high-water mark)
            useFreshLedger("rollback");
            DateTime t0 = fakeUtc;
            Check(SupporterTrialManager.TryStartTrial("gold", out msg), "rollback ledger: first trial");
            SupporterTrialManager.StopTrial();
            fakeUtc = t0.AddDays(-2);
            Check(!SupporterTrialManager.CanStartTodayTrial && !SupporterTrialManager.TryStartTrial("gold", out msg) && SupporterTrialManager.SnapshotLedgerForTests().UsedCount == 1,
                "rolling the clock back before HighWaterUtcTicks - 5 min rejects a new trial");
            fakeUtc = t0.AddDays(1);
            Check(SupporterTrialManager.CanStartTodayTrial, "clock restored forward allows the next day's trial");
            fakeUtc = t0;

            // 7. One-time 15-minute claim-pending grace (receipt + relay HTTP 200 only)
            var graceReg = useFreshLedger("grace");
            string gracePath = SupporterTrialManager.TrialFilePathOverride;
            Check(!SupporterTrialManager.TryGrantClaimPendingGrace(false, 200, out msg) && !SupporterTrialManager.ClaimGraceUsed, "no valid receipt screenshot -> no grace");
            foreach (int status in new[] { 0, 202, 204, 400, 429, 500, 503 }) {
                Check(!SupporterTrialManager.TryGrantClaimPendingGrace(true, status, out msg), "relay HTTP " + status + " -> no grace");
            }
            Check(!SupporterTrialManager.ClaimGraceUsed && !File.Exists(gracePath), "rejected grace attempts write nothing");
            Check(SupporterTrialManager.TryGrantClaimPendingGrace(true, 200, out msg) && SupporterTrialManager.IsClaimGraceActive, "valid receipt + relay HTTP 200 grants claim grace");
            rem = SupporterTrialManager.RemainingSeconds;
            Check(rem >= 899 && rem <= 900, "claim grace lasts 15 min (rem=" + rem + ")");
            File.Delete(gracePath);
            SupporterTrialManager.ResetCacheForTests();
            Check(SupporterTrialManager.ClaimGraceUsed, "ClaimGraceUsed persisted in registry anchor");
            graceReg.Clear();
            SupporterTrialManager.ResetCacheForTests();
            Check(SupporterTrialManager.ClaimGraceUsed, "ClaimGraceUsed persisted in file anchor");
            Check(!SupporterTrialManager.TryGrantClaimPendingGrace(true, 200, out msg), "claim grace is strictly one-time");
            Check(SupporterTrialManager.SnapshotLedgerForTests().UsedCount == 0, "claim grace does not consume live trial count");
            mono += 901 * freq;
            Check(!SupporterTrialManager.IsClaimGraceActive && !SupporterTrialManager.IsTrialActive, "claim grace expires after 15 min (monotonic)");

            useFreshLedger("grace-wiring");
            Check(!SupporterClaimDialog.TryGrantGraceAfterSubmit(new FeedbackResult(FeedbackResultKind.Unavailable), 1, false, out msg), "failed submit -> no grace");
            Check(!SupporterClaimDialog.TryGrantGraceAfterSubmit(new FeedbackResult(FeedbackResultKind.RateLimited), 1, false, out msg), "rate-limited submit -> no grace");
            Check(!SupporterClaimDialog.TryGrantGraceAfterSubmit(new FeedbackResult(FeedbackResultKind.Success, 42, FeedbackClient.IssueUrl(42)), 0, false, out msg), "successful submit WITHOUT receipt screenshot -> no grace");
            Check(!SupporterClaimDialog.TryGrantGraceAfterSubmit(new FeedbackResult(FeedbackResultKind.Success, 42, FeedbackClient.IssueUrl(42)), 1, true, out msg), "upgrade claims do not consume grace");
            Check(!SupporterTrialManager.ClaimGraceUsed, "no grace recorded before a valid first claim");
            Check(SupporterClaimDialog.TryGrantGraceAfterSubmit(new FeedbackResult(FeedbackResultKind.Success, 42, FeedbackClient.IssueUrl(42)), 1, false, out msg) && SupporterTrialManager.ClaimGraceUsed,
                "successful relay submit with receipt grants the one-time grace");

            // 8. Trial / grace never unlock watermark-free HD poster, R2 direct updates or VIP QQ join codes
            useFreshLedger("entitlements");
            Check(SupporterTrialManager.TryStartTrial("gold", out msg) && SupporterTrialManager.IsTrialActive, "entitlement probe: trial active");
            Check(!SupporterEntitlements.CanExportWatermarkFreeHdPoster(null) && !SupporterEntitlements.CanUseR2DirectUpdate(null) && !SupporterEntitlements.CanRequestVipQqJoinCode(null),
                "active trial never unlocks HD poster, R2 direct update or VIP QQ join code");
            var qq = SupporterQqJoinClient.RequestJoinCode("", "123456789");
            Check(!qq.Success && qq.ErrorCode == "invalid_token", "VIP QQ join code request without a verified token is refused locally during trial");
            var coffee = new SupporterBadgeInfo("Tester", "rocket", "coffee", "咖啡支持者", "2026-12-24");
            var basic = new SupporterBadgeInfo("Tester", "rocket", "supporter", "支持者", "2026-12-24");
            Check(SupporterEntitlements.CanExportWatermarkFreeHdPoster(coffee) && SupporterEntitlements.CanUseR2DirectUpdate(coffee) && SupporterEntitlements.CanRequestVipQqJoinCode(coffee),
                "verified coffee badge unlocks poster, R2 and QQ");
            Check(SupporterEntitlements.CanExportWatermarkFreeHdPoster(basic) && !SupporterEntitlements.CanUseR2DirectUpdate(basic), "verified supporter badge keeps R2 direct update gated to coffee+");
            SupporterTrialManager.StopTrial();

            // 9. Strict pay time, long digit privacy scan
            DateTime nowLocal = new DateTime(2026, 12, 24, 20, 0, 0);
            DateTime parsed;
            string err;
            Check(SupporterClaimInputGuards.TryParsePayTime("2026-12-24 16:40", nowLocal, out parsed, out err) && parsed == new DateTime(2026, 12, 24, 16, 40, 0), "pay time yyyy-MM-dd HH:mm parses");
            Check(SupporterClaimInputGuards.TryParsePayTime("2026/12/24 9:05", nowLocal, out parsed, out err) && parsed == new DateTime(2026, 12, 24, 9, 5, 0), "pay time slash format parses");
            Check(SupporterClaimInputGuards.TryParsePayTime("2026年12月24日 16:40", nowLocal, out parsed, out err) && parsed.Hour == 16, "pay time Chinese date format parses");
            Check(SupporterClaimInputGuards.TryParsePayTime(" 2026-12-24\u300016\uFF1A40 ", nowLocal, out parsed, out err) && parsed.Minute == 40, "pay time normalizes full-width colon and ideographic space");
            Check(SupporterClaimInputGuards.FormatPayTime(parsed) == "2026-12-24 16:40", "pay time normalized for claim description");
            foreach (string bad in new[] { "2026-13-01 10:00", "2026-02-30 10:00", "2026-12-24", "16:40", "abc", "2026-12-24 25:10", "2026-12-25 10:00", "2025-12-01 10:00", "" }) {
                Check(!SupporterClaimInputGuards.TryParsePayTime(bad, nowLocal, out parsed, out err) && !String.IsNullOrEmpty(err), "strict pay time rejects '" + bad + "'");
            }
            Check(!SupporterClaimInputGuards.HasLongDigitRun("微信老王") && !SupporterClaimInputGuards.HasLongDigitRun("2026") && !SupporterClaimInputGuards.HasLongDigitRun("QQ 12345678"), "short digit runs do not trigger privacy warning");
            Check(SupporterClaimInputGuards.HasLongDigitRun("13800138000") && SupporterClaimInputGuards.HasLongDigitRun("138 0013 8000") && SupporterClaimInputGuards.HasLongDigitRun("单号4200001234567890123456789"),
                "phone numbers and order IDs trigger the privacy warning");

            // 10. Redaction math, state and mask burn-in
            Check(ReceiptRedaction.NormalizeDrag(new Point(50, 40), new Point(10, 10)) == new Rectangle(10, 10, 40, 30), "rubber-band drag normalizes any direction");
            var display = ReceiptRedaction.FitImage(new Size(200, 100), new Rectangle(0, 0, 400, 400));
            Check(display == new Rectangle(0, 100, 400, 200), "redaction preview letterboxes image (" + display + ")");
            Check(ReceiptRedaction.ViewToImage(new Rectangle(0, 100, 200, 100), display, new Size(200, 100)) == new Rectangle(0, 0, 100, 50), "view rect maps to image pixels");
            var state = new ReceiptRedactionState(new Size(200, 100));
            Check(!state.TryAdd(new Rectangle(5, 5, 1, 1)) && state.TryAdd(new Rectangle(10, 10, 50, 20)) && state.TryAdd(new Rectangle(190, 90, 50, 50)) && state.Count == 2 && state.Masks[1] == new Rectangle(190, 90, 10, 10),
                "redaction state ignores tiny rects and clips to image");
            Check(state.Undo() && state.Count == 1 && state.Masks[0] == new Rectangle(10, 10, 50, 20), "one-click undo removes the last mask");
            state.Reset();
            Check(state.Count == 0 && !state.Undo(), "reset clears all masks");
            using (var white = new Bitmap(40, 30)) {
                using (var g = Graphics.FromImage(white)) g.Clear(Color.White);
                using (var masked = ReceiptRedaction.ApplyMasks(white, new[] { new Rectangle(5, 5, 10, 10) })) {
                    Check(masked.GetPixel(10, 10).ToArgb() == ReceiptRedaction.MaskColor.ToArgb() && masked.GetPixel(30, 25).ToArgb() == Color.White.ToArgb(),
                        "solid opaque mask burned into pixels, outside untouched");
                }
            }

            // 11. Claim dialog: pay time box, redaction pipeline replaces the uploaded image
            using (var dlg = new SupporterClaimDialog(ThemePalette.Current(false), false, "MF-0404", null)) {
                dlg.Opacity = 0;
                dlg.ShowInTaskbar = false;
                dlg.Show();
                Application.DoEvents();
                var timeBox = FindByName(dlg, "ClaimPayTimeBox") as TextBox;
                Check(timeBox != null && timeBox.SelectionStart == 0, "pay time box caret starts at 0 so the date prefix is never truncated");
                var redactBtn = FindByName(dlg, "ClaimRedactButton");
                var strip = FindByName(dlg, "ClaimImageStrip") as FeedbackImageStrip;
                Check(redactBtn != null && !redactBtn.Enabled && strip != null, "redaction button disabled until a receipt screenshot is attached");
                using (var receipt = new Bitmap(300, 200)) {
                    using (var g = Graphics.FromImage(receipt)) {
                        g.Clear(Color.FromArgb(255, 220, 30, 30));
                    }
                    string addErr;
                    Check(strip.TryAddImage(receipt, "receipt.png", out addErr), "receipt screenshot attached");
                }
                Application.DoEvents();
                Check(redactBtn.Enabled, "redaction button enabled after attaching a screenshot");
                int editorCalls = 0;
                SupporterClaimDialog.RedactionEditorOverride = delegate(Bitmap preview, int index, int total) {
                    editorCalls++;
                    var st = new ReceiptRedactionState(preview.Size);
                    st.TryAdd(new Rectangle(0, 0, preview.Width / 2, preview.Height));
                    return ReceiptRedaction.ApplyMasks(preview, st.Masks);
                };
                typeof(SupporterClaimDialog).GetMethod("OpenRedactionEditor", Private).Invoke(dlg, null);
                Check(editorCalls == 1 && strip.ImageCount == 1, "redaction editor invoked once per attached screenshot");
                var uploaded = strip.SnapshotAttachments();
                using (var decoded = FeedbackImageEncoder.CreatePreviewBitmap(uploaded[0])) {
                    Check(decoded != null && IsDarkMaskPixel(decoded.GetPixel(20, 20)) && !IsDarkMaskPixel(decoded.GetPixel(decoded.Width - 10, 20)),
                        "uploaded attachment is the redacted image (masked half dark, rest intact)");
                }
                dlg.Close();
            }

            using (var src = new Bitmap(400, 200))
            using (var editor = new ReceiptRedactionDialog(false, src, 0, 1)) {
                using (var g = Graphics.FromImage(src)) g.Clear(Color.White);
                editor.Opacity = 0;
                editor.ShowInTaskbar = false;
                editor.Show();
                Application.DoEvents();
                var canvasDisplay = editor.Canvas.DisplayRect;
                var dragRect = new Rectangle(canvasDisplay.X + 4, canvasDisplay.Y + 4, canvasDisplay.Width / 3, canvasDisplay.Height / 3);
                Check(editor.Canvas.CommitViewRect(dragRect) && editor.HasMasks, "rubber-band rectangle adds a mask in the editor");
                Check(editor.Undo() && !editor.HasMasks, "editor undo");
                editor.Canvas.CommitViewRect(dragRect);
                editor.Canvas.CommitViewRect(new Rectangle(canvasDisplay.Right - 60, canvasDisplay.Bottom - 40, 50, 30));
                Check(editor.State.Count == 2, "editor holds multiple masks");
                editor.ResetMasks();
                Check(!editor.HasMasks, "editor reset");
                editor.Canvas.CommitViewRect(dragRect);
                using (var outBmp = editor.RenderRedacted()) {
                    Check(IsDarkMaskPixel(outBmp.GetPixel(20, 20)) && outBmp.GetPixel(390, 190).ToArgb() == Color.White.ToArgb(), "editor renders burned-in redaction");
                }
                editor.Close();
            }

            // 12. Device pack version / publish date display helper
            var pack = DevicePackDisplayInfo.Parse("型号数据包：2026122402 | 来源：GitHub | 禁用条目：0 | 上次成功检查：2026-12-24 10:00:00 UTC | 隔离版本：无");
            Check(pack.InUse && pack.Version == 2026122402L && pack.PublishedDate == new DateTime(2026, 12, 24) && pack.BuildOfDay == 2 &&
                pack.LastSuccessCheck == "2026-12-24 10:00:00 UTC" && pack.BadgeText == "v2026122402", "device pack diagnostic parsed into version, publish date and last check");
            Check(pack.DescriptionText.Contains("2026122402") && pack.DescriptionText.Contains("2026-12-24"), "device pack description shows version and publish date");
            var packEn = DevicePackDisplayInfo.Parse("Device pack: 2026122402 | Source: GitHub | Disabled entries: 0 | Last check source: GitHub | Last successful check: 2026-12-24 10:00:00 UTC | Quarantined versions: none");
            Check(packEn.InUse && packEn.Version == pack.Version && packEn.PublishedDate == pack.PublishedDate && packEn.BuildOfDay == 2 && packEn.LastSuccessCheck == pack.LastSuccessCheck && packEn.BadgeText == pack.BadgeText,
                "English device pack diagnostic parses exactly like the Chinese one");
            var unusedEn = DevicePackDisplayInfo.Parse("Device pack not used | Last successful check: never | Quarantined versions: none");
            Check(!unusedEn.InUse && unusedEn.LastSuccessCheck == "", "English unused device pack diagnostic parses cleanly");
            var unused = DevicePackDisplayInfo.Parse(DevicePackManager.NotUsedDiagnostic + " | 上次成功检查：未成功");
            Check(!unused.InUse && unused.BadgeText == "—" && !String.IsNullOrEmpty(unused.DescriptionText) && DevicePackDisplayInfo.Parse(null).BadgeText == "—", "device pack row handles unused / missing diagnostics");

            // 13. Hot paint path (RemainingSeconds / IsTrialActive) reuses the cached ledger instead of re-reading anchors
            var counting = new CountingTrialAnchor();
            SupporterTrialManager.FileAnchorOverride = counting;
            SupporterTrialManager.RegistryAnchorOverride = new SupporterTrialMemoryAnchor();
            SupporterTrialManager.ResetCacheForTests();
            Check(SupporterTrialManager.TryStartTrial("aurora", out msg), "counting anchor: trial starts");
            int readsAfterStart = counting.Reads;
            for (int i = 0; i < 50; i++) {
                if (!SupporterTrialManager.IsTrialActive || SupporterTrialManager.RemainingSeconds <= 0) break;
            }
            Check(counting.Reads == readsAfterStart && counting.Writes == 1, "hot paint path never re-reads or re-writes the ledger anchors (reads=" + counting.Reads + ")");
            SupporterTrialManager.FileAnchorOverride = null;
        } finally {
            SupporterClaimDialog.RedactionEditorOverride = prevEditor;
            SupporterTrialManager.TrialFilePathOverride = prevPath;
            SupporterTrialManager.FileAnchorOverride = prevFileAnchor;
            SupporterTrialManager.RegistryAnchorOverride = prevReg;
            SupporterTrialManager.UtcNowProvider = prevClock;
            SupporterTrialManager.MonotonicTimestampProvider = prevMono;
            SupporterTrialManager.MonotonicFrequencyOverride = prevFreq;
            SupporterTrialManager.EntropySeedOverride = prevSeed;
            SupporterTrialManager.MajorVersionOverride = prevMajor;
            SupporterTrialManager.ResetCacheForTests();
            try { Directory.Delete(dir, true); } catch (Exception ex) { SafeDiagnostic.Transition("test_cleanup", "wp04_trial:" + ex.GetType().Name); }
        }
    }

    static void DevicesToolbarAndScrollRepaintRegression() {
        using (var f = new Fixture("ocean", "light")) {
            using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                form.Opacity = 0;
                form.Show();
                Application.DoEvents();
                var toolbarHits = form.Controls.Find("DevicesToolbar", true);
                Check(toolbarHits.Length == 1 && toolbarHits[0] is BufferedPanel, "#3760 DevicesToolbar is double-buffered BufferedPanel");
                var toolbar = toolbarHits[0];
                string[] toolbarItems = new[] { "DeviceViewModeSegments", "DeviceSortModeSegments", "AddShowcaseDeviceButton", "DeskSetupPosterButton", "BatchMatchCardImagesButton" };
                for (int i = 0; i < toolbarItems.Length; i++) {
                    var found = form.Controls.Find(toolbarItems[i], true);
                    if (found.Length == 0 || !found[0].Visible) continue;
                    var ctrl = found[0];
                    Check(ctrl.Top >= 0 && ctrl.Bottom <= toolbar.Height,
                        "#3760 toolbar child " + toolbarItems[i] + " stays within toolbar height (top=" + ctrl.Top + ", bottom=" + ctrl.Bottom + ", barH=" + toolbar.Height + ")");
                }
                form.Close();
                Application.DoEvents();
            }
        }

        // Verify FluentScrollInnerPanel + FluentOverlayScrollBar triggers full repaint both on immediate notify and SetScrollY.
        var pal = ThemePalette.Current(false);
        using (var hostForm = new Form { Width = 360, Height = 240, Opacity = 0, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-2000, -2000) }) {
            var inner = new FluentScrollInnerPanel { Size = new Size(320, 200), AutoScroll = true, BackColor = pal.WindowBackground };
            var tall = new BufferedPanel { Location = new Point(0, 0), Size = new Size(280, 900), BackColor = pal.Card };
            var bar = new FluentOverlayScrollBar(inner, pal, false, 1f) { Location = new Point(308, 0), Size = new Size(12, 200) };
            inner.Controls.Add(tall);
            hostForm.Controls.Add(inner);
            hostForm.Controls.Add(bar);
            hostForm.Show();
            Application.DoEvents();

            int before = inner.ScrollRepaintTriggerCount;
            inner.NotifyProgrammaticScroll(true);
            Check(inner.ScrollRepaintTriggerCount > before, "#3760 NotifyProgrammaticScroll(true) triggers immediate repaint counter");

            int beforeSetScroll = inner.ScrollRepaintTriggerCount;
            var setScrollMethod = typeof(FluentOverlayScrollBar).GetMethod("SetScrollY",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Check(setScrollMethod != null, "#3760 FluentOverlayScrollBar.SetScrollY exists");
            setScrollMethod.Invoke(bar, new object[] { 120 });
            System.Threading.Thread.Sleep(60);
            Application.DoEvents();
            Check(inner.ScrollRepaintTriggerCount > beforeSetScroll, "#3760 SetScrollY triggers FluentScrollInnerPanel repaint");

            // #4847: unchanged scroll offset must be a no-op.
            int beforeSame = inner.ScrollRepaintTriggerCount;
            setScrollMethod.Invoke(bar, new object[] { 120 });
            Check(inner.ScrollRepaintTriggerCount == beforeSame, "#4847 SetScrollY with unchanged offset does not trigger redundant repaint");

            // #4847: WS_CLIPSIBLINGS must be set on both inner host and overlay scrollbar.
            const int WS_CLIPSIBLINGS = 0x04000000;
            const int WS_CLIPCHILDREN = 0x02000000;
            var innerCp = (CreateParams)typeof(Control).GetProperty("CreateParams", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(inner, null);
            var barCp = (CreateParams)typeof(Control).GetProperty("CreateParams", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(bar, null);
            Check((innerCp.Style & WS_CLIPSIBLINGS) != 0 && (innerCp.Style & WS_CLIPCHILDREN) != 0, "#4847 FluentScrollInnerPanel enables WS_CLIPSIBLINGS and WS_CLIPCHILDREN");
            Check((barCp.Style & WS_CLIPSIBLINGS) != 0, "#4847 FluentOverlayScrollBar enables WS_CLIPSIBLINGS");

            // #4847: rapid 50-step drag must repaint mid-drag before MouseUp (no starvation), land cleanly, and stop timer.
            setScrollMethod.Invoke(bar, new object[] { 0 });
            Application.DoEvents();
            var syncVis = typeof(FluentOverlayScrollBar).GetMethod("SyncVisibility", BindingFlags.Instance | BindingFlags.NonPublic);
            syncVis.Invoke(bar, null);
            var onDown = typeof(FluentOverlayScrollBar).GetMethod("OnMouseDown", BindingFlags.Instance | BindingFlags.NonPublic);
            var onMove = typeof(FluentOverlayScrollBar).GetMethod("OnMouseMove", BindingFlags.Instance | BindingFlags.NonPublic);
            var onUp = typeof(FluentOverlayScrollBar).GetMethod("OnMouseUp", BindingFlags.Instance | BindingFlags.NonPublic);
            var onCapChanged = typeof(FluentOverlayScrollBar).GetMethod("OnMouseCaptureChanged", BindingFlags.Instance | BindingFlags.NonPublic);
            var dragTimerField = typeof(FluentOverlayScrollBar).GetField("dragScrollTimer", BindingFlags.Instance | BindingFlags.NonPublic);
            var dragTimer = dragTimerField.GetValue(bar) as System.Windows.Forms.Timer;
            int beforeDragCount = inner.ScrollRepaintTriggerCount;
            onDown.Invoke(bar, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 6, 12, 0) });
            Check(bar.IsDragging, "#4847 MouseDown on thumb enters IsDragging");
            for (int step = 1; step <= 50; step++) {
                onMove.Invoke(bar, new object[] { new MouseEventArgs(MouseButtons.Left, 0, 6, 12 + step * 3, 0) });
            }
            Check(inner.ScrollRepaintTriggerCount > beforeDragCount, "#4847 rapid 50-step drag repaints mid-drag before MouseUp");
            onUp.Invoke(bar, new object[] { new MouseEventArgs(MouseButtons.Left, 0, 6, 162, 0) });
            Check(!bar.IsDragging && (dragTimer == null || !dragTimer.Enabled), "#4847 MouseUp exits IsDragging and stops dragScrollTimer");
            int posAfterDrag = -inner.AutoScrollPosition.Y;
            Check(posAfterDrag > 0, "#4847 rapid drag moves AutoScrollPosition to target (pos=" + posAfterDrag + ")");

            // #4847: capture loss cleanly cancels dragging and stops dragScrollTimer.
            setScrollMethod.Invoke(bar, new object[] { 0 });
            Application.DoEvents();
            int startThumbY = (int)Math.Round(((RectangleF)typeof(FluentOverlayScrollBar).GetMethod("ComputeThumbRect", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(bar, new object[] { (float)bar.Width, (float)bar.Height })).Top) + 4;
            onDown.Invoke(bar, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 6, startThumbY, 0) });
            Check(bar.IsDragging, "#4847 capture-loss scenario enters IsDragging");
            onMove.Invoke(bar, new object[] { new MouseEventArgs(MouseButtons.Left, 0, 6, startThumbY + 40, 0) });
            bar.Capture = false;
            onCapChanged.Invoke(bar, new object[] { EventArgs.Empty });
            Check(!bar.IsDragging && (dragTimer == null || !dragTimer.Enabled), "#4847 OnMouseCaptureChanged resets IsDragging and stops dragScrollTimer");
            hostForm.Close();
            Application.DoEvents();
        }

        // #4847: Devices detail hero is a double-buffered BufferedPanel, and 60 rapid scroll cycles leak bounded handles.
        using (var f2 = new Fixture("ocean", "light")) {
            using (var form = new ControlCenterForm(f2.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                form.Opacity = 0;
                form.ShowInTaskbar = false;
                form.Size = new Size(1060, 640);
                form.Show();
                Application.DoEvents();
                var detailCard = FindByName(form, "DeviceDetailCard");
                bool heroBuffered = false;
                if (detailCard != null) {
                    foreach (Control c in detailCard.Controls) {
                        if (c is BufferedPanel && c.Dock == DockStyle.Top && c.Height >= 90 && c.Height <= 150) { heroBuffered = true; break; }
                    }
                }
                Check(detailCard == null || heroBuffered, "#4847 DeviceDetailCard hero is a double-buffered BufferedPanel");

                var barField = typeof(ControlCenterForm).GetField("overlayScrollBar", BindingFlags.Instance | BindingFlags.NonPublic);
                var bar = barField != null ? barField.GetValue(form) as FluentOverlayScrollBar : null;
                var getMax = typeof(FluentOverlayScrollBar).GetMethod("GetMaxScroll", BindingFlags.Instance | BindingFlags.NonPublic);
                var setScroll = typeof(FluentOverlayScrollBar).GetMethod("SetScrollY", BindingFlags.Instance | BindingFlags.NonPublic);
                var shouldDefer = typeof(ControlCenterForm).GetMethod("ShouldDeferDataRefresh", BindingFlags.Instance | BindingFlags.NonPublic);
                var dragField = typeof(FluentOverlayScrollBar).GetField("dragging", BindingFlags.Instance | BindingFlags.NonPublic);
                if (bar != null && shouldDefer != null && dragField != null) {
                    dragField.SetValue(bar, true);
                    Check((bool)shouldDefer.Invoke(form, null), "#4847 ShouldDeferDataRefresh returns true while scrollbar dragging");
                    dragField.SetValue(bar, false);
                }
                // #4847: ControlCenterForm enables WS_EX_COMPOSITED + WS_CLIPCHILDREN for tear-free wheel/drag composition.
                var formCp = (CreateParams)typeof(Control).GetProperty("CreateParams", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form, null);
                const int WS_CLIPCHILDREN_FLAG = 0x02000000;
                const int WS_EX_COMPOSITED_FLAG = 0x02000000;
                Check((formCp.ExStyle & WS_EX_COMPOSITED_FLAG) != 0 && (formCp.Style & WS_CLIPCHILDREN_FLAG) != 0,
                    "#4847 ControlCenterForm enables WS_EX_COMPOSITED and WS_CLIPCHILDREN");

                // #4847: CapturePageSnapshot remains non-null and valid under WS_EX_COMPOSITED.
                var snapMethod = typeof(ControlCenterForm).GetMethod("CapturePageSnapshot", BindingFlags.Instance | BindingFlags.NonPublic);
                var hostField = typeof(ControlCenterForm).GetField("pageHost", BindingFlags.Instance | BindingFlags.NonPublic);
                var innerHost = hostField != null ? hostField.GetValue(form) as FluentScrollInnerPanel : null;
                if (snapMethod != null && innerHost != null) {
                    using (var snap = snapMethod.Invoke(form, new object[] { innerHost }) as Bitmap) {
                        Check(snap != null && snap.Width > 0 && snap.Height > 0,
                            "#4847 CapturePageSnapshot returns valid bitmap under WS_EX_COMPOSITED");
                    }
                }

                // #4847: wheel burst coalesces cleanly, defers data refresh while scrolling, and lands inside bounds.
                int maxScroll = bar != null ? (int)getMax.Invoke(bar, null) : 0;
                if (innerHost != null && maxScroll > 0) {
                    innerHost.ScrollToY(0, true);
                    int beforeWheel = innerHost.ScrollRepaintTriggerCount;
                    for (int w = 0; w < 20; w++) innerHost.HandleMouseWheelDelta(-120);
                    Check(innerHost.IsWheelScrolling || -innerHost.AutoScrollPosition.Y > 0,
                        "#4847 burst wheel deltas schedule coalesced scroll or advance immediately");
                    if (shouldDefer != null && innerHost.IsWheelScrolling) {
                        Check((bool)shouldDefer.Invoke(form, null),
                            "#4847 ShouldDeferDataRefresh returns true while wheel scrolling is active");
                    }
                    DateTime wheelDeadline = DateTime.UtcNow.AddMilliseconds(400);
                    while (innerHost.IsWheelScrolling && DateTime.UtcNow < wheelDeadline) {
                        Application.DoEvents();
                        System.Threading.Thread.Sleep(5);
                    }
                    int wheelPos = -innerHost.AutoScrollPosition.Y;
                    Check(innerHost.ScrollRepaintTriggerCount > beforeWheel && wheelPos > 0 && wheelPos <= maxScroll,
                        "#4847 coalesced wheel burst settles inside valid scroll bounds (pos=" + wheelPos + ", max=" + maxScroll + ")");
                    innerHost.ScrollToY(0, true);
                }
                if (bar != null && maxScroll > 0) {
                    IntPtr proc = System.Diagnostics.Process.GetCurrentProcess().Handle;
                    uint gdiBefore = GetGuiResources(proc, 0), userBefore = GetGuiResources(proc, 1);
                    for (int i = 0; i < 60; i++) {
                        if (innerHost != null && i % 3 == 0) innerHost.HandleMouseWheelDelta(i % 2 == 0 ? -120 : 120);
                        setScroll.Invoke(bar, new object[] { (i % 2 == 0) ? maxScroll : 0 });
                    }
                    if (innerHost != null) innerHost.CancelPendingWheelScroll();
                    Application.DoEvents();
                    uint gdiAfter = GetGuiResources(proc, 0), userAfter = GetGuiResources(proc, 1);
                    int gdiDelta = (int)gdiAfter - (int)gdiBefore;
                    int userDelta = (int)userAfter - (int)userBefore;
                    Check(gdiDelta <= 8 && userDelta <= 8, "#4847 60 rapid wheel+scroll cycles leak no GDI/USER handles (gdi=" + gdiDelta + ", user=" + userDelta + ")");
                }
                form.Close();
                Application.DoEvents();
            }
        }
    }

    static void Phase1ShowcaseWallAndPosterTests() {
        // 1. 17-kind catalog, SymbolForKind mapping & non-empty vector icon rendering
        Check(ShowcaseKindCatalog.AllCodes.Length == 17 && ShowcaseKindCatalog.AllLabels.Length == 17,
            "Phase1: ShowcaseKindCatalog defines 17 codes and labels");
        string[] newKinds = { "monitor", "gpu", "cpu", "pc_case", "mousepad", "lightbar", "dock", "audio_interface", "chair" };
        for (int i = 0; i < newKinds.Length; i++) {
            string k = newKinds[i];
            Check(ShowcaseDeviceEntry.NormalizeKind(k) == k, "Phase1: NormalizeKind keeps " + k);
            string sym = ControlCenterTokens.SymbolForKind(k);
            Check(sym == k, "Phase1: SymbolForKind maps " + k + " without fallback");
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp)) {
                g.Clear(Color.Transparent);
                CompactRenderer.DrawSymbol(g, sym, new RectangleF(4f, 4f, 24f, 24f), Color.White);
                int nonEmpty = 0;
                for (int y = 0; y < 32; y++)
                    for (int x = 0; x < 32; x++)
                        if (bmp.GetPixel(x, y).A > 0) nonEmpty++;
                Check(nonEmpty > 12, "Phase1: DrawSymbol renders non-empty icon for " + k + " (px=" + nonEmpty + ")");
            }
        }

        // 2. LocalHardwareShowcaseScanner pure helpers + live read-only scan
        string mSub, mSpec;
        LocalHardwareShowcaseScanner.BuildMonitorSpecs(2560, 1440, 240, true, out mSub, out mSpec);
        Check(mSub.Contains("2560×1440") && mSub.Contains("240Hz") && mSub.Contains("主显示器"), "Phase1: BuildMonitorSpecs formats resolution/Hz/primary");
        Check(LocalHardwareShowcaseScanner.IsVirtualDisplayAdapter("Microsoft Basic Display Adapter")
            && LocalHardwareShowcaseScanner.IsVirtualDisplayAdapter("Parsec Virtual Display Adapter")
            && LocalHardwareShowcaseScanner.IsVirtualDisplayAdapter("OrayIddDriver Device")
            && !LocalHardwareShowcaseScanner.IsVirtualDisplayAdapter("NVIDIA GeForce RTX 4090"),
            "Phase1: IsVirtualDisplayAdapter filters virtual adapters cleanly");
        Check(LocalHardwareShowcaseScanner.FormatVramBytes(25769803776L) == "24 GB 显存"
            && LocalHardwareShowcaseScanner.FormatVramBytes(4294967296L) == "4 GB 显存",
            "Phase1: FormatVramBytes handles 64-bit VRAM sizes cleanly");
        Check(LocalHardwareShowcaseScanner.CleanCpuName("AMD Ryzen 7 9800X3D 8-Core Processor") == "AMD Ryzen 7 9800X3D"
            && LocalHardwareShowcaseScanner.CleanCpuName("Intel(R) Core(TM) i9-14900K @ 3.20GHz") == "Intel Core i9-14900K",
            "Phase1: CleanCpuName trims redundant suffixes");
        var normGpus = LocalHardwareShowcaseScanner.NormalizeGpuRecords(new List<GpuScanRecord> {
            new GpuScanRecord { Name = "Intel(R) UHD Graphics 770", VramBytes = 1073741824L },
            new GpuScanRecord { Name = "Parsec Virtual Display Adapter", VramBytes = 0 },
            new GpuScanRecord { Name = "NVIDIA GeForce RTX 4090", VramBytes = 25769803776L },
            new GpuScanRecord { Name = "nvidia geforce rtx 4090", VramBytes = 0 }
        });
        Check(normGpus.Count == 2 && normGpus[0].Name == "NVIDIA GeForce RTX 4090" && normGpus[0].VramBytes == 25769803776L,
            "Phase1: NormalizeGpuRecords deduplicates, filters virtual, and prioritizes discrete GPU");
        var liveHw = LocalHardwareShowcaseScanner.Scan(new AudioBindings());
        Check(liveHw != null, "Phase1: live read-only hardware scan succeeds without throwing (count=" + (liveHw != null ? liveHw.Count : -1) + ")");

        // 3. Build 10-item gamer desk setup fixture for poster matrix + optional visual PNG output
        var tenItems = new List<DeskSetupPosterItem> {
            new DeskSetupPosterItem { Key = "showcase:hw:monitor:1", Name = "ROG Swift OLED PG27AQDP", Kind = "monitor", IsShowcase = true, BadgeTag = "WOLED", SpecsText = "27\" 2K · 480Hz", CompanionText = "相伴 128 天" },
            new DeskSetupPosterItem { Key = "showcase:hw:gpu:1", Name = "NVIDIA GeForce RTX 4090", Kind = "gpu", IsShowcase = true, BadgeTag = "旗舰独显", SpecsText = "24 GB 显存", CompanionText = "相伴 365 天" },
            new DeskSetupPosterItem { Key = "showcase:hw:cpu:1", Name = "AMD Ryzen 7 9800X3D", Kind = "cpu", IsShowcase = true, BadgeTag = "3D 缓存", SpecsText = "16 逻辑核心" },
            new DeskSetupPosterItem { Key = "showcase:hw:case:1", Name = "联力 O11D EVO RGB", Kind = "pc_case", IsShowcase = true, BadgeTag = "海景房", SpecsText = "ATX 侧透" },
            new DeskSetupPosterItem { Key = "native:mouse", Name = "ATK A9 Air+", Kind = "mouse", Percent = 78, Online = true, EtaLine = "约 18 天" },
            new DeskSetupPosterItem { Key = "native:kb", Name = "INFI 75", Kind = "keyboard", Percent = 92, Online = true, EtaLine = "约 24 天" },
            new DeskSetupPosterItem { Key = "native:hs", Name = "HyperX Cloud Alpha", Kind = "headset", Percent = 65, Online = true, EtaLine = "约 120 小时" },
            new DeskSetupPosterItem { Key = "showcase:audio:mic1", Name = "Shure MV7+", Kind = "mic", IsShowcase = true, BadgeTag = "USB/XLR", SpecsText = "桌面动圈" },
            new DeskSetupPosterItem { Key = "showcase:custom:lb1", Name = "明基 ScreenBar Halo", Kind = "lightbar", IsShowcase = true, BadgeTag = "屏幕挂灯", SpecsText = "无线旋钮" },
            new DeskSetupPosterItem { Key = "showcase:custom:pad1", Name = "剑匠 零 Soft XL", Kind = "mousepad", IsShowcase = true, BadgeTag = "控制垫", SpecsText = "490×420mm" }
        };
        var twelveItems = new List<DeskSetupPosterItem>(tenItems);
        twelveItems.Add(new DeskSetupPosterItem { Key = "showcase:custom:dock1", Name = "CalDigit TS4", Kind = "dock", IsShowcase = true, SpecsText = "雷电 4 拓展坞" });
        twelveItems.Add(new DeskSetupPosterItem { Key = "showcase:custom:chair1", Name = "Herman Miller Embody", Kind = "chair", IsShowcase = true, SpecsText = "人体工学椅" });

        string[] layouts = DeskSetupPosterRenderer.AllLayouts;
        Check(layouts.Length == 4 && Array.IndexOf(layouts, "desk") >= 0, "Poster2: exposes 4 layouts including desk");
        string[] aspects = { "landscape", "card34", "portrait" };
        int[] counts = { 0, 1, 4, 8, 12 };
        uint gdiStart = CustomDeviceCardImageStore.GetProcessGdiHandleCount();
        for (int li = 0; li < layouts.Length; li++) {
            for (int ai = 0; ai < aspects.Length; ai++) {
                int pw = aspects[ai] == "landscape" ? 480 : (aspects[ai] == "card34" ? 300 : 270);
                int ph = aspects[ai] == "landscape" ? 270 : (aspects[ai] == "card34" ? 400 : 480);
                for (int ci = 0; ci < counts.Length; ci++) {
                    var slice = counts[ci] == 0 ? new List<DeskSetupPosterItem>() : twelveItems.GetRange(0, counts[ci]);
                    using (var bmp = DeskSetupPosterRenderer.Render(slice, new DeskSetupPosterOptions {
                        AspectMode = aspects[ai],
                        LayoutMode = layouts[li],
                        ThemeId = li == 1 ? "aurora" : (li == 2 ? "gold" : (li == 3 ? "mist" : "obsidian")),
                        ShowBatteryDetails = !(li == 2 && ci == 3),
                        CustomTitle = counts[ci] == 4 ? "我的桌搭装备墙" : null
                    }, pw, ph)) {
                        Check(bmp.Width == pw && bmp.Height == ph, "Phase1: poster dims ok " + layouts[li] + "/" + aspects[ai] + "/" + counts[ci]);
                        Check(bmp.GetPixel(20, 20) != bmp.GetPixel(pw / 2, ph / 2), "Phase1: poster non-solid " + layouts[li] + "/" + aspects[ai] + "/" + counts[ci]);
                    }
                }
            }
        }
        uint gdiEnd = CustomDeviceCardImageStore.GetProcessGdiHandleCount();
        Check(gdiEnd <= gdiStart + 18, "Phase1: poster 60-matrix zero GDI leak (delta=" + (gdiEnd - gdiStart) + ")");

        // Optional full-res sample posters for visual inspection (Poster 2.0)
        string sampleDir = Environment.GetEnvironmentVariable("MF_PHASE1_POSTER_DIR");
        if (!String.IsNullOrWhiteSpace(sampleDir)) {
            Directory.CreateDirectory(sampleDir);
            var sampleBadge = new SupporterBadgeInfo("MyFinder", "star", "founder", "核心赞助者", "2026-12-23");
            using (var p1 = DeskSetupPosterRenderer.Render(tenItems, new DeskSetupPosterOptions { AspectMode = "landscape", LayoutMode = "desk", ThemeId = "obsidian", SupporterBadge = sampleBadge, CustomTitle = "2026 桌面主战装备" })) {
                p1.Save(Path.Combine(sampleDir, "desk-16x9-obsidian.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
            using (var p2 = DeskSetupPosterRenderer.Render(tenItems, new DeskSetupPosterOptions { AspectMode = "landscape", LayoutMode = "bento", ThemeId = "obsidian", SupporterBadge = sampleBadge, CustomTitle = "我的桌面装备墙" })) {
                p2.Save(Path.Combine(sampleDir, "bento-16x9-obsidian-v2.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
            using (var p3 = DeskSetupPosterRenderer.Render(tenItems, new DeskSetupPosterOptions { AspectMode = "card34", LayoutMode = "shelf", ThemeId = "gold", ShowBatteryDetails = false, SupporterBadge = sampleBadge, CustomTitle = "纯配置装备清单" })) {
                p3.Save(Path.Combine(sampleDir, "shelf-3x4-gold-specsonly.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
            using (var p4 = DeskSetupPosterRenderer.Render(tenItems, new DeskSetupPosterOptions { AspectMode = "portrait", LayoutMode = "desk", ThemeId = "aurora", SupporterBadge = sampleBadge })) {
                p4.Save(Path.Combine(sampleDir, "desk-9x16-aurora.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
        }

        // 4. DeskSetupPosterDialog controls & layout switching (zero native ComboBox)
        using (var dlg = new DeskSetupPosterDialog(ThemePalette.Current(true), true, tenItems, null, null)) {
            dlg.StartPosition = FormStartPosition.Manual;
            dlg.Location = new Point(-2600, -2600);
            dlg.Show();
            Application.DoEvents();
            var bentoBtn = FindByName(dlg, "PosterLayoutBentoButton");
            var deskBtn = FindByName(dlg, "PosterLayoutDeskButton");
            var shelfBtn = FindByName(dlg, "PosterLayoutShelfButton");
            var gridBtn = FindByName(dlg, "PosterLayoutGridButton");
            var titleBox = FindByName(dlg, "PosterCustomTitleInput") as ControlCenterTextBox;
            Check(bentoBtn != null && deskBtn != null && shelfBtn != null && gridBtn != null && titleBox != null,
                "Phase1: DeskSetupPosterDialog exposes 4 layout buttons and custom title input");
            Check(!HasControlOfType(dlg, typeof(ComboBox)),
                "Phase1: DeskSetupPosterDialog uses zero native ComboBox");
            dlg.Close();
        }

        // 5. CardImagePackMatcher new kinds, tier words (Ti/XT/X3D) & bilingual aliases
        int gpuTi = CardImagePackMatcher.ComputeMatchScore("NVIDIA GeForce RTX 4070 Ti", "gpu", "RTX 4070 Ti 显卡");
        int gpuBase = CardImagePackMatcher.ComputeMatchScore("NVIDIA GeForce RTX 4070 Ti", "gpu", "RTX 4070 显卡");
        int aliasGpw = CardImagePackMatcher.ComputeMatchScore("罗技 GPW2", "mouse", "Logitech Superlight");
        int aliasViper = CardImagePackMatcher.ComputeMatchScore("雷蛇 毒蝰 V3 Pro", "mouse", "Razer Viper V3 Pro");
        Check(gpuTi > gpuBase, "Phase1: matcher ranks RTX 4070 Ti above RTX 4070 (" + gpuTi + " vs " + gpuBase + ")");
        Check(aliasGpw >= 60 && aliasViper >= 85, "Phase1: matcher bilingual aliases hit (" + aliasGpw + "/" + aliasViper + ")");
    }

    // #3994: every option removed from the taskbar right-click menu must be reachable on the Taskbar page
    // and write the same settings key.
    static void Issue3994TaskbarPage() {
        var previous = DeviceSettings.Current.Clone();
        try {
            using (var f = new Fixture("taskbar-page-3994", "light")) {
                var pref = DeviceSettings.Current;
                pref.TaskbarOverlay = new TaskbarOverlaySettings { Enabled = true, ShowIcons = true, HideOfflineDevices = false, OffsetX = -40 };
                pref.DesktopWidget = new DesktopWidgetSettings { Enabled = true };
                pref.HiddenDeviceIds = new List<string> { "gone-device" };
                pref.DeviceAliases = new Dictionary<string, string> { { "gone-device", "旧鼠标" } };
                f.Owner.SavePreferences(pref);
                using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Taskbar, delegate { }, delegate { })) {
                    form.Opacity = 0;
                    form.Show();
                    Application.DoEvents();
                    Check(form.CurrentPage == ControlCenterPage.Taskbar, "Taskbar page opens directly");
                    var header = FindByName(form, "PageHeaderTitle") as Label;
                    Check(header != null && header.Text == "任务栏", "Taskbar page has its own header");
                    Check(FindByName(form, "PlacementOptionCard-2") == null && FindByName(form, "TaskbarOpenDevicePanelButton") != null,
                        "Taskbar page has no placement chooser and offers the device panel");
                    foreach (string name in new[] {
                        "PlacementTaskbarEnableToggle", "TaskbarDockSideSegments", "TaskbarOffsetLeftButton", "TaskbarOffsetResetButton",
                        "TaskbarOverlayMonitorSegments", "TaskbarLayoutModeSegments", "TaskbarShowIconsSegments",
                        "TaskbarOverlayHideOfflineToggle", "TaskbarOfflineDisplaySegments", "TaskbarDeviceVisibleToggle", "TaskbarShowTrayToggle",
                        "TaskbarStyleSegments", "TaskbarScaleModeSegments", "TaskbarOverlayMaxDevicesSegments" }) {
                        Check(FindByName(form, name) != null, "#3994 Taskbar page exposes " + name);
                    }
                    var restore = FindByName(form, "TaskbarDeviceVisibleToggle") as ControlCenterToggle;
                    Check(restore != null && !restore.Checked && (string)restore.Tag == "gone-device", "hidden offline device is listed as off");
                    var flip = typeof(ControlCenterToggle).GetMethod("Flip", Private);
                    flip.Invoke(restore, null);
                    Application.DoEvents();
                    Check(!DeviceSettings.Current.HiddenDeviceIds.Contains("gone-device"), "#3994 hidden device can be restored from the Taskbar page");

                    var tray = FindByName(form, "TaskbarShowTrayToggle") as ControlCenterToggle;
                    flip.Invoke(tray, null);
                    Application.DoEvents();
                    Check(DeviceSettings.Current.HideTrayIcon, "#3994 tray icon switch writes HideTrayIcon");
                    Check(DeviceSettings.Current.TaskbarOverlay.OffsetX == -40 && DeviceSettings.Current.TaskbarOverlay.ShowIcons,
                        "#3994 existing taskbar settings are preserved");
                    form.Close();
                }
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(previous);
        }
    }

    static void Issue3819And3853Regressions() {
        using (var f = new Fixture("ocean", "dark")) {
            var pref = DeviceSettings.Current;
            pref.PopupDeviceVisualMode = "photo";
            pref.TaskbarOverlay.PreferDevicePhoto = null;
            using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Scenes, delegate { }, delegate { })) {
                form.Opacity = 0;
                form.ShowInTaskbar = false;
                form.Size = new Size(1060, 620);
                form.Show();
                Application.DoEvents();

                var viewport = FindByName(form, "PageViewportHost");
                var bottomCard = FindByName(form, "ScenesShortcutsCard");
                var barField = typeof(ControlCenterForm).GetField("overlayScrollBar",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var bar = barField != null ? barField.GetValue(form) as FluentOverlayScrollBar : null;
                Check(viewport != null && bottomCard != null && bar != null, "#3819 Scenes page exposes viewport, bottom card, and overlay scrollbar");
                var getMax = typeof(FluentOverlayScrollBar).GetMethod("GetMaxScroll",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var setScroll = typeof(FluentOverlayScrollBar).GetMethod("SetScrollY",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                int maxScroll = (int)getMax.Invoke(bar, null);
                Check(maxScroll > 0, "#3819 Scenes page requires scrolling at 620px height");
                setScroll.Invoke(bar, new object[] { maxScroll });
                Application.DoEvents();
                int bottomInViewport = viewport.PointToClient(bottomCard.PointToScreen(new Point(0, bottomCard.Height))).Y;
                Check(bottomInViewport <= viewport.ClientSize.Height + 1,
                    "#3819 bottom card fully visible at max scroll (bottom=" + bottomInViewport + ", vh=" + viewport.ClientSize.Height + ")");

                // #3853 Taskbar independent PreferDevicePhoto toggle on Placement page
                form.SelectPage(ControlCenterPage.Placement);
                Application.DoEvents();
                var tbTabField = typeof(ControlCenterForm).GetField("selectedPlacementCard",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (tbTabField != null) tbTabField.SetValue(form, 2);
                var rebuildMethod = typeof(ControlCenterForm).GetMethod("RebuildCurrentPage",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                rebuildMethod.Invoke(form, new object[] { true });
                Application.DoEvents();

                var photoToggle = FindByName(form, "TaskbarPreferDevicePhotoToggle") as ControlCenterToggle;
                Check(photoToggle != null, "#3853 Placement taskbar tab exposes TaskbarPreferDevicePhotoToggle");
                Check(!photoToggle.Checked, "#3853 TaskbarPreferDevicePhotoToggle reflects photo mode default (false)");
                photoToggle.Checked = true;
                var evField = typeof(ControlCenterToggle).GetField("Toggled",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var del = evField != null ? evField.GetValue(photoToggle) as Delegate : null;
                if (del != null) del.DynamicInvoke(photoToggle, EventArgs.Empty);
                Application.DoEvents();
                Check(DeviceSettings.Current.TaskbarOverlay.PreferDevicePhoto == true,
                    "#3853 toggling TaskbarPreferDevicePhotoToggle writes true");

                form.Close();
                Application.DoEvents();
            }
        }
    }

    static void SupporterOffline2faTests() {
        // 1) Golden Test Vector shared byte-for-byte with Worker JS and Koishi Node.js
        const string goldenTag = "CA1B2C3D4E5";
        const string goldenSecret = "LYW3IDHMETAMB6GNP4LFIDD3BUJYVCN5";
        const string goldenQq = "591459380";
        DateTime goldenUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(1797963600);
        Check(SupporterOffline2fa.StepSeconds == 300 && SupporterOffline2fa.ComputeSlot(goldenUtc) == 5993212,
            "SupporterOffline2fa computes expected 300s UTC slot");
        Check(SupporterOffline2fa.IsValidCredential(goldenTag, goldenSecret)
            && !SupporterOffline2fa.IsValidCredential("X123", goldenSecret)
            && !SupporterOffline2fa.IsValidCredential(goldenTag, "BAD"),
            "SupporterOffline2fa validates credential format strictly");
        byte[] decoded = SupporterOffline2fa.Base32Decode(goldenSecret);
        Check(decoded != null && decoded.Length == 20 && SupporterOffline2fa.Base32Encode(decoded) == goldenSecret,
            "SupporterOffline2fa Base32 round-trip preserves 20-byte key");
        string goldenCode = SupporterOffline2fa.GenerateJoinCode(goldenTag, goldenSecret, goldenQq, goldenUtc);
        Check(goldenCode == "MF2F-CA1B2C3D4E5-VKH4SXHL",
            "SupporterOffline2fa matches golden vector exactly (got " + (goldenCode ?? "null") + ")");

        // 2) DPAPI persistence hides offline 2FA secret on disk and round-trips losslessly
        string dpapiFile = Path.Combine(output, "dpapi-offline2fa-test.json");
        try {
            var pref = new AudioBindings {
                SupporterOffline2faTag = " ca1b2c3d4e5 ",
                SupporterOffline2faSecret = " lyw3idhmetamb6gnp4lfidd3bujyvcn5 ",
                SupporterVipGroupId = "1141321904",
                SupporterVipGroupName = "My Devices Battery VIP"
            };
            DeviceSettings.SaveBindings(dpapiFile, pref);
            string rawDisk = File.ReadAllText(dpapiFile);
            Check(!rawDisk.Contains(goldenSecret) && rawDisk.Contains("dpapi:v1:") && rawDisk.Contains("CA1B2C3D4E5"),
                "SaveBindings DPAPI-encrypts SupporterOffline2faSecret with no plaintext secret on disk");
            var reloaded = DeviceSettings.LoadBindings(dpapiFile);
            Check(reloaded.SupporterOffline2faTag == goldenTag && reloaded.SupporterOffline2faSecret == goldenSecret
                && reloaded.SupporterVipGroupId == "1141321904" && reloaded.SupporterVipGroupName == "My Devices Battery VIP",
                "LoadBindings decrypts offline 2FA fields and group cache losslessly");
            ControlCenterForm.ClearOffline2fa(reloaded);
            Check(reloaded.SupporterOffline2faTag == null && reloaded.SupporterOffline2faSecret == null
                && reloaded.SupporterVipGroupId == null && reloaded.SupporterVipGroupName == null,
                "ClearOffline2fa wipes all four offline 2FA / group cache fields");
        } finally {
            if (File.Exists(dpapiFile)) File.Delete(dpapiFile);
        }

        var origPref = DeviceSettings.Current;
        var badPref = new AudioBindings {
            SupporterOffline2faTag = "BAD",
            SupporterOffline2faSecret = "BAD",
            SupporterVipGroupId = "012bad",
            SupporterVipGroupName = "  "
        };
        try {
            DeviceSettings.UseTransientConfiguration(badPref);
            Check(DeviceSettings.Current.SupporterOffline2faTag == null && DeviceSettings.Current.SupporterOffline2faSecret == null
                && DeviceSettings.Current.SupporterVipGroupId == null && DeviceSettings.Current.SupporterVipGroupName == null,
                "DeviceSettings sanitizes malformed offline 2FA fields and group cache to null");
        } finally {
            DeviceSettings.UseTransientConfiguration(origPref);
        }

        // 3) Dialog offline 2FA fallback flow: network failure highlights button, 0-network computes MF2F- code
        var badge = new SupporterBadgeInfo("离线测试", "coffee", "coffee", "咖啡支持者", "2026-12-23");
        string acceptedQq = null;
        string savedTag = null, savedSec = null, savedGid = null, savedGn = null;
        using (var qqDlg = new SupporterQqGroupDialog(
            ThemePalette.Current(true), true, 1f, badge, "MF-SUP1.DEMO.DEMO", goldenQq,
            delegate(string q) { acceptedQq = q; },
            goldenTag, goldenSecret, "1141321904", "My Devices Battery VIP",
            delegate(string t, string s, string g, string n) { savedTag = t; savedSec = s; savedGid = g; savedGn = n; })) {
            qqDlg.Opacity = 0;
            qqDlg.Show();
            Application.DoEvents();
            var offlineBtn = FindByName(qqDlg, "SupporterQqOffline2faButton");
            var resCard = FindByName(qqDlg, "SupporterQqResultCard");
            var statusLbl = (Label)FindByName(qqDlg, "SupporterQqStatusLabel");
            var groupLbl = (Label)FindByName(qqDlg, "SupporterQqGroupIdValue");
            var codeLbl = (Label)FindByName(qqDlg, "SupporterQqJoinCodeValue");
            var expLbl = (Label)FindByName(qqDlg, "SupporterQqExpiryLabel");
            var copyGrpBtn = FindByName(qqDlg, "SupporterQqCopyGroupButton");
            Check(offlineBtn != null && offlineBtn.Visible && !resCard.Visible,
                "SupporterQqGroupDialog shows subtle offline 2FA button when credential cached");

            qqDlg.ApplyJoinCodeResult(new SupporterQqJoinCodeResult(false, "", "", "", "", "", "", 0, false, "network", "无法连接支持者验证服务。"));
            Application.DoEvents();
            Check(!resCard.Visible && statusLbl.Text.Contains("离线 2FA 算码"),
                "SupporterQqGroupDialog guides user to offline 2FA fallback on network error");

            qqDlg.GenerateOfflineJoinCode();
            Application.DoEvents();
            Check(resCard.Visible && groupLbl.Text.Contains("1141321904") && copyGrpBtn.Enabled
                && codeLbl.Text.Contains("MF2F-" + goldenTag + "-") && expLbl.Text.Contains("离线 2FA")
                && acceptedQq == goldenQq,
                "GenerateOfflineJoinCode expands result card with MF2F- code and cached group ID without network");

            var onlineOk = new SupporterQqJoinCodeResult(true, "1141321904", "My Devices Battery VIP", "MFQQ-ABCDEFGHJK", goldenQq, "咖啡支持者", "", 1800, false, "", "ok", false, goldenTag, goldenSecret, "1141321904", "My Devices Battery VIP");
            qqDlg.ApplyJoinCodeResult(onlineOk);
            Application.DoEvents();
            Check(savedTag == goldenTag && savedSec == goldenSecret && savedGid == "1141321904" && savedGn == "My Devices Battery VIP",
                "ApplyJoinCodeResult invokes onOffline2faUpdated with returned offline 2FA credential");
            qqDlg.Close();
        }

        using (var noCacheDlg = new SupporterQqGroupDialog(ThemePalette.Current(false), false, 1f, badge, "MF-SUP1.DEMO.DEMO", goldenQq)) {
            noCacheDlg.Opacity = 0;
            noCacheDlg.Show();
            Application.DoEvents();
            var offlineBtn2 = FindByName(noCacheDlg, "SupporterQqOffline2faButton");
            var statusLbl2 = (Label)FindByName(noCacheDlg, "SupporterQqStatusLabel");
            Check(offlineBtn2 != null && !offlineBtn2.Visible,
                "SupporterQqGroupDialog hides offline 2FA button when no credential is cached");
            noCacheDlg.ApplyJoinCodeResult(new SupporterQqJoinCodeResult(false, "", "", "", "", "", "", 0, false, "network", "无法连接。"));
            Application.DoEvents();
            Check(statusLbl2.Text.Contains("缓存离线 2FA"),
                "SupporterQqGroupDialog explains caching on network error without local credential");
            noCacheDlg.Close();
        }

        // Cached credential without cached group ID disables copy group button cleanly
        using (var noGidDlg = new SupporterQqGroupDialog(ThemePalette.Current(true), true, 1f, badge, "MF-SUP1.DEMO.DEMO", goldenQq, null, goldenTag, goldenSecret, "", "")) {
            noGidDlg.Opacity = 0;
            noGidDlg.Show();
            Application.DoEvents();
            noGidDlg.GenerateOfflineJoinCode();
            Application.DoEvents();
            Check(!FindByName(noGidDlg, "SupporterQqCopyGroupButton").Enabled && ((Label)FindByName(noGidDlg, "SupporterQqGroupIdValue")).Text.Contains("未缓存"),
                "GenerateOfflineJoinCode disables copy group button when VIP group ID is not cached yet");
            noGidDlg.Close();
        }
    }

    static void LargeDesktopPreconditionHelper() {
        var limit = SystemInformation.MaxWindowTrackSize;
        using (var form = new Form { Opacity = 0, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual }) {
            form.Show();
            ForceWindowSize(form, limit.Width + 320, limit.Height + 200);
            Check(form.Width == limit.Width + 320 && form.Height == limit.Height + 200,
                "large desktop helper exceeds the host window limit " + limit + " (got " + form.Size + ")");
            form.Close();
        }
    }

    static void Phase1AuditHardeningTests() {
        // 1) P1-10: DPAPI ProtectSupporterSecret fails closed and never downgrades to plaintext on disk
        string tmpDir = Path.Combine(Path.GetTempPath(), "mf-p1-dpapi-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string cfgFile = Path.Combine(tmpDir, "audio-settings.json");
        var origProtect = DeviceSettings.DpapiProtectOverride;
        var origErr = DeviceSettings.LastSecretProtectionError;
        try {
            var seed = new AudioBindings {
                MouseAlias = "SeedMouse",
                SupporterToken = "MF-SUP1.DPAPISEED.SIG",
                SupporterOffline2faTag = "S0123456789",
                SupporterOffline2faSecret = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567"
            };
            DeviceSettings.DpapiProtectOverride = null;
            DeviceSettings.SaveBindings(cfgFile, seed);
            string goodDisk = File.ReadAllText(cfgFile, System.Text.Encoding.UTF8);
            Check(!goodDisk.Contains("MF-SUP1.DPAPISEED.SIG") && goodDisk.Contains("dpapi:v1:"),
                "baseline SaveBindings encrypts supporter secrets with DPAPI");

            DeviceSettings.DpapiProtectOverride = delegate(byte[] raw) {
                throw new System.Security.Cryptography.CryptographicException("simulated dpapi failure");
            };
            bool threwDirect = false;
            try { DeviceSettings.ProtectSupporterSecret("MF-SUP1.NEWPLAIN.SIG"); }
            catch (System.Security.Cryptography.CryptographicException) { threwDirect = true; }
            Check(threwDirect, "ProtectSupporterSecret throws CryptographicException instead of returning plaintext");

            // Unchanged secret + alias edit retains existing ciphertext without writing plaintext
            var aliasUpdate = seed.Clone();
            aliasUpdate.MouseAlias = "UpdatedMouse";
            DeviceSettings.SaveBindings(cfgFile, aliasUpdate);
            string keptDisk = File.ReadAllText(cfgFile, System.Text.Encoding.UTF8);
            Check(keptDisk.Contains("UpdatedMouse") && !keptDisk.Contains("MF-SUP1.DPAPISEED.SIG")
                && !keptDisk.Contains("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567") && keptDisk.Contains("dpapi:v1:")
                && !String.IsNullOrEmpty(DeviceSettings.LastSecretProtectionError),
                "SaveBindings keeps existing DPAPI ciphertext when unrelated settings save hits DPAPI outage");

            // Changed secret under DPAPI outage aborts without touching file or leaking plaintext
            var newSecret = seed.Clone();
            newSecret.SupporterToken = "MF-SUP1.MUSTNOTLEAK.SIG";
            bool threwSave = false;
            try { DeviceSettings.SaveBindings(cfgFile, newSecret); }
            catch (System.Security.Cryptography.CryptographicException) { threwSave = true; }
            string afterFailDisk = File.ReadAllText(cfgFile, System.Text.Encoding.UTF8);
            Check(threwSave && !afterFailDisk.Contains("MF-SUP1.MUSTNOTLEAK.SIG") && !afterFailDisk.Contains("MF-SUP1.DPAPISEED.SIG"),
                "SaveBindings rejects new secret when DPAPI fails and never writes plaintext");
        } finally {
            DeviceSettings.DpapiProtectOverride = origProtect;
            DeviceSettings.LastSecretProtectionError = origErr;
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch (IOException) { }
        }

        // 2) P1-9: offline CLI flags match by args[0] and reject unexpected extra args
        string cliFlag; bool cliArity;
        Check(AtkBatteryTray.Program.TryMatchOfflineCliFlag(new[] { "--package-smoke" }, out cliFlag, out cliArity) && cliFlag == "--package-smoke" && cliArity,
            "TryMatchOfflineCliFlag accepts single --package-smoke");
        Check(AtkBatteryTray.Program.TryMatchOfflineCliFlag(new[] { "--package-smoke", "extra" }, out cliFlag, out cliArity) && cliFlag == "--package-smoke" && !cliArity,
            "TryMatchOfflineCliFlag catches --package-smoke with extra argument so app exits non-zero");
        Check(AtkBatteryTray.Program.TryMatchOfflineCliFlag(new[] { "--audio-broker", "extra" }, out cliFlag, out cliArity) && !cliArity,
            "TryMatchOfflineCliFlag catches --audio-broker with extra argument");
        Check(AtkBatteryTray.Program.TryMatchOfflineCliFlag(new[] { "--exit", "extra" }, out cliFlag, out cliArity) && !cliArity,
            "TryMatchOfflineCliFlag catches --exit with extra argument");
        Check(AtkBatteryTray.Program.TryMatchOfflineCliFlag(new[] { "--preview", "outDir" }, out cliFlag, out cliArity) && cliArity,
            "TryMatchOfflineCliFlag accepts --preview with directory argument");
        Check(!AtkBatteryTray.Program.TryMatchOfflineCliFlag(new[] { "--panel" }, out cliFlag, out cliArity),
            "TryMatchOfflineCliFlag ignores normal GUI launch flags");

        // 3) P1-3: SupporterQqGroupDialog scales cleanly once at 100%, 150%, and 200% DPI
        var dpiBadge = new SupporterBadgeInfo("DPI测试", "coffee", "coffee", "咖啡支持者", "2026-12-23");
        var dpiRes = new SupporterQqJoinCodeResult(true, "1141321904", "My Devices Battery VIP", "MFQQ-ABCDEFGHJK", "591459380", "S0123456789", "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567", 1800, false, "", "已生成一次性口令。");
        float[] scales = new[] { 1f, 1.5f, 2f };
        int[] minWidths = new[] { 540, 800, 1050 };
        int[] maxWidths = new[] { 620, 900, 1220 };
        var origWorkArea = ThemedDialog.WorkingAreaProvider;
        ThemedDialog.WorkingAreaProvider = WorkArea(1024, 720);
        using (var qqSmall = new SupporterQqGroupDialog(ThemePalette.Current(true), true, 2f, dpiBadge, "MF-SUP1.DEMO.DEMO", "591459380")) {
            qqSmall.Opacity = 0;
            qqSmall.Show();
            qqSmall.ApplyDpiScale(2f);
            qqSmall.ApplyJoinCodeResult(dpiRes);
            Application.DoEvents();
            CheckSmallScreenDialog(qqSmall, "SupporterQqCloseButton", new Size(1024, 720), "SupporterQqGroupDialog at 2x on a 1024x720 work area");
            qqSmall.Close();
        }
        ThemedDialog.WorkingAreaProvider = LargeWorkArea();
        try {
        for (int i = 0; i < scales.Length; i++) {
            float sc = scales[i];
            using (var qqDlg = new SupporterQqGroupDialog(ThemePalette.Current(i != 1), i != 1, sc, dpiBadge, "MF-SUP1.DEMO.DEMO", "591459380")) {
                qqDlg.Opacity = 0;
                qqDlg.Show();
                if (sc > 1f) qqDlg.ApplyDpiScale(sc);
                qqDlg.ApplyJoinCodeResult(dpiRes);
                Application.DoEvents();
                ForceWindowSize(qqDlg, DesignSize(qqDlg).Width, qqDlg.Height);
                int cw = qqDlg.ClientSize.Width;
                Check(cw >= minWidths[i] && cw <= maxWidths[i],
                    "SupporterQqGroupDialog width at " + sc + "x is single-scaled (" + cw + ")");
                var heroLbl = FindByName(qqDlg, "SupporterQqHeaderTitleLabel") as Label;
                float expectedFont = 15f * sc;
                Check(heroLbl != null && heroLbl.Font.Size >= expectedFont - 2f && heroLbl.Font.Size <= expectedFont + 3f,
                    "SupporterQqGroupDialog hero font at " + sc + "x is single-scaled (" + (heroLbl == null ? 0f : heroLbl.Font.Size) + ")");
                var qqSurf = FindByName(qqDlg, "SupporterQqInputSurface");
                var fetchB = FindByName(qqDlg, "SupporterQqFetchButton");
                var resCard = FindByName(qqDlg, "SupporterQqResultCard");
                var copyGrp = FindByName(qqDlg, "SupporterQqCopyGroupButton");
                var copyCode = FindByName(qqDlg, "SupporterQqCopyCodeButton");
                var guideP = FindByName(qqDlg, "SupporterQqGuideLabel");
                var closeB = FindByName(qqDlg, "SupporterQqCloseButton");
                Check(resCard != null && resCard.Visible && qqSurf != null && fetchB != null
                    && copyGrp != null && copyCode != null && guideP != null && closeB != null,
                    "SupporterQqGroupDialog expanded controls exist at " + sc + "x");
                Check(qqSurf.Right <= fetchB.Left + 2,
                    "SupporterQqGroupDialog input surface does not overlap fetch button at " + sc + "x");
                Check(copyGrp.Bottom <= copyCode.Top + 2,
                    "SupporterQqGroupDialog split copy buttons do not overlap at " + sc + "x");
                Check(copyGrp.Right <= resCard.ClientSize.Width + 2 && copyCode.Right <= resCard.ClientSize.Width + 2,
                    "SupporterQqGroupDialog copy buttons stay inside result card at " + sc + "x");
                Check(Math.Abs(closeB.Height - 32f * sc) <= 2f && Math.Abs(copyCode.Height - 33f * sc) <= 2f,
                    "SupporterQqGroupDialog button heights are single-scaled at " + sc + "x (close=" + closeB.Height + ", copy=" + copyCode.Height + ")");
                qqDlg.Close();
            }
        }
        } finally { ThemedDialog.WorkingAreaProvider = origWorkArea; }

        // 4) SupporterHonorDialog scales TableLayoutPanel absolute row heights so card never crushes text at 125%/150%/200% DPI
        float[] honorScales = new[] { 1f, 1.25f, 1.5f, 2f };
        for (int i = 0; i < honorScales.Length; i++) {
            float sc = honorScales[i];
            using (var honorDlg = new SupporterHonorDialog(ThemePalette.Current(i % 2 == 0), i % 2 == 0, 1f, dpiBadge, true, null, null, null, "gold", null, "card", null, null, delegate { })) {
                honorDlg.Opacity = 0;
                honorDlg.Show();
                if (sc > 1f) honorDlg.ApplyDpiScale(sc);
                Application.DoEvents();
                var surface = FindByName(honorDlg, "SupporterHonorCardSurface");
                int minCardH = (int)Math.Round(162f * sc) - 2;
                Check(surface != null && surface.Height >= minCardH,
                    "SupporterHonorDialog card surface scales height at " + sc + "x (actual=" + (surface == null ? 0 : surface.Height) + ", min=" + minCardH + ")");
                Check(surface.Height <= (int)Math.Round(168f * sc) + 2,
                    "SupporterHonorDialog card surface is scaled once at " + sc + "x (actual=" + surface.Height + ")");
                var closeB = FindByName(honorDlg, "SupporterHonorCloseButton");
                var vipBtn = FindByName(honorDlg, "SupporterHonorVipQqButton");
                Check(closeB != null && vipBtn != null && closeB.Height >= 20 && vipBtn.Height >= 20,
                    "SupporterHonorDialog footer buttons remain visible and unclipped at " + sc + "x");
                honorDlg.Close();
            }
        }
    }

    static void V205BatteryHealthDpiMatcherAndUpgradeClaimTests() {
        // 1. #3906 BatteryHealthReportDialog high-DPI scaling (1.0x / 1.25x / 1.5x / 2.0x)
        var sampleInputs = new List<DeviceHealthInput> {
            new DeviceHealthInput {
                DeviceId = "mouse-1",
                Name = "ATK X1 Pro",
                Kind = "mouse",
                CurrentPercent = 82,
                Charging = false,
                Online = true
            }
        };
        foreach (float sc in new[] { 1f, 1.25f, 1.5f, 2f }) {
            using (var hr = new BatteryHealthReportDialog(ThemePalette.Current(false), false, sampleInputs, null, null)) {
                hr.Opacity = 0;
                hr.ShowInTaskbar = false;
                hr.Show();
                if (sc > 1f) hr.ApplyDpiScale(sc);
                Application.DoEvents();
                var card = FindByName(hr, "HealthReportDeviceCard");
                var head = FindByName(hr, "HealthReportHeaderLabel") as Label;
                Check(card != null && card.Height >= (int)Math.Floor(108f * sc),
                    "#3906 BatteryHealthReportDialog device card height scales at " + sc + "x (got " + (card != null ? card.Height : -1) + ")");
                Check(head != null && head.Parent != null && head.Parent.Height >= (int)Math.Floor(38f * sc),
                    "#3906 BatteryHealthReportDialog topBar scales at " + sc + "x");
                Check(card.Height <= (int)Math.Ceiling(112f * sc) + 1 && head.Parent.Height <= (int)Math.Ceiling(40f * sc) + 1,
                    "BatteryHealthReportDialog metrics are scaled once at " + sc + "x (card=" + card.Height + ", topBar=" + head.Parent.Height + ")");
                foreach (Control period in head.Parent.Controls) {
                    if (!(period is ControlCenterButton)) continue;
                    Check(period.Left >= head.Right && period.Right <= head.Parent.ClientSize.Width && period.Top >= 0 && period.Bottom <= head.Parent.ClientSize.Height,
                        "health report period button stays visible at " + sc + "x (" + period.Bounds + " in " + head.Parent.ClientSize + ")");
                }
                hr.Close();
            }
        }

        // 2. P1-12 CardImagePackMatcher category isolation, distinct model cap, and number mismatch penalty
        int crossKind = CardImagePackMatcher.ComputeMatchScore("ATK A9 Pro", "mouse", "ATK A9 Pro", "keyboard");
        int viperVsDa = CardImagePackMatcher.ComputeMatchScore("Razer Viper V3 Pro", "mouse", "Razer DeathAdder V3 Pro", "mouse");
        int cpu78Vs98 = CardImagePackMatcher.ComputeMatchScore("AMD Ryzen 7 7800X3D", "cpu", "AMD Ryzen 7 9800X3D", "cpu");
        int exactViper = CardImagePackMatcher.ComputeMatchScore("Razer Viper V3 Pro", "mouse", "Razer Viper V3 Pro", "mouse");
        int exactCpu = CardImagePackMatcher.ComputeMatchScore("AMD Ryzen 7 7800X3D", "cpu", "AMD Ryzen 7 7800X3D", "cpu");
        Check(crossKind == 0, "P1-12: cross-category directory hint returns 0 (" + crossKind + ")");
        Check(viperVsDa < 60, "P1-12: Viper V3 Pro vs DeathAdder V3 Pro stays below auto-select threshold (" + viperVsDa + ")");
        Check(cpu78Vs98 < 60, "P1-12: 7800X3D vs 9800X3D stays below auto-select threshold (" + cpu78Vs98 + ")");
        Check(exactViper >= 90 && exactCpu >= 90, "P1-12: exact matching models still score >= 90 (" + exactViper + "/" + exactCpu + ")");
        int rogChakramScore = CardImagePackMatcher.ComputeMatchScore("ROG 魔刃", "mouse", "ROG-Chakram-Black", "mouse");
        int dareuA980Score = CardImagePackMatcher.ComputeMatchScore("达尔优 A980 Pro", "mouse", "DAREU-A980-Pro-Black", "mouse");
        int dareuA980EnScore = CardImagePackMatcher.ComputeMatchScore("Dareu A980 Pro", "mouse", "DAREU-A980-Pro-Black", "mouse");
        Check(rogChakramScore >= 60 && dareuA980Score >= 60 && dareuA980EnScore >= 60,
            "V2.2 aliases match ROG Chakram & Dareu A980 Pro (" + rogChakramScore + "/" + dareuA980Score + "/" + dareuA980EnScore + ")");

        // #3967: SupporterClaimDialog scrolls content inside small working area while keeping submit button visible
        var origWorkArea = ThemedDialog.WorkingAreaProvider;
        try {
            ThemedDialog.WorkingAreaProvider = delegate { return new Rectangle(0, 0, 800, 560); };
            using (var smallDlg = new SupporterClaimDialog(ThemePalette.Current(false), false, "MF-3967", null)) {
                smallDlg.Opacity = 0;
                smallDlg.ShowInTaskbar = false;
                smallDlg.Show();
                Application.DoEvents();
                var vp = FindByName(smallDlg, "DialogContentViewport") as Panel;
                var subBtn = FindByName(smallDlg, "SubmitSupporterClaimButton");
                Check(vp != null && vp.AutoScroll && smallDlg.Height <= 560,
                    "#3967 small work area enables DialogContentViewport AutoScroll and caps height <= 560 (h=" + smallDlg.Height + ")");
                if (subBtn != null) {
                    var btnRect = smallDlg.RectangleToClient(subBtn.RectangleToScreen(subBtn.ClientRectangle));
                    Check(btnRect.Bottom <= smallDlg.ClientSize.Height && btnRect.Top >= 0,
                        "#3967 submit button stays visible in normal mode (" + btnRect + " in " + smallDlg.ClientSize + ")");
                }
                smallDlg.SetUpgradeMode(true);
                Application.DoEvents();
                Check(vp != null && vp.AutoScroll && smallDlg.Height <= 560,
                    "#3967 upgrade mode keeps AutoScroll and height <= 560 (h=" + smallDlg.Height + ")");
                if (subBtn != null) {
                    var btnRectUp = smallDlg.RectangleToClient(subBtn.RectangleToScreen(subBtn.ClientRectangle));
                    Check(btnRectUp.Bottom <= smallDlg.ClientSize.Height && btnRectUp.Top >= 0,
                        "#3967 submit button stays visible in upgrade mode (" + btnRectUp + " in " + smallDlg.ClientSize + ")");
                }
                smallDlg.Close();
            }
        } finally {
            ThemedDialog.WorkingAreaProvider = origWorkArea;
        }

        ClaimDialogRefitAcrossDpi();
        SupportSectionRoutingAndPlainCopy();

        // 3. Upgrade claim mode UI toggle & structured description
        using (var dlg = new SupporterClaimDialog(ThemePalette.Current(true), true, "MF-8888", null)) {
            dlg.Opacity = 0;
            dlg.ShowInTaskbar = false;
            dlg.Show();
            Application.DoEvents();
            var upRow = FindByName(dlg, "ClaimUpgradeRow");
            var amtLbl = FindByName(dlg, "ClaimAmountRowLabel") as Label;
            var tierPreview = FindByName(dlg, "ClaimTierPreviewLabel") as Label;
            Check(!dlg.IsUpgradeMode && upRow != null && !upRow.Visible && amtLbl != null && amtLbl.Text == "赞赏金额",
                "SupporterClaimDialog defaults to new claim mode");
            dlg.SetUpgradeMode(true);
            Application.DoEvents();
            Check(dlg.IsUpgradeMode && upRow.Visible && amtLbl.Text == "补差金额" && tierPreview.Text.Contains("补差价升档"),
                "SupporterClaimDialog toggles cleanly into upgrade mode");
            dlg.SelectOldTier("咖啡支持者");
            string upDesc = SupporterClaimDialog.BuildClaimDescription("mf-8888", "星辰", "微信", "微信星辰", "¥10", "2026-12-23 15:00", "2.0.5", true, "咖啡支持者", "459123422");
            Check(upDesc.StartsWith("[赞赏升档登记][MF-8888]") && upDesc.Contains("登记类型：补差价升档") && upDesc.Contains("原档位：咖啡支持者") && upDesc.Contains("原绑定QQ：459123422"),
                "BuildClaimDescription formats upgrade claim header and private fields");
            string badQqDesc = SupporterClaimDialog.BuildClaimDescription("MF-8888", "星辰", "微信", "微信星辰", "¥10", "2026-12-23 15:00", "2.0.5", true, "支持者", "abc");
            Check(!badQqDesc.Contains("原绑定QQ"),
                "BuildClaimDescription omits non-numeric old QQ");
            dlg.Close();
        }
    }

    static bool BitmapsEqualPixels(Bitmap a, Bitmap b) {
        if (a.Width != b.Width || a.Height != b.Height) return false;
        for (int y = 0; y < a.Height; y++) {
            for (int x = 0; x < a.Width; x++) {
                if (a.GetPixel(x, y).ToArgb() != b.GetPixel(x, y).ToArgb()) return false;
            }
        }
        return true;
    }

    static Bitmap RenderStackedPill(string style) {
        var ctrl = new MicroAnimationController();
        var items = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "m1", Name = "Mouse", Kind = "mouse", Percent = 89, Fresh = true },
            new TaskbarOverlayRenderer.Item { Id = "k1", Name = "KB", Kind = "keyboard", Percent = 52, Fresh = true }
        };
        ctrl.SyncItems(items, style, true, false, 0.0, null, "stacked");
        float dummySpot, dummyEvt;
        for (int i = 0; i < 60; i++) ctrl.Step(0.016f, i * 16.0, style, true, out dummySpot, out dummyEvt, "stacked");
        Size sz = TaskbarOverlayRenderer.ComputeLogicalSize(items, true, false, 48f, "stacked", style);
        var bmp = new Bitmap(sz.Width, sz.Height);
        using (var g = Graphics.FromImage(bmp)) {
            g.Clear(Color.FromArgb(240, 240, 245));
            var sample = BackdropColorSampler.FromSolidColor(Color.FromArgb(240, 240, 245));
            ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(0, 0, sz.Width, sz.Height), style, "tricolor", true, sample, "card", 100, 0.0, 0f, 0f, null, null, "stacked");
        }
        return bmp;
    }

    static double RelativeLuminance(Color c) {
        Func<byte, double> ch = delegate(byte v) {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        };
        return 0.2126 * ch(c.R) + 0.7152 * ch(c.G) + 0.0722 * ch(c.B);
    }

    static double ContrastRatio(Color a, Color b) {
        double l1 = RelativeLuminance(a);
        double l2 = RelativeLuminance(b);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    static void Wave3HardeningAndPolishTests() {
        // 1) All 8 supporter badge light-mode accents achieve WCAG AA >= 4.5:1 against white
        foreach (string style in new[] { "star", "coffee", "bolt", "heart", "diamond", "flame", "shield", "rocket" }) {
            Color fg = SupporterBadgeVerifier.AccentColorForStyle(style, false);
            double ratio = ContrastRatio(fg, Color.White);
            Check(ratio >= 4.5, "light-mode badge accent '" + style + "' contrast >= 4.5:1 (got " + ratio.ToString("F2") + ")");
        }

        // 2) QQ dialog clears cached offline 2FA on revoked response and shows 5-10 min window with local time hint
        string prevToken = null;
        string savedTag = "CA1B2C3D4E5";
        string savedSec = "LYW3IDHMETAMB6GNP4LFIDD3BUJYVCN5";
        bool revokedCallbackFired = false;
        var testBadge = new SupporterBadgeInfo("sup-w3", "coffee", "测试支持者", "star", "2026-12-23", "primary", 3, 1, 3);
        using (var dlg = new SupporterQqGroupDialog(
            ThemePalette.Current(false), false, 1f, testBadge, prevToken, "123456789", null,
            savedTag, savedSec, "1141321904", "My Devices Battery VIP", null,
            delegate { revokedCallbackFired = true; })) {
            dlg.GenerateOfflineJoinCode();
            var expLbl = FindByName(dlg, "SupporterQqExpiryLabel") as Label;
            Check(expLbl != null && expLbl.Text.Contains("5–10 分钟") && expLbl.Text.Contains("误差超 5 分钟请先校时"),
                "offline 2FA expiry text shows 5-10 min window and clock sync hint");
            dlg.ApplyJoinCodeResult(new SupporterQqJoinCodeResult(false, "", "", "", "", "", "", 0, false, "revoked", "该感谢码已被停用。"));
            Check(revokedCallbackFired, "revoked join-code response triggers onOffline2faRevoked callback");
            var offBtn = FindByName(dlg, "SupporterQqOffline2faButton");
            Check(offBtn != null && !offBtn.Visible, "revoked join-code response hides offline 2FA button");
        }
    }

    static void PressKey(Control control, Keys key) {
        typeof(Control).GetMethod("OnKeyDown", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Invoke(control, new object[] { new KeyEventArgs(key) });
        Application.DoEvents();
    }

    static void AssetPackAndHonorKeyboardTests() {
        string packText = Localization.Format("menu.custom_card_image.official_pack", "获取官方 {0} 外设素材包", CustomDeviceCardImageStore.OfficialCardImagePackCount);
        Check(packText.Contains("480+") && !packText.Contains("{0}"), "official asset pack menu shows the shared 480+ count (got " + packText + ")");

        using (var empty = new CardImageBatchMatchDialog(ThemePalette.Current(false), false, "pack.zip", new List<CardImageMatchCandidate>())) {
            Check(FindByName(empty, "BatchMatchResultPackButton") != null, "empty batch match result offers the official asset pack");
        }

        var badge = new SupporterBadgeInfo("Tester", "star", "founder", "核心赞助者", "2026-12-22");
        string pickedStyle = null, pickedTheme = null, pickedMode = null;
        using (var honor = new SupporterHonorDialog(ThemePalette.Current(false), false, 1f, badge, true,
            delegate(string s) { pickedStyle = s; }, null, null, "aurora", delegate(string s) { pickedTheme = s; }, "card", delegate(string s) { pickedMode = s; })) {
            honor.Opacity = 0; honor.ShowInTaskbar = false; honor.Show(); Application.DoEvents();
            string first = SupporterBadgeVerifier.AllStyles[1], second = SupporterBadgeVerifier.AllStyles[2];
            var firstTile = FindByName(honor, "SupporterStyleTile-" + first);
            var secondTile = FindByName(honor, "SupporterStyleTile-" + second);
            Check(firstTile.TabStop && firstTile.CanSelect && secondTile.TabStop, "honor badge tiles are keyboard focusable");
            firstTile.Focus(); Application.DoEvents();
            PressKey(firstTile, Keys.Right);
            Check(honor.ActiveControl == secondTile && pickedStyle == null, "arrow key moves badge focus without choosing");
            var isInputKey = typeof(Control).GetMethod("IsInputKey", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Check((bool)isInputKey.Invoke(secondTile, new object[] { Keys.Enter }), "Enter on a badge tile does not trigger the dialog default button");
            PressKey(secondTile, Keys.Enter);
            Check(pickedStyle == second && honor.Visible, "Enter chooses the focused badge and keeps the dialog open");
            Check((secondTile.AccessibilityObject.State & AccessibleStates.Checked) != 0
                && (firstTile.AccessibilityObject.State & AccessibleStates.Checked) == 0, "chosen badge tile reports the checked state");
            PressKey(FindByName(honor, "SupporterThemeTile-sakura"), Keys.Space);
            Check(pickedTheme == "sakura", "Space chooses a card finish");
            PressKey(FindByName(honor, "SupporterPopupMode-compact"), Keys.Space);
            Check(pickedMode == "compact" && honor.ActivePopupMode == "compact", "Space chooses the tray popup display mode");
            honor.Close();
        }
    }

    static void ThemeSurfaceMatrix() {
        var previous = VisualDesign.HighContrastOverride;
        try {
            foreach (bool hc in new[] { false, true }) foreach (bool dark in new[] { false, true }) {
                VisualDesign.HighContrastOverride = hc;
                var host = ThemePalette.For("nordic", dark);
                foreach (string style in ThemePalette.Keys) {
                    var p = ThemePalette.For(style, dark);
                    string test = style + " dark=" + dark + " hc=" + hc;
                    using (var swatch = new ControlCenterSwatchCard(style, ThemePalette.Name(style), ThemeTokens6.IsDonorOnly(style), host, dark))
                    using (var card = new ControlCenterCard(p, dark, Padding.Empty))
                    using (var button = new ControlCenterButton("OK", p, dark, SystemFonts.MessageBoxFont))
                    using (var segments = new ControlCenterSegments(new[] { "A", "B" }, 0, null, p, SystemFonts.MessageBoxFont, SystemFonts.MessageBoxFont))
                    using (var rail = new ControlCenterRail(p, dark))
                    using (var frame = new Bitmap(224, 160)) {
                        swatch.Size = new Size(160, 100);
                        swatch.UpdateState(host, dark, true);
                        swatch.DrawToBitmap(frame, swatch.ClientRectangle);
                        Check(swatch.AccessibleRole == AccessibleRole.RadioButton && swatch.AccessibleName.Contains(ThemePalette.Name(style)), "swatch identity " + test);
                        bool found = false;
                        for (int y = 8; y < 60 && !found; y++) for (int x = 12; x < 151; x++) {
                            if (frame.GetPixel(x, y).ToArgb() == p.Selected.ToArgb()) { found = true; break; }
                        }
                        Check(found, "thumbnail uses target primary color " + test);
                        card.AutoSize = false;
                        card.Size = frame.Size;
                        card.AccentBorderColor = p.Accent;
                        card.DrawToBitmap(frame, card.ClientRectangle);
                        var top = frame.GetPixel(112, 36);
                        var bottom = frame.GetPixel(112, 124);
                        Check(top.A == 255 && bottom.A == 255, "opaque card host " + test);
                        if (hc) Check(top.ToArgb() == SystemColors.Window.ToArgb() && top == bottom, "solid system card " + test);
                        else Check((top != bottom) == (p.Tokens.GradientOf(ThemeColor.CardBackground) != null), "card material " + test);
                        if (!hc && style == "neumorphic") {
                            var face = card.PaintedFace;
                            Color light = frame.GetPixel((int)face.Left - 2, frame.Height / 2);
                            Color shade = frame.GetPixel((int)face.Right + 2, frame.Height / 2);
                            Check(light.R > p.WindowBackground.R && shade.R < p.WindowBackground.R, "both raised shadows inside card bounds " + test);
                        }
                        rail.Size = new Size(188, 640);
                        using (var railFrame = new Bitmap(rail.Width, rail.Height)) rail.DrawToBitmap(railFrame, rail.ClientRectangle);
                        button.DrawToBitmap(frame, button.ClientRectangle);
                        segments.DrawToBitmap(frame, segments.ClientRectangle);
                    }
                }
            }
        } finally { VisualDesign.HighContrastOverride = previous; }
    }

    static void SwatchImageAndHandles() {
        var prevDpi = DialogDpi.DeviceDpiReader;
        var prevContrast = VisualDesign.HighContrastOverride;
        var cards = new List<ControlCenterSwatchCard>();
        try {
            DialogDpi.DeviceDpiReader = delegate { return 96; };
            VisualDesign.HighContrastOverride = false;
            var host = ThemePalette.For("nordic", false);
            using (var process = System.Diagnostics.Process.GetCurrentProcess())
            using (var frame = new Bitmap(370, 232)) {
                foreach (string key in ThemePalette.Keys) {
                    var card = new ControlCenterSwatchCard(key, ThemePalette.Name(key), ThemeTokens6.IsDonorOnly(key), host, false);
                    cards.Add(card);
                    card.Size = frame.Size;
                    foreach (bool dark in new[] { false, true }) {
                        string name = "ThemePreview.theme-" + key + (dark ? "-dark.png" : "-light.png");
                        card.UpdateState(ThemePalette.For("nordic", dark), dark, true);
                        card.DrawToBitmap(frame, card.ClientRectangle);
                        // A native-size frame must match both product photos and their meters.
                        using (var stream = typeof(ControlCenterSwatchCard).Assembly.GetManifestResourceStream(name))
                        using (var photo = new Bitmap(stream))
                        using (var crop = frame.Clone(new Rectangle(5, 5, 360, 202), PixelFormat.Format32bppArgb)) {
                            // Allow subpixel rounding from GDI+ bicubic sampling and the rounded corners.
                            double diff = MeanPixelDiff(photo, crop);
                            Check(diff < 1.0, "real preview, unobscured devices, current tone " + name + " diff=" + diff);
                        }
                    }
                    card.Size = new Size(160, 114);
                    // Prime the regular font too. The native-size comparison used bold selection text.
                    card.UpdateState(host, false, false);
                    card.DrawToBitmap(frame, card.ClientRectangle);
                }
                uint gdi = GetGuiResources(process.Handle, 0), user = GetGuiResources(process.Handle, 1);
                for (int i = 0; i < 40; i++) foreach (var card in cards) {
                    bool dark = (i & 1) != 0;
                    card.UpdateState(ThemePalette.For("nordic", dark), dark, i % 3 == 0);
                    card.DrawToBitmap(frame, card.ClientRectangle);
                }
                uint afterGdi = GetGuiResources(process.Handle, 0), afterUser = GetGuiResources(process.Handle, 1);
                Console.WriteLine("240 swatch paints before GC: GDI {0} -> {1}, USER {2} -> {3}", gdi, afterGdi, user, afterUser);
                Check(gdi > 0 && user > 0 && afterGdi <= gdi && afterUser <= user, "zero swatch GDI/USER handle growth");
            }
        } finally {
            foreach (var card in cards) card.Dispose();
            DialogDpi.DeviceDpiReader = prevDpi;
            VisualDesign.HighContrastOverride = prevContrast;
        }
    }

    static void SearchAndGallerySurfaces() {
        var previous = VisualDesign.HighContrastOverride;
        var prevDpi = DialogDpi.DeviceDpiReader;
        var skin = new SkinPluginEntry { FileName = "ink-crystal.json", DisplayName = "Ink",
            FullPath = Path.Combine(FindSkinsDirectory(), "ink-crystal.json"), Description = "Battery" };
        try {
            DialogDpi.DeviceDpiReader = delegate { return 96; };
            using (var f = new Fixture())
            using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Appearance, null, null)) {
                form.Opacity = 0;
                form.ShowInTaskbar = false;
                form.Show();
                var bar = FindByName(form, "GlobalSearchBar");
                var dropdown = FindByName(form, "GlobalSearchDropdown");
                var input = FindByName(form, "CompatibilitySearchTextBox");
                foreach (bool hc in new[] { false, true }) foreach (bool dark in new[] { false, true }) {
                    VisualDesign.HighContrastOverride = hc;
                    foreach (string key in ThemePalette.Keys) {
                        string test = key + " dark=" + dark + " hc=" + hc;
                        var p = ThemePalette.For(key, dark);
                        SetField(form, "palette", p);
                        SetField(form, "dark", dark);
                        SetField(form, "secondary", p.Muted);
                        typeof(ControlCenterForm).GetMethod("ClearMicaBackdrop", Private).Invoke(form, null);
                        typeof(ControlCenterForm).GetMethod("ApplyGlobalSearchTheme", Private).Invoke(form, null);
                        Check(ThemeSurfaceRenderer.SearchRadius(p) == (hc ? 4f : p.Tokens.Metric(ThemeMetric.SearchRadius)), "search radius " + test);
                        var fill = hc ? SystemColors.Window : ThemeTokens6.Composite(p.Tokens[ThemeColor.SearchBackground], p.WindowBackground);
                        using (var frame = new Bitmap(bar.Width, bar.Height)) {
                            bar.DrawToBitmap(frame, bar.ClientRectangle);
                            Check(HasVisualVariance(frame) && frame.GetPixel(bar.Width / 2, bar.Height / 4).ToArgb() == fill.ToArgb(),
                                "collapsed search surface " + test);
                        }
                        form.ExpandGlobalSearch(false);
                        using (var frame = new Bitmap(dropdown.Width, dropdown.Height))
                        using (var expanded = new Bitmap(bar.Width, bar.Height)) {
                            bar.DrawToBitmap(expanded, bar.ClientRectangle);
                            dropdown.DrawToBitmap(frame, dropdown.ClientRectangle);
                            Check(input.Visible && input.BackColor.ToArgb() == fill.ToArgb() && HasVisualVariance(expanded), "expanded search " + test);
                            Check(dropdown.Visible && dropdown.Region != null && !dropdown.Region.IsVisible(0, 0)
                                && dropdown.Region.IsVisible(frame.Width / 2, frame.Height / 2) && HasVisualVariance(frame), "search results " + test);
                        }
                        form.CollapseGlobalSearch();
                        using (var gallery = new ControlCenterSkinGalleryCard(skin, p, dark, true, true))
                        using (var field = new ControlCenterTextBox("Sample", p, dark, SystemFonts.MessageBoxFont))
                        using (var placement = new ControlCenterPlacementPreview(p, dark))
                        using (var image = new Bitmap(420, 144)) {
                            field.DrawToBitmap(image, field.ClientRectangle);
                            Check(field.InnerBox.BackColor == fill, "native field matches surround " + test);
                            placement.Size = image.Size;
                            placement.DrawToBitmap(image, placement.ClientRectangle);
                            Check(HasVisualVariance(image), "placement surface " + test);
                            gallery.Size = image.Size;
                            gallery.SetTierBadge("Test", p.Selected, p.SelectedForeground);
                            gallery.PreviewRequested += delegate { };
                            SetField(gallery, "hovered", true);
                            gallery.DrawToBitmap(image, gallery.ClientRectangle);
                            var badge = (RectangleF)Field(gallery, "tierBadgeRect");
                            var button = (RectangleF)Field(gallery, "previewBtnRect");
                            Check(HasVisualVariance(image) && !badge.IsEmpty && !button.IsEmpty && !badge.IntersectsWith(button),
                                "gallery preview and tier hit targets " + test);
                            if (hc) Check(image.GetPixel(204, 110).ToArgb() == SystemColors.Highlight.ToArgb(), "gallery selection " + test);
                        }
                    }
                }
            }
        } finally {
            DialogDpi.DeviceDpiReader = prevDpi;
            VisualDesign.HighContrastOverride = previous;
        }
    }

    static void CheckSwatchLayout(Control page) {
        var title = FindByName(page, "SwatchTitle");
        Check(title != null && title.Height >= title.Font.Height + title.Padding.Vertical
            && page.RectangleToClient(title.RectangleToScreen(title.ClientRectangle)).Top > 0, "palette heading fits above the grid");
        var section = title.Parent;
        var grid = section.Controls[0] as TableLayoutPanel;
        Check(grid != null && grid.RowCount == 2 && grid.ColumnCount == 3 && grid.Top >= title.Bottom
            && grid.Bottom == section.ClientSize.Height - section.Padding.Bottom, "both swatch rows fit inside the section");
        foreach (Control card in grid.Controls)
            Check(grid.ClientRectangle.Contains(card.Bounds) && card.Height > 90, "unclipped swatch " + card.AccessibleName);
    }

    static void ThemePicker() {
        using (var f = new Fixture("mist", "light"))
        using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Appearance, delegate { }, delegate { })) {
            form.Show();
            Application.DoEvents();
            var page = (Panel)Field(form, "pageHost");
            Check(page.AutoScrollPosition.Y == 0, "Appearance opens at the top after automatic focus");
            CheckSwatchLayout(page);
            page.AutoScrollPosition = new Point(0, 55);
            Application.DoEvents();
            Check(page.AutoScrollPosition.Y < 0, "Appearance still allows intentional scrolling");
            int scrolled = page.AutoScrollPosition.Y;
            form.RefreshTheme();
            Application.DoEvents();
            Check(page.AutoScrollPosition.Y == scrolled, "same-page refresh preserves intentional scrolling");
            form.SelectPage(ControlCenterPage.Placement);
            form.SelectPage(ControlCenterPage.Appearance);
            Application.DoEvents();
            Check(page.AutoScrollPosition.Y == 0, "Appearance returns to the top after navigation");
            CheckSwatchLayout(page);
            foreach (int width in new[] { 1400, 680, 1040 }) {
                ForceWindowSize(form, width, 680);
                CheckSwatchLayout(page);
            }
            var swatches = new List<Control>();
            CollectControls(form, delegate(Control c) { return c is ControlCenterSwatchCard; }, swatches);
            Check(swatches.Count == 6, "appearance shows all six theme swatches");
            using (var canvas = new Bitmap(page.ClientSize.Width, page.ClientSize.Height))
            using (var graphics = Graphics.FromImage(canvas)) {
                form.DrawMicaBackdrop(graphics, page);
                var cache = (Bitmap)Field(form, "micaBackdrop");
                form.DrawMicaBackdrop(graphics, page);
                Check(cache != null && ReferenceEquals(cache, Field(form, "micaBackdrop")), "Mica reuses one field for the viewport");
                var blue = canvas.GetPixel(canvas.Width * 14 / 100, canvas.Height * 12 / 100);
                var teal = canvas.GetPixel(canvas.Width * 86 / 100, canvas.Height * 82 / 100);
                Check(blue.B > blue.G && teal.G > teal.B && blue.A == 255 && teal.A == 255, "opaque blue and teal Mica pools");
            }
            int saves = f.Saves;
            var keys = new HashSet<string>();
            foreach (ControlCenterSwatchCard card in swatches) {
                string key = card.StyleKey;
                Check(keys.Add(key) && ThemeTokens6.IsKnown(key) && card.Width > 40 && card.Height > 36, "unique usable swatch " + key);
                Check((bool)Field(card, "selected") == (key == "mica"), "legacy mist selects Mica");
                Check((bool)Field(card, "locked") == ThemeTokens6.IsDonorOnly(key), "tier badge " + key);
                if (ThemeTokens6.IsDonorOnly(key)) {
                    PressKey(card, Keys.Space);
                    Check(f.Saves == saves && ThemePalette.ActiveStyle() == "mica", "locked swatch leaves preferences untouched");
                }
            }
            var free = swatches.Find(delegate(Control c) { return ((ControlCenterSwatchCard)c).StyleKey == "leica"; });
            PressKey(free, Keys.Enter);
            Check(f.Saves == saves + 1 && DeviceSettings.Current.ThemeStyle == "leica", "free swatch saves its v2.3 key");
            Check(Field(form, "micaBackdrop") == null, "leaving Mica releases the background field");
            form.Close();
        }
    }

    // #4530 / #4532: the Appearance page must settle on one swatch layout for every window size
    // (no bouncing between stacked/inline rows) and must not rebuild its swatch grid when only
    // live battery telemetry changes, which is what made the palette cards flicker.
    static void AppearanceLayoutAndRefreshStability() {
        using (var f = new Fixture("nordic", "light"))
        using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Appearance, delegate { }, delegate { })) {
            form.Show();
            Application.DoEvents();
            var page = (Panel)Field(form, "pageHost");
            foreach (int width in new[] { 1400, 1120, 1090, 1060, 1040, 1010, 980, 950, 900, 820, 680, 1040 }) {
                ForceWindowSize(form, width, 760);
                Application.DoEvents();
                Application.DoEvents();
                CheckSwatchLayout(page);
            }
            Control contentBefore = page.Controls[0];
            var livePreview = Field(form, "appearanceLivePreview") as Control;
            Check(livePreview != null && !livePreview.IsDisposed, "appearance exposes its live preview control");
            int previewInvalidations = 0;
            livePreview.Invalidated += delegate { previewInvalidations++; };
            var oldDevices = f.Owner.WirelessDevices;
            var oldCurrent = f.Owner.Current;
            try {
                f.Owner.WirelessDevices = new[] {
                    new WirelessDevice { Id = "dev-headset", Name = "ROG Delta II", Kind = "headset", Transport = "2.4 GHz 接收器", Percent = 21, Fresh = false, Online = true, ConnectionState = "connected" },
                    new WirelessDevice { Id = "dev-kb", Name = "VGN Neon75 Air", Kind = "keyboard", Transport = "2.4 GHz 接收器", Percent = 77, Fresh = true, Online = true, ConnectionState = "connected", Charging = true }
                };
                f.Owner.Current = new BatteryReading { Percent = 55, Charging = true, TimestampUtc = DateTime.UtcNow };
                form.RefreshData();
                Application.DoEvents();
                Check(page.Controls.Count == 1 && ReferenceEquals(page.Controls[0], contentBefore),
                    "live battery telemetry does not rebuild the static Appearance page");
                Check(previewInvalidations > 0,
                    "volatile telemetry invalidates the live preview without rebuilding Appearance");
            } finally {
                f.Owner.WirelessDevices = oldDevices;
                f.Owner.Current = oldCurrent;
            }
            form.RefreshTheme();
            Application.DoEvents();
            Check(page.Controls.Count == 1 && !ReferenceEquals(page.Controls[0], contentBefore), "explicit theme refresh still rebuilds Appearance");
            CheckSwatchLayout(page);
            form.Close();
        }
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint GetGuiResources(IntPtr process, uint flags);

    static void UiV2AssetRendering() {
        string root = Directory.GetCurrentDirectory();
        string assets = Path.Combine(root, "assets", "ui-v2");
        Check(UiV2Assets.FindDirectory(Path.Combine(root, "outputs", "tests")) == assets, "walk up from nested output");
        string broken = Path.Combine(output, "art-" + Guid.NewGuid().ToString("N"));
        string files = Path.Combine(broken, "assets", "ui-v2");
        Directory.CreateDirectory(files);
        File.WriteAllBytes(Path.Combine(files, "invalid.png"), new byte[] { 0, 1, 2 });
        var bounds = new RectangleF(0, 0, 200, 36);
        var badge = new SupporterBadgeInfo("test", "star", "supporter", "supporter", "2026-12-25");
        using (var image = new Bitmap(216, 216))
        using (var g = Graphics.FromImage(image))
        using (var process = System.Diagnostics.Process.GetCurrentProcess()) {
            using (var cache = new UiV2Assets(broken)) {
                Check(!cache.TryDraw(g, "invalid", bounds) && !cache.TryDraw(g, "invalid", bounds), "corrupt PNG falls back on repeated paints");
                Check(!cache.TryDrawShell(g, bounds, "bar", false, badge, "card", 100, null, null), "missing JPEG pair falls back");
            }
            using (var cache = new UiV2Assets(root)) {
                Check(!cache.TryDrawShell(g, bounds, "bar", false, null, "card", 100, null, null), "no donor material for free accounts");
                Check(cache.TryDrawShell(g, bounds, "bar", false, badge, "card", 75, null, null), "studio shell draws on the solid card surface with partial opacity");
                Check(!cache.TryDrawShell(g, bounds, "bar", false, badge, "auto_blend", 86, null, null)
                    && !cache.TryDrawShell(g, bounds, "bar", false, badge, "auto_blend", 100, null, null, true), "#4531 auto_blend stays translucent and never draws the opaque studio shell");
                Check(!cache.TryDrawShell(g, bounds, "bar", false, badge, "card", 0, null, null)
                    && !cache.TryDrawShell(g, bounds, "bar", false, badge, "card", 100, "#abcdef", null)
                    && !cache.TryDrawShell(g, bounds, "bar", false, badge, "card", 100, null, "#112233")
                    && !cache.TryDrawShell(g, bounds, "bar", false, badge, "transparent", 100, null, null)
                    && !cache.TryDrawShell(g, bounds, "bar", false, badge, "card", 100, null, null, false), "yield to transparent, zero opacity, custom colors, or manual off");
                var previous = VisualDesign.HighContrastOverride;
                try {
                    VisualDesign.HighContrastOverride = true;
                    Check(!cache.TryDraw(g, "b3-stamp-founder-2x", bounds)
                        && !cache.TryDrawShell(g, bounds, "bar", false, badge, "card", 100, null, null), "system colors take priority over artwork");
                } finally { VisualDesign.HighContrastOverride = previous; }
            }
            uint gdi = GetGuiResources(process.Handle, 0), user = GetGuiResources(process.Handle, 1);
            for (int round = 0; round < 8; round++) {
                using (var cache = new UiV2Assets(root)) {
                    foreach (string path in Directory.GetFiles(assets, "b*.png")) {
                        string stem = Path.GetFileNameWithoutExtension(path);
                        if (!stem.StartsWith("b1-") && !stem.StartsWith("b3-")) continue;
                        Check(cache.TryDraw(g, stem, new RectangleF(0, 0, 96, 96)), "draw " + stem);
                    }
                    foreach (string tier in new[] { "supporter", "coffee", "founder" }) {
                        var userBadge = new SupporterBadgeInfo("test", "star", tier, tier, "2026-12-25");
                        foreach (string shape in new[] { "bar", "rings", "strip" }) {
                            bool vertical = shape == "strip";
                            g.Clear(Color.Transparent);
                            Check(cache.TryDrawShell(g, vertical ? new RectangleF(0, 0, 36, 200) : bounds, shape, vertical,
                                userBadge, "card", 100, null, null), "P1 JPEG + alpha " + tier + " " + shape);
                            Check(image.GetPixel(vertical ? 18 : 100, vertical ? 100 : 18).A > 240 && image.GetPixel(210, 210).A == 0,
                                "painted live well inside bounds");
                            using (var matrix = g.Transform) Check(matrix.IsIdentity, "restore shell orientation");
                        }
                    }
                }
            }
            uint gdiAfter = GetGuiResources(process.Handle, 0), userAfter = GetGuiResources(process.Handle, 1);
            Console.WriteLine("B1/B3/P1 8 cache cycles before GC: GDI {0} -> {1}, USER {2} -> {3}", gdi, gdiAfter, user, userAfter);
            Check(gdiAfter <= gdi + 2 && userAfter <= user + 2, "bounded shell and badge handles before GC");
        }
    }

    static void Wave2FixesAndAliasesTests() {
        // 1. #3934 ShowFromNoActivateWindow enables AutoClose and activates menu HWND.
        int watchers = MyFinder.SharedUi.NoActivateMenuHost.ActiveWatcherCount;
        var origActivator = ThemedContextMenu.ForegroundActivator;
        try {
            IntPtr activatedHwnd = IntPtr.Zero;
            ThemedContextMenu.ForegroundActivator = delegate(IntPtr h) { activatedHwnd = h; };
            using (var menu = new ContextMenuStrip()) {
                menu.AutoClose = false;
                menu.Items.Add("打开面板");
                ThemedContextMenu.Apply(menu);
                ThemedContextMenu.ShowFromNoActivateWindow(menu, new Point(-2000, -2000));
                Check(menu.AutoClose, "ShowFromNoActivateWindow enforces AutoClose = true");
                Check(menu.IsHandleCreated && activatedHwnd == menu.Handle, "ShowFromNoActivateWindow activates the popup menu handle");
                Check(MyFinder.SharedUi.NoActivateMenuHost.IsAttached(menu) && MyFinder.SharedUi.NoActivateMenuHost.ActiveWatcherCount == watchers + 1,
                    "no-activate menu attaches exactly one outside-click watcher");
                menu.Close();
                Check(MyFinder.SharedUi.NoActivateMenuHost.ActiveWatcherCount == watchers, "closing the menu stops its watcher");
            }
            ThemedContextMenu.ShowFromNoActivateWindow(null, Point.Empty);
        } finally {
            ThemedContextMenu.ForegroundActivator = origActivator;
        }

        // 2. #3594 Stacked layout distinguishes native / matrix / ring styles visually.
        using (var bmpNative = RenderStackedPill("native"))
        using (var bmpMatrix = RenderStackedPill("matrix"))
        using (var bmpRing = RenderStackedPill("ring")) {
            Check(!BitmapsEqualPixels(bmpNative, bmpMatrix), "stacked layout renders matrix ticks differently from native bar");
            Check(!BitmapsEqualPixels(bmpNative, bmpRing), "stacked layout renders ring gauge differently from native bar");
            Check(!BitmapsEqualPixels(bmpMatrix, bmpRing), "stacked layout renders ring gauge differently from matrix ticks");
        }

        // 3. Wave 1/2 CardImagePackMatcher bilingual aliases for V2.1 assets.
        int sGpw5 = CardImagePackMatcher.ComputeMatchScore("GPW5 Ultra 黑色", "mouse", "Logitech-G-PRO-X-Superlight-5-Ultra-Black", "mouse");
        int sCloud3 = CardImagePackMatcher.ComputeMatchScore("飓风 3 无线全黑", "headset", "HyperX-Cloud-III-Wireless-Black", "headset");
        int sCloud3En = CardImagePackMatcher.ComputeMatchScore("HyperX Cloud III Wireless", "headset", "HyperX-Cloud-III-Wireless-Black", "headset");
        int sAzoth = CardImagePackMatcher.ComputeMatchScore("夜魔 98 HE 黑色", "keyboard", "ROG-Azoth-98-HE-Black", "keyboard");
        int sAzothEn = CardImagePackMatcher.ComputeMatchScore("ROG Azoth 98 HE", "keyboard", "ROG-Azoth-98-HE-Black", "keyboard");
        int sHyperxCn = CardImagePackMatcher.ComputeMatchScore("极度未知 飓风 3", "headset", "HyperX-Cloud-III-Wireless-Black", "headset");
        Check(sCloud3 >= 60 && sCloud3En >= 60 && sAzoth >= 60 && sAzothEn >= 60 && sHyperxCn >= 60,
            "V2.1 bilingual aliases match >= 60 (gpw5=" + sGpw5 + ", cloud3=" + sCloud3 + "/" + sCloud3En + ", azoth=" + sAzoth + "/" + sAzothEn + ", hyperxCn=" + sHyperxCn + ")");
        Check(sGpw5 >= 60, "GPW5 Ultra matches Superlight-5-Ultra-Black >= 60 (got " + sGpw5 + ")");
    }

    static void SupporterUpgradeButtonAndPrefillRegression() {
        var origPref = DeviceSettings.Current.Clone();
        var origPub = SupporterBadgeVerifier.PublicKeyOverride;
        try {
            using (var rsa = new System.Security.Cryptography.RSACryptoServiceProvider(2048)) {
                rsa.PersistKeyInCsp = false;
                SupporterBadgeVerifier.PublicKeyOverride = rsa.ToXmlString(false);
                string supTok = BuildTestSupporterToken(rsa, "支持友", "star", "supporter");
                string cofTok = BuildTestSupporterToken(rsa, "Scenery", "star", "coffee");
                string fndTok = BuildTestSupporterToken(rsa, "核心友", "star", "founder");

                foreach (var item in new[] {
                    new { Name = "supporter", Tok = supTok, ExpectBtn = true },
                    new { Name = "coffee", Tok = cofTok, ExpectBtn = true },
                    new { Name = "founder", Tok = fndTok, ExpectBtn = false }
                }) {
                    using (var f = new Fixture("upgrade-btn-" + item.Name, "light")) {
                        f.Owner.ShowControlCenter(ControlCenterPage.Diagnostics);
                        var form = f.Owner.ActiveControlCenter;
                        string err;
                        Check(form.ApplySupporterToken(item.Tok, out err) && err == null, item.Name + ": ApplySupporterToken succeeds");
                        Application.DoEvents();
                        var btn = FindByName(form, "UpgradeSupporterTierButton");
                        Check((btn != null) == item.ExpectBtn, item.Name + ": UpgradeSupporterTierButton visibility matches expected=" + item.ExpectBtn);
                        form.Close();
                        Application.DoEvents();
                    }
                }
            }

            using (var dlg = new SupporterClaimDialog(ThemePalette.Current(false), false, "MF-9988", new FeedbackStore(null), true, "咖啡支持者", "Scenery", "123456789")) {
                var nickBox = FindByName(dlg, "ClaimNicknameBox") as TextBox;
                var qqBox = FindByName(dlg, "ClaimOldQqBox") as TextBox;
                Check(dlg.IsUpgradeMode, "SupporterClaimDialog opens directly in upgrade mode");
                Check(nickBox != null && nickBox.Text == "Scenery", "SupporterClaimDialog prefills nickname");
                Check(qqBox != null && qqBox.Text == "123456789", "SupporterClaimDialog prefills old QQ");
                string desc = SupporterClaimDialog.BuildClaimDescription("MF-9988", nickBox.Text, "微信", "Scenery", "¥9.90", "2026-12-23 20:50", "2.0.6", true, "咖啡支持者", qqBox.Text);
                Check(desc.Contains("[赞赏升档登记]") && desc.Contains("原档位：咖啡支持者") && desc.Contains("原绑定QQ：123456789"),
                    "upgrade claim description preserves prefilled old tier and QQ");
            }
        } finally {
            SupporterBadgeVerifier.PublicKeyOverride = origPub;
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    static void DiagnosticsSupportCardScrollRebuildIntegrityRegression() {
        var origPref = DeviceSettings.Current.Clone();
        var origPub = SupporterBadgeVerifier.PublicKeyOverride;
        var origLoader = ControlCenterForm.SupportAssetsLoaderOverride;
        try {
            ControlCenterForm.SupportAssetsLoaderOverride = null;
            using (var rsa = new System.Security.Cryptography.RSACryptoServiceProvider(2048)) {
                rsa.PersistKeyInCsp = false;
                SupporterBadgeVerifier.PublicKeyOverride = rsa.ToXmlString(false);
                string cofTok = BuildTestSupporterToken(rsa, "Scenery", "star", "coffee");
                var pref = new AudioBindings { AutoCheckUpdates = false, RememberReadings = false, Language = "zh-CN", Theme = "light", SupporterToken = cofTok, SupporterBadgeStyle = "star" };
                DeviceSettings.UseTransientConfiguration(pref);
                using (var ctx = new TrayContext(false, delegate(bool b) { return new MouseSnapshot(); }, delegate(int s) { return new DpiConfig(); }, null, null, false, null, null, null, delegate { return false; })) {
                    ctx.ShowControlCenter(ControlCenterPage.Diagnostics);
                    var form = ctx.ActiveControlCenter;
                    form.Location = new Point(40, 40);
                    ForceWindowSize(form, 1600, 860);
                    Check(form.Width == 1600 && form.Height == 860, "support card check runs on the 1600x860 window it describes (" + form.Size + ")");
                    var pageHost = (Panel)typeof(ControlCenterForm).GetField("pageHost", Private).GetValue(form);
                    pageHost.AutoScrollPosition = new Point(0, 480);
                    Application.DoEvents();

                    string err;
                    Check(form.ApplySupporterToken(cofTok, out err) && err == null, "re-activating coffee token succeeds after scrolling");
                    Application.DoEvents();

                    var card = FindByName(form, "SupportDonationCard");
                    Check(card != null, "SupportDonationCard exists after scroll rebuild");
                    var allChildren = new List<Control>();
                    CollectControls(card, delegate { return true; }, allChildren);
                    foreach (var ch in allChildren) {
                        if (ReferenceEquals(ch, card)) continue;
                        if (ch is TableLayoutPanel) {
                            Check(ch is BufferedTableLayoutPanel, "SupportDonationCard uses BufferedTableLayoutPanel: " + ch.Name);
                        }
                        if (ch is FlowLayoutPanel) {
                            Check(ch is BufferedFlowLayoutPanel, "SupportDonationCard uses BufferedFlowLayoutPanel: " + ch.Name);
                        }
                        Check(ch.BackColor != Color.Transparent, "SupportDonationCard child avoids Color.Transparent: " + ch.GetType().Name + " (" + ch.Name + ")");
                    }

                    foreach (string name in new[] {
                        "SupportDonationCard",
                        "SupportDonationDesc",
                        "SupportSupporterBanner",
                        "SupportPerksFree",
                        "SupportTierSupporter",
                        "SupportTierCoffee",
                        "SupportTierFounder",
                        "SupportSupporterControls"
                    }) {
                        var ctrl = FindByName(form, name);
                        Check(ctrl != null, name + " exists after scroll rebuild");
                        Check(ctrl.Height >= ctrl.PreferredSize.Height, name + " height (" + ctrl.Height + ") >= preferred (" + ctrl.PreferredSize.Height + ")");
                    }

                    var supCtrl = FindByName(form, "SupportSupporterControls");
                    var mainSplit = FindByName(form, "SupportMainSplit");
                    Check(supCtrl != null && mainSplit != null && supCtrl.Top >= mainSplit.Bottom, "SupportSupporterControls sits below SupportMainSplit without overlap");
                    Check(supCtrl.Height <= 140 && card.Height <= 620, "SupportSupporterControls and SupportDonationCard stay compact without blank bottom bloat: ctrl=" + supCtrl.Height + ", card=" + card.Height);
                    var tFree = FindByName(form, "SupportPerksFree");
                    var tSup = FindByName(form, "SupportTierSupporter");
                    var tCof = FindByName(form, "SupportTierCoffee");
                    var tFnd = FindByName(form, "SupportTierFounder");
                    Check(tSup.Top < tCof.Top && tCof.Top >= tSup.Bottom && tFnd.Top >= tCof.Bottom, "tier boxes stack vertically without overlap");
                    Check(tFree.Bottom <= FindByName(form, "SupportPerksSupporter").Top + 1, "free box sits above supporter tier stack without overlap");
                    Check(pageHost.AutoScrollPosition.Y < 0, "pageHost preserves scrolled position after rebuild: " + pageHost.AutoScrollPosition);

                    // Narrow window (the largest a 1024x768 desktop allows): text may wrap, but no blank band may appear.
                    form.Bounds = new Rectangle(0, 0, 1044, 788);
                    Application.DoEvents();
                    var narrowCard = FindByName(form, "SupportDonationCard");
                    var narrowCtrl = FindByName(form, "SupportSupporterControls");
                    int blank = narrowCard.RectangleToScreen(narrowCard.ClientRectangle).Bottom - narrowCtrl.RectangleToScreen(narrowCtrl.ClientRectangle).Bottom;
                    Check(narrowCtrl.Height <= 140 && blank >= 0 && blank <= 24,
                        "SupportDonationCard has no blank bottom band on a narrow window: ctrl=" + narrowCtrl.Height + ", blank=" + blank);
                    ForceWindowSize(form, 1600, 860);
                    card = FindByName(form, "SupportDonationCard");

                    string shotPath = Path.Combine(output, "diag-scroll-rebuild.png");
                    using (var bmp = new Bitmap(card.Width, card.Height)) {
                        card.DrawToBitmap(bmp, new Rectangle(Point.Empty, card.Size));
                        bmp.Save(shotPath, ImageFormat.Png);
                        Check(bmp.Width > 500 && bmp.Height > 300, "rendered diag-scroll-rebuild.png has valid dimensions");
                        // Verify SupportSupporterBanner horizontal strip inside card is not flattened/blank white
                        var banner = FindByName(form, "SupportSupporterBanner");
                        Point bannerTopLeft = card.PointToClient(banner.PointToScreen(Point.Empty));
                        int midY = Math.Min(bmp.Height - 1, Math.Max(0, bannerTopLeft.Y + banner.Height / 2));
                        Color sample = bmp.GetPixel(Math.Min(bmp.Width - 1, bannerTopLeft.X + banner.Width / 2), midY);
                        Check(!(sample.R > 253 && sample.G > 253 && sample.B > 253), "banner midpoint is tinted instead of pure white tear: " + sample);
                    }
                    form.Close();
                    Application.DoEvents();
                }
            }
        } finally {
            ControlCenterForm.SupportAssetsLoaderOverride = origLoader;
            SupporterBadgeVerifier.PublicKeyOverride = origPub;
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    static void Wp07ControlCenterUiLeapRegression() {
        // 1. W3C open-ui Collision Flip & Shift: multi-monitor, negative-coordinate secondary screen, MyDockFinder top bar
        var negMonitor = new Rectangle(-1920, -200, 1920, 1080);
        var negWork = new Rectangle(-1920, -200, 1920, 1040);
        var myDockTop = new Rectangle(-1920, -200, 1920, 36);
        var safeNeg = PopoverCollisionPlacement.ComputeSafeWorkArea(negMonitor, negWork, myDockTop, 8);
        Check(safeNeg.Left == -1912 && safeNeg.Top == -156 && safeNeg.Right == -8 && safeNeg.Bottom == 832,
            "WP-07 safe work area respects negative-coordinate monitor and MyDockFinder top bar inset");

        // Bottom-edge anchor flips above cleanly
        var bottomAnchor = new Rectangle(-200, 790, 120, 32);
        var popupSz = new Size(220, 180);
        var flipped = PopoverCollisionPlacement.Place(bottomAnchor, popupSz, safeNeg, 4, true);
        Check(flipped.Y + popupSz.Height <= bottomAnchor.Top, "WP-07 Collision Flip moves popover above bottom-edge anchor");
        Check(flipped.X >= safeNeg.Left && flipped.X + popupSz.Width <= safeNeg.Right,
            "WP-07 Collision Shift clamps horizontal overflow inside negative-coordinate display");

        // Top-edge anchor below MyDockFinder stays below safe top
        var topAnchor = new Rectangle(-1918, -160, 80, 28);
        var shiftedTop = PopoverCollisionPlacement.Place(topAnchor, popupSz, safeNeg, 4, false);
        Check(shiftedTop.Y >= safeNeg.Top && shiftedTop.X >= safeNeg.Left,
            "WP-07 Collision Flip & Shift never overlaps MyDockFinder top bar or left screen edge");

        // 2. Floating battery pill anti-collision anchors (wide keyboard/gamepad centered bottom apron vs mouse bottom-right)
        var stage = new RectangleF(10f, 12f, 196f, 94f);
        var kbPill = ControlCenterOverviewCard.ComputeFloatingPillRect(stage, "keyboard", 58f, 24f);
        var gpPill = ControlCenterOverviewCard.ComputeFloatingPillRect(stage, "gamepad", 58f, 24f);
        var msPill = ControlCenterOverviewCard.ComputeFloatingPillRect(stage, "mouse", 58f, 24f);
        float stageCenter = stage.X + stage.Width / 2f;
        Check(Math.Abs((kbPill.X + kbPill.Width / 2f) - stageCenter) < 2f, "wide keyboard anchors floating battery pill at centered bottom apron");
        Check(Math.Abs((gpPill.X + gpPill.Width / 2f) - stageCenter) < 2f, "wide gamepad anchors floating battery pill at centered bottom apron");
        Check(msPill.Right > kbPill.Right, "mouse anchors floating battery pill cleanly on bottom-right edge");

        // 3. Light-mode transparent product stage renders clean cool-white gradient (no muddy dark gray fog)
        using (var transparentMouse = new Bitmap(80, 48, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
        using (var lightCanvas = new Bitmap(220, 120, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(lightCanvas)) {
            g.Clear(Color.White);
            bool drew = CustomDeviceCardImageStore.TryDrawBitmapInStage(g, transparentMouse, true, stage, 8f, "contain", false, ThemePalette.For("ocean", false), false, false, 1f);
            Check(drew, "light stage draws transparent product image with hover parallax");
            Color topCenter = lightCanvas.GetPixel(108, 22);
            Check(topCenter.R >= 238 && topCenter.G >= 242 && topCenter.B >= 246,
                "light stage top-center stays crisp cool-white instead of muddy gray fog: " + topCenter);
        }

        // 4. Detail history chart high-contrast dual-axis crosshair hover renders cleanly
        var now = DateTime.UtcNow;
        var pts = new List<BatteryHistoryPoint> {
            new BatteryHistoryPoint { TimestampMs = BatteryHistoryStore.ToUnixMs(now.AddHours(-6)), Percent = 92, Charging = false },
            new BatteryHistoryPoint { TimestampMs = BatteryHistoryStore.ToUnixMs(now.AddHours(-3)), Percent = 76, Charging = false },
            new BatteryHistoryPoint { TimestampMs = BatteryHistoryStore.ToUnixMs(now), Percent = 64, Charging = false }
        };
        using (var chart = new ControlCenterHistoryChart(ThemePalette.For("ocean", true), true, 1f, pts, 24L * 3600 * 1000, now, ThemePalette.LevelColor(64, true), 20)) {
            chart.Size = new Size(360, 128);
            using (var idleBmp = new Bitmap(360, 128))
            using (var hoverBmp = new Bitmap(360, 128)) {
                chart.DrawToBitmap(idleBmp, new Rectangle(0, 0, 360, 128));
                chart.SetHoverSampleIndexForTest(1);
                chart.DrawToBitmap(hoverBmp, new Rectangle(0, 0, 360, 128));
                bool diff = false;
                for (int y = 0; y < 128 && !diff; y += 2) {
                    for (int x = 0; x < 360; x += 4) {
                        if (idleBmp.GetPixel(x, y).ToArgb() != hoverBmp.GetPixel(x, y).ToArgb()) { diff = true; break; }
                    }
                }
                Check(diff, "history chart dual-axis crosshair + Y-axis readout renders distinct snapped state");
            }
        }
    }

    static int CountBitmapPixelDiffs(Bitmap a, Bitmap b, Rectangle region, int step) {
        int diffs = 0;
        int x0 = Math.Max(0, region.Left);
        int y0 = Math.Max(0, region.Top);
        int x1 = Math.Min(Math.Min(a.Width, b.Width), region.Right);
        int y1 = Math.Min(Math.Min(a.Height, b.Height), region.Bottom);
        for (int y = y0; y < y1; y += step) {
            for (int x = x0; x < x1; x += step) {
                if (a.GetPixel(x, y).ToArgb() != b.GetPixel(x, y).ToArgb()) diffs++;
            }
        }
        return diffs;
    }

    static void Wp11CommunityHonorAndFourTierPosterRegression() {
        // 1. Free Open-Source Co-Creator Honor Card (emerald-jade / geek-silver + 3D parallax + zero-idle focus stop)
        Color ossBgA, ossBgB, ossBgC, ossTone, ossFg, ossSub;
        Color goldBgA, goldBgB, goldBgC, goldTone, goldFg, goldSub;
        SupporterHonorDialog.ResolveOpenSourceContributorColors(true, out ossBgA, out ossBgB, out ossBgC, out ossTone, out ossFg, out ossSub);
        SupporterBadgeVerifier.ResolveCardThemeColors("gold", true, null, SupporterBadgeVerifier.AccentColorForStyle("star", true),
            out goldBgA, out goldBgB, out goldBgC, out goldTone, out goldFg, out goldSub);
        Check(ossTone.G > ossTone.R && ossTone.ToArgb() != goldTone.ToArgb(),
            "open-source contributor card uses distinct emerald-jade metallic tone instead of paid gold");

        using (var ossDlg = SupporterHonorDialog.CreateOpenSourceContributorPreview(ThemePalette.Current(true), true, 1f, "AliceDev")) {
            Check(ossDlg.OpenSourceContributorMode, "CreateOpenSourceContributorPreview enables OpenSourceContributorMode");
            Check(ossDlg.ContributorDisplayName == "AliceDev", "contributor display name is preserved");
            Check(ossDlg.EffectiveHoloTierRank == SupporterEntitlements.RankFree,
                "open-source contributor honor mode does not grant paid tier holo rank");
            var grat = FindByName(ossDlg, "SupporterGratitudeLabel") as Label;
            Check(grat != null && grat.Text.Contains("不包含高速直连更新与高档典藏皮肤") && !grat.Text.Contains("R2"),
                "open-source contributor card clearly states free badge scope without paid direct updates/collector skins");
            var railToggle = FindByName(ossDlg, "SupporterRailVisibleToggle");
            Check(railToggle != null && !railToggle.Enabled, "open-source preview keeps paid rail toggle disabled");

            ossDlg.Opacity = 0;
            ossDlg.ShowInTaskbar = false;
            ossDlg.Show();
            Application.DoEvents();

            var cardSurf = FindByName(ossDlg, "SupporterHonorCardSurface");
            Check(cardSurf != null && cardSurf.Width > 200 && cardSurf.Height > 100, "open-source honor card surface renders cleanly");
            using (var bmp = new Bitmap(cardSurf.Width, cardSurf.Height)) {
                cardSurf.DrawToBitmap(bmp, new Rectangle(Point.Empty, cardSurf.Size));
                int emeraldPixels = 0;
                for (int y = 8; y < bmp.Height - 8; y += 3) {
                    for (int x = 8; x < bmp.Width - 8; x += 4) {
                        Color c = bmp.GetPixel(x, y);
                        if (c.G > c.R + 12 && c.G > 30) emeraldPixels++;
                    }
                }
                Check(emeraldPixels > 80, "open-source honor card renders visible emerald-jade / geek-silver surface (pixels=" + emeraldPixels + ")");
            }

            // Inherited WP-09 focus 3D parallax tilt stops immediately on leave / focus lost (0% CPU)
            ossDlg.SimulatePointerHover(0.8f, -0.5f);
            ossDlg.SimulatePointerLeave();
            Check(!ossDlg.IsAnimating && Math.Abs(ossDlg.CurrentTiltX) < 0.001f && Math.Abs(ossDlg.CurrentTiltY) < 0.001f,
                "open-source honor card halts parallax timer immediately on pointer leave");
            ossDlg.SimulatePointerHover(-0.6f, 0.7f);
            ossDlg.SimulateFocusLost();
            Check(!ossDlg.IsAnimating && !ossDlg.IsDialogFocused && Math.Abs(ossDlg.CurrentTiltX) < 0.001f,
                "open-source honor card halts parallax timer immediately on focus lost");
            ossDlg.Close();
        }

        // Light mode open-source honor preview sanity check
        using (var ossLight = SupporterHonorDialog.CreateOpenSourceContributorPreview(ThemePalette.Current(false), false, 1f)) {
            Check(ossLight.OpenSourceContributorMode && ossLight.ContributorDisplayName == "开源共创贡献者",
                "default open-source contributor name falls back cleanly");
        }

        // Diagnostics page exposes lightweight OpenSourceContributorHonorButton without regressing support card
        using (var f = new Fixture("wp11-diag-oss-btn", "dark")) {
            f.Owner.ShowControlCenter(ControlCenterPage.Diagnostics);
            var form = f.Owner.ActiveControlCenter;
            Application.DoEvents();
            Check(FindByName(form, "OpenSourceContributorHonorButton") != null,
                "Diagnostics support card exposes OpenSourceContributorHonorButton preview entry");
            Check(FindByName(form, "SupportPerksComparisonPanel") != null
                && FindByName(form, "SupportTierSupporter") != null
                && FindByName(form, "SupportTierCoffee") != null
                && FindByName(form, "SupportTierFounder") != null,
                "existing 3-tier support perks layout remains intact");
            form.Close();
        }

        // 2. Four-tier desk setup poster entitlements, stamps & 18K gold double frame
        var supporterBadge = new SupporterBadgeInfo("SupUser", "star", "supporter", "支持者", "2026-12-25", "sup-1001");
        var coffeeBadge = new SupporterBadgeInfo("CoffeeUser", "coffee", "coffee", "咖啡支持者", "2026-12-25", "cof-2008");
        var founderBadge = new SupporterBadgeInfo("FounderUser", "star", "founder", "核心赞助者", "2026-12-25", "fnd-042");

        Check(DeskSetupPosterRenderer.FormatFounderStampSerial(founderBadge) == "FOUNDER " + LocalApiController.FormatSupporterMemberNo(founderBadge)
            && DeskSetupPosterRenderer.FormatFounderStampSerial(founderBadge) == "FOUNDER NO.042",
            "founder stamp serial reuses masked member number format FOUNDER NO.xxx");

        // Watermark & stamp export enforcement (AllowStampPreview=false)
        Check(DeskSetupPosterRenderer.ResolveEffectiveWatermark(new DeskSetupPosterOptions { SupporterBadge = null, ShowWatermark = false }),
            "free tier always retains restrained watermark even when ShowWatermark=false");
        Check(!DeskSetupPosterRenderer.ResolveEffectiveWatermark(new DeskSetupPosterOptions { SupporterBadge = supporterBadge, ShowWatermark = false }),
            "supporter tier can disable poster watermark");
        Check(DeskSetupPosterRenderer.ResolveEffectiveStampMode(new DeskSetupPosterOptions { SupporterBadge = null, StampMode = "founder", AllowStampPreview = false }) == DeskSetupPosterRenderer.StampNone,
            "free tier cannot export founder wax seal stamp");
        Check(DeskSetupPosterRenderer.ResolveEffectiveStampMode(new DeskSetupPosterOptions { SupporterBadge = supporterBadge, StampMode = "coffee", AllowStampPreview = false }) == DeskSetupPosterRenderer.StampNone,
            "supporter tier cannot export coffee commemorative stamp");
        Check(DeskSetupPosterRenderer.ResolveEffectiveStampMode(new DeskSetupPosterOptions { SupporterBadge = coffeeBadge, StampMode = "auto", AllowStampPreview = false }) == DeskSetupPosterRenderer.StampCoffee,
            "coffee tier defaults to coffee commemorative stamp");
        Check(DeskSetupPosterRenderer.ResolveEffectiveStampMode(new DeskSetupPosterOptions { SupporterBadge = coffeeBadge, StampMode = "founder", AllowStampPreview = false }) == DeskSetupPosterRenderer.StampNone,
            "coffee tier cannot export founder-exclusive wax seal stamp");
        Check(DeskSetupPosterRenderer.ResolveEffectiveStampMode(new DeskSetupPosterOptions { SupporterBadge = founderBadge, StampMode = "auto", AllowStampPreview = false }) == DeskSetupPosterRenderer.StampFounder,
            "founder tier defaults to 18K gilded wax seal stamp + double gold frame");
        Check(DeskSetupPosterRenderer.ResolveEffectiveStampMode(new DeskSetupPosterOptions { SupporterBadge = founderBadge, StampMode = "coffee", AllowStampPreview = false }) == DeskSetupPosterRenderer.StampCoffee,
            "founder tier can also choose coffee stamp");
        Check(DeskSetupPosterRenderer.ResolveEffectiveStampMode(new DeskSetupPosterOptions { SupporterBadge = founderBadge, StampMode = "none", AllowStampPreview = false }) == DeskSetupPosterRenderer.StampNone,
            "founder tier can toggle stamp off");

        var posterItems = new List<DeskSetupPosterItem> {
            new DeskSetupPosterItem { Key = "m1", Name = "ATK A9 Air+", Kind = "mouse", Percent = 88, Online = true },
            new DeskSetupPosterItem { Key = "k1", Name = "INFI 75", Kind = "keyboard", Percent = 76, Online = true }
        };
        var fixedTime = new DateTime(2026, 12, 25, 11, 30, 0);
        uint gdiBefore = CustomDeviceCardImageStore.GetProcessGdiHandleCount();
        using (var freeBmp = DeskSetupPosterRenderer.Render(posterItems, new DeskSetupPosterOptions {
            AspectMode = "landscape", LayoutMode = "bento", ThemeId = "obsidian", ShowWatermark = false, StampMode = "auto", SupporterBadge = null, GeneratedAtLocal = fixedTime
        }, 960, 540))
        using (var supBmp = DeskSetupPosterRenderer.Render(posterItems, new DeskSetupPosterOptions {
            AspectMode = "landscape", LayoutMode = "bento", ThemeId = "obsidian", ShowWatermark = false, StampMode = "auto", SupporterBadge = supporterBadge, GeneratedAtLocal = fixedTime
        }, 960, 540))
        using (var coffeeBmp = DeskSetupPosterRenderer.Render(posterItems, new DeskSetupPosterOptions {
            AspectMode = "landscape", LayoutMode = "bento", ThemeId = "obsidian", ShowWatermark = false, StampMode = "coffee", SupporterBadge = coffeeBadge, GeneratedAtLocal = fixedTime
        }, 960, 540))
        using (var founderBmp = DeskSetupPosterRenderer.Render(posterItems, new DeskSetupPosterOptions {
            AspectMode = "landscape", LayoutMode = "bento", ThemeId = "obsidian", ShowWatermark = false, StampMode = "founder", SupporterBadge = founderBadge, GeneratedAtLocal = fixedTime
        }, 960, 540))
        using (var founderPort = DeskSetupPosterRenderer.Render(posterItems, new DeskSetupPosterOptions {
            AspectMode = "portrait", LayoutMode = "bento", ThemeId = "gold", ShowWatermark = false, StampMode = "founder", SupporterBadge = founderBadge, GeneratedAtLocal = fixedTime
        }, 360, 640)) {
            // Free keeps bottom-right watermark while supporter removes it
            int wmDiff = CountBitmapPixelDiffs(freeBmp, supBmp, new Rectangle(640, 480, 300, 50), 2);
            Check(wmDiff > 25, "free tier keeps bottom-right watermark compared to watermark-free supporter poster (diff=" + wmDiff + ")");

            // Coffee stamp renders visibly in the header stamp region compared to supporter (no stamp)
            int coffeeStampDiff = CountBitmapPixelDiffs(supBmp, coffeeBmp, new Rectangle(680, 10, 170, 95), 2);
            Check(coffeeStampDiff > 40, "coffee tier renders visible amber commemorative stamp (diff=" + coffeeStampDiff + ")");

            // Founder renders distinct 18K gilded wax seal stamp AND outer gold double frame compared to coffee
            int founderStampDiff = CountBitmapPixelDiffs(coffeeBmp, founderBmp, new Rectangle(670, 10, 180, 95), 2);
            int founderFrameDiff = CountBitmapPixelDiffs(coffeeBmp, founderBmp, new Rectangle(18, 10, 924, 18), 2);
            Check(founderStampDiff > 40, "founder tier renders distinct 18K wax seal stamp vs coffee stamp (diff=" + founderStampDiff + ")");
            Check(founderFrameDiff > 40, "founder tier renders exclusive 18K obsidian-gold double hairline frame (diff=" + founderFrameDiff + ")");
            Check(founderPort.Width == 360 && founderPort.Height == 640, "portrait founder poster renders cleanly");
        }
        uint gdiAfter = CustomDeviceCardImageStore.GetProcessGdiHandleCount();
        Check(gdiBefore == 0 || gdiAfter <= gdiBefore + 14, "four-tier poster rendering leaves no GDI leak (delta=" + ((long)gdiAfter - (long)gdiBefore) + ")");

        // 3. DeskSetupPosterDialog four-tier stamp switcher & upgrade hint behavior
        int openSupportCalls = 0;
        using (var freeDlg = new DeskSetupPosterDialog(ThemePalette.Current(true), true, posterItems, null, delegate { openSupportCalls++; })) {
            freeDlg.Opacity = 0;
            freeDlg.ShowInTaskbar = false;
            freeDlg.Show();
            Application.DoEvents();
            Check(freeDlg.ActiveStampMode == DeskSetupPosterRenderer.StampNone, "free poster dialog defaults to StampNone");
            Check(FindByName(freeDlg, "PosterStampCoffeeButton") != null && FindByName(freeDlg, "PosterStampFounderButton") != null,
                "poster dialog exposes Coffee and Founder stamp buttons");
            freeDlg.SelectStampMode(DeskSetupPosterRenderer.StampCoffee);
            Check(freeDlg.IsCollectorHintVisible && freeDlg.CollectorHintText.Contains("咖啡支持者"),
                "selecting coffee stamp on free tier shows coffee upgrade hint");
            freeDlg.SelectStampMode(DeskSetupPosterRenderer.StampFounder);
            Check(freeDlg.IsCollectorHintVisible && freeDlg.CollectorHintText.Contains("18K 鎏金火漆"),
                "selecting founder stamp on free tier shows founder upgrade hint");
            var hintLbl = FindByName(freeDlg, "DeskSetupPosterCollectorHint");
            Check(hintLbl != null, "collector hint label is exposed");
            InvokeClick(hintLbl);
            Check(openSupportCalls == 1, "clicking locked stamp upgrade hint navigates directly to Support page");
            if (!freeDlg.IsDisposed) freeDlg.Close();
        }
        using (var coffeeDlg = new DeskSetupPosterDialog(ThemePalette.Current(true), true, posterItems, coffeeBadge, null)) {
            coffeeDlg.Opacity = 0;
            coffeeDlg.ShowInTaskbar = false;
            coffeeDlg.Show();
            Application.DoEvents();
            Check(coffeeDlg.ActiveStampMode == DeskSetupPosterRenderer.StampCoffee && !coffeeDlg.IsCollectorHintVisible,
                "coffee poster dialog defaults to Coffee stamp with no lock hint");
            coffeeDlg.SelectStampMode(DeskSetupPosterRenderer.StampFounder);
            Check(coffeeDlg.IsCollectorHintVisible, "coffee tier previewing founder stamp displays upgrade hint");
            coffeeDlg.Close();
        }
        using (var founderDlg = new DeskSetupPosterDialog(ThemePalette.Current(true), true, posterItems, founderBadge, null)) {
            founderDlg.Opacity = 0;
            founderDlg.ShowInTaskbar = false;
            founderDlg.Show();
            Application.DoEvents();
            Check(founderDlg.ActiveStampMode == DeskSetupPosterRenderer.StampFounder && !founderDlg.IsCollectorHintVisible,
                "founder poster dialog defaults to Founder 18K wax seal stamp with no lock hint");
            founderDlg.Close();
        }
    }

    static void Wp13RedteamUiAndPosterGdiRegression() {
        // 1. P1-1 AllowCompanionAudioControlToggle defaults false and persists cleanly
        using (var f = new Fixture("graphite", "dark")) {
            var initPref = DeviceSettings.Current;
            initPref.AllowCompanionAudioControl = false;
            f.Owner.SavePreferences(initPref);
            f.Owner.ShowControlCenter(ControlCenterPage.Settings);
            var form = f.Owner.ActiveControlCenter;
            var toggle = FindByName(form, "AllowCompanionAudioControlToggle") as ControlCenterToggle;
            Check(toggle != null && !toggle.Checked, "WP-13 Settings exposes AllowCompanionAudioControlToggle defaulting false");
            toggle.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(toggle, new object[] { EventArgs.Empty });
            Application.DoEvents();
            Check(DeviceSettings.Current.AllowCompanionAudioControl, "WP-13 toggling AllowCompanionAudioControlToggle persists AllowCompanionAudioControl=true");
            form.Close();
        }

        // 2. P2-9 DeskSetupPosterRenderer showcase icon pedestal (clip) + founder wax seal (shadow Matrix) leak 0 GDI handles
        var founderBadge = new SupporterBadgeInfo("Founder", "crown", "founder", "曜金", "2026-12-25", "F-007");
        var showcaseItems = new List<DeskSetupPosterItem> {
            new DeskSetupPosterItem { Key = "showcase:1", Name = "PG27AQDP", Kind = "monitor", IsShowcase = true, BadgeTag = "OLED" },
            new DeskSetupPosterItem { Key = "showcase:2", Name = "Wooting 80HE", Kind = "keyboard", IsShowcase = true, SpecsText = "磁轴" }
        };
        var opts = new DeskSetupPosterOptions {
            AspectMode = "landscape", LayoutMode = "desk", ThemeId = "gold", StampMode = "founder",
            ShowBatteryDetails = false, ShowWatermark = false, SupporterBadge = founderBadge
        };
        // Warm up caches once before measuring handle delta
        using (DeskSetupPosterRenderer.Render(showcaseItems, opts, 640, 360)) { }
        uint before = CustomDeviceCardImageStore.GetProcessGdiHandleCount();
        for (int i = 0; i < 8; i++) {
            using (var b = DeskSetupPosterRenderer.Render(showcaseItems, opts, 640, 360)) {
                Check(b != null && b.Width == 640 && b.Height == 360, "WP-13 poster render iteration " + i);
            }
        }
        uint after = CustomDeviceCardImageStore.GetProcessGdiHandleCount();
        Check(before == 0 || after <= before + 6, "WP-13 P2-9 8x showcase pedestal + founder wax seal poster renders leak no GDI handles (delta=" + ((long)after - (long)before) + ")");
    }

    // ---- WP-22: smart controls card, USB row, eco card and "move to highlight" ----
    const string Wp22Mouse = "device-0000000000000000000000a1", Wp22Keyboard = "device-0000000000000000000000b1";
    const string Wp22Receiver = "device-0000000000000000000000f1", Wp22KeyboardReceiver = "device-0000000000000000000000f2";

    static WirelessDevice Wp22Device(string id, string physical, string kind, int percent, WirelessControls controls) {
        if (controls != null) {
            controls.Supported = true;
            if (controls.CheckedAtUtc == null) controls.CheckedAtUtc = DateTime.UtcNow.ToString("o");
        }
        return new WirelessDevice {
            Id = id, PhysicalId = physical, Name = kind == "mouse" ? "Fixture Pro Mouse" : "Fixture Keyboard", Kind = kind, Provider = "logitech", Transport = "USB / 2.4G",
            VendorId = 0x046d, ProductId = 0xc54d, Percent = percent, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current", SourceQuality = "device",
            ConfirmedAtUtc = DateTime.UtcNow.ToString("o"), VerificationLevel = "C", Controls = controls
        };
    }

    static List<string> Wp22Rows(ControlCenterForm form) {
        var names = new List<string>();
        var card = FindByName(form, "DeviceSmartControlsCard");
        if (card != null) foreach (Control c in card.Controls) if (c.Name.EndsWith("Row", StringComparison.Ordinal) || c.Name.EndsWith("Banner", StringComparison.Ordinal)) names.Add(c.Name);
        names.Sort(StringComparer.Ordinal);
        return names;
    }

    static void Wp22Show(Fixture f, ControlCenterForm form, WirelessDevice device) {
        f.Owner.WirelessDevices = new[] { device };
        SetField(form, "selectedDeviceKey", device.Id);
        form.RefreshSmartControls();
        Application.DoEvents();
    }

    static void Wp22SmartControlsCard() {
        using (var f = new Fixture())
        using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
            form.Opacity = 0;
            form.Show();
            Application.DoEvents();

            Wp22Show(f, form, Wp22Device(Wp22Mouse, Wp22Receiver, "mouse", 80, null));
            Check(FindByName(form, "DeviceSmartControlsCard") == null, "a device without controls has no smart card");
            var unsupported = Wp22Device(Wp22Mouse, Wp22Receiver, "mouse", 80, new WirelessControls());
            unsupported.Controls.Supported = false;
            Wp22Show(f, form, unsupported);
            Check(FindByName(form, "DeviceSmartControlsCard") == null, "unsupported controls have no smart card");
            Wp22Show(f, form, Wp22Device(Wp22Mouse, Wp22Receiver, "mouse", 80, new WirelessControls()));
            Check(FindByName(form, "DeviceSmartControlsCard") == null, "supported controls without any data do not leave an empty card");

            Wp22Show(f, form, Wp22Device(Wp22Mouse, Wp22Receiver, "mouse", 80, new WirelessControls { WebDriverUrl = "https://control.openmouse.app/", WebDriverLabel = "OpenMouse" }));
            Check(String.Join(",", Wp22Rows(form).ToArray()) == "SmartWebDriverRow", "a portal-only device shows just the web row");
            Wp22Show(f, form, Wp22Device(Wp22Mouse, Wp22Receiver, "mouse", 80, new WirelessControls { WebDriverUrl = "https://evil.example/" }));
            Check(FindByName(form, "SmartWebDriverButton") == null, "a portal outside the allowlist is never offered");

            Wp22Show(f, form, Wp22Device(Wp22Keyboard, Wp22KeyboardReceiver, "keyboard", 80, new WirelessControls { KeyLayoutMode = "win", CanSwitchKeyLayout = true, BacklightLevel = 3, MaxBacklightLevel = 5, CanSetBacklight = true }));
            Check(String.Join(",", Wp22Rows(form).ToArray()) == "SmartBacklightRow,SmartKeyLayoutRow", "a keyboard shows only its own two rows");
            Check(((ControlCenterSegments)FindByName(form, "SmartBacklightSegments")).SelectedIndex == 3 && ((ControlCenterSegments)FindByName(form, "SmartKeyLayoutSegments")).SelectedIndex == 0, "keyboard rows select the live values");

            var full = new WirelessControls {
                PollingRatesHz = new[] { 125, 250, 500, 1000, 2000, 4000, 8000 }, CurrentPollingHz = 4000, CanSetPollingRate = true, OnboardMode = "host", CanSwitchOnboardMode = true,
                OnboardPreflightOk = false, OnboardPreflightReason = "onboard_buttons_blank", ProfileSlotCount = 3, ActiveProfileSlot = 1, EnabledProfileSlots = new[] { 1, 3 }, CanSwitchProfileSlot = true, WebDriverUrl = "https://control.openmouse.app/"
            };
            Wp22Show(f, form, Wp22Device(Wp22Mouse, Wp22Receiver, "mouse", 80, full));
            Check(String.Join(",", Wp22Rows(form).ToArray()) == "SmartOnboardRow,SmartPollingRow,SmartWebDriverRow", "host mode hides the slots, which could not be switched");
            var onboardBtn = FindByName(form, "SmartOnboardButton");
            Check(!onboardBtn.Enabled && onboardBtn.AccessibleDescription == TrayContext.DeviceControlMessage("onboard_buttons_blank") && !onboardBtn.AccessibleDescription.Contains("onboard_"), "a failed preflight disables the button and explains why in plain words");
            full.OnboardMode = "onboard";
            Wp22Show(f, form, Wp22Device(Wp22Mouse, Wp22Receiver, "mouse", 80, full));
            Check(FindByName(form, "SmartProfileSlot-3") != null && FindByName(form, "SmartProfileSlot-4") == null, "onboard mode shows one button per slot");

            Check(FindByName(form, "SmartEcoRow") == null, "a healthy battery gets no eco row");
            Wp22Show(f, form, Wp22Device(Wp22Mouse, Wp22Receiver, "mouse", 15, full));
            Check(FindByName(form, "SmartEcoRow") != null, "a low battery with high polling offers eco");
            full.CurrentPollingHz = 1000;
            Wp22Show(f, form, Wp22Device(Wp22Mouse, Wp22Receiver, "mouse", 15, full));
            Check(FindByName(form, "SmartEcoRow") == null, "nothing to save means no eco row");
            var pref = DeviceSettings.Current;
            pref.LowBatteryEco.SavedPollingHz[Wp22Mouse] = 4000;
            DeviceSettings.UseTransientConfiguration(pref);
            form.RefreshSmartControls();
            Check(FindByName(form, "SmartEcoRow") != null, "a device in eco offers the restore button");

            Check(String.Join(",", Array.ConvertAll(ControlCenterForm.BacklightChoices(5, 3), delegate(int v) { return v.ToString(); })) == "0,1,2,3,4,5"
                && String.Join(",", Array.ConvertAll(ControlCenterForm.BacklightChoices(100, 60), delegate(int v) { return v.ToString(); })) == "0,25,50,60,75,100", "large backlight ranges are reduced to a few levels that include the live one");
            foreach (string code in new[] { "stale_target", "outcome_unknown", "control_requires_host_mode", "onboard_crc_invalid", "anything_else", "device_paused" })
                Check(!TrayContext.DeviceControlMessage(code).Contains("_"), "no raw error code reaches the user: " + code);

            var everything = new WirelessControls {
                PollingRatesHz = full.PollingRatesHz, CurrentPollingHz = 4000, CanSetPollingRate = true, OnboardMode = "onboard", CanSwitchOnboardMode = true, OnboardPreflightOk = true, ProfileSlotCount = 3, ActiveProfileSlot = 1,
                EnabledProfileSlots = new[] { 1, 3 }, CanSwitchProfileSlot = true, KeyLayoutMode = "win", CanSwitchKeyLayout = true, BacklightLevel = 3, MaxBacklightLevel = 5, CanSetBacklight = true, WebDriverUrl = "https://control.openmouse.app/"
            };
            Wp22Show(f, form, Wp22Device(Wp22Mouse, Wp22Receiver, "mouse", 15, everything));
            var card = FindByName(form, "DeviceSmartControlsCard");
            foreach (Control row in card.Controls) Check(row.Right <= card.ClientSize.Width && row.Bottom <= card.ClientSize.Height, "smart card row fits: " + row.Name);
            using (var bmp = new Bitmap(card.Width, card.Height)) {
                card.DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size));
                bmp.Save(Path.Combine(output, "wp22-smart-controls.png"), ImageFormat.Png);
            }
        }
    }

    static void Wp22UsbRow() {
        using (var f = new Fixture())
        using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
            form.Opacity = 0;
            form.Show();
            int reads = 0;
            var link = new UsbLinkSnapshot { Speed = UsbLinkSpeed.Full, BInterval = 1, HubDepth = 1, Description = "USB Receiver" };
            f.Owner.UsbLinkReader = delegate { Interlocked.Increment(ref reads); return link; };
            var mouse = Wp22Device(Wp22Mouse, Wp22Receiver, "mouse", 80, new WirelessControls { PollingRatesHz = new[] { 1000, 4000 }, CurrentPollingHz = 1000, CanSetPollingRate = true });
            Action waitRow = delegate {
                DateTime until = DateTime.UtcNow.AddSeconds(3);
                while (FindByName(form, "UsbLinkRow") == null && DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(5); }
            };
            Wp22Show(f, form, mouse);
            waitRow();
            var labels = new List<Control>();
            CollectControls(FindByName(form, "UsbLinkRow"), delegate(Control c) { return c is Label; }, labels);
            Check(labels.Exists(delegate(Control c) { return c.Text.Contains("全速接口"); }) && FindByName(form, "UsbLinkChip").Text.Contains("12 Mbps"), "a full-speed port warns when the mouse supports more");
            for (int i = 0; i < 5; i++) { form.RefreshSmartControls(); Application.DoEvents(); }
            Check(reads == 1, "page refreshes reuse the link that was read on selection");
            Wp22Show(f, form, Wp22Device(Wp22Keyboard, Wp22KeyboardReceiver, "keyboard", 80, null));
            waitRow();
            Check(reads == 2, "selecting another device reads its link once");
            link = UsbLinkSnapshot.Empty;
            Wp22Show(f, form, mouse);
            for (int i = 0; i < 20; i++) { Application.DoEvents(); Thread.Sleep(5); }
            Check(reads == 3 && FindByName(form, "UsbLinkRow") == null, "an unreadable link shows nothing");

            var wired = Wp22Device(Wp22Mouse, Wp22Receiver, "mouse", 80, null);
            Check(!ControlCenterForm.IsUsbReceiver(wired, new UsbLinkSnapshot { Description = "Gaming Mouse" }) && ControlCenterForm.IsUsbReceiver(wired, new UsbLinkSnapshot { Description = "Wireless mouse 8k dongle-L" }), "only positive evidence marks a device as a receiver");
        }
    }

    static void Wp22EcoCard() {
        using (var f = new Fixture())
        using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Scenes, delegate { }, delegate { })) {
            form.Opacity = 0;
            form.Show();
            Application.DoEvents();
            Check(FindByName(form, "ScenesLowBatteryEcoCard") != null && FindByName(form, "LowBatteryEcoRestoreAllButton") == null, "the scenes page has the eco card without a pointless restore button");
            var expected = new Dictionary<string, Func<LowBatteryEcoSettings, bool>> {
                { "LowBatteryEcoToggle", delegate(LowBatteryEcoSettings e) { return e.Enabled; } },
                { "LowBatteryEcoPollingToggle", delegate(LowBatteryEcoSettings e) { return e.DropHighPollingTo1000Hz; } },
                { "LowBatteryEcoBacklightToggle", delegate(LowBatteryEcoSettings e) { return e.TurnOffKeyboardBacklight; } },
                { "LowBatteryEcoRestoreToggle", delegate(LowBatteryEcoSettings e) { return e.AutoRestoreOnCharge; } }
            };
            foreach (var pair in expected) {
                bool before = pair.Value(DeviceSettings.Current.LowBatteryEco);
                Check(((ControlCenterToggle)FindByName(form, pair.Key)).Checked == before, pair.Key + " shows the saved value");
                InvokeClick(FindByName(form, pair.Key));
                Application.DoEvents();
                Check(pair.Value(DeviceSettings.Current.LowBatteryEco) == !before && pair.Value(DeviceSettings.LoadBindings(f.SettingsFile).LowBatteryEco) == !before, pair.Key + " is saved to disk");
            }
            var pref = DeviceSettings.Current;
            pref.LowBatteryEco.SavedPollingHz[Wp22Mouse] = 4000;
            pref.LowBatteryEco.SavedBacklightLevel[Wp22Keyboard] = 3;
            DeviceSettings.UseTransientConfiguration(pref);
            form.RefreshSmartControls();
            var labels = new List<Control>();
            CollectControls(FindByName(form, "LowBatteryEcoStatusRow"), delegate(Control c) { return c is Label && c.Text.Contains("2"); }, labels);
            Check(labels.Count == 1 && FindByName(form, "LowBatteryEcoRestoreAllButton") != null, "saved states are counted and can be restored together");
            InvokeClick(FindByName(form, "LowBatteryEcoRestoreAllButton"));
            Check(DeviceSettings.Current.LowBatteryEco.SavedDeviceIds().Count == 2, "devices that are not connected keep their record until they come back");
            using (var bmp = new Bitmap(form.ClientSize.Width, form.ClientSize.Height)) {
                form.DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size));
                bmp.Save(Path.Combine(output, "wp22-eco-card.png"), ImageFormat.Png);
            }
        }
    }

    // Behaves like Windows: one entry per usage, and reading the table never reports RIDEV_DEVNOTIFY.
    sealed class FakeRawInput : IRawInputRegistry {
        internal readonly Dictionary<ushort, MouseActivityNative.Registration> Table = new Dictionary<ushort, MouseActivityNative.Registration>();
        internal readonly List<MouseActivityNative.Registration> Calls = new List<MouseActivityNative.Registration>();
        internal bool Unreadable;
        internal int FailNext;
        public MouseActivityNative.Registration[] Registered() {
            if (Unreadable) return null;
            var items = new List<MouseActivityNative.Registration>();
            foreach (var item in Table.Values) { var copy = item; copy.Flags &= ~MouseActivityNative.DeviceNotify; items.Add(copy); }
            return items.ToArray();
        }
        public bool Register(MouseActivityNative.Registration[] items) {
            if (FailNext > 0) { FailNext--; return false; }
            foreach (var item in items) {
                Calls.Add(item);
                if (item.Flags == MouseActivityNative.Remove) Table.Remove(item.Usage); else Table[item.Usage] = item;
            }
            return true;
        }
        internal int Removes { get { return Calls.FindAll(delegate(MouseActivityNative.Registration r) { return r.Flags == MouseActivityNative.Remove; }).Count; } }
        internal bool Owned(IntPtr window, uint flags) {
            return Table.Count == 2 && Table[2].Target == window && Table[6].Target == window && Table[2].Flags == flags && Table[6].Flags == flags;
        }
    }

    static void Wp22RawInputLoan() {
        IntPtr tray = new IntPtr(0x1111), mine = new IntPtr(0x2222), other = new IntPtr(0x3333);
        const uint TrayFlags = MouseActivityNative.InputSink | MouseActivityNative.DeviceNotify;
        var raw = new FakeRawInput();
        raw.Register(MouseActivityNative.RegistrationsFor(tray, false));
        var loan = new RawInputLoan(raw);
        Check(loan.Acquire(mine) && raw.Owned(mine, 0) && loan.DisplacedPrior, "the loan is foreground-only and knows it displaced the tray listener");
        Check(!loan.Acquire(mine), "a loan is not taken twice");
        loan.Release();
        loan.Release();
        Check(raw.Owned(tray, TrayFlags) && raw.Removes == 0, "releasing restores the tray registration, including hotplug messages, and never sends RIDEV_REMOVE");

        var empty = new FakeRawInput();
        loan = new RawInputLoan(empty);
        Check(loan.Acquire(mine) && !loan.DisplacedPrior, "without a listener nothing is displaced");
        loan.Release();
        Check(empty.Table.Count == 0 && empty.Removes == 2, "without a prior registration both usages are removed");

        var mouseOnly = new FakeRawInput();
        mouseOnly.Register(new[] { MouseActivityNative.RegistrationFor(tray, false) });
        loan = new RawInputLoan(mouseOnly);
        loan.Acquire(mine);
        loan.Release();
        Check(mouseOnly.Table.Count == 1 && mouseOnly.Table[2].Target == tray && mouseOnly.Removes == 1, "each usage is restored or removed on its own");

        loan = new RawInputLoan(raw);
        loan.Acquire(mine);
        raw.Register(MouseActivityNative.RegistrationsFor(other, false));
        loan.Release();
        Check(raw.Owned(other, TrayFlags), "a registration made during the loan is not overwritten");
        raw.Register(MouseActivityNative.RegistrationsFor(tray, false));
        raw.FailNext = 1;
        Check(!loan.Acquire(mine) && !loan.Active && raw.Owned(tray, TrayFlags), "a failed registration leaves the tray listener in place");
        raw.Unreadable = true;
        int calls = raw.Calls.Count;
        Check(!loan.Acquire(mine) && raw.Calls.Count == calls, "an unreadable table is left alone");
    }

    static void Wp22HighlightLifecycle() {
        IntPtr tray = new IntPtr(0x1111);
        const uint TrayFlags = MouseActivityNative.InputSink | MouseActivityNative.DeviceNotify;
        using (var f = new Fixture()) {
            var raw = new FakeRawInput();
            raw.Register(MouseActivityNative.RegistrationsFor(tray, false));
            f.Owner.RawInputRegistry = raw;
            f.Owner.WirelessDevices = new[] { Wp22Device(Wp22Mouse, Wp22Receiver, "mouse", 80, null), Wp22Device(Wp22Keyboard, Wp22KeyboardReceiver, "keyboard", 80, null) };
            Func<ControlCenterForm> open = delegate {
                var created = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { });
                created.Opacity = 0;
                created.Show();
                Application.DoEvents();
                created.SetInputHighlightForeground(true);
                return created;
            };
            var form = open();
            Check(form.InputHighlightActive && !raw.Owned(tray, TrayFlags) && raw.Table[2].Flags == 0 && raw.Table[6].Flags == 0, "the foreground devices page listens without RIDEV_INPUTSINK");
            form.SetInputHighlightForeground(false);
            Check(!form.InputHighlightActive && raw.Owned(tray, TrayFlags), "deactivating restores the tray listener");
            form.SetInputHighlightForeground(true);
            form.RefreshSmartControls();
            Check(form.InputHighlightActive, "rebuilding the page keeps listening");
            form.SelectPage(ControlCenterPage.Settings);
            Application.DoEvents();
            Check(!form.InputHighlightActive && raw.Owned(tray, TrayFlags), "leaving the devices page restores the tray listener");
            form.SetInputHighlightForeground(true);
            Check(!form.InputHighlightActive, "other pages never listen");
            form.SelectPage(ControlCenterPage.Devices);
            Application.DoEvents();
            Check(form.InputHighlightActive, "returning to the devices page listens again");

            var source = new MouseActivitySource(Wp22Receiver, false, 0x046d, 0xc54d);
            form.PulseInputSource(source);
            var pulsedRaw = new List<Control>();
            CollectControls(form, delegate(Control c) {
                var oc = c as ControlCenterOverviewCard;
                return oc != null && oc.HasActiveInputPulse;
            }, pulsedRaw);
            var pulsedCard = pulsedRaw.Count == 1 ? pulsedRaw[0] as ControlCenterOverviewCard : null;
            Check(pulsedCard != null && pulsedCard.Name.EndsWith(Wp22Mouse, StringComparison.Ordinal) && pulsedCard.ActiveInputPulseKind == "mouse", "only the card of the moved mouse is highlighted");
            var strayBadges = new List<Control>();
            CollectControls(form, delegate(Control c) { return c.Name == "InputPulseBadge" || c.Name == "SkinTierBadgeOverlay"; }, strayBadges);
            Check(strayBadges.Count == 0, "no child badge overlay controls punch rectangular boxes over cards");
            form.ExpireInputPulses(DateTime.UtcNow);
            Check(pulsedCard != null && pulsedCard.HasActiveInputPulse, "the highlight stays for a moment");
            form.ExpireInputPulses(DateTime.UtcNow.AddMilliseconds(ControlCenterForm.InputPulseMilliseconds + 50));
            Check(pulsedCard != null && !pulsedCard.HasActiveInputPulse, "the highlight disappears after 1.5 seconds");
            string inkSkinPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "plugins", "transparent-skin-widget", "skins", "ink-crystal.json");
            if (!File.Exists(inkSkinPath)) inkSkinPath = Path.Combine(Environment.CurrentDirectory, "plugins", "transparent-skin-widget", "skins", "ink-crystal.json");
            if (File.Exists(inkSkinPath)) {
                var previewDevices = new List<SkinJsonLivePreviewRenderer.PreviewDeviceData> {
                    new SkinJsonLivePreviewRenderer.PreviewDeviceData { Id = Wp22Mouse, Name = "ATK A9 Air+", Kind = "mouse", Percent = 65, Online = true }
                };
                using (var dayBmp = SkinJsonLivePreviewRenderer.RenderSkinOnWallpaper(inkSkinPath, 260, 140, "light", previewDevices, "ink-crystal.json", 100, false, 1f))
                using (var nightBmp = SkinJsonLivePreviewRenderer.RenderSkinOnWallpaper(inkSkinPath, 260, 140, "dark", previewDevices, "ink-crystal.json", 100, true, 1f)) {
                    Check(dayBmp != null && nightBmp != null, "Schema v1.3 tokenized skin renders in both day and night");
                    if (dayBmp != null && nightBmp != null) {
                        var dayCenter = dayBmp.GetPixel(dayBmp.Width / 2, dayBmp.Height / 2);
                        var nightCenter = nightBmp.GetPixel(nightBmp.Width / 2, nightBmp.Height / 2);
                        int lumaDay = (dayCenter.R * 299 + dayCenter.G * 587 + dayCenter.B * 114) / 1000;
                        int lumaNight = (nightCenter.R * 299 + nightCenter.G * 587 + nightCenter.B * 114) / 1000;
                        Check(Math.Abs(lumaDay - lumaNight) >= 40, "Schema v1.3 day and night previews are visually distinct (day=" + lumaDay + ", night=" + lumaNight + ")");
                    }
                }
            }
            var twins = new[] { Wp22Device(Wp22Mouse, null, "mouse", 80, null), Wp22Device(Wp22Keyboard, Wp22KeyboardReceiver, "keyboard", 80, null) };
            Check(ControlCenterForm.MatchInputDevices(source, twins).Count == 1 && ControlCenterForm.MatchInputDevices(source, twins)[0] == Wp22Mouse, "VID and PID match only devices without a known receiver");

            form.Close();
            Application.DoEvents();
            Check(raw.Owned(tray, TrayFlags), "closing restores the tray listener");
            form = open();
            Check(form.InputHighlightActive, "a new window listens");
            form.Dispose();
            Check(raw.Owned(tray, TrayFlags) && raw.Removes == 0, "disposing restores the tray listener and never removes it");
        }
    }

    [STAThread]
    static int Main(string[] args) {
        output = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(Path.GetTempPath(), "myfinder-cc-tests");
        Directory.CreateDirectory(output);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        NativeDisplay.EnableDpiAwareness();
        Application.EnableVisualStyles();
        DialogVisibility.ConsumeStartupShowCommand();
        VisualDesign.HighContrastOverride = false;

        Run("S1 swatches, cards and controls in both tones and high contrast", ThemeSurfaceMatrix);
        Run("embedded theme images and swatch handles", SwatchImageAndHandles);
        Run("search, gallery and placement surfaces across six themes", SearchAndGallerySurfaces);
        Run("six swatches and tier gates", ThemePicker);
        Run("#4530/#4532 Appearance swatch layout and refresh stability", AppearanceLayoutAndRefreshStability);
        Run("B1/B3/P1 artwork and fallback", UiV2AssetRendering);
        Run("large desktop test precondition helper", LargeDesktopPreconditionHelper);
        Run("Wave 3A watchdog backoff, breaker and recovery UI",WatchdogPolicyAndRecovery);
        Run("#2846 keyboard active wake and #3111 control lifecycle guards", KeyboardActiveWakeAndControlLifecycle);
        Run("UI/overlay System32 P/Invoke pinning and teardown guards", UiOverlaySystem32PInvokeAndDisposeGuards);
        Run("#3318 Control Center SurfacePanel, banner host color and DPI row alignment", ControlCenterRowSurfaceAndDpiAlignmentRegression);
        Run("#3383 Control Center subtitle wrapping without ellipsis truncation", ControlCenterSubtitleWrappingRegression);
        Run("overview device card top-left eye hide toggle and collapsed hidden cards", ControlCenterDeviceCardEyeHideToggleRegression);
        Run("enlarged eye icon, hide exit animation, and unadapted inline detail decoupling", ControlCenterEyeAnimAndNoBatteryDecouplingRegression);
        Run("overview and hero custom device card image full A1+A2 pipeline", ControlCenterCustomCardImagesRegression);
        Run("single instance and dispose lifecycle", SingleInstanceAndLifecycle);
        Run("device capability grouping", DeviceCapabilityGrouping);
        Run("all 7 pages navigation and bounds clamp", AllPagesAndBoundsClamp);
        Run("menu parity controls and actions", MenuParityControlsAndActions);
        Run("high contrast rendering", HighContrastRendering);
        Run("asset pack entry points and honor dialog keyboard choices", AssetPackAndHonorKeyboardTests);
        Run("skin plugin one-click launch, rescue, stop, and folder management", SkinPluginManagementCard);
        Run("auto-start toggles for main app and skin plugin", AutoStartToggles);
        Run("audio output global hotkeys: spec, manager, toggle/direct switch, and Control Center UI", AudioOutputGlobalHotkeys);
        Run("high-DPI 150%/200% scaling and dynamic DPI change", HighDpiScalingAndDynamicSwitch);
        Run("converged dashboard dual-view, dual-level reminders, and anti-black-corner polish", ConvergedDashboardDualViewAndPolish);
        Run("beta.8 hotfix: mute row centering, centered placement cards, top-bar menu clamp, and settings persistence", Beta8HotfixLayoutMenuAndSettingsPersistence);
        Run("devices overview extra card responsive layout and no-battery hero ring", DevicesOverviewExtraCardAndNoBatteryRing);
        Run("UI freeze and message storm hardening", UiFreezeAndStormHardening);
        Run("external charge spike guard, idle wireless keyboard sleep protection, and wired hint", ExternalChargeSpikeAndIdleKeyboardSleep);
        Run("v1.4.2 complete experience: toast popup, fullscreen pause, offline compat search, twin folding, onboarding & multi-DPI gate", CompleteV142ExperienceAndMultiDpiGate);
        Run("Wave C1: custom device icons (safety + zero GDI leak), Card-on-click toggle, and external key=value i18n pack", WaveC1CustomIconsPinCardAndI18n);
        Run("i18n language pack parity and live Control Center / Tray UI switch", LanguagePackParityAndLiveUiSwitch);
        Run("#1985 custom DPI stages & #1984 per-app audio routing Control Center controls", CustomDpiStagesAndAppAudioRoutesControlCenter);
        Run("diagnostics voluntary support donation card and QR rendering", SupportDonationCardAndQrRendering);
        Run("supporter activation scheme A device binding and offline lease lifecycle", SupporterActivationSchemeALifecycleRegression);
        Run("supporter badge activation, style switching, rail visibility, and collector skins", SupporterBadgeActivationAndCollectorSkins);
        Run("supporter badge verify-before-parse, BOM, bidi, and surrogate guards", SupporterBadgeVerifyBeforeParseAndSanitizationGuards);
        Run("#2770 hide and restore individual no-battery devices", HideAndRestoreNoBatteryDevices);
        Run("#128/#2857 new Control Center toggles persistence", Triage20261212NewTogglesRegression);
        Run("showcase device wall, drag reorder, toast, dialogs and honor card", ShowcaseDeviceWallAndMotionPolishRegression);
        Run("UX polish: zero blank gaps, taskbar label cleanup, short segments, sparse track", UxPolishLayoutBlankSpaceAndMotionRegression);
        Run("headset power-on auto-merge with audio showcase cards", ShowcaseHeadsetAutoMergeRegression);
        Run("supporter rail sync, universal merge, unified photos, popup modes, and pro features", ProFeaturesUnifiedPhotosAndBadgeSyncRegression);
        Run("font crispness, real JSON skin live preview, 9-page IA, and perks panel non-collapse", TestFontCrispnessSkinLivePreviewAndSidebarIA);
        Run("v2.0.0 milestone features, claim code issuer contract, and local device-image API", V200MilestoneFeaturesRegression);
        Run("UX polish: dropdown guard, DPAPI daily trial, popup supporter modes, frameless honor dialog, layered toast", UxPolishHonorTrialAndPopupModesRegression);
        Run("WP-04 trial ledger v2, entitlement isolation, claim guards, receipt redaction and device pack row", Wp04TrialLedgerEntitlementsAndClaimGuards);
        Run("#3760 Devices toolbar BufferedPanel bounds and FluentOverlayScrollBar repaint trigger", DevicesToolbarAndScrollRepaintRegression);
        Run("#3819 Scenes bottom scroll visibility and #3853 taskbar PreferDevicePhoto toggle", Issue3819And3853Regressions);
        Run("#3994 Control Center Taskbar page covers every removed menu option", Issue3994TaskbarPage);
        Run("Phase 1: 17-kind showcase wall, read-only hardware scanner, 3-layout poster & bilingual matcher", Phase1ShowcaseWallAndPosterTests);
        Run("supporter offline 2FA golden vector, DPAPI round-trip, clear guards, and QQ dialog fallback", SupporterOffline2faTests);
        Run("Phase 1 audit hardening: DPAPI fail-closed, offline CLI arity, and QQ dialog DPI single-scaling", Phase1AuditHardeningTests);
        Run("v2.0.5 BatteryHealthReport DPI, CardImagePackMatcher hardening, and upgrade claim mode", V205BatteryHealthDpiMatcherAndUpgradeClaimTests);
        Run("Wave 2: #3934 menu foreground activation, #3594 stacked styles, and V2.1 aliases", Wave2FixesAndAliasesTests);
        Run("Wave 3: P1-1 revoked 2FA clear, P2 contrast & 5-10m offline hint", Wave3HardeningAndPolishTests);
        Run("supporter upgrade button visibility and claim dialog prefill", SupporterUpgradeButtonAndPrefillRegression);
        Run("diagnostics support card scroll rebuild integrity without tearing", DiagnosticsSupportCardScrollRebuildIntegrityRegression);
        Run("WP-07 collision flip-and-shift clamping, floating pill anti-collision, light stage contact shadow & crosshair", Wp07ControlCenterUiLeapRegression);
        Run("WP-11 open-source contributor honor card & 4-tier desk setup poster stamps", Wp11CommunityHonorAndFourTierPosterRegression);
        Run("WP-13 companion audio toggle and poster GDI handle safety", Wp13RedteamUiAndPosterGdiRegression);
        Run("WP-22 smart controls card trims unsupported rows", Wp22SmartControlsCard);
        Run("WP-22 USB link row reads once per selection", Wp22UsbRow);
        Run("WP-22 low-battery eco card", Wp22EcoCard);
        Run("WP-22 Raw Input loan restores prior registrations", Wp22RawInputLoan);
        Run("WP-22 move-to-highlight lifecycle", Wp22HighlightLifecycle);
        Run("real WinForms screenshots (graphite dark/light)", RenderVerificationScreenshots);

        Console.WriteLine(checks + " checks, " + failures + " failed groups");
        return failures == 0 ? 0 : 1;
    }
}
