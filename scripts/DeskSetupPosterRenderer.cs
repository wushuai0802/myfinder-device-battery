using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using AtkBattery;

namespace AtkBatteryTray {
    internal sealed class DeskSetupPosterItem {
        internal string Key;
        internal string Name;
        internal string Kind;
        internal int? Percent;
        internal bool Charging;
        internal bool Online;
        internal bool IsShowcase;
        internal string StatusLine;
        internal string EtaLine;
        internal string BadgeTag;
        internal string SpecsText;
        internal string CompanionText;
        internal string AmbientStyle;
        internal string CustomImagePath;
        internal string CustomImageFit;
    }

    internal sealed class DeskSetupPosterOptions {
        internal string AspectMode = "landscape"; // "landscape" (1920x1080) | "portrait" (1080x1920)
        internal string ThemeId = "obsidian";     // "mist" | "obsidian" | "gold" | "aurora" | "sakura" | "cyber"
        internal bool ShowBatteryDetails = true;
        internal bool ShowWatermark = true;
        internal SupporterBadgeInfo SupporterBadge;
        internal DateTime GeneratedAtLocal = DateTime.Now;
    }

    // Pure off-screen GDI+ desk setup poster generator. Supports 16:9 desktop landscape and 9:16 social portrait
    // layouts, 6 visual finishes (2 free + 4 supporter collector finishes), transparent device photos, and zero GDI leaks.
    internal static class DeskSetupPosterRenderer {
        internal static readonly string[] AllThemes = new[] {
            "mist", "obsidian", "gold", "aurora", "sakura", "cyber"
        };

        internal static bool IsSupporterOnlyTheme(string themeId) {
            string id = NormalizeThemeId(themeId);
            return id == "gold" || id == "aurora" || id == "sakura" || id == "cyber";
        }

        internal static string NormalizeThemeId(string themeId) {
            if (String.IsNullOrWhiteSpace(themeId)) return "obsidian";
            string t = themeId.Trim().ToLowerInvariant();
            for (int i = 0; i < AllThemes.Length; i++) {
                if (String.Equals(AllThemes[i], t, StringComparison.Ordinal)) return AllThemes[i];
            }
            return "obsidian";
        }

        internal static string LabelForTheme(string themeId) {
            switch (NormalizeThemeId(themeId)) {
                case "mist": return "晨雾白";
                case "obsidian": return "深空曜石";
                case "gold": return "曜金流光";
                case "aurora": return "极光幻彩";
                case "sakura": return "樱霞柔璃";
                case "cyber": return "赛博霓虹";
                default: return "深空曜石";
            }
        }

        sealed class PosterPalette {
            internal Color BgA, BgB, BgC;
            internal Color GlowA, GlowB;
            internal Color CardBg, CardBgEnd, CardBorder;
            internal Color TextMain, TextSub, Accent, ChipBg;
            internal bool Dark;
        }

        static PosterPalette ResolvePalette(string themeId) {
            switch (NormalizeThemeId(themeId)) {
                case "mist":
                    return new PosterPalette {
                        BgA = Color.FromArgb(245, 247, 251),
                        BgB = Color.FromArgb(232, 238, 247),
                        BgC = Color.FromArgb(224, 232, 245),
                        GlowA = Color.FromArgb(55, 59, 130, 246),
                        GlowB = Color.FromArgb(40, 16, 185, 129),
                        CardBg = Color.FromArgb(232, 255, 255, 255),
                        CardBgEnd = Color.FromArgb(214, 248, 250, 252),
                        CardBorder = Color.FromArgb(95, 148, 163, 184),
                        TextMain = Color.FromArgb(15, 23, 42),
                        TextSub = Color.FromArgb(71, 85, 105),
                        Accent = Color.FromArgb(37, 99, 235),
                        ChipBg = Color.FromArgb(28, 37, 99, 235),
                        Dark = false
                    };
                case "gold":
                    return new PosterPalette {
                        BgA = Color.FromArgb(24, 20, 15),
                        BgB = Color.FromArgb(38, 30, 19),
                        BgC = Color.FromArgb(18, 15, 12),
                        GlowA = Color.FromArgb(72, 234, 179, 8),
                        GlowB = Color.FromArgb(48, 245, 158, 11),
                        CardBg = Color.FromArgb(195, 42, 34, 22),
                        CardBgEnd = Color.FromArgb(180, 28, 23, 16),
                        CardBorder = Color.FromArgb(128, 234, 196, 108),
                        TextMain = Color.FromArgb(254, 249, 235),
                        TextSub = Color.FromArgb(219, 198, 156),
                        Accent = Color.FromArgb(245, 196, 81),
                        ChipBg = Color.FromArgb(46, 245, 196, 81),
                        Dark = true
                    };
                case "aurora":
                    return new PosterPalette {
                        BgA = Color.FromArgb(12, 24, 38),
                        BgB = Color.FromArgb(18, 42, 56),
                        BgC = Color.FromArgb(15, 21, 44),
                        GlowA = Color.FromArgb(72, 45, 212, 191),
                        GlowB = Color.FromArgb(62, 56, 189, 248),
                        CardBg = Color.FromArgb(176, 24, 42, 62),
                        CardBgEnd = Color.FromArgb(168, 16, 28, 48),
                        CardBorder = Color.FromArgb(118, 94, 234, 212),
                        TextMain = Color.FromArgb(240, 253, 250),
                        TextSub = Color.FromArgb(167, 214, 222),
                        Accent = Color.FromArgb(45, 212, 191),
                        ChipBg = Color.FromArgb(44, 45, 212, 191),
                        Dark = true
                    };
                case "sakura":
                    return new PosterPalette {
                        BgA = Color.FromArgb(255, 244, 247),
                        BgB = Color.FromArgb(253, 231, 240),
                        BgC = Color.FromArgb(243, 232, 255),
                        GlowA = Color.FromArgb(62, 244, 114, 182),
                        GlowB = Color.FromArgb(44, 192, 132, 252),
                        CardBg = Color.FromArgb(230, 255, 255, 255),
                        CardBgEnd = Color.FromArgb(215, 255, 245, 249),
                        CardBorder = Color.FromArgb(110, 244, 114, 182),
                        TextMain = Color.FromArgb(68, 28, 52),
                        TextSub = Color.FromArgb(131, 74, 106),
                        Accent = Color.FromArgb(219, 39, 119),
                        ChipBg = Color.FromArgb(30, 219, 39, 119),
                        Dark = false
                    };
                case "cyber":
                    return new PosterPalette {
                        BgA = Color.FromArgb(11, 10, 32),
                        BgB = Color.FromArgb(22, 14, 48),
                        BgC = Color.FromArgb(8, 26, 46),
                        GlowA = Color.FromArgb(78, 168, 85, 247),
                        GlowB = Color.FromArgb(66, 34, 211, 238),
                        CardBg = Color.FromArgb(182, 22, 20, 52),
                        CardBgEnd = Color.FromArgb(170, 12, 26, 48),
                        CardBorder = Color.FromArgb(128, 34, 211, 238),
                        TextMain = Color.FromArgb(236, 254, 255),
                        TextSub = Color.FromArgb(186, 174, 244),
                        Accent = Color.FromArgb(34, 211, 238),
                        ChipBg = Color.FromArgb(44, 34, 211, 238),
                        Dark = true
                    };
                default: // obsidian
                    return new PosterPalette {
                        BgA = Color.FromArgb(15, 18, 25),
                        BgB = Color.FromArgb(24, 28, 38),
                        BgC = Color.FromArgb(13, 16, 22),
                        GlowA = Color.FromArgb(52, 56, 189, 248),
                        GlowB = Color.FromArgb(40, 16, 185, 129),
                        CardBg = Color.FromArgb(202, 32, 37, 49),
                        CardBgEnd = Color.FromArgb(185, 22, 26, 36),
                        CardBorder = Color.FromArgb(88, 148, 163, 184),
                        TextMain = Color.FromArgb(248, 250, 252),
                        TextSub = Color.FromArgb(148, 163, 184),
                        Accent = Color.FromArgb(56, 189, 248),
                        ChipBg = Color.FromArgb(40, 56, 189, 248),
                        Dark = true
                    };
            }
        }

        internal static Bitmap Render(IList<DeskSetupPosterItem> items, DeskSetupPosterOptions options, int targetWidth = 0, int targetHeight = 0) {
            var opt = options ?? new DeskSetupPosterOptions();
            bool portrait = String.Equals(opt.AspectMode, "portrait", StringComparison.OrdinalIgnoreCase);
            bool card34 = String.Equals(opt.AspectMode, "card34", StringComparison.OrdinalIgnoreCase);
            bool vertical = portrait || card34;
            float baseW = portrait ? 1080f : (card34 ? 1200f : 1920f);
            float baseH = portrait ? 1920f : (card34 ? 1600f : 1080f);
            int outW = targetWidth > 0 ? targetWidth : (int)baseW;
            int outH = targetHeight > 0 ? targetHeight : (int)baseH;
            float scaleX = outW / baseW;
            float scaleY = outH / baseH;
            float scale = Math.Min(scaleX, scaleY);

            var pal = ResolvePalette(opt.ThemeId);
            var list = new List<DeskSetupPosterItem>();
            if (items != null) {
                for (int i = 0; i < items.Count && list.Count < 8; i++) {
                    if (items[i] != null) list.Add(items[i]);
                }
            }

            var bmp = new Bitmap(outW, outH, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp)) {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                // 离屏高清合成图（供保存/缩放预览）使用 AntiAliasGridFit + 轻度对比度增强，避免缩放时产生次像素彩边
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.TextContrast = 2;
                g.ScaleTransform(scale, scale);

                // 1. Ambient multi-stop backdrop
                var fullRect = new RectangleF(0, 0, baseW, baseH);
                using (var bgBrush = new LinearGradientBrush(fullRect, pal.BgA, pal.BgC, portrait ? 128f : 138f)) {
                    var cb = new ColorBlend(3);
                    cb.Colors = new[] { pal.BgA, pal.BgB, pal.BgC };
                    cb.Positions = new[] { 0f, 0.52f, 1f };
                    bgBrush.InterpolationColors = cb;
                    g.FillRectangle(bgBrush, fullRect);
                }
                DrawAmbientGlow(g, new RectangleF(-baseW * 0.14f, -baseH * 0.18f, baseW * 0.72f, baseH * 0.72f), pal.GlowA);
                DrawAmbientGlow(g, new RectangleF(baseW * 0.45f, baseH * 0.42f, baseW * 0.72f, baseH * 0.72f), pal.GlowB);

                // Subtle architectural border inset
                float padX = portrait ? 64f : 88f;
                float padTop = portrait ? 78f : 68f;
                float padBot = portrait ? 72f : 56f;

                // 2. Header band
                int onlineCount = 0;
                int batteryTotal = 0;
                for (int i = 0; i < list.Count; i++) {
                    if (list[i].IsShowcase) continue;
                    batteryTotal++;
                    if (list[i].Online) onlineCount++;
                }
                string statsText = batteryTotal > 0
                    ? (onlineCount + " / " + batteryTotal + " 台在线" + (list.Count > batteryTotal ? " · " + (list.Count - batteryTotal) + " 张展示卡" : ""))
                    : (list.Count > 0 ? list.Count + " 张设备墙展示" : "等待接入设备");

                using (var titleFont = new Font("Microsoft YaHei UI", portrait ? 48f : 52f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var subFont = new Font("Microsoft YaHei UI", portrait ? 24f : 22f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var chipFont = new Font("Microsoft YaHei UI", portrait ? 22f : 20f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var titleBrush = new SolidBrush(pal.TextMain))
                using (var subBrush = new SolidBrush(pal.TextSub))
                using (var accentBrush = new SolidBrush(pal.Accent)) {
                    using (var accentBar = VisualDesign.RoundRect(padX, padTop + 8f, 10f, portrait ? 52f : 54f, 5f)) {
                        g.FillPath(accentBrush, accentBar);
                    }
                    g.DrawString("我的桌面外设电量墙", titleFont, titleBrush, padX + 28f, padTop);
                    string dateLine = opt.GeneratedAtLocal.ToString("yyyy-MM-dd HH:mm") + "  ·  " + DeskSetupPosterRenderer.LabelForTheme(opt.ThemeId);
                    g.DrawString(dateLine, subFont, subBrush, padX + 30f, padTop + (portrait ? 66f : 68f));

                    SizeF chipSz = g.MeasureString(statsText, chipFont);
                    float chipW = chipSz.Width + 40f;
                    float chipH = 44f;
                    float chipX = portrait ? padX + 28f : (baseW - padX - chipW);
                    float chipY = portrait ? padTop + 112f : padTop + 16f;
                    var chipRect = new RectangleF(chipX, chipY, chipW, chipH);
                    using (var cp = VisualDesign.RoundRect(chipRect.X, chipRect.Y, chipRect.Width, chipRect.Height, chipH / 2f))
                    using (var cbg = new SolidBrush(pal.ChipBg))
                    using (var cpen = new Pen(Color.FromArgb(pal.Dark ? 110 : 80, pal.Accent), 1.5f)) {
                        g.FillPath(cbg, cp);
                        g.DrawPath(cpen, cp);
                    }
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
                        g.DrawString(statsText, chipFont, accentBrush, chipRect, sf);
                    }
                }

                // 3. Adaptive device grid
                float gridTop = vertical ? padTop + (card34 ? 176f : 190f) : padTop + 128f;
                float footerH = 82f;
                float gridH = Math.Max(200f, baseH - gridTop - padBot - footerH);
                float gridW = baseW - padX * 2f;

                if (list.Count == 0) {
                    var emptyRect = new RectangleF(padX, gridTop + gridH * 0.2f, gridW, gridH * 0.56f);
                    DrawPosterGlassRect(g, emptyRect, pal, 32f);
                    using (var ef = new Font("Microsoft YaHei UI", 34f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var eb = new SolidBrush(pal.TextSub))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
                        g.DrawString("连接外设或添加展示卡后，即可生成专属桌搭海报", ef, eb, emptyRect, sf);
                    }
                } else {
                    int cols, rows;
                    if (vertical) {
                        cols = list.Count == 1 ? 1 : 2;
                        rows = (int)Math.Ceiling((double)list.Count / cols);
                    } else {
                        if (list.Count <= 2) cols = list.Count;
                        else if (list.Count <= 4) cols = list.Count;
                        else if (list.Count <= 6) cols = 3;
                        else cols = 4;
                        rows = (int)Math.Ceiling((double)list.Count / cols);
                    }
                    float gap = vertical ? 28f : 32f;
                    float cardW = (gridW - gap * (cols - 1)) / cols;
                    float cardH = Math.Min(vertical ? 480f : 560f, (gridH - gap * (rows - 1)) / rows);
                    float totalGridH = rows * cardH + (rows - 1) * gap;
                    float startY = gridTop + Math.Max(0f, (gridH - totalGridH) / 2f);

                    for (int i = 0; i < list.Count; i++) {
                        int r = i / cols;
                        int c = i % cols;
                        int itemsInRow = Math.Min(cols, list.Count - r * cols);
                        float rowW = itemsInRow * cardW + (itemsInRow - 1) * gap;
                        float rowStartX = padX + (gridW - rowW) / 2f;
                        var cardRect = new RectangleF(rowStartX + c * (cardW + gap), startY + r * (cardH + gap), cardW, cardH);
                        DrawDevicePosterCard(g, cardRect, list[i], pal, opt.ShowBatteryDetails);
                    }
                }

                // 4. Footer: optional supporter honor signature & minimal watermark
                float footY = baseH - padBot - 52f;
                using (var footLine = new Pen(Color.FromArgb(pal.Dark ? 42 : 34, pal.TextSub), 1.2f)) {
                    g.DrawLine(footLine, padX, footY - 16f, baseW - padX, footY - 16f);
                }
                if (opt.SupporterBadge != null) {
                    Color bAccent = opt.SupporterBadge.AccentColor(pal.Dark);
                    var bRect = new RectangleF(padX, footY, 44f, 44f);
                    using (var bp = new SolidBrush(Color.FromArgb(pal.Dark ? 55 : 35, bAccent))) g.FillEllipse(bp, bRect);
                    using (var bpen = new Pen(Color.FromArgb(180, bAccent), 1.8f)) g.DrawEllipse(bpen, bRect);
                    CompactRenderer.DrawSymbol(g, opt.SupporterBadge.BadgeStyle, new RectangleF(bRect.X + 10f, bRect.Y + 10f, 24f, 24f), bAccent);
                    using (var sigFont = new Font("Microsoft YaHei UI", 22f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var sigSub = new Font("Microsoft YaHei UI", 17f, FontStyle.Regular, GraphicsUnit.Pixel))
                    using (var sb1 = new SolidBrush(pal.TextMain))
                    using (var sb2 = new SolidBrush(pal.TextSub)) {
                        g.DrawString(opt.SupporterBadge.Nickname + " · " + opt.SupporterBadge.TierLabel, sigFont, sb1, padX + 58f, footY + 2f);
                        g.DrawString("签发于 " + opt.SupporterBadge.IssuedDate, sigSub, sb2, padX + 58f, footY + 30f);
                    }
                }
                if (opt.ShowWatermark) {
                    using (var wmFont = new Font("Microsoft YaHei UI", portrait ? 20f : 22f, FontStyle.Regular, GraphicsUnit.Pixel))
                    using (var wmBrush = new SolidBrush(Color.FromArgb(pal.Dark ? 175 : 155, pal.TextSub)))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center }) {
                        g.DrawString("MyFinder Device Battery · 开源桌面外设电量", wmFont, wmBrush, new RectangleF(padX, footY, baseW - padX * 2f, 48f), sf);
                    }
                }
            }
            return bmp;
        }

        static void DrawAmbientGlow(Graphics g, RectangleF bounds, Color centerColor) {
            if (centerColor.A <= 0) return;
            using (var path = new GraphicsPath()) {
                path.AddEllipse(bounds);
                using (var pgb = new PathGradientBrush(path)) {
                    pgb.CenterColor = centerColor;
                    pgb.SurroundColors = new[] { Color.FromArgb(0, centerColor) };
                    g.FillPath(pgb, path);
                }
            }
        }

        static void DrawPosterGlassRect(Graphics g, RectangleF rect, PosterPalette pal, float radius) {
            using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius)) {
                using (var fill = new LinearGradientBrush(rect, pal.CardBg, pal.CardBgEnd, 145f)) {
                    g.FillPath(fill, path);
                }
                using (var pen = new Pen(pal.CardBorder, 1.8f)) {
                    g.DrawPath(pen, path);
                }
            }
        }

        static void DrawDevicePosterCard(Graphics g, RectangleF rect, DeskSetupPosterItem item, PosterPalette pal, bool showBatteryDetails) {
            DrawPosterGlassRect(g, rect, pal, 28f);

            float innerPad = Math.Max(22f, rect.Width * 0.08f);
            float imgAreaTop = rect.Y + innerPad + 10f;
            float imgAreaH = rect.Height * 0.54f;
            var imgArea = new RectangleF(rect.X + innerPad, imgAreaTop, rect.Width - innerPad * 2f, imgAreaH);

            bool drewImage = false;
            if (!String.IsNullOrEmpty(item.CustomImagePath)) {
                drewImage = CustomDeviceCardImageStore.TryDrawImageFileForPoster(g, item.CustomImagePath, imgArea, item.CustomImageFit, 18f);
            }
            if (!drewImage) {
                float ringSize = Math.Min(imgArea.Width, imgArea.Height) * 0.72f;
                var ringRect = new RectangleF(imgArea.X + (imgArea.Width - ringSize) / 2f, imgArea.Y + (imgArea.Height - ringSize) / 2f, ringSize, ringSize);
                Color ringColor = (!item.IsShowcase && item.Online && item.Percent.HasValue)
                    ? ThemePalette.LevelColor(item.Percent, pal.Dark)
                    : pal.Accent;
                using (var trackPen = new Pen(Color.FromArgb(pal.Dark ? 45 : 32, pal.TextSub), Math.Max(8f, ringSize * 0.085f))) {
                    g.DrawEllipse(trackPen, ringRect);
                }
                if (!item.IsShowcase && item.Online && item.Percent.HasValue) {
                    float sweep = Math.Max(6f, Math.Min(360f, item.Percent.Value * 3.6f));
                    using (var arcPen = new Pen(ringColor, Math.Max(8f, ringSize * 0.085f)) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                        g.DrawArc(arcPen, ringRect, -90f, sweep);
                    }
                    if (showBatteryDetails) {
                        using (var pctFont = new Font("Microsoft YaHei UI", Math.Max(26f, ringSize * 0.25f), FontStyle.Bold, GraphicsUnit.Pixel))
                        using (var pb = new SolidBrush(pal.TextMain))
                        using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
                            g.DrawString(item.Percent.Value + "%", pctFont, pb, ringRect, sf);
                        }
                    }
                } else {
                    float iconSz = ringSize * 0.34f;
                    CompactRenderer.DrawSymbol(g, item.Kind ?? "device", new RectangleF(ringRect.X + (ringRect.Width - iconSz) / 2f, ringRect.Y + (ringRect.Height - iconSz) / 2f, iconSz, iconSz), pal.TextSub);
                }
            } else if (showBatteryDetails && !item.IsShowcase && item.Percent.HasValue) {
                // Floating battery pill on custom photo corner
                string pText = (item.Charging ? "⚡ " : "") + item.Percent.Value + "%";
                Color badgeCol = item.Online ? ThemePalette.LevelColor(item.Percent, pal.Dark) : pal.TextSub;
                using (var pf = new Font("Microsoft YaHei UI", Math.Max(18f, Math.Min(26f, rect.Width * 0.068f)), FontStyle.Bold, GraphicsUnit.Pixel)) {
                    SizeF sz = g.MeasureString(pText, pf);
                    float bw = sz.Width + 24f;
                    float bh = sz.Height + 10f;
                    var pill = new RectangleF(rect.Right - innerPad - bw, rect.Y + innerPad, bw, bh);
                    using (var path = VisualDesign.RoundRect(pill.X, pill.Y, pill.Width, pill.Height, bh / 2f))
                    using (var fill = new SolidBrush(Color.FromArgb(pal.Dark ? 215 : 235, pal.Dark ? Color.FromArgb(18, 22, 30) : Color.White)))
                    using (var pen = new Pen(Color.FromArgb(165, badgeCol), 1.8f)) {
                        g.FillPath(fill, path);
                        g.DrawPath(pen, path);
                    }
                    using (var tb = new SolidBrush(badgeCol))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
                        g.DrawString(pText, pf, tb, pill, sf);
                    }
                }
            }

            // Device title & status footer
            float textY = imgArea.Bottom + 18f;
            float textW = rect.Width - innerPad * 2f;
            using (var nameFont = new Font("Microsoft YaHei UI", Math.Max(22f, Math.Min(32f, rect.Width * 0.082f)), FontStyle.Bold, GraphicsUnit.Pixel))
            using (var subFont = new Font("Microsoft YaHei UI", Math.Max(16f, Math.Min(22f, rect.Width * 0.056f)), FontStyle.Regular, GraphicsUnit.Pixel))
            using (var nameBrush = new SolidBrush(pal.TextMain))
            using (var subBrush = new SolidBrush(pal.TextSub))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap }) {
                g.DrawString(item.Name ?? "外设", nameFont, nameBrush, new RectangleF(rect.X + innerPad, textY, textW, 42f), sf);
                if (showBatteryDetails) {
                    string line;
                    if (item.IsShowcase) {
                        var parts = new List<string>();
                        if (!String.IsNullOrWhiteSpace(item.BadgeTag)) parts.Add(item.BadgeTag.Trim());
                        if (!String.IsNullOrWhiteSpace(item.SpecsText)) parts.Add(item.SpecsText.Trim());
                        if (!String.IsNullOrWhiteSpace(item.CompanionText)) parts.Add(item.CompanionText.Trim());
                        line = parts.Count > 0 ? String.Join(" · ", parts.ToArray()) : (!String.IsNullOrWhiteSpace(item.StatusLine) ? item.StatusLine : "桌面展示");
                    } else {
                        line = !String.IsNullOrWhiteSpace(item.EtaLine)
                            ? item.EtaLine
                            : (!String.IsNullOrWhiteSpace(item.StatusLine) ? item.StatusLine : (item.Online ? "在线" : "离线缓存"));
                    }
                    g.DrawString(line, subFont, subBrush, new RectangleF(rect.X + innerPad, textY + 42f, textW, 32f), sf);
                }
            }

            // Bottom subtle energy bar for battery items
            if (showBatteryDetails && !item.IsShowcase && item.Percent.HasValue) {
                float barH = 8f;
                float barY = rect.Bottom - innerPad - barH;
                var track = new RectangleF(rect.X + innerPad, barY, textW, barH);
                using (var tp = VisualDesign.RoundRect(track.X, track.Y, track.Width, track.Height, barH / 2f))
                using (var tbr = new SolidBrush(Color.FromArgb(pal.Dark ? 45 : 30, pal.TextSub))) {
                    g.FillPath(tbr, tp);
                }
                float fillW = Math.Max(barH, textW * Math.Max(0, Math.Min(100, item.Percent.Value)) / 100f);
                var fg = new RectangleF(track.X, track.Y, fillW, barH);
                Color barCol = item.Online ? ThemePalette.LevelColor(item.Percent, pal.Dark) : pal.TextSub;
                using (var fp = VisualDesign.RoundRect(fg.X, fg.Y, fg.Width, fg.Height, barH / 2f))
                using (var fbr = new SolidBrush(barCol)) {
                    g.FillPath(fbr, fp);
                }
            }
        }
    }
}
