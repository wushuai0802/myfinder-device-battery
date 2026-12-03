using System;
using System.Collections.Generic;
using System.Diagnostics;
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
            int statusExtra = hasStatusFooter ? 22 : 0;
            var canvas = doc.Canvas ?? new SkinCanvas();
            var layout = doc.Layout ?? new SkinLayout();
            int headerH = Math.Max(0, Math.Min(SkinSecurity.MaxHeaderHeight, layout.HeaderHeight));
            int footerH = Math.Max(0, Math.Min(SkinSecurity.MaxFooterHeight, layout.FooterHeight));
            string mode = (layout.Mode ?? "horizontal").ToLowerInvariant();
            if (mode == "absolute") {
                return new Size(Math.Max(32, canvas.Width), Math.Min(SkinSecurity.MaxCanvasDimension, Math.Max(20, canvas.Height) + statusExtra));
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
            int h = Math.Max(canvas.Height, headerH + contentH + footerH + pad * 2) + statusExtra;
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
            Color bgEnd = Color.Transparent;
            bool hasBgGrad = !String.IsNullOrWhiteSpace(canvas.BackgroundEnd) && SkinColorParser.TryParseHex(canvas.BackgroundEnd, out bgEnd);
            Color border = Color.Transparent;
            SkinColorParser.TryParseHex(canvas.BorderColor, out border);
            Color innerHighlight = Color.Transparent;
            bool hasInnerHighlight = !String.IsNullOrWhiteSpace(canvas.InnerHighlightColor) && SkinColorParser.TryParseHex(canvas.InnerHighlightColor, out innerHighlight) && innerHighlight.A > 0;

            if (canvas.ShadowOpacity > 0 && (bg.A > 16 || (hasBgGrad && bgEnd.A > 16))) {
                int sa = Math.Min(80, canvas.ShadowOpacity * 70 / 100);
                using (var sp = RoundRect(rect.X, rect.Y + 2f, rect.Width, rect.Height, radius))
                using (var sb = new SolidBrush(Color.FromArgb(sa, 0, 0, 0))) {
                    g.FillPath(sb, sp);
                }
            }

            if (bg.A > 0 || (hasBgGrad && bgEnd.A > 0)) {
                using (var p = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius)) {
                    FillPathSolidOrGradient(g, p, rect, bg, hasBgGrad ? (Color?)bgEnd : null, canvas.GradientAngle);
                }
            } else if (!clickThrough) {
                using (var p = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                using (var b = new SolidBrush(Color.FromArgb(1, 0, 0, 0))) {
                    g.FillPath(b, p);
                }
            }

            // Glass top specular inner rim highlight (1px inset)
            if (hasInnerHighlight && rect.Width > 8f && rect.Height > 8f) {
                var innerRect = new RectangleF(rect.X + 1f, rect.Y + 1f, rect.Width - 2f, rect.Height - 2f);
                float innerRad = Math.Max(0f, radius - 1f);
                var savedState = g.Save();
                try {
                    using (var clipPath = RoundRect(innerRect.X, innerRect.Y, innerRect.Width, innerRect.Height, innerRad)) {
                        g.SetClip(clipPath);
                        using (var hp = new Pen(innerHighlight, 1f)) {
                            g.DrawLine(hp, innerRect.Left + innerRad * 0.4f, innerRect.Top + 0.5f, innerRect.Right - innerRad * 0.4f, innerRect.Top + 0.5f);
                        }
                    }
                } finally {
                    g.Restore(savedState);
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
            int headerH = Math.Max(0, Math.Min(SkinSecurity.MaxHeaderHeight, layout.HeaderHeight));

            // Static root elements (header / footer / full-canvas decorations such as HUD brackets & Nothing dots)
            if (doc.Elements != null) {
                ApiDeviceSnapshot firstDev = devices.Count > 0 ? devices[0] : null;
                var rootPlan = ResolveRootElementLayout(g, doc.Elements, size, Math.Max(0, canvas.Padding), firstDev, snap);
                for (int i = 0; i < doc.Elements.Count && primitivesDrawn < SkinSecurity.MaxExpandedPrimitives; i++) {
                    if (rootPlan[i].Skip) continue;
                    DrawElementSafe(g, doc.Elements[i], 0f, 0f, size, true, firstDev, snap, 0, skin, staleOffline, rootPlan[i].Rect);
                    primitivesDrawn++;
                }
            }

            // Repeated deviceTemplate elements (shifted down by layout.headerHeight)
            string mode = (layout.Mode ?? "horizontal").ToLowerInvariant();
            if (mode != "absolute" && doc.DeviceTemplate != null && doc.DeviceTemplate.Count > 0) {
                int pad = Math.Max(0, canvas.Padding);
                int gap = Math.Max(0, layout.Gap);
                int itemW = Math.Max(24, layout.ItemWidth);
                int itemH = Math.Max(18, layout.ItemHeight);
                float startY = pad + headerH;

                if (devices.Count == 0) {
                    string msg = staleOffline ? "MyFinder 主程序离线" : (layout.EmptyText ?? "暂无在线外设");
                    Color emptyFg = bg.A > 140 && (bg.R * 299 + bg.G * 587 + bg.B * 114) / 1000 > 165
                        ? Color.FromArgb(220, 30, 41, 59)
                        : Color.FromArgb(235, 241, 245, 249);
                    Color emptyHalo = emptyFg.R < 100 ? Color.Transparent : Color.FromArgb(190, 10, 14, 22);
                    DrawContrastText(g, msg, new RectangleF(pad, startY, Math.Max(20f, size.Width - pad * 2), Math.Max(18f, size.Height - startY - pad)),
                        "Segoe UI", 12.5f, false, emptyFg, StringAlignment.Center, emptyHalo, emptyHalo.A > 0 ? 1.4f : 0f);
                } else {
                    int cols = mode == "grid" ? Math.Max(1, Math.Min(layout.Columns > 0 ? layout.Columns : 2, devices.Count)) : devices.Count;
                    var tileSize = new SizeF(itemW, itemH);
                    for (int d = 0; d < devices.Count; d++) {
                        float ox, oy;
                        if (mode == "vertical") {
                            ox = pad;
                            oy = startY + d * (itemH + gap);
                        } else if (mode == "grid") {
                            int c = d % cols;
                            int r = d / cols;
                            ox = pad + c * (itemW + gap);
                            oy = startY + r * (itemH + gap);
                        } else {
                            ox = pad + d * (itemW + gap);
                            oy = startY;
                        }
                        for (int e = 0; e < doc.DeviceTemplate.Count && primitivesDrawn < SkinSecurity.MaxExpandedPrimitives; e++) {
                            DrawElementSafe(g, doc.DeviceTemplate[e], ox, oy, tileSize, false, devices[d], snap, d, skin, staleOffline);
                            primitivesDrawn++;
                        }
                    }
                }
            }

            if (staleOffline) {
                DrawStatusFooter(g, size, "主程序离线 · 显示上次快照", Color.FromArgb(210, 220, 38, 38));
            } else if (!String.IsNullOrEmpty(reloadError)) {
                DrawStatusFooter(g, size, "皮肤 JSON 有误 · 已保留旧版", Color.FromArgb(215, 217, 119, 6));
            }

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

        internal struct ResolvedRootElement {
            internal bool Skip;
            internal RectangleF Rect;
        }

        internal static ResolvedRootElement[] ResolveRootElementLayout(Graphics g, List<SkinElement> elements, SizeF canvasSize, int canvasPadding, ApiDeviceSnapshot firstDev, ApiSnapshot snap) {
            int count = elements != null ? elements.Count : 0;
            var plan = new ResolvedRootElement[count];
            if (count == 0) return plan;

            bool[] isRight = new bool[count];
            bool[] isDecor = new bool[count];
            bool[] visible = new bool[count];
            float[] minLeftRightEdge = new float[count];

            for (int i = 0; i < count; i++) {
                var el = elements[i];
                if (el == null || !SkinTemplateEngine.MatchesCondition(el.VisibleWhen, firstDev, 0)) {
                    plan[i].Skip = true;
                    continue;
                }
                visible[i] = true;
                var rect = ResolveElementRect(el, 0f, 0f, canvasSize, true);
                plan[i].Rect = rect;
                string t = (el.Type ?? "").ToLowerInvariant();
                if (t == "brackets" || t == "line") {
                    isDecor[i] = true;
                    continue;
                }
                string anc = (el.Anchor ?? "topleft").ToLowerInvariant();
                isRight[i] = anc == "topright" || anc == "bottomright";
                if (!isRight[i]) {
                    if (t == "text") {
                        float measuredW = MeasureTextWidth(g, SkinTemplateEngine.Expand(el.Text, firstDev, snap, 0), el.FontFamily, el.FontSize, el.Bold);
                        float configuredW = rect.Width > 0f ? rect.Width : 120f;
                        float visualW = Math.Max(16f, Math.Min(configuredW, measuredW + 4f));
                        float minReadable = Math.Min(visualW, 56f);
                        minLeftRightEdge[i] = rect.X + minReadable;
                    } else {
                        minLeftRightEdge[i] = rect.Right;
                    }
                }
            }

            // Pass 1: Skip right-anchored root elements that would collide with any left-anchored element in the same vertical band
            for (int i = 0; i < count; i++) {
                if (!visible[i] || isDecor[i] || !isRight[i]) continue;
                var rRect = plan[i].Rect;
                for (int j = 0; j < count; j++) {
                    if (!visible[j] || isDecor[j] || isRight[j]) continue;
                    var lRect = plan[j].Rect;
                    float overlapY = Math.Min(rRect.Bottom, lRect.Bottom) - Math.Max(rRect.Top, lRect.Top);
                    if (overlapY <= 2f) continue;
                    float padGap = String.Equals(elements[j].Type, "text", StringComparison.OrdinalIgnoreCase) ? 6f : 4f;
                    if (rRect.Left < minLeftRightEdge[j] + padGap) {
                        plan[i].Skip = true;
                        break;
                    }
                }
            }

            // Keep overlapping right-anchored pill + text pairs atomic (never leave orphaned text without its pill)
            bool propagated = true;
            while (propagated) {
                propagated = false;
                for (int i = 0; i < count; i++) {
                    if (!visible[i] || isDecor[i] || !isRight[i] || plan[i].Skip) continue;
                    for (int j = 0; j < count; j++) {
                        if (!visible[j] || isDecor[j] || !isRight[j] || !plan[j].Skip) continue;
                        if (plan[i].Rect.IntersectsWith(plan[j].Rect)) {
                            plan[i].Skip = true;
                            propagated = true;
                            break;
                        }
                    }
                }
            }

            // Pass 2: Clamp left-anchored root text width so it never collides with surviving right-anchored elements or bleeds past canvas right edge
            float edgePad = Math.Max(6f, canvasPadding);
            for (int i = 0; i < count; i++) {
                if (!visible[i] || isDecor[i] || isRight[i] || plan[i].Skip) continue;
                if (!String.Equals(elements[i].Type, "text", StringComparison.OrdinalIgnoreCase)) continue;
                var lRect = plan[i].Rect;
                float maxRight = canvasSize.Width - edgePad;
                for (int j = 0; j < count; j++) {
                    if (!visible[j] || isDecor[j] || !isRight[j] || plan[j].Skip) continue;
                    var rRect = plan[j].Rect;
                    float overlapY = Math.Min(rRect.Bottom, lRect.Bottom) - Math.Max(rRect.Top, lRect.Top);
                    if (overlapY <= 2f) continue;
                    if (rRect.Left > lRect.X) maxRight = Math.Min(maxRight, rRect.Left - 6f);
                }
                float configuredW = lRect.Width > 0f ? lRect.Width : 120f;
                float clampedW = Math.Max(16f, Math.Min(configuredW, maxRight - lRect.X));
                plan[i].Rect = new RectangleF(lRect.X, lRect.Y, clampedW, lRect.Height);
            }

            return plan;
        }

        static float MeasureTextWidth(Graphics g, string text, string fontFamily, float fontSize, bool bold) {
            if (String.IsNullOrEmpty(text)) return 0f;
            float px = Math.Max(7f, fontSize);
            if (g == null) return text.Length * px * 0.72f;
            string fam = String.IsNullOrWhiteSpace(fontFamily) ? "Segoe UI" : fontFamily;
            using (var font = new Font(fam, px, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel))
            using (var sf = StringFormat.GenericTypographic) {
                return g.MeasureString(text, font, 1000, sf).Width;
            }
        }

        static void DrawElementSafe(Graphics g, SkinElement el, float ox, float oy, SizeF containerSize, bool isRoot, ApiDeviceSnapshot dev, ApiSnapshot snap, int deviceIndex, LoadedSkin skin, bool staleOffline, RectangleF? rectOverride = null) {
            if (el == null) return;
            try {
                DrawElement(g, el, ox, oy, containerSize, isRoot, dev, snap, deviceIndex, skin, staleOffline, rectOverride);
            } catch (Exception ex) {
                Debug.WriteLine("SkinRenderer.DrawElement skipped (" + (el.Type ?? "?") + "): " + ex.GetType().Name);
            }
        }

        static RectangleF ResolveElementRect(SkinElement el, float ox, float oy, SizeF containerSize, bool isRoot) {
            float w = el.Width;
            float h = el.Height;
            if (el.Type == "brackets") {
                if (w <= 0f) w = Math.Max(8f, containerSize.Width - el.X * 2f);
                if (h <= 0f) h = Math.Max(8f, containerSize.Height - el.Y * 2f);
            } else if (el.Type == "line") {
                if (w <= 0f && h <= 0f) w = Math.Max(4f, containerSize.Width - el.X * 2f);
            } else if (el.Type == "dots") {
                if (w <= 0f) w = el.Cols * el.DotSize + Math.Max(0, el.Cols - 1) * el.DotGap;
                if (h <= 0f) h = el.Rows * el.DotSize + Math.Max(0, el.Rows - 1) * el.DotGap;
            }
            w = Math.Max(0f, w);
            h = Math.Max(0f, h);

            float x = ox + el.X;
            float y = oy + el.Y;
            if (isRoot) {
                string anc = (el.Anchor ?? "topleft").ToLowerInvariant();
                if (anc == "topright" || anc == "bottomright") x = containerSize.Width - el.X - w;
                if (anc == "bottomleft" || anc == "bottomright") y = containerSize.Height - el.Y - h;
            }
            return new RectangleF(x, y, w, h);
        }

        static void DrawElement(Graphics g, SkinElement el, float ox, float oy, SizeF containerSize, bool isRoot, ApiDeviceSnapshot dev, ApiSnapshot snap, int deviceIndex, LoadedSkin skin, bool staleOffline, RectangleF? rectOverride = null) {
            if (!SkinTemplateEngine.MatchesCondition(el.VisibleWhen, dev, deviceIndex)) return;

            var rect = rectOverride.HasValue ? rectOverride.Value : ResolveElementRect(el, ox, oy, containerSize, isRoot);
            float alphaMul = Math.Max(0f, Math.Min(1f, el.Opacity)) * (staleOffline ? 0.58f : 1f);
            if (alphaMul <= 0.01f) return;

            switch (el.Type) {
                case "rect":
                case "pill": {
                    float rad = el.Type == "pill" ? Math.Min(rect.Width, rect.Height) / 2f : Math.Min(el.CornerRadius, Math.Min(rect.Width, rect.Height) / 2f);
                    Color fill = ScaleAlpha(SkinColorParser.Resolve(el.Fill, dev, el.ColorStops, Color.Transparent), alphaMul);
                    Color? fillEnd = null;
                    if (!String.IsNullOrWhiteSpace(el.FillEnd)) {
                        fillEnd = ScaleAlpha(SkinColorParser.Resolve(el.FillEnd, dev, null, fill), alphaMul);
                    }
                    Color stroke = ScaleAlpha(SkinColorParser.Resolve(el.Stroke, dev, el.ColorStops, Color.Transparent), alphaMul);
                    if (rect.Width > 0.5f && rect.Height > 0.5f) {
                        using (var path = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, rad)) {
                            if (fill.A > 0 || (fillEnd.HasValue && fillEnd.Value.A > 0)) {
                                FillPathSolidOrGradient(g, path, rect, fill, fillEnd, el.GradientAngle);
                            }
                            if (stroke.A > 0 && el.StrokeWidth > 0f) using (var pen = new Pen(stroke, el.StrokeWidth)) g.DrawPath(pen, path);
                        }
                    }
                    break;
                }
                case "line": {
                    Color col = ScaleAlpha(SkinColorParser.Resolve(!String.IsNullOrWhiteSpace(el.Color) ? el.Color : el.Stroke, dev, el.ColorStops, Color.FromArgb(90, 255, 255, 255)), alphaMul);
                    if (col.A <= 0) break;
                    float x1 = rect.X;
                    float y1 = rect.Y;
                    float x2 = rect.Width >= rect.Height ? rect.Right : rect.X;
                    float y2 = rect.Width >= rect.Height ? rect.Y : rect.Bottom;
                    if (Math.Abs(x2 - x1) < 0.5f && Math.Abs(y2 - y1) < 0.5f) break;
                    if (!String.IsNullOrWhiteSpace(el.FillEnd)) {
                        Color endCol = ScaleAlpha(SkinColorParser.Resolve(el.FillEnd, dev, null, col), alphaMul);
                        var gradRect = new RectangleF(Math.Min(x1, x2) - 1f, Math.Min(y1, y2) - 1f, Math.Max(2f, Math.Abs(x2 - x1) + 2f), Math.Max(2f, Math.Abs(y2 - y1) + 2f));
                        using (var lgb = new LinearGradientBrush(gradRect, col, endCol, rect.Width >= rect.Height ? 0f : 90f))
                        using (var pen = new Pen(lgb, Math.Max(0.75f, el.StrokeWidth))) {
                            g.DrawLine(pen, x1, y1, x2, y2);
                        }
                    } else {
                        using (var pen = new Pen(col, Math.Max(0.75f, el.StrokeWidth))) {
                            g.DrawLine(pen, x1, y1, x2, y2);
                        }
                    }
                    break;
                }
                case "brackets": {
                    if (rect.Width < 8f || rect.Height < 8f) break;
                    Color col = ScaleAlpha(SkinColorParser.Resolve(!String.IsNullOrWhiteSpace(el.Color) ? el.Color : el.Stroke, dev, el.ColorStops, Color.FromArgb(255, 34, 211, 238)), alphaMul);
                    if (col.A <= 0) break;
                    float arm = Math.Min(el.ArmLength, Math.Min(rect.Width, rect.Height) / 3f);
                    float sw = Math.Max(1f, el.StrokeWidth);
                    using (var pen = new Pen(col, sw) { StartCap = LineCap.Square, EndCap = LineCap.Square }) {
                        // Top-left
                        g.DrawLine(pen, rect.Left, rect.Top + arm, rect.Left, rect.Top);
                        g.DrawLine(pen, rect.Left, rect.Top, rect.Left + arm, rect.Top);
                        // Top-right
                        g.DrawLine(pen, rect.Right - arm, rect.Top, rect.Right, rect.Top);
                        g.DrawLine(pen, rect.Right, rect.Top, rect.Right, rect.Top + arm);
                        // Bottom-left
                        g.DrawLine(pen, rect.Left, rect.Bottom - arm, rect.Left, rect.Bottom);
                        g.DrawLine(pen, rect.Left, rect.Bottom, rect.Left + arm, rect.Bottom);
                        // Bottom-right
                        g.DrawLine(pen, rect.Right - arm, rect.Bottom, rect.Right, rect.Bottom);
                        g.DrawLine(pen, rect.Right, rect.Bottom, rect.Right, rect.Bottom - arm);
                    }
                    break;
                }
                case "dots": {
                    Color col = ScaleAlpha(SkinColorParser.Resolve(!String.IsNullOrWhiteSpace(el.Color) ? el.Color : el.Fill, dev, el.ColorStops, Color.FromArgb(72, 255, 255, 255)), alphaMul);
                    if (col.A <= 0) break;
                    float ds = el.DotSize;
                    float step = ds + el.DotGap;
                    using (var br = new SolidBrush(col)) {
                        for (int r = 0; r < el.Rows; r++) {
                            for (int c = 0; c < el.Cols; c++) {
                                g.FillEllipse(br, rect.X + c * step, rect.Y + r * step, ds, ds);
                            }
                        }
                    }
                    break;
                }
                case "text": {
                    string text = SkinTemplateEngine.Expand(el.Text, dev, snap, deviceIndex);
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
                    Color track = ScaleAlpha(SkinColorParser.Resolve(el.TrackColor, dev, null, Color.FromArgb(95, 148, 163, 184)), alphaMul);
                    Color fill = ResolveBatteryMetricColor(el, dev, alphaMul);
                    Color? fillEnd = null;
                    if (!String.IsNullOrWhiteSpace(el.FillEnd)) {
                        fillEnd = ScaleAlpha(SkinColorParser.Resolve(el.FillEnd, dev, null, fill), alphaMul);
                    }
                    float ratio = (dev != null && dev.Percent.HasValue) ? Math.Max(0f, Math.Min(100, dev.Percent.Value)) / 100f : 0f;

                    if (el.Segments > 1) {
                        int segCount = Math.Min(SkinSecurity.MaxBarSegments, el.Segments);
                        float gap = Math.Min(el.SegmentGap, rect.Width / Math.Max(2, segCount * 2));
                        float segW = (rect.Width - gap * (segCount - 1)) / segCount;
                        if (segW < 1.5f) break;
                        int lit = ratio <= 0f ? 0 : Math.Max(1, (int)Math.Round(ratio * segCount));
                        float segRad = Math.Min(el.CornerRadius, Math.Min(segW, rect.Height) / 2f);
                        for (int s = 0; s < segCount; s++) {
                            var sr = new RectangleF(rect.X + s * (segW + gap), rect.Y, segW, rect.Height);
                            using (var sp = RoundRect(sr.X, sr.Y, sr.Width, sr.Height, segRad)) {
                                if (s < lit) FillPathSolidOrGradient(g, sp, sr, fill, fillEnd, el.GradientAngle);
                                else using (var tb = new SolidBrush(track)) g.FillPath(tb, sp);
                            }
                        }
                        break;
                    }

                    float rad = Math.Min(el.CornerRadius > 0f ? el.CornerRadius : Math.Min(rect.Width, rect.Height) / 2f, Math.Min(rect.Width, rect.Height) / 2f);
                    using (var trackPath = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, rad))
                    using (var tb = new SolidBrush(track)) {
                        g.FillPath(tb, trackPath);
                    }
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
                        using (var fp = RoundRect(fillRect.X, fillRect.Y, fillRect.Width, fillRect.Height, fr)) {
                            FillPathSolidOrGradient(g, fp, fillRect, fill, fillEnd, el.GradientAngle);
                        }
                    }
                    break;
                }
                case "ring": {
                    float diameter = Math.Min(rect.Width, rect.Height);
                    if (diameter < 6f) break;
                    float stroke = Math.Max(1.5f, Math.Min(diameter / 3f, el.StrokeWidth > 0f ? el.StrokeWidth : 3.5f));
                    var arcRect = new RectangleF(rect.X + (rect.Width - diameter) / 2f + stroke / 2f, rect.Y + (rect.Height - diameter) / 2f + stroke / 2f, diameter - stroke, diameter - stroke);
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
                    if (el.Ticks > 1) {
                        int tickCount = Math.Min(SkinSecurity.MaxRingTicks, el.Ticks);
                        float cx = arcRect.X + arcRect.Width / 2f;
                        float cy = arcRect.Y + arcRect.Height / 2f;
                        float outerR = arcRect.Width / 2f + stroke * 0.65f;
                        float innerR = Math.Max(2f, outerR - 3f);
                        Color tickCol = ScaleAlpha(SkinColorParser.Resolve(!String.IsNullOrWhiteSpace(el.Stroke) ? el.Stroke : el.TrackColor, dev, null, Color.FromArgb(130, 120, 113, 108)), alphaMul);
                        using (var tickPen = new Pen(tickCol, 1f)) {
                            for (int t = 0; t < tickCount; t++) {
                                double deg = el.StartAngle + el.SweepAngle * (t / (double)(tickCount - 1));
                                double radAngle = deg * Math.PI / 180.0;
                                float cos = (float)Math.Cos(radAngle);
                                float sin = (float)Math.Sin(radAngle);
                                g.DrawLine(tickPen, cx + innerR * cos, cy + innerR * sin, cx + outerR * cos, cy + outerR * sin);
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

        static void FillPathSolidOrGradient(Graphics g, GraphicsPath path, RectangleF bounds, Color startCol, Color? endCol, float angle) {
            if (endCol.HasValue && endCol.Value != startCol && bounds.Width > 1.5f && bounds.Height > 1.5f) {
                using (var lgb = new LinearGradientBrush(bounds, startCol, endCol.Value, angle)) {
                    g.FillPath(lgb, path);
                }
            } else {
                using (var br = new SolidBrush(startCol)) {
                    g.FillPath(br, path);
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
                } else if (kind == "speaker") {
                    PointF[] cone = {
                        new PointF(cx - side * 0.34f, cy - side * 0.14f),
                        new PointF(cx - side * 0.16f, cy - side * 0.14f),
                        new PointF(cx + side * 0.06f, cy - side * 0.34f),
                        new PointF(cx + side * 0.06f, cy + side * 0.34f),
                        new PointF(cx - side * 0.16f, cy + side * 0.14f),
                        new PointF(cx - side * 0.34f, cy + side * 0.14f)
                    };
                    g.FillPolygon(br, cone);
                    float r1 = side * 0.24f;
                    float r2 = side * 0.4f;
                    g.DrawArc(pen, cx - r1 * 0.6f, cy - r1, r1 * 2f, r1 * 2f, -45f, 90f);
                    g.DrawArc(pen, cx - r2 * 0.6f, cy - r2, r2 * 2f, r2 * 2f, -45f, 90f);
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
