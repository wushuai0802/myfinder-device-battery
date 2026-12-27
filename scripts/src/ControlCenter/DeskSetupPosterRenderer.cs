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
        internal string AspectMode = "landscape"; // "landscape" (1920x1080) | "card34" (1200x1600) | "portrait" (1080x1920)
        internal string LayoutMode = "bento";     // "bento" | "desk" | "shelf" | "grid"
        internal string ThemeId = "obsidian";     // "mist" | "obsidian" | "gold" | "aurora" | "sakura" | "cyber"
        internal string StampMode = "auto";       // "auto" | "none" | "coffee" | "founder"
        internal bool AllowStampPreview = false;  // true only for in-dialog locked-tier preview; exports always false
        internal string CustomTitle = null;
        internal bool ShowBatteryDetails = true;  // false = 纯配置单模式（隐藏所有电量与续航信息）
        internal bool ShowWatermark = true;
        internal SupporterBadgeInfo SupporterBadge;
        internal DateTime GeneratedAtLocal = DateTime.Now;
    }

    // Pure off-screen GDI+ desk setup poster generator (Poster 2.0).
    // Supports 16:9 / 3:4 / 9:16; Bento / Desk (Gear Loadout zones) / Shelf / Grid layouts up to 12 items;
    // dot-grid backdrop, viewfinder brackets, specular card top edges, monospace indices, spec chip tags,
    // glowing icon pedestals for showcase/specs-only items, 4-tier supporter stamps (free/supporter/coffee/founder),
    // and pure specs-only privacy mode. Zero GDI leaks.
    internal static class DeskSetupPosterRenderer {
        internal const int MaxItems = 12;
        internal const string StampAuto = "auto";
        internal const string StampNone = "none";
        internal const string StampCoffee = "coffee";
        internal const string StampFounder = "founder";

        internal static readonly string[] AllThemes = new[] {
            "mist", "obsidian", "gold", "aurora", "sakura", "cyber"
        };

        internal static readonly string[] AllLayouts = new[] {
            "bento", "desk", "shelf", "grid"
        };

        internal static readonly string[] AllStampModes = new[] {
            StampNone, StampCoffee, StampFounder
        };

        internal static string NormalizeStampMode(string stampMode) {
            if (String.IsNullOrWhiteSpace(stampMode)) return StampAuto;
            string s = stampMode.Trim().ToLowerInvariant();
            if (s == StampNone || s == StampCoffee || s == StampFounder || s == StampAuto) return s;
            return StampAuto;
        }

        internal static string LabelForStampMode(string stampMode) {
            switch (NormalizeStampMode(stampMode)) {
                case StampCoffee: return "咖啡纪念印章"; // hygiene:allow-cjk
                case StampFounder: return "18K 鎏金火漆"; // hygiene:allow-cjk
                case StampNone: return "无印章"; // hygiene:allow-cjk
                default: return "按档位自动"; // hygiene:allow-cjk
            }
        }

        internal static int RequiredTierRankForStamp(string stampMode) {
            string norm = NormalizeStampMode(stampMode);
            if (norm == StampFounder) return SupporterEntitlements.RankFounder;
            if (norm == StampCoffee) return SupporterEntitlements.RankCoffee;
            return SupporterEntitlements.RankFree;
        }

        internal static bool CanUseStampMode(SupporterBadgeInfo badge, string stampMode) {
            string norm = NormalizeStampMode(stampMode);
            if (norm == StampFounder) return SupporterEntitlements.CanUseFounderWaxSealStamp(badge);
            if (norm == StampCoffee) return SupporterEntitlements.CanUseCoffeePosterStamp(badge);
            return true;
        }

        internal static string ResolveEffectiveStampMode(DeskSetupPosterOptions options) {
            var opt = options ?? new DeskSetupPosterOptions();
            string requested = NormalizeStampMode(opt.StampMode);
            if (requested == StampNone) return StampNone;
            if (opt.AllowStampPreview && (requested == StampCoffee || requested == StampFounder)) {
                return requested;
            }
            if (requested == StampFounder) {
                if (SupporterEntitlements.CanUseFounderWaxSealStamp(opt.SupporterBadge)) return StampFounder;
                return StampNone;
            }
            if (requested == StampCoffee) {
                if (SupporterEntitlements.CanUseCoffeePosterStamp(opt.SupporterBadge)) return StampCoffee;
                return StampNone;
            }
            // auto mode: derive strictly from SupporterEntitlements
            if (SupporterEntitlements.CanUseFounderWaxSealStamp(opt.SupporterBadge)) return StampFounder;
            if (SupporterEntitlements.CanUseCoffeePosterStamp(opt.SupporterBadge)) return StampCoffee;
            return StampNone;
        }

        internal static bool ResolveEffectiveWatermark(DeskSetupPosterOptions options) {
            var opt = options ?? new DeskSetupPosterOptions();
            if (!SupporterEntitlements.CanExportWatermarkFreeHdPoster(opt.SupporterBadge)) {
                return true;
            }
            return opt.ShowWatermark;
        }

        internal static string FormatFounderStampSerial(SupporterBadgeInfo badge) {
            string memberNo = LocalApiController.FormatSupporterMemberNo(badge);
            if (String.IsNullOrEmpty(memberNo)) memberNo = "NO.001";
            return "FOUNDER " + memberNo;
        }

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

        internal static string NormalizeLayoutMode(string layoutMode) {
            if (String.IsNullOrWhiteSpace(layoutMode)) return "bento";
            string m = layoutMode.Trim().ToLowerInvariant();
            for (int i = 0; i < AllLayouts.Length; i++) {
                if (String.Equals(AllLayouts[i], m, StringComparison.Ordinal)) return AllLayouts[i];
            }
            return "bento";
        }

        internal static string LabelForLayout(string layoutMode) {
            switch (NormalizeLayoutMode(layoutMode)) {
                case "desk": return "桌搭分区";
                case "shelf": return "铭牌陈列";
                case "grid": return "经典网格";
                default: return "Bento 展墙";
            }
        }

        sealed class PosterPalette {
            internal Color BgA, BgB, BgC;
            internal Color GlowA, GlowB;
            internal Color CardBg, CardBgEnd, CardBorder, Specular;
            internal Color ZoneBg, ZoneBorder;
            internal Color TextMain, TextSub, Accent, ChipBg;
            internal bool Dark;
        }

        sealed class IndexedItem {
            internal int DisplayIndex; // 1..12
            internal DeskSetupPosterItem Item;
            internal IndexedItem(int idx, DeskSetupPosterItem item) { DisplayIndex = idx; Item = item; }
        }

        static PosterPalette ResolvePalette(string themeId) {
            switch (NormalizeThemeId(themeId)) {
                case "mist":
                    return new PosterPalette {
                        BgA = Color.FromArgb(246, 248, 252),
                        BgB = Color.FromArgb(234, 240, 249),
                        BgC = Color.FromArgb(225, 233, 246),
                        GlowA = Color.FromArgb(52, 59, 130, 246),
                        GlowB = Color.FromArgb(36, 16, 185, 129),
                        CardBg = Color.FromArgb(238, 255, 255, 255),
                        CardBgEnd = Color.FromArgb(218, 246, 249, 253),
                        CardBorder = Color.FromArgb(95, 148, 163, 184),
                        Specular = Color.FromArgb(220, 255, 255, 255),
                        ZoneBg = Color.FromArgb(115, 255, 255, 255),
                        ZoneBorder = Color.FromArgb(62, 100, 116, 139),
                        TextMain = Color.FromArgb(15, 23, 42),
                        TextSub = Color.FromArgb(71, 85, 105),
                        Accent = Color.FromArgb(37, 99, 235),
                        ChipBg = Color.FromArgb(26, 37, 99, 235),
                        Dark = false
                    };
                case "gold":
                    return new PosterPalette {
                        BgA = Color.FromArgb(22, 18, 14),
                        BgB = Color.FromArgb(36, 28, 18),
                        BgC = Color.FromArgb(16, 13, 10),
                        GlowA = Color.FromArgb(76, 234, 179, 8),
                        GlowB = Color.FromArgb(46, 245, 158, 11),
                        CardBg = Color.FromArgb(204, 42, 34, 22),
                        CardBgEnd = Color.FromArgb(188, 26, 21, 15),
                        CardBorder = Color.FromArgb(118, 234, 196, 108),
                        Specular = Color.FromArgb(145, 253, 224, 142),
                        ZoneBg = Color.FromArgb(72, 38, 30, 18),
                        ZoneBorder = Color.FromArgb(72, 234, 196, 108),
                        TextMain = Color.FromArgb(254, 249, 235),
                        TextSub = Color.FromArgb(219, 198, 156),
                        Accent = Color.FromArgb(245, 196, 81),
                        ChipBg = Color.FromArgb(44, 245, 196, 81),
                        Dark = true
                    };
                case "aurora":
                    return new PosterPalette {
                        BgA = Color.FromArgb(11, 22, 35),
                        BgB = Color.FromArgb(16, 39, 52),
                        BgC = Color.FromArgb(13, 19, 41),
                        GlowA = Color.FromArgb(76, 45, 212, 191),
                        GlowB = Color.FromArgb(62, 56, 189, 248),
                        CardBg = Color.FromArgb(188, 22, 40, 58),
                        CardBgEnd = Color.FromArgb(176, 14, 26, 44),
                        CardBorder = Color.FromArgb(112, 94, 234, 212),
                        Specular = Color.FromArgb(135, 153, 246, 228),
                        ZoneBg = Color.FromArgb(68, 14, 34, 48),
                        ZoneBorder = Color.FromArgb(66, 94, 234, 212),
                        TextMain = Color.FromArgb(240, 253, 250),
                        TextSub = Color.FromArgb(167, 214, 222),
                        Accent = Color.FromArgb(45, 212, 191),
                        ChipBg = Color.FromArgb(42, 45, 212, 191),
                        Dark = true
                    };
                case "sakura":
                    return new PosterPalette {
                        BgA = Color.FromArgb(255, 245, 248),
                        BgB = Color.FromArgb(253, 232, 241),
                        BgC = Color.FromArgb(243, 233, 255),
                        GlowA = Color.FromArgb(62, 244, 114, 182),
                        GlowB = Color.FromArgb(44, 192, 132, 252),
                        CardBg = Color.FromArgb(236, 255, 255, 255),
                        CardBgEnd = Color.FromArgb(220, 255, 245, 249),
                        CardBorder = Color.FromArgb(108, 244, 114, 182),
                        Specular = Color.FromArgb(225, 255, 255, 255),
                        ZoneBg = Color.FromArgb(112, 255, 255, 255),
                        ZoneBorder = Color.FromArgb(68, 219, 39, 119),
                        TextMain = Color.FromArgb(68, 28, 52),
                        TextSub = Color.FromArgb(131, 74, 106),
                        Accent = Color.FromArgb(219, 39, 119),
                        ChipBg = Color.FromArgb(28, 219, 39, 119),
                        Dark = false
                    };
                case "cyber":
                    return new PosterPalette {
                        BgA = Color.FromArgb(10, 9, 28),
                        BgB = Color.FromArgb(21, 13, 45),
                        BgC = Color.FromArgb(8, 24, 42),
                        GlowA = Color.FromArgb(80, 168, 85, 247),
                        GlowB = Color.FromArgb(68, 34, 211, 238),
                        CardBg = Color.FromArgb(192, 22, 19, 50),
                        CardBgEnd = Color.FromArgb(180, 12, 25, 46),
                        CardBorder = Color.FromArgb(120, 34, 211, 238),
                        Specular = Color.FromArgb(150, 103, 232, 249),
                        ZoneBg = Color.FromArgb(68, 20, 18, 48),
                        ZoneBorder = Color.FromArgb(72, 168, 85, 247),
                        TextMain = Color.FromArgb(236, 254, 255),
                        TextSub = Color.FromArgb(186, 174, 244),
                        Accent = Color.FromArgb(34, 211, 238),
                        ChipBg = Color.FromArgb(42, 34, 211, 238),
                        Dark = true
                    };
                default: // obsidian
                    return new PosterPalette {
                        BgA = Color.FromArgb(13, 16, 23),
                        BgB = Color.FromArgb(22, 26, 36),
                        BgC = Color.FromArgb(11, 14, 20),
                        GlowA = Color.FromArgb(56, 56, 189, 248),
                        GlowB = Color.FromArgb(42, 16, 185, 129),
                        CardBg = Color.FromArgb(208, 30, 35, 47),
                        CardBgEnd = Color.FromArgb(192, 20, 24, 34),
                        CardBorder = Color.FromArgb(88, 148, 163, 184),
                        Specular = Color.FromArgb(118, 226, 232, 240),
                        ZoneBg = Color.FromArgb(68, 22, 27, 38),
                        ZoneBorder = Color.FromArgb(58, 148, 163, 184),
                        TextMain = Color.FromArgb(248, 250, 252),
                        TextSub = Color.FromArgb(148, 163, 184),
                        Accent = Color.FromArgb(56, 189, 248),
                        ChipBg = Color.FromArgb(38, 56, 189, 248),
                        Dark = true
                    };
            }
        }

        internal static Bitmap Render(IList<DeskSetupPosterItem> items, DeskSetupPosterOptions options, int targetWidth = 0, int targetHeight = 0) {
            var opt = options ?? new DeskSetupPosterOptions();
            bool portrait = String.Equals(opt.AspectMode, "portrait", StringComparison.OrdinalIgnoreCase);
            bool card34 = String.Equals(opt.AspectMode, "card34", StringComparison.OrdinalIgnoreCase);
            bool vertical = portrait || card34;
            string layout = NormalizeLayoutMode(opt.LayoutMode);
            float baseW = portrait ? 1080f : (card34 ? 1200f : 1920f);
            float baseH = portrait ? 1920f : (card34 ? 1600f : 1080f);
            int outW = targetWidth > 0 ? targetWidth : (int)baseW;
            int outH = targetHeight > 0 ? targetHeight : (int)baseH;
            float scale = Math.Min(outW / baseW, outH / baseH);

            var pal = ResolvePalette(opt.ThemeId);
            string effectiveStamp = ResolveEffectiveStampMode(opt);
            bool effectiveWatermark = ResolveEffectiveWatermark(opt);
            var list = new List<IndexedItem>();
            if (items != null) {
                for (int i = 0; i < items.Count && list.Count < MaxItems; i++) {
                    if (items[i] != null) list.Add(new IndexedItem(list.Count + 1, items[i]));
                }
            }

            var bmp = new Bitmap(outW, outH, PixelFormat.Format32bppPArgb);
            try {
                using (var g = Graphics.FromImage(bmp)) {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.TextContrast = 2;
                g.ScaleTransform(scale, scale);

                // 1. Ambient multi-stop backdrop + subtle architectural dot grid & viewfinder corners
                var fullRect = new RectangleF(0, 0, baseW, baseH);
                using (var bgBrush = new LinearGradientBrush(fullRect, pal.BgA, pal.BgC, vertical ? 128f : 138f)) {
                    var cb = new ColorBlend(3);
                    cb.Colors = new[] { pal.BgA, pal.BgB, pal.BgC };
                    cb.Positions = new[] { 0f, 0.52f, 1f };
                    bgBrush.InterpolationColors = cb;
                    g.FillRectangle(bgBrush, fullRect);
                }
                DrawAmbientGlow(g, new RectangleF(-baseW * 0.14f, -baseH * 0.18f, baseW * 0.72f, baseH * 0.72f), pal.GlowA);
                DrawAmbientGlow(g, new RectangleF(baseW * 0.46f, baseH * 0.40f, baseW * 0.72f, baseH * 0.72f), pal.GlowB);
                DrawArchitecturalDotGrid(g, baseW, baseH, pal);

                float padX = vertical ? 58f : 80f;
                float padTop = vertical ? 64f : 56f;
                float padBot = vertical ? 56f : 48f;
                var frameRect = new RectangleF(padX - 24f, padTop - 22f, baseW - (padX - 24f) * 2f, baseH - (padTop - 22f) - (padBot - 18f));
                DrawViewfinderBrackets(g, frameRect, pal);
                if (effectiveStamp == StampFounder) {
                    DrawFounderGoldDoubleFrame(g, frameRect, pal);
                }

                // 2. Header band
                int onlineCount = 0;
                int batteryTotal = 0;
                for (int i = 0; i < list.Count; i++) {
                    if (list[i].Item.IsShowcase) continue;
                    batteryTotal++;
                    if (list[i].Item.Online) onlineCount++;
                }
                int gearCount = list.Count - batteryTotal;
                string statsText;
                if (list.Count == 0) {
                    statsText = "等待接入设备";
                } else if (!opt.ShowBatteryDetails) {
                    statsText = list.Count + " 件装备配置单";
                } else if (batteryTotal > 0) {
                    statsText = onlineCount + " / " + batteryTotal + " 台在线" + (gearCount > 0 ? (" · " + gearCount + " 件桌搭") : "");
                } else {
                    statsText = list.Count + " 件设备墙装备";
                }

                string titleText = DeviceSettings.CleanBoundedText(opt.CustomTitle, 24);
                if (String.IsNullOrEmpty(titleText)) {
                    titleText = opt.ShowBatteryDetails ? "我的桌面装备墙" : "我的桌面装备清单";
                }

                string eyebrow = "GEAR LOADOUT // " + opt.GeneratedAtLocal.ToString("yyyy") + (opt.ShowBatteryDetails ? "" : " · SPEC SHEET");
                using (var eyeFont = new Font("Consolas", vertical ? 13f : 12.5f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var titleFont = new Font("Microsoft YaHei UI", vertical ? 44f : 46f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var subFont = new Font("Microsoft YaHei UI", vertical ? 20f : 18f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var chipFont = new Font("Microsoft YaHei UI", vertical ? 19f : 18f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var titleBrush = new SolidBrush(pal.TextMain))
                using (var subBrush = new SolidBrush(pal.TextSub))
                using (var accentBrush = new SolidBrush(pal.Accent))
                using (var titleSf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap }) {
                    g.DrawString(eyebrow, eyeFont, accentBrush, padX + 26f, padTop - 2f);
                    using (var accentBar = VisualDesign.RoundRect(padX, padTop + 18f, 9f, vertical ? 48f : 48f, 4.5f)) {
                        g.FillPath(accentBrush, accentBar);
                    }
                    float stampReserve = effectiveStamp != StampNone ? (vertical ? 124f : 136f) : 0f;
                    float maxTitleW = vertical ? (baseW - padX * 2f - 28f - stampReserve) : (baseW - padX * 2f - 340f - stampReserve);
                    g.DrawString(titleText, titleFont, titleBrush, new RectangleF(padX + 24f, padTop + 13f, maxTitleW, 56f), titleSf);
                    string dateLine = opt.GeneratedAtLocal.ToString("yyyy-MM-dd HH:mm") + "  ·  " + LabelForLayout(layout) + "  ·  " + LabelForTheme(opt.ThemeId);
                    g.DrawString(dateLine, subFont, subBrush, padX + 26f, padTop + (vertical ? 72f : 70f));

                    SizeF chipSz = g.MeasureString(statsText, chipFont);
                    float chipW = chipSz.Width + 34f;
                    float chipH = 40f;
                    float chipX = vertical ? padX + 24f : (baseW - padX - chipW);
                    float chipY = vertical ? padTop + 108f : padTop + 22f;
                    var chipRect = new RectangleF(chipX, chipY, chipW, chipH);
                    using (var cp = VisualDesign.RoundRect(chipRect.X, chipRect.Y, chipRect.Width, chipRect.Height, chipH / 2f))
                    using (var cbg = new SolidBrush(pal.ChipBg))
                    using (var cpen = new Pen(Color.FromArgb(pal.Dark ? 115 : 85, pal.Accent), 1.4f)) {
                        g.FillPath(cbg, cp);
                        g.DrawPath(cpen, cp);
                    }
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
                        g.DrawString(statsText, chipFont, accentBrush, chipRect, sf);
                    }

                    if (effectiveStamp == StampCoffee) {
                        float sx = vertical ? (baseW - padX - 54f) : (chipX - 66f);
                        float sy = vertical ? (padTop + 52f) : (padTop + 44f);
                        DrawCoffeeSupporterStamp(g, new PointF(sx, sy), vertical ? 46f : 44f, pal, opt.SupporterBadge, opt.GeneratedAtLocal);
                    } else if (effectiveStamp == StampFounder) {
                        float sx = vertical ? (baseW - padX - 56f) : (chipX - 70f);
                        float sy = vertical ? (padTop + 54f) : (padTop + 44f);
                        DrawFounderWaxSealStamp(g, new PointF(sx, sy), vertical ? 49f : 47f, pal, opt.SupporterBadge);
                    }
                }

                // 3. Layout body
                float gridTop = vertical ? (padTop + (card34 ? 166f : 174f)) : (padTop + 114f);
                float footerH = 68f;
                var gridRect = new RectangleF(padX, gridTop, baseW - padX * 2f, Math.Max(220f, baseH - gridTop - padBot - footerH));

                if (list.Count == 0) {
                    var emptyRect = new RectangleF(gridRect.X, gridRect.Y + gridRect.Height * 0.2f, gridRect.Width, gridRect.Height * 0.56f);
                    DrawPosterGlassRect(g, emptyRect, pal, 28f);
                    using (var ef = new Font("Microsoft YaHei UI", 30f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var eb = new SolidBrush(pal.TextSub))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
                        g.DrawString("连接外设或添加展示卡后，即可生成专属桌搭海报", ef, eb, emptyRect, sf);
                    }
                } else if (layout == "desk") {
                    RenderDeskZoneLayout(g, gridRect, list, pal, vertical, opt.ShowBatteryDetails);
                } else if (layout == "shelf") {
                    RenderShelfLayout(g, gridRect, list, pal, vertical, opt.ShowBatteryDetails);
                } else if (layout == "grid") {
                    RenderGridLayout(g, gridRect, list, pal, vertical, opt.ShowBatteryDetails);
                } else {
                    RenderBentoLayout(g, gridRect, list, pal, vertical, opt.ShowBatteryDetails);
                }

                // 4. Footer: optional supporter honor signature & minimal watermark
                float footY = baseH - padBot - 44f;
                using (var footLine = new Pen(Color.FromArgb(pal.Dark ? 42 : 34, pal.TextSub), 1.1f)) {
                    g.DrawLine(footLine, padX, footY - 13f, baseW - padX, footY - 13f);
                }
                if (opt.SupporterBadge != null) {
                    Color bAccent = opt.SupporterBadge.AccentColor(pal.Dark);
                    var bRect = new RectangleF(padX, footY, 40f, 40f);
                    using (var bp = new SolidBrush(Color.FromArgb(pal.Dark ? 55 : 35, bAccent))) g.FillEllipse(bp, bRect);
                    using (var bpen = new Pen(Color.FromArgb(180, bAccent), 1.7f)) g.DrawEllipse(bpen, bRect);
                    CompactRenderer.DrawSymbol(g, opt.SupporterBadge.BadgeStyle, new RectangleF(bRect.X + 9f, bRect.Y + 9f, 22f, 22f), bAccent);
                    using (var sigFont = new Font("Microsoft YaHei UI", 20f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var sigSub = new Font("Microsoft YaHei UI", 15f, FontStyle.Regular, GraphicsUnit.Pixel))
                    using (var sb1 = new SolidBrush(pal.TextMain))
                    using (var sb2 = new SolidBrush(pal.TextSub)) {
                        string serialSuffix = effectiveStamp == StampFounder
                            ? (" · " + FormatFounderStampSerial(opt.SupporterBadge))
                            : "";
                        g.DrawString(opt.SupporterBadge.Nickname + " · " + opt.SupporterBadge.TierLabel + serialSuffix, sigFont, sb1, padX + 52f, footY + 1f);
                        g.DrawString("签发于 " + opt.SupporterBadge.IssuedDate, sigSub, sb2, padX + 52f, footY + 25f);
                    }
                }
                if (effectiveWatermark) {
                    using (var wmFont = new Font("Microsoft YaHei UI", vertical ? 17f : 19f, FontStyle.Regular, GraphicsUnit.Pixel))
                    using (var wmBrush = new SolidBrush(Color.FromArgb(pal.Dark ? 175 : 155, pal.TextSub)))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center }) {
                        g.DrawString("MyFinder Device Battery · 开源桌面装备墙", wmFont, wmBrush, new RectangleF(padX, footY, baseW - padX * 2f, 42f), sf);
                    }
                }
                }
                return bmp;
            } catch {
                bmp.Dispose();
                throw;
            }
        }

        // Founder exclusive: 18K obsidian-gold double hairline gallery border around the poster frame.
        static void DrawFounderGoldDoubleFrame(Graphics g, RectangleF outerRect, PosterPalette pal) {
            var r1 = RectangleF.Inflate(outerRect, 6f, 6f);
            var r2 = RectangleF.Inflate(outerRect, -2f, -2f);
            Color goldBright = pal.Dark ? Color.FromArgb(228, 250, 212, 114) : Color.FromArgb(215, 184, 134, 11);
            Color goldDeep = pal.Dark ? Color.FromArgb(148, 217, 152, 42) : Color.FromArgb(150, 146, 94, 12);
            using (var grad = new LinearGradientBrush(r1, goldBright, goldDeep, 135f)) {
                var cb = new ColorBlend(3);
                cb.Positions = new[] { 0f, 0.5f, 1f };
                cb.Colors = new[] { goldBright, Color.FromArgb(240, 255, 238, 178), goldDeep };
                grad.InterpolationColors = cb;
                using (var p1 = new Pen(grad, 1.8f)) {
                    g.DrawRectangle(p1, r1.X, r1.Y, r1.Width, r1.Height);
                }
            }
            using (var p2 = new Pen(Color.FromArgb(pal.Dark ? 128 : 112, 234, 186, 86), 1.0f)) {
                g.DrawRectangle(p2, r2.X, r2.Y, r2.Width, r2.Height);
            }
            // Subtle corner diamond accents
            float d = 4.5f;
            PointF[] corners = {
                new PointF(r1.Left, r1.Top),
                new PointF(r1.Right, r1.Top),
                new PointF(r1.Left, r1.Bottom),
                new PointF(r1.Right, r1.Bottom)
            };
            using (var br = new SolidBrush(goldBright)) {
                for (int i = 0; i < corners.Length; i++) {
                    var c = corners[i];
                    var dia = new[] {
                        new PointF(c.X, c.Y - d),
                        new PointF(c.X + d, c.Y),
                        new PointF(c.X, c.Y + d),
                        new PointF(c.X - d, c.Y)
                    };
                    g.FillPolygon(br, dia);
                }
            }
        }

        // Coffee tier (rank >= 2): Amber coffee circular commemorative stamp.
        static void DrawCoffeeSupporterStamp(Graphics g, PointF center, float radius, PosterPalette pal, SupporterBadgeInfo badge, DateTime generatedAt) {
            if (UiV2Assets.Shared.TryDraw(g, "b3-stamp-coffee-2x",
                new RectangleF(center.X - radius, center.Y - radius, 2f * radius, 2f * radius))) return;
            var st = g.Save();
            try {
                g.TranslateTransform(center.X, center.Y);
                g.RotateTransform(-10f);
                var outer = new RectangleF(-radius, -radius, radius * 2f, radius * 2f);
                var inner = new RectangleF(-radius + 6f, -radius + 6f, (radius - 6f) * 2f, (radius - 6f) * 2f);

                Color amberCore = pal.Dark ? Color.FromArgb(245, 166, 62) : Color.FromArgb(180, 92, 16);
                Color amberFillA = pal.Dark ? Color.FromArgb(62, 120, 62, 14) : Color.FromArgb(34, 217, 119, 6);
                Color amberFillB = pal.Dark ? Color.FromArgb(36, 78, 38, 10) : Color.FromArgb(18, 180, 83, 9);

                using (var bg = new LinearGradientBrush(outer, amberFillA, amberFillB, 135f)) {
                    g.FillEllipse(bg, outer);
                }
                using (var pOuter = new Pen(Color.FromArgb(pal.Dark ? 225 : 210, amberCore), 2.1f)) {
                    g.DrawEllipse(pOuter, outer);
                }
                using (var pInner = new Pen(Color.FromArgb(pal.Dark ? 155 : 145, amberCore), 1.1f) { DashStyle = DashStyle.Dot }) {
                    g.DrawEllipse(pInner, inner);
                }

                // Coffee emblem at top center
                float iconSz = radius * 0.44f;
                CompactRenderer.DrawSymbol(g, "coffee", new RectangleF(-iconSz / 2f, -radius * 0.62f, iconSz, iconSz), amberCore);

                using (var topFont = new Font("Consolas", Math.Max(8.5f, radius * 0.19f), FontStyle.Bold, GraphicsUnit.Pixel))
                using (var zhFont = new Font("Microsoft YaHei UI", Math.Max(9.5f, radius * 0.21f), FontStyle.Bold, GraphicsUnit.Pixel))
                using (var yearFont = new Font("Consolas", Math.Max(8f, radius * 0.17f), FontStyle.Regular, GraphicsUnit.Pixel))
                using (var tb = new SolidBrush(pal.Dark ? Color.FromArgb(255, 232, 190) : Color.FromArgb(136, 64, 10)))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
                    g.DrawString("COFFEE", topFont, tb, new RectangleF(-radius, -radius * 0.12f, radius * 2f, radius * 0.30f), sf);
                    g.DrawString("咖啡支持者", zhFont, tb, new RectangleF(-radius, radius * 0.16f, radius * 2f, radius * 0.32f), sf); // hygiene:allow-cjk
                    string yr = (badge != null && !String.IsNullOrEmpty(badge.IssuedDate) && badge.IssuedDate.Length >= 4)
                        ? badge.IssuedDate.Substring(0, 4)
                        : generatedAt.ToString("yyyy");
                    g.DrawString("EST · " + yr, yearFont, tb, new RectangleF(-radius, radius * 0.48f, radius * 2f, radius * 0.26f), sf);
                }
            } finally {
                g.Restore(st);
            }
        }

        // Founder tier (rank >= 3): Exclusive 18K gilded wax-seal serial stamp with crown crest.
        static void DrawFounderWaxSealStamp(Graphics g, PointF center, float radius, PosterPalette pal, SupporterBadgeInfo badge) {
            if (UiV2Assets.Shared.TryDraw(g, "b3-stamp-founder-2x",
                new RectangleF(center.X - radius, center.Y - radius, 2f * radius, 2f * radius))) {
                // The frozen 256px artwork includes a sample serial. Replace it on the same
                // arc with the member number used in the footer, leaving the cached PNG intact.
                var state = g.Save();
                try {
                    g.TranslateTransform(center.X, center.Y);
                    g.ScaleTransform(radius / 128f, radius / 128f);
                    string number = FormatFounderStampSerial(badge).Substring("FOUNDER ".Length);
                    using (var plate = new Pen(Color.FromArgb(31, 30, 31), 18f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    using (var font = new Font("Consolas", 12f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var ink = new SolidBrush(Color.FromArgb(255, 232, 152)))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
                        g.DrawArc(plate, -90f, -90f, 180f, 180f, -82f, 32f);
                        g.RotateTransform(24f - (number.Length - 1) * 2.4f);
                        foreach (char digit in number) {
                            g.DrawString(digit.ToString(), font, ink, 0f, -90f, sf);
                            g.RotateTransform(4.8f);
                        }
                    }
                } finally { g.Restore(state); }
                return;
            }
            var st = g.Save();
            try {
                g.TranslateTransform(center.X, center.Y);
                g.RotateTransform(-7f);

                // 16-lobe organic scalloped wax seal silhouette
                int points = 64;
                var sealPts = new PointF[points];
                for (int i = 0; i < points; i++) {
                    double a = (i / (double)points) * Math.PI * 2.0;
                    float wave = (float)(Math.Sin(a * 16.0) * (radius * 0.055));
                    float rr = radius + wave;
                    sealPts[i] = new PointF((float)(Math.Cos(a) * rr), (float)(Math.Sin(a) * rr));
                }

                // Soft drop shadow beneath wax seal
                using (var shadowPath = new GraphicsPath()) {
                    shadowPath.AddClosedCurve(sealPts, 0.35f);
                    using (var shM = new Matrix()) {
                        shM.Translate(2.5f, 3.5f);
                        shadowPath.Transform(shM);
                    }
                    using (var shBr = new SolidBrush(Color.FromArgb(pal.Dark ? 108 : 54, 18, 10, 4))) {
                        g.FillPath(shBr, shadowPath);
                    }
                }

                var sealRect = new RectangleF(-radius - 3f, -radius - 3f, (radius + 3f) * 2f, (radius + 3f) * 2f);
                using (var sealPath = new GraphicsPath()) {
                    sealPath.AddClosedCurve(sealPts, 0.35f);
                    // Deep royal obsidian-gold wax fill
                    using (var waxGrad = new LinearGradientBrush(sealRect,
                        Color.FromArgb(245, 224, 174, 68),
                        Color.FromArgb(245, 146, 92, 16), 132f)) {
                        var cb = new ColorBlend(3);
                        cb.Positions = new[] { 0f, 0.45f, 1f };
                        cb.Colors = new[] {
                            Color.FromArgb(248, 250, 214, 118),
                            Color.FromArgb(248, 196, 134, 28),
                            Color.FromArgb(248, 128, 78, 12)
                        };
                        waxGrad.InterpolationColors = cb;
                        g.FillPath(waxGrad, sealPath);
                    }
                    using (var rimPen = new Pen(Color.FromArgb(230, 255, 240, 186), 1.5f)) {
                        g.DrawPath(rimPen, sealPath);
                    }
                }

                // Inner debossed metallic core disc
                float coreR = radius * 0.77f;
                var coreRect = new RectangleF(-coreR, -coreR, coreR * 2f, coreR * 2f);
                using (var coreGrad = new LinearGradientBrush(coreRect,
                    Color.FromArgb(245, 42, 32, 16),
                    Color.FromArgb(245, 22, 17, 10), 140f)) {
                    g.FillEllipse(coreGrad, coreRect);
                }
                using (var coreRim = new Pen(Color.FromArgb(235, 250, 208, 102), 1.6f)) {
                    g.DrawEllipse(coreRim, coreRect);
                }
                var innerHairline = RectangleF.Inflate(coreRect, -3.5f, -3.5f);
                using (var hiPen = new Pen(Color.FromArgb(120, 255, 238, 175), 0.9f)) {
                    g.DrawEllipse(hiPen, innerHairline);
                }

                // Crown crest + FOUNDER + NO.xxx serial
                Color goldInk = Color.FromArgb(255, 232, 152);
                float crownSz = radius * 0.44f;
                CompactRenderer.DrawSymbol(g, "crown", new RectangleF(-crownSz / 2f, -coreR * 0.74f, crownSz, crownSz), goldInk);

                string fullSerial = FormatFounderStampSerial(badge); // "FOUNDER NO.xxx"
                string noPart = fullSerial.StartsWith("FOUNDER ", StringComparison.Ordinal)
                    ? fullSerial.Substring("FOUNDER ".Length)
                    : fullSerial;

                using (var fTitle = new Font("Consolas", Math.Max(8.5f, radius * 0.19f), FontStyle.Bold, GraphicsUnit.Pixel))
                using (var fNo = new Font("Consolas", Math.Max(8.5f, radius * 0.21f), FontStyle.Bold, GraphicsUnit.Pixel))
                using (var fSub = new Font("Microsoft YaHei UI", Math.Max(7.5f, radius * 0.15f), FontStyle.Bold, GraphicsUnit.Pixel))
                using (var gBr = new SolidBrush(goldInk))
                using (var gSubBr = new SolidBrush(Color.FromArgb(235, 214, 168)))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
                    g.DrawString("FOUNDER", fTitle, gBr, new RectangleF(-coreR, -coreR * 0.06f, coreR * 2f, coreR * 0.34f), sf);
                    g.DrawString(noPart, fNo, gBr, new RectangleF(-coreR, coreR * 0.24f, coreR * 2f, coreR * 0.34f), sf);
                    g.DrawString("18K 曜金", fSub, gSubBr, new RectangleF(-coreR, coreR * 0.54f, coreR * 2f, coreR * 0.28f), sf); // hygiene:allow-cjk
                }
            } finally {
                g.Restore(st);
            }
        }

        static void DrawArchitecturalDotGrid(Graphics g, float w, float h, PosterPalette pal) {
            float step = 32f;
            Color dotCol = Color.FromArgb(pal.Dark ? 20 : 18, pal.TextSub);
            using (var dotBrush = new SolidBrush(dotCol)) {
                for (float y = 24f; y < h - 12f; y += step) {
                    for (float x = 24f; x < w - 12f; x += step) {
                        g.FillEllipse(dotBrush, x, y, 2.1f, 2.1f);
                    }
                }
            }
        }

        static void DrawViewfinderBrackets(Graphics g, RectangleF r, PosterPalette pal) {
            float arm = 24f;
            using (var pen = new Pen(Color.FromArgb(pal.Dark ? 76 : 62, pal.Accent), 1.6f)) {
                // TL
                g.DrawLine(pen, r.Left, r.Top + arm, r.Left, r.Top);
                g.DrawLine(pen, r.Left, r.Top, r.Left + arm, r.Top);
                // TR
                g.DrawLine(pen, r.Right - arm, r.Top, r.Right, r.Top);
                g.DrawLine(pen, r.Right, r.Top, r.Right, r.Top + arm);
                // BL
                g.DrawLine(pen, r.Left, r.Bottom - arm, r.Left, r.Bottom);
                g.DrawLine(pen, r.Left, r.Bottom, r.Left + arm, r.Bottom);
                // BR
                g.DrawLine(pen, r.Right - arm, r.Bottom, r.Right, r.Bottom);
                g.DrawLine(pen, r.Right, r.Bottom, r.Right, r.Bottom - arm);
            }
        }

        static List<int> PickHeroIndices(IList<IndexedItem> items, int heroCount) {
            var order = new List<int>(items.Count);
            for (int i = 0; i < items.Count; i++) order.Add(i);
            order.Sort(delegate(int a, int b) {
                int wa = ShowcaseKindCatalog.HeroWeightFor(items[a].Item.Kind) + (!String.IsNullOrEmpty(items[a].Item.CustomImagePath) ? 15 : 0);
                int wb = ShowcaseKindCatalog.HeroWeightFor(items[b].Item.Kind) + (!String.IsNullOrEmpty(items[b].Item.CustomImagePath) ? 15 : 0);
                if (wa != wb) return wb.CompareTo(wa);
                return a.CompareTo(b);
            });
            var chosen = new List<int>();
            for (int i = 0; i < order.Count && chosen.Count < heroCount; i++) chosen.Add(order[i]);
            return chosen;
        }

        static void RenderBentoLayout(Graphics g, RectangleF area, List<IndexedItem> list, PosterPalette pal, bool vertical, bool showBatteryDetails) {
            int n = list.Count;
            float gap = vertical ? 20f : 22f;
            if (n == 1) {
                float cw = Math.Min(area.Width, vertical ? area.Width : 1240f);
                float ch = Math.Min(area.Height, vertical ? 620f : 540f);
                var r = new RectangleF(area.X + (area.Width - cw) / 2f, area.Y + (area.Height - ch) / 2f, cw, ch);
                DrawHorizontalHeroCard(g, r, list[0], pal, showBatteryDetails);
                return;
            }

            if (!vertical && n >= 10) {
                var heroIdx = PickHeroIndices(list, 2);
                var sub = new List<IndexedItem>();
                for (int i = 0; i < n; i++) {
                    if (!heroIdx.Contains(i)) sub.Add(list[i]);
                }
                float heroH = (float)Math.Floor((area.Height - gap) * 0.41f);
                float heroW = (area.Width - gap) / 2f;
                DrawHorizontalHeroCard(g, new RectangleF(area.X, area.Y, heroW, heroH), list[heroIdx[0]], pal, showBatteryDetails);
                DrawHorizontalHeroCard(g, new RectangleF(area.X + heroW + gap, area.Y, heroW, heroH), list[heroIdx[1]], pal, showBatteryDetails);
                var subArea = new RectangleF(area.X, area.Y + heroH + gap, area.Width, area.Height - heroH - gap);
                int cols = sub.Count <= 8 ? 4 : 5;
                DrawCompactGrid(g, subArea, sub, cols, 2, gap, pal, showBatteryDetails, 22f);
                return;
            }

            var oneHero = PickHeroIndices(list, 1);
            var rest = new List<IndexedItem>();
            for (int i = 0; i < n; i++) {
                if (i != oneHero[0]) rest.Add(list[i]);
            }

            if (vertical) {
                float heroH = (float)Math.Floor(area.Height * (n >= 8 ? 0.27f : 0.33f));
                heroH = Math.Max(220f, Math.Min(420f, heroH));
                DrawHorizontalHeroCard(g, new RectangleF(area.X, area.Y, area.Width, heroH), list[oneHero[0]], pal, showBatteryDetails);
                var subArea = new RectangleF(area.X, area.Y + heroH + gap, area.Width, area.Height - heroH - gap);
                int cols = n <= 7 ? (rest.Count == 1 ? 1 : 2) : 3;
                int rows = (int)Math.Ceiling((double)rest.Count / cols);
                DrawCompactGrid(g, subArea, rest, cols, rows, gap, pal, showBatteryDetails, 20f);
            } else {
                float heroRatio = n <= 5 ? 0.42f : 0.36f;
                float heroW = (float)Math.Floor((area.Width - gap) * heroRatio);
                var heroRect = new RectangleF(area.X, area.Y, heroW, area.Height);
                DrawDevicePosterCard(g, heroRect, list[oneHero[0]], pal, showBatteryDetails, 26f, true);
                var subArea = new RectangleF(area.X + heroW + gap, area.Y, area.Width - heroW - gap, area.Height);
                int cols, rows;
                if (rest.Count == 1) { cols = 1; rows = 1; }
                else if (rest.Count == 2) { cols = 1; rows = 2; }
                else if (rest.Count <= 4) { cols = 2; rows = 2; }
                else if (rest.Count <= 6) { cols = 3; rows = 2; }
                else { cols = 3; rows = 3; }
                DrawCompactGrid(g, subArea, rest, cols, rows, gap, pal, showBatteryDetails, 22f);
            }
        }

        sealed class ZoneBucket {
            internal string Code;
            internal string Title;
            internal string Style; // "core" | "control" | "ambient"
            internal List<IndexedItem> Items = new List<IndexedItem>();
        }

        // 第四套版式：Gear Loadout 经典空间桌搭分区（核心主战区 / 桌面操控区 / 影音氛围区）
        static void RenderDeskZoneLayout(Graphics g, RectangleF area, List<IndexedItem> list, PosterPalette pal, bool vertical, bool showBatteryDetails) {
            var core = new ZoneBucket { Code = "01", Title = "DISPLAY & RIG · 核心主战区", Style = "core" };
            var control = new ZoneBucket { Code = "02", Title = "DESK SURFACE · 桌面操控区", Style = "control" };
            var ambient = new ZoneBucket { Code = "03", Title = "AUDIO & AMBIENT · 影音氛围区", Style = "ambient" };
            for (int i = 0; i < list.Count; i++) {
                string sec = ShowcaseKindCatalog.SectionFor(list[i].Item.Kind);
                if (sec == "core") core.Items.Add(list[i]);
                else if (sec == "control") control.Items.Add(list[i]);
                else ambient.Items.Add(list[i]);
            }
            var zones = new List<ZoneBucket>();
            if (core.Items.Count > 0) zones.Add(core);
            if (control.Items.Count > 0) zones.Add(control);
            if (ambient.Items.Count > 0) zones.Add(ambient);
            if (zones.Count == 0) return;

            float zoneGap = vertical ? 18f : 16f;
            float availH = Math.Max(120f, area.Height - zoneGap * (zones.Count - 1));
            float totalWeight = 0f;
            var weights = new float[zones.Count];
            for (int zi = 0; zi < zones.Count; zi++) {
                var z = zones[zi];
                int cols = z.Style == "core"
                    ? (vertical ? (z.Items.Count >= 3 ? 2 : 1) : (z.Items.Count == 1 ? 1 : 2))
                    : (z.Style == "control"
                        ? (vertical ? Math.Min(3, Math.Max(2, z.Items.Count)) : Math.Min(4, Math.Max(2, z.Items.Count)))
                        : (vertical ? (z.Items.Count <= 3 ? 1 : 2) : (z.Items.Count <= 2 ? z.Items.Count : 3)));
                int rows = (int)Math.Ceiling((double)z.Items.Count / Math.Max(1, cols));
                float baseRowH = z.Style == "core" ? (vertical ? 1.05f : 1.28f) : (z.Style == "control" ? 1.15f : 0.78f);
                weights[zi] = 0.28f + rows * baseRowH;
                totalWeight += weights[zi];
            }

            float curY = area.Y;
            for (int zi = 0; zi < zones.Count; zi++) {
                var z = zones[zi];
                float zh = (zi == zones.Count - 1)
                    ? Math.Max(80f, area.Bottom - curY)
                    : (availH * (weights[zi] / totalWeight));
                var zRect = new RectangleF(area.X, curY, area.Width, zh);
                DrawZoneContainer(g, zRect, z, pal, vertical, showBatteryDetails);
                curY += zh + zoneGap;
            }
        }

        static void DrawZoneContainer(Graphics g, RectangleF zRect, ZoneBucket z, PosterPalette pal, bool vertical, bool showBatteryDetails) {
            using (var zp = VisualDesign.RoundRect(zRect.X, zRect.Y, zRect.Width, zRect.Height, 20f)) {
                using (var zbg = new SolidBrush(pal.ZoneBg)) g.FillPath(zbg, zp);
                using (var zpen = new Pen(pal.ZoneBorder, 1.2f)) g.DrawPath(zpen, zp);
            }
            float pad = vertical ? 16f : 18f;
            float headH = vertical ? 28f : 26f;
            using (var codeFont = new Font("Consolas", 13f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var titleFont = new Font("Microsoft YaHei UI", 14.5f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var accentBrush = new SolidBrush(pal.Accent))
            using (var textBrush = new SolidBrush(pal.TextSub))
            using (var chipPen = new Pen(Color.FromArgb(pal.Dark ? 105 : 75, pal.Accent), 1.1f)) {
                var cRect = new RectangleF(zRect.X + pad, zRect.Y + 11f, 34f, 20f);
                using (var cp = VisualDesign.RoundRect(cRect.X, cRect.Y, cRect.Width, cRect.Height, 6f))
                using (var cbg = new SolidBrush(Color.FromArgb(pal.Dark ? 36 : 22, pal.Accent))) {
                    g.FillPath(cbg, cp);
                    g.DrawPath(chipPen, cp);
                }
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
                    g.DrawString(z.Code, codeFont, accentBrush, cRect, sf);
                }
                g.DrawString(z.Title, titleFont, textBrush, zRect.X + pad + 42f, zRect.Y + 11f);
                using (var countFont = new Font("Consolas", 12f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var sfR = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center }) {
                    g.DrawString(z.Items.Count + " ITEM" + (z.Items.Count > 1 ? "S" : ""), countFont, textBrush, new RectangleF(zRect.Right - pad - 110f, zRect.Y + 10f, 110f, 22f), sfR);
                }
            }

            var inner = new RectangleF(zRect.X + pad, zRect.Y + headH + 14f, zRect.Width - pad * 2f, Math.Max(48f, zRect.Height - headH - 14f - pad));
            float gap = vertical ? 14f : 16f;
            int n = z.Items.Count;

            if (z.Style == "core") {
                int cols = vertical ? (n >= 3 ? 2 : 1) : (n == 1 ? 1 : 2);
                int rows = (int)Math.Ceiling((double)n / cols);
                float cw = (inner.Width - gap * (cols - 1)) / cols;
                float ch = (inner.Height - gap * (rows - 1)) / rows;
                for (int i = 0; i < n; i++) {
                    int r = i / cols, c = i % cols;
                    int inRow = Math.Min(cols, n - r * cols);
                    float rx = inner.X + (inner.Width - (inRow * cw + (inRow - 1) * gap)) / 2f;
                    var cardRect = new RectangleF(rx + c * (cw + gap), inner.Y + r * (ch + gap), cw, ch);
                    if (ch < 130f || cw < 300f) DrawShelfStripCard(g, cardRect, z.Items[i], pal, showBatteryDetails);
                    else DrawHorizontalHeroCard(g, cardRect, z.Items[i], pal, showBatteryDetails);
                }
            } else if (z.Style == "control") {
                int cols = vertical ? Math.Min(3, Math.Max(2, n)) : Math.Min(4, Math.Max(2, n));
                int rows = (int)Math.Ceiling((double)n / cols);
                float cw = (inner.Width - gap * (cols - 1)) / cols;
                float ch = (inner.Height - gap * (rows - 1)) / rows;
                for (int i = 0; i < n; i++) {
                    int r = i / cols, c = i % cols;
                    int inRow = Math.Min(cols, n - r * cols);
                    float rx = inner.X + (inner.Width - (inRow * cw + (inRow - 1) * gap)) / 2f;
                    var cardRect = new RectangleF(rx + c * (cw + gap), inner.Y + r * (ch + gap), cw, ch);
                    if (ch < 170f) DrawShelfStripCard(g, cardRect, z.Items[i], pal, showBatteryDetails);
                    else DrawDevicePosterCard(g, cardRect, z.Items[i], pal, showBatteryDetails, 18f, false);
                }
            } else {
                int cols = vertical ? (n <= 3 ? 1 : 2) : (n <= 2 ? n : 3);
                int rows = (int)Math.Ceiling((double)n / cols);
                float cw = (inner.Width - gap * (cols - 1)) / cols;
                float ch = (inner.Height - gap * (rows - 1)) / rows;
                for (int i = 0; i < n; i++) {
                    int r = i / cols, c = i % cols;
                    int inRow = Math.Min(cols, n - r * cols);
                    float rx = inner.X + (inner.Width - (inRow * cw + (inRow - 1) * gap)) / 2f;
                    var cardRect = new RectangleF(rx + c * (cw + gap), inner.Y + r * (ch + gap), cw, ch);
                    DrawShelfStripCard(g, cardRect, z.Items[i], pal, showBatteryDetails);
                }
            }
        }

        static void RenderGridLayout(Graphics g, RectangleF area, List<IndexedItem> list, PosterPalette pal, bool vertical, bool showBatteryDetails) {
            int n = list.Count;
            int cols;
            if (vertical) {
                cols = n == 1 ? 1 : (n <= 8 ? 2 : 3);
            } else {
                if (n <= 4) cols = n;
                else if (n <= 6) cols = 3;
                else cols = 4;
            }
            int rows = (int)Math.Ceiling((double)n / cols);
            float gap = vertical ? 22f : 24f;
            DrawCompactGrid(g, area, list, cols, rows, gap, pal, showBatteryDetails, 24f);
        }

        static void DrawCompactGrid(Graphics g, RectangleF area, IList<IndexedItem> items, int cols, int rows, float gap, PosterPalette pal, bool showBatteryDetails, float radius) {
            if (items == null || items.Count == 0 || cols <= 0 || rows <= 0) return;
            float cardW = (area.Width - gap * (cols - 1)) / cols;
            float maxCardH = rows == 1 ? Math.Min(area.Height, 560f) : 480f;
            float cardH = Math.Min(maxCardH, (area.Height - gap * (rows - 1)) / rows);
            float totalH = rows * cardH + (rows - 1) * gap;
            float startY = area.Y + Math.Max(0f, (area.Height - totalH) / 2f);

            for (int i = 0; i < items.Count; i++) {
                int r = i / cols;
                int c = i % cols;
                int inRow = Math.Min(cols, items.Count - r * cols);
                float rowW = inRow * cardW + (inRow - 1) * gap;
                float rowX = area.X + (area.Width - rowW) / 2f;
                var rect = new RectangleF(rowX + c * (cardW + gap), startY + r * (cardH + gap), cardW, cardH);
                DrawDevicePosterCard(g, rect, items[i], pal, showBatteryDetails, radius, false);
            }
        }

        static void RenderShelfLayout(Graphics g, RectangleF area, List<IndexedItem> list, PosterPalette pal, bool vertical, bool showBatteryDetails) {
            string[] secKeys = { "core", "control", "ambient" };
            var groups = new List<KeyValuePair<string, List<IndexedItem>>>();
            for (int s = 0; s < secKeys.Length; s++) {
                var bucket = new List<IndexedItem>();
                for (int i = 0; i < list.Count; i++) {
                    if (ShowcaseKindCatalog.SectionFor(list[i].Item.Kind) == secKeys[s]) bucket.Add(list[i]);
                }
                if (bucket.Count > 0) groups.Add(new KeyValuePair<string, List<IndexedItem>>(secKeys[s], bucket));
            }
            if (groups.Count == 0) return;

            int cols = vertical ? (list.Count <= 6 ? 1 : 2) : (list.Count <= 6 ? 2 : 3);
            float gapX = vertical ? 18f : 20f;
            float gapY = 14f;
            float headerH = vertical ? 36f : 34f;
            float groupGap = vertical ? 22f : 18f;

            int totalRows = 0;
            int totalRowGaps = 0;
            for (int gi = 0; gi < groups.Count; gi++) {
                int r = (int)Math.Ceiling((double)groups[gi].Value.Count / cols);
                totalRows += r;
                if (r > 1) totalRowGaps += (r - 1);
            }
            float overhead = groups.Count * headerH + Math.Max(0, groups.Count - 1) * groupGap + totalRowGaps * gapY;
            float cardH = totalRows > 0 ? (area.Height - overhead) / totalRows : 110f;
            float maxStripH = vertical ? 146f : 138f;
            cardH = Math.Max(74f, Math.Min(maxStripH, cardH));

            float contentH = groups.Count * headerH + Math.Max(0, groups.Count - 1) * groupGap + totalRows * cardH + totalRowGaps * gapY;
            float curY = area.Y + Math.Max(0f, (area.Height - contentH) / 2f);
            float cardW = (area.Width - gapX * (cols - 1)) / cols;

            using (var secFont = new Font("Microsoft YaHei UI", vertical ? 17f : 16f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var secBrush = new SolidBrush(pal.Accent))
            using (var linePen = new Pen(Color.FromArgb(pal.Dark ? 55 : 40, pal.TextSub), 1.2f)) {
                for (int gi = 0; gi < groups.Count; gi++) {
                    string secLabel = ShowcaseKindCatalog.SectionLabelFor(groups[gi].Key);
                    var bucket = groups[gi].Value;
                    SizeF lblSz = g.MeasureString(secLabel, secFont);
                    g.DrawString(secLabel, secFont, secBrush, area.X + 4f, curY + 5f);
                    float lineStart = area.X + lblSz.Width + 16f;
                    if (lineStart < area.Right - 20f) {
                        g.DrawLine(linePen, lineStart, curY + headerH * 0.48f, area.Right, curY + headerH * 0.48f);
                    }
                    curY += headerH;

                    int rows = (int)Math.Ceiling((double)bucket.Count / cols);
                    for (int r = 0; r < rows; r++) {
                        for (int c = 0; c < cols; c++) {
                            int idx = r * cols + c;
                            if (idx >= bucket.Count) break;
                            var rect = new RectangleF(area.X + c * (cardW + gapX), curY, cardW, cardH);
                            DrawShelfStripCard(g, rect, bucket[idx], pal, showBatteryDetails);
                        }
                        curY += cardH + (r < rows - 1 ? gapY : 0f);
                    }
                    curY += groupGap;
                }
            }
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
                using (var pen = new Pen(pal.CardBorder, 1.4f)) {
                    g.DrawPath(pen, path);
                }
            }
            // Top specular hairline highlight
            float inset = Math.Min(radius, rect.Width * 0.25f);
            float lineW = rect.Width - inset * 2f;
            if (lineW > 12f) {
                var spRect = new RectangleF(rect.X + inset, rect.Y + 0.8f, lineW, 2f);
                using (var spBrush = new LinearGradientBrush(spRect, Color.FromArgb(0, pal.Specular), Color.FromArgb(0, pal.Specular), 0f)) {
                    var cb = new ColorBlend(3);
                    cb.Colors = new[] { Color.FromArgb(0, pal.Specular), pal.Specular, Color.FromArgb(0, pal.Specular) };
                    cb.Positions = new[] { 0f, 0.5f, 1f };
                    spBrush.InterpolationColors = cb;
                    using (var spPen = new Pen(spBrush, 1.2f)) {
                        g.DrawLine(spPen, rect.X + inset, rect.Y + 1.0f, rect.Right - inset, rect.Y + 1.0f);
                    }
                }
            }
        }

        static void DrawIndexTag(Graphics g, float rightX, float topY, int displayIndex, PosterPalette pal, float fontPx) {
            string txt = displayIndex.ToString("00");
            using (var f = new Font("Consolas", fontPx, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var b = new SolidBrush(Color.FromArgb(pal.Dark ? 125 : 115, pal.TextSub)))
            using (var sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center }) {
                g.DrawString(txt, f, b, new RectangleF(rightX - 38f, topY, 38f, fontPx + 8f), sf);
            }
        }

        static void DrawKindChip(Graphics g, float x, float y, string kind, PosterPalette pal, float fontPx) {
            string code = ShowcaseKindCatalog.BadgeCodeFor(kind);
            using (var cf = new Font("Consolas", fontPx, FontStyle.Bold, GraphicsUnit.Pixel)) {
                SizeF sz = g.MeasureString(code, cf);
                float cw = sz.Width + 14f;
                float ch = fontPx + 9f;
                var rect = new RectangleF(x, y, cw, ch);
                using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, ch / 2f))
                using (var fill = new SolidBrush(Color.FromArgb(pal.Dark ? 42 : 24, pal.Accent)))
                using (var pen = new Pen(Color.FromArgb(pal.Dark ? 105 : 74, pal.Accent), 1.1f)) {
                    g.FillPath(fill, path);
                    g.DrawPath(pen, path);
                }
                using (var tb = new SolidBrush(pal.Accent))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
                    g.DrawString(code, cf, tb, rect, sf);
                }
            }
        }

        static List<string> ComposeSpecTags(DeskSetupPosterItem item, bool showBatteryDetails) {
            var tags = new List<string>();
            if (item.IsShowcase) {
                if (!String.IsNullOrWhiteSpace(item.BadgeTag)) tags.Add(item.BadgeTag.Trim());
                if (!String.IsNullOrWhiteSpace(item.SpecsText)) {
                    string[] split = item.SpecsText.Split(new[] { '·', '|' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < split.Length && tags.Count < 4; i++) {
                        string s = split[i].Trim();
                        if (s.Length > 0 && !tags.Contains(s)) tags.Add(s);
                    }
                }
                if (!String.IsNullOrWhiteSpace(item.CompanionText) && tags.Count < 4) tags.Add(item.CompanionText.Trim());
                if (tags.Count == 0) tags.Add(!String.IsNullOrWhiteSpace(item.StatusLine) ? item.StatusLine.Trim() : ShowcaseKindCatalog.LabelFor(item.Kind));
            } else {
                tags.Add(ShowcaseKindCatalog.LabelFor(item.Kind));
                if (showBatteryDetails) {
                    if (!String.IsNullOrWhiteSpace(item.EtaLine)) tags.Add(item.EtaLine.Trim());
                    else if (!String.IsNullOrWhiteSpace(item.StatusLine)) tags.Add(item.StatusLine.Trim());
                    tags.Add(item.Online ? "在线实时读取" : "离线缓存");
                }
            }
            return tags;
        }

        static void DrawSpecTagRow(Graphics g, float x, float y, float maxW, float maxH, IList<string> tags, PosterPalette pal, float fontPx) {
            if (tags == null || tags.Count == 0 || maxW < 40f || maxH < 18f) return;
            using (var tf = new Font("Microsoft YaHei UI", fontPx, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fill = new SolidBrush(Color.FromArgb(pal.Dark ? 34 : 20, pal.TextSub)))
            using (var pen = new Pen(Color.FromArgb(pal.Dark ? 68 : 48, pal.TextSub), 1f))
            using (var tb = new SolidBrush(pal.TextSub))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap }) {
                float cx = x, cy = y;
                float chipH = fontPx + 11f;
                float gap = 8f;
                for (int i = 0; i < tags.Count; i++) {
                    string t = tags[i];
                    if (String.IsNullOrWhiteSpace(t)) continue;
                    SizeF sz = g.MeasureString(t, tf);
                    float cw = Math.Min(maxW, sz.Width + 16f);
                    if (cx > x && cx + cw > x + maxW) {
                        cx = x;
                        cy += chipH + 6f;
                        if (cy + chipH > y + maxH) break;
                    }
                    var r = new RectangleF(cx, cy, cw, chipH);
                    using (var p = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 6f)) {
                        g.FillPath(fill, p);
                        g.DrawPath(pen, p);
                    }
                    g.DrawString(t, tf, tb, r, sf);
                    cx += cw + gap;
                }
            }
        }

        static string ComposeDetailLine(DeskSetupPosterItem item, bool showBatteryDetails) {
            if (item.IsShowcase) {
                var parts = new List<string>();
                if (!String.IsNullOrWhiteSpace(item.BadgeTag)) parts.Add(item.BadgeTag.Trim());
                if (!String.IsNullOrWhiteSpace(item.SpecsText)) parts.Add(item.SpecsText.Trim());
                if (!String.IsNullOrWhiteSpace(item.CompanionText)) parts.Add(item.CompanionText.Trim());
                if (parts.Count > 0) return String.Join(" · ", parts.ToArray());
                return !String.IsNullOrWhiteSpace(item.StatusLine) ? item.StatusLine : ShowcaseKindCatalog.LabelFor(item.Kind);
            }
            if (!showBatteryDetails) return ShowcaseKindCatalog.LabelFor(item.Kind);
            if (!String.IsNullOrWhiteSpace(item.EtaLine)) return item.EtaLine;
            if (!String.IsNullOrWhiteSpace(item.StatusLine)) return item.StatusLine;
            return item.Online ? "在线" : "离线缓存";
        }

        static void DrawIconPedestal(Graphics g, RectangleF box, string kind, PosterPalette pal) {
            float sz = Math.Min(box.Width, box.Height);
            var sq = new RectangleF(box.X + (box.Width - sz) / 2f, box.Y + (box.Height - sz) / 2f, sz, sz);
            float radius = Math.Max(14f, sz * 0.24f);
            using (var path = VisualDesign.RoundRect(sq.X, sq.Y, sq.Width, sq.Height, radius)) {
                using (var bg = new LinearGradientBrush(sq, Color.FromArgb(pal.Dark ? 44 : 26, pal.Accent), Color.FromArgb(pal.Dark ? 14 : 10, pal.TextSub), 135f)) {
                    g.FillPath(bg, path);
                }
                using (var glowPath = new GraphicsPath()) {
                    var glowRect = new RectangleF(sq.X - sz * 0.1f, sq.Y - sz * 0.1f, sz * 1.2f, sz * 1.2f);
                    glowPath.AddEllipse(glowRect);
                    using (var pgb = new PathGradientBrush(glowPath)) {
                        pgb.CenterColor = Color.FromArgb(pal.Dark ? 52 : 28, pal.Accent);
                        pgb.SurroundColors = new[] { Color.FromArgb(0, pal.Accent) };
                        var clipState = g.Save();
                        try {
                            g.SetClip(path, CombineMode.Intersect);
                            g.FillPath(pgb, glowPath);
                        } finally {
                            g.Restore(clipState);
                        }
                    }
                }
                using (var pen = new Pen(Color.FromArgb(pal.Dark ? 96 : 70, pal.Accent), 1.4f)) {
                    g.DrawPath(pen, path);
                }
            }
            float symSz = sz * 0.48f;
            CompactRenderer.DrawSymbol(g, ControlCenterTokens.SymbolForKind(kind), new RectangleF(sq.X + (sz - symSz) / 2f, sq.Y + (sz - symSz) / 2f, symSz, symSz), pal.Accent);
        }

        static void DrawHorizontalHeroCard(Graphics g, RectangleF rect, IndexedItem idxItem, PosterPalette pal, bool showBatteryDetails) {
            var item = idxItem.Item;
            DrawPosterGlassRect(g, rect, pal, 24f);
            bool compact = rect.Height < 210f;
            float pad = Math.Max(16f, Math.Min(28f, rect.Height * 0.09f));
            float visualSide = Math.Min(rect.Width * 0.36f, rect.Height - pad * 2f);
            var imgArea = new RectangleF(rect.X + pad, rect.Y + (rect.Height - visualSide) / 2f, visualSide, visualSide);

            bool drewImage = false;
            if (!String.IsNullOrEmpty(item.CustomImagePath)) {
                drewImage = CustomDeviceCardImageStore.TryDrawImageFileForPoster(g, item.CustomImagePath, imgArea, item.CustomImageFit, 16f);
            }
            if (!drewImage) {
                if (showBatteryDetails && !item.IsShowcase && item.Online && item.Percent.HasValue) {
                    DrawBatteryRing(g, imgArea, item, pal);
                } else {
                    DrawIconPedestal(g, imgArea, item.Kind, pal);
                }
            }

            float textX = imgArea.Right + Math.Max(18f, pad * 0.9f);
            float textW = Math.Max(80f, rect.Right - pad - textX);
            float topRowY = rect.Y + pad;

            DrawKindChip(g, textX, topRowY, item.Kind, pal, compact ? 11.5f : 13f);
            if (showBatteryDetails && !item.IsShowcase && item.Percent.HasValue) {
                DrawBatteryPill(g, rect.Right - pad, topRowY - 1f, item, pal, compact ? 14f : 16f);
            } else {
                DrawIndexTag(g, rect.Right - pad, topRowY, idxItem.DisplayIndex, pal, compact ? 12f : 14f);
            }

            float nameY = topRowY + (compact ? 28f : 34f);
            float namePx = compact
                ? Math.Max(18f, Math.Min(24f, textW * 0.07f))
                : Math.Max(22f, Math.Min(34f, textW * 0.082f));
            bool hasBar = showBatteryDetails && !item.IsShowcase && item.Percent.HasValue;
            float barReserve = hasBar ? 18f : 0f;
            float maxTextH = Math.Max(36f, rect.Bottom - pad - barReserve - nameY);

            using (var nameFont = new Font("Microsoft YaHei UI", namePx, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var nameBrush = new SolidBrush(pal.TextMain))
            using (var sfWrap = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = compact ? StringFormatFlags.NoWrap : 0 }) {
                float nameBoxH = compact ? (namePx + 8f) : Math.Min(maxTextH * 0.56f, namePx * 2.5f);
                g.DrawString(item.Name ?? "装备", nameFont, nameBrush, new RectangleF(textX, nameY, textW, nameBoxH), sfWrap);
                SizeF measured = g.MeasureString(item.Name ?? "装备", nameFont, (int)textW, sfWrap);
                float tagsY = nameY + Math.Min(nameBoxH, measured.Height + (compact ? 6f : 10f));
                float tagsH = Math.Max(0f, rect.Bottom - pad - barReserve - tagsY);
                if (tagsH >= 20f) {
                    var tags = ComposeSpecTags(item, showBatteryDetails);
                    DrawSpecTagRow(g, textX, tagsY, textW, tagsH, tags, pal, compact ? 11.5f : 13.5f);
                }
            }

            if (hasBar) {
                DrawEnergyBar(g, new RectangleF(textX, rect.Bottom - pad - 8f, textW, 7f), item, pal);
            }
        }

        static void DrawShelfStripCard(Graphics g, RectangleF rect, IndexedItem idxItem, PosterPalette pal, bool showBatteryDetails) {
            var item = idxItem.Item;
            DrawPosterGlassRect(g, rect, pal, 16f);
            float pad = Math.Max(10f, rect.Height * 0.14f);
            float iconBoxSz = Math.Max(42f, rect.Height - pad * 2f);
            var visualRect = new RectangleF(rect.X + pad, rect.Y + (rect.Height - iconBoxSz) / 2f, iconBoxSz, iconBoxSz);

            bool drewImage = false;
            if (!String.IsNullOrEmpty(item.CustomImagePath)) {
                drewImage = CustomDeviceCardImageStore.TryDrawImageFileForPoster(g, item.CustomImagePath, visualRect, item.CustomImageFit, 10f);
            }
            if (!drewImage) {
                DrawIconPedestal(g, visualRect, item.Kind, pal);
            }

            float rightReserve = 34f;
            if (showBatteryDetails && !item.IsShowcase && item.Percent.HasValue) {
                rightReserve = Math.Max(72f, rect.Width * 0.19f);
                DrawBatteryPill(g, rect.Right - pad, rect.Y + (rect.Height - 28f) / 2f, item, pal, 15f);
            } else {
                DrawIndexTag(g, rect.Right - pad, rect.Y + 8f, idxItem.DisplayIndex, pal, 11.5f);
            }

            float textX = visualRect.Right + 13f;
            float textW = Math.Max(50f, rect.Right - pad - rightReserve - textX);
            float namePx = Math.Max(15.5f, Math.Min(22f, rect.Height * 0.22f));
            float subPx = Math.Max(11.5f, Math.Min(14.5f, rect.Height * 0.145f));
            bool hasBar = showBatteryDetails && !item.IsShowcase && item.Percent.HasValue;
            float barReserve = hasBar ? 10f : 0f;
            float topY = rect.Y + (rect.Height - barReserve - (namePx + subPx + 12f)) / 2f;

            using (var nameFont = new Font("Microsoft YaHei UI", namePx, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var subFont = new Font("Microsoft YaHei UI", subPx, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var nameBrush = new SolidBrush(pal.TextMain))
            using (var subBrush = new SolidBrush(pal.TextSub))
            using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap }) {
                g.DrawString(item.Name ?? "装备", nameFont, nameBrush, new RectangleF(textX, topY, textW, namePx + 6f), sf);
                string meta = ShowcaseKindCatalog.LabelFor(item.Kind);
                string detail = ComposeDetailLine(item, showBatteryDetails);
                if (!String.IsNullOrEmpty(detail) && detail != meta) meta = meta + " · " + detail;
                g.DrawString(meta, subFont, subBrush, new RectangleF(textX, topY + namePx + 7f, textW, subPx + 6f), sf);
            }

            if (hasBar) {
                DrawEnergyBar(g, new RectangleF(textX, rect.Bottom - Math.Max(7f, pad * 0.6f) - 4f, textW, 4f), item, pal);
            }
        }

        static void DrawDevicePosterCard(Graphics g, RectangleF rect, IndexedItem idxItem, PosterPalette pal, bool showBatteryDetails, float radius, bool isHero) {
            var item = idxItem.Item;
            DrawPosterGlassRect(g, rect, pal, radius);
            float innerPad = Math.Max(14f, Math.Min(26f, Math.Min(rect.Width, rect.Height) * 0.07f));
            bool compactCard = !isHero && (rect.Width < 330f || rect.Height < 290f);

            DrawKindChip(g, rect.X + innerPad, rect.Y + innerPad, item.Kind, pal, isHero ? 13.5f : (compactCard ? 10f : 11.5f));
            bool hasPhoto = !String.IsNullOrEmpty(item.CustomImagePath);
            bool hasBar = showBatteryDetails && !item.IsShowcase && item.Percent.HasValue;
            if (hasPhoto && hasBar) {
                DrawBatteryPill(g, rect.Right - innerPad, rect.Y + innerPad - 1f, item, pal, isHero ? 17f : (compactCard ? 12.5f : 15f));
            } else {
                DrawIndexTag(g, rect.Right - innerPad, rect.Y + innerPad + 1f, idxItem.DisplayIndex, pal, isHero ? 14f : (compactCard ? 11f : 12.5f));
            }

            float chipBandH = isHero ? 28f : (compactCard ? 21f : 25f);
            float namePx;
            float subPx;
            if (isHero) {
                namePx = 32f;
                subPx = 18.5f;
            } else if (compactCard) {
                namePx = Math.Max(13.5f, Math.Min(20f, Math.Min(rect.Width * 0.062f, rect.Height * 0.11f)));
                subPx = Math.Max(11f, Math.Min(14.5f, Math.Min(rect.Width * 0.042f, rect.Height * 0.075f)));
            } else {
                namePx = Math.Max(16f, Math.Min(25f, rect.Width * 0.068f));
                subPx = Math.Max(12f, Math.Min(17f, rect.Width * 0.046f));
            }
            bool showSub = showBatteryDetails || item.IsShowcase;
            float barH = hasBar ? (compactCard ? 5f : 7f) : 0f;
            float barGap = hasBar ? (compactCard ? 9f : 13f) : 0f;
            float textGap = compactCard ? 7f : 11f;
            float nameGap = compactCard ? 3f : 6f;
            float nameLineH = namePx + 6f;
            float subLineH = showSub ? (subPx + 6f) : 0f;
            float footerReserve = textGap + nameLineH + (showSub ? (nameGap + subLineH) : 0f) + barGap + barH;

            float imgAreaTop = rect.Y + innerPad + chipBandH + (compactCard ? 6f : 10f);
            float imgAreaH = Math.Max(42f, rect.Bottom - innerPad - footerReserve - imgAreaTop);
            var imgArea = new RectangleF(rect.X + innerPad, imgAreaTop, rect.Width - innerPad * 2f, imgAreaH);

            bool drewImage = false;
            if (hasPhoto) {
                drewImage = CustomDeviceCardImageStore.TryDrawImageFileForPoster(g, item.CustomImagePath, imgArea, item.CustomImageFit, 14f);
            }
            if (!drewImage) {
                float visualSize = Math.Min(imgArea.Width, imgArea.Height) * (isHero ? 0.72f : 0.86f);
                var visualRect = new RectangleF(imgArea.X + (imgArea.Width - visualSize) / 2f, imgArea.Y + (imgArea.Height - visualSize) / 2f, visualSize, visualSize);
                if (showBatteryDetails && !item.IsShowcase && item.Online && item.Percent.HasValue) {
                    DrawBatteryRing(g, visualRect, item, pal);
                } else {
                    DrawIconPedestal(g, visualRect, item.Kind, pal);
                }
            }

            float textY = imgArea.Bottom + textGap;
            float textW = rect.Width - innerPad * 2f;

            using (var nameFont = new Font("Microsoft YaHei UI", namePx, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var subFont = new Font("Microsoft YaHei UI", subPx, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var nameBrush = new SolidBrush(pal.TextMain))
            using (var subBrush = new SolidBrush(pal.TextSub))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap }) {
                g.DrawString(item.Name ?? "外设", nameFont, nameBrush, new RectangleF(rect.X + innerPad, textY, textW, nameLineH), sf);
                if (showSub) {
                    string line = ComposeDetailLine(item, showBatteryDetails);
                    g.DrawString(line, subFont, subBrush, new RectangleF(rect.X + innerPad, textY + nameLineH + nameGap, textW, subLineH), sf);
                }
            }

            if (hasBar) {
                DrawEnergyBar(g, new RectangleF(rect.X + innerPad, rect.Bottom - innerPad - barH, textW, barH), item, pal);
            }
        }

        static void DrawBatteryRing(Graphics g, RectangleF ringRect, DeskSetupPosterItem item, PosterPalette pal) {
            float ringSize = ringRect.Width;
            Color ringColor = ThemePalette.LevelColor(item.Percent, pal.Dark);
            float stroke = Math.Max(5f, ringSize * 0.082f);
            using (var trackPen = new Pen(Color.FromArgb(pal.Dark ? 45 : 32, pal.TextSub), stroke)) {
                g.DrawEllipse(trackPen, ringRect);
            }
            float sweep = Math.Max(6f, Math.Min(360f, item.Percent.Value * 3.6f));
            using (var arcPen = new Pen(ringColor, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                g.DrawArc(arcPen, ringRect, -90f, sweep);
            }
            using (var pctFont = new Font("Microsoft YaHei UI", Math.Max(15f, ringSize * 0.25f), FontStyle.Bold, GraphicsUnit.Pixel))
            using (var pb = new SolidBrush(pal.TextMain))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
                g.DrawString(item.Percent.Value + "%", pctFont, pb, ringRect, sf);
            }
        }

        static void DrawBatteryPill(Graphics g, float rightX, float topY, DeskSetupPosterItem item, PosterPalette pal, float fontPx) {
            string pText = item.Percent.Value + "%";
            Color badgeCol = item.Online ? ThemePalette.LevelColor(item.Percent, pal.Dark) : pal.TextSub;
            using (var pf = new Font("Microsoft YaHei UI", fontPx, FontStyle.Bold, GraphicsUnit.Pixel)) {
                SizeF sz = g.MeasureString(pText, pf);
                float boltWidth = item.Charging ? fontPx + 3f : 0f;
                float bw = sz.Width + 16f + boltWidth;
                float bh = fontPx + 11f;
                var pill = new RectangleF(rightX - bw, topY, bw, bh);
                using (var path = VisualDesign.RoundRect(pill.X, pill.Y, pill.Width, pill.Height, bh / 2f))
                using (var fill = new SolidBrush(Color.FromArgb(pal.Dark ? 215 : 235, pal.Dark ? Color.FromArgb(18, 22, 30) : Color.White)))
                using (var pen = new Pen(Color.FromArgb(165, badgeCol), 1.5f)) {
                    g.FillPath(fill, path);
                    g.DrawPath(pen, path);
                }
                using (var tb = new SolidBrush(badgeCol))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
                    if (item.Charging) MyFinder.SharedUi.VectorIconRegistry.Draw(g, "bolt",
                        new RectangleF(pill.X + 7f, pill.Y + 5f, fontPx, fontPx), badgeCol, MyFinder.SharedUi.IconRenderMode.Duotone);
                    g.DrawString(pText, pf, tb, new RectangleF(pill.X + boltWidth, pill.Y, pill.Width - boltWidth, pill.Height), sf);
                }
            }
        }

        static void DrawEnergyBar(Graphics g, RectangleF track, DeskSetupPosterItem item, PosterPalette pal) {
            using (var tp = VisualDesign.RoundRect(track.X, track.Y, track.Width, track.Height, track.Height / 2f))
            using (var tbr = new SolidBrush(Color.FromArgb(pal.Dark ? 45 : 30, pal.TextSub))) {
                g.FillPath(tbr, tp);
            }
            float fillW = Math.Max(track.Height, track.Width * Math.Max(0, Math.Min(100, item.Percent.Value)) / 100f);
            var fg = new RectangleF(track.X, track.Y, fillW, track.Height);
            Color barCol = item.Online ? ThemePalette.LevelColor(item.Percent, pal.Dark) : pal.TextSub;
            using (var fp = VisualDesign.RoundRect(fg.X, fg.Y, fg.Width, fg.Height, track.Height / 2f))
            using (var fbr = new SolidBrush(barCol)) {
                g.FillPath(fbr, fp);
            }
        }
    }
}
