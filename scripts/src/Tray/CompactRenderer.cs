using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    internal sealed class DrawnLabel {
        internal string Text,Family;
        internal RectangleF LogicalRect,DeviceRect;
        internal float FontSize;
        internal bool Bold;
        internal StringAlignment Alignment;
    }
    // Retain only local, transparent text rasters, never card/frame pixels. Replaying
    // the first raster removes the repeated native DrawString path observed changing
    // glyph coverage with identical inputs; it does not identify a Windows cause.
    internal static class LabelRasterCache {
        internal const int Capacity=256;
        internal const long ByteLimit=8*1024*1024,EntryByteLimit=1024*1024;
        sealed class Entry {
            internal string Key;
            internal Bitmap Image;
            internal long Bytes;
        }
        static readonly object gate=new object();
        static readonly Dictionary<string,LinkedListNode<Entry>> entries=new Dictionary<string,LinkedListNode<Entry>>();
        static readonly LinkedList<Entry> recent=new LinkedList<Entry>();
        static long bytes;
        static LabelRasterCache(){AppDomain.CurrentDomain.ProcessExit+=delegate{Clear();};AppDomain.CurrentDomain.DomainUnload+=delegate{Clear();};}
        internal static int Count {get{lock(gate)return entries.Count;}}
        internal static long Bytes {get{lock(gate)return bytes;}}
        internal static void Clear(){lock(gate){foreach(var item in recent)item.Image.Dispose();recent.Clear();entries.Clear();bytes=0;}}
        static string Number(float n){return n.ToString("R",CultureInfo.InvariantCulture);}
        internal static bool Paint(string stage,Graphics g,string text,RectangleF rect,Font font,Color color,StringFormat format){
            // These are the production panel's axis-aligned pixel contexts. Keep the
            // original native path for transforms/compositors whose bitmap replay
            // semantics differ (notably ClearType and SourceCopy).
            if(String.IsNullOrEmpty(text))return true;
            if(g==null||font==null||format==null)return false;
            if(Single.IsNaN(rect.X)||Single.IsInfinity(rect.X)||Single.IsNaN(rect.Y)||Single.IsInfinity(rect.Y)||
                Single.IsNaN(rect.Width)||Single.IsInfinity(rect.Width)||Single.IsNaN(rect.Height)||Single.IsInfinity(rect.Height)||
                rect.Width<=0||rect.Height<=0||text.Length>4096||font.Unit!=GraphicsUnit.Pixel||
                g.PageScale!=1||(g.PageUnit!=GraphicsUnit.Display&&g.PageUnit!=GraphicsUnit.Pixel)||
                g.CompositingMode!=CompositingMode.SourceOver||g.CompositingQuality!=CompositingQuality.Default||
                g.TextRenderingHint==TextRenderingHint.ClearTypeGridFit)return false;
            using(var matrix=g.Transform){
                var m=matrix.Elements;float sx=m[0],sy=m[3];
                if(Single.IsNaN(sx)||Single.IsInfinity(sx)||Single.IsNaN(sy)||Single.IsInfinity(sy)||
                    Single.IsNaN(m[4])||Single.IsInfinity(m[4])||Single.IsNaN(m[5])||Single.IsInfinity(m[5])||
                    m[1]!=0||m[2]!=0||sx<=0||sy<=0)return false;
                double x=(double)rect.X*sx+m[4],y=(double)rect.Y*sy+m[5];
                double w=Math.Ceiling((double)rect.Width*sx)+9,h=Math.Ceiling((double)rect.Height*sy)+9;
                if(Double.IsNaN(x)||Double.IsNaN(y)||Double.IsInfinity(x)||Double.IsInfinity(y)||
                    Double.IsNaN(w)||Double.IsNaN(h)||Double.IsInfinity(w)||Double.IsInfinity(h)||
                    x<Int32.MinValue+8.0||y<Int32.MinValue+8.0||x>Int32.MaxValue-8.0||y>Int32.MaxValue-8.0||
                    w<1||h<1||w>Int32.MaxValue||h>Int32.MaxValue||w*h*4>EntryByteLimit)return false;
                int left=(int)Math.Floor(x)-4,top=(int)Math.Floor(y)-4,width=(int)w,height=(int)h;
                // Include all variable font/format/raster inputs. Integral origins
                // and clip are included too; replay still uses the CURRENT clip.
                byte[] clip;using(var region=g.Clip)clip=region.GetRegionData().Data;
                if(clip.Length>4096)return false;
                float firstTab;var tabs=format.GetTabStops(out firstTab);
                // Font owns this FontFamily wrapper; disposing the property here
                // would invalidate font.Name and the diagnostic observer.
                string family=font.FontFamily.Name;
                string key=String.Join("|",new[]{font.Name,family,Number(font.Size),font.Style.ToString(),font.Unit.ToString(),font.GdiCharSet.ToString(),font.GdiVerticalFont.ToString(),
                    Number(rect.X),Number(rect.Y),Number(rect.Width),Number(rect.Height),String.Join(",",Array.ConvertAll(m,Number)),Number((float)(x-Math.Floor(x))),Number((float)(y-Math.Floor(y))),
                    Number(g.DpiX),Number(g.DpiY),g.PageUnit.ToString(),Number(g.PageScale),g.RenderingOrigin.ToString(),g.TextRenderingHint.ToString(),g.TextContrast.ToString(),g.PixelOffsetMode.ToString(),g.SmoothingMode.ToString(),g.CompositingMode.ToString(),g.CompositingQuality.ToString(),g.InterpolationMode.ToString(),
                    format.Alignment.ToString(),format.LineAlignment.ToString(),format.Trimming.ToString(),format.FormatFlags.ToString(),format.DigitSubstitutionLanguage.ToString(),format.DigitSubstitutionMethod.ToString(),format.HotkeyPrefix.ToString(),Number(firstTab),String.Join(",",Array.ConvertAll(tabs,Number)),
                    color.ToArgb().ToString("X8"),VisualDesign.HighContrast.ToString(),CultureInfo.CurrentCulture.Name,CultureInfo.CurrentUICulture.Name,Convert.ToBase64String(clip),text});
                long cost=(long)width*height*4+key.Length*2L+128;
                if(cost>EntryByteLimit)return false;
                lock(gate){
                    LinkedListNode<Entry> node;
                    if(entries.TryGetValue(key,out node)){recent.Remove(node);recent.AddFirst(node);}
                    else{
                        var image=new Bitmap(width,height,PixelFormat.Format32bppPArgb);
                        try{
                            image.SetResolution(g.DpiX,g.DpiY);
                            using(var drawing=Graphics.FromImage(image))using(var transform=new Matrix(sx,0,0,sy,m[4]-left,m[5]-top))using(var brush=new SolidBrush(color)){
                                drawing.PageUnit=g.PageUnit;drawing.PageScale=g.PageScale;drawing.RenderingOrigin=g.RenderingOrigin;
                                drawing.TextRenderingHint=g.TextRenderingHint;drawing.TextContrast=g.TextContrast;drawing.PixelOffsetMode=g.PixelOffsetMode;
                                drawing.SmoothingMode=g.SmoothingMode;drawing.CompositingMode=g.CompositingMode;drawing.CompositingQuality=g.CompositingQuality;drawing.InterpolationMode=g.InterpolationMode;drawing.Transform=transform;
                                if(CompactRenderer.TextRasterObserver!=null)CompactRenderer.TextRasterObserver(stage,drawing,text,rect,font,color,format);
                                drawing.DrawString(text,font,brush,rect,format);
                            }
                            while(entries.Count>=Capacity||bytes+cost>ByteLimit){var oldest=recent.Last;recent.RemoveLast();entries.Remove(oldest.Value.Key);bytes-=oldest.Value.Bytes;oldest.Value.Image.Dispose();}
                            node=recent.AddFirst(new Entry {Key=key,Image=image,Bytes=cost});entries.Add(key,node);bytes+=cost;
                        }catch{image.Dispose();throw;}
                    }
                    var state=g.Save();try{
                        // ResetTransform leaves GDI+'s device clip in force. An
                        // integer, unscaled blit does not resample the glyphs.
                        g.ResetTransform();g.PixelOffsetMode=PixelOffsetMode.Default;g.DrawImageUnscaled(node.Value.Image,left,top);
                    }finally{g.Restore(state);}
                }
                return true;
            }
        }
    }
    internal struct ClearTypePatchKey : IEquatable<ClearTypePatchKey> {
        internal string Family;
        internal float ScaledPx;
        internal bool Bold;
        internal string Text;
        internal int ColorArgb;
        internal int BackColorArgb;
        internal TextFormatFlags Flags;
        internal int Width;
        internal int Height;
        internal int LocalX;
        internal int LocalY;
        internal int LocalWidth;
        internal int LocalHeight;
        internal bool HighContrast;
        internal bool FontSmoothingEnabled;
        internal int FontSmoothingType;
        internal int FontSmoothingContrast;
        public bool Equals(ClearTypePatchKey other) {
            return ScaledPx.Equals(other.ScaledPx)
                && Bold == other.Bold
                && ColorArgb == other.ColorArgb
                && BackColorArgb == other.BackColorArgb
                && Flags == other.Flags
                && Width == other.Width
                && Height == other.Height
                && LocalX == other.LocalX
                && LocalY == other.LocalY
                && LocalWidth == other.LocalWidth
                && LocalHeight == other.LocalHeight
                && HighContrast == other.HighContrast
                && FontSmoothingEnabled == other.FontSmoothingEnabled
                && FontSmoothingType == other.FontSmoothingType
                && FontSmoothingContrast == other.FontSmoothingContrast
                && String.Equals(Family, other.Family, StringComparison.Ordinal)
                && String.Equals(Text, other.Text, StringComparison.Ordinal);
        }
        public override bool Equals(object obj) {
            return obj is ClearTypePatchKey && Equals((ClearTypePatchKey)obj);
        }
        public override int GetHashCode() {
            unchecked {
                int h = 17;
                h = h * 31 + (Family != null ? StringComparer.Ordinal.GetHashCode(Family) : 0);
                h = h * 31 + ScaledPx.GetHashCode();
                h = h * 31 + (Bold ? 1 : 0);
                h = h * 31 + (Text != null ? StringComparer.Ordinal.GetHashCode(Text) : 0);
                h = h * 31 + ColorArgb;
                h = h * 31 + BackColorArgb;
                h = h * 31 + (int)Flags;
                h = h * 31 + Width;
                h = h * 31 + Height;
                h = h * 31 + LocalX;
                h = h * 31 + LocalY;
                h = h * 31 + LocalWidth;
                h = h * 31 + LocalHeight;
                h = h * 31 + (HighContrast ? 1 : 0);
                h = h * 31 + (FontSmoothingEnabled ? 1 : 0);
                h = h * 31 + FontSmoothingType;
                h = h * 31 + FontSmoothingContrast;
                return h;
            }
        }
    }
    internal static class ClearTypePatchCache {
        internal const int Capacity = 256;
        internal const long ByteLimit = 8L * 1024L * 1024L;
        internal const long EntryByteLimit = 1024L * 1024L;
        sealed class Entry : IDisposable {
            internal ClearTypePatchKey Key;
            internal Bitmap OpaqueBitmap;
            internal long Bytes;
            internal bool MaskBuilt;
            internal int[] GlyphIndices;
            internal Bitmap MaskedBitmap;
            public void Dispose() {
                if (OpaqueBitmap != null) { OpaqueBitmap.Dispose(); OpaqueBitmap = null; }
                if (MaskedBitmap != null) { MaskedBitmap.Dispose(); MaskedBitmap = null; }
            }
        }
        static readonly object gate = new object();
        static readonly Dictionary<ClearTypePatchKey, LinkedListNode<Entry>> entries = new Dictionary<ClearTypePatchKey, LinkedListNode<Entry>>();
        static readonly LinkedList<Entry> recent = new LinkedList<Entry>();
        static long bytes;
        [ThreadStatic] static byte[] row24Buf;
        [ThreadStatic] static int[] row32Buf;
        [ThreadStatic] static int[] maskWorkBuf;
        [ThreadStatic] static List<int> glyphIndexWork;
        static ClearTypePatchCache() {
            AppDomain.CurrentDomain.ProcessExit += delegate { Clear(); };
            AppDomain.CurrentDomain.DomainUnload += delegate { Clear(); };
        }
        internal static int Count { get { lock (gate) { return entries.Count; } } }
        internal static long Bytes { get { lock (gate) { return bytes; } } }
        internal static void Clear() {
            lock (gate) {
                foreach (var item in recent) item.Dispose();
                recent.Clear();
                entries.Clear();
                bytes = 0;
            }
        }
        static void EvictLocked(LinkedListNode<Entry> keep) {
            while (entries.Count > Capacity || bytes > ByteLimit) {
                var oldest = recent.Last;
                if (oldest == null) break;
                if (oldest == keep) {
                    oldest = oldest.Previous;
                    if (oldest == null) break;
                }
                recent.Remove(oldest);
                entries.Remove(oldest.Value.Key);
                bytes -= oldest.Value.Bytes;
                oldest.Value.Dispose();
            }
        }
        static LinkedListNode<Entry> GetOrCreateNodeLocked(ref ClearTypePatchKey key, float dpiX, float dpiY, Color color, Color backColor, Func<Font> fontProvider, out bool oversize) {
            oversize = false;
            LinkedListNode<Entry> node;
            if (entries.TryGetValue(key, out node)) {
                recent.Remove(node);
                recent.AddFirst(node);
                return node;
            }
            long pixelCost = (long)key.Width * key.Height * 4L;
            long textCost = key.Text != null ? key.Text.Length * 2L : 0L;
            long cost = pixelCost + textCost + 128L;
            if (pixelCost <= 0L || cost > EntryByteLimit) {
                oversize = true;
                return null;
            }
            Bitmap opaque = null;
            try {
                opaque = new Bitmap(key.Width, key.Height, PixelFormat.Format32bppPArgb);
                opaque.SetResolution(dpiX, dpiY);
                using (var patch = new Bitmap(key.Width, key.Height, PixelFormat.Format24bppRgb)) {
                    patch.SetResolution(dpiX, dpiY);
                    using (var patchG = Graphics.FromImage(patch)) {
                        patchG.Clear(backColor);
                        var localRect = new Rectangle(key.LocalX, key.LocalY, key.LocalWidth, key.LocalHeight);
                        var font = fontProvider();
                        TextRenderer.DrawText(patchG, key.Text, font, localRect, color, backColor, key.Flags);
                    }
                    int w = key.Width;
                    int h = key.Height;
                    int need24 = w * 3;
                    byte[] r24 = row24Buf;
                    if (r24 == null || r24.Length < need24) { r24 = new byte[need24]; row24Buf = r24; }
                    int[] r32 = row32Buf;
                    if (r32 == null || r32.Length < w) { r32 = new int[w]; row32Buf = r32; }
                    var bounds = new Rectangle(0, 0, w, h);
                    var pData = patch.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                    try {
                        var oData = opaque.LockBits(bounds, ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                        try {
                            for (int y = 0; y < h; y++) {
                                Marshal.Copy(IntPtr.Add(pData.Scan0, y * pData.Stride), r24, 0, need24);
                                for (int x = 0, p = 0; x < w; x++, p += 3) {
                                    r32[x] = unchecked((int)0xFF000000) | (r24[p + 2] << 16) | (r24[p + 1] << 8) | r24[p];
                                }
                                Marshal.Copy(r32, 0, IntPtr.Add(oData.Scan0, y * oData.Stride), w);
                            }
                        } finally {
                            opaque.UnlockBits(oData);
                        }
                    } finally {
                        patch.UnlockBits(pData);
                    }
                }
                while (entries.Count >= Capacity || bytes + cost > ByteLimit) {
                    var oldest = recent.Last;
                    if (oldest == null) break;
                    recent.Remove(oldest);
                    entries.Remove(oldest.Value.Key);
                    bytes -= oldest.Value.Bytes;
                    oldest.Value.Dispose();
                }
                var entry = new Entry { Key = key, OpaqueBitmap = opaque, Bytes = cost };
                opaque = null;
                node = recent.AddFirst(entry);
                entries[key] = node;
                bytes += cost;
                return node;
            } finally {
                if (opaque != null) opaque.Dispose();
            }
        }
        static void EnsureMaskLocked(LinkedListNode<Entry> node, float dpiX, float dpiY) {
            var entry = node.Value;
            if (entry.MaskBuilt) return;
            int w = entry.Key.Width;
            int h = entry.Key.Height;
            int total = w * h;
            int backArgb = entry.Key.BackColorArgb;
            int[] work = maskWorkBuf;
            if (work == null || work.Length < total) { work = new int[total]; maskWorkBuf = work; }
            var indices = glyphIndexWork;
            if (indices == null) { indices = new List<int>(Math.Min(1024, total)); glyphIndexWork = indices; }
            indices.Clear();
            var oData = entry.OpaqueBitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try {
                for (int y = 0; y < h; y++) {
                    int rowOff = y * w;
                    Marshal.Copy(IntPtr.Add(oData.Scan0, y * oData.Stride), work, rowOff, w);
                    for (int x = 0; x < w; x++) {
                        int idx = rowOff + x;
                        if (work[idx] != backArgb) indices.Add(idx);
                    }
                }
            } finally {
                entry.OpaqueBitmap.UnlockBits(oData);
            }
            if (indices.Count == 0) {
                entry.GlyphIndices = new int[0];
                entry.MaskBuilt = true;
                return;
            }
            Bitmap masked = null;
            try {
                masked = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                masked.SetResolution(dpiX, dpiY);
                var mData = masked.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                try {
                    // Build sparse premultiplied glyph mask: clear non-glyph pixels to 0 and keep exact glyph ARGB.
                    int[] zeroRow = row32Buf;
                    if (zeroRow == null || zeroRow.Length < w) { zeroRow = new int[w]; row32Buf = zeroRow; }
                    Array.Clear(zeroRow, 0, w);
                    for (int y = 0; y < h; y++) {
                        Marshal.Copy(zeroRow, 0, IntPtr.Add(mData.Scan0, y * mData.Stride), w);
                    }
                    int stride = mData.Stride;
                    IntPtr scan0 = mData.Scan0;
                    for (int i = 0; i < indices.Count; i++) {
                        int idx = indices[i];
                        int y = idx / w;
                        int x = idx - y * w;
                        Marshal.WriteInt32(scan0, y * stride + x * 4, work[idx]);
                    }
                } finally {
                    masked.UnlockBits(mData);
                }
                entry.GlyphIndices = indices.ToArray();
                entry.MaskedBitmap = masked;
                masked = null;
                long extraCost = (long)total * 4L + (long)entry.GlyphIndices.Length * 4L;
                entry.Bytes += extraCost;
                bytes += extraCost;
                entry.MaskBuilt = true;
                EvictLocked(node);
            } finally {
                if (masked != null) masked.Dispose();
            }
        }
        static void BlitPixelAligned(Graphics g, Bitmap bmp, Rectangle clipRect) {
            var saved = g.Save();
            try {
                g.ResetTransform();
                g.PageUnit = GraphicsUnit.Pixel;
                g.PageScale = 1f;
                g.PixelOffsetMode = PixelOffsetMode.Default;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.DrawImage(bmp, clipRect, 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel);
            } finally {
                g.Restore(saved);
            }
        }
        internal static bool TryBlitUniform(Graphics g, Rectangle clipRect, ref ClearTypePatchKey key, Color color, Color backColor, Func<Font> fontProvider) {
            bool oversize;
            lock (gate) {
                var node = GetOrCreateNodeLocked(ref key, g.DpiX, g.DpiY, color, backColor, fontProvider, out oversize);
                if (oversize || node == null) return false;
                BlitPixelAligned(g, node.Value.OpaqueBitmap, clipRect);
                return true;
            }
        }
        internal static bool TryBlitMasked(Graphics g, Rectangle clipRect, ref ClearTypePatchKey key, Color color, Color backColor, int[] origBuf, int totalPixels, Func<Font> fontProvider, out bool hitNonBg) {
            hitNonBg = false;
            bool oversize;
            lock (gate) {
                var node = GetOrCreateNodeLocked(ref key, g.DpiX, g.DpiY, color, backColor, fontProvider, out oversize);
                if (oversize || node == null) return false;
                EnsureMaskLocked(node, g.DpiX, g.DpiY);
                var entry = node.Value;
                var glyphIdx = entry.GlyphIndices;
                if (glyphIdx == null || glyphIdx.Length == 0) return true;
                int backArgb = key.BackColorArgb;
                for (int i = 0; i < glyphIdx.Length; i++) {
                    int idx = glyphIdx[i];
                    if (idx < 0 || idx >= totalPixels || origBuf[idx] != backArgb) {
                        hitNonBg = true;
                        return false;
                    }
                }
                BlitPixelAligned(g, entry.MaskedBitmap, clipRect);
                return true;
            }
        }
    }
    public static class CompactRenderer {
        internal static Action<RectangleF> InteractionOutlineObserver=null;
        internal static Action<DrawnLabel> LabelObserver=null;
        internal static Action<string,RectangleF> SymbolObserver=null;
        // Optional offline diagnostics; observe the actual font/format and effective Graphics immediately before DrawString.
        internal static Action<string,Graphics,string,RectangleF,Font,Color,StringFormat> TextRasterObserver=null;
        [ThreadStatic] static Bitmap activeClearTypeTarget;
        [ThreadStatic] static Graphics activeClearTypeGraphics;
        [ThreadStatic] static Graphics activeControlTextGraphics;
        [ThreadStatic] static int offscreenAlphaDepth;
        [ThreadStatic] static int[] clearTypeRowBuf;
        [ThreadStatic] static int[] clearTypeOrigBuf;
        static readonly object clearTypeFontGate=new object();
        static readonly Dictionary<string,Font> clearTypeFonts=new Dictionary<string,Font>();
        struct TabularMetricsKey : IEquatable<TabularMetricsKey> {
            internal float FontSize;
            internal bool Bold;
            internal float Sx;
            internal float Sy;
            internal TextRenderingHint Hint;
            internal float DpiX;
            public bool Equals(TabularMetricsKey other) {
                return FontSize.Equals(other.FontSize)&&Bold==other.Bold&&Sx.Equals(other.Sx)&&Sy.Equals(other.Sy)&&Hint==other.Hint&&DpiX.Equals(other.DpiX);
            }
            public override bool Equals(object obj){return obj is TabularMetricsKey&&Equals((TabularMetricsKey)obj);}
            public override int GetHashCode(){
                unchecked{
                    int h=17;
                    h=h*31+FontSize.GetHashCode();
                    h=h*31+(Bold?1:0);
                    h=h*31+Sx.GetHashCode();
                    h=h*31+Sy.GetHashCode();
                    h=h*31+(int)Hint;
                    h=h*31+DpiX.GetHashCode();
                    return h;
                }
            }
        }
        sealed class TabularMetrics {
            internal float DigitSlot;
            internal float PercentWidth;
            internal float ApproxWidth;
            internal float DotWidth;
            internal float MinusWidth;
            internal float PlusWidth;
        }
        static readonly Dictionary<TabularMetricsKey,TabularMetrics> tabularMetricsCache=new Dictionary<TabularMetricsKey,TabularMetrics>();
        static StringFormat tabularFormat;
        static StringFormat pillFormat;
        static StringFormat TabularFormatLocked() {
            if(tabularFormat==null)tabularFormat=new StringFormat(StringFormat.GenericTypographic){Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center,FormatFlags=StringFormatFlags.NoWrap|StringFormatFlags.MeasureTrailingSpaces};
            return tabularFormat;
        }
        static StringFormat PillFormatLocked() {
            if(pillFormat==null)pillFormat=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center,FormatFlags=StringFormatFlags.NoWrap};
            return pillFormat;
        }
        static TabularMetrics GetTabularMetricsLocked(Graphics g,Font font,StringFormat fmt,float fontSize,bool bold) {
            float sx=1f,sy=1f;
            using(var matrix=g.Transform){var m=matrix.Elements;sx=m[0];sy=m[3];}
            var key=new TabularMetricsKey{FontSize=fontSize,Bold=bold,Sx=sx,Sy=sy,Hint=g.TextRenderingHint,DpiX=g.DpiX};
            TabularMetrics cached;
            if(tabularMetricsCache.TryGetValue(key,out cached))return cached;
            float digitSlot=0f;
            for(char d='0';d<='9';d++){
                float w=g.MeasureString(d.ToString(),font,PointF.Empty,fmt).Width;
                if(w>digitSlot)digitSlot=w;
            }
            digitSlot=(float)Math.Ceiling(digitSlot*10f)/10f;
            var metrics=new TabularMetrics{
                DigitSlot=digitSlot,
                PercentWidth=g.MeasureString("%",font,PointF.Empty,fmt).Width,
                ApproxWidth=g.MeasureString("≈",font,PointF.Empty,fmt).Width,
                DotWidth=g.MeasureString(".",font,PointF.Empty,fmt).Width,
                MinusWidth=g.MeasureString("-",font,PointF.Empty,fmt).Width,
                PlusWidth=g.MeasureString("+",font,PointF.Empty,fmt).Width
            };
            if(tabularMetricsCache.Count>=64)tabularMetricsCache.Clear();
            tabularMetricsCache[key]=metrics;
            return metrics;
        }
        static CompactRenderer() {
            AppDomain.CurrentDomain.ProcessExit+=delegate{ClearTypeFontCacheClear();};
            AppDomain.CurrentDomain.DomainUnload+=delegate{ClearTypeFontCacheClear();};
        }
        static void ClearTypeFontCacheClear() {
            lock(clearTypeFontGate) {
                foreach(var kv in clearTypeFonts)kv.Value.Dispose();
                clearTypeFonts.Clear();
                tabularMetricsCache.Clear();
                if(tabularFormat!=null){tabularFormat.Dispose();tabularFormat=null;}
                if(pillFormat!=null){pillFormat.Dispose();pillFormat=null;}
            }
        }
        static bool IsFinite(float v){return !Single.IsNaN(v)&&!Single.IsInfinity(v);}
        static bool IsFinitePositive(float v){return !Single.IsNaN(v)&&!Single.IsInfinity(v)&&v>0f;}
        static Font GetClearTypeFontLocked(string family,float scaledPx,bool bold) {
            float safePx=IsFinitePositive(scaledPx)?Math.Min(256f,Math.Max(1f,scaledPx)):12f;
            string safeFamily=String.IsNullOrEmpty(family)?"Segoe UI":family;
            string key=safeFamily+"|"+safePx.ToString("R",CultureInfo.InvariantCulture)+"|"+(bold?"B":"R");
            Font cached;
            if(clearTypeFonts.TryGetValue(key,out cached))return cached;
            if(clearTypeFonts.Count>=96) {
                foreach(var kv in clearTypeFonts)kv.Value.Dispose();
                clearTypeFonts.Clear();
            }
            var created=new Font(safeFamily,safePx,bold?FontStyle.Bold:FontStyle.Regular,GraphicsUnit.Pixel);
            clearTypeFonts[key]=created;
            return created;
        }
        sealed class ControlTextScope:IDisposable {
            readonly Graphics previous;
            bool disposed;
            internal ControlTextScope(Graphics g) { previous=activeControlTextGraphics; activeControlTextGraphics=g; }
            public void Dispose() { if(disposed)return; disposed=true; activeControlTextGraphics=previous; }
        }
        sealed class OffscreenAlphaScope:IDisposable {
            bool disposed;
            internal OffscreenAlphaScope() { offscreenAlphaDepth++; }
            public void Dispose() { if(disposed)return; disposed=true; if(offscreenAlphaDepth>0)offscreenAlphaDepth--; }
        }
        internal static IDisposable BeginControlTextSurface(Graphics graphics) {
            return new ControlTextScope(graphics);
        }
        internal static IDisposable BeginOffscreenAlphaText() {
            return new OffscreenAlphaScope();
        }
        static bool TryPaintControlNativeClearType(Graphics g,string text,string family,RectangleF rect,float fontSize,bool bold,Color color,StringAlignment align,StringTrimming trimming,bool wrap) {
            if(g==null||activeClearTypeTarget!=null||offscreenAlphaDepth>0)return false;
            if(activeControlTextGraphics==null||!ReferenceEquals(g,activeControlTextGraphics))return false;
            if(TextRasterObserver!=null)return false;
            if(String.IsNullOrEmpty(text)||text.Length>4096||!IsFinitePositive(fontSize)||fontSize>28f||color.A!=255)return false;
            if(!IsFinite(rect.X)||!IsFinite(rect.Y)||!IsFinitePositive(rect.Width)||!IsFinitePositive(rect.Height))return false;
            if(wrap&&(align!=StringAlignment.Near||(trimming!=StringTrimming.None&&trimming!=StringTrimming.EllipsisWord&&trimming!=StringTrimming.EllipsisCharacter)))return false;
            if(!wrap&&trimming!=StringTrimming.EllipsisCharacter&&trimming!=StringTrimming.None)return false;
            if(g.PageScale!=1f||(g.PageUnit!=GraphicsUnit.Display&&g.PageUnit!=GraphicsUnit.Pixel))return false;
            if(g.IsClipEmpty)return true;
            float sx,sy,tx,ty;
            using(var matrix=g.Transform){
                var m=matrix.Elements;
                sx=m[0];sy=m[3];tx=m[4];ty=m[5];
                if(!IsFinitePositive(sx)||!IsFinitePositive(sy)||!IsFinite(tx)||!IsFinite(ty)||m[1]!=0||m[2]!=0||Math.Abs(sx-sy)>0.01f)return false;
            }
            // .NET Framework WindowsGraphics 在 g.Transform 含非零平移（如 AutoScroll 局部脏区 BufferedGraphics 或按压缩放）时，
            // PreserveGraphicsClipping 会对裁剪区双重偏移导致文字截断/消失；此时回退至 GDI+ ClearTypeGridFit DrawString（#3760）。
            if(Math.Abs(tx)>0.01f||Math.Abs(ty)>0.01f)return false;
            int pxLeft=(int)Math.Round(rect.X*sx+tx,MidpointRounding.AwayFromZero);
            int pxTop=(int)Math.Round(rect.Y*sy+ty,MidpointRounding.AwayFromZero);
            int pxRight=(int)Math.Round(rect.Right*sx+tx,MidpointRounding.AwayFromZero);
            int pxBottom=(int)Math.Round(rect.Bottom*sy+ty,MidpointRounding.AwayFromZero);
            if(pxRight<=pxLeft||pxBottom<=pxTop)return true;
            var devRect=new Rectangle(pxLeft,pxTop,Math.Max(1,pxRight-pxLeft),Math.Max(1,pxBottom-pxTop));
            float scaledPx=(float)Math.Max(1,Math.Min(256,Math.Round(fontSize*sy,MidpointRounding.AwayFromZero)));
            var flags=TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding|TextFormatFlags.PreserveGraphicsClipping;
            if(wrap) {
                flags|=TextFormatFlags.WordBreak|TextFormatFlags.Left|TextFormatFlags.Top;
                if(trimming!=StringTrimming.None)flags|=TextFormatFlags.WordEllipsis;
            } else {
                flags|=TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter;
                if(trimming==StringTrimming.EllipsisCharacter)flags|=TextFormatFlags.EndEllipsis;
                if(align==StringAlignment.Far)flags|=TextFormatFlags.Right;
                else if(align==StringAlignment.Center)flags|=TextFormatFlags.HorizontalCenter;
                else flags|=TextFormatFlags.Left;
            }
            // TextRenderer.DrawText uses device coordinates for devRect when PreserveGraphicsTranslateTransform
            // is omitted, while PreserveGraphicsClipping evaluates g.Clip.GetHrgn(g) under g's active Transform
            // so scaled world-space clips (125%/150%/200% DPI, including inside nested g.Save() scopes) convert
            // accurately into device-pixel clipping regions.
            lock(clearTypeFontGate) {
                var font=GetClearTypeFontLocked(family,scaledPx,bold);
                TextRenderer.DrawText(g,text,font,devRect,color,flags);
            }
            return true;
        }
        sealed class ClearTypeScope:IDisposable {
            readonly Bitmap previousTarget;
            readonly Graphics previousGraphics;
            bool disposed;
            internal ClearTypeScope(Bitmap target,Graphics graphics) {
                previousTarget=activeClearTypeTarget;
                previousGraphics=activeClearTypeGraphics;
                activeClearTypeTarget=target;
                activeClearTypeGraphics=graphics;
            }
            public void Dispose() {
                if(disposed)return;
                disposed=true;
                activeClearTypeTarget=previousTarget;
                activeClearTypeGraphics=previousGraphics;
            }
        }
        internal static IDisposable BeginClearTypeSurface(Bitmap target,Graphics graphics) {
            return new ClearTypeScope(target,graphics);
        }
        internal static bool IsClearTypeActive(Graphics g) {
            return activeClearTypeTarget!=null&&ReferenceEquals(g,activeClearTypeGraphics);
        }
        internal static float MeasureSingleLineWidth(Graphics g,string text,float fontSize,bool bold) {
            if(g==null||String.IsNullOrEmpty(text)||!IsFinitePositive(fontSize))return 0f;
            fontSize=VisualDesign.SnapFontSize(fontSize);
            if(!IsFinitePositive(fontSize))return 0f;
            string family="Segoe UI";foreach(char c in text)if(c>=0x2e80&&c<=0x9fff){family="Microsoft YaHei UI";break;}
            if(IsClearTypeActive(g)&&fontSize<=16f) {
                float sy=1f;
                using(var matrix=g.Transform){var m=matrix.Elements;if(IsFinitePositive(m[3]))sy=m[3];}
                float scaledPx=(float)Math.Max(1,Math.Min(256,Math.Round(fontSize*sy,MidpointRounding.AwayFromZero)));
                Size sz;
                lock(clearTypeFontGate) {
                    var font=GetClearTypeFontLocked(family,scaledPx,bold);
                    sz=TextRenderer.MeasureText(text,font,new Size(int.MaxValue,int.MaxValue),TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding|TextFormatFlags.SingleLine);
                }
                return sz.Width/sy;
            }
            var ink=InteractionLayout.LabelBounds(g,text,new RectangleF(0,0,2000,40),fontSize,bold,StringAlignment.Near,StringTrimming.None);
            return ink.IsEmpty?0f:ink.Right;
        }
        static bool TryPaintClearType(Graphics g,string text,string family,RectangleF rect,float fontSize,bool bold,Color color,StringAlignment align,StringTrimming trimming,bool wrap) {
            var target=activeClearTypeTarget;
            if(g==null||target==null||!ReferenceEquals(g,activeClearTypeGraphics))return false;
            if(String.IsNullOrEmpty(text)||text.Length>4096||!IsFinitePositive(fontSize)||fontSize>16f||color.A!=255)return false;
            if(!IsFinite(rect.X)||!IsFinite(rect.Y)||!IsFinitePositive(rect.Width)||!IsFinitePositive(rect.Height))return false;
            if(target.PixelFormat!=PixelFormat.Format32bppPArgb)return false;
            if(wrap&&(align!=StringAlignment.Near||trimming!=StringTrimming.None))return false;
            if(!wrap&&trimming!=StringTrimming.EllipsisCharacter&&trimming!=StringTrimming.None)return false;
            if(g.CompositingMode!=CompositingMode.SourceOver||g.PageScale!=1f||(g.PageUnit!=GraphicsUnit.Display&&g.PageUnit!=GraphicsUnit.Pixel))return false;
            if(g.IsClipEmpty)return true;
            float sx,sy,tx,ty;
            using(var matrix=g.Transform){var m=matrix.Elements;sx=m[0];sy=m[3];tx=m[4];ty=m[5];if(!IsFinitePositive(sx)||!IsFinitePositive(sy)||!IsFinite(tx)||!IsFinite(ty)||m[1]!=0||m[2]!=0||Math.Abs(sx-sy)>0.01f)return false;}
            int pxLeft=(int)Math.Floor(rect.X*sx+tx);
            int pxTop=(int)Math.Floor(rect.Y*sy+ty);
            int pxRight=(int)Math.Ceiling(rect.Right*sx+tx);
            int pxBottom=(int)Math.Ceiling(rect.Bottom*sy+ty);
            if(pxRight<=pxLeft||pxBottom<=pxTop)return true;
            int cl=Math.Max(0,pxLeft),ct=Math.Max(0,pxTop),cr=Math.Min(target.Width,pxRight),cb=Math.Min(target.Height,pxBottom);
            var cbLogic=g.ClipBounds;
            if(!cbLogic.IsEmpty&&cbLogic.Width<1000000f&&cbLogic.Height<1000000f) {
                cl=Math.Max(cl,(int)Math.Floor(cbLogic.Left*sx+tx));
                ct=Math.Max(ct,(int)Math.Floor(cbLogic.Top*sy+ty));
                cr=Math.Min(cr,(int)Math.Ceiling(cbLogic.Right*sx+tx));
                cb=Math.Min(cb,(int)Math.Ceiling(cbLogic.Bottom*sy+ty));
            }
            if(cr<=cl||cb<=ct)return true;
            var clipRect=new Rectangle(cl,ct,cr-cl,cb-ct);
            if((long)clipRect.Width*clipRect.Height*4>1024*1024)return false;
            g.Flush(FlushIntention.Sync);
            int w=clipRect.Width,h=clipRect.Height;
            int totalPixels=w*h;
            int[] rowBuf=clearTypeRowBuf;
            if(w<=8192&&(rowBuf==null||rowBuf.Length<w)){rowBuf=new int[w];clearTypeRowBuf=rowBuf;}
            if(rowBuf==null||rowBuf.Length<w)return false;
            int[] origBuf=null;
            Color backColor=Color.Empty;
            int backArgb=0;
            bool allOpaque=true,uniform=true;
            int firstPx=0;
            var srcData=target.LockBits(clipRect,ImageLockMode.ReadOnly,PixelFormat.Format32bppPArgb);
            try {
                bool hasSample=false;
                for(int y=0;y<h&&allOpaque&&uniform;y++) {
                    Marshal.Copy(IntPtr.Add(srcData.Scan0,y*srcData.Stride),rowBuf,0,w);
                    if(!hasSample&&w>0) {
                        firstPx=rowBuf[0];
                        if((firstPx&unchecked((int)0xFF000000))!=unchecked((int)0xFF000000)){allOpaque=false;break;}
                        hasSample=true;
                    }
                    for(int x=0;x<w;x++) {
                        int px=rowBuf[x];
                        if(px==firstPx)continue;
                        if((px&unchecked((int)0xFF000000))!=unchecked((int)0xFF000000)){allOpaque=false;break;}
                        uniform=false;
                        break;
                    }
                }
                if(allOpaque&&hasSample) {
                    if(uniform) {
                        backArgb=firstPx;
                        backColor=Color.FromArgb(firstPx);
                    } else {
                        if(totalPixels>262144)return false;
                        origBuf=clearTypeOrigBuf;
                        if(origBuf==null||origBuf.Length<totalPixels){origBuf=new int[totalPixels];clearTypeOrigBuf=origBuf;}
                        int candRgb=0,candVotes=0;
                        for(int y=0;y<h&&allOpaque;y++) {
                            int rowOff=y*w;
                            Marshal.Copy(IntPtr.Add(srcData.Scan0,y*srcData.Stride),origBuf,rowOff,w);
                            for(int x=0;x<w;x++) {
                                int px=origBuf[rowOff+x];
                                if((px&unchecked((int)0xFF000000))!=unchecked((int)0xFF000000)){allOpaque=false;break;}
                                int rgb=px&0x00FFFFFF;
                                if(candVotes==0){candRgb=rgb;candVotes=1;}
                                else if(rgb==candRgb)candVotes++;
                                else candVotes--;
                            }
                        }
                        if(allOpaque&&candVotes>0) {
                            int domArgb=unchecked((int)0xFF000000)|candRgb;
                            int domCount=0;
                            for(int i=0;i<totalPixels;i++) {
                                if(origBuf[i]==domArgb)domCount++;
                            }
                            if(domCount*100>=totalPixels*55) {
                                backArgb=domArgb;
                                backColor=Color.FromArgb(domArgb);
                            }
                        }
                    }
                }
            } finally {target.UnlockBits(srcData);}
            if(!allOpaque||backColor.IsEmpty)return false;
            if(!uniform&&backArgb==color.ToArgb())return false;
            float scaledPx=(float)Math.Max(1,Math.Round(fontSize*sy,MidpointRounding.AwayFromZero));
            var flags=TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding;
            if(wrap) {
                flags|=TextFormatFlags.WordBreak|TextFormatFlags.Left|TextFormatFlags.Top;
            } else {
                flags|=TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter;
                if(trimming==StringTrimming.EllipsisCharacter)flags|=TextFormatFlags.EndEllipsis;
                if(align==StringAlignment.Far)flags|=TextFormatFlags.Right;
                else if(align==StringAlignment.Center)flags|=TextFormatFlags.HorizontalCenter;
                else flags|=TextFormatFlags.Left;
            }
            var patchKey=new ClearTypePatchKey {
                Family=family,
                ScaledPx=scaledPx,
                Bold=bold,
                Text=text,
                ColorArgb=color.ToArgb(),
                BackColorArgb=backArgb,
                Flags=flags,
                Width=w,
                Height=h,
                LocalX=pxLeft-clipRect.X,
                LocalY=pxTop-clipRect.Y,
                LocalWidth=pxRight-pxLeft,
                LocalHeight=pxBottom-pxTop,
                HighContrast=VisualDesign.HighContrast,
                FontSmoothingEnabled=SystemInformation.IsFontSmoothingEnabled,
                FontSmoothingType=SystemInformation.FontSmoothingType,
                FontSmoothingContrast=SystemInformation.FontSmoothingContrast
            };
            Func<Font> fontProvider=delegate { return GetClearTypeFontLocked(family,scaledPx,bold); };
            if(uniform) {
                lock(clearTypeFontGate) {
                    if(ClearTypePatchCache.TryBlitUniform(g,clipRect,ref patchKey,color,backColor,fontProvider))return true;
                }
            } else {
                bool hitNonBg;
                bool ok;
                lock(clearTypeFontGate) {
                    ok=ClearTypePatchCache.TryBlitMasked(g,clipRect,ref patchKey,color,backColor,origBuf,totalPixels,fontProvider,out hitNonBg);
                }
                if(ok)return true;
                if(hitNonBg)return false;
            }
            // Oversize fallback (exceeds ClearTypePatchCache.EntryByteLimit): render directly without caching.
            using(var patch=new Bitmap(w,h,PixelFormat.Format24bppRgb)) {
                patch.SetResolution(g.DpiX,g.DpiY);
                using(var patchG=Graphics.FromImage(patch)) {
                    patchG.Clear(backColor);
                    var localRect=new Rectangle(patchKey.LocalX,patchKey.LocalY,patchKey.LocalWidth,patchKey.LocalHeight);
                    lock(clearTypeFontGate) {
                        var font=GetClearTypeFontLocked(family,scaledPx,bold);
                        TextRenderer.DrawText(patchG,text,font,localRect,color,backColor,flags);
                    }
                }
                if(uniform) {
                    var saved=g.Save();
                    try {
                        g.ResetTransform();
                        g.PageUnit=GraphicsUnit.Pixel;
                        g.PageScale=1f;
                        g.PixelOffsetMode=PixelOffsetMode.Default;
                        g.InterpolationMode=InterpolationMode.NearestNeighbor;
                        g.DrawImage(patch,clipRect,0,0,patch.Width,patch.Height,GraphicsUnit.Pixel);
                    } finally {g.Restore(saved);}
                    return true;
                }
                return false;
            }
        }
        static Color Fg(bool dark){return PopupPages.Foreground(dark);}
        static Color Muted(bool dark){return PopupPages.Muted(dark);}
        static Color Track(bool dark){return PopupPages.Track(dark);}
        static Color Blue(bool dark){return PopupPages.Blue(dark);}
        public static void DrawSurface(Graphics g, RectangleF rect, bool dark, BatteryView battery = null) {
            var palette = ThemePalette.Current(dark);
            bool low = !VisualDesign.HighContrast && battery != null && ThemePalette.IsLow(battery, DeviceSettings.Current.WarningThreshold);
            ThemeSurfaceRenderer.DrawCard(g, rect, palette, layered: true, prominent: true,
                accent: low && palette.HasCardBorder ? (Color?)palette.WarningBorder : null,
                tint: low ? (Color?)ThemePalette.WarningOverlay(dark) : null);
        }
        internal static void DrawPanelCard(Graphics g,float top,float height,bool dark,BatteryView battery) {
            DrawPanelSurface(g,VisualDesign.PanelCardRect(top,height),dark,battery);
        }
        internal static RectangleF DrawPanelSurface(Graphics g, RectangleF rect, bool dark, BatteryView battery, Color? tint = null) {
            var palette = ThemePalette.Current(dark);
            // PanelCardSurface reserves two pixels below the old face. Reclaim the full
            // slot, then fit the theme's shadow (including Retro's third pixel) inside.
            rect.Height += 2f;
            if (!VisualDesign.HighContrast && battery != null && ThemePalette.IsLow(battery, DeviceSettings.Current.WarningThreshold))
                tint = ThemePalette.WarningOverlay(dark);
            return ThemeSurfaceRenderer.DrawCard(g, rect, palette, layered: true, prominent: rect.Height >= 60f, tint: tint);
        }
        static bool IsTabularCandidate(string text) {
            if(String.IsNullOrEmpty(text))return false;
            bool hasDigit=false;
            for(int i=0;i<text.Length;i++){
                char c=text[i];
                if(c>='0'&&c<='9'){hasDigit=true;continue;}
                if(c=='%'||c=='≈'||c=='.'||c=='-'||c=='+')continue;
                return false;
            }
            return hasDigit;
        }
        internal static void DrawTabularLabel(Graphics g,string text,RectangleF rect,float fontSize,bool bold,Color color,StringAlignment align,StringTrimming trimming=StringTrimming.None) {
            if(String.IsNullOrEmpty(text)||!IsTabularCandidate(text)||InteractionLayout.Measuring){
                DrawLabel(g,text,rect,fontSize,bold,color,align,trimming);
                return;
            }
            rect=VisualDesign.SnapTextRect(rect);fontSize=VisualDesign.SnapFontSize(fontSize);
            if(LabelObserver!=null) {
                float sx,sy,tx,ty;using(var matrix=g.Transform){var m=matrix.Elements;sx=m[0];sy=m[3];tx=m[4];ty=m[5];}
                LabelObserver(new DrawnLabel {Text=text,Family="Segoe UI",LogicalRect=rect,DeviceRect=new RectangleF(rect.X*sx+tx,rect.Y*sy+ty,rect.Width*sx,rect.Height*sy),FontSize=fontSize,Bold=bold,Alignment=align});
            }
            var previousOffset=g.PixelOffsetMode;var previousHint=g.TextRenderingHint;int previousContrast=g.TextContrast;
            g.PixelOffsetMode=PixelOffsetMode.Default;
            if(previousHint==TextRenderingHint.SystemDefault)g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
            try {
                var widths=new float[text.Length];
                float totalW=0f;
                lock(clearTypeFontGate) {
                    var font=GetClearTypeFontLocked("Segoe UI",fontSize,bold);
                    var fmt=TabularFormatLocked();
                    var metrics=GetTabularMetricsLocked(g,font,fmt,fontSize,bold);
                    for(int i=0;i<text.Length;i++){
                        char c=text[i];
                        float w;
                        if(c>='0'&&c<='9')w=metrics.DigitSlot;
                        else if(c=='%')w=metrics.PercentWidth;
                        else if(c=='≈')w=metrics.ApproxWidth;
                        else if(c=='.')w=metrics.DotWidth;
                        else if(c=='-')w=metrics.MinusWidth;
                        else if(c=='+')w=metrics.PlusWidth;
                        else w=g.MeasureString(c.ToString(),font,PointF.Empty,fmt).Width;
                        widths[i]=w;totalW+=w;
                    }
                    float startX;
                    if(align==StringAlignment.Far){
                        var ink=InteractionLayout.LabelBounds(g,text,rect,fontSize,bold,align,StringTrimming.None);
                        float rightEdge=ink.Width>0f?Math.Min(rect.Right,ink.Right):rect.Right-Math.Max(2f,fontSize*0.2f);
                        startX=rightEdge-totalW;
                    }else if(align==StringAlignment.Center){
                        startX=rect.X+(rect.Width-totalW)/2f;
                    }else{
                        startX=rect.X;
                    }
                    using(var brush=new SolidBrush(color)) {
                        float x=startX;
                        for(int i=0;i<text.Length;i++){
                            var cell=new RectangleF(x,rect.Y,widths[i],rect.Height);
                            g.DrawString(text[i].ToString(),font,brush,cell,fmt);
                            x+=widths[i];
                        }
                    }
                }
            }finally{g.PixelOffsetMode=previousOffset;g.TextRenderingHint=previousHint;g.TextContrast=previousContrast;}
        }
        internal static string ResolveTransportBadge(WirelessDevice device,bool nativeMouse,bool nativeHeadset) {
            if(device!=null){
                if(device.ConnectionState=="sleeping"||device.MeasurementState=="sleeping")return null;
                string raw=((device.Transport??"")+" "+(device.Provider??"")+" "+(device.ConnectionState??"")+" "+(device.Name??"")).ToLowerInvariant();
                if(raw.Contains("8k")||raw.Contains("8000"))return "8K";
                if(raw.Contains("4k")||raw.Contains("4000"))return "4K";
                if(raw.Contains("ble")||raw.Contains("bluetooth")||raw.Contains("蓝牙"))return "BLE";
                if(raw.Contains("2.4")||raw.Contains("dongle")||raw.Contains("receiver")||raw.Contains("rf")||raw.Contains("wireless"))return "2.4G";
                if(raw.Contains("usb")||raw.Contains("wired")||raw.Contains("有线"))return "USB";
                return null;
            }
            if(nativeMouse||nativeHeadset)return "2.4G";
            return null;
        }
        internal static float DrawTransportPill(Graphics g,RectangleF anchorRect,string badge,bool dark) {
            if(g==null||String.IsNullOrEmpty(badge)||InteractionLayout.Measuring)return 0f;
            var palette=ThemePalette.Current(dark);
            float fontSize=VisualDesign.LargeFont?9.5f:8.5f;
            float pillH=VisualDesign.LargeFont?15f:13.5f;
            float pillW=Math.Max(22f,badge.Length*(VisualDesign.LargeFont?6.4f:5.6f)+8f);
            if(anchorRect.Width<pillW+4f)return 0f;
            var pill=new RectangleF(anchorRect.X,anchorRect.Y+(anchorRect.Height-pillH)/2f,pillW,pillH);
            bool highRate=badge=="8K"||badge=="4K";
            Color accent=highRate?palette.Accent:palette.Muted;
            Color fill=VisualDesign.HighContrast?SystemColors.Window:Color.FromArgb(dark?(highRate?42:26):(highRate?26:16),accent);
            Color border=VisualDesign.HighContrast?SystemColors.WindowText:Color.FromArgb(dark?(highRate?120:54):(highRate?95:42),accent);
            Color fg=VisualDesign.HighContrast?SystemColors.WindowText:(highRate?palette.Accent:palette.Muted);
            Fill(g,pill,fill,pillH/2f);
            using(var path=VisualDesign.RoundRect(pill.X+0.5f,pill.Y+0.5f,pill.Width-1f,pill.Height-1f,pillH/2f))
            using(var pen=new Pen(border,0.9f))g.DrawPath(pen,path);
            var previousOffset=g.PixelOffsetMode;g.PixelOffsetMode=PixelOffsetMode.Default;
            try{
                using(var brush=new SolidBrush(fg)) {
                    lock(clearTypeFontGate) {
                        var font=GetClearTypeFontLocked("Segoe UI",fontSize,true);
                        g.DrawString(badge,font,brush,pill,PillFormatLocked());
                    }
                }
            }finally{g.PixelOffsetMode=previousOffset;}
            return pillW+4f;
        }
        public static void DrawLabel(Graphics g,string text,RectangleF rect,float fontSize,bool bold,Color color,StringAlignment align,StringTrimming trimming=StringTrimming.EllipsisCharacter) {
            rect=VisualDesign.SnapTextRect(rect);fontSize=VisualDesign.SnapFontSize(fontSize);
            if(InteractionLayout.Measuring){InteractionLayout.Include(InteractionLayout.LabelBounds(g,text,rect,fontSize,bold,align,trimming));return;}
            string family="Segoe UI";foreach(char c in text??"")if(c>=0x2e80&&c<=0x9fff){family="Microsoft YaHei UI";break;}
            if(LabelObserver!=null) {
                float sx,sy,tx,ty;using(var matrix=g.Transform){var m=matrix.Elements;sx=m[0];sy=m[3];tx=m[4];ty=m[5];}
                LabelObserver(new DrawnLabel {Text=text??"",Family=family,LogicalRect=rect,DeviceRect=new RectangleF(rect.X*sx+tx,rect.Y*sy+ty,rect.Width*sx,rect.Height*sy),FontSize=fontSize,Bold=bold,Alignment=align});
            }
            if(TryPaintClearType(g,text??"",family,rect,fontSize,bold,color,align,trimming,false))return;
            if(TryPaintControlNativeClearType(g,text??"",family,rect,fontSize,bold,color,align,trimming,false))return;
            var previousOffset=g.PixelOffsetMode;var previousHint=g.TextRenderingHint;int previousContrast=g.TextContrast;
            g.PixelOffsetMode=PixelOffsetMode.Default;
            if(previousHint==TextRenderingHint.SystemDefault)g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
            if(IsClearTypeActive(g)&&!VisualDesign.HighContrast&&previousContrast==4&&g.TextRenderingHint==TextRenderingHint.AntiAliasGridFit) {
                float sy=1f;using(var matrix=g.Transform){var m=matrix.Elements;if(m[3]>0)sy=m[3];}
                if(sy<=1.25f)g.TextContrast=1;
            }
            try {
            using(var font=new Font(family,fontSize,bold?FontStyle.Bold:FontStyle.Regular,GraphicsUnit.Pixel))
            using(var brush=new SolidBrush(color))
            using(var format=new StringFormat {Alignment=align,LineAlignment=StringAlignment.Center,Trimming=trimming,FormatFlags=StringFormatFlags.NoWrap}){
                if(!LabelRasterCache.Paint("paint-label",g,text??"",rect,font,color,format)){
                    if(TextRasterObserver!=null)TextRasterObserver("paint-label",g,text??"",rect,font,color,format);
                    g.DrawString(text??"",font,brush,rect,format);
                }
            }
            } finally {g.PixelOffsetMode=previousOffset;g.TextRenderingHint=previousHint;g.TextContrast=previousContrast;}
        }
        internal static void DrawWrappedLabel(Graphics g,string text,RectangleF rect,float fontSize,Color color,StringTrimming trimming=StringTrimming.None) {
            rect=VisualDesign.SnapTextRect(rect);fontSize=VisualDesign.SnapFontSize(fontSize);
            if(InteractionLayout.Measuring){InteractionLayout.Include(InteractionLayout.LabelBounds(g,text,rect,fontSize,false,StringAlignment.Near,trimming,true));return;}
            if(LabelObserver!=null) {
                float sx,sy,tx,ty;using(var matrix=g.Transform){var m=matrix.Elements;sx=m[0];sy=m[3];tx=m[4];ty=m[5];}
                LabelObserver(new DrawnLabel {Text=text??"",Family="Microsoft YaHei UI",LogicalRect=rect,DeviceRect=new RectangleF(rect.X*sx+tx,rect.Y*sy+ty,rect.Width*sx,rect.Height*sy),FontSize=fontSize,Bold=false,Alignment=StringAlignment.Near});
            }
            if(TryPaintClearType(g,text??"","Microsoft YaHei UI",rect,fontSize,false,color,StringAlignment.Near,trimming,true))return;
            if(TryPaintControlNativeClearType(g,text??"","Microsoft YaHei UI",rect,fontSize,false,color,StringAlignment.Near,trimming,true))return;
            var previousOffset=g.PixelOffsetMode;var previousHint=g.TextRenderingHint;int previousContrast=g.TextContrast;
            g.PixelOffsetMode=PixelOffsetMode.Default;
            if(previousHint==TextRenderingHint.SystemDefault)g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
            if(IsClearTypeActive(g)&&!VisualDesign.HighContrast&&previousContrast==4&&g.TextRenderingHint==TextRenderingHint.AntiAliasGridFit) {
                float sy=1f;using(var matrix=g.Transform){var m=matrix.Elements;if(m[3]>0)sy=m[3];}
                if(sy<=1.25f)g.TextContrast=1;
            }
            try {
                using(var font=new Font("Microsoft YaHei UI",fontSize,FontStyle.Regular,GraphicsUnit.Pixel))
                using(var brush=new SolidBrush(color))
                using(var format=new StringFormat {LineAlignment=trimming!=StringTrimming.None?StringAlignment.Near:StringAlignment.Center,Trimming=trimming}){
                    if(trimming!=StringTrimming.None)format.FormatFlags=StringFormatFlags.LineLimit;
                    if(!LabelRasterCache.Paint("paint-wrapped-label",g,text??"",rect,font,color,format)){
                        if(TextRasterObserver!=null)TextRasterObserver("paint-wrapped-label",g,text??"",rect,font,color,format);
                        g.DrawString(text??"",font,brush,rect,format);
                    }
                }
            } finally {g.PixelOffsetMode=previousOffset;g.TextRenderingHint=previousHint;g.TextContrast=previousContrast;}
        }
        internal static float BatteryTextSize(Graphics g,string text,float preferredSize,float width){
            var previousOffset=g.PixelOffsetMode;g.PixelOffsetMode=PixelOffsetMode.Default;
            try{
            using(var format=new StringFormat {FormatFlags=StringFormatFlags.NoWrap}){
                for(float size=VisualDesign.SnapFontSize(preferredSize);size>=1;size-=1f)using(var font=new Font("Segoe UI",size,FontStyle.Bold,GraphicsUnit.Pixel)){
                    // Measure with DrawLabel's font and GDI+ padding, in logical
                    // units so DPI transforms leave the ring and percent fixed.
                    if(g.MeasureString(text,font,Int32.MaxValue,format).Width<=width)return size;
                }
            }
            return 1;
            }finally{g.PixelOffsetMode=previousOffset;}
        }
        public static void DrawDeviceIcon(Graphics g,string deviceKey,string fallbackSymbol,RectangleF rect,Color color,bool dimmed=false,bool isTaskbarSurface=false,bool circularSlot=false) {
            if(!String.IsNullOrEmpty(deviceKey)&&DeviceSettings.Current!=null)fallbackSymbol=DeviceSettings.Current.ResolveDisplayKind(deviceKey,fallbackSymbol);
            if(InteractionLayout.Measuring){DrawSymbol(g,fallbackSymbol,rect,color);return;}
            if(!String.IsNullOrEmpty(deviceKey)){
                var pref=DeviceSettings.Current;
                string visualMode=AudioBindings.NormalizePopupDeviceVisualMode(pref!=null?pref.PopupDeviceVisualMode:"photo");
                bool allowPhoto=isTaskbarSurface
                    ? ((pref!=null&&pref.TaskbarOverlay!=null&&pref.TaskbarOverlay.PreferDevicePhoto.HasValue)?pref.TaskbarOverlay.PreferDevicePhoto.Value:(visualMode=="photo_everywhere"))
                    : (visualMode!="icon");
                if(allowPhoto&&CustomDeviceCardImageStore.HasCustomCardImage(deviceKey)){
                    RectangleF photoRect;
                    if(isTaskbarSurface&&circularSlot){
                        photoRect=rect;
                    }else{
                        float inflateX=circularSlot?Math.Min(6f,rect.Width*0.28f):Math.Min(4f,rect.Width*0.2f);
                        float inflateY=circularSlot?Math.Min(6f,rect.Height*0.28f):Math.Min(4f,rect.Height*0.2f);
                        photoRect=RectangleF.Inflate(rect,inflateX,inflateY);
                    }
                    if(CustomDeviceCardImageStore.TryDrawCompactThumbnail(g,deviceKey,photoRect,dimmed,circularSlot)){
                        if(SymbolObserver!=null)SymbolObserver(fallbackSymbol,rect);
                        return;
                    }
                }
                if(CustomDeviceIconStore.TryDrawCustomIcon(g,deviceKey,rect,dimmed,circularSlot)){
                    if(SymbolObserver!=null)SymbolObserver(fallbackSymbol,rect);
                    return;
                }
            }
            DrawSymbol(g,fallbackSymbol,rect,color);
        }
        public static void DrawSymbol(Graphics g,string name,RectangleF rect,Color color) {
            if(InteractionLayout.Measuring){InteractionLayout.Include(InteractionLayout.SymbolBounds(name,rect));return;}
            if(g==null||!IsFinite(rect.X)||!IsFinite(rect.Y)||!IsFinitePositive(rect.Width)||!IsFinitePositive(rect.Height))return;
            if(SymbolObserver!=null)SymbolObserver(name,rect);
            var state=g.Save();
            try {
            g.TranslateTransform(rect.X,rect.Y);g.ScaleTransform(rect.Width/20,rect.Height/20);
            using(var pen=new Pen(color,1.5f) {StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round}) {
                if(name=="mouse") {
                    using(var shape=VisualDesign.RoundRect(4.8f,2f,10.4f,16f,5.2f))g.DrawPath(pen,shape);
                    g.DrawLine(pen,10f,5.3f,10f,8.7f);
                }else if(name=="headset") {
                    g.DrawArc(pen,2.75f,2.5f,14.5f,14.5f,180,180);
                    g.DrawLine(pen,2.75f,9.75f,2.75f,11.6f);
                    g.DrawLine(pen,17.25f,9.75f,17.25f,11.6f);
                    using(var left=VisualDesign.RoundRect(2.75f,10.5f,3.65f,6.2f,1.4f))g.DrawPath(pen,left);
                    using(var right=VisualDesign.RoundRect(13.6f,10.5f,3.65f,6.2f,1.4f))g.DrawPath(pen,right);
                }else if(name=="keyboard") {
                    using(var shape=VisualDesign.RoundRect(2f,4.5f,16f,11f,2f))g.DrawPath(pen,shape);
                    using(var dot=new SolidBrush(color)) {
                        float[] topX=new[]{5.4f,8.45f,11.55f,14.6f};
                        for(int i=0;i<topX.Length;i++)g.FillEllipse(dot,topX[i]-0.75f,7.55f-0.75f,1.5f,1.5f);
                        float[] midX=new[]{6.9f,10f,13.1f};
                        for(int i=0;i<midX.Length;i++)g.FillEllipse(dot,midX[i]-0.75f,10.05f-0.75f,1.5f,1.5f);
                    }
                    g.DrawLine(pen,5.8f,12.65f,14.2f,12.65f);
                }else if(name=="earbuds") {
                    // Left & right wireless earbud silhouettes with stems
                    using(var lb=VisualDesign.RoundRect(3.2f,3.8f,4.8f,5.6f,2.2f))g.DrawPath(pen,lb);
                    g.DrawLine(pen,6.4f,9.4f,6.4f,16.2f);
                    using(var rb=VisualDesign.RoundRect(12.0f,3.8f,4.8f,5.6f,2.2f))g.DrawPath(pen,rb);
                    g.DrawLine(pen,13.6f,9.4f,13.6f,16.2f);
                }else if(name=="phone") {
                    using(var body=VisualDesign.RoundRect(5.2f,2.0f,9.6f,16.0f,2.0f))g.DrawPath(pen,body);
                    g.DrawLine(pen,8.4f,15.4f,11.6f,15.4f);
                }else if(name=="gamepad") {
                    using(var shape=VisualDesign.RoundRect(2.2f,4.7f,15.6f,10.6f,5.3f))g.DrawPath(pen,shape);
                    g.DrawLine(pen,5.0f,10.0f,8.4f,10.0f);
                    g.DrawLine(pen,6.7f,8.3f,6.7f,11.7f);
                    using(var dot=new SolidBrush(color)) {
                        g.FillEllipse(dot,13.0f,7.55f,1.9f,1.9f);
                        g.FillEllipse(dot,11.0f,10.15f,1.9f,1.9f);
                    }
                }else if(name=="monitor") {
                    using(var screen=VisualDesign.RoundRect(2.0f,3.0f,16.0f,10.8f,1.8f))g.DrawPath(pen,screen);
                    g.DrawLine(pen,10.0f,13.8f,10.0f,16.8f);
                    g.DrawLine(pen,6.6f,16.8f,13.4f,16.8f);
                }else if(name=="gpu") {
                    using(var card=VisualDesign.RoundRect(1.8f,5.4f,16.4f,8.4f,1.8f))g.DrawPath(pen,card);
                    g.DrawEllipse(pen,4.0f,7.1f,5.0f,5.0f);
                    g.DrawEllipse(pen,11.0f,7.1f,5.0f,5.0f);
                    using(var hub=new SolidBrush(color)) {
                        g.FillEllipse(hub,5.8f,8.9f,1.4f,1.4f);
                        g.FillEllipse(hub,12.8f,8.9f,1.4f,1.4f);
                    }
                    g.DrawLine(pen,5.2f,15.6f,11.8f,15.6f);
                    g.DrawLine(pen,13.4f,15.6f,15.4f,15.6f);
                }else if(name=="cpu") {
                    using(var pkg=VisualDesign.RoundRect(4.8f,4.8f,10.4f,10.4f,1.6f))g.DrawPath(pen,pkg);
                    using(var die=VisualDesign.RoundRect(7.4f,7.4f,5.2f,5.2f,0.8f))g.DrawPath(pen,die);
                    float[] pins=new[]{7.0f,10.0f,13.0f};
                    for(int i=0;i<pins.Length;i++) {
                        g.DrawLine(pen,pins[i],2.2f,pins[i],4.8f);
                        g.DrawLine(pen,pins[i],15.2f,pins[i],17.8f);
                        g.DrawLine(pen,2.2f,pins[i],4.8f,pins[i]);
                        g.DrawLine(pen,15.2f,pins[i],17.8f,pins[i]);
                    }
                }else if(name=="pc_case") {
                    using(var tower=VisualDesign.RoundRect(4.6f,2.0f,10.8f,16.0f,1.8f))g.DrawPath(pen,tower);
                    g.DrawLine(pen,4.6f,5.5f,15.4f,5.5f);
                    using(var glass=VisualDesign.RoundRect(6.4f,7.2f,7.2f,7.4f,1.0f))g.DrawPath(pen,glass);
                    using(var dot=new SolidBrush(color)) {
                        g.FillEllipse(dot,12.3f,3.15f,1.5f,1.5f);
                    }
                    g.DrawLine(pen,6.6f,3.9f,10.2f,3.9f);
                }else if(name=="mousepad") {
                    using(var mat=VisualDesign.RoundRect(1.8f,5.0f,16.4f,10.2f,2.2f))g.DrawPath(pen,mat);
                    g.DrawLine(pen,13.2f,12.6f,16.0f,12.6f);
                    g.DrawLine(pen,16.0f,10.0f,16.0f,12.6f);
                }else if(name=="lightbar") {
                    g.DrawLine(pen,8.0f,4.0f,12.0f,4.0f);
                    g.DrawLine(pen,10.0f,4.0f,10.0f,6.4f);
                    using(var bar=VisualDesign.RoundRect(2.2f,6.4f,15.6f,3.0f,1.5f))g.DrawPath(pen,bar);
                    g.DrawLine(pen,6.2f,11.6f,4.6f,16.2f);
                    g.DrawLine(pen,10.0f,11.6f,10.0f,16.6f);
                    g.DrawLine(pen,13.8f,11.6f,15.4f,16.2f);
                }else if(name=="dock") {
                    using(var body=VisualDesign.RoundRect(1.8f,7.0f,16.4f,6.6f,2.0f))g.DrawPath(pen,body);
                    using(var dot=new SolidBrush(color))g.FillEllipse(dot,4.2f,9.5f,1.7f,1.7f);
                    g.DrawLine(pen,8.0f,10.3f,10.0f,10.3f);
                    g.DrawLine(pen,11.5f,10.3f,13.5f,10.3f);
                    g.DrawLine(pen,15.0f,10.3f,16.4f,10.3f);
                }else if(name=="audio_interface") {
                    using(var box=VisualDesign.RoundRect(1.8f,5.2f,16.4f,9.8f,2.0f))g.DrawPath(pen,box);
                    g.DrawEllipse(pen,9.6f,7.2f,5.8f,5.8f);
                    g.DrawLine(pen,12.5f,10.1f,14.2f,8.4f);
                    using(var dot=new SolidBrush(color)) {
                        g.FillEllipse(dot,4.0f,8.0f,1.6f,1.6f);
                        g.FillEllipse(dot,4.0f,11.2f,1.6f,1.6f);
                    }
                    g.DrawLine(pen,7.3f,7.6f,7.3f,12.6f);
                }else if(name=="chair") {
                    using(var head=VisualDesign.RoundRect(7.4f,2.0f,5.2f,2.4f,1.1f))g.DrawPath(pen,head);
                    using(var back=VisualDesign.RoundRect(6.2f,5.4f,7.6f,6.0f,1.8f))g.DrawPath(pen,back);
                    g.DrawLine(pen,4.6f,12.6f,15.4f,12.6f);
                    g.DrawLine(pen,10.0f,12.6f,10.0f,16.4f);
                    g.DrawLine(pen,10.0f,16.4f,6.2f,17.8f);
                    g.DrawLine(pen,10.0f,16.4f,13.8f,17.8f);
                }else if(name=="chevron"||name=="back") {
                    g.DrawLines(pen,name=="back"?new[]{new PointF(12,4.5f),new PointF(6.5f,10),new PointF(12,15.5f)}:new[]{new PointF(7.5f,4.5f),new PointF(13,10),new PointF(7.5f,15.5f)});
                }else if(name=="collapse"||name=="expand") {
                    g.DrawLines(pen,name=="collapse"?new[]{new PointF(4.5f,12),new PointF(10,6.5f),new PointF(15.5f,12)}:new[]{new PointF(4.5f,7.5f),new PointF(10,13),new PointF(15.5f,7.5f)});
                }else if(name=="more") {
                    using(var brush=new SolidBrush(color))for(int i=0;i<3;i++)g.FillEllipse(brush,3.5f+i*5.5f,9,2.1f,2.1f);
                }else if(name=="eye") {
                    // Lucide 24x24 `eye` scaled cleanly to 20x20 canvas with uniform round stroke & single iris ring.
                    using(var ep=new Pen(color,1.62f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round}) {
                        using(var eyePath=new GraphicsPath()) {
                            eyePath.AddBezier(new PointF(1.72f,10.0f),new PointF(4.65f,4.35f),new PointF(15.35f,4.35f),new PointF(18.28f,10.0f));
                            eyePath.AddBezier(new PointF(18.28f,10.0f),new PointF(15.35f,15.65f),new PointF(4.65f,15.65f),new PointF(1.72f,10.0f));
                            g.DrawPath(ep,eyePath);
                        }
                        g.DrawEllipse(ep,7.5f,7.5f,5.0f,5.0f);
                    }
                }else if(name=="eye-off") {
                    // Lucide 24x24 `eye-off` scaled to 20x20 with clean gaps on either side of the diagonal slash.
                    using(var ep=new Pen(color,1.62f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round}) {
                        using(var rightTop=new GraphicsPath()) {
                            rightTop.AddBezier(new PointF(8.94f,5.12f),new PointF(12.88f,4.68f),new PointF(16.18f,6.78f),new PointF(18.28f,10.0f));
                            rightTop.AddBezier(new PointF(18.28f,10.0f),new PointF(17.42f,11.35f),new PointF(16.25f,12.58f),new PointF(14.88f,13.52f));
                            g.DrawPath(ep,rightTop);
                        }
                        using(var leftBot=new GraphicsPath()) {
                            leftBot.AddBezier(new PointF(5.52f,6.12f),new PointF(3.92f,7.15f),new PointF(2.65f,8.48f),new PointF(1.72f,10.0f));
                            leftBot.AddBezier(new PointF(1.72f,10.0f),new PointF(4.48f,14.95f),new PointF(9.35f,16.05f),new PointF(13.28f,14.42f));
                            g.DrawPath(ep,leftBot);
                        }
                        g.DrawArc(ep,7.5f,7.5f,5.0f,5.0f,68f,122f);
                        g.DrawArc(ep,7.5f,7.5f,5.0f,5.0f,248f,122f);
                        g.DrawLine(ep,2.1f,2.1f,17.9f,17.9f);
                    }
                }else if(name=="plus") {
                    g.DrawLine(pen,10f,4.2f,10f,15.8f);
                    g.DrawLine(pen,4.2f,10f,15.8f,10f);
                }else if(name=="grip") {
                    using(var dot=new SolidBrush(color)) {
                        float[] ys=new[]{5.2f,10.0f,14.8f};
                        for(int i=0;i<ys.Length;i++) {
                            g.FillEllipse(dot,6.4f,ys[i]-1.2f,2.4f,2.4f);
                            g.FillEllipse(dot,11.2f,ys[i]-1.2f,2.4f,2.4f);
                        }
                    }
                }else if(name=="star") {
                    var pts=new PointF[10];
                    for(int i=0;i<10;i++) {
                        double a=(i*36-90)*Math.PI/180.0;
                        float r=(i%2==0)?7.6f:3.3f;
                        pts[i]=new PointF(10f+(float)(Math.Cos(a)*r),10.2f+(float)(Math.Sin(a)*r));
                    }
                    using(var fill=new SolidBrush(color))g.FillPolygon(fill,pts);
                    g.DrawPolygon(pen,pts);
                }else if(name=="sparkles") {
                    using(var main=new GraphicsPath()) {
                        main.AddBezier(new PointF(9.0f,2.2f),new PointF(9.35f,6.8f),new PointF(11.2f,8.65f),new PointF(15.8f,9.0f));
                        main.AddBezier(new PointF(15.8f,9.0f),new PointF(11.2f,9.35f),new PointF(9.35f,11.2f),new PointF(9.0f,15.8f));
                        main.AddBezier(new PointF(9.0f,15.8f),new PointF(8.65f,11.2f),new PointF(6.8f,9.35f),new PointF(2.2f,9.0f));
                        main.AddBezier(new PointF(2.2f,9.0f),new PointF(6.8f,8.65f),new PointF(8.65f,6.8f),new PointF(9.0f,2.2f));
                        using(var fill=new SolidBrush(color))g.FillPath(fill,main);
                    }
                    g.DrawLine(pen,15.6f,13.0f,15.6f,17.2f);
                    g.DrawLine(pen,13.5f,15.1f,17.7f,15.1f);
                }else if(name=="crown") {
                    var pts=new[] {
                        new PointF(2.6f,14.8f),new PointF(3.6f,6.2f),new PointF(7.6f,10.0f),
                        new PointF(10.0f,4.4f),new PointF(12.4f,10.0f),new PointF(16.4f,6.2f),
                        new PointF(17.4f,14.8f)
                    };
                    using(var fill=new SolidBrush(Color.FromArgb(Math.Min(255,(int)Math.Round(color.A*0.24f)),color)))g.FillPolygon(fill,pts);
                    g.DrawPolygon(pen,pts);
                    g.DrawLine(pen,3.4f,16.8f,16.6f,16.8f);
                }else if(name=="coffee") {
                    g.DrawLine(pen,6.6f,2.6f,6.6f,4.6f);
                    g.DrawLine(pen,10.0f,2.2f,10.0f,4.6f);
                    g.DrawLine(pen,13.4f,2.6f,13.4f,4.6f);
                    using(var cup=new GraphicsPath()) {
                        cup.AddLine(3.2f,7.0f,13.8f,7.0f);
                        cup.AddLine(13.8f,7.0f,13.8f,13.2f);
                        cup.AddArc(3.2f,9.4f,10.6f,7.6f,0f,180f);
                        cup.CloseFigure();
                        g.DrawPath(pen,cup);
                    }
                    g.DrawArc(pen,12.2f,7.8f,4.8f,5.2f,-90f,180f);
                }else if(name=="heart") {
                    using(var hp=new GraphicsPath()) {
                        hp.AddBezier(new PointF(10.0f,16.8f),new PointF(3.2f,12.4f),new PointF(1.8f,7.4f),new PointF(5.2f,4.6f));
                        hp.AddBezier(new PointF(5.2f,4.6f),new PointF(7.4f,2.9f),new PointF(9.4f,4.4f),new PointF(10.0f,6.1f));
                        hp.AddBezier(new PointF(10.0f,6.1f),new PointF(10.6f,4.4f),new PointF(12.6f,2.9f),new PointF(14.8f,4.6f));
                        hp.AddBezier(new PointF(14.8f,4.6f),new PointF(18.2f,7.4f),new PointF(16.8f,12.4f),new PointF(10.0f,16.8f));
                        using(var fill=new SolidBrush(color))g.FillPath(fill,hp);
                    }
                }else if(name=="diamond") {
                    var outer=new[]{new PointF(5.6f,3.6f),new PointF(14.4f,3.6f),new PointF(18.0f,8.2f),new PointF(10.0f,17.2f),new PointF(2.0f,8.2f)};
                    using(var fill=new SolidBrush(Color.FromArgb(Math.Min(255,(int)Math.Round(color.A*0.24f)),color)))g.FillPolygon(fill,outer);
                    g.DrawPolygon(pen,outer);
                    g.DrawLine(pen,2.0f,8.2f,18.0f,8.2f);
                    g.DrawLine(pen,7.2f,8.2f,10.0f,17.2f);
                    g.DrawLine(pen,12.8f,8.2f,10.0f,17.2f);
                    g.DrawLine(pen,5.6f,3.6f,7.2f,8.2f);
                    g.DrawLine(pen,14.4f,3.6f,12.8f,8.2f);
                }else if(name=="flame") {
                    using(var fp=new GraphicsPath()) {
                        fp.AddBezier(new PointF(10.0f,2.0f),new PointF(13.8f,6.4f),new PointF(16.6f,8.8f),new PointF(16.2f,12.6f));
                        fp.AddBezier(new PointF(16.2f,12.6f),new PointF(15.8f,15.8f),new PointF(13.2f,18.0f),new PointF(10.0f,18.0f));
                        fp.AddBezier(new PointF(10.0f,18.0f),new PointF(6.8f,18.0f),new PointF(4.2f,15.8f),new PointF(3.8f,12.4f));
                        fp.AddBezier(new PointF(3.8f,12.4f),new PointF(3.5f,9.6f),new PointF(5.4f,7.4f),new PointF(6.6f,6.0f));
                        fp.AddBezier(new PointF(6.6f,6.0f),new PointF(6.8f,7.8f),new PointF(7.6f,8.6f),new PointF(8.2f,8.4f));
                        fp.AddBezier(new PointF(8.2f,8.4f),new PointF(8.2f,5.6f),new PointF(9.0f,3.4f),new PointF(10.0f,2.0f));
                        using(var fill=new SolidBrush(Color.FromArgb(Math.Min(255,(int)Math.Round(color.A*0.26f)),color)))g.FillPath(fill,fp);
                        g.DrawPath(pen,fp);
                    }
                    using(var core=new GraphicsPath()) {
                        core.AddBezier(new PointF(10.2f,10.6f),new PointF(12.2f,12.4f),new PointF(12.4f,15.4f),new PointF(10.0f,15.8f));
                        core.AddBezier(new PointF(10.0f,15.8f),new PointF(7.8f,15.4f),new PointF(8.0f,12.6f),new PointF(10.2f,10.6f));
                        using(var cFill=new SolidBrush(color))g.FillPath(cFill,core);
                    }
                }else if(name=="shield") {
                    using(var sp=new GraphicsPath()) {
                        sp.AddLine(10.0f,2.2f,16.8f,4.9f);
                        sp.AddBezier(new PointF(16.8f,4.9f),new PointF(17.0f,10.6f),new PointF(14.6f,15.2f),new PointF(10.0f,17.8f));
                        sp.AddBezier(new PointF(10.0f,17.8f),new PointF(5.4f,15.2f),new PointF(3.0f,10.6f),new PointF(3.2f,4.9f));
                        sp.CloseFigure();
                        using(var fill=new SolidBrush(Color.FromArgb(Math.Min(255,(int)Math.Round(color.A*0.24f)),color)))g.FillPath(fill,sp);
                        g.DrawPath(pen,sp);
                    }
                    g.DrawLines(pen,new[]{new PointF(6.8f,10.1f),new PointF(9.1f,12.5f),new PointF(13.4f,7.8f)});
                }else if(name=="rocket") {
                    using(var body=new GraphicsPath()) {
                        body.AddBezier(new PointF(16.8f,3.2f),new PointF(12.2f,3.6f),new PointF(8.2f,6.2f),new PointF(6.4f,10.6f));
                        body.AddLine(6.4f,10.6f,9.4f,13.6f);
                        body.AddBezier(new PointF(9.4f,13.6f),new PointF(13.8f,11.8f),new PointF(16.4f,7.8f),new PointF(16.8f,3.2f));
                        body.CloseFigure();
                        using(var fill=new SolidBrush(Color.FromArgb(Math.Min(255,(int)Math.Round(color.A*0.24f)),color)))g.FillPath(fill,body);
                        g.DrawPath(pen,body);
                    }
                    g.DrawLines(pen,new[]{new PointF(7.2f,8.8f),new PointF(3.6f,9.6f),new PointF(6.2f,11.8f)});
                    g.DrawLines(pen,new[]{new PointF(11.2f,12.8f),new PointF(10.4f,16.4f),new PointF(8.2f,13.8f)});
                    using(var win=new SolidBrush(color))g.FillEllipse(win,11.4f,6.8f,2.6f,2.6f);
                    g.DrawLine(pen,5.2f,14.8f,2.8f,17.2f);
                }else if(name=="check-circle") {
                    g.DrawEllipse(pen,2.4f,2.4f,15.2f,15.2f);
                    g.DrawLines(pen,new[]{new PointF(6.5f,10.2f),new PointF(9.0f,12.7f),new PointF(13.8f,7.6f)});
                }else if(name=="alert-circle") {
                    g.DrawEllipse(pen,2.4f,2.4f,15.2f,15.2f);
                    g.DrawLine(pen,10f,6.2f,10f,10.6f);
                    using(var dot=new SolidBrush(color))g.FillEllipse(dot,9.1f,12.8f,1.8f,1.8f);
                }else if(name=="info-circle") {
                    g.DrawEllipse(pen,2.4f,2.4f,15.2f,15.2f);
                    g.DrawLine(pen,10f,9.2f,10f,13.8f);
                    using(var dot=new SolidBrush(color))g.FillEllipse(dot,9.1f,5.7f,1.8f,1.8f);
                }else if(name=="refresh") {
                    g.DrawArc(pen,3.5f,3.5f,13,13,40,290);g.DrawLines(pen,new[]{new PointF(16.2f,3.2f),new PointF(16.2f,7.2f),new PointF(12.2f,7.2f)});
                }else if(name=="pin"||name=="pin-filled") {
                    bool filled=name=="pin-filled";
                    if(!filled){g.TranslateTransform(10f,10f);g.RotateTransform(38f);g.TranslateTransform(-10f,-10f);}
                    using(var head=new GraphicsPath()){
                        head.AddPolygon(new[]{new PointF(6.5f,3.2f),new PointF(13.5f,3.2f),new PointF(12.3f,8.2f),new PointF(14.6f,11.2f),new PointF(5.4f,11.2f),new PointF(7.7f,8.2f)});
                        if(filled)using(var fill=new SolidBrush(color))g.FillPath(fill,head);
                        g.DrawPath(pen,head);
                    }
                    g.DrawLine(pen,10f,11.2f,10f,17.6f);
                }else if(name=="copy") {
                    using(var back=VisualDesign.RoundRect(3.2f,3.2f,9.4f,10.6f,1.8f))g.DrawPath(pen,back);
                    using(var front=VisualDesign.RoundRect(7.4f,6.2f,9.4f,10.6f,1.8f))g.DrawPath(pen,front);
                }else if(name=="speaker"||name=="speaker-off") {
                    g.DrawPolygon(pen,new[]{new PointF(2.4f,7.3f),new PointF(5.9f,7.3f),new PointF(10.5f,3.5f),new PointF(10.5f,16.5f),new PointF(5.9f,12.7f),new PointF(2.4f,12.7f)});
                    if(name=="speaker-off"){g.DrawLine(pen,13.4f,7.4f,17.8f,12.6f);g.DrawLine(pen,17.8f,7.4f,13.4f,12.6f);}
                    else {g.DrawArc(pen,10.6f,6.9f,3.4f,6.2f,-62,124);g.DrawArc(pen,10.9f,4.5f,5.9f,11.0f,-62,124);}
                }else if(name=="mixer") {
                    g.DrawLine(pen,4.5f,4,4.5f,16);g.DrawLine(pen,10,4,10,16);g.DrawLine(pen,15.5f,4,15.5f,16);
                    using(var bg=new SolidBrush(color)){
                        g.FillEllipse(bg,2.6f,5.4f,3.8f,3.8f);
                        g.FillEllipse(bg,8.1f,10.8f,3.8f,3.8f);
                        g.FillEllipse(bg,13.6f,7.2f,3.8f,3.8f);
                    }
                }else if(name=="mic"||name=="mic-off") {
                    using(var shape=VisualDesign.RoundRect(7.3f,2.2f,5.4f,9.4f,2.7f))g.DrawPath(pen,shape);
                    g.DrawArc(pen,4.7f,5.2f,10.6f,9.6f,0,180);g.DrawLine(pen,10,14.8f,10,18f);g.DrawLine(pen,7f,18f,13f,18f);
                    if(name=="mic-off")g.DrawLine(pen,2.5f,2.5f,17.5f,17.5f);
                }else if(name=="settings") {
                    var pts=new PointF[16];
                    for(int i=0;i<16;i++) {
                        double a=(i*22.5-90)*Math.PI/180.0;
                        float r=(i%2==0)?6.75f:5.15f;
                        pts[i]=new PointF(10f+(float)(Math.Cos(a)*r),10f+(float)(Math.Sin(a)*r));
                    }
                    g.DrawPolygon(pen,pts);
                    g.DrawEllipse(pen,7.55f,7.55f,4.9f,4.9f);
                }else if(name=="window") {
                    using(var shape=VisualDesign.RoundRect(2.2f,3.2f,15.6f,13.6f,2.4f))g.DrawPath(pen,shape);
                    g.DrawLine(pen,2.2f,7.4f,17.8f,7.4f);
                    using(var pill=VisualDesign.RoundRect(5.4f,10.4f,6.8f,3.4f,1.5f))g.DrawPath(pen,pill);
                }else if(name=="power") {
                    g.DrawArc(pen,3.3f,3.5f,13.4f,13.4f,-52,284);g.DrawLine(pen,10,1.8f,10,9.2f);
                }else if(name=="check")g.DrawLines(pen,new[]{new PointF(3.2f,10.2f),new PointF(7.8f,14.8f),new PointF(16.8f,5.4f)});
                else if(name=="bolt") {
                    using(var fill=new SolidBrush(color)) {
                        g.FillPolygon(fill,new[]{new PointF(11.6f,1.8f),new PointF(5.5f,10.8f),new PointF(9.6f,10.8f),new PointF(8.4f,18.2f),new PointF(14.5f,9.1f),new PointF(10.4f,9.1f)});
                    }
                }else {g.DrawEllipse(pen,2.4f,2.4f,15.2f,15.2f);g.DrawLine(pen,10,9.2f,10,13.8f);using(var dot=new SolidBrush(color))g.FillEllipse(dot,9.2f,5.6f,1.6f,1.6f);}
            }
            } finally { g.Restore(state); }
        }
        internal static void Fill(Graphics g,RectangleF rect,Color color,float radius) {
            if(InteractionLayout.Measuring){InteractionLayout.Include(rect);return;}
            using(var path=VisualDesign.RoundRect(rect.X,rect.Y,rect.Width,rect.Height,radius))using(var brush=new SolidBrush(color))g.FillPath(brush,path);
        }
        internal static void Outline(Graphics g,RectangleF rect,Color color,float width) {
            if(InteractionOutlineObserver!=null&&g.IsVisible(rect))InteractionOutlineObserver(rect);
            using(var path=VisualDesign.RoundRect(rect.X+.5f,rect.Y+.5f,rect.Width-1,rect.Height-1,VisualDesign.SelectionRadius))using(var pen=new Pen(color,width))g.DrawPath(pen,path);
        }
        internal static void Highlight(Graphics g,RectangleF rect,int id,PanelFeedback feedback,bool dark,float radius=8,float focusWidth=1,RectangleF? focusRect=null) {
            if(id<0||feedback==null)return;
            if(feedback!=null&&(feedback.HoverAction==id||feedback.PressedAction==id)) {
                if(VisualDesign.HighContrast)FocusRing(g,rect,Blue(dark),radius,feedback.PressedAction==id?2:1);
                else Fill(g,rect,ThemePalette.Current(dark).Interaction(feedback.PressedAction==id),radius);
            }
            if(feedback!=null&&feedback.KeyboardFocus==id)FocusRing(g,focusRect??rect,Blue(dark),radius,focusWidth);
        }
        internal static void FocusRing(Graphics g,RectangleF rect,Color color,float radius,float width=1){
            if(InteractionOutlineObserver!=null&&g.IsVisible(rect))InteractionOutlineObserver(rect);
            float inset=width/2;using(var path=VisualDesign.RoundRect(rect.X+inset,rect.Y+inset,rect.Width-width,rect.Height-width,Math.Max(0,radius-inset)))using(var pen=new Pen(color,width))g.DrawPath(pen,path);
        }
        static void Meter(Graphics g,BatteryView view,float top,float height,bool dark,PanelFeedback feedback,int action,float batteryProgress=1) {
            InteractionLayout.Paint(g,VisualDesign.PanelCardRect(top,height),VisualDesign.HeaderMeterHitRect(top),action,feedback,dark,false,delegate{
            Color digit=!view.Percent.HasValue||!view.Fresh?Muted(dark):ThemePalette.IsLow(view,DeviceSettings.Current.WarningThreshold)?ThemePalette.LevelColor(0,dark):Fg(dark);
            string text=view.Percent.HasValue?(view.Approximate?"≈":"")+view.Percent.Value.ToString():"--";
            var digits=view.Percent.HasValue?VisualDesign.BatteryDigitsRect(top):VisualDesign.BatteryPlaceholderRect(top);
            float size=view.Percent.HasValue?VisualDesign.BatteryDigitSize:13;
            var digitInk=InteractionLayout.LabelBounds(g,text,digits,size,true,StringAlignment.Far,StringTrimming.None);
            if(view.Percent.HasValue){var percentInk=InteractionLayout.LabelBounds(g,"%",VisualDesign.BatteryPercentRect(top),VisualDesign.BatteryPercentSize,true,StringAlignment.Near,StringTrimming.None);digits=VisualDesign.SnapTextRect(VisualDesign.AlignBatteryDigits(digits,digitInk,percentInk));digitInk=InteractionLayout.LabelBounds(g,text,digits,size,true,StringAlignment.Far,StringTrimming.None);}
            if(view.Charging)DrawSymbol(g,"bolt",VisualDesign.BatteryChargingRect(top,digitInk),ThemePalette.Current(dark).Charging);
            DrawTabularLabel(g,text,digits,size,true,digit,StringAlignment.Far,StringTrimming.None);
            if(view.Percent.HasValue)DrawLabel(g,"%",VisualDesign.BatteryPercentRect(top),VisualDesign.BatteryPercentSize,true,Muted(dark),StringAlignment.Near,StringTrimming.None);
            if(view.Percent.HasValue&&view.Unconfirmed)DrawLabel(g,"待确认",VisualDesign.BatteryPendingRect(top),VisualDesign.SmallFontSize,false,Muted(dark),StringAlignment.Far);
            });
            var track=VisualDesign.BatteryBarRect(top);var fill=VisualDesign.BatteryFillRect(top,view);fill.Width*=VisualDesign.BatteryFillProgress(batteryProgress);
            if(VisualDesign.HighContrast) {
                using(var path=VisualDesign.RoundRect(track.X+.5f,track.Y+.5f,track.Width-1,track.Height-1,VisualDesign.BatteryBarRadius))using(var pen=new Pen(Fg(dark),1))g.DrawPath(pen,path);
            }else Fill(g,track,Track(dark),VisualDesign.BatteryBarRadius);
            if(fill.Width>0)Fill(g,fill,view.Fresh?(view.Charging?ThemePalette.Current(dark).Charging:ThemePalette.LevelColor(view.Percent,dark)):Muted(dark),VisualDesign.BatteryBarRadius);
        }
        static void Header(Graphics g,string name,string subtitle,string icon,float top,float height,bool dark,PanelFeedback feedback,int action,bool audioOnly=false,string deviceKey=null,string transportBadge=null) {
            InteractionLayout.Paint(g,VisualDesign.PanelCardRect(top,height),audioOnly?VisualDesign.AudioHeaderHitRect(top):VisualDesign.HeaderNameHitRect(top),action,feedback,dark,false,delegate{
            Fill(g,VisualDesign.IconTileRect(top),Track(dark),VisualDesign.IconTileRadius);
            DrawDeviceIcon(g,deviceKey,icon,VisualDesign.HeaderIconRect(top),Fg(dark));
            bool reveal=audioOnly&&feedback!=null&&(feedback.HoverAction==action||feedback.KeyboardFocus==action);
            var title=VisualDesign.HeaderTextRect(top,false,audioOnly,reveal);
            DrawLabel(g,name,title,VisualDesign.DeviceNameFontSize,true,Fg(dark),StringAlignment.Near);
            if(reveal)DrawSymbol(g,"chevron",VisualDesign.AudioHeaderChevronRect(top),Muted(dark));
            var subRect=VisualDesign.HeaderTextRect(top,true,audioOnly);
            if(!audioOnly&&!String.IsNullOrEmpty(transportBadge)){
                float pillUsed=DrawTransportPill(g,subRect,transportBadge,dark);
                if(pillUsed>0f){subRect.X+=pillUsed;subRect.Width=Math.Max(1f,subRect.Width-pillUsed);}
            }
            DrawLabel(g,subtitle,subRect,VisualDesign.SubtitleFontSize,false,Muted(dark),StringAlignment.Near);
            });
        }
        internal static void Selection(Graphics g,RectangleF rect,string label,string icon,bool selected,bool enabled,bool hovered,bool pressed,bool pending,bool dark,bool focused=false,RectangleF? card=null,int id=0,Action extra=null,RectangleF? viewport=null) {
            var palette=ThemePalette.Current(dark);
            if(pending)label+="…";
            if(selected) {
                if(palette.Elevated&&!VisualDesign.HighContrast&&!dark&&enabled)Fill(g,VisualDesign.PanelShadowRect(rect,1),palette.PanelShadowNear,VisualDesign.SelectionRadius);
                Fill(g,rect,enabled?palette.SegmentFill:Track(dark),VisualDesign.SelectionRadius);
                using(var path=VisualDesign.RoundRect(rect.X+.5f,rect.Y+.5f,rect.Width-1,rect.Height-1,VisualDesign.SelectionRadius))using(var pen=new Pen(palette.SegmentBorder,1))g.DrawPath(pen,path);
            }
            if(enabled&&(hovered||pressed))Fill(g,rect,palette.SegmentHover,VisualDesign.SelectionRadius);
            if(pending&&!selected)Outline(g,rect,Blue(dark),1.2f);
            var container=card??RectangleF.FromLTRB(rect.Left-8,rect.Top-8,rect.Right+8,rect.Bottom+8);
            InteractionLayout.Paint(g,container,rect,id,enabled?new PanelFeedback {HoverAction=hovered?id:-1,PressedAction=pressed?id:-1,KeyboardFocus=focused?id:-1}:null,dark,false,delegate{
            Color color=!enabled?Muted(dark):VisualDesign.HighContrast&&(selected||hovered||pressed)?PopupPages.SelectedForeground(dark):selected?Fg(dark):Muted(dark);
            if(!String.IsNullOrEmpty(icon)) {
                DrawSymbol(g,icon,VisualDesign.SelectionIconRect(rect,label),color);
                DrawLabel(g,label,VisualDesign.SelectionIconLabelRect(rect,label),VisualDesign.SmallFontSize,selected,color,StringAlignment.Near);
            }else if(extra!=null)extra();else DrawLabel(g,label,VisualDesign.SelectionTextRect(rect),VisualDesign.DeviceNameFontSize,selected,color,StringAlignment.Center);
            if(selected&&enabled||pending) {
                var pip=VisualDesign.SelectionPipRect(rect);Color ink=VisualDesign.HighContrast&&selected&&enabled?palette.SelectedForeground:Blue(dark);
                if(pending)for(int i=0;i<3;i++)Fill(g,VisualDesign.SelectionPendingDotRect(rect,i),ink,1);
                else Fill(g,pip,ink,1);
            }
            },false,1,2,VisualDesign.SelectionFocusRect(rect),viewport);
        }
        internal static void DrawVolumeTrack(Graphics g,RectangleF meter,bool dark,float fraction,float start=0,Color? fill=null) {
            if(g==null||!IsFinitePositive(meter.Width)||!IsFinitePositive(meter.Height))return;
            Fill(g,meter,Track(dark),VisualDesign.VolumeTrackRadius);
            float safeFraction=IsFinite(fraction)?Math.Max(0f,Math.Min(1f,fraction)):0f;
            float safeStart=IsFinite(start)?Math.Max(0f,Math.Min(1f,start)):0f;
            float width=meter.Width*safeFraction;
            if(width>0)Fill(g,new RectangleF(meter.X+meter.Width*safeStart,meter.Y,width,meter.Height),fill??Blue(dark),Math.Min(VisualDesign.VolumeTrackRadius,width/2));
        }
        internal static void SystemVolume(Graphics g,RectangleF rect,AudioReading audio,bool dark,PanelFeedback feedback,bool drawSurface=true) {
            bool collapsed=DeviceSettings.Current.VolumeCollapsed;
            bool blocked=feedback!=null&&feedback.AudioBlocked;
            bool enabled=!blocked&&audio!=null&&audio.OutputVolumePercent.HasValue&&!String.IsNullOrEmpty(audio.VolumeEndpointId);
            int preview=feedback==null?-1:feedback.VolumePreview;
            int? value=enabled?(int?)(preview>=0?Math.Max(0,Math.Min(100,preview)):audio.OutputVolumePercent.Value):null;
            var surface=VisualDesign.PanelCardSurface(rect);
            if(drawSurface)DrawPanelSurface(g,surface,dark,null);
            var mixer=VisualDesign.VolumeMixerRect(rect,collapsed);
            InteractionLayout.Paint(g,surface,mixer,242,feedback,dark,false,delegate{DrawSymbol(g,"mixer",VisualDesign.VolumeMixerIconRect(rect,collapsed),enabled?Fg(dark):Muted(dark));});
            var toggle=VisualDesign.VolumeToggleRect(rect,collapsed);
            InteractionLayout.Paint(g,surface,toggle,241,feedback,dark,false,delegate{DrawSymbol(g,collapsed?"expand":"collapse",VisualDesign.VolumeChevronRect(rect,collapsed),Fg(dark));});
            if(collapsed) {
                DrawSymbol(g,"speaker",new RectangleF(rect.X+11,rect.Y+(float)Math.Floor((rect.Height-16)/2),16,16),enabled?Fg(dark):Muted(dark));
                DrawLabel(g,value.HasValue?value+"%":"音量未确认",new RectangleF(rect.X+36,rect.Y+3,rect.Width-102,rect.Height-6),VisualDesign.SubtitleFontSize,false,enabled?Fg(dark):Muted(dark),StringAlignment.Near);
                return;
            }
            var slider=VisualDesign.VolumeSliderRect(rect);
            InteractionLayout.Paint(g,surface,slider,240,enabled?feedback:null,dark,false,delegate{
            DrawSymbol(g,"speaker",VisualDesign.VolumeSpeakerRect(slider),enabled?Fg(dark):Muted(dark));
            DrawLabel(g,value.HasValue?value+"%":"--",VisualDesign.VolumeValueRect(slider),VisualDesign.SubtitleFontSize,false,enabled?Fg(dark):Muted(dark),StringAlignment.Far);
            var meter=PopupPages.VolumeTrack(slider);DrawVolumeTrack(g,meter,dark,value.GetValueOrDefault()/100f);
            if(value.HasValue) {
                var knob=VisualDesign.VolumeKnobRect(meter,value.Value,feedback!=null&&(feedback.HoverAction==240||feedback.PressedAction==240));
                var ink=knob;ink.Inflate(.5f,.5f);InteractionLayout.Include(ink);
                using(var brush=new SolidBrush(ThemePalette.Current(dark).Knob))g.FillEllipse(brush,knob);
                using(var pen=new Pen(Blue(dark),1))g.DrawEllipse(pen,knob);
            }
            });
        }
        internal static string MouseSubtitle(BatteryView mouse,DpiConfig dpi,string dpiError) {
            bool dpiEnabled=DeviceSettings.Current==null||DeviceSettings.Current.DpiControlEnabled;
            if(mouse==null)return "等待设备回读";
            if(!dpiEnabled)return mouse.Percent.HasValue&&!mouse.Fresh?"上次确认 "+mouse.TimeText:!mouse.Percent.HasValue?"等待设备回读":"2.4 GHz · 已连接";
            string text=Localization.T("popup.dpi.unread","DPI 未读取");
            if(dpi!=null&&dpi.Stages!=null&&dpi.ActiveStage>=0&&dpi.ActiveStage<dpi.Stages.Count&&dpi.Stages[dpi.ActiveStage]!=null)text=(String.IsNullOrEmpty(dpiError)?"当前 ":"上次 ")+dpi.Stages[dpi.ActiveStage].XDpi+" DPI";
            return mouse.Percent.HasValue&&!mouse.Fresh?"上次确认 "+mouse.TimeText:!mouse.Percent.HasValue?"等待设备回读":text;
        }
        internal static string HeadsetSubtitle(BatteryView ear){return ear==null?"电量未读取":ear.Percent.HasValue&&!ear.Fresh?"上次确认 "+ear.TimeText:ear.Percent.HasValue?"已连接":"电量未读取";}
        internal static string RingStatus(BatteryView view,string subtitle) {
            if(view!=null&&view.Unconfirmed)return "待确认"+(String.IsNullOrEmpty(subtitle)?"":" · "+subtitle);
            if(view==null||!view.Fresh||!view.Percent.HasValue)return subtitle??"电量未读取";
            string state=view.Charging?view.ChargingLabel:ThemePalette.IsLow(view,DeviceSettings.Current.WarningThreshold)?"电量低":null;
            return state==null?subtitle:!String.IsNullOrEmpty(subtitle)&&subtitle.Contains(state)?subtitle:state+(String.IsNullOrEmpty(subtitle)?"":" · "+subtitle);
        }
        // The current provider contract has no distinct per-device sleep flag.
        // Honor an explicit sleep state only; cached/offline is not proof of sleep.
        internal static bool RingSleeping(WirelessDevice device){return device!=null&&(device.ConnectionState=="sleeping"||device.MeasurementState=="sleeping");}
        static void NativeDpiControls(Graphics g,DpiConfig dpi,float top,bool dark,PanelFeedback feedback,int hoverStage=-1,GridControlGroup group=null,RectangleF? surface=null) {
            if(!DeviceSettings.Current.DpiControlEnabled)return;
            int count=dpi!=null&&dpi.Stages!=null?dpi.Stages.Count:0;
            if(count>0) {
                Fill(g,group==null?VisualDesign.StageTrackRect(top,count):group.Track,Track(dark),9);
                for(int i=0;i<count;i++) {
                    var rect=group==null?VisualDesign.StageRect(i,count):GridLayout.Segment(group,i);if(group==null)rect.Y+=top;var value=dpi.Stages[i];if(value==null)continue;bool selected=dpi.ActiveStage==i,hint=feedback!=null&&feedback.ShowPendingHints&&feedback.PendingStage==i;
                    var card=surface??VisualDesign.PanelCardRect(top,VisualDesign.MouseCardHeight(dpi));bool focused=feedback!=null&&feedback.KeyboardFocus==10+i;
                    if(value.XDpi==value.YDpi)Selection(g,rect,value.XDpi.ToString(),null,selected,true,hoverStage==i||feedback!=null&&feedback.HoverAction==10+i,feedback!=null&&feedback.PressedAction==10+i,hint,dark,focused,card,10+i,null,group==null?null:(RectangleF?)group.Viewport);
                    else Selection(g,rect,"",null,selected,true,hoverStage==i||feedback!=null&&feedback.HoverAction==10+i,feedback!=null&&feedback.PressedAction==10+i,hint,dark,focused,card,10+i,delegate{
                        Color color=selected?VisualDesign.HighContrast?PopupPages.SelectedForeground(dark):Fg(dark):Muted(dark);DrawLabel(g,"X "+value.XDpi,VisualDesign.SelectionDetailRect(rect,false),VisualDesign.SmallFontSize,selected,color,StringAlignment.Center);DrawLabel(g,"Y "+value.YDpi+(hint?"…":""),VisualDesign.SelectionDetailRect(rect,true),VisualDesign.SmallFontSize,selected,color,StringAlignment.Center);
                    },group==null?null:(RectangleF?)group.Viewport);
                }
            }else{var waiting=VisualDesign.StageTrackRect(top,0);Fill(g,waiting,Track(dark),9);DrawLabel(g,Localization.T("popup.dpi.waiting","等待 DPI 档位回读"),waiting,VisualDesign.SubtitleFontSize,false,Muted(dark),StringAlignment.Center);}
        }
        static void AudioControls(Graphics g,float top,AudioReading audio,AudioCardView audioCard,bool dark,PanelFeedback feedback,int hoverAudio=-1,GridControlGroup group=null,RectangleF? surface=null) {
            Fill(g,group==null?VisualDesign.AudioSelectionTrack(top):group.Track,Track(dark),9);
            for(int i=0;i<2;i++) {
                var rect=group==null?VisualDesign.AudioOutputRect(top,i):GridLayout.Segment(group,i);string target=i==0?"speaker":"headset";
                Selection(g,rect,i==0?"扬声器":"耳机",target,audio!=null&&audio.ActiveOutput==target,(feedback==null||!feedback.AudioBlocked)&&audio!=null&&(i==0?audio.SpeakerAvailable:audio.HeadsetAvailable&&(audioCard==null||audioCard.HasTarget)),hoverAudio==i||feedback!=null&&feedback.HoverAction==100+i,feedback!=null&&feedback.PressedAction==100+i,feedback!=null&&feedback.ShowPendingHints&&feedback.PendingOutput==target,dark,feedback!=null&&feedback.KeyboardFocus==100+i,surface??VisualDesign.PanelCardRect(top,VisualDesign.HeadsetCardHeight),100+i,null,group==null?null:(RectangleF?)group.Viewport);
            }
            var mic=group==null?VisualDesign.MicrophoneRect(top):GridLayout.Microphone(group);bool muted=audio!=null&&audio.MicrophoneMuted==true,blocked=feedback!=null&&feedback.AudioBlocked;
            bool uncertain=blocked||feedback!=null&&feedback.MicrophonePending||audio==null||!audio.MicrophoneAvailable||!audio.MicrophoneMuted.HasValue;
            Color red=ThemePalette.LevelColor(10,dark);Fill(g,mic,!uncertain&&muted?ThemePalette.Current(dark).MutedMicrophoneFill:Track(dark),VisualDesign.MicrophoneRadius);
            var micFeedback=blocked||audio==null||!audio.MicrophoneAvailable||!audio.MicrophoneMuted.HasValue?null:new PanelFeedback {HoverAction=hoverAudio==2||feedback!=null&&feedback.HoverAction==102?102:-1,PressedAction=feedback==null?-1:feedback.PressedAction,KeyboardFocus=feedback==null?-1:feedback.KeyboardFocus};
            if(feedback!=null&&feedback.ShowPendingHints&&feedback.MicrophonePending)Outline(g,mic,Blue(dark),1.2f);
            InteractionLayout.Paint(g,surface??VisualDesign.PanelCardRect(top,VisualDesign.HeadsetCardHeight),mic,102,micFeedback,dark,false,delegate{DrawSymbol(g,muted?"mic-off":"mic",VisualDesign.CenteredRect(mic,14,16),uncertain?Muted(dark):muted?red:Fg(dark));},true,1,1,null,group==null?null:(RectangleF?)group.Viewport);
        }
        internal static void RingGauge(Graphics g,BatteryView view,string icon,float top,bool dark,bool sleeping=false,float batteryProgress=1,string deviceKey=null) {
            var palette=ThemePalette.Current(dark);var outer=VisualDesign.BatteryRingRect(top);float width=VisualDesign.BatteryRingWidth;var circle=outer;circle.Inflate(-width/2,-width/2);
            using(var pen=new Pen(VisualDesign.HighContrast?SystemColors.WindowText:palette.Track,VisualDesign.HighContrast?1:width))g.DrawEllipse(pen,circle);
            bool reading=view!=null&&view.Percent.HasValue&&!sleeping;float percent=(reading?Math.Max(0,Math.Min(100,view.Percent.Value)):0)*VisualDesign.BatteryFillProgress(batteryProgress);
            Color ink=VisualDesign.HighContrast?SystemColors.Highlight:view!=null&&view.Fresh?(view.Charging?palette.Charging:ThemePalette.LevelColor(view.Percent,dark)):palette.Muted;
            if(percent==100){using(var pen=new Pen(ink,width))g.DrawEllipse(pen,circle);}
            else if(percent>0&&percent<=3){using(var brush=new SolidBrush(ink))g.FillEllipse(brush,outer.X+outer.Width/2-width/2,outer.Y,width,width);}
            else if(percent>3)using(var pen=new Pen(ink,width) {StartCap=LineCap.Round,EndCap=LineCap.Round})g.DrawArc(pen,circle,-90,percent*3.6f);
            DrawDeviceIcon(g,deviceKey,icon,VisualDesign.HeaderIconRect(top),reading?palette.Muted:palette.Tertiary,!reading,false,true);
            if(reading&&view.Charging){var badge=VisualDesign.RingChargeBadgeRect(top);using(var brush=new SolidBrush(palette.Card))g.FillEllipse(brush,badge);DrawSymbol(g,"bolt",VisualDesign.CenteredRect(badge,8,10),palette.Charging);}
        }
        static RectangleF RingNumber(Graphics g,BatteryView view,float top,bool dark,bool sleeping,bool draw) {
            bool reading=view!=null&&view.Percent.HasValue&&!sleeping;string text=sleeping?"休眠":reading?(view.Approximate?"≈":"")+view.Percent.Value:"--";
            var digits=reading?VisualDesign.BatteryDigitsRect(top):VisualDesign.BatteryPlaceholderRect(top);float size=reading?VisualDesign.BatteryDigitSize:13;
            var ink=InteractionLayout.LabelBounds(g,text,digits,size,true,StringAlignment.Far,StringTrimming.None);
            if(reading){var percentInk=InteractionLayout.LabelBounds(g,"%",VisualDesign.BatteryPercentRect(top),VisualDesign.BatteryPercentSize,true,StringAlignment.Near,StringTrimming.None);digits=VisualDesign.SnapTextRect(VisualDesign.AlignBatteryDigits(digits,ink,percentInk));ink=InteractionLayout.LabelBounds(g,text,digits,size,true,StringAlignment.Far,StringTrimming.None);}
            RectangleF number=ink;
            if(reading&&view.Charging){var bolt=VisualDesign.BatteryChargingRect(top,ink);if(draw)DrawSymbol(g,"bolt",bolt,ThemePalette.Current(dark).Charging);number=RectangleF.Union(number,bolt);}
            if(draw){DrawTabularLabel(g,text,digits,size,true,!reading?ThemePalette.Current(dark).Tertiary:!view.Fresh?Muted(dark):ThemePalette.IsLow(view,DeviceSettings.Current.WarningThreshold)?ThemePalette.LevelColor(0,dark):Fg(dark),StringAlignment.Far,StringTrimming.None);if(reading)DrawLabel(g,"%",VisualDesign.BatteryPercentRect(top),VisualDesign.BatteryPercentSize,true,Muted(dark),StringAlignment.Near,StringTrimming.None);}
            return number;
        }
        static void RingHeader(Graphics g,string name,string subtitle,string icon,BatteryView view,float top,bool dark,PanelFeedback feedback,int action,bool audioOnly=false,bool sleeping=false,float batteryProgress=1,string deviceKey=null,bool suppressHoverFill=false,float rightReserve=0f,string transportBadge=null) {
            var row=VisualDesign.HeaderRowRect(top);bool hover=feedback!=null&&(feedback.HoverAction==action||feedback.PressedAction==action),reveal=hover||feedback!=null&&feedback.KeyboardFocus==action;
            if(hover&&!suppressHoverFill){if(VisualDesign.HighContrast)FocusRing(g,row,Blue(dark),6,1);else Fill(g,row,ThemePalette.Current(dark).SegmentHover,0);}
            RingGauge(g,view,icon,top,dark,sleeping,batteryProgress,deviceKey);
            var number=audioOnly?new RectangleF(VisualDesign.PanelWidth-12-rightReserve,top,0,0):RingNumber(g,view,top,dark,sleeping,false);
            var focus=row;focus.Inflate(-2,-2);
            InteractionLayout.Paint(g,row,row,action,feedback,dark,false,delegate{
                var title=VisualDesign.HeaderTextRect(top,false,audioOnly,reveal);title.Width=Math.Max(1,Math.Min(title.Right,number.Left-(reveal?19:6))-title.Left);
                DrawLabel(g,name,title,VisualDesign.LargeFont?14:12.5f,true,Fg(dark),StringAlignment.Near);
                string status=sleeping?"休眠":RingStatus(view,subtitle);var statusRect=VisualDesign.HeaderTextRect(top,true,audioOnly,reveal);statusRect.Width=title.Width;
                var dot=VisualDesign.StatusDotRect(top);Color color=sleeping||view==null||!view.Fresh||!view.Percent.HasValue?ThemePalette.Current(dark).Tertiary:ThemePalette.IsLow(view,DeviceSettings.Current.WarningThreshold)?ThemePalette.LevelColor(0,dark):ThemePalette.LevelColor(100,dark);
                // Include the decorative dot in the measured header ink too.
                InteractionLayout.Include(dot);if(!InteractionLayout.Measuring)using(var brush=new SolidBrush(color))g.FillEllipse(brush,dot);statusRect.X+=dot.Width+4;statusRect.Width=Math.Max(1,statusRect.Width-dot.Width-4);
                if(!audioOnly&&!sleeping&&!String.IsNullOrEmpty(transportBadge)&&statusRect.Width>=52f){
                    float pillUsed=DrawTransportPill(g,statusRect,transportBadge,dark);
                    if(pillUsed>0f){statusRect.X+=pillUsed;statusRect.Width=Math.Max(1f,statusRect.Width-pillUsed);}
                }
                DrawLabel(g,status,statusRect,VisualDesign.SubtitleFontSize,false,Muted(dark),StringAlignment.Near);
                if(!audioOnly)RingNumber(g,view,top,dark,sleeping,true);
                if(reveal&&rightReserve<=0f)DrawSymbol(g,"chevron",VisualDesign.RingChevronRect(top,number),Muted(dark));
            },false,0,2,focus);
        }
        static void RingSeparator(Graphics g,float top,bool dark){using(var pen=new Pen(ThemePalette.Current(dark).PanelBorder,1))g.DrawLine(pen,12,top-.5f,VisualDesign.PanelWidth-12,top-.5f);}
        static GraphicsState BeginRingPanel(Graphics g,float bottom,bool dark) {
            g.SmoothingMode=SmoothingMode.AntiAlias;g.PixelOffsetMode=PixelOffsetMode.HighQuality;g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
            var surface = DrawPanelSurface(g, VisualDesign.PanelCardRect(0, bottom), dark, null);
            var saved = g.Save();
            using (var clip = VisualDesign.RoundRect(surface.X, surface.Y, surface.Width, surface.Height, ThemeSurfaceRenderer.CardRadius(ThemePalette.Current(dark))))
                g.SetClip(clip, CombineMode.Intersect);
            return saved;
        }
        static void PaintRing(Graphics g,BatteryReading current,BatteryReading lastGood,DpiConfig dpi,string dpiError,bool dark,HeadsetReading headset,AudioReading audio,float headsetProgress,PanelFeedback feedback,float batteryProgress) {
            feedback=feedback??new PanelFeedback();var pref=DeviceSettings.Current;var mouse=UiState.Mouse(current,lastGood,DateTime.UtcNow);var ear=UiState.Headset(headset,DateTime.UtcNow);var audioCard=VisualDesign.AudioCardFor(headset,audio);
            bool visible=VisualDesign.ShouldShowHeadset(headset)||audioCard!=null;float progress=visible?Math.Max(0,Math.Min(1,headsetProgress)):0;
            bool hideVol=pref!=null&&pref.HideMainPanelVolume;
            float top=VisualDesign.MouseCardHeight(dpi)+VisualDesign.DeviceGap;
            float cardBottom=VisualDesign.MouseCardHeight(dpi)+VisualDesign.SecondCardStep*progress;
            var volume=hideVol?new RectangleF(0,cardBottom,VisualDesign.PanelWidth,0):new RectangleF(0,cardBottom+VisualDesign.DeviceGap,VisualDesign.PanelWidth,VisualDesign.CurrentSystemVolumeHeight);
            var saved=BeginRingPanel(g,hideVol?cardBottom:volume.Bottom,dark);
            RingHeader(g,pref.MouseAlias,MouseSubtitle(mouse,dpi,dpiError),"mouse",mouse,0,dark,feedback,2,false,false,batteryProgress,"native:mouse",false,0f,ResolveTransportBadge(null,true,false));NativeDpiControls(g,dpi,0,dark,feedback);
            if(progress>0){RingSeparator(g,top,dark);var clip=g.Save();g.SetClip(new RectangleF(0,top,VisualDesign.PanelWidth,VisualDesign.HeadsetCardHeight*progress),CombineMode.Intersect);
                RingHeader(g,audioCard==null?pref.HeadsetAlias:(audioCard.Title??"耳机"),audioCard==null?HeadsetSubtitle(ear):audioCard.Subtitle,audioCard==null?"headset":(audioCard.Kind??"headset"),audioCard==null?ear:null,top,dark,feedback,audioCard==null?3:200,audioCard!=null,false,batteryProgress,audioCard==null?"native:headset":null,false,0f,audioCard==null?ResolveTransportBadge(null,false,true):null);AudioControls(g,top,audio,audioCard,dark,feedback);g.Restore(clip);
            }
            if(!hideVol){RingSeparator(g,volume.Top,dark);SystemVolume(g,volume,audio,dark,feedback,false);}g.Restore(saved);
            string failure=feedback.DpiFailure??feedback.AudioFailure;
            string status=!String.IsNullOrEmpty(failure)?failure:feedback.ManualRefreshing?"正在同步…":feedback.ShowPendingHints&&feedback.PendingStage>=0?Localization.T("popup.dpi.pending","DPI 等待确认…"):feedback.ShowPendingHints&&!String.IsNullOrEmpty(feedback.PendingOutput)?Localization.T("popup.audio.output_pending","音源等待确认…"):mouse.Percent.HasValue&&!mouse.Fresh?"上次确认 "+mouse.TimeText:visible&&ear.Percent.HasValue&&!ear.Fresh?"耳机上次 "+ear.TimeText:UiState.SyncText(mouse,DateTime.UtcNow);
            float footer=volume.Bottom+VisualDesign.MainFooterGap;DrawFooterCard(g,footer,dark);DrawSync(g,status,footer,PopupPages.NativeFooterTextRight(footer),dark,!String.IsNullOrEmpty(failure),feedback);DrawFooterUtilities(g,footer,false,RectangleF.Empty,dark,feedback);DrawMore(g,footer,dark,feedback);
        }
        static void WirelessDpiControls(Graphics g,TrayContext owner,WirelessCard card,int index,bool dark,PanelFeedback feedback,WirelessLayout layout=null) {
            int[] stages=WirelessLayout.EffectiveDpiStages(card.Device);int count=stages.Length;if(count==0)return;
            var dpi=card.Device.Dpi;bool enabled=owner.CanSetWirelessDpi(card.Id,dpi.TargetToken),confirmed=WirelessLayout.DpiFresh(card.Device)&&String.IsNullOrEmpty(owner.WirelessDpiFailure(card.Id,dpi.TargetToken));int? pending=owner.DesiredWirelessDpi(card.Id,dpi.TargetToken);
            Fill(g,layout!=null&&layout.Grid!=null?layout.Grid.Group(card).Track:VisualDesign.StageTrackRect(card.Top,count),Track(dark),9);
            for(int i=0;i<count;i++){var rect=WirelessLayout.DpiRect(card,i);int id=WirelessLayout.DpiActionId(index,i);bool selected=confirmed&&dpi.Current==stages[i];Selection(g,rect,stages[i].ToString(),null,selected,enabled||selected&&pending.HasValue,enabled&&feedback.HoverAction==id,enabled&&feedback.PressedAction==id,pending==stages[i],dark,feedback.KeyboardFocus==id,layout!=null&&layout.Grid!=null?layout.Grid.GroupSurface:VisualDesign.PanelCardRect(card.Top,card.Height),id,null,layout!=null&&layout.Grid!=null?(RectangleF?)layout.Grid.Viewport:null);}
        }
        static RectangleF GridNumber(Graphics g,WirelessCard card,bool dark,bool draw) {
            var tile=card.Tile;var view=card.Battery;bool sleeping=RingSleeping(card.Device),reading=view!=null&&view.Percent.HasValue&&!sleeping;
            string text=sleeping?"休眠":reading?(view.Approximate?"≈":"")+view.Percent.Value:"--";float size=reading?(VisualDesign.LargeFont?30:26):13;
            var digits=GridLayout.Number(tile);bool wide=tile.Width>GridLayout.TileWidth;var alignment=wide?StringAlignment.Far:StringAlignment.Near;if(reading)digits.Width-=18;
            var ink=InteractionLayout.LabelBounds(g,text,digits,size,true,alignment,StringTrimming.None);digits.Y+=GridLayout.NumberBaseline(tile)-ink.Bottom;digits=VisualDesign.SnapTextRect(digits);ink=InteractionLayout.LabelBounds(g,text,digits,size,true,alignment,StringTrimming.None);
            if(draw)DrawTabularLabel(g,text,digits,size,true,!reading?ThemePalette.Current(dark).Tertiary:!view.Fresh?Muted(dark):ThemePalette.IsLow(view,DeviceSettings.Current.WarningThreshold)?ThemePalette.LevelColor(0,dark):Fg(dark),alignment,StringTrimming.None);
            if(reading){float percentSize=VisualDesign.LargeFont?13:12;var percent=new RectangleF(ink.Right+1,digits.Y,18,22);var percentInk=InteractionLayout.LabelBounds(g,"%",percent,percentSize,true,StringAlignment.Near,StringTrimming.None);percent.X+=ink.Right+1-percentInk.Left;percent.Y+=ink.Bottom-percentInk.Bottom;percent=VisualDesign.SnapTextRect(percent);if(draw)DrawLabel(g,"%",percent,percentSize,true,Muted(dark),StringAlignment.Near,StringTrimming.None);ink=RectangleF.Union(ink,InteractionLayout.LabelBounds(g,"%",percent,percentSize,true,StringAlignment.Near,StringTrimming.None));}
            return ink;
        }
        static void ResolveAmbientColors(string style, bool dark, out Color c1, out Color c2, out Color bgTint) {
            string s = ShowcaseDeviceEntry.NormalizeAmbientStyle(style);
            if (s == "gold") {
                c1 = Color.FromArgb(245, 196, 81); c2 = Color.FromArgb(217, 119, 6);
                bgTint = dark ? Color.FromArgb(28, 245, 196, 81) : Color.FromArgb(18, 217, 119, 6);
                return;
            }
            if (s == "aurora") {
                c1 = Color.FromArgb(45, 212, 191); c2 = Color.FromArgb(56, 189, 248);
                bgTint = dark ? Color.FromArgb(26, 45, 212, 191) : Color.FromArgb(16, 14, 165, 233);
                return;
            }
            if (s == "obsidian") {
                c1 = dark ? Color.FromArgb(148, 163, 184) : Color.FromArgb(71, 85, 105);
                c2 = dark ? Color.FromArgb(56, 189, 248) : Color.FromArgb(30, 41, 59);
                bgTint = dark ? Color.FromArgb(24, 148, 163, 184) : Color.FromArgb(14, 51, 65, 85);
                return;
            }
            if (s == "sakura") {
                c1 = Color.FromArgb(244, 114, 182); c2 = Color.FromArgb(192, 132, 252);
                bgTint = dark ? Color.FromArgb(28, 244, 114, 182) : Color.FromArgb(18, 219, 39, 119);
                return;
            }
            if (s == "cyber") {
                c1 = Color.FromArgb(34, 211, 238); c2 = Color.FromArgb(168, 85, 247);
                bgTint = dark ? Color.FromArgb(30, 34, 211, 238) : Color.FromArgb(16, 124, 58, 237);
                return;
            }
            c1 = ThemePalette.Current(dark).Accent;
            c2 = dark ? Color.FromArgb(56, 189, 248) : Color.FromArgb(14, 165, 233);
            bgTint = dark ? Color.FromArgb(30, c1) : Color.FromArgb(20, c1);
        }
        static void ResolveShowcaseCardPalette(string effStyle, bool dark, SupporterBadgeInfo badge, out bool richFinish, out bool darkSurface, out Color tone, out Color fgMain, out Color fgSub) {
            string s = ShowcaseDeviceEntry.NormalizeAmbientStyle(effStyle);
            richFinish = s == "gold" || s == "aurora" || s == "obsidian" || s == "sakura" || s == "cyber";
            if (!richFinish) {
                darkSurface = dark;
                tone = ThemePalette.Current(dark).Accent;
                fgMain = Fg(dark);
                fgSub = Muted(dark);
                return;
            }
            darkSurface = dark || s == "obsidian" || s == "cyber";
            Color bgA, bgB, bgC, c1, c2, bgTint;
            ResolveAmbientColors(s, darkSurface, out c1, out c2, out bgTint);
            SupporterBadgeVerifier.ResolveCardThemeColors(s, darkSurface, badge, c1, out bgA, out bgB, out bgC, out tone, out fgMain, out fgSub);
        }
        static float EaseInOutCubic(float t) {
            if (t <= 0f) return 0f;
            if (t >= 1f) return 1f;
            return t < 0.5f ? 4f * t * t * t : 1f - (float)Math.Pow(-2f * t + 2f, 3) / 2f;
        }
        static int ClampAlpha(int a) {
            return a < 0 ? 0 : (a > 255 ? 255 : a);
        }
        static bool HasFramedShowcaseBorder(WirelessCard card, SupporterBadgeInfo badge) {
            if (card == null || VisualDesign.HighContrast) return false;
            if (card.ShowcaseDisplay) return true;
            if (card.ShowcaseAudio && card.Showcase != null) {
                return SupporterTrialManager.EffectiveAmbientStyleForUser(card.Showcase, badge) != "none";
            }
            return false;
        }
        static void DrawPanelShadowOnly(Graphics g, RectangleF rect, bool dark, float radius) {
            if (VisualDesign.HighContrast) return;
            var palette = ThemePalette.Current(dark);
            if (!palette.Elevated) return;
            Fill(g, VisualDesign.PanelShadowRect(rect, 2), palette.PanelShadowFar, radius);
            Fill(g, VisualDesign.PanelShadowRect(rect, 1), palette.PanelShadowNear, radius);
        }
        internal static void DrawShowcaseAmbientBorder(Graphics g, RectangleF surface, ShowcaseDeviceEntry sd, PanelFeedback feedback, bool dark, bool hovered, bool pressed, float radius, float? explicitPhase = null, string explicitStyle = null, bool paintRichBackdrop = false) {
            if (sd == null && String.IsNullOrEmpty(explicitStyle)) return;
            if (VisualDesign.HighContrast) return;
            if (surface.Width <= 4f || surface.Height <= 4f) return;
            var badge = feedback != null ? feedback.ActiveSupporterBadge : null;
            string eff = !String.IsNullOrEmpty(explicitStyle)
                ? ShowcaseDeviceEntry.NormalizeAmbientStyle(explicitStyle)
                : SupporterTrialManager.EffectiveAmbientStyleForUser(sd, badge);
            if (eff == "none" && !hovered) return;
            string drawStyle = eff == "none" ? "subtle" : eff;
            bool richStyle = drawStyle != "subtle";
            bool darkSurface = dark || (richStyle && (drawStyle == "obsidian" || drawStyle == "cyber"));
            Color c1, c2, bgTint;
            ResolveAmbientColors(drawStyle, richStyle ? darkSurface : dark, out c1, out c2, out bgTint);
            float phase = explicitPhase.HasValue ? explicitPhase.Value : (feedback != null ? feedback.AmbientPhase : 0f);
            phase = phase - (float)Math.Floor(phase);
            float angle = PopupPages.Reduced ? 135f : (phase * 360f) % 360f;
            var outer = new RectangleF(surface.X + 0.5f, surface.Y + 0.5f, Math.Max(2f, surface.Width - 1f), Math.Max(2f, surface.Height - 1f));
            float outerR = Math.Max(1f, radius);
            using (var outerPath = VisualDesign.RoundRect(outer.X, outer.Y, outer.Width, outer.Height, outerR)) {
                var saved = g.Save();
                try {
                    g.SetClip(outerPath, CombineMode.Intersect);
                    // 1. Rich supporter 3-stop material backdrop or subtle diagonal two-tone wash
                    if (paintRichBackdrop && richStyle) {
                        Color bgA, bgB, bgC, tone, fgMain, fgSub;
                        SupporterBadgeVerifier.ResolveCardThemeColors(drawStyle, darkSurface, badge, c1, out bgA, out bgB, out bgC, out tone, out fgMain, out fgSub);
                        if (hovered && !pressed) {
                            bgA = ThemePalette.Blend(bgA, Color.White, darkSurface ? 16 : 10);
                            bgC = ThemePalette.Blend(bgC, tone, darkSurface ? 18 : 10);
                        } else if (pressed) {
                            bgA = ThemePalette.Blend(bgA, Color.Black, darkSurface ? 18 : 8);
                            bgC = ThemePalette.Blend(bgC, tone, darkSurface ? 12 : 8);
                        }
                        using (var grad = new LinearGradientBrush(outer, bgA, bgC, 125f)) {
                            var cb = new ColorBlend(3);
                            cb.Colors = new[] { bgA, bgB, bgC };
                            cb.Positions = new[] { 0f, 0.52f, 1f };
                            grad.InterpolationColors = cb;
                            g.FillRectangle(grad, outer);
                        }
                        PaintCardFinishTexture(g, outer, drawStyle, tone, darkSurface);
                    } else if (!pressed && (hovered || eff != "none")) {
                        int washA = dark ? (hovered ? 44 : (richStyle ? 32 : 20)) : (hovered ? 32 : (richStyle ? 22 : 15));
                        using (var washBrush = new LinearGradientBrush(outer, Color.FromArgb(ClampAlpha(washA), c1), Color.FromArgb(ClampAlpha((int)(washA * 0.45f)), c2), (angle + 25f) % 360f)) {
                            g.FillRectangle(washBrush, outer);
                        }
                    }
                    // 2. Soft inner bloom clipped strictly inside outerPath so zero glow spills outward
                    if (!PopupPages.Reduced) {
                        int bloomA1 = ClampAlpha(hovered ? (richStyle ? 94 : 66) : (richStyle ? 60 : 36));
                        int bloomA2 = ClampAlpha(hovered ? (richStyle ? 68 : 44) : (richStyle ? 38 : 22));
                        using (var gb = new LinearGradientBrush(outer, Color.FromArgb(bloomA1, c1), Color.FromArgb(bloomA2, c2), (angle + 90f) % 360f))
                        using (var gpen = new Pen(gb, richStyle ? 3.4f : 2.4f)) {
                            g.DrawPath(gpen, outerPath);
                        }
                    }
                    // 3. 5-stop Gaussian breathing specular glint (active during first 52% of cycle, rests for 48%)
                    if (!PopupPages.Reduced && outer.Width > 32f && outer.Height > 24f && phase < 0.52f) {
                        float sweepT = EaseInOutCubic(phase / 0.52f);
                        float sweepSpan = Math.Max(56f, outer.Width * (richStyle ? 0.44f : 0.36f));
                        float sweepX = outer.X - sweepSpan + (outer.Width + sweepSpan * 2f) * sweepT;
                        var bandRect = new RectangleF(sweepX, outer.Y, sweepSpan, outer.Height);
                        Color coreRgb = darkSurface
                            ? ThemePalette.Blend(c1, Color.White, 210)
                            : ThemePalette.Blend(c1, Color.White, richStyle ? 55 : 25);
                        int coreA = ClampAlpha(darkSurface ? (richStyle ? 56 : 36) : (richStyle ? 50 : 34));
                        int shoulderA = ClampAlpha((int)Math.Round(coreA * 0.34f));
                        using (var sb = new LinearGradientBrush(bandRect, Color.FromArgb(0, coreRgb), Color.FromArgb(coreA, coreRgb), 18f)) {
                            var scb = new ColorBlend(5);
                            scb.Positions = new[] { 0f, 0.28f, 0.50f, 0.72f, 1f };
                            scb.Colors = new[] {
                                Color.FromArgb(0, coreRgb),
                                Color.FromArgb(shoulderA, coreRgb),
                                Color.FromArgb(coreA, coreRgb),
                                Color.FromArgb(shoulderA, coreRgb),
                                Color.FromArgb(0, coreRgb)
                            };
                            sb.InterpolationColors = scb;
                            g.FillRectangle(sb, bandRect);
                        }
                    }
                    // 4. 1px glass/metallic bevel inner rim
                    var bevelRect = new RectangleF(outer.X + 1.0f, outer.Y + 1.0f, Math.Max(2f, outer.Width - 2.0f), Math.Max(2f, outer.Height - 2.0f));
                    float bevelR = Math.Max(1f, outerR - 1.0f);
                    using (var bevelPath = VisualDesign.RoundRect(bevelRect.X, bevelRect.Y, bevelRect.Width, bevelRect.Height, bevelR))
                    using (var bevelBrush = new LinearGradientBrush(bevelRect, Color.FromArgb(darkSurface ? 54 : 150, Color.White), Color.FromArgb(darkSurface ? 22 : 42, c2), LinearGradientMode.Vertical)) {
                        var bcb = new ColorBlend(3);
                        bcb.Positions = new[] { 0f, 0.35f, 1f };
                        bcb.Colors = new[] {
                            Color.FromArgb(darkSurface ? 54 : 150, Color.White),
                            Color.FromArgb(0, Color.White),
                            Color.FromArgb(darkSurface ? 22 : 42, c2)
                        };
                        bevelBrush.InterpolationColors = bcb;
                        using (var bevelPen = new Pen(bevelBrush, 1.0f)) {
                            g.DrawPath(bevelPen, bevelPath);
                        }
                    }
                } finally { g.Restore(saved); }
                // 5. Closed seamless 5-stop rotating ambient outer border (0f == 1f for zero seam)
                int baseA = pressed ? 245 : (hovered ? 235 : (richStyle ? 215 : 158));
                Color edgeLow = Color.FromArgb(ClampAlpha((int)(baseA * 0.38f)), c2);
                Color peakMain = darkSurface
                    ? Color.FromArgb(ClampAlpha(baseA + 28), ThemePalette.Blend(c1, Color.White, richStyle ? 185 : 145))
                    : Color.FromArgb(ClampAlpha(baseA + 32), richStyle ? c1 : ThemePalette.Blend(c1, c2, 95));
                Color peakSub = Color.FromArgb(ClampAlpha((int)(baseA * 0.82f)), c1);
                using (var brush = new LinearGradientBrush(outer, edgeLow, edgeLow, angle)) {
                    var cb = new ColorBlend(5);
                    cb.Positions = new[] { 0f, 0.22f, 0.50f, 0.78f, 1f };
                    cb.Colors = new[] {
                        edgeLow,
                        peakMain,
                        Color.FromArgb(ClampAlpha((int)(baseA * 0.52f)), c2),
                        peakSub,
                        edgeLow
                    };
                    brush.InterpolationColors = cb;
                    using (var pen = new Pen(brush, hovered ? 1.85f : (richStyle ? 1.65f : 1.35f))) {
                        g.DrawPath(pen, outerPath);
                    }
                }
            }
        }
        static float LookupShowcasePeak(WirelessCard card, PanelFeedback feedback) {
            if (card == null || card.Showcase == null || feedback == null || feedback.AudioEndpointPeaks == null) return 0f;
            float p1 = 0f, p2 = 0f;
            if (!String.IsNullOrEmpty(card.Showcase.InputEndpointId)) feedback.AudioEndpointPeaks.TryGetValue(card.Showcase.InputEndpointId, out p1);
            if (!String.IsNullOrEmpty(card.Showcase.OutputEndpointId)) feedback.AudioEndpointPeaks.TryGetValue(card.Showcase.OutputEndpointId, out p2);
            return Math.Max(0f, Math.Min(1f, Math.Max(p1, p2)));
        }
        static void DrawMiniAudioWaveform(Graphics g, RectangleF rect, float peak, bool muted, Color accent, bool dark, float phase) {
            int bars = 5;
            float barW = 2.6f;
            float gap = (rect.Width - bars * barW) / (bars - 1);
            float[] weights = { 0.55f, 0.92f, 1.0f, 0.84f, 0.48f };
            Color ink = muted ? ThemePalette.LevelColor(10, dark) : (peak > 0.03f ? accent : Muted(dark));
            using (var brush = new SolidBrush(Color.FromArgb(muted ? 175 : (peak > 0.03f ? 235 : 105), ink))) {
                for (int i = 0; i < bars; i++) {
                    float h;
                    if (muted || peak <= 0.02f) {
                        h = 3f;
                    } else {
                        float wave = 0.78f + 0.22f * (float)Math.Sin((phase * Math.PI * 2.0) + i * 1.15);
                        h = Math.Max(3f, Math.Min(rect.Height, rect.Height * Math.Min(1f, peak * 1.55f * weights[i] * wave)));
                    }
                    float x = rect.X + i * (barW + gap);
                    float y = rect.Y + (rect.Height - h) / 2f;
                    using (var rp = VisualDesign.RoundRect(x, y, barW, h, barW / 2f)) g.FillPath(brush, rp);
                }
            }
            if (muted) {
                using (var slash = new Pen(ThemePalette.LevelColor(10, dark), 1.3f)) {
                    slash.StartCap = LineCap.Round; slash.EndCap = LineCap.Round;
                    g.DrawLine(slash, rect.X, rect.Bottom - 1f, rect.Right, rect.Y + 1f);
                }
            }
        }
        static string ShowcaseActionPillText(ShowcaseDeviceEntry sd, TrayContext owner, out bool isActiveScene) {
            isActiveScene = false;
            if (sd == null) return "展示";
            string act = ShowcaseDeviceEntry.NormalizeActionType(sd.ActionType);
            if (act == "url" && ShowcaseDeviceEntry.IsSafeActionUrl(sd.ActionTarget)) return "驱动 ↗";
            if (act == "photo") return "铭牌";
            if (act == "scene" && !String.IsNullOrWhiteSpace(sd.ActionTarget)) {
                string label = sd.ActionTarget.Trim();
                var pref = DeviceSettings.Current;
                if (pref != null && pref.SceneAutomation != null && pref.SceneAutomation.Presets != null) {
                    var found = pref.SceneAutomation.Presets.Find(delegate(ScenePresetRule r) {
                        return r != null && String.Equals(r.Id, label, StringComparison.OrdinalIgnoreCase);
                    });
                    if (found != null && !String.IsNullOrWhiteSpace(found.Name)) label = found.Name;
                }
                if (owner != null && !String.IsNullOrEmpty(owner.ActiveSceneName) && String.Equals(owner.ActiveSceneName, label, StringComparison.OrdinalIgnoreCase)) {
                    isActiveScene = true;
                    return "● " + label;
                }
                return label.Length > 6 ? label.Substring(0, 6) : label;
            }
            if (!String.IsNullOrWhiteSpace(sd.BadgeTag)) {
                string t = sd.BadgeTag.Trim();
                return t.Length > 7 ? t.Substring(0, 7) : t;
            }
            int days = sd.CompanionDays(DateTime.Now);
            return days > 0 ? (days + "天") : "展示";
        }
        static void ShowcaseDisplayCard(Graphics g, TrayContext owner, WirelessLayout layout, WirelessCard card, bool dark, PanelFeedback feedback, bool ringStyle) {
            int dIdx = 0;
            for (int i = 0; i < layout.All.Count; i++) {
                var c = layout.All[i];
                if (c != null && c.ShowcaseDisplay) { if (c == card) break; dIdx++; }
            }
            int actionId = PopupPages.ShowcaseActionIdBase + dIdx;
            bool hovered = feedback != null && (feedback.HoverAction == actionId || feedback.KeyboardFocus == actionId);
            bool pressed = feedback != null && feedback.PressedAction == actionId;
            var palette = ThemePalette.Current(dark);
            var badge = feedback != null ? feedback.ActiveSupporterBadge : null;
            string effStyle = card.Showcase != null ? SupporterTrialManager.EffectiveAmbientStyleForUser(card.Showcase, badge) : "none";
            bool richFinish, darkSurface;
            Color tone, fgMain, fgSub;
            ResolveShowcaseCardPalette(effStyle, dark, badge, out richFinish, out darkSurface, out tone, out fgMain, out fgSub);
            Color c1, c2, bgTint;
            ResolveAmbientColors(effStyle == "none" ? "subtle" : effStyle, richFinish ? darkSurface : dark, out c1, out c2, out bgTint);

            var surface = ringStyle ? new RectangleF(5f, card.Top + 3f, VisualDesign.PanelWidth - 10f, card.Height - 6f) : VisualDesign.PanelCardRect(card.Top, card.Height);
            if (!ringStyle) {
                if (richFinish && !VisualDesign.HighContrast) DrawPanelShadowOnly(g, surface, dark, VisualDesign.MainCardRadius);
                else DrawPanelCard(g, card.Top, card.Height, dark, null);
            }
            else if (hovered && VisualDesign.HighContrast) FocusRing(g, surface, Blue(dark), 10, 1);
            else if (hovered && !richFinish) Fill(g, surface, palette.SegmentHover, 10f);
            DrawShowcaseAmbientBorder(g, surface, card.Showcase, feedback, dark, hovered, pressed, ringStyle ? 10f : VisualDesign.MainCardRadius, null, null, true);

            Color ringAccent = richFinish ? tone : (effStyle == "none" ? palette.Accent : c1);
            Color titleFg = richFinish ? fgMain : Fg(dark);
            Color subFg = richFinish ? fgSub : Muted(dark);
            string icon = (card.Id == "empty" || String.IsNullOrEmpty(card.Kind) || card.Kind == "info") ? "info" : ControlCenterTokens.SymbolForKind(card.Kind);
            if (ringStyle) {
                var outer = VisualDesign.BatteryRingRect(card.Top);
                if (!VisualDesign.HighContrast) {
                    var halo = outer; halo.Inflate(-0.4f, -0.4f);
                    using (var haloPen = new Pen(Color.FromArgb(richFinish ? 48 : 28, ringAccent), 2.6f)) g.DrawEllipse(haloPen, halo);
                }
                var circle = outer; circle.Inflate(-1.5f, -1.5f);
                if (richFinish && !VisualDesign.HighContrast) {
                    using (var disc = new SolidBrush(Color.FromArgb(darkSurface ? 44 : 132, Color.White))) g.FillEllipse(disc, circle);
                }
                using (var pen = new Pen(Color.FromArgb(richFinish ? (darkSurface ? 175 : 155) : (effStyle == "none" ? (dark ? 62 : 46) : 124), ringAccent), richFinish ? 1.7f : 1.5f)) g.DrawEllipse(pen, circle);
                DrawDeviceIcon(g, card.Id, icon, VisualDesign.HeaderIconRect(card.Top), titleFg, false, false, true);
            } else {
                Color tileBg = (richFinish && !VisualDesign.HighContrast) ? Color.FromArgb(darkSurface ? 40 : 124, Color.White) : Track(dark);
                Fill(g, VisualDesign.IconTileRect(card.Top), tileBg, VisualDesign.IconTileRadius);
                DrawDeviceIcon(g, card.Id, icon, VisualDesign.HeaderIconRect(card.Top), titleFg);
            }
            bool activeScene;
            string pillText = ShowcaseActionPillText(card.Showcase, owner, out activeScene);
            float pillW = Math.Max(42f, Math.Min(74f, pillText.Length * (VisualDesign.LargeFont ? 12.5f : 11f) + 16f));
            float pillH = VisualDesign.LargeFont ? 24f : 22f;
            var pillRect = new RectangleF(VisualDesign.PanelWidth - pillW - 11f, card.Top + (ringStyle ? (card.Height - pillH) / 2f : (VisualDesign.HeaderHeight - pillH) / 2f), pillW, pillH);
            Color pillAccent = activeScene ? (richFinish && darkSurface ? tone : palette.Accent) : ringAccent;
            int pillFillA = activeScene ? (darkSurface ? (hovered ? 136 : 116) : (hovered ? 72 : 56)) : (richFinish && darkSurface ? (hovered ? 76 : 54) : (dark ? (hovered ? 54 : 36) : (hovered ? 40 : 24)));
            Color pillFill = Color.FromArgb(ClampAlpha(pillFillA), pillAccent);
            Color pillFillTop = Color.FromArgb(ClampAlpha(pillFillA + (hovered ? 26 : 16)), ThemePalette.Blend(pillAccent, Color.White, darkSurface ? 90 : 120));
            Color pillBorder = Color.FromArgb(ClampAlpha(activeScene ? (darkSurface ? 235 : 205) : (richFinish && darkSurface ? (hovered ? 210 : 165) : (hovered ? 165 : 115))), pillAccent);
            Color pillTextColor = activeScene
                ? (darkSurface ? Color.White : pillAccent)
                : (richFinish ? (darkSurface ? ThemePalette.Blend(tone, Color.White, 125) : fgMain) : pillAccent);
            using (var pillPath = VisualDesign.RoundRect(pillRect.X, pillRect.Y, pillRect.Width, pillRect.Height, pillH / 2f)) {
                using (var pgb = new LinearGradientBrush(pillRect, pillFillTop, pillFill, LinearGradientMode.Vertical)) g.FillPath(pgb, pillPath);
                if (!VisualDesign.HighContrast && pillRect.Width > pillH + 6f) {
                    using (var pTop = new Pen(Color.FromArgb(darkSurface ? 56 : 118, Color.White), 1f)) {
                        g.DrawLine(pTop, pillRect.X + pillH / 2f, pillRect.Y + 1.2f, pillRect.Right - pillH / 2f, pillRect.Y + 1.2f);
                    }
                }
            }
            using (var pp = VisualDesign.RoundRect(pillRect.X + 0.5f, pillRect.Y + 0.5f, pillRect.Width - 1f, pillRect.Height - 1f, pillH / 2f))
            using (var ppen = new Pen(pillBorder, 1f)) g.DrawPath(ppen, pp);
            DrawLabel(g, pillText, pillRect, VisualDesign.LargeFont ? 11.5f : 10.5f, activeScene || richFinish, pillTextColor, StringAlignment.Center);

            var title = VisualDesign.HeaderTextRect(card.Top, false, true, false);
            title.Width = Math.Max(20f, pillRect.Left - 8f - title.Left);
            DrawLabel(g, card.Name, title, VisualDesign.DeviceNameFontSize, true, titleFg, StringAlignment.Near);
            var sub = VisualDesign.HeaderTextRect(card.Top, true, true, false);
            sub.Width = title.Width;
            DrawLabel(g, card.Subtitle ?? "桌面展示", sub, VisualDesign.SubtitleFontSize, false, subFg, StringAlignment.Near);

            if (!ringStyle) {
                var accentBar = new RectangleF(12f, card.Top + card.Height - 8f, VisualDesign.PanelWidth - 24f, 2.5f);
                using (var ab = new LinearGradientBrush(accentBar, Color.FromArgb(richFinish ? 195 : 165, c1), Color.FromArgb(richFinish ? 95 : 70, c2), 0f))
                using (var rp = VisualDesign.RoundRect(accentBar.X, accentBar.Y, accentBar.Width, accentBar.Height, 1.25f)) g.FillPath(ab, rp);
            }
            if (feedback != null && feedback.KeyboardFocus == actionId) {
                var fr = new RectangleF(2f, card.Top + 2f, VisualDesign.PanelWidth - 4f, card.Height - 4f);
                FocusRing(g, fr, Blue(dark), ringStyle ? 10f : 8f, 1.5f);
            }
        }
        static void PaintCornerAura(Graphics g, float cx, float cy, float rx, float ry, Color centerColor) {
            using (var ep = new GraphicsPath()) {
                ep.AddEllipse(cx - rx, cy - ry, rx * 2f, ry * 2f);
                using (var pgb = new PathGradientBrush(ep)) {
                    pgb.CenterColor = centerColor;
                    pgb.SurroundColors = new[] { Color.Transparent };
                    g.FillPath(pgb, ep);
                }
            }
        }
        static void PaintCardFinishTexture(Graphics g, RectangleF surface, string effTheme, Color tone, bool darkCard) {
            if (effTheme == "obsidian") {
                using (var p1 = new Pen(Color.FromArgb(18, 255, 255, 255), 1f))
                using (var p2 = new Pen(Color.FromArgb(18, 0, 0, 0), 1f)) {
                    for (float x = surface.X - surface.Height; x < surface.Right + surface.Height; x += 8f) {
                        g.DrawLine(p1, x, surface.Top, x + surface.Height, surface.Bottom);
                        g.DrawLine(p2, x, surface.Bottom, x + surface.Height, surface.Top);
                    }
                }
            } else if (effTheme == "cyber") {
                using (var gridPen = new Pen(Color.FromArgb(26, 56, 189, 248), 1f)) {
                    for (float x = surface.X + 16f; x < surface.Right; x += 22f) g.DrawLine(gridPen, x, surface.Top, x, surface.Bottom);
                    for (float y = surface.Y + 14f; y < surface.Bottom; y += 16f) g.DrawLine(gridPen, surface.Left, y, surface.Right, y);
                }
            } else if (effTheme == "gold") {
                using (var p = new Pen(Color.FromArgb(darkCard ? 18 : 24, tone), 1f)) {
                    for (float x = surface.X - surface.Height; x < surface.Right + surface.Height; x += 18f) {
                        g.DrawLine(p, x, surface.Top, x + surface.Height * 0.7f, surface.Bottom);
                    }
                }
            } else if (effTheme == "aurora") {
                PaintCornerAura(g, surface.Right - surface.Width * 0.14f, surface.Top + surface.Height * 0.22f, surface.Width * 0.42f, surface.Height * 0.92f, Color.FromArgb(darkCard ? 66 : 52, 45, 212, 191));
                PaintCornerAura(g, surface.Left + surface.Width * 0.16f, surface.Bottom - surface.Height * 0.15f, surface.Width * 0.40f, surface.Height * 0.85f, Color.FromArgb(darkCard ? 58 : 44, 129, 140, 248));
            } else if (effTheme == "sakura") {
                PaintCornerAura(g, surface.Right - surface.Width * 0.12f, surface.Top + surface.Height * 0.20f, surface.Width * 0.42f, surface.Height * 0.92f, Color.FromArgb(darkCard ? 68 : 54, 244, 114, 182));
                PaintCornerAura(g, surface.Left + surface.Width * 0.18f, surface.Bottom - surface.Height * 0.18f, surface.Width * 0.38f, surface.Height * 0.85f, Color.FromArgb(darkCard ? 54 : 42, 192, 132, 252));
            }
        }
        static void DrawSupporterStrip(Graphics g, WirelessLayout layout, bool dark, PanelFeedback feedback) {
            if (layout == null || !layout.HasSupporterStrip || layout.SupporterStripRect.Height <= 0f) return;
            var rect = layout.SupporterStripRect;
            var badge = feedback != null ? feedback.ActiveSupporterBadge : null;
            bool hovered = feedback != null && (feedback.HoverAction == PopupPages.SupporterBannerActionId || feedback.PressedAction == PopupPages.SupporterBannerActionId);
            bool focused = feedback != null && feedback.KeyboardFocus == PopupPages.SupporterBannerActionId;
            var surface = new RectangleF(rect.X + 0.5f, rect.Y + 0.5f, rect.Width - 1f, rect.Height - 1f);
            // Draw opaque panel backing first so WS_EX_LAYERED never leaks desktop wallpaper through the strip.
            Fill(g, surface, ThemePalette.Current(dark).Card, 9f);
            if (badge != null) {
                string cardTheme = DeviceSettings.Current != null ? DeviceSettings.Current.SupporterBadgeTheme : "gold";
                string effTheme = SupporterBadgeVerifier.EffectiveCardTheme(cardTheme, badge);
                bool darkCard = dark || effTheme == "obsidian" || effTheme == "cyber";
                Color bgA, bgB, bgC, tone, fgMain, fgSub;
                SupporterBadgeVerifier.ResolveCardThemeColors(effTheme, darkCard, badge, badge.AccentColor(darkCard), out bgA, out bgB, out bgC, out tone, out fgMain, out fgSub);
                if (hovered) {
                    bgA = ThemePalette.Blend(bgA, Color.White, darkCard ? 16 : 10);
                    bgC = ThemePalette.Blend(bgC, tone, darkCard ? 18 : 10);
                }
                using (var path = VisualDesign.RoundRect(surface.X, surface.Y, surface.Width, surface.Height, 9f)) {
                    if (!VisualDesign.HighContrast) {
                        var saved = g.Save();
                        g.SetClip(path, CombineMode.Intersect);
                        using (var grad = new LinearGradientBrush(surface, bgA, bgC, 125f)) {
                            var cb = new ColorBlend(3);
                            cb.Colors = new[] { bgA, bgB, bgC };
                            cb.Positions = new[] { 0f, 0.52f, 1f };
                            grad.InterpolationColors = cb;
                            g.FillRectangle(grad, surface);
                        }
                        PaintCardFinishTexture(g, surface, effTheme, tone, darkCard);
                        using (var topLine = new Pen(Color.FromArgb(darkCard ? 54 : 135, Color.White), 1f)) {
                            g.DrawLine(topLine, surface.X + 9f, surface.Y + 1f, surface.Right - 9f, surface.Y + 1f);
                        }
                        g.Restore(saved);
                    } else {
                        Fill(g, surface, SystemColors.Window, 9f);
                    }
                    using (var pen = new Pen(VisualDesign.HighContrast ? SystemColors.Highlight : Color.FromArgb(hovered ? 235 : 175, tone), VisualDesign.HighContrast ? 1f : hovered ? 1.4f : 1.1f)) g.DrawPath(pen, path);
                }
                string sym = (badge.BadgeStyle == "star" && badge.IsFounder) ? "crown" : badge.BadgeStyle;
                var iconRect = new RectangleF(surface.X + 6f, surface.Y + (surface.Height - 18f) / 2f, 18f, 18f);
                SupporterBadgeVerifier.DrawBadge(g, sym, iconRect, VisualDesign.HighContrast ? SystemColors.WindowText : tone, false);
                DrawLabel(g, badge.Nickname + " · " + badge.TierLabel, new RectangleF(surface.X + 27f, surface.Y, surface.Width - 82f, surface.Height), VisualDesign.LargeFont ? 11.5f : 10.5f, true, VisualDesign.HighContrast ? SystemColors.WindowText : fgMain, StringAlignment.Near);
                DrawLabel(g, "荣誉卡 ›", new RectangleF(surface.Right - 55f, surface.Y, 46f, surface.Height), VisualDesign.LargeFont ? 11f : 10f, true, VisualDesign.HighContrast ? SystemColors.Highlight : fgSub, StringAlignment.Far);
            } else {
                int rem = SupporterTrialManager.RemainingSeconds;
                string trialStyle = SupporterTrialManager.ActiveTrialStyle;
                Color c1, c2, bgTint;
                ResolveAmbientColors(String.IsNullOrEmpty(trialStyle) ? "gold" : trialStyle, dark, out c1, out c2, out bgTint);
                using (var path = VisualDesign.RoundRect(surface.X, surface.Y, surface.Width, surface.Height, 9f)) {
                    Color baseBg = dark ? ThemePalette.Blend(ThemePalette.Current(dark).Card, c1, hovered ? 42 : 28) : ThemePalette.Blend(Color.White, c1, hovered ? 32 : 20);
                    Fill(g, surface, VisualDesign.HighContrast ? SystemColors.Window : baseBg, 9f);
                    using (var pen = new Pen(VisualDesign.HighContrast ? SystemColors.Highlight : Color.FromArgb(hovered ? 210 : 140, c1), VisualDesign.HighContrast ? 1f : 1.1f)) g.DrawPath(pen, path);
                }
                DrawSymbol(g, "star", new RectangleF(surface.X + 9f, surface.Y + (surface.Height - 12f) / 2f, 12f, 12f), VisualDesign.HighContrast ? SystemColors.WindowText : c1);
                string trialText = rem > 0 ? ("典藏质感体验中 · 剩余 " + rem + " 秒") : "解锁典藏流光铭牌与直连更新";
                DrawLabel(g, trialText, new RectangleF(surface.X + 25f, surface.Y, surface.Width - 78f, surface.Height), VisualDesign.LargeFont ? 11f : 10f, false, Fg(dark), StringAlignment.Near);
                DrawLabel(g, rem > 0 ? "赞赏 ›" : "了解 ›", new RectangleF(surface.Right - 50f, surface.Y, 41f, surface.Height), VisualDesign.LargeFont ? 11f : 10f, true, VisualDesign.HighContrast ? SystemColors.Highlight : dark ? c1 : ThemePalette.Blend(c1, Color.Black, 140), StringAlignment.Far);
            }
            if (focused) FocusRing(g, surface, Blue(dark), 9f, 1.5f);
        }
        static void ShowcaseAudioControls(Graphics g,TrayContext owner,WirelessLayout layout,WirelessCard card,bool dark,PanelFeedback feedback,GridControlGroup group=null,RectangleF? surface=null) {
            if(card==null||card.Showcase==null||layout==null)return;
            int sIdx=0;
            for(int i=0;i<layout.All.Count;i++){
                var c=layout.All[i];
                if(c!=null&&c.ShowcaseAudio){if(c==card)break;sIdx++;}
            }
            var sd=card.Showcase;var audio=owner==null?null:owner.Audio;bool blocked=feedback!=null&&feedback.AudioBlocked;
            string role=ShowcaseDeviceEntry.NormalizeAudioRole(sd.AudioRole);
            var primaryRect=PopupPages.ShowcasePrimaryRect(card,group);
            var container=surface??VisualDesign.PanelCardRect(card.Top,card.Height);
            RectangleF? viewport=group==null?null:(RectangleF?)group.Viewport;
            var palette=ThemePalette.Current(dark);
            Color btnFill=VisualDesign.HighContrast?SystemColors.Window:(dark?ThemePalette.Blend(palette.Track,Color.White,14):Color.FromArgb(236,240,245));
            Color btnBorder=VisualDesign.HighContrast?SystemColors.WindowText:Color.FromArgb(dark?48:34,palette.Border);
            if(role=="output"||role=="combo"){
                int actionId=PopupPages.ShowcaseOutputIdBase+sIdx;
                var outDev=WirelessLayout.FindAudioEndpoint(audio,sd.OutputEndpointId,0);
                bool outAvail=!blocked&&outDev!=null;
                bool isDefOut=outAvail&&audio!=null&&AudioControl.SameId(audio.ConsoleOutputId,sd.OutputEndpointId);
                Fill(g,primaryRect,isDefOut?palette.SegmentFill:btnFill,9);
                if(!isDefOut){using(var bp=VisualDesign.RoundRect(primaryRect.X+.5f,primaryRect.Y+.5f,primaryRect.Width-1f,primaryRect.Height-1f,9f))using(var bpen=new Pen(btnBorder,1f))g.DrawPath(bpen,bp);}
                Selection(g,primaryRect,isDefOut?"当前默认输出":"设为默认输出","speaker",isDefOut,outAvail,feedback!=null&&feedback.HoverAction==actionId,feedback!=null&&feedback.PressedAction==actionId,false,dark,feedback!=null&&feedback.KeyboardFocus==actionId,container,actionId,null,viewport);
            }else if(role=="input"){
                int actionId=PopupPages.ShowcaseInputDefaultIdBase+sIdx;
                var inDev=WirelessLayout.FindAudioEndpoint(audio,sd.InputEndpointId,1);
                bool inAvail=!blocked&&inDev!=null;
                bool isDefIn=inAvail&&audio!=null&&AudioControl.SameId(audio.ConsoleInputId,sd.InputEndpointId);
                Fill(g,primaryRect,isDefIn?palette.SegmentFill:btnFill,9);
                if(!isDefIn){using(var bp=VisualDesign.RoundRect(primaryRect.X+.5f,primaryRect.Y+.5f,primaryRect.Width-1f,primaryRect.Height-1f,9f))using(var bpen=new Pen(btnBorder,1f))g.DrawPath(bpen,bp);}
                Selection(g,primaryRect,isDefIn?"当前默认麦克风":"设为默认麦克风","mic",isDefIn,inAvail,feedback!=null&&feedback.HoverAction==actionId,feedback!=null&&feedback.PressedAction==actionId,false,dark,feedback!=null&&feedback.KeyboardFocus==actionId,container,actionId,null,viewport);
            }
            if(role=="input"||(role=="combo"&&!String.IsNullOrWhiteSpace(sd.InputEndpointId))){
                int micId=PopupPages.ShowcaseMicMuteIdBase+sIdx;
                var mic=PopupPages.ShowcaseMicRect(card,group);
                var inDev=WirelessLayout.FindAudioEndpoint(audio,sd.InputEndpointId,1);
                bool muted=inDev!=null&&inDev.Muted==true;
                bool uncertain=blocked||inDev==null||!inDev.Muted.HasValue;
                Color red=ThemePalette.LevelColor(10,dark);
                Fill(g,mic,!uncertain&&muted?palette.MutedMicrophoneFill:btnFill,VisualDesign.MicrophoneRadius);
                using(var mp=VisualDesign.RoundRect(mic.X+.5f,mic.Y+.5f,mic.Width-1f,mic.Height-1f,VisualDesign.MicrophoneRadius))
                using(var mpen=new Pen(!uncertain&&muted?Color.FromArgb(145,red):btnBorder,1f))g.DrawPath(mpen,mp);
                var micFeedback=uncertain?null:feedback;
                InteractionLayout.Paint(g,container,mic,micId,micFeedback,dark,false,delegate{DrawSymbol(g,muted?"mic-off":"mic",VisualDesign.CenteredRect(mic,14,16),uncertain?Muted(dark):muted?red:Fg(dark));},true,1,1,null,viewport);
            }
        }
        static void GridTile(Graphics g,WirelessLayout layout,WirelessCard card,bool dark,PanelFeedback feedback,float batteryProgress,TrayContext owner=null) {
            var tile=card.Tile;var surface=VisualDesign.PanelCardSurface(tile);int action=GridLayout.DetailAction(layout,card);var view=card.Battery;bool sleeping=RingSleeping(card.Device);string status=card.IsShowcase?null:GridLayout.Status(view,sleeping);var palette=ThemePalette.Current(dark);
            string preEffStyle=card.ShowcaseDisplay&&card.Showcase!=null?SupporterTrialManager.EffectiveAmbientStyleForUser(card.Showcase,feedback.ActiveSupporterBadge):"none";
            bool preRich=false,preDark=dark;Color preTone=Color.Empty,preFgMain=Color.Empty,preFgSub=Color.Empty;
            if(card.ShowcaseDisplay)ResolveShowcaseCardPalette(preEffStyle,dark,feedback.ActiveSupporterBadge,out preRich,out preDark,out preTone,out preFgMain,out preFgSub);
            if(card.ShowcaseDisplay&&preRich&&!VisualDesign.HighContrast)DrawPanelShadowOnly(g,surface,dark,10f);
            else surface=DrawPanelSurface(g,surface,dark,sleeping||card.IsShowcase?null:view);
            float tileRadius = card.ShowcaseDisplay && preRich ? 10f : ThemeSurfaceRenderer.CardRadius(palette);
            bool active=feedback.HoverAction==action||feedback.PressedAction==action,reveal=active||feedback.KeyboardFocus==action;
            if(active){if(VisualDesign.HighContrast)FocusRing(g,surface,palette.Accent,tileRadius,1);else if(!(card.ShowcaseDisplay&&preRich))Fill(g,surface,palette.SegmentHover,tileRadius);}
            if(card.IsShowcase&&card.Showcase!=null)DrawShowcaseAmbientBorder(g,surface,card.Showcase,feedback,dark,active,feedback.PressedAction==action,tileRadius,null,null,card.ShowcaseDisplay);
            var focus=surface;focus.Inflate(-2,-2);
            InteractionLayout.Paint(g,tile,tile,action,feedback,dark,false,delegate{
                string icon=(card.Id=="empty"||String.IsNullOrEmpty(card.Kind)||card.Kind=="info")?"info":ControlCenterTokens.SymbolForKind(card.Kind);
                string iconKey=card.NativeMouse?"native:mouse":card.NativeHeadset?"native:headset":card.AudioOnly?null:card.Id;
                bool wide=tile.Width>GridLayout.TileWidth;
                if(card.ShowcaseDisplay){
                    bool isActiveScene;
                    string pillText=ShowcaseActionPillText(card.Showcase,owner,out isActiveScene);
                    string effStyle=card.Showcase!=null?SupporterTrialManager.EffectiveAmbientStyleForUser(card.Showcase,feedback.ActiveSupporterBadge):"none";
                    bool richFinish,darkSurface;
                    Color tone,fgMain,fgSub;
                    ResolveShowcaseCardPalette(effStyle,dark,feedback.ActiveSupporterBadge,out richFinish,out darkSurface,out tone,out fgMain,out fgSub);
                    Color c1,c2,bgTint;
                    ResolveAmbientColors(effStyle=="none"?"subtle":effStyle,richFinish?darkSurface:dark,out c1,out c2,out bgTint);
                    if(wide&&!VisualDesign.HighContrast){Fill(g,GridLayout.WideIconTile(tile),richFinish?Color.FromArgb(darkSurface?38:118,Color.White):palette.RaisedSurface,8f);}
                    DrawDeviceIcon(g,iconKey,icon,GridLayout.Icon(tile),richFinish?fgMain:(wide?Fg(dark):Muted(dark)),false);
                    var numBox=GridLayout.Number(tile);
                    Color pillInk=isActiveScene?(richFinish&&darkSurface?ThemePalette.Blend(tone,Color.White,110):palette.Accent):(richFinish?(darkSurface?ThemePalette.Blend(tone,Color.White,125):fgMain):c1);
                    DrawLabel(g,pillText,numBox,VisualDesign.LargeFont?16:14,true,pillInk,wide?StringAlignment.Far:StringAlignment.Near);
                    var nameRect=GridLayout.Name(tile);if(wide)nameRect.Width=Math.Max(1,Math.Min(nameRect.Right,numBox.Left-6)-nameRect.Left);
                    DrawLabel(g,card.Name,nameRect,wide?(VisualDesign.LargeFont?15:13.5f):(VisualDesign.LargeFont?13:11),wide,richFinish?fgMain:(wide?Fg(dark):Muted(dark)),StringAlignment.Near);
                    if(wide){var subRect=GridLayout.WideSubtitle(tile,numBox.Left-6);if(subRect.Width>20)DrawLabel(g,card.Subtitle??"桌面展示",subRect,VisualDesign.LargeFont?12:11,false,richFinish?fgSub:Muted(dark),StringAlignment.Near);}
                    var scBar=GridLayout.Bar(tile);
                    using(var ab=new LinearGradientBrush(scBar,Color.FromArgb(richFinish?195:165,c1),Color.FromArgb(richFinish?95:70,c2),0f))
                    using(var rp=VisualDesign.RoundRect(scBar.X,scBar.Y,scBar.Width,scBar.Height,2f))g.FillPath(ab,rp);
                    if(reveal)DrawSymbol(g,"chevron",GridLayout.Chevron(tile,null),richFinish?fgSub:Muted(dark));
                    return;
                }
                if(wide&&!VisualDesign.HighContrast){Fill(g,GridLayout.WideIconTile(tile),palette.RaisedSurface,8f);}
                DrawDeviceIcon(g,iconKey,icon,GridLayout.Icon(tile),sleeping?palette.Tertiary:(wide?Fg(dark):Muted(dark)),sleeping);
                if(card.ShowcaseAudio){
                    string sLabel=WirelessLayout.ShowcaseAudioGridLabel(card.Showcase,null);
                    if(card.Subtitle!=null){
                        if(card.Subtitle.Contains("已静音"))sLabel="已静音";
                        else if(card.Subtitle.Contains("当前默认输出")||card.Subtitle.Contains("默认输出"))sLabel="默认输出";
                        else if(card.Subtitle.Contains("默认麦克风")||card.Subtitle.Contains("默认麦"))sLabel="默认麦";
                        else if(card.Subtitle.Contains("开麦"))sLabel="开麦";
                        else if(card.Subtitle.Contains("输出就绪"))sLabel="输出就绪";
                        else if(card.Subtitle.Contains("未连接"))sLabel="未连接";
                    }
                    bool isMuted=sLabel=="已静音";
                    Color sc=isMuted?ThemePalette.LevelColor(10,dark):palette.Accent;
                    DrawMiniAudioWaveform(g,new RectangleF(tile.Right-GridLayout.Inset-24f,tile.Y+GridLayout.Inset+2f,22f,12f),LookupShowcasePeak(card,feedback),isMuted,palette.Accent,dark,feedback.AmbientPhase);
                    var numBox=GridLayout.Number(tile);
                    DrawLabel(g,sLabel,numBox,VisualDesign.LargeFont?17:15,true,sLabel=="未连接"?Muted(dark):sc,wide?StringAlignment.Far:StringAlignment.Near);
                    var nameRect=GridLayout.Name(tile);if(wide)nameRect.Width=Math.Max(1,Math.Min(nameRect.Right,numBox.Left-6)-nameRect.Left);
                    DrawLabel(g,card.Name,nameRect,wide?(VisualDesign.LargeFont?15:13.5f):(VisualDesign.LargeFont?13:11),wide,wide?Fg(dark):Muted(dark),StringAlignment.Near);
                    if(wide){var subRect=GridLayout.WideSubtitle(tile,numBox.Left-6);if(subRect.Width>20)DrawLabel(g,card.Subtitle??"音频控制",subRect,VisualDesign.LargeFont?12:11,false,Muted(dark),StringAlignment.Near);}
                    var scBar=GridLayout.Bar(tile);Fill(g,scBar,sLabel=="未连接"?Track(dark):Color.FromArgb(dark?96:72,sc),2);
                    if(reveal)DrawSymbol(g,"chevron",GridLayout.Chevron(tile,null),Muted(dark));
                    return;
                }
                var number=GridNumber(g,card,dark,true);var name=GridLayout.Name(tile);if(wide)name.Width=Math.Max(1,Math.Min(name.Right,number.Left-6)-name.Left);
                DrawLabel(g,card.Name,name,wide?(VisualDesign.LargeFont?15:13.5f):(VisualDesign.LargeFont?13:11),wide,wide?Fg(dark):Muted(dark),StringAlignment.Near);
                if(wide){
                    string sub=card.Subtitle;
                    if(String.IsNullOrEmpty(sub)){
                        string kindCn=GridLayout.KindName(card.Kind);
                        string transport=card.NativeMouse||card.NativeHeadset?"2.4 GHz":(card.Device!=null&&!String.IsNullOrEmpty(card.Device.Transport)?card.Device.Transport:"无线连接");
                        sub=sleeping?kindCn+" · 休眠中":(view!=null&&view.Fresh?kindCn+" · "+transport:(view!=null&&view.Percent.HasValue?"上次确认 "+view.TimeText:kindCn+" · "+transport));
                    }
                    var subRect=GridLayout.WideSubtitle(tile,number.Left-6);
                    if(subRect.Width>20)DrawLabel(g,sub,subRect,VisualDesign.LargeFont?12:11,false,Muted(dark),StringAlignment.Near);
                }
                if(!String.IsNullOrEmpty(status)){
                    var tag=GridLayout.Tag(tile,status);
                    bool chargingTag=status=="充电"||status=="插线充"||status=="外接充";
                    Color ink=chargingTag?palette.Charging:status=="电量低"?ThemePalette.LevelColor(0,dark):Muted(dark);
                    Fill(g,tag,palette.StatusFill(ink),tag.Height/2);
                    if(chargingTag){
                        DrawSymbol(g,"bolt",new RectangleF(tag.X+5f,tag.Y+(tag.Height-9f)/2f,8f,9f),ink);
                        DrawLabel(g,status,new RectangleF(tag.X+12f,tag.Y,Math.Max(10f,tag.Width-15f),tag.Height),VisualDesign.LargeFont?11:10,false,ink,StringAlignment.Center);
                    }else{
                        DrawLabel(g,status,tag,VisualDesign.LargeFont?11:10,false,ink,StringAlignment.Center);
                    }
                }
                if(reveal)DrawSymbol(g,"chevron",GridLayout.Chevron(tile,status),Muted(dark));
                var bar=GridLayout.Bar(tile);if(VisualDesign.HighContrast){using(var path=VisualDesign.RoundRect(bar.X+.5f,bar.Y+.5f,bar.Width-1,bar.Height-1,2))using(var pen=new Pen(Fg(dark),1))g.DrawPath(pen,path);}else Fill(g,bar,Track(dark),2);
                if(!sleeping&&view!=null&&view.Percent.HasValue){bar.Width*=Math.Max(0,Math.Min(100,view.Percent.Value))/100f*VisualDesign.BatteryFillProgress(batteryProgress);if(bar.Width>0)Fill(g,bar,view.Fresh?(view.Charging?palette.Charging:ThemePalette.LevelColor(view.Percent,dark)):Muted(dark),2);}
            },false,1,2,focus);
        }
        static void PaintGridContent(Graphics g,WirelessLayout layout,DpiConfig dpi,AudioReading audio,AudioCardView audioCard,bool dark,PanelFeedback feedback,TrayContext owner=null,float batteryProgress=1) {
            g.SmoothingMode=SmoothingMode.AntiAlias;g.PixelOffsetMode=PixelOffsetMode.HighQuality;g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
            foreach(var card in layout.Cards)GridTile(g,layout,card,dark,feedback,batteryProgress,owner);
            var surface=VisualDesign.PanelCardSurface(layout.Grid.Controls);DrawPanelSurface(g,surface,dark,null);
            var saved=g.Save();g.SetClip(layout.Grid.Viewport,CombineMode.Intersect);
            try{
            foreach(var group in layout.Grid.Groups){DrawLabel(g,group.Audio?"音源":group.ShowcaseAudio?group.Card.Name:group.Card.Name+" · DPI",group.Title,VisualDesign.SmallFontSize,false,Muted(dark),StringAlignment.Near);
                if(group.Audio)AudioControls(g,0,audio,audioCard,dark,feedback,-1,group,layout.Grid.GroupSurface);
                else if(group.ShowcaseAudio)ShowcaseAudioControls(g,owner,layout,group.Card,dark,feedback,group,layout.Grid.GroupSurface);
                else if(group.Card.NativeMouse)NativeDpiControls(g,dpi,0,dark,feedback,-1,group,layout.Grid.GroupSurface);
                else WirelessDpiControls(g,owner,group.Card,layout.All.IndexOf(group.Card),dark,feedback,layout);
            }
            }finally{g.Restore(saved);}
            if(layout.Grid.Overflow&&layout.Grid.Viewport.Height>=4){
                var view=layout.Grid.Viewport;float height=Math.Max(16,view.Height*view.Height/layout.Grid.ContentHeight),top=view.Top+(view.Height-height)*layout.Grid.ScrollOffset/layout.Grid.MaximumScroll;
                Fill(g,new RectangleF(VisualDesign.PanelWidth-5,view.Top+2,2,Math.Max(1,view.Height-4)),Track(dark),1);
                Fill(g,new RectangleF(VisualDesign.PanelWidth-5,top+2,2,Math.Max(1,height-4)),Muted(dark),1);
            }
            if(layout.HasVolume){if(layout.Grid.Groups.Count>0)RingSeparator(g,layout.VolumeTop,dark);SystemVolume(g,layout.VolumeRect,audio,dark,feedback,false);}
            if(layout.HasSupporterStrip)DrawSupporterStrip(g,layout,dark,feedback);
        }
        static void PaintGrid(Graphics g,BatteryReading current,BatteryReading lastGood,DpiConfig dpi,string dpiError,HeadsetReading headset,AudioReading audio,bool dark,PanelFeedback feedback,float batteryProgress) {
            var layout=GridLayout.Native(current,lastGood,dpi,headset,audio);PaintGridContent(g,layout,dpi,audio,VisualDesign.AudioCardFor(headset,audio),dark,feedback,null,batteryProgress);
            var mouse=UiState.Mouse(current,lastGood,DateTime.UtcNow);string failure=feedback.DpiFailure??feedback.AudioFailure;
            string status=failure??(feedback.ManualRefreshing?"正在同步…":feedback.ShowPendingHints&&feedback.PendingStage>=0?Localization.T("popup.dpi.pending","DPI 等待确认…"):feedback.ShowPendingHints&&!String.IsNullOrEmpty(feedback.PendingOutput)?Localization.T("popup.audio.output_pending","音源等待确认…"):mouse.Percent.HasValue&&!mouse.Fresh?"上次确认 "+mouse.TimeText:UiState.SyncText(mouse,DateTime.UtcNow));
            DrawFooterCard(g,layout.Footer,dark);DrawSync(g,status,layout.Footer,PopupPages.NativeFooterTextRight(layout.Footer),dark,!String.IsNullOrEmpty(failure),feedback);DrawFooterUtilities(g,layout.Footer,false,RectangleF.Empty,dark,feedback);DrawMore(g,layout.Footer,dark,feedback);
        }
        static void PaintRingWireless(Graphics g,TrayContext owner,WirelessLayout layout,bool dark,PanelFeedback feedback,float batteryProgress) {
            feedback=feedback??new PanelFeedback();var saved=BeginRingPanel(g,layout.InlineApps?layout.InlineAppsBottom:layout.VolumeRect.Bottom,dark);
            for(int ci=0;ci<layout.Cards.Count;ci++){
                var card=layout.Cards[ci];
                if(ci>0&&!HasFramedShowcaseBorder(card,feedback.ActiveSupporterBadge)&&!HasFramedShowcaseBorder(layout.Cards[ci-1],feedback.ActiveSupporterBadge))RingSeparator(g,card.Top,dark);
                int index=layout.All.IndexOf(card);string subtitle=card.Subtitle;var view=card.Battery;
                if(card.NativeMouse){subtitle=MouseSubtitle(view,owner.Dpi,owner.DpiError);RingHeader(g,card.Name,subtitle,"mouse",view,card.Top,dark,feedback,2,false,false,batteryProgress,"native:mouse",false,0f,ResolveTransportBadge(null,true,false));NativeDpiControls(g,owner.Dpi,card.Top,dark,feedback);}
                else if(card.NativeHeadset||card.AudioOnly){RingHeader(g,card.Name,card.AudioOnly?card.Subtitle:HeadsetSubtitle(view),card.AudioOnly?(card.Kind??"headset"):"headset",view,card.Top,dark,feedback,card.AudioOnly?200:3,card.AudioOnly,false,batteryProgress,card.NativeHeadset?"native:headset":null,false,0f,card.NativeHeadset?ResolveTransportBadge(null,false,true):null);AudioControls(g,card.Top,owner.Audio,card.AudioOnly?UiState.AudioCard(owner.Audio,DeviceSettings.Current,owner.Headset,owner.WirelessDevices):null,dark,feedback);}
                else if(card.ShowcaseAudio){
                    string sIcon=(String.IsNullOrEmpty(card.Kind)||card.Kind=="info")?"info":ControlCenterTokens.SymbolForKind(card.Kind);
                    var cardBox=new RectangleF(5f,card.Top+3f,VisualDesign.PanelWidth-10f,card.Height-6f);
                    DrawShowcaseAmbientBorder(g,cardBox,card.Showcase,feedback,dark,feedback.HoverAction==1000+index,feedback.PressedAction==1000+index,10f);
                    RingHeader(g,card.Name,card.Subtitle??"音频控制",sIcon,null,card.Top,dark,feedback,1000+index,true,false,batteryProgress,card.Id,true,28f);
                    bool sMuted=card.Subtitle!=null&&card.Subtitle.Contains("已静音");
                    DrawMiniAudioWaveform(g,new RectangleF(VisualDesign.PanelWidth-36f,card.Top+VisualDesign.HeaderHeight/2f-7f,22f,14f),LookupShowcasePeak(card,feedback),sMuted,ThemePalette.Current(dark).Accent,dark,feedback.AmbientPhase);
                    ShowcaseAudioControls(g,owner,layout,card,dark,feedback);
                }
                else if(card.ShowcaseDisplay){
                    ShowcaseDisplayCard(g,owner,layout,card,dark,feedback,true);
                }
                else {
                    if(subtitle==null)subtitle=WirelessLayout.Subtitle(card.Device,view);
                    if(WirelessLayout.DpiStageCount(card.Device)>0)subtitle=WirelessLayout.DpiSubtitle(card.Device,owner.DesiredWirelessDpi(card.Id,card.Device.Dpi.TargetToken),owner.WirelessDpiFailure(card.Id,card.Device.Dpi.TargetToken)??card.Device.Dpi.Error);
                    string icon=(String.IsNullOrEmpty(card.Kind)||card.Kind=="info")?"info":ControlCenterTokens.SymbolForKind(card.Kind);
                    RingHeader(g,card.Name,subtitle,icon,view,card.Top,dark,feedback,1000+index,false,RingSleeping(card.Device),batteryProgress,card.Id,false,0f,ResolveTransportBadge(card.Device,false,false));WirelessDpiControls(g,owner,card,index,dark,feedback);
                }
            }
            if(layout.HasVolume){if(layout.Cards.Count==0||!HasFramedShowcaseBorder(layout.Cards[layout.Cards.Count-1],feedback.ActiveSupporterBadge))RingSeparator(g,layout.VolumeTop,dark);SystemVolume(g,layout.VolumeRect,owner.Audio,dark,feedback,false);}
            if(layout.InlineApps){RingSeparator(g,layout.InlineAppsTop,dark);InlineAppVolume(g,owner,layout,dark,feedback);}
            g.Restore(saved);
            if(layout.HasSupporterStrip)DrawSupporterStrip(g,layout,dark,feedback);
            WirelessFooter(g,owner,layout,dark,feedback);
        }
        static void InlineAppVolume(Graphics g,TrayContext owner,WirelessLayout layout,bool dark,PanelFeedback feedback) {
            if(layout==null||!layout.InlineApps)return;
            feedback=feedback??new PanelFeedback();
            var palette=ThemePalette.Current(dark);
            var header=layout.InlineHeaderRect;
            DrawSymbol(g,"mixer",new RectangleF(header.X+2,header.Y+6,14,14),Muted(dark));
            DrawLabel(g,"应用音量",layout.InlineHeaderTextRect,VisualDesign.DeviceNameFontSize,false,Fg(dark),StringAlignment.Near);
            if(layout.InlineRefreshRect.Width>0){
                Highlight(g,layout.InlineRefreshRect,PopupPages.VolumeMixerRefreshId,feedback,dark,6);
                DrawLabel(g,"刷新",layout.InlineRefreshRect,VisualDesign.SubtitleFontSize,false,Muted(dark),StringAlignment.Center);
            }
            if(layout.InlineTotal==0||layout.InlineRows.Count==0){
                var empty=layout.InlineEmptyRect;
                if(empty.Height>0)DrawLabel(g,layout.InlineLoaded?"暂无正在发声的应用":"正在读取应用…",empty,VisualDesign.SubtitleFontSize,false,Muted(dark),StringAlignment.Center);
            }else{
                for(int i=0;i<layout.InlineRows.Count;i++){
                    var item=layout.InlineRows[i];var s=item.Session;if(s==null)continue;
                    var row=item.Rect;int mutedId=PopupPages.SessionMuteIdBase+i;int sliderId=PopupPages.SessionSliderIdBase+i;
                    bool muted=item.Muted;int val=Math.Max(0,Math.Min(100,item.Volume));
                    if(feedback.SessionVolumePreviewValue>=0&&String.Equals(feedback.SessionVolumePreviewKey,s.Key,StringComparison.OrdinalIgnoreCase)){
                        val=Math.Max(0,Math.Min(100,feedback.SessionVolumePreviewValue));
                        if(val>0)muted=false;
                    }
                    bool enabled=owner!=null&&owner.AudioControlsAvailable&&!String.IsNullOrEmpty(s.EndpointId);
                    var muteRect=PopupPages.AppSessionMuteRect(row);
                    bool muteHot=feedback.HoverAction==mutedId||feedback.PressedAction==mutedId||feedback.KeyboardFocus==mutedId;
                    if(!VisualDesign.HighContrast){
                        Color tileBg=muted?Color.FromArgb(dark?72:54,ThemePalette.LevelColor(10,dark)):Color.FromArgb(dark?24:16,palette.Foreground);
                        if(muteHot&&!muted)tileBg=palette.Interaction(feedback.PressedAction==mutedId);
                        Fill(g,muteRect,tileBg,7f);
                    }
                    if(feedback.KeyboardFocus==mutedId)FocusRing(g,muteRect,Blue(dark),7f,1.5f);
                    else if(muteHot)Outline(g,muteRect,VisualDesign.HighContrast?Blue(dark):Color.FromArgb(dark?110:85,muted?ThemePalette.LevelColor(10,dark):Blue(dark)),1f);
                    var iconRect=VisualDesign.CenteredRect(muteRect,16,16);
                    if(AppSessionIconCache.TryDraw16(g,s.ExecutablePath,iconRect)){
                        if(muted){
                            using(var wash=new SolidBrush(Color.FromArgb(145,palette.Card)))g.FillRectangle(wash,iconRect);
                            using(var slash=new Pen(ThemePalette.LevelColor(10,dark),1.8f)){slash.StartCap=LineCap.Round;slash.EndCap=LineCap.Round;g.DrawLine(slash,iconRect.Left+1,iconRect.Top+1,iconRect.Right-1,iconRect.Bottom-1);}
                        }
                    }else DrawSymbol(g,muted?"speaker-off":"speaker",iconRect,muted?ThemePalette.LevelColor(10,dark):(enabled?Fg(dark):Muted(dark)));
                    string name=String.IsNullOrWhiteSpace(s.DisplayName)?"未知应用":s.DisplayName;
                    float valueWidth=VisualDesign.LargeFont?52:44;
                    var titleRect=new RectangleF(row.X+46,row.Y+4,Math.Max(24,row.Width-46-valueWidth-8),VisualDesign.LargeFont?24:22);
                    DrawLabel(g,name,titleRect,VisualDesign.DeviceNameFontSize,false,muted?Muted(dark):Fg(dark),StringAlignment.Near);
                    DrawLabel(g,muted?"已静音":val+"%",new RectangleF(row.Right-valueWidth-6,row.Y+4,valueWidth,VisualDesign.LargeFont?24:22),VisualDesign.SubtitleFontSize,muted,muted?ThemePalette.LevelColor(10,dark):Muted(dark),StringAlignment.Far);
                    var track=PopupPages.AppSessionTrack(row);
                    Color fillColor=!enabled||muted?Muted(dark):Blue(dark);
                    DrawVolumeTrack(g,track,dark,muted?0f:val/100f,0,fillColor);
                    float fill=track.Width*(muted?0:val)/100f;
                    float diameter=sliderId==feedback.HoverAction||sliderId==feedback.PressedAction?14:12;
                    var knob=new RectangleF(track.X+fill-diameter/2,track.Y+track.Height/2-diameter/2,diameter,diameter);
                    using(var brush=new SolidBrush(muted?palette.Card:palette.Knob))g.FillEllipse(brush,knob);
                    using(var pen=new Pen(fillColor,1.1f))g.DrawEllipse(pen,knob);
                    if(feedback.KeyboardFocus==sliderId)FocusRing(g,row,Blue(dark),7);
                }
                if(layout.InlineMoreRect.Height>0){
                    Highlight(g,layout.InlineMoreRect,PopupPages.VolumeMixerEntryId,feedback,dark,6);
                    DrawLabel(g,"更多应用",new RectangleF(layout.InlineMoreRect.X+4,layout.InlineMoreRect.Y,layout.InlineMoreRect.Width-24,layout.InlineMoreRect.Height),VisualDesign.SubtitleFontSize,false,Muted(dark),StringAlignment.Near);
                    DrawSymbol(g,"chevron",new RectangleF(layout.InlineMoreRect.Right-18,layout.InlineMoreRect.Y+(layout.InlineMoreRect.Height-12)/2,12,12),Muted(dark));
                }
            }
        }
        public static void Paint(Graphics g,BatteryReading current,BatteryReading lastGood,string error,bool busy,DpiConfig dpi,string dpiError,bool dpiBusy,bool dark,HeadsetReading headset,AudioReading audio,float openProgress=1,int hoverStage=-1,bool hoverRefresh=false,float headsetProgress=1,int hoverAudio=-1,PanelFeedback feedback=null,bool hoverSettings=false,float batteryProgress=1) {
            if(g==null)return;
            if(VisualDesign.GridLayout){PaintGrid(g,current,lastGood,dpi,dpiError,headset,audio,dark,feedback??new PanelFeedback {HoverAction=hoverRefresh?0:hoverSettings?1:hoverStage>=0?10+hoverStage:hoverAudio>=0?100+hoverAudio:-1},batteryProgress);return;}
            if(VisualDesign.RingLayout){PaintRing(g,current,lastGood,dpi,dpiError,dark,headset,audio,headsetProgress,feedback??new PanelFeedback {HoverAction=hoverRefresh?0:hoverSettings?1:hoverStage>=0?10+hoverStage:hoverAudio>=0?100+hoverAudio:-1},batteryProgress);return;}
            g.SmoothingMode=SmoothingMode.AntiAlias;g.PixelOffsetMode=PixelOffsetMode.HighQuality;g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
            var preferences=DeviceSettings.Current;var now=DateTime.UtcNow;var mouse=UiState.Mouse(current,lastGood,now);var ear=UiState.Headset(headset,now);
            var audioCard=VisualDesign.AudioCardFor(headset,audio);
            int panelWidth=VisualDesign.PanelWidth,headsetHeight=VisualDesign.HeadsetCardHeight;
            int mouseHeight=VisualDesign.MouseCardHeight(dpi);bool visible=VisualDesign.ShouldShowHeadset(headset)||audioCard!=null;float progress=visible?Math.Max(0,Math.Min(1,headsetProgress)):0;
            DrawPanelCard(g,0,mouseHeight,dark,mouse);
            string dpiText=preferences.DpiControlEnabled?Localization.T("popup.dpi.unread","DPI 未读取"):"2.4 GHz · 已连接";
            if(preferences.DpiControlEnabled&&dpi!=null&&dpi.Stages!=null&&dpi.ActiveStage>=0&&dpi.ActiveStage<dpi.Stages.Count)dpiText=(String.IsNullOrEmpty(dpiError)?"当前 ":"上次 ")+dpi.Stages[dpi.ActiveStage].XDpi+" DPI";
            string subtitle=mouse.Percent.HasValue&&!mouse.Fresh?"上次确认 "+mouse.TimeText:!mouse.Percent.HasValue?"等待设备回读":dpiText;
            Header(g,preferences.MouseAlias,subtitle,"mouse",0,mouseHeight,dark,feedback,2,false,"native:mouse",ResolveTransportBadge(null,true,false));Meter(g,mouse,0,mouseHeight,dark,feedback,4,batteryProgress);
            NativeDpiControls(g,dpi,0,dark,feedback,hoverStage);
            float top=mouseHeight+VisualDesign.CardGap;
            float scaleX,scaleY;
            using(var matrix=g.Transform){var transform=matrix.Elements;scaleX=(float)Math.Sqrt(transform[0]*transform[0]+transform[1]*transform[1]);scaleY=(float)Math.Sqrt(transform[2]*transform[2]+transform[3]*transform[3]);}
            if(progress>0)using(var layer=new Bitmap(Math.Max(1,(int)Math.Ceiling(panelWidth*scaleX)),Math.Max(1,(int)Math.Ceiling(headsetHeight*scaleY)),PixelFormat.Format32bppPArgb)) {
                using(var drawing=Graphics.FromImage(layer))
                using(activeClearTypeTarget!=null&&progress>=.999f?BeginClearTypeSurface(layer,drawing):null) {
                    drawing.ScaleTransform(scaleX,scaleY);
                    drawing.Clear(Color.Transparent);drawing.SmoothingMode=SmoothingMode.AntiAlias;drawing.PixelOffsetMode=PixelOffsetMode.HighQuality;drawing.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
                    DrawPanelCard(drawing,0,headsetHeight,dark,audioCard==null?ear:null);
                    if(audioCard==null){Header(drawing,preferences.HeadsetAlias,ear.Percent.HasValue&&!ear.Fresh?"上次确认 "+ear.TimeText:ear.Percent.HasValue?"已连接":"电量未读取","headset",0,headsetHeight,dark,feedback,3,false,"native:headset",ResolveTransportBadge(null,false,true));Meter(drawing,ear,0,headsetHeight,dark,feedback,5,batteryProgress);}
                    else Header(drawing,audioCard.Title??"耳机",audioCard.Subtitle,audioCard.Kind??"headset",0,headsetHeight,dark,feedback,200,true);
                    AudioControls(drawing,0,audio,audioCard,dark,feedback,hoverAudio);
                }
                var saved=g.Save();g.SetClip(new RectangleF(0,top,panelWidth,Math.Max(0,VisualDesign.SecondCardStep*progress-8)),CombineMode.Intersect);
                using(var attributes=new ImageAttributes()){var matrix=new ColorMatrix();matrix.Matrix33=progress;attributes.SetColorMatrix(matrix);g.DrawImage(layer,new Rectangle(0,(int)top,panelWidth,headsetHeight),0,0,layer.Width,layer.Height,GraphicsUnit.Pixel,attributes);}g.Restore(saved);
            }
            bool hideVol=preferences!=null&&preferences.HideMainPanelVolume;
            float cardBottom=mouseHeight+VisualDesign.SecondCardStep*progress;
            var volume=hideVol?new RectangleF(0,cardBottom,panelWidth,0):new RectangleF(0,cardBottom+VisualDesign.CardGap,panelWidth,VisualDesign.CurrentSystemVolumeHeight);
            if(!hideVol)SystemVolume(g,volume,audio,dark,feedback);
            float footer=hideVol?cardBottom:volume.Bottom;string status;
            string failure=feedback==null?null:feedback.DpiFailure??feedback.AudioFailure;
            if(!String.IsNullOrEmpty(failure))status=failure;
            else if(feedback!=null&&feedback.ManualRefreshing)status="正在同步…";
            else if(feedback!=null&&feedback.ShowPendingHints&&feedback.PendingStage>=0)status=Localization.T("popup.dpi.pending","DPI 等待确认…");
            else if(feedback!=null&&feedback.ShowPendingHints&&!String.IsNullOrEmpty(feedback.PendingOutput))status=Localization.T("popup.audio.output_pending","音源等待确认…");
            else if(mouse.Percent.HasValue&&!mouse.Fresh)status="上次确认 "+mouse.TimeText;
            else if(visible&&ear.Percent.HasValue&&!ear.Fresh)status="耳机上次 "+ear.TimeText;
            else status=UiState.SyncText(mouse,now);
            DrawFooterCard(g,footer,dark);
            DrawSync(g,status,footer,PopupPages.NativeFooterTextRight(footer),dark,!String.IsNullOrEmpty(failure),feedback);
            DrawFooterUtilities(g,footer,false,RectangleF.Empty,dark,feedback);
            DrawMore(g,footer,dark,feedback);
        }
        internal static void PaintWireless(Graphics g,TrayContext owner,WirelessLayout layout,bool dark,PanelFeedback feedback,float batteryProgress=1) {
            if(VisualDesign.GridLayout){feedback=feedback??new PanelFeedback();var audioGroup=layout.Grid.Groups.Find(delegate(GridControlGroup group){return group.Audio;});PaintGridContent(g,layout,owner.Dpi,owner.Audio,audioGroup!=null&&audioGroup.Card.AudioOnly?UiState.AudioCard(owner.Audio,DeviceSettings.Current,owner.Headset,owner.WirelessDevices):null,dark,feedback,owner,batteryProgress);WirelessFooter(g,owner,layout,dark,feedback);return;}
            if(VisualDesign.RingLayout){PaintRingWireless(g,owner,layout,dark,feedback,batteryProgress);return;}
            g.SmoothingMode=SmoothingMode.AntiAlias;g.PixelOffsetMode=PixelOffsetMode.HighQuality;g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
            int panelWidth=VisualDesign.PanelWidth;
            feedback=feedback??new PanelFeedback();
            foreach(var card in layout.Cards) {
                var saved=g.Save();
                g.SetClip(new RectangleF(0,card.Top,panelWidth,card.Height),CombineMode.Intersect);
                if(card.NativeMouse) {
                    g.TranslateTransform(0,card.Top);
                    Paint(g,owner.Current,owner.LastGood,owner.ErrorMessage,owner.IsRefreshing,owner.Dpi,owner.DpiError,owner.IsDpiRefreshing,dark,null,owner.Audio,1,feedback.HoverAction>=10&&feedback.HoverAction<18?feedback.HoverAction-10:-1,false,0,-1,feedback,false,batteryProgress);
                }else if(card.NativeHeadset||card.AudioOnly) {
                    g.TranslateTransform(0,card.Top-VisualDesign.MouseCardHeight(owner.Dpi)-8);
                    Paint(g,owner.Current,owner.LastGood,owner.ErrorMessage,owner.IsRefreshing,owner.Dpi,owner.DpiError,owner.IsDpiRefreshing,dark,owner.Headset,owner.Audio,1,-1,false,1,feedback.HoverAction>=100&&feedback.HoverAction<=102?feedback.HoverAction-100:-1,feedback,false,batteryProgress);
                }else if(card.ShowcaseAudio) {
                    int index=layout.All.IndexOf(card);
                    DrawPanelCard(g,card.Top,card.Height,dark,null);
                    string sIcon=(String.IsNullOrEmpty(card.Kind)||card.Kind=="info")?"info":ControlCenterTokens.SymbolForKind(card.Kind);
                    Header(g,card.Name,card.Subtitle??"音频控制",sIcon,card.Top,card.Height,dark,feedback,1000+index,true,card.Id);
                    bool sMuted=card.Subtitle!=null&&card.Subtitle.Contains("已静音");
                    DrawMiniAudioWaveform(g,new RectangleF(VisualDesign.PanelWidth-34f,card.Top+VisualDesign.HeaderHeight/2f-7f,22f,14f),LookupShowcasePeak(card,feedback),sMuted,ThemePalette.Current(dark).Accent,dark,feedback.AmbientPhase);
                    DrawShowcaseAmbientBorder(g,VisualDesign.PanelCardRect(card.Top,card.Height),card.Showcase,feedback,dark,feedback.HoverAction==1000+index,feedback.PressedAction==1000+index,VisualDesign.MainCardRadius);
                    ShowcaseAudioControls(g,owner,layout,card,dark,feedback);
                }else if(card.ShowcaseDisplay) {
                    ShowcaseDisplayCard(g,owner,layout,card,dark,feedback,false);
                }else {
                    int index=layout.All.IndexOf(card);
                    DrawPanelCard(g,card.Top,card.Height,dark,card.Battery);
                    string subtitle=card.Subtitle;
                    if(subtitle==null)subtitle=WirelessLayout.Subtitle(card.Device,card.Battery);
                    int[] effectiveStages=WirelessLayout.EffectiveDpiStages(card.Device);
                    int dpiCount=effectiveStages.Length;
                    if(dpiCount>0)subtitle=WirelessLayout.DpiSubtitle(card.Device,owner.DesiredWirelessDpi(card.Id,card.Device.Dpi.TargetToken),owner.WirelessDpiFailure(card.Id,card.Device.Dpi.TargetToken)??card.Device.Dpi.Error);
                    string icon=(String.IsNullOrEmpty(card.Kind)||card.Kind=="info")?"info":ControlCenterTokens.SymbolForKind(card.Kind);
                    Header(g,card.Name,subtitle,icon,card.Top,card.Height,dark,feedback,1000+index,false,card.Id,ResolveTransportBadge(card.Device,false,false));Meter(g,card.Battery,card.Top,card.Height,dark,feedback,2000+index,batteryProgress);
                    if(dpiCount>0) {
                        var dpi=card.Device.Dpi;bool enabled=owner.CanSetWirelessDpi(card.Id,dpi.TargetToken);int? pending=owner.DesiredWirelessDpi(card.Id,dpi.TargetToken);bool confirmed=WirelessLayout.DpiFresh(card.Device)&&String.IsNullOrEmpty(owner.WirelessDpiFailure(card.Id,dpi.TargetToken));
                        Fill(g,VisualDesign.StageTrackRect(card.Top,dpiCount),Track(dark),9);
                        for(int i=0;i<dpiCount;i++) {
                            var rect=WirelessLayout.DpiRect(card,i);int id=WirelessLayout.DpiActionId(index,i);bool waiting=pending==effectiveStages[i],selected=confirmed&&dpi.Current==effectiveStages[i];
                            Selection(g,rect,effectiveStages[i].ToString(),null,selected,enabled||selected&&pending.HasValue,enabled&&feedback.HoverAction==id,enabled&&feedback.PressedAction==id,waiting,dark,feedback.KeyboardFocus==id,VisualDesign.PanelCardRect(card.Top,card.Height),id);
                        }
                    }
                }
                g.Restore(saved);
            }
            if(layout.HasVolume)SystemVolume(g,layout.VolumeRect,owner.Audio,dark,feedback);
            if(layout.HasSupporterStrip)DrawSupporterStrip(g,layout,dark,feedback);
            WirelessFooter(g,owner,layout,dark,feedback);
        }
        internal static Color FooterSurfaceFill(bool dark) {
            var palette=ThemePalette.Current(dark);
            if(VisualDesign.HighContrast)return palette.Card;
            return dark
                ? ThemePalette.Blend(palette.Card,palette.WindowBackground,138)
                : ThemePalette.Blend(palette.Card,palette.Track,58);
        }
        static void DrawFooterCard(Graphics g,float top,bool dark,bool includeReaderNotice=false) {
            float cardTop=VisualDesign.FooterCardTop(top);
            float cardHeight=VisualDesign.FooterCardHeight+(includeReaderNotice?WirelessLayout.ReaderNoticeHeight:0);
            var surface=VisualDesign.PanelCardRect(cardTop,cardHeight);
            var palette=ThemePalette.Current(dark);
            // Preserve the footer's deeper tone while keeping the same material and edge.
            var tint = dark ? Color.FromArgb(138, palette.WindowBackground) : Color.FromArgb(58, palette.Track);
            DrawPanelSurface(g, surface, dark, null, tint);
            if(includeReaderNotice)RingSeparator(g,top+VisualDesign.FooterHeight,dark);
        }
        static void DrawFooterUtilities(Graphics g,float top,bool paged,RectangleF compactSupporterRect,bool dark,PanelFeedback feedback) {
            if(feedback!=null)PopupHostBridge.RecordFocus(feedback.KeyboardFocus);
            var palette=ThemePalette.Current(dark);
            var pinRect=PopupPages.FooterPinRect(top,paged,compactSupporterRect);
            if(pinRect.Width>0f){
                bool pinned=PopupHostBridge.IsActivePopupPinned();
                bool active=feedback!=null&&(feedback.HoverAction==PopupPages.PinToggleActionId||feedback.PressedAction==PopupPages.PinToggleActionId||feedback.KeyboardFocus==PopupPages.PinToggleActionId);
                if(pinned){
                    if(VisualDesign.HighContrast){
                        Outline(g,pinRect,palette.Accent,1.5f);
                    }else{
                        var haloRect=new RectangleF(pinRect.X-1f,pinRect.Y-1f,pinRect.Width+2f,pinRect.Height+2f);
                        using(var hp=VisualDesign.RoundRect(haloRect.X,haloRect.Y,haloRect.Width,haloRect.Height,8f))
                        using(var hpen=new Pen(Color.FromArgb(dark?38:24,palette.Accent),1.5f))g.DrawPath(hpen,hp);
                        Fill(g,pinRect,Color.FromArgb(active?(dark?78:48):(dark?58:36),palette.Accent),7f);
                        using(var p=VisualDesign.RoundRect(pinRect.X+0.5f,pinRect.Y+0.5f,pinRect.Width-1f,pinRect.Height-1f,7f))
                        using(var pen=new Pen(Color.FromArgb(dark?175:135,palette.Accent),1.2f))g.DrawPath(pen,p);
                    }
                }
                FooterButton(g,pinRect,top,pinned?"pin-filled":"pin",PopupPages.PinToggleActionId,feedback,dark,pinned?palette.Accent:(active?Fg(dark):Muted(dark)));
            }
            var copyRect=PopupPages.FooterCopyRect(top,paged,compactSupporterRect);
            if(copyRect.Width>0f){
                bool active=feedback!=null&&(feedback.HoverAction==PopupPages.CopySummaryActionId||feedback.PressedAction==PopupPages.CopySummaryActionId);
                FooterButton(g,copyRect,top,"copy",PopupPages.CopySummaryActionId,feedback,dark,active?Fg(dark):Muted(dark));
            }
        }
        static long refreshAnimStartTicks;
        static bool refreshAnimActive;
        static object refreshMotionHandle;
        internal const float RefreshSpinDurationMs=460f;
        internal const float RefreshHaloStartMs=350f;
        internal const float RefreshHaloDurationMs=270f;
        internal const float RefreshTotalDurationMs=620f;
        internal static bool IsRefreshSyncAnimating {get{return refreshAnimActive;}}
        internal static void EvaluateRefreshSyncAt(float elapsedMs,bool reduced,out float spinDeg,out float haloProgress,out float haloAlpha) {
            spinDeg=0f;haloProgress=0f;haloAlpha=0f;
            if(reduced||elapsedMs<0f||elapsedMs>=RefreshTotalDurationMs)return;
            if(elapsedMs<RefreshSpinDurationMs){
                float raw=SpringChannel.EvaluateStepResponse(elapsedMs/1000f,new SpringParams(320f,0.88f,0.002f,0.002f));
                float end=Math.Max(0.85f,SpringChannel.EvaluateStepResponse(RefreshSpinDurationMs/1000f,new SpringParams(320f,0.88f,0.002f,0.002f)));
                float p=Math.Max(0f,Math.Min(1f,raw/end));
                spinDeg=p*360f;
            }
            if(elapsedMs>=RefreshHaloStartMs&&elapsedMs<RefreshTotalDurationMs){
                float ht=(elapsedMs-RefreshHaloStartMs)/RefreshHaloDurationMs;
                haloProgress=1f-(float)Math.Pow(1f-ht,2.2);
                haloAlpha=(float)Math.Sin(ht*Math.PI)*0.56f;
            }
        }
        internal static void TriggerRefreshSync(Details host) {
            if(PopupPages.Reduced||!SharedMotionDriver.MotionEnabled){
                refreshAnimActive=false;
                return;
            }
            refreshAnimStartTicks=Stopwatch.GetTimestamp();
            refreshAnimActive=true;
            if(refreshMotionHandle!=null){SharedMotionDriver.Unsubscribe(refreshMotionHandle);refreshMotionHandle=null;}
            refreshMotionHandle=SharedMotionDriver.Subscribe(delegate(float dt){
                float elapsedMs=(float)((Stopwatch.GetTimestamp()-refreshAnimStartTicks)*1000.0/Math.Max(1L,Stopwatch.Frequency));
                bool stillRunning=refreshAnimActive&&elapsedMs<RefreshTotalDurationMs&&host!=null&&!host.IsDisposed&&!host.IsClosing;
                if(!stillRunning){
                    refreshAnimActive=false;
                    refreshMotionHandle=null;
                    if(host!=null&&!host.IsDisposed&&!host.IsClosing)PopupHostBridge.ForceLayeredRepaint(host);
                    return false;
                }
                PopupHostBridge.ForceLayeredRepaint(host);
                return true;
            });
        }
        static void WirelessFooter(Graphics g,TrayContext owner,WirelessLayout layout,bool dark,PanelFeedback feedback) {
            if(g==null||owner==null||layout==null)return;
            feedback=feedback??new PanelFeedback();
            float top=layout.Footer;float width=PopupPages.WirelessFooterWidth(layout);
            DrawFooterCard(g,top,dark,layout.ReaderNotice);
            bool isEmpty=layout.All==null||layout.All.Count==0||layout.All[0]==null||layout.All[0].Id=="empty";
            int totalCount=layout.All==null?0:layout.All.Count;
            string status=feedback.ManualRefreshing?"正在同步…":isEmpty?owner.GenericScanning?"正在识别设备…":"暂无可读取电量的设备":layout.Paged?(layout.Start+1)+"–"+layout.End+" / "+totalCount+" 台设备":"已识别 "+totalCount+" 台设备";
            var failure=feedback.DpiFailure??feedback.AudioFailure??(!String.IsNullOrEmpty(owner.GenericError)?(owner.GenericHealthSummary??"读取器暂不可用"):null);
            if(layout.ReaderNotice){
                Highlight(g,PopupPages.ReaderNoticeLink(layout),202,feedback,dark);
                var noticeFeedback=new PanelFeedback {HoverAction=feedback.HoverAction,PressedAction=feedback.PressedAction,KeyboardFocus=feedback.KeyboardFocus};
                DrawSync(g,owner.GenericHealthSummary,top,width,dark,true,noticeFeedback);
                var dismiss=PopupPages.ReaderNoticeButton(layout);
                Highlight(g,dismiss,PopupPages.DismissReaderNotice,feedback,dark);
                DrawLabel(g,"知道了",dismiss,VisualDesign.SubtitleFontSize,false,Fg(dark),StringAlignment.Center);
                if(!String.IsNullOrEmpty(failure))
                    DrawLabel(g,failure,new RectangleF(39,dismiss.Top,dismiss.Left-44,dismiss.Height),VisualDesign.SubtitleFontSize,false,ThemePalette.LevelColor(10,dark),StringAlignment.Near);
            }else{
                DrawSync(g,failure??owner.GenericIdleSummary??status,top,width,dark,!String.IsNullOrEmpty(failure),feedback);
            }
            if(layout.Paged) {
                FooterButton(g,VisualDesign.FooterPageRect(top,false),top,"back",902,layout.Start>0?feedback:null,dark,layout.Start>0?Fg(dark):Muted(dark));
                FooterButton(g,VisualDesign.FooterPageRect(top,true),top,"chevron",903,layout.End<layout.All.Count?feedback:null,dark,layout.End<layout.All.Count?Fg(dark):Muted(dark));
            }
            if(layout.HasCompactSupporterBadge&&layout.CompactSupporterRect.Width>0f){
                var badge=feedback.ActiveSupporterBadge;
                if(badge!=null){
                    var cr=layout.CompactSupporterRect;
                    bool chov=feedback.HoverAction==PopupPages.SupporterBannerActionId||feedback.PressedAction==PopupPages.SupporterBannerActionId;
                    string cardTheme=DeviceSettings.Current!=null?DeviceSettings.Current.SupporterBadgeTheme:"gold";
                    string effTheme=SupporterBadgeVerifier.EffectiveCardTheme(cardTheme,badge);
                    bool darkCard=dark||effTheme=="obsidian"||effTheme=="cyber";
                    Color bgA,bgB,bgC,tone,fgMain,fgSub;
                    SupporterBadgeVerifier.ResolveCardThemeColors(effTheme,darkCard,badge,badge.AccentColor(darkCard),out bgA,out bgB,out bgC,out tone,out fgMain,out fgSub);
                    if(chov){
                        bgA=ThemePalette.Blend(bgA,Color.White,darkCard?18:10);
                        bgC=ThemePalette.Blend(bgC,tone,darkCard?20:12);
                    }
                    using(var cp=VisualDesign.RoundRect(cr.X+.5f,cr.Y+.5f,cr.Width-1f,cr.Height-1f,7f)){
                        if(!VisualDesign.HighContrast){
                            var savedC=g.Save();
                            try{
                                g.SetClip(cp,CombineMode.Intersect);
                                using(var grad=new LinearGradientBrush(cr,bgA,bgC,125f)){
                                    var cb=new ColorBlend(3);
                                    cb.Colors=new[]{bgA,bgB,bgC};
                                    cb.Positions=new[]{0f,0.52f,1f};
                                    grad.InterpolationColors=cb;
                                    g.FillRectangle(grad,cr);
                                }
                                PaintCardFinishTexture(g,cr,effTheme,tone,darkCard);
                                using(var topLine=new Pen(Color.FromArgb(darkCard?50:120,Color.White),1f)){
                                    g.DrawLine(topLine,cr.X+6f,cr.Y+1.2f,cr.Right-6f,cr.Y+1.2f);
                                }
                            }finally{g.Restore(savedC);}
                        }else{
                            Fill(g,cr,SystemColors.Window,7f);
                        }
                        using(var cpen=new Pen(VisualDesign.HighContrast?SystemColors.Highlight:Color.FromArgb(chov?235:175,tone),1f))g.DrawPath(cpen,cp);
                    }
                    string sym=(badge.BadgeStyle=="star"&&badge.IsFounder)?"crown":badge.BadgeStyle;
                    DrawSymbol(g,sym,new RectangleF(cr.X+6f,cr.Y+(cr.Height-11f)/2f,11f,11f),VisualDesign.HighContrast?SystemColors.WindowText:tone);
                    DrawLabel(g,badge.Nickname,new RectangleF(cr.X+20f,cr.Y,Math.Max(10f,cr.Width-24f),cr.Height),VisualDesign.LargeFont?11f:10f,true,VisualDesign.HighContrast?SystemColors.WindowText:fgMain,StringAlignment.Near);
                    if(feedback.KeyboardFocus==PopupPages.SupporterBannerActionId)FocusRing(g,cr,Blue(dark),7f,1.5f);
                }
            }
            DrawFooterUtilities(g,top,layout.Paged,layout.HasCompactSupporterBadge?layout.CompactSupporterRect:RectangleF.Empty,dark,feedback);
            DrawMore(g,top,dark,feedback);
        }
        static void DrawMore(Graphics g,float top,bool dark,PanelFeedback feedback){
            var rect=VisualDesign.FooterMoreRect(top);
            var palette=ThemePalette.Current(dark);
            bool hovered=feedback!=null&&feedback.HoverAction==1;
            bool pressed=feedback!=null&&feedback.PressedAction==1;
            bool active=hovered||pressed;
            Color pillFill;
            Color pillBorder;
            if(VisualDesign.HighContrast){
                pillFill=active?SystemColors.Highlight:SystemColors.Window;
                pillBorder=SystemColors.WindowText;
            }else if(active){
                var overlay=palette.Interaction(pressed);
                pillFill=ThemePalette.Blend(palette.Track,overlay,overlay.A);
                pillBorder=Color.FromArgb(dark?48:34,palette.Foreground);
            }else{
                pillFill=Color.FromArgb(dark?14:10,palette.Foreground);
                pillBorder=Color.FromArgb(dark?22:16,palette.Foreground);
            }
            Fill(g,rect,pillFill,7f);
            using(var shape=VisualDesign.RoundRect(rect.X+.5f,rect.Y+.5f,rect.Width-1f,rect.Height-1f,7f))
            using(var pen=new Pen(pillBorder,1f))g.DrawPath(pen,shape);

            Color fg=VisualDesign.HighContrast&&active?palette.SelectedForeground:(active?Fg(dark):Muted(dark));
            float cardTop=VisualDesign.FooterCardTop(top);
            var card=new RectangleF(0,cardTop,VisualDesign.PanelWidth,VisualDesign.FooterCardHeight);
            InteractionLayout.Paint(g,card,rect,1,feedback,dark,false,delegate{
                float dotSize=VisualDesign.LargeFont?2.6f:2.3f;
                float dotStep=VisualDesign.LargeFont?4.8f:4.2f;
                float dotX=rect.X+(VisualDesign.LargeFont?9f:8f);
                float dotY=rect.Y+(rect.Height-dotSize)/2f;
                var dotsBounds=new RectangleF(dotX,dotY,dotStep*2f+dotSize,dotSize);
                if(InteractionLayout.Measuring){
                    InteractionLayout.Include(dotsBounds);
                }else{
                    using(var brush=new SolidBrush(fg))for(int i=0;i<3;i++)g.FillEllipse(brush,dotX+i*dotStep,dotY,dotSize,dotSize);
                }
                float labelX=dotsBounds.Right+(VisualDesign.LargeFont?5f:4f);
                DrawLabel(g,"更多",new RectangleF(labelX,rect.Y,Math.Max(1f,rect.Right-labelX-4f),rect.Height),VisualDesign.SubtitleFontSize,false,fg,StringAlignment.Near,StringTrimming.None);
            },false,1);
        }
        static void FooterButton(Graphics g,RectangleF rect,float top,string icon,int action,PanelFeedback feedback,bool dark,Color color) {
            bool active=feedback!=null&&(feedback.HoverAction==action||feedback.PressedAction==action);
            if(active)Fill(g,rect,ThemePalette.Current(dark).SegmentHover,7);
            float cardTop=VisualDesign.FooterCardTop(top);
            InteractionLayout.Paint(g,new RectangleF(0,cardTop,VisualDesign.PanelWidth,VisualDesign.FooterCardHeight),rect,action,feedback,dark,false,delegate{
                DrawSymbol(g,icon,VisualDesign.CenteredRect(rect,14,14),VisualDesign.HighContrast&&active?ThemePalette.Current(dark).SelectedForeground:color);
            },false,1);
        }
        static RectangleF DrawSync(Graphics g,string text,float top,float maximumWidth,bool dark,bool failure,PanelFeedback feedback) {
            bool toastPositive;
            string toast=PopupHostBridge.ActiveToastNotice(out toastPositive);
            bool usingToast=!String.IsNullOrEmpty(toast);
            if(usingToast){text=toast;failure=false;}
            else if(feedback!=null&&!String.IsNullOrEmpty(feedback.UpdatedNotice)){text=feedback.UpdatedNotice;failure=false;}
            var textRect=VisualDesign.FooterTextRect(top,maximumWidth);
            var refreshRect=VisualDesign.FooterRefreshRect(top);
            float spinDeg=0f,haloProgress=0f,haloAlpha=0f;
            if(refreshAnimActive&&!InteractionLayout.Measuring){
                float elapsedMs=(float)((Stopwatch.GetTimestamp()-refreshAnimStartTicks)*1000.0/Math.Max(1L,Stopwatch.Frequency));
                if(elapsedMs>=RefreshTotalDurationMs)refreshAnimActive=false;
                else EvaluateRefreshSyncAt(elapsedMs,PopupPages.Reduced,out spinDeg,out haloProgress,out haloAlpha);
            }
            bool refreshActive=feedback!=null&&(feedback.HoverAction==0||feedback.PressedAction==0);
            if(refreshActive)Fill(g,refreshRect,ThemePalette.Current(dark).SegmentHover,7);
            float cardTop=VisualDesign.FooterCardTop(top);
            var palette=ThemePalette.Current(dark);
            InteractionLayout.Paint(g,new RectangleF(0,cardTop,VisualDesign.PanelWidth,VisualDesign.FooterCardHeight),refreshRect,0,feedback,dark,false,delegate{
                var iconRect=VisualDesign.CenteredRect(refreshRect,14,14);
                Color iconColor=VisualDesign.HighContrast&&refreshActive?palette.SelectedForeground:(haloAlpha>0.05f?palette.Accent:Muted(dark));
                if(!InteractionLayout.Measuring&&Math.Abs(spinDeg)>0.5f){
                    var st=g.Save();
                    try{
                        float cx=iconRect.X+iconRect.Width/2f,cy=iconRect.Y+iconRect.Height/2f;
                        g.TranslateTransform(cx,cy);g.RotateTransform(spinDeg);g.TranslateTransform(-cx,-cy);
                        DrawSymbol(g,"refresh",iconRect,iconColor);
                    }finally{g.Restore(st);}
                }else{
                    DrawSymbol(g,"refresh",iconRect,iconColor);
                }
                if(!InteractionLayout.Measuring&&!VisualDesign.HighContrast&&haloAlpha>0.01f){
                    float cx=refreshRect.X+refreshRect.Width/2f,cy=refreshRect.Y+refreshRect.Height/2f;
                    float r=11.5f-3.5f*haloProgress;
                    int a=ClampAlpha((int)Math.Round(haloAlpha*255f));
                    using(var pen=new Pen(Color.FromArgb(a,palette.Accent),1.4f))g.DrawEllipse(pen,cx-r,cy-r,r*2f,r*2f);
                }
            },false,1);
            Color statusColor=failure?ThemePalette.LevelColor(10,dark):(usingToast&&toastPositive?palette.Accent:Muted(dark));
            DrawLabel(g,text,textRect,VisualDesign.SubtitleFontSize,usingToast&&toastPositive,statusColor,StringAlignment.Near);
            return textRect;
        }
    }
}
