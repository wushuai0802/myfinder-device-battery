using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using AtkBattery;

namespace AtkBatteryTray {
    // 主程序内纯 C# 5 声明式 JSON 皮肤实景渲染引擎：
    // 直接解析真实 skin.schema.json 皮肤文件并在拟真桌面壁纸上以 2× 超采样渲染（含 48 槽 LRU 缓存），
    // 彻底替代手写简化矢量假图和 "{ JSON }" 黑框占位。绝不加载插件程序集，零新增 P/Invoke。
    internal static class SkinJsonLivePreviewRenderer {
        const int MaxJsonBytes = 262144;
        const int MaxCacheEntries = 48;
        const int MaxRenderDim = 1600;

        internal sealed class PreviewDeviceData {
            internal string Id;
            internal string Name;
            internal string Kind;
            internal string Transport;
            internal int? Percent;
            internal bool Charging;
            internal bool Low;
            internal bool Online;
            internal int? BudsLeft;
            internal int? BudsRight;
            internal int? BudsCase;
            internal bool BudsLeftCharging;
            internal bool BudsRightCharging;
            internal bool BudsCaseCharging;
            internal int? DpiCurrent;

            internal bool HasBuds {
                get { return BudsLeft.HasValue || BudsRight.HasValue || BudsCase.HasValue; }
            }
        }

        [DataContract]
        sealed class SkinColorStopDto {
            [DataMember(Name = "at")] public int At;
            [DataMember(Name = "color")] public string Color;
        }

        [DataContract]
        sealed class SkinCanvasDto {
            [DataMember(Name = "width")] public int Width;
            [DataMember(Name = "height")] public int Height;
            [DataMember(Name = "padding")] public int Padding;
            [DataMember(Name = "cornerRadius")] public float CornerRadius;
            [DataMember(Name = "background")] public string Background;
            [DataMember(Name = "backgroundEnd")] public string BackgroundEnd;
            [DataMember(Name = "gradientAngle")] public float GradientAngle;
            [DataMember(Name = "innerHighlightColor")] public string InnerHighlightColor;
            [DataMember(Name = "borderColor")] public string BorderColor;
            [DataMember(Name = "borderWidth")] public float BorderWidth;
            [DataMember(Name = "shadowOpacity")] public int ShadowOpacity;

            [OnDeserializing]
            void OnDeserializing(StreamingContext context) {
                Padding = 10;
                CornerRadius = 14f;
                Background = "transparent";
                GradientAngle = 135f;
                BorderColor = "transparent";
            }
        }

        [DataContract]
        sealed class SkinLayoutDto {
            [DataMember(Name = "mode")] public string Mode;
            [DataMember(Name = "itemWidth")] public int ItemWidth;
            [DataMember(Name = "itemHeight")] public int ItemHeight;
            [DataMember(Name = "gap")] public int Gap;
            [DataMember(Name = "columns")] public int Columns;
            [DataMember(Name = "maxDevices")] public int MaxDevices;
            [DataMember(Name = "headerHeight")] public int HeaderHeight;
            [DataMember(Name = "footerHeight")] public int FooterHeight;
            [DataMember(Name = "filterKinds")] public List<string> FilterKinds;
            [DataMember(Name = "emptyText")] public string EmptyText;

            [OnDeserializing]
            void OnDeserializing(StreamingContext context) {
                Mode = "horizontal";
                ItemWidth = 108;
                ItemHeight = 36;
                Gap = 10;
                Columns = 2;
                MaxDevices = 4;
                EmptyText = "暂无在线外设";
            }
        }

        [DataContract]
        sealed class SkinElementDto {
            [DataMember(Name = "type")] public string Type;
            [DataMember(Name = "anchor")] public string Anchor;
            [DataMember(Name = "x")] public float X;
            [DataMember(Name = "y")] public float Y;
            [DataMember(Name = "width")] public float Width;
            [DataMember(Name = "height")] public float Height;
            [DataMember(Name = "cornerRadius")] public float CornerRadius;
            [DataMember(Name = "fill")] public string Fill;
            [DataMember(Name = "fillEnd")] public string FillEnd;
            [DataMember(Name = "gradientAngle")] public float GradientAngle;
            [DataMember(Name = "stroke")] public string Stroke;
            [DataMember(Name = "strokeWidth")] public float StrokeWidth;
            [DataMember(Name = "color")] public string Color;
            [DataMember(Name = "trackColor")] public string TrackColor;
            [DataMember(Name = "lowColor")] public string LowColor;
            [DataMember(Name = "chargingColor")] public string ChargingColor;
            [DataMember(Name = "colorStops")] public List<SkinColorStopDto> ColorStops;
            [DataMember(Name = "text")] public string Text;
            [DataMember(Name = "fontFamily")] public string FontFamily;
            [DataMember(Name = "fontSize")] public float FontSize;
            [DataMember(Name = "bold")] public bool Bold;
            [DataMember(Name = "align")] public string Align;
            [DataMember(Name = "haloColor")] public string HaloColor;
            [DataMember(Name = "haloWidth")] public float HaloWidth;
            [DataMember(Name = "direction")] public string Direction;
            [DataMember(Name = "segments")] public int Segments;
            [DataMember(Name = "segmentGap")] public float SegmentGap;
            [DataMember(Name = "startAngle")] public float StartAngle;
            [DataMember(Name = "sweepAngle")] public float SweepAngle;
            [DataMember(Name = "ticks")] public int Ticks;
            [DataMember(Name = "armLength")] public float ArmLength;
            [DataMember(Name = "cols")] public int Cols;
            [DataMember(Name = "rows")] public int Rows;
            [DataMember(Name = "dotSize")] public float DotSize;
            [DataMember(Name = "dotGap")] public float DotGap;
            [DataMember(Name = "icon")] public string Icon;
            [DataMember(Name = "visibleWhen")] public string VisibleWhen;
            [DataMember(Name = "opacity")] public float Opacity;

            [OnDeserializing]
            void OnDeserializing(StreamingContext context) {
                Anchor = "topLeft";
                FontFamily = "Segoe UI";
                FontSize = 13f;
                Align = "left";
                Direction = "ltr";
                GradientAngle = 90f;
                SegmentGap = 3f;
                StartAngle = -90f;
                SweepAngle = 360f;
                ArmLength = 12f;
                Cols = 6;
                Rows = 3;
                DotSize = 2.5f;
                DotGap = 4f;
                VisibleWhen = "any";
                Opacity = 1f;
                StrokeWidth = 1f;
            }
        }

        [DataContract]
        sealed class SkinDocDto {
            [DataMember(Name = "name")] public string Name;
            [DataMember(Name = "canvas")] public SkinCanvasDto Canvas;
            [DataMember(Name = "layout")] public SkinLayoutDto Layout;
            [DataMember(Name = "elements")] public List<SkinElementDto> Elements;
            [DataMember(Name = "deviceTemplate")] public List<SkinElementDto> DeviceTemplate;

            [OnDeserializing]
            void OnDeserializing(StreamingContext context) {
                Canvas = new SkinCanvasDto();
                Layout = new SkinLayoutDto();
                Elements = new List<SkinElementDto>();
                DeviceTemplate = new List<SkinElementDto>();
            }
        }

        sealed class CachedPreview {
            internal string Key;
            internal Bitmap Image;
        }

        static readonly object CacheGate = new object();
        static readonly LinkedList<CachedPreview> CacheList = new LinkedList<CachedPreview>();
        static readonly Dictionary<string, LinkedListNode<CachedPreview>> CacheMap = new Dictionary<string, LinkedListNode<CachedPreview>>(StringComparer.Ordinal);
        static bool processExitHooked;

        internal static void ClearCache() {
            lock (CacheGate) {
                for (var n = CacheList.First; n != null; n = n.Next) {
                    if (n.Value != null && n.Value.Image != null) n.Value.Image.Dispose();
                }
                CacheList.Clear();
                CacheMap.Clear();
            }
        }

        internal static int CachedEntryCount {
            get { lock (CacheGate) return CacheMap.Count; }
        }

        static void EnsureProcessExitHook() {
            if (processExitHooked) return;
            processExitHooked = true;
            AppDomain.CurrentDomain.ProcessExit += delegate { ClearCache(); };
        }

        internal static string ResolveWallpaperMode(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return "auto";
            string m = raw.Trim().ToLowerInvariant();
            if (m == "dark" || m == "light" || m == "aurora" || m == "checker") return m;
            return "auto";
        }

        internal static string LabelForWallpaperMode(string mode) {
            switch (ResolveWallpaperMode(mode)) {
                case "dark": return "深色壁纸";
                case "light": return "浅色壁纸";
                case "aurora": return "极光桌面";
                case "checker": return "透明棋盘";
                default: return "自动适配";
            }
        }

        internal static bool DrawCachedPreview(
            Graphics g,
            RectangleF destRect,
            string skinJsonPath,
            string wallpaperMode,
            IList<PreviewDeviceData> liveDevices,
            string fallbackFileName,
            float cornerRadius) {
            if (g == null || destRect.Width < 16f || destRect.Height < 16f) return false;
            int pw = Math.Max(32, Math.Min(MaxRenderDim, (int)Math.Round(destRect.Width * 1.25f)));
            int ph = Math.Max(24, Math.Min(MaxRenderDim, (int)Math.Round(destRect.Height * 1.25f)));
            string mode = ResolveWallpaperMode(wallpaperMode);
            string sig = BuildCacheKey(skinJsonPath, fallbackFileName, pw, ph, mode, liveDevices);

            Bitmap bmp = null;
            lock (CacheGate) {
                EnsureProcessExitHook();
                LinkedListNode<CachedPreview> node;
                if (CacheMap.TryGetValue(sig, out node) && node != null && node.Value != null && node.Value.Image != null) {
                    CacheList.Remove(node);
                    CacheList.AddFirst(node);
                    bmp = node.Value.Image;
                }
                if (bmp == null) {
                    bmp = RenderSkinOnWallpaper(skinJsonPath, pw, ph, mode, liveDevices, fallbackFileName);
                    if (bmp != null) {
                        var entry = new CachedPreview { Key = sig, Image = bmp };
                        var newNode = CacheList.AddFirst(entry);
                        CacheMap[sig] = newNode;
                        while (CacheList.Count > MaxCacheEntries) {
                            var last = CacheList.Last;
                            if (last == null) break;
                            CacheList.RemoveLast();
                            if (last.Value != null) {
                                CacheMap.Remove(last.Value.Key);
                                if (last.Value.Image != null) last.Value.Image.Dispose();
                            }
                        }
                    }
                }
                if (bmp == null) return false;
                var prevInterp = g.InterpolationMode;
                var saved = g.Save();
                try {
                    if (cornerRadius > 0.5f) {
                        using (var clip = VisualDesign.RoundRect(destRect.X, destRect.Y, destRect.Width, destRect.Height, cornerRadius)) {
                            g.SetClip(clip, CombineMode.Intersect);
                        }
                    }
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(bmp, destRect);
                } finally {
                    g.Restore(saved);
                    g.InterpolationMode = prevInterp;
                }
                return true;
            }
        }

        static string BuildCacheKey(string skinJsonPath, string fallbackFileName, int w, int h, string mode, IList<PreviewDeviceData> liveDevices) {
            long ticks = 0L;
            if (!String.IsNullOrEmpty(skinJsonPath)) {
                try {
                    if (File.Exists(skinJsonPath)) ticks = File.GetLastWriteTimeUtc(skinJsonPath).Ticks;
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("skin_preview", "mtime:" + ex.GetType().Name);
                }
            }
            var sb = new StringBuilder(128);
            sb.Append(skinJsonPath ?? fallbackFileName ?? "");
            sb.Append('|').Append(ticks.ToString(CultureInfo.InvariantCulture));
            sb.Append('|').Append(w.ToString(CultureInfo.InvariantCulture)).Append('x').Append(h.ToString(CultureInfo.InvariantCulture));
            sb.Append('|').Append(mode);
            sb.Append('|');
            if (liveDevices != null && liveDevices.Count > 0) {
                for (int i = 0; i < liveDevices.Count && i < 6; i++) {
                    var d = liveDevices[i];
                    if (d == null) continue;
                    sb.Append(d.Kind ?? "").Append(':').Append(d.Percent.HasValue ? d.Percent.Value.ToString(CultureInfo.InvariantCulture) : "n")
                      .Append(d.Charging ? "c" : "").Append(d.HasBuds ? "b" : "").Append(d.DpiCurrent.HasValue ? ("d" + d.DpiCurrent.Value) : "").Append(',');
                }
            } else {
                sb.Append("sample");
            }
            return sb.ToString();
        }

        internal static Bitmap RenderSkinOnWallpaper(
            string skinJsonPath,
            int width,
            int height,
            string wallpaperMode,
            IList<PreviewDeviceData> liveDevices,
            string fallbackFileName = null,
            int skinOpacityPercent = 100) {
            int outW = Math.Max(32, Math.Min(MaxRenderDim, width));
            int outH = Math.Max(24, Math.Min(MaxRenderDim, height));
            string mode = ResolveWallpaperMode(wallpaperMode);
            int clampedOpacity = Math.Max(20, Math.Min(100, skinOpacityPercent));

            SkinDocDto doc = TryReadSkinDocument(skinJsonPath);
            if (doc == null && !String.IsNullOrEmpty(fallbackFileName)) {
                doc = BuildMinimalFallbackDoc(fallbackFileName);
            }

            bool isLightSkin = IsLightSkinSurface(doc);
            string effectiveWall = mode == "auto" ? (isLightSkin ? "light" : "dark") : mode;

            // 2× 超采样离屏渲染，再高质量双三次缩放到目标尺寸，确保细线、小字、圆环边缘顺滑无锯齿
            int hiW = Math.Min(MaxRenderDim * 2, outW * 2);
            int hiH = Math.Min(MaxRenderDim * 2, outH * 2);
            float ss = hiW / (float)outW;

            using (var hi = new Bitmap(hiW, hiH, PixelFormat.Format32bppPArgb)) {
                using (var g = Graphics.FromImage(hi)) {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.TextContrast = 2;

                    DrawWallpaperBackdrop(g, new RectangleF(0f, 0f, hiW, hiH), effectiveWall);

                    if (doc != null) {
                        var devices = SelectDevicesForSkin(doc, liveDevices);
                        Size logical = ComputeLogicalSize(doc, devices);
                        float padX = hiW * 0.085f;
                        float padY = hiH * 0.085f;
                        float availW = Math.Max(16f, hiW - padX * 2f);
                        float availH = Math.Max(16f, hiH - padY * 2f);
                        float scale = Math.Min(availW / Math.Max(1f, logical.Width), availH / Math.Max(1f, logical.Height));
                        float maxScale = 1.65f * ss;
                        if (scale > maxScale) scale = maxScale;
                        float drawW = logical.Width * scale;
                        float drawH = logical.Height * scale;
                        float ox = (hiW - drawW) / 2f;
                        float oy = (hiH - drawH) / 2f;

                        if (clampedOpacity >= 99) {
                            var st = g.Save();
                            try {
                                g.TranslateTransform(ox, oy);
                                g.ScaleTransform(scale, scale);
                                PaintSkin(g, new SizeF(logical.Width, logical.Height), doc, devices);
                            } finally {
                                g.Restore(st);
                            }
                        } else {
                            int layerW = Math.Max(8, (int)Math.Ceiling(drawW));
                            int layerH = Math.Max(8, (int)Math.Ceiling(drawH));
                            using (var layer = new Bitmap(layerW, layerH, PixelFormat.Format32bppPArgb)) {
                                using (var lg = Graphics.FromImage(layer)) {
                                    lg.Clear(Color.Transparent);
                                    lg.SmoothingMode = SmoothingMode.AntiAlias;
                                    lg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                    lg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                                    lg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                                    lg.TextContrast = 2;
                                    lg.ScaleTransform(scale, scale);
                                    PaintSkin(lg, new SizeF(logical.Width, logical.Height), doc, devices);
                                }
                                var cm = new ColorMatrix { Matrix33 = clampedOpacity / 100f };
                                using (var ia = new ImageAttributes()) {
                                    ia.SetColorMatrix(cm);
                                    g.DrawImage(layer, new Rectangle((int)Math.Round(ox), (int)Math.Round(oy), layerW, layerH),
                                        0, 0, layerW, layerH, GraphicsUnit.Pixel, ia);
                                }
                            }
                        }
                    }
                }

                var result = new Bitmap(outW, outH, PixelFormat.Format32bppPArgb);
                using (var rg = Graphics.FromImage(result)) {
                    rg.SmoothingMode = SmoothingMode.AntiAlias;
                    rg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    rg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    rg.DrawImage(hi, new Rectangle(0, 0, outW, outH), new Rectangle(0, 0, hiW, hiH), GraphicsUnit.Pixel);
                }
                return result;
            }
        }

        static SkinDocDto TryReadSkinDocument(string path) {
            if (String.IsNullOrWhiteSpace(path)) return null;
            try {
                if (!File.Exists(path)) return null;
                if (SkinPluginLauncher.HasReparsePointInPath(path)) return null;
                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > MaxJsonBytes) return null;
                byte[] raw = File.ReadAllBytes(path);
                if (raw == null || raw.Length == 0 || raw.Length > MaxJsonBytes) return null;
                int start = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
                var ser = new DataContractJsonSerializer(typeof(SkinDocDto));
                using (var ms = new MemoryStream(raw, start, raw.Length - start, false)) {
                    var doc = ser.ReadObject(ms) as SkinDocDto;
                    if (doc != null) {
                        if (doc.Canvas == null) doc.Canvas = new SkinCanvasDto();
                        if (doc.Layout == null) doc.Layout = new SkinLayoutDto();
                        if (doc.Elements == null) doc.Elements = new List<SkinElementDto>();
                        if (doc.DeviceTemplate == null) doc.DeviceTemplate = new List<SkinElementDto>();
                    }
                    return doc;
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_preview", "read_doc:" + ex.GetType().Name);
                return null;
            }
        }

        static SkinDocDto BuildMinimalFallbackDoc(string fallbackFileName) {
            return new SkinDocDto {
                Name = Path.GetFileNameWithoutExtension(fallbackFileName ?? "skin"),
                Canvas = new SkinCanvasDto {
                    Padding = 12,
                    CornerRadius = 14f,
                    Background = "#131C2CE0",
                    BackgroundEnd = "#0E1420ED",
                    GradientAngle = 140f,
                    BorderColor = "#FFFFFF28",
                    BorderWidth = 1f,
                    ShadowOpacity = 42
                },
                Layout = new SkinLayoutDto {
                    Mode = "vertical",
                    ItemWidth = 220,
                    ItemHeight = 40,
                    Gap = 8,
                    MaxDevices = 3
                },
                DeviceTemplate = new List<SkinElementDto> {
                    new SkinElementDto { Type = "rect", X = 0, Y = 0, Width = 220, Height = 40, CornerRadius = 9, Fill = "#FFFFFF14" },
                    new SkinElementDto { Type = "icon", Icon = "auto", X = 10, Y = 11, Width = 18, Height = 18, Color = "auto" },
                    new SkinElementDto { Type = "text", X = 34, Y = 6, Width = 128, Height = 16, Text = "{name}", FontSize = 11.5f, Bold = true, Color = "#F8FAFCFF" },
                    new SkinElementDto { Type = "text", X = 164, Y = 6, Width = 46, Height = 16, Text = "{percentText}", FontSize = 11.5f, Bold = true, Align = "right", Color = "#F8FAFCFF" },
                    new SkinElementDto { Type = "bar", X = 34, Y = 26, Width = 176, Height = 5, CornerRadius = 2.5f, TrackColor = "#FFFFFF22", Fill = "auto" }
                }
            };
        }

        static bool SkinReferencesBuds(SkinDocDto doc) {
            if (doc == null || doc.DeviceTemplate == null) return false;
            for (int i = 0; i < doc.DeviceTemplate.Count; i++) {
                var el = doc.DeviceTemplate[i];
                if (el == null) continue;
                if (!String.IsNullOrEmpty(el.VisibleWhen) && el.VisibleWhen.IndexOf("buds", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (!String.IsNullOrEmpty(el.Text) && el.Text.IndexOf("buds", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        internal static List<PreviewDeviceData> BuildSampleDevices(IList<PreviewDeviceData> liveDevices, bool ensureTwsSample = false) {
            var list = new List<PreviewDeviceData>();
            bool hasBuds = false;
            if (liveDevices != null) {
                for (int i = 0; i < liveDevices.Count && list.Count < 6; i++) {
                    var d = liveDevices[i];
                    if (d == null) continue;
                    list.Add(d);
                    if (d.HasBuds) hasBuds = true;
                }
            }
            if (list.Count == 0) {
                list.Add(new PreviewDeviceData {
                    Id = "sample-mouse", Name = "ATK A9 Air+", Kind = "mouse", Transport = "2.4G",
                    Percent = 86, Online = true, DpiCurrent = 1600
                });
                list.Add(new PreviewDeviceData {
                    Id = "sample-headset", Name = "Cloud Alpha", Kind = "headset", Transport = "2.4G",
                    Percent = 62, Online = true, Charging = true
                });
                list.Add(new PreviewDeviceData {
                    Id = "sample-buds", Name = "TWS Pro", Kind = "headset", Transport = "BLE",
                    Percent = 94, Online = true, BudsLeft = 94, BudsRight = 88, BudsCase = 70
                });
                list.Add(new PreviewDeviceData {
                    Id = "sample-kb", Name = "INFI 75", Kind = "keyboard", Transport = "2.4G",
                    Percent = 44, Online = true
                });
                return list;
            }
            if (ensureTwsSample && !hasBuds && list.Count < 6) {
                list.Insert(Math.Min(1, list.Count), new PreviewDeviceData {
                    Id = "sample-buds", Name = "TWS Pro", Kind = "headset", Transport = "BLE",
                    Percent = 94, Online = true, BudsLeft = 94, BudsRight = 88, BudsCase = 70
                });
            }
            return list;
        }

        static List<PreviewDeviceData> SelectDevicesForSkin(SkinDocDto doc, IList<PreviewDeviceData> liveDevices) {
            bool wantsBuds = SkinReferencesBuds(doc);
            var pool = BuildSampleDevices(liveDevices, wantsBuds);
            var layout = doc.Layout ?? new SkinLayoutDto();
            int max = Math.Max(1, Math.Min(6, layout.MaxDevices > 0 ? layout.MaxDevices : 4));
            var filter = layout.FilterKinds;
            var selected = new List<PreviewDeviceData>();
            for (int i = 0; i < pool.Count && selected.Count < max; i++) {
                var dev = pool[i];
                if (filter != null && filter.Count > 0) {
                    bool match = false;
                    for (int f = 0; f < filter.Count; f++) {
                        if (String.Equals(filter[f], dev.Kind, StringComparison.OrdinalIgnoreCase)) { match = true; break; }
                    }
                    if (!match) continue;
                }
                selected.Add(dev);
            }
            if (selected.Count == 0 && pool.Count > 0) {
                selected.Add(pool[0]);
            }
            return selected;
        }

        static Size ComputeLogicalSize(SkinDocDto doc, List<PreviewDeviceData> devices) {
            var canvas = doc.Canvas ?? new SkinCanvasDto();
            var layout = doc.Layout ?? new SkinLayoutDto();
            int headerH = Math.Max(0, Math.Min(240, layout.HeaderHeight));
            int footerH = Math.Max(0, Math.Min(120, layout.FooterHeight));
            string mode = (layout.Mode ?? "horizontal").ToLowerInvariant();
            if (mode == "absolute") {
                return new Size(Math.Max(64, Math.Min(1024, canvas.Width > 0 ? canvas.Width : 280)), Math.Max(40, Math.Min(1024, canvas.Height > 0 ? canvas.Height : 120)));
            }
            int pad = Math.Max(0, canvas.Padding);
            int gap = Math.Max(0, layout.Gap);
            int itemW = Math.Max(24, layout.ItemWidth > 0 ? layout.ItemWidth : 108);
            int itemH = Math.Max(18, layout.ItemHeight > 0 ? layout.ItemHeight : 36);
            int count = Math.Max(1, devices.Count);

            int contentW, contentH;
            if (mode == "vertical") {
                contentW = itemW;
                contentH = count * itemH + (count - 1) * gap;
            } else if (mode == "grid") {
                int cols = Math.Max(1, Math.Min(layout.Columns > 0 ? layout.Columns : 2, count));
                int rows = (count + cols - 1) / cols;
                contentW = cols * itemW + (cols - 1) * gap;
                contentH = rows * itemH + (rows - 1) * gap;
            } else {
                contentW = count * itemW + (count - 1) * gap;
                contentH = itemH;
            }
            return new Size(
                Math.Max(48, Math.Max(canvas.Width, contentW + pad * 2)),
                Math.Max(32, Math.Max(canvas.Height, headerH + contentH + footerH + pad * 2)));
        }

        static bool IsLightSkinSurface(SkinDocDto doc) {
            if (doc == null || doc.Canvas == null) return false;
            Color bg;
            if (TryParseHex(doc.Canvas.Background, out bg) && bg.A >= 110) {
                int luma = (bg.R * 299 + bg.G * 587 + bg.B * 114) / 1000;
                return luma > 165;
            }
            if (doc.DeviceTemplate != null) {
                for (int i = 0; i < doc.DeviceTemplate.Count; i++) {
                    var el = doc.DeviceTemplate[i];
                    Color c;
                    if (el != null && String.Equals(el.Type, "text", StringComparison.OrdinalIgnoreCase)
                        && !IsSemanticToken(el.Color) && TryParseHex(el.Color, out c) && c.A >= 140) {
                        int fgLuma = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
                        return fgLuma < 95;
                    }
                }
            }
            return false;
        }

        static void DrawWallpaperBackdrop(Graphics g, RectangleF r, string mode) {
            if (mode == "checker") {
                int step = Math.Max(10, (int)Math.Round(Math.Min(r.Width, r.Height) / 14f));
                Color c1 = Color.FromArgb(228, 232, 238);
                Color c2 = Color.FromArgb(204, 210, 220);
                using (var b1 = new SolidBrush(c1))
                using (var b2 = new SolidBrush(c2)) {
                    g.FillRectangle(b1, r);
                    for (int y = 0; y < (int)r.Height + step; y += step) {
                        for (int x = ((y / step) % 2 == 0) ? 0 : step; x < (int)r.Width + step; x += step * 2) {
                            g.FillRectangle(b2, x, y, step, step);
                        }
                    }
                }
                return;
            }
            if (mode == "light") {
                using (var bg = new LinearGradientBrush(r, Color.FromArgb(220, 232, 248), Color.FromArgb(238, 240, 248), 135f)) {
                    g.FillRectangle(bg, r);
                }
                DrawSoftOrb(g, new RectangleF(-r.Width * 0.16f, -r.Height * 0.25f, r.Width * 0.78f, r.Height * 0.90f), Color.FromArgb(95, 147, 197, 253));
                DrawSoftOrb(g, new RectangleF(r.Width * 0.42f, r.Height * 0.28f, r.Width * 0.76f, r.Height * 0.90f), Color.FromArgb(80, 251, 207, 232));
                DrawSoftOrb(g, new RectangleF(r.Width * 0.55f, -r.Height * 0.20f, r.Width * 0.62f, r.Height * 0.70f), Color.FromArgb(65, 167, 243, 208));
                return;
            }
            if (mode == "aurora") {
                using (var bg = new LinearGradientBrush(r, Color.FromArgb(9, 17, 34), Color.FromArgb(22, 14, 48), 132f)) {
                    g.FillRectangle(bg, r);
                }
                DrawSoftOrb(g, new RectangleF(-r.Width * 0.18f, -r.Height * 0.20f, r.Width * 0.85f, r.Height * 0.95f), Color.FromArgb(115, 20, 184, 166));
                DrawSoftOrb(g, new RectangleF(r.Width * 0.36f, r.Height * 0.22f, r.Width * 0.88f, r.Height * 0.92f), Color.FromArgb(105, 139, 92, 246));
                DrawSoftOrb(g, new RectangleF(r.Width * 0.42f, -r.Height * 0.28f, r.Width * 0.72f, r.Height * 0.78f), Color.FromArgb(82, 56, 189, 248));
                return;
            }
            // Default: rich dark slate wallpaper with subtle warm & cool ambient light
            using (var bg = new LinearGradientBrush(r, Color.FromArgb(20, 28, 46), Color.FromArgb(10, 15, 26), 140f)) {
                g.FillRectangle(bg, r);
            }
            DrawSoftOrb(g, new RectangleF(-r.Width * 0.15f, -r.Height * 0.22f, r.Width * 0.72f, r.Height * 0.88f), Color.FromArgb(72, 56, 189, 248));
            DrawSoftOrb(g, new RectangleF(r.Width * 0.44f, r.Height * 0.25f, r.Width * 0.76f, r.Height * 0.88f), Color.FromArgb(56, 16, 185, 129));
        }

        static void DrawSoftOrb(Graphics g, RectangleF bounds, Color centerColor) {
            using (var gp = new GraphicsPath()) {
                gp.AddEllipse(bounds);
                using (var pgb = new PathGradientBrush(gp)) {
                    pgb.CenterColor = centerColor;
                    pgb.SurroundColors = new[] { Color.FromArgb(0, centerColor) };
                    g.FillPath(pgb, gp);
                }
            }
        }

        static void PaintSkin(Graphics g, SizeF size, SkinDocDto doc, List<PreviewDeviceData> devices) {
            var canvas = doc.Canvas ?? new SkinCanvasDto();
            var layout = doc.Layout ?? new SkinLayoutDto();
            var rect = new RectangleF(1f, 1f, Math.Max(2f, size.Width - 2f), Math.Max(2f, size.Height - 2f));
            float radius = Math.Max(0f, Math.Min(canvas.CornerRadius, Math.Min(rect.Width, rect.Height) / 2f));

            bool isLightSurface = IsLightSkinSurface(doc);
            Color primaryFg = isLightSurface ? Color.FromArgb(255, 15, 23, 42) : Color.FromArgb(255, 248, 250, 252);

            Color bg = Color.Transparent;
            TryParseHex(canvas.Background, out bg);
            Color bgEnd = Color.Transparent;
            bool hasBgGrad = !String.IsNullOrWhiteSpace(canvas.BackgroundEnd) && TryParseHex(canvas.BackgroundEnd, out bgEnd);
            Color border = Color.Transparent;
            TryParseHex(canvas.BorderColor, out border);
            Color innerHighlight = Color.Transparent;
            bool hasInnerHighlight = !String.IsNullOrWhiteSpace(canvas.InnerHighlightColor) && TryParseHex(canvas.InnerHighlightColor, out innerHighlight) && innerHighlight.A > 0;

            int shadowOp = Math.Max(0, Math.Min(100, canvas.ShadowOpacity));
            if (shadowOp > 0 && (bg.A > 16 || (hasBgGrad && bgEnd.A > 16))) {
                int sa = Math.Min(90, shadowOp * 78 / 100);
                using (var sp = VisualDesign.RoundRect(rect.X + 1f, rect.Y + 3.5f, rect.Width, rect.Height, radius))
                using (var sb = new SolidBrush(Color.FromArgb(sa, 0, 0, 0))) {
                    g.FillPath(sb, sp);
                }
            }

            if (bg.A > 0 || (hasBgGrad && bgEnd.A > 0)) {
                using (var p = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius)) {
                    FillPathSolidOrGradient(g, p, rect, bg, hasBgGrad ? (Color?)bgEnd : null, canvas.GradientAngle);
                }
            }

            if (hasInnerHighlight && rect.Width > 8f && rect.Height > 8f) {
                var innerRect = new RectangleF(rect.X + 1f, rect.Y + 1f, rect.Width - 2f, rect.Height - 2f);
                float innerRad = Math.Max(0f, radius - 1f);
                var saved = g.Save();
                try {
                    using (var clipPath = VisualDesign.RoundRect(innerRect.X, innerRect.Y, innerRect.Width, innerRect.Height, innerRad)) {
                        g.SetClip(clipPath);
                        using (var hp = new Pen(innerHighlight, 1f)) {
                            g.DrawLine(hp, innerRect.Left + innerRad * 0.4f, innerRect.Top + 0.5f, innerRect.Right - innerRad * 0.4f, innerRect.Top + 0.5f);
                        }
                    }
                } finally { g.Restore(saved); }
            }

            if (border.A > 0 && canvas.BorderWidth > 0f) {
                using (var p = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                using (var pen = new Pen(border, Math.Min(8f, canvas.BorderWidth))) {
                    g.DrawPath(pen, p);
                }
            }

            PreviewDeviceData firstDev = devices.Count > 0 ? devices[0] : null;
            if (doc.Elements != null) {
                for (int i = 0; i < doc.Elements.Count; i++) {
                    DrawElement(g, doc.Elements[i], 0f, 0f, size, true, firstDev, devices, 0, primaryFg, isLightSurface);
                }
            }

            string mode = (layout.Mode ?? "horizontal").ToLowerInvariant();
            if (mode != "absolute" && doc.DeviceTemplate != null && doc.DeviceTemplate.Count > 0) {
                int pad = Math.Max(0, canvas.Padding);
                int gap = Math.Max(0, layout.Gap);
                int itemW = Math.Max(24, layout.ItemWidth > 0 ? layout.ItemWidth : 108);
                int itemH = Math.Max(18, layout.ItemHeight > 0 ? layout.ItemHeight : 36);
                float startY = pad + Math.Max(0, Math.Min(240, layout.HeaderHeight));
                int cols = mode == "grid" ? Math.Max(1, Math.Min(layout.Columns > 0 ? layout.Columns : 2, devices.Count)) : Math.Max(1, devices.Count);
                var tileSize = new SizeF(itemW, itemH);
                for (int d = 0; d < devices.Count; d++) {
                    float ox, oy;
                    if (mode == "vertical") {
                        ox = pad;
                        oy = startY + d * (itemH + gap);
                    } else if (mode == "grid") {
                        int c = d % cols;
                        int row = d / cols;
                        ox = pad + c * (itemW + gap);
                        oy = startY + row * (itemH + gap);
                    } else {
                        ox = pad + d * (itemW + gap);
                        oy = startY;
                    }
                    for (int e = 0; e < doc.DeviceTemplate.Count; e++) {
                        DrawElement(g, doc.DeviceTemplate[e], ox, oy, tileSize, false, devices[d], devices, d, primaryFg, isLightSurface);
                    }
                }
            }
        }

        static void DrawElement(Graphics g, SkinElementDto el, float ox, float oy, SizeF containerSize, bool isRoot, PreviewDeviceData dev, List<PreviewDeviceData> allDevs, int deviceIndex, Color primaryFg, bool isLightSurface) {
            if (el == null || !MatchesCondition(el.VisibleWhen, dev, deviceIndex)) return;
            var rect = ResolveElementRect(el, ox, oy, containerSize, isRoot);
            float alphaMul = Math.Max(0f, Math.Min(1f, el.Opacity));
            if (alphaMul <= 0.01f) return;

            string t = (el.Type ?? "").ToLowerInvariant();
            switch (t) {
                case "rect":
                case "pill": {
                    float rad = t == "pill" ? Math.Min(rect.Width, rect.Height) / 2f : Math.Min(el.CornerRadius, Math.Min(rect.Width, rect.Height) / 2f);
                    Color fill = ScaleAlpha(ResolveColor(el.Fill, dev, el.ColorStops, Color.Transparent), alphaMul);
                    Color? fillEnd = null;
                    if (!String.IsNullOrWhiteSpace(el.FillEnd)) {
                        fillEnd = ScaleAlpha(ResolveColor(el.FillEnd, dev, null, fill), alphaMul);
                    }
                    Color stroke = ScaleAlpha(ResolveColor(el.Stroke, dev, el.ColorStops, Color.Transparent), alphaMul);
                    if (rect.Width > 0.5f && rect.Height > 0.5f) {
                        using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, rad)) {
                            if (fill.A > 0 || (fillEnd.HasValue && fillEnd.Value.A > 0)) {
                                FillPathSolidOrGradient(g, path, rect, fill, fillEnd, el.GradientAngle);
                            }
                            if (stroke.A > 0 && el.StrokeWidth > 0f) {
                                using (var pen = new Pen(stroke, el.StrokeWidth)) g.DrawPath(pen, path);
                            }
                        }
                    }
                    break;
                }
                case "line": {
                    Color col = ScaleAlpha(ResolveColor(!String.IsNullOrWhiteSpace(el.Color) ? el.Color : el.Stroke, dev, el.ColorStops, Color.FromArgb(90, 255, 255, 255)), alphaMul);
                    if (col.A <= 0) break;
                    float x1 = rect.X, y1 = rect.Y;
                    float x2 = rect.Width >= rect.Height ? rect.Right : rect.X;
                    float y2 = rect.Width >= rect.Height ? rect.Y : rect.Bottom;
                    if (Math.Abs(x2 - x1) < 0.5f && Math.Abs(y2 - y1) < 0.5f) break;
                    using (var pen = new Pen(col, Math.Max(0.75f, el.StrokeWidth))) g.DrawLine(pen, x1, y1, x2, y2);
                    break;
                }
                case "brackets": {
                    if (rect.Width < 8f || rect.Height < 8f) break;
                    Color col = ScaleAlpha(ResolveColor(!String.IsNullOrWhiteSpace(el.Color) ? el.Color : el.Stroke, dev, el.ColorStops, Color.FromArgb(255, 34, 211, 238)), alphaMul);
                    if (col.A <= 0) break;
                    float arm = Math.Min(el.ArmLength, Math.Min(rect.Width, rect.Height) / 3f);
                    using (var pen = new Pen(col, Math.Max(1f, el.StrokeWidth)) { StartCap = LineCap.Square, EndCap = LineCap.Square }) {
                        g.DrawLine(pen, rect.Left, rect.Top + arm, rect.Left, rect.Top);
                        g.DrawLine(pen, rect.Left, rect.Top, rect.Left + arm, rect.Top);
                        g.DrawLine(pen, rect.Right - arm, rect.Top, rect.Right, rect.Top);
                        g.DrawLine(pen, rect.Right, rect.Top, rect.Right, rect.Top + arm);
                        g.DrawLine(pen, rect.Left, rect.Bottom - arm, rect.Left, rect.Bottom);
                        g.DrawLine(pen, rect.Left, rect.Bottom, rect.Left + arm, rect.Bottom);
                        g.DrawLine(pen, rect.Right - arm, rect.Bottom, rect.Right, rect.Bottom);
                        g.DrawLine(pen, rect.Right, rect.Bottom, rect.Right, rect.Bottom - arm);
                    }
                    break;
                }
                case "dots": {
                    Color col = ScaleAlpha(ResolveColor(!String.IsNullOrWhiteSpace(el.Color) ? el.Color : el.Fill, dev, el.ColorStops, Color.FromArgb(72, 255, 255, 255)), alphaMul);
                    if (col.A <= 0) break;
                    int rows = Math.Max(1, Math.Min(16, el.Rows));
                    int cols = Math.Max(1, Math.Min(24, el.Cols));
                    float ds = Math.Max(1f, el.DotSize);
                    float step = ds + Math.Max(0.5f, el.DotGap);
                    using (var br = new SolidBrush(col)) {
                        for (int r = 0; r < rows; r++) {
                            for (int c = 0; c < cols; c++) {
                                g.FillEllipse(br, rect.X + c * step, rect.Y + r * step, ds, ds);
                            }
                        }
                    }
                    break;
                }
                case "bar": {
                    if (rect.Width < 2f || rect.Height < 2f) break;
                    Color track = ScaleAlpha(ResolveColor(el.TrackColor, dev, null, Color.FromArgb(90, 148, 163, 184)), alphaMul);
                    Color fill = ScaleAlpha(ResolveMetricColor(el, dev, isLightSurface, primaryFg), alphaMul);
                    Color? fillEnd = !String.IsNullOrWhiteSpace(el.FillEnd) ? (Color?)ScaleAlpha(ResolveColor(el.FillEnd, dev, null, fill), alphaMul) : null;
                    float ratio = (dev != null && dev.Percent.HasValue) ? Math.Max(0f, Math.Min(100, dev.Percent.Value)) / 100f : 0f;
                    if (el.Segments > 1) {
                        int segCount = Math.Min(32, el.Segments);
                        float gap = Math.Min(Math.Max(0f, el.SegmentGap), rect.Width / Math.Max(2, segCount * 2));
                        float segW = (rect.Width - gap * (segCount - 1)) / segCount;
                        if (segW < 1.2f) break;
                        int lit = ratio <= 0f ? 0 : Math.Max(1, (int)Math.Round(ratio * segCount));
                        float segRad = Math.Min(el.CornerRadius, Math.Min(segW, rect.Height) / 2f);
                        for (int s = 0; s < segCount; s++) {
                            var sr = new RectangleF(rect.X + s * (segW + gap), rect.Y, segW, rect.Height);
                            using (var sp = VisualDesign.RoundRect(sr.X, sr.Y, sr.Width, sr.Height, segRad)) {
                                if (s < lit) FillPathSolidOrGradient(g, sp, sr, fill, fillEnd, el.GradientAngle);
                                else using (var tb = new SolidBrush(track)) g.FillPath(tb, sp);
                            }
                        }
                        break;
                    }
                    float rad = Math.Min(el.CornerRadius > 0f ? el.CornerRadius : Math.Min(rect.Width, rect.Height) / 2f, Math.Min(rect.Width, rect.Height) / 2f);
                    using (var tp = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, rad))
                    using (var tb = new SolidBrush(track)) g.FillPath(tb, tp);
                    if (ratio > 0.005f) {
                        string dir = (el.Direction ?? "ltr").ToLowerInvariant();
                        RectangleF fr;
                        if (dir == "btt") {
                            float fh = Math.Max(2f, rect.Height * ratio);
                            fr = new RectangleF(rect.X, rect.Bottom - fh, rect.Width, fh);
                        } else if (dir == "rtl") {
                            float fw = Math.Max(2f, rect.Width * ratio);
                            fr = new RectangleF(rect.Right - fw, rect.Y, fw, rect.Height);
                        } else {
                            float fw = Math.Max(2f, rect.Width * ratio);
                            fr = new RectangleF(rect.X, rect.Y, fw, rect.Height);
                        }
                        using (var fp = VisualDesign.RoundRect(fr.X, fr.Y, fr.Width, fr.Height, Math.Min(rad, Math.Min(fr.Width, fr.Height) / 2f))) {
                            FillPathSolidOrGradient(g, fp, fr, fill, fillEnd, el.GradientAngle);
                        }
                    }
                    break;
                }
                case "ring": {
                    float diameter = Math.Min(rect.Width, rect.Height);
                    if (diameter < 6f) break;
                    float stroke = Math.Max(1.5f, Math.Min(diameter / 3f, el.StrokeWidth > 0f ? el.StrokeWidth : 3.5f));
                    var arcRect = new RectangleF(rect.X + (rect.Width - diameter) / 2f + stroke / 2f, rect.Y + (rect.Height - diameter) / 2f + stroke / 2f, diameter - stroke, diameter - stroke);
                    Color track = ScaleAlpha(ResolveColor(el.TrackColor, dev, null, Color.FromArgb(95, 148, 163, 184)), alphaMul);
                    Color fill = ScaleAlpha(ResolveMetricColor(el, dev, isLightSurface, primaryFg), alphaMul);
                    using (var tPen = new Pen(track, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                        g.DrawArc(tPen, arcRect, el.StartAngle, el.SweepAngle);
                    }
                    if (dev != null && dev.Percent.HasValue) {
                        float sweep = el.SweepAngle * Math.Max(0f, Math.Min(100, dev.Percent.Value)) / 100f;
                        if (Math.Abs(sweep) >= 1f) {
                            using (var fPen = new Pen(fill, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                                g.DrawArc(fPen, arcRect, el.StartAngle, sweep);
                            }
                        }
                    }
                    if (el.Ticks > 1) {
                        int tickCount = Math.Min(60, el.Ticks);
                        float cx = arcRect.X + arcRect.Width / 2f;
                        float cy = arcRect.Y + arcRect.Height / 2f;
                        float outerR = arcRect.Width / 2f + stroke * 0.65f;
                        float innerR = Math.Max(2f, outerR - 3f);
                        Color tickCol = ScaleAlpha(ResolveColor(!String.IsNullOrWhiteSpace(el.Stroke) ? el.Stroke : el.TrackColor, dev, null, Color.FromArgb(130, 120, 113, 108)), alphaMul);
                        using (var tickPen = new Pen(tickCol, 1f)) {
                            for (int ti = 0; ti < tickCount; ti++) {
                                double radA = (el.StartAngle + el.SweepAngle * (ti / (double)(tickCount - 1))) * Math.PI / 180.0;
                                float cos = (float)Math.Cos(radA), sin = (float)Math.Sin(radA);
                                g.DrawLine(tickPen, cx + innerR * cos, cy + innerR * sin, cx + outerR * cos, cy + outerR * sin);
                            }
                        }
                    }
                    break;
                }
                case "icon": {
                    string kind = !String.IsNullOrWhiteSpace(el.Icon) && !String.Equals(el.Icon, "auto", StringComparison.OrdinalIgnoreCase)
                        ? el.Icon.Trim().ToLowerInvariant()
                        : (dev != null ? (dev.Kind ?? "device").ToLowerInvariant() : "device");
                    Color fg = ScaleAlpha(IsSemanticToken(el.Color) ? ResolveMetricColor(el, dev, isLightSurface, primaryFg) : ResolveColor(el.Color, dev, el.ColorStops, primaryFg), alphaMul);
                    CompactRenderer.DrawDeviceIcon(g, dev != null ? dev.Id : null, kind, rect, fg);
                    break;
                }
                case "text": {
                    string txt = ExpandTemplate(el.Text, dev, allDevs, deviceIndex);
                    if (String.IsNullOrEmpty(txt)) break;
                    Color fg = ScaleAlpha(ResolveColor(el.Color, dev, el.ColorStops, primaryFg), alphaMul);
                    if (!isRoot && el.Text != null && el.Text.IndexOf("{percent", StringComparison.OrdinalIgnoreCase) >= 0 && dev != null && dev.Charging) {
                        fg = ScaleAlpha(isLightSurface ? Color.FromArgb(21, 128, 61) : Color.FromArgb(52, 211, 153), alphaMul);
                    }
                    Color halo = ScaleAlpha(ResolveColor(el.HaloColor, dev, null, Color.Transparent), alphaMul);
                    StringAlignment align = String.Equals(el.Align, "center", StringComparison.OrdinalIgnoreCase) ? StringAlignment.Center
                        : String.Equals(el.Align, "right", StringComparison.OrdinalIgnoreCase) ? StringAlignment.Far
                        : StringAlignment.Near;
                    if (rect.Width < 1f) rect.Width = 120f;
                    if (rect.Height < 1f) rect.Height = Math.Max(10f, el.FontSize) + 6f;
                    float px = Math.Max(7f, Math.Min(96f, el.FontSize));
                    string fam = ContainsCjk(txt) ? "Microsoft YaHei UI" : (String.IsNullOrWhiteSpace(el.FontFamily) ? "Segoe UI" : el.FontFamily);
                    using (var font = CreateFontSafe(fam, px, el.Bold))
                    using (var sf = new StringFormat { Alignment = align, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap }) {
                        if (halo.A > 0 && el.HaloWidth > 0.1f) {
                            float d = Math.Min(4f, Math.Max(0.8f, el.HaloWidth));
                            using (var hb = new SolidBrush(Color.FromArgb(Math.Max(50, halo.A * 2 / 3), halo))) {
                                g.DrawString(txt, font, hb, new RectangleF(rect.X - d, rect.Y, rect.Width, rect.Height), sf);
                                g.DrawString(txt, font, hb, new RectangleF(rect.X + d, rect.Y, rect.Width, rect.Height), sf);
                                g.DrawString(txt, font, hb, new RectangleF(rect.X, rect.Y + d, rect.Width, rect.Height), sf);
                            }
                        }
                        using (var br = new SolidBrush(fg)) g.DrawString(txt, font, br, rect, sf);
                    }
                    break;
                }
            }
        }

        static RectangleF ResolveElementRect(SkinElementDto el, float ox, float oy, SizeF containerSize, bool isRoot) {
            float w = el.Width;
            float h = el.Height;
            string t = (el.Type ?? "").ToLowerInvariant();
            if (t == "brackets") {
                if (w <= 0f) w = Math.Max(8f, containerSize.Width - el.X * 2f);
                if (h <= 0f) h = Math.Max(8f, containerSize.Height - el.Y * 2f);
            } else if (t == "line") {
                if (w <= 0f && h <= 0f) w = Math.Max(4f, containerSize.Width - el.X * 2f);
            } else if (t == "dots") {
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

        static bool MatchesCondition(string visibleWhen, PreviewDeviceData dev, int deviceIndex) {
            string mode = (visibleWhen ?? "any").Trim().ToLowerInvariant();
            if (mode == "any" || mode.Length == 0) return true;
            if (mode == "notfirst") return deviceIndex > 0;
            if (dev == null) return mode == "offline";
            if (mode == "online") return dev.Online;
            if (mode == "offline") return !dev.Online;
            if (mode == "charging") return dev.Charging;
            if (mode == "notcharging") return !dev.Charging;
            if (mode == "low") return dev.Low || (dev.Percent.HasValue && dev.Percent.Value <= 15);
            if (mode == "hasbuds") return dev.HasBuds;
            if (mode == "nobuds") return !dev.HasBuds;
            if (mode == "hasdpi") return dev.DpiCurrent.HasValue && dev.DpiCurrent.Value > 0;
            if (mode == "nodpi") return !dev.DpiCurrent.HasValue || dev.DpiCurrent.Value <= 0;
            return true;
        }

        static string ExpandTemplate(string template, PreviewDeviceData dev, List<PreviewDeviceData> allDevs, int deviceIndex) {
            if (String.IsNullOrEmpty(template)) return "";
            var sb = new StringBuilder(template.Length + 16);
            int i = 0;
            while (i < template.Length) {
                char c = template[i];
                if (c == '{') {
                    if (i + 1 < template.Length && template[i + 1] == '{') { sb.Append('{'); i += 2; continue; }
                    int close = template.IndexOf('}', i + 1);
                    if (close > i + 1) {
                        string key = template.Substring(i + 1, close - i - 1);
                        sb.Append(ResolveToken(key, dev, allDevs, deviceIndex));
                        i = close + 1;
                        continue;
                    }
                } else if (c == '}' && i + 1 < template.Length && template[i + 1] == '}') {
                    sb.Append('}'); i += 2; continue;
                }
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        static string ResolveToken(string key, PreviewDeviceData dev, List<PreviewDeviceData> allDevs, int deviceIndex) {
            string safeName = dev != null ? (dev.Name ?? "外设") : "";
            string shortName = safeName.Length > 10 ? (safeName.Substring(0, 9) + "…") : safeName;
            string kind = dev != null ? (dev.Kind ?? "device").ToLowerInvariant() : "device";
            string kindLabel = kind == "mouse" ? "鼠标" : kind == "keyboard" ? "键盘" : kind == "headset" ? "耳机" : kind == "speaker" ? "音箱" : kind == "gamepad" ? "手柄" : "外设";
            string kindUpper = kind == "mouse" ? "MOUSE" : kind == "keyboard" ? "KEYBD" : (kind == "headset" || kind == "speaker") ? "AUDIO" : kind == "gamepad" ? "PAD" : "DEV";
            string pctNum = (dev != null && dev.Percent.HasValue) ? dev.Percent.Value.ToString(CultureInfo.InvariantCulture) : "--";
            string pctText = (dev != null && dev.Percent.HasValue) ? (pctNum + "%") : "--";
            string status = dev == null ? "离线" : dev.Charging ? "充电中" : !dev.Online ? "离线" : dev.Low ? "低电量" : "在线";
            string tr = dev != null ? (dev.Transport ?? "2.4G") : "WL";
            string trShort = FormatShortTransport(tr);

            int onlineCount = 0, chargingCount = 0;
            int? minPct = null;
            if (allDevs != null) {
                for (int i = 0; i < allDevs.Count; i++) {
                    var d = allDevs[i];
                    if (d == null) continue;
                    if (d.Online) onlineCount++;
                    if (d.Charging) chargingCount++;
                    if (d.Percent.HasValue && (!minPct.HasValue || d.Percent.Value < minPct.Value)) minPct = d.Percent.Value;
                }
            }

            switch (key) {
                case "name": return safeName;
                case "nameUpper": return safeName.ToUpperInvariant();
                case "shortName": return shortName;
                case "percent": return pctNum;
                case "percentText": return pctText;
                case "kind": return kind;
                case "kindLabel": return kindLabel;
                case "kindUpper": return kindUpper;
                case "transport": return tr;
                case "transportShort": return trShort;
                case "status": return status;
                case "chargingIcon": return (dev != null && dev.Charging) ? "⚡" : "";
                case "deviceCount": return allDevs != null ? allDevs.Count.ToString(CultureInfo.InvariantCulture) : "0";
                case "onlineCount": return onlineCount.ToString(CultureInfo.InvariantCulture);
                case "onlineCount2": return onlineCount.ToString("00", CultureInfo.InvariantCulture);
                case "chargingCount": return chargingCount.ToString(CultureInfo.InvariantCulture);
                case "minPercentText": return minPct.HasValue ? (minPct.Value.ToString(CultureInfo.InvariantCulture) + "%") : "--";
                case "index": return (deviceIndex + 1).ToString("00", CultureInfo.InvariantCulture);
                case "budsLeft": return dev != null && dev.BudsLeft.HasValue ? (dev.BudsLeft.Value + "%") : "--";
                case "budsRight": return dev != null && dev.BudsRight.HasValue ? (dev.BudsRight.Value + "%") : "--";
                case "budsCase": return dev != null && dev.BudsCase.HasValue ? (dev.BudsCase.Value + "%") : "--";
                case "budsSummary": return FormatBudsSummary(dev);
                case "dpi": return dev != null && dev.DpiCurrent.HasValue && dev.DpiCurrent.Value > 0 ? dev.DpiCurrent.Value.ToString(CultureInfo.InvariantCulture) : "";
                case "dpiText": return dev != null && dev.DpiCurrent.HasValue && dev.DpiCurrent.Value > 0 ? (dev.DpiCurrent.Value + " DPI") : "";
                case "detailLine":
                    if (dev != null && dev.HasBuds) return FormatBudsSummary(dev);
                    if (dev != null && dev.DpiCurrent.HasValue && dev.DpiCurrent.Value > 0) return trShort + " · " + dev.DpiCurrent.Value + " DPI";
                    return trShort + " · " + status;
                default: return "{" + key + "}";
            }
        }

        static string FormatBudsSummary(PreviewDeviceData dev) {
            if (dev == null || !dev.HasBuds) return "";
            var parts = new List<string>(3);
            if (dev.BudsLeft.HasValue) parts.Add("L" + dev.BudsLeft.Value + (dev.BudsLeftCharging ? "⚡" : ""));
            if (dev.BudsRight.HasValue) parts.Add("R" + dev.BudsRight.Value + (dev.BudsRightCharging ? "⚡" : ""));
            if (dev.BudsCase.HasValue) parts.Add("C" + dev.BudsCase.Value + (dev.BudsCaseCharging ? "⚡" : ""));
            return String.Join(" ", parts.ToArray());
        }

        static string FormatShortTransport(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return "WL";
            string s = raw.Trim().ToLowerInvariant();
            if (s.IndexOf("2.4", StringComparison.Ordinal) >= 0) return "2.4G";
            if (s.IndexOf("blue", StringComparison.Ordinal) >= 0 || s.IndexOf("ble", StringComparison.Ordinal) >= 0 || s.IndexOf("蓝牙", StringComparison.Ordinal) >= 0) return "BLE";
            if (s.IndexOf("usb", StringComparison.Ordinal) >= 0 || s.IndexOf("wired", StringComparison.Ordinal) >= 0 || s.IndexOf("有线", StringComparison.Ordinal) >= 0) return "USB";
            return raw.Length > 5 ? raw.Substring(0, 5).ToUpperInvariant() : raw.ToUpperInvariant();
        }

        static bool IsSemanticToken(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim().ToLowerInvariant();
            return s == "auto" || s == "level" || s == "charging" || s == "low";
        }

        static Color ResolveMetricColor(SkinElementDto el, PreviewDeviceData dev, bool isLightSurface, Color primaryFg) {
            if (dev == null || !dev.Online || !dev.Percent.HasValue) {
                return isLightSurface ? Color.FromArgb(200, 100, 116, 139) : Color.FromArgb(200, 148, 163, 184);
            }
            if (dev.Charging) {
                Color cc;
                if (!String.IsNullOrWhiteSpace(el.ChargingColor) && TryParseHex(el.ChargingColor, out cc)) return cc;
                return isLightSurface ? Color.FromArgb(21, 128, 61) : Color.FromArgb(52, 211, 153);
            }
            if (dev.Low || dev.Percent.Value <= 15) {
                Color lc;
                if (!String.IsNullOrWhiteSpace(el.LowColor) && TryParseHex(el.LowColor, out lc)) return lc;
                return isLightSurface ? Color.FromArgb(220, 38, 38) : Color.FromArgb(239, 68, 68);
            }
            Color fc;
            if (!String.IsNullOrWhiteSpace(el.Fill) && !IsSemanticToken(el.Fill) && TryParseHex(el.Fill, out fc)) return fc;
            if (!String.IsNullOrWhiteSpace(el.Color) && !IsSemanticToken(el.Color) && TryParseHex(el.Color, out fc)) return fc;
            return isLightSurface ? Color.FromArgb(51, 65, 85) : Color.FromArgb(203, 213, 225);
        }

        static Color ResolveColor(string raw, PreviewDeviceData dev, List<SkinColorStopDto> stops, Color fallback) {
            if (dev != null && stops != null && stops.Count > 0 && dev.Percent.HasValue) {
                int pct = Math.Max(0, Math.Min(100, dev.Percent.Value));
                Color? matched = null;
                int bestAt = Int32.MaxValue;
                for (int i = 0; i < stops.Count; i++) {
                    var st = stops[i];
                    Color sc;
                    if (st != null && pct <= st.At && st.At < bestAt && TryParseHex(st.Color, out sc)) {
                        bestAt = st.At;
                        matched = sc;
                    }
                }
                if (matched.HasValue) return matched.Value;
            }
            if (String.IsNullOrWhiteSpace(raw)) return fallback;
            string s = raw.Trim();
            if (IsSemanticToken(s)) {
                string tok = s.ToLowerInvariant();
                if (tok == "charging") return Color.FromArgb(56, 189, 248);
                if (tok == "low") return Color.FromArgb(239, 68, 68);
                if (dev == null) return fallback;
                if (tok == "auto" && dev.Charging) return Color.FromArgb(56, 189, 248);
                if (!dev.Online || !dev.Percent.HasValue) return Color.FromArgb(200, 148, 163, 184);
                if (dev.Low || dev.Percent.Value <= 15) return Color.FromArgb(239, 68, 68);
                if (dev.Percent.Value <= 35) return Color.FromArgb(245, 158, 11);
                return Color.FromArgb(34, 197, 94);
            }
            Color parsed;
            return TryParseHex(s, out parsed) ? parsed : fallback;
        }

        static bool TryParseHex(string raw, out Color color) {
            color = Color.Transparent;
            if (String.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (String.Equals(s, "transparent", StringComparison.OrdinalIgnoreCase)) {
                color = Color.Transparent;
                return true;
            }
            if (s[0] != '#') return false;
            string hex = s.Substring(1);
            int r, g, b, a;
            if (hex.Length == 6 && TryHexByte(hex, 0, out r) && TryHexByte(hex, 2, out g) && TryHexByte(hex, 4, out b)) {
                color = Color.FromArgb(255, r, g, b);
                return true;
            }
            if (hex.Length == 8 && TryHexByte(hex, 0, out r) && TryHexByte(hex, 2, out g) && TryHexByte(hex, 4, out b) && TryHexByte(hex, 6, out a)) {
                color = Color.FromArgb(a, r, g, b);
                return true;
            }
            return false;
        }

        static bool TryHexByte(string hex, int offset, out int value) {
            return Int32.TryParse(hex.Substring(offset, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        static void FillPathSolidOrGradient(Graphics g, GraphicsPath path, RectangleF bounds, Color startCol, Color? endCol, float angle) {
            if (endCol.HasValue && endCol.Value != startCol && bounds.Width > 1.5f && bounds.Height > 1.5f) {
                using (var lgb = new LinearGradientBrush(bounds, startCol, endCol.Value, Single.IsNaN(angle) ? 0f : angle)) {
                    g.FillPath(lgb, path);
                }
            } else {
                using (var br = new SolidBrush(startCol)) g.FillPath(br, path);
            }
        }

        static Color ScaleAlpha(Color c, float factor) {
            int a = Math.Max(0, Math.Min(255, (int)Math.Round(c.A * Math.Max(0f, Math.Min(1f, factor)))));
            return Color.FromArgb(a, c.R, c.G, c.B);
        }

        static bool ContainsCjk(string text) {
            if (String.IsNullOrEmpty(text)) return false;
            for (int i = 0; i < text.Length; i++) {
                if (text[i] >= 0x2E80 && text[i] <= 0x9FFF) return true;
            }
            return false;
        }

        static Font CreateFontSafe(string family, float px, bool bold) {
            FontStyle style = bold ? FontStyle.Bold : FontStyle.Regular;
            try {
                return new Font(family, px, style, GraphicsUnit.Pixel);
            } catch (ArgumentException) {
                try {
                    return new Font("Microsoft YaHei UI", px, FontStyle.Regular, GraphicsUnit.Pixel);
                } catch (ArgumentException) {
                    return new Font("Segoe UI", px, FontStyle.Regular, GraphicsUnit.Pixel);
                }
            }
        }
    }
}
