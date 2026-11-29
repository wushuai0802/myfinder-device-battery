using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;

namespace MyFinderSkinWidget {
    internal static class SkinRenderer {
        internal static List<ApiDeviceSnapshot> SelectDevices(SkinDocument doc, ApiSnapshot snap) {
            var result = new List<ApiDeviceSnapshot>();
            if (doc == null || snap == null || snap.Devices == null) return result;
            var layout = doc.Layout ?? new SkinLayout();
            int max = Math.Max(1, Math.Min(SkinSecurity.MaxDevices, layout.MaxDevices > 0 ? layout.MaxDevices : 4));
            var filter = layout.FilterKinds;
            for (int i = 0; i < snap.Devices.Count && result.Count < max; i++) {
                var dev = snap.Devices[i];
                if (dev == null) continue;
                if (String.Equals(dev.Capability, "none", StringComparison.OrdinalIgnoreCase)) continue;
                if (filter != null && filter.Count > 0) {
                    bool match = false;
                    for (int f = 0; f < filter.Count; f++) {
                        if (String.Equals(filter[f], dev.Kind, StringComparison.OrdinalIgnoreCase)) { match = true; break; }
                    }
                    if (!match) continue;
                }
                result.Add(dev);
            }
            return result;
        }

        internal static Size ComputeLogicalSize(SkinDocument doc, ApiSnapshot snap, ApiConnectionState state, string reloadError = "") {
            if (doc == null) return new Size(240, 48);
            if (state == ApiConnectionState.WaitingForApi || state == ApiConnectionState.Unauthorized) {
                return new Size(300, 56);
            }
            bool hasStatusFooter = state == ApiConnectionState.Offline || !String.IsNullOrEmpty(reloadError);
            int footerExtra = hasStatusFooter ? 22 : 0;
            var canvas = doc.Canvas ?? new SkinCanvas();
            var layout = doc.Layout ?? new SkinLayout();
            string mode = (layout.Mode ?? "horizontal").ToLowerInvariant();
            if (mode == "absolute") {
                return new Size(Math.Max(32, canvas.Width), Math.Min(SkinSecurity.MaxCanvasDimension, Math.Max(20, canvas.Height) + footerExtra));
            }

            var devices = SelectDevices(doc, snap);
            int pad = Math.Max(0, canvas.Padding);
            int gap = Math.Max(0, layout.Gap);
            int itemW = Math.Max(24, layout.ItemWidth);
            int itemH = Math.Max(18, layout.ItemHeight);

            int contentW, contentH;
            if (devices.Count == 0) {
                contentW = Math.Max(160, itemW);
                contentH = Math.Max(32, itemH);
            } else if (mode == "vertical") {
                contentW = itemW;
                contentH = devices.Count * itemH + (devices.Count - 1) * gap;
            } else if (mode == "grid") {
                int cols = Math.Max(1, Math.Min(layout.Columns > 0 ? layout.Columns : 2, devices.Count));
                int rows = (devices.Count + cols - 1) / cols;
                contentW = cols * itemW + (cols - 1) * gap;
                contentH = rows * itemH + (rows - 1) * gap;
            } else {
                contentW = devices.Count * itemW + (devices.Count - 1) * gap;
                contentH = itemH;
            }

            int w = Math.Max(canvas.Width, contentW + pad * 2);
            int h = Math.Max(canvas.Height, contentH + pad * 2) + footerExtra;
            return new Size(Math.Min(SkinSecurity.MaxCanvasDimension, Math.Max(48, w)), Math.Min(SkinSecurity.MaxCanvasDimension, Math.Max(24, h)));
        }

        internal static void Paint(Graphics g, SizeF size, LoadedSkin skin, ApiSnapshot snap, ApiConnectionState state, string statusHint, bool clickThrough, bool tempUnlocked, string reloadError) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;

            if (state == ApiConnectionState.WaitingForApi || state == ApiConnectionState.Unauthorized) {
                PaintOnboardingCard(g, size, state, statusHint, clickThrough, tempUnlocked);
                return;
            }

            var doc = skin != null ? skin.Document : null;
            if (doc == null) {
                PaintOnboardingCard(g, size, ApiConnectionState.WaitingForApi, "未加载皮肤文件", clickThrough, tempUnlocked);
                return;
            }

            var canvas = doc.Canvas ?? new SkinCanvas();
            var layout = doc.Layout ?? new SkinLayout();
            var rect = new RectangleF(1f, 1f, Math.Max(2f, size.Width - 2f), Math.Max(2f, size.Height - 2f));
            float radius = Math.Min(canvas.CornerRadius, Math.Min(rect.Width, rect.Height) / 2f);

            Color bg = Color.Transparent;
            SkinColorParser.TryParseHex(canvas.Background, out bg);
            Color border = Color.Transparent;
            SkinColorParser.TryParseHex(canvas.BorderColor, out border);

            // Soft drop shadow if requested
            if (canvas.ShadowOpacity > 0 && bg.A > 16) {
                int sa = Math.Min(80, canvas.ShadowOpacity * 70 / 100);
                using (var sp = RoundRect(rect.X, rect.Y + 2f, rect.Width, rect.Height, radius))
                using (var sb = new SolidBrush(Color.FromArgb(sa, 0, 0, 0))) {
                    g.FillPath(sb, sp);
                }
            }

            // Canvas background fill (or alpha=1 hit-test backing ONLY when unlocked & transparent)
            if (bg.A > 0) {
                using (var p = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                using (var b = new SolidBrush(bg)) {
                    g.FillPath(b, p);
                }
            } else if (!clickThrough) {
                using (var p = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                using (var b = new SolidBrush(Color.FromArgb(1, 0, 0, 0))) {
                    g.FillPath(b, p);
                }
            }

            if (border.A > 0 && canvas.BorderWidth > 0f) {
                using (var p = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                using (var pen = new Pen(border, canvas.BorderWidth)) {
                    g.DrawPath(pen, p);
                }
            }

            var devices = SelectDevices(doc, snap);
            bool staleOffline = state == ApiConnectionState.Offline;
            int primitivesDrawn = 0;

            // Static root elements
            if (doc.Elements != null) {
                ApiDeviceSnapshot firstDev = devices.Count > 0 ? devices[0] : null;
                for (int i = 0; i < doc.Elements.Count && primitivesDrawn < SkinSecurity.MaxExpandedPrimitives; i++) {
                    DrawElement(g, doc.Elements[i], 0f, 0f, firstDev, snap, skin, staleOffline);
                    primitivesDrawn++;
                }
            }

            // Repeated deviceTemplate elements
            string mode = (layout.Mode ?? "horizontal").ToLowerInvariant();
            if (mode != "absolute" && doc.DeviceTemplate != null && doc.DeviceTemplate.Count > 0) {
                int pad = Math.Max(0, canvas.Padding);
                int gap = Math.Max(0, layout.Gap);
                int itemW = Math.Max(24, layout.ItemWidth);
                int itemH = Math.Max(18, layout.ItemHeight);

                if (devices.Count == 0) {
                    string msg = staleOffline ? "MyFinder 主程序离线" : (layout.EmptyText ?? "暂无在线外设");
                    DrawContrastText(g, msg, new RectangleF(pad, pad, Math.Max(20f, size.Width - pad * 2), Math.Max(18f, size.Height - pad * 2)),
                        "Segoe UI", 12.5f, false, Color.FromArgb(235, 241, 245, 249), StringAlignment.Center, Color.FromArgb(190, 10, 14, 22), 1.4f);
                } else {
                    int cols = mode == "grid" ? Math.Max(1, Math.Min(layout.Columns > 0 ? layout.Columns : 2, devices.Count)) : devices.Count;
                    for (int d = 0; d < devices.Count; d++) {
                        float ox, oy;
                        if (mode == "vertical") {
                            ox = pad;
                            oy = pad + d * (itemH + gap);
                        } else if (mode == "grid") {
                            int c = d % cols;
                            int r = d / cols;
                            ox = pad + c * (itemW + gap);
                            oy = pad + r * (itemH + gap);
                        } else {
                            ox = pad + d * (itemW + gap);
                            oy = pad;
                        }
                        for (int e = 0; e < doc.DeviceTemplate.Count && primitivesDrawn < SkinSecurity.MaxExpandedPrimitives; e++) {
                            DrawElement(g, doc.DeviceTemplate[e], ox, oy, devices[d], snap, skin, staleOffline);
                            primitivesDrawn++;
                        }
                    }
                }
            }

            // Honest offline / hot-reload error footer strip (reserved height, zero overlap with device rows)
            if (staleOffline) {
                DrawStatusFooter(g, size, "主程序离线 · 显示上次快照", Color.FromArgb(210, 220, 38, 38));
            } else if (!String.IsNullOrEmpty(reloadError)) {
                DrawStatusFooter(g, size, "皮肤 JSON 有误 · 已保留旧版", Color.FromArgb(215, 217, 119, 6));
            }

            // Ctrl + Left Alt temporary unlock dashed accent rim
            if (tempUnlocked) {
                using (var p = RoundRect(rect.X + 0.5f, rect.Y + 0.5f, Math.Max(2f, rect.Width - 1f), Math.Max(2f, rect.Height - 1f), radius))
                using (var pen = new Pen(Color.FromArgb(225, 56, 189, 248), 1.6f) { DashStyle = DashStyle.Dash }) {
                    g.DrawPath(pen, p);
                }
            }
        }

        static void PaintOnboardingCard(Graphics g, SizeF size, ApiConnectionState state, string hint, bool clickThrough, bool tempUnlocked) {
            var rect = new RectangleF(1f, 1f, Math.Max(4f, size.Width - 2f), Math.Max(4f, size.Height - 2f));
            using (var path = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 12f)) {
                using (var bg = new SolidBrush(Color.FromArgb(205, 18, 24, 34))) g.FillPath(bg, path);
                using (var pen = new Pen(Color.FromArgb(140, 56, 189, 248), 1.2f)) g.DrawPath(pen, path);
            }
            string title = state == ApiConnectionState.Unauthorized ? "MyFinder 接口令牌已失效" : "等待 MyFinder 本机开放接口";
            string sub = !String.IsNullOrEmpty(hint) ? hint : "请在「控制中心 → 设置」开启本机只读开放接口";
            DrawContrastText(g, title, new RectangleF(14f, 8f, Math.Max(20f, size.Width - 28f), 20f), "Segoe UI", 12.5f, true, Color.FromArgb(248, 250, 252), StringAlignment.Near, Color.FromArgb(160, 0, 0, 0), 1f);
            DrawContrastText(g, sub, new RectangleF(14f, 29f, Math.Max(20f, size.Width - 28f), 18f), "Segoe UI", 10.5f, false, Color.FromArgb(210, 148, 163, 184), StringAlignment.Near, Color.Transparent, 0f);
            if (tempUnlocked) {
                using (var p = RoundRect(rect.X + 0.5f, rect.Y + 0.5f, Math.Max(2f, rect.Width - 1f), Math.Max(2f, rect.Height - 1f), 12f))
                using (var pen = new Pen(Color.FromArgb(225, 56, 189, 248), 1.6f) { DashStyle = DashStyle.Dash }) {
                    g.DrawPath(pen, p);
                }
            }
        }

        static void DrawStatusFooter(Graphics g, SizeF size, string label, Color bg) {
            float barH = 18f;
            float w = Math.Max(80f, size.Width - 16f);
            var r = new RectangleF((size.Width - w) / 2f, Math.Max(4f, size.Height - barH - 4f), w, barH);
            using (var path = RoundRect(r.X, r.Y, r.Width, r.Height, 9f))
            using (var br = new SolidBrush(bg)) {
                g.FillPath(br, path);
            }
            DrawContrastText(g, label, r, "Segoe UI", 10f, true, Color.White, StringAlignment.Center, Color.Transparent, 0f);
        }

        static void DrawElement(Graphics g, SkinElement el, float ox, float oy, ApiDeviceSnapshot dev, ApiSnapshot snap, LoadedSkin skin, bool staleOffline) {
            if (el == null) return;
            if (!SkinTemplateEngine.MatchesCondition(el.VisibleWhen, dev)) return;

            var rect = new RectangleF(ox + el.X, oy + el.Y, Math.Max(0f, el.Width), Math.Max(0f, el.Height));
            float alphaMul = Math.Max(0f, Math.Min(1f, el.Opacity)) * (staleOffline ? 0.58f : 1f);
            if (alphaMul <= 0.01f) return;

            switch (el.Type) {
                case "rect":
                case "pill": {
                    float rad = el.Type == "pill" ? Math.Min(rect.Width, rect.Height) / 2f : Math.Min(el.CornerRadius, Math.Min(rect.Width, rect.Height) / 2f);
                    Color fill = ScaleAlpha(SkinColorParser.Resolve(el.Fill, dev, el.ColorStops, Color.Transparent), alphaMul);
                    Color stroke = ScaleAlpha(SkinColorParser.Resolve(el.Stroke, dev, el.ColorStops, Color.Transparent), alphaMul);
                    if (rect.Width > 0.5f && rect.Height > 0.5f) {
                        using (var path = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, rad)) {
                            if (fill.A > 0) using (var b = new SolidBrush(fill)) g.FillPath(b, path);
                            if (stroke.A > 0 && el.StrokeWidth > 0f) using (var pen = new Pen(stroke, el.StrokeWidth)) g.DrawPath(pen, path);
                        }
                    }
                    break;
                }
                case "text": {
                    string text = SkinTemplateEngine.Expand(el.Text, dev, snap);
                    Color fg = ScaleAlpha(SkinColorParser.Resolve(el.Color, dev, el.ColorStops, Color.FromArgb(248, 250, 252)), alphaMul);
                    Color halo = ScaleAlpha(SkinColorParser.Resolve(el.HaloColor, dev, null, Color.Transparent), alphaMul);
                    StringAlignment align = String.Equals(el.Align, "center", StringComparison.OrdinalIgnoreCase) ? StringAlignment.Center
                        : String.Equals(el.Align, "right", StringComparison.OrdinalIgnoreCase) ? StringAlignment.Far
                        : StringAlignment.Near;
                    if (rect.Width < 1f) rect.Width = 120f;
                    if (rect.Height < 1f) rect.Height = el.FontSize + 6f;
                    DrawContrastText(g, text, rect, el.FontFamily, el.FontSize, el.Bold, fg, align, halo, el.HaloWidth);
                    break;
                }
                case "bar": {
                    if (rect.Width < 2f || rect.Height < 2f) break;
                    float rad = Math.Min(el.CornerRadius > 0f ? el.CornerRadius : Math.Min(rect.Width, rect.Height) / 2f, Math.Min(rect.Width, rect.Height) / 2f);
                    Color track = ScaleAlpha(SkinColorParser.Resolve(el.TrackColor, dev, null, Color.FromArgb(95, 148, 163, 184)), alphaMul);
                    Color fill = ResolveBatteryMetricColor(el, dev, alphaMul);
                    using (var trackPath = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, rad))
                    using (var tb = new SolidBrush(track)) {
                        g.FillPath(tb, trackPath);
                    }
                    if (dev != null && dev.Percent.HasValue) {
                        float ratio = Math.Max(0f, Math.Min(100, dev.Percent.Value)) / 100f;
                        if (ratio > 0.005f) {
                            RectangleF fillRect;
                            string dir = (el.Direction ?? "ltr").ToLowerInvariant();
                            if (dir == "btt") {
                                float fh = Math.Max(2f, rect.Height * ratio);
                                fillRect = new RectangleF(rect.X, rect.Bottom - fh, rect.Width, fh);
                            } else if (dir == "rtl") {
                                float fw = Math.Max(2f, rect.Width * ratio);
                                fillRect = new RectangleF(rect.Right - fw, rect.Y, fw, rect.Height);
                            } else {
                                float fw = Math.Max(2f, rect.Width * ratio);
                                fillRect = new RectangleF(rect.X, rect.Y, fw, rect.Height);
                            }
                            float fr = Math.Min(rad, Math.Min(fillRect.Width, fillRect.Height) / 2f);
                            using (var fp = RoundRect(fillRect.X, fillRect.Y, fillRect.Width, fillRect.Height, fr))
                            using (var fb = new SolidBrush(fill)) {
                                g.FillPath(fb, fp);
                            }
                        }
                    }
                    break;
                }
                case "ring": {
                    float diameter = Math.Min(rect.Width, rect.Height);
                    if (diameter < 6f) break;
                    float stroke = Math.Max(1.5f, Math.Min(diameter / 3f, el.StrokeWidth > 0f ? el.StrokeWidth : 3.5f));
                    var arcRect = new RectangleF(rect.X + stroke / 2f, rect.Y + stroke / 2f, diameter - stroke, diameter - stroke);
                    Color track = ScaleAlpha(SkinColorParser.Resolve(el.TrackColor, dev, null, Color.FromArgb(95, 148, 163, 184)), alphaMul);
                    Color fill = ResolveBatteryMetricColor(el, dev, alphaMul);
                    using (var tPen = new Pen(track, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                        g.DrawArc(tPen, arcRect, el.StartAngle, el.SweepAngle);
                    }
                    if (dev != null && dev.Percent.HasValue) {
                        float ratio = Math.Max(0f, Math.Min(100, dev.Percent.Value)) / 100f;
                        float sweep = el.SweepAngle * ratio;
                        if (Math.Abs(sweep) >= 1f) {
                            using (var fPen = new Pen(fill, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                                g.DrawArc(fPen, arcRect, el.StartAngle, sweep);
                            }
                        }
                    }
                    break;
                }
                case "icon": {
                    string iconKind = !String.IsNullOrWhiteSpace(el.Icon) && !String.Equals(el.Icon, "auto", StringComparison.OrdinalIgnoreCase)
                        ? el.Icon.Trim().ToLowerInvariant()
                        : (dev != null ? (dev.Kind ?? "device").ToLowerInvariant() : "device");
                    Color fg = ScaleAlpha(SkinColorParser.Resolve(el.Color, dev, el.ColorStops, Color.FromArgb(248, 250, 252)), alphaMul);
                    Color halo = ScaleAlpha(SkinColorParser.Resolve(el.HaloColor, dev, null, Color.Transparent), alphaMul);
                    if (halo.A > 0 && el.HaloWidth > 0f) {
                        DrawVectorIcon(g, iconKind, new RectangleF(rect.X, rect.Y + 1f, rect.Width, rect.Height), halo);
                    }
                    DrawVectorIcon(g, iconKind, rect, fg);
                    break;
                }
                case "image": {
                    Bitmap bmp;
                    if (skin != null && !String.IsNullOrWhiteSpace(el.Src) && skin.Images.TryGetValue(el.Src, out bmp) && bmp != null && rect.Width >= 1f && rect.Height >= 1f) {
                        if (alphaMul >= 0.99f) {
                            g.DrawImage(bmp, rect);
                        } else {
                            var cm = new System.Drawing.Imaging.ColorMatrix { Matrix33 = alphaMul };
                            using (var ia = new System.Drawing.Imaging.ImageAttributes()) {
                                ia.SetColorMatrix(cm);
                                var dest = Rectangle.Round(rect);
                                g.DrawImage(bmp, dest, 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, ia);
                            }
                        }
                    }
                    break;
                }
            }
        }

        static Color ResolveBatteryMetricColor(SkinElement el, ApiDeviceSnapshot dev, float alphaMul) {
            if (dev != null && dev.Charging && !String.IsNullOrWhiteSpace(el.ChargingColor)) {
                Color cc;
                if (SkinColorParser.TryParseHex(el.ChargingColor, out cc)) return ScaleAlpha(cc, alphaMul);
            }
            if (dev != null && (dev.Low || (dev.Percent.HasValue && dev.Percent.Value <= 15)) && !String.IsNullOrWhiteSpace(el.LowColor)) {
                Color lc;
                if (SkinColorParser.TryParseHex(el.LowColor, out lc)) return ScaleAlpha(lc, alphaMul);
            }
            string raw = !String.IsNullOrWhiteSpace(el.Fill) ? el.Fill : (!String.IsNullOrWhiteSpace(el.Color) ? el.Color : "auto");
            return ScaleAlpha(SkinColorParser.Resolve(raw, dev, el.ColorStops, Color.FromArgb(255, 34, 197, 94)), alphaMul);
        }

        static void DrawContrastText(Graphics g, string text, RectangleF rect, string fontFamily, float fontSize, bool bold, Color fg, StringAlignment align, Color halo, float haloWidth) {
            if (String.IsNullOrEmpty(text)) return;
            string fam = String.IsNullOrWhiteSpace(fontFamily) ? "Segoe UI" : fontFamily;
            using (var font = new Font(fam, Math.Max(7f, fontSize), bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel))
            using (var sf = new StringFormat { Alignment = align, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap }) {
                if (halo.A > 0 && haloWidth > 0.1f) {
                    float d = Math.Min(SkinSecurity.MaxHaloWidth, Math.Max(0.8f, haloWidth));
                    float[] ox = { -d, d, 0f, 0f, 0f };
                    float[] oy = { 0f, 0f, -d, d, d * 1.25f };
                    for (int i = 0; i < ox.Length; i++) {
                        int a = i == 4 ? halo.A : Math.Max(55, (int)halo.A * 2 / 3);
                        using (var hb = new SolidBrush(Color.FromArgb(a, halo))) {
                            g.DrawString(text, font, hb, new RectangleF(rect.X + ox[i], rect.Y + oy[i], rect.Width, rect.Height), sf);
                        }
                    }
                }
                using (var br = new SolidBrush(fg)) {
                    g.DrawString(text, font, br, rect, sf);
                }
            }
        }

        static void DrawVectorIcon(Graphics g, string kind, RectangleF r, Color color) {
            float side = Math.Min(r.Width, r.Height);
            if (side < 6f) return;
            float cx = r.X + r.Width / 2f;
            float cy = r.Y + r.Height / 2f;
            float stroke = Math.Max(1.3f, side * 0.1f);
            using (var pen = new Pen(color, stroke) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var br = new SolidBrush(color)) {
                if (kind == "mouse") {
                    float w = side * 0.62f;
                    float h = side * 0.88f;
                    using (var p = RoundRect(cx - w / 2f, cy - h / 2f, w, h, w / 2f)) g.DrawPath(pen, p);
                    g.DrawLine(pen, cx, cy - h * 0.28f, cx, cy - h * 0.04f);
                } else if (kind == "keyboard") {
                    float w = side * 0.92f;
                    float h = side * 0.6f;
                    using (var p = RoundRect(cx - w / 2f, cy - h / 2f, w, h, side * 0.14f)) g.DrawPath(pen, p);
                    float dotY = cy - h * 0.08f;
                    for (int k = -1; k <= 1; k++) {
                        g.FillEllipse(br, cx + k * w * 0.24f - 1.1f, dotY - 1.1f, 2.2f, 2.2f);
                    }
                    g.DrawLine(pen, cx - w * 0.24f, cy + h * 0.18f, cx + w * 0.24f, cy + h * 0.18f);
                } else if (kind == "headset") {
                    float rad = side * 0.36f;
                    g.DrawArc(pen, cx - rad, cy - rad, rad * 2f, rad * 2f, 180f, 180f);
                    float cupW = side * 0.2f;
                    float cupH = side * 0.36f;
                    using (var lp = RoundRect(cx - rad - cupW * 0.35f, cy - 0.5f, cupW, cupH, cupW / 2f)) g.FillPath(br, lp);
                    using (var rp = RoundRect(cx + rad - cupW * 0.65f, cy - 0.5f, cupW, cupH, cupW / 2f)) g.FillPath(br, rp);
                } else if (kind == "gamepad") {
                    float w = side * 0.92f;
                    float h = side * 0.58f;
                    using (var p = RoundRect(cx - w / 2f, cy - h / 2f, w, h, h * 0.45f)) g.DrawPath(pen, p);
                    g.DrawLine(pen, cx - w * 0.26f, cy, cx - w * 0.12f, cy);
                    g.DrawLine(pen, cx - w * 0.19f, cy - h * 0.18f, cx - w * 0.19f, cy + h * 0.18f);
                    g.FillEllipse(br, cx + w * 0.16f - 1.4f, cy - h * 0.12f - 1.4f, 2.8f, 2.8f);
                    g.FillEllipse(br, cx + w * 0.24f - 1.4f, cy + h * 0.1f - 1.4f, 2.8f, 2.8f);
                } else if (kind == "bolt") {
                    PointF[] pts = {
                        new PointF(cx + side * 0.08f, cy - side * 0.44f),
                        new PointF(cx - side * 0.26f, cy + side * 0.04f),
                        new PointF(cx + side * 0.02f, cy + side * 0.04f),
                        new PointF(cx - side * 0.08f, cy + side * 0.44f),
                        new PointF(cx + side * 0.26f, cy - side * 0.04f),
                        new PointF(cx - side * 0.02f, cy - side * 0.04f)
                    };
                    g.FillPolygon(br, pts);
                } else {
                    float rad = side * 0.34f;
                    g.DrawEllipse(pen, cx - rad, cy - rad, rad * 2f, rad * 2f);
                    g.FillEllipse(br, cx - 2f, cy - 2f, 4f, 4f);
                }
            }
        }

        static Color ScaleAlpha(Color c, float factor) {
            int a = Math.Max(0, Math.Min(255, (int)Math.Round(c.A * factor)));
            return Color.FromArgb(a, c.R, c.G, c.B);
        }

        internal static GraphicsPath RoundRect(float x, float y, float w, float h, float r) {
            var path = new GraphicsPath();
            if (w <= 0f || h <= 0f) return path;
            float rad = Math.Max(0f, Math.Min(r, Math.Min(w, h) / 2f));
            if (rad <= 0.1f) {
                path.AddRectangle(new RectangleF(x, y, w, h));
                return path;
            }
            float d = rad * 2f;
            path.AddArc(x, y, d, d, 180f, 90f);
            path.AddArc(x + w - d, y, d, d, 270f, 90f);
            path.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
            path.AddArc(x, y + h - d, d, d, 90f, 90f);
            path.CloseFigure();
            return path;
        }
    }
}
