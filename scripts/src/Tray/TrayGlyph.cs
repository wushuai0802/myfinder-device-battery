using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace AtkBatteryTray {
    // Native-size rendering based on Gemini's TrayTesterV3 prototype.
    // Numeric fitting and premultiplied alpha follow the approach documented
    // by Fan4Metal/mouse_tray; no mouse or system state is read here.
    public static class TrayGlyph {
        public static Color LevelColor(int? percent,bool dark) {
            if(VisualDesign.HighContrast)return percent.HasValue?SystemColors.WindowText:SystemColors.GrayText;
            if(!percent.HasValue)return dark?Color.FromArgb(160,166,176):Color.FromArgb(100,108,119);
            if(percent.Value<20)return dark?Color.FromArgb(255,98,91):Color.FromArgb(201,42,34);
            if(percent.Value<50)return dark?Color.FromArgb(228,201,103):Color.FromArgb(213,180,63);
            return dark?Color.FromArgb(61,212,135):Color.FromArgb(34,155,90);
        }
        internal static Color NumberFill(int? percent,bool stale){return VisualDesign.HighContrast?SystemColors.Window:percent.HasValue?LevelColor(stale?(int?)null:percent,true):Color.FromArgb(83,94,108);}
        internal static Color BadgeFill(int? percent,bool stale){
            if(VisualDesign.HighContrast)return SystemColors.Window;
            if(!percent.HasValue||stale)return Color.FromArgb(78,88,100);
            if(percent.Value<20)return Color.FromArgb(196,42,38);
            if(percent.Value<50)return Color.FromArgb(168,102,4);
            return Color.FromArgb(18,134,72);
        }
        internal static Color UpdateBadgeBackground(string style,int? percent,bool dark,bool stale,bool taskbarDark){
            string normalized=AtkBattery.TrayConfiguration.NormalizeTrayIconStyle(style);
            if(normalized=="badge")return BadgeFill(percent,stale);
            if(normalized=="minimal"||normalized=="device_number")return taskbarDark?Color.FromArgb(24,27,32):Color.FromArgb(242,244,248);
            if(normalized=="device")return LevelColor(percent,taskbarDark);
            return NumberFill(percent,stale);
        }
        static string FormatPercentText(int? percent){return percent.HasValue?Math.Max(0,Math.Min(100,percent.Value)).ToString():"--";}
        public static Bitmap RenderStyle(string style,int? percent,bool charge,bool dark,bool stale,int size,string kind,bool approximate=false,Color? updateBadge=null,bool? taskbarDark=null){
            string normalized=AtkBattery.TrayConfiguration.NormalizeTrayIconStyle(style);
            if(normalized=="device")return RenderDevice(percent,charge,dark,stale,size,kind,updateBadge,taskbarDark);
            if(normalized=="device_number")return RenderDeviceNumber(percent,charge,dark,stale,size,kind,approximate,updateBadge,taskbarDark);
            if(normalized=="badge")return RenderBadge(percent,charge,dark,stale,size,approximate,updateBadge,taskbarDark);
            if(normalized=="minimal")return RenderMinimal(percent,charge,dark,stale,size,approximate,updateBadge,taskbarDark);
            return Render(percent,charge,dark,stale,size,approximate,updateBadge,taskbarDark);
        }
        public static Bitmap RenderDeviceNumber(int? percent,bool charge,bool dark,bool stale,int size,string kind,bool approximate=false,Color? updateBadge=null,bool? taskbarDark=null){
            size=Math.Max(16,Math.Min(64,size));int canvas=size*4;
            bool effectiveDark=taskbarDark??dark;
            using(var large=new Bitmap(canvas,canvas,PixelFormat.Format32bppPArgb)){
                using(var g=Graphics.FromImage(large)){
                    g.Clear(Color.Transparent);g.SmoothingMode=SmoothingMode.AntiAlias;g.PixelOffsetMode=PixelOffsetMode.HighQuality;
                    g.ScaleTransform(canvas/32f,canvas/32f);
                    Color gray=LevelColor(null,effectiveDark);
                    Color foreground=VisualDesign.HighContrast?SystemColors.WindowText:(effectiveDark?Color.FromArgb(244,246,248):Color.FromArgb(26,34,44));
                    Color levelCol=VisualDesign.HighContrast?SystemColors.WindowText:LevelColor(stale?(int?)null:percent,effectiveDark);
                    Color symbol=percent.HasValue&&!stale?(charge?levelCol:foreground):gray;

                    // Left column: tall device silhouette (with charging bolt cleanly above it, never touching digits or top-right update dot)
                    DrawSideDeviceSymbol(g,kind,symbol,0.4f,charge?7.2f:2.8f,11.2f,charge?22.4f:26.4f);
                    if(charge){
                        Color boltCol=VisualDesign.HighContrast?SystemColors.WindowText:(percent.HasValue&&!stale?LevelColor(100,effectiveDark):gray);
                        PointF[] bolt={new PointF(6.8f,0.6f),new PointF(3.5f,4.9f),new PointF(5.7f,4.9f),new PointF(4.8f,8.6f),new PointF(8.5f,3.8f),new PointF(6.3f,3.8f)};
                        using(var brush=new SolidBrush(boltCol))g.FillPolygon(brush,bolt);
                    }

                    // Right column: slim level bar underneath bold level-colored digits
                    var track=new RectangleF(13.0f,25.4f,18.2f,3.6f);
                    Color trackCol=VisualDesign.HighContrast?SystemColors.GrayText:Color.FromArgb(effectiveDark?68:56,foreground);
                    using(var tp=VisualDesign.RoundRect(track.X,track.Y,track.Width,track.Height,1.8f))
                    using(var tb=new SolidBrush(trackCol))g.FillPath(tb,tp);
                    if(percent.HasValue&&!stale){
                        float fw=Math.Max(3.6f,track.Width*Math.Max(0,Math.Min(100,percent.Value))/100f);
                        using(var fp=VisualDesign.RoundRect(track.X,track.Y,fw,track.Height,1.8f))
                        using(var fb=new SolidBrush(levelCol))g.FillPath(fb,fp);
                    }

                    bool usePixelDigits=size==16||size==20;
                    if(!usePixelDigits){
                        float yShift=updateBadge.HasValue?1.8f:0f;
                        string txt=FormatPercentText(percent);
                        float hTarget=txt.Length>=3?14.2f:(updateBadge.HasValue?16.5f:18.2f);
                        DrawSideVectorDigits(g,txt,levelCol,new RectangleF(12.2f,2.6f+yShift,19.2f,21.4f-yShift),hTarget);
                    }
                }
                var result=new Bitmap(size,size,PixelFormat.Format32bppPArgb);
                try{
                    using(var g=Graphics.FromImage(result))using(var attributes=new ImageAttributes()){
                        g.CompositingMode=CompositingMode.SourceCopy;g.InterpolationMode=InterpolationMode.HighQualityBicubic;g.PixelOffsetMode=PixelOffsetMode.HighQuality;
                        attributes.SetWrapMode(WrapMode.TileFlipXY);g.DrawImage(large,new Rectangle(0,0,size,size),0,0,canvas,canvas,GraphicsUnit.Pixel,attributes);
                    }
                    if(size==16||size==20){
                        Color levelCol=VisualDesign.HighContrast?SystemColors.WindowText:LevelColor(stale?(int?)null:percent,effectiveDark);
                        string text=FormatPercentText(percent);
                        DrawSidePixelDigits(result,text,levelCol,size,updateBadge.HasValue);
                    }
                    result.SetPixel(0,0,Color.Transparent);result.SetPixel(size-1,0,Color.Transparent);
                    result.SetPixel(0,size-1,Color.Transparent);result.SetPixel(size-1,size-1,Color.Transparent);
                    if(updateBadge.HasValue)UpdateBadge.Paint(result,updateBadge.Value,effectiveDark);
                    return result;
                }catch{
                    result.Dispose();
                    throw;
                }
            }
        }
        static void DrawSideDeviceSymbol(Graphics g,string kind,Color color,float x,float y,float w,float h){
            float cx=x+w/2f,cy=y+h/2f;
            using(var pen=new Pen(color,2.1f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round})
            using(var fill=new SolidBrush(color)){
                if(kind=="mouse"){
                    float mw=Math.Min(w-1.2f,9.6f),mh=Math.Min(h-2.0f,18.5f);
                    using(var body=VisualDesign.RoundRect(cx-mw/2f,cy-mh/2f,mw,mh,mw/2f))g.DrawPath(pen,body);
                    g.DrawLine(pen,cx,cy-mh*0.27f,cx,cy-mh*0.02f);
                }else if(kind=="headset"){
                    float hw=Math.Min(w-0.6f,10.6f),hh=Math.Min(h-4.0f,14.8f);
                    g.DrawArc(pen,cx-hw*0.44f,cy-hh*0.48f,hw*0.88f,hh*0.72f,180,180);
                    using(var left=VisualDesign.RoundRect(cx-hw*0.50f,cy-hh*0.08f,3.0f,6.4f,1.3f))g.FillPath(fill,left);
                    using(var right=VisualDesign.RoundRect(cx+hw*0.50f-3.0f,cy-hh*0.08f,3.0f,6.4f,1.3f))g.FillPath(fill,right);
                }else if(kind=="speaker"){
                    float sw=Math.Min(w-1.4f,9.4f),sh=Math.Min(h-2.8f,16.4f);
                    using(var body=VisualDesign.RoundRect(cx-sw/2f,cy-sh/2f,sw,sh,2.0f))g.DrawPath(pen,body);
                    g.FillEllipse(fill,cx-1.3f,cy-sh*0.28f-1.3f,2.6f,2.6f);
                    float woofer=Math.Min(sw-3.4f,5.2f);
                    g.DrawEllipse(pen,cx-woofer/2f,cy+sh*0.16f-woofer/2f,woofer,woofer);
                }else if(kind=="keyboard"){
                    float kw=Math.Min(w-0.8f,10.4f),kh=Math.Min(h-5.0f,13.2f);
                    using(var body=VisualDesign.RoundRect(cx-kw/2f,cy-kh/2f,kw,kh,2.2f))g.DrawPath(pen,body);
                    for(int r=0;r<2;r++)for(int c=0;c<3;c++){
                        g.FillRectangle(fill,cx-kw/2f+2.0f+c*2.6f,cy-kh/2f+2.6f+r*3.2f,1.6f,1.8f);
                    }
                    g.DrawLine(pen,cx-kw*0.28f,cy+kh*0.28f,cx+kw*0.28f,cy+kh*0.28f);
                }else if(kind=="gamepad"){
                    float gw=Math.Min(w-0.2f,11.0f),gh=Math.Min(h-6.0f,10.6f);
                    using(var body=VisualDesign.RoundRect(cx-gw/2f,cy-gh/2f-1.0f,gw,gh*0.86f,4.0f))g.DrawPath(pen,body);
                    using(var lg=VisualDesign.RoundRect(cx-gw/2f+0.2f,cy+gh*0.08f,3.4f,4.6f,1.6f))g.FillPath(fill,lg);
                    using(var rg=VisualDesign.RoundRect(cx+gw/2f-3.6f,cy+gh*0.08f,3.4f,4.6f,1.6f))g.FillPath(fill,rg);
                    g.DrawLine(pen,cx-gw*0.26f,cy-1.2f,cx-gw*0.04f,cy-1.2f);
                    g.FillEllipse(fill,cx+gw*0.14f,cy-2.4f,2.0f,2.0f);
                }else{
                    float bw=Math.Min(w-1.4f,9.4f),bh=Math.Min(h-4.0f,14.2f);
                    using(var body=VisualDesign.RoundRect(cx-bw/2f,cy-bh/2f,bw,bh,2.4f))g.DrawPath(pen,body);
                    g.DrawLine(pen,cx-bw*0.24f,cy-bh*0.18f,cx+bw*0.24f,cy-bh*0.18f);
                    g.FillEllipse(fill,cx-1.2f,cy+bh*0.08f,2.4f,2.4f);
                }
            }
        }
        static void DrawSideVectorDigits(Graphics g,string text,Color fg,RectangleF box,float heightTarget){
            if(text=="--"){
                float dw=6.4f,dh=2.8f,gap=2.2f,total=dw*2f+gap;
                float sx=box.X+(box.Width-total)/2f,sy=box.Y+(box.Height-dh)/2f;
                using(var br=new SolidBrush(fg)){
                    using(var p1=VisualDesign.RoundRect(sx,sy,dw,dh,1.4f))g.FillPath(br,p1);
                    using(var p2=VisualDesign.RoundRect(sx+dw+gap,sy,dw,dh,1.4f))g.FillPath(br,p2);
                }
                return;
            }
            using(var path=new GraphicsPath())
            using(var family=ResolveDigitFontFamily(false))
            using(var format=StringFormat.GenericTypographic){
                path.AddString(text,family,(int)FontStyle.Bold,20f,PointF.Empty,format);
                var bounds=path.GetBounds();
                if(bounds.Width<=0.1f||bounds.Height<=0.1f)return;
                float sy=heightTarget/bounds.Height;
                float sx=Math.Min(sy,(box.Width-1.2f)/bounds.Width);
                if(Single.IsNaN(sx)||Single.IsInfinity(sx)||sx<=0f||Single.IsNaN(sy)||Single.IsInfinity(sy)||sy<=0f)return;
                using(var matrix=new Matrix()){
                    matrix.Translate(box.X+box.Width/2f,box.Y+box.Height/2f);
                    matrix.Scale(sx,sy);
                    matrix.Translate(-bounds.X-bounds.Width/2f,-bounds.Y-bounds.Height/2f);
                    path.Transform(matrix);
                }
                using(var brush=new SolidBrush(fg))g.FillPath(brush,path);
            }
        }
        public static Bitmap RenderBadge(int? percent,bool charge,bool dark,bool stale,int size,bool approximate=false,Color? updateBadge=null,bool? taskbarDark=null){
            size=Math.Max(16,Math.Min(64,size));int canvas=size*4;
            using(var large=new Bitmap(canvas,canvas,PixelFormat.Format32bppPArgb)){
                using(var g=Graphics.FromImage(large)){
                    g.Clear(Color.Transparent);g.SmoothingMode=SmoothingMode.AntiAlias;g.PixelOffsetMode=PixelOffsetMode.HighQuality;
                    g.ScaleTransform(canvas/32f,canvas/32f);
                    Color fill=BadgeFill(percent,stale);
                    Color fg=VisualDesign.HighContrast?SystemColors.WindowText:Color.White;
                    using(var shape=VisualDesign.RoundRect(1.2f,2.2f,29.6f,27.6f,7.5f)){
                        using(var badge=new SolidBrush(fill))g.FillPath(badge,shape);
                        using(var edge=new Pen(VisualDesign.HighContrast?SystemColors.WindowText:Color.FromArgb(46,Color.White),0.85f))g.DrawPath(edge,shape);
                    }
                    if(size>16){
                        if(updateBadge.HasValue)g.TranslateTransform(0,32f/size);
                        DrawDigits(g,FormatPercentText(percent),charge,fg,Color.Transparent,18.2f,16.4f,24.6f,23.2f);
                        if(updateBadge.HasValue)g.TranslateTransform(0,-32f/size);
                    }
                    if(charge){
                        if(updateBadge.HasValue)g.TranslateTransform(-23.5f,0);
                        using(var marker=new SolidBrush(VisualDesign.HighContrast?SystemColors.Window:Color.FromArgb(20,26,34)))g.FillEllipse(marker,24.6f,1.6f,6.6f,9.4f);
                        PointF[] bolt={new PointF(28.9f,2.6f),new PointF(26.0f,6.4f),new PointF(27.9f,6.4f),new PointF(27.0f,9.8f),new PointF(30.0f,5.4f),new PointF(28.2f,5.4f)};
                        using(var brush=new SolidBrush(VisualDesign.HighContrast?SystemColors.WindowText:Color.White))g.FillPolygon(brush,bolt);
                    }
                }
                var result=new Bitmap(size,size,PixelFormat.Format32bppPArgb);
                try{
                    using(var g=Graphics.FromImage(result))using(var attributes=new ImageAttributes()){
                        g.CompositingMode=CompositingMode.SourceCopy;g.InterpolationMode=InterpolationMode.HighQualityBicubic;g.PixelOffsetMode=PixelOffsetMode.HighQuality;
                        attributes.SetWrapMode(WrapMode.TileFlipXY);g.DrawImage(large,new Rectangle(0,0,size,size),0,0,canvas,canvas,GraphicsUnit.Pixel,attributes);
                    }
                    if(size==16){
                        Color fg=VisualDesign.HighContrast?SystemColors.WindowText:Color.White;
                        string text=FormatPercentText(percent);
                        DrawPixelDigits(result,text,fg,PixelFont5x8,5,8,updateBadge.HasValue?5:4,charge?1:2,1,size,charge,updateBadge.HasValue);
                    }
                    result.SetPixel(0,0,Color.Transparent);result.SetPixel(size-1,0,Color.Transparent);
                    result.SetPixel(0,size-1,Color.Transparent);result.SetPixel(size-1,size-1,Color.Transparent);
                    if(updateBadge.HasValue)UpdateBadge.Paint(result,updateBadge.Value,taskbarDark??dark);
                    return result;
                }catch{
                    result.Dispose();
                    throw;
                }
            }
        }
        public static Bitmap RenderMinimal(int? percent,bool charge,bool dark,bool stale,int size,bool approximate=false,Color? updateBadge=null,bool? taskbarDark=null){
            size=Math.Max(16,Math.Min(64,size));int canvas=size*4;
            bool effectiveDark=taskbarDark??dark;
            using(var large=new Bitmap(canvas,canvas,PixelFormat.Format32bppPArgb)){
                using(var g=Graphics.FromImage(large)){
                    g.Clear(Color.Transparent);g.SmoothingMode=SmoothingMode.AntiAlias;g.PixelOffsetMode=PixelOffsetMode.HighQuality;
                    g.ScaleTransform(canvas/32f,canvas/32f);
                    Color fg=VisualDesign.HighContrast?SystemColors.WindowText:LevelColor(stale?(int?)null:percent,effectiveDark);
                    if(size>16){
                        if(updateBadge.HasValue)g.TranslateTransform(0,32f/size);
                        string txt=FormatPercentText(percent);
                        float threeW=charge?(updateBadge.HasValue?20.6f:23.4f):(updateBadge.HasValue?25.8f:27.8f);
                        float? threeCx=txt.Length>=3?(charge?(updateBadge.HasValue?(float?)16.8f:(float?)13.0f):(updateBadge.HasValue?(float?)15.0f:null)):null;
                        DrawDigits(g,txt,charge,fg,Color.Transparent,22.4f,18.6f,28.8f,threeW,16.2f,threeCx);
                        if(updateBadge.HasValue)g.TranslateTransform(0,-32f/size);
                    }
                    if(charge){
                        if(updateBadge.HasValue)g.TranslateTransform(-23.5f,0);
                        Color boltColor=VisualDesign.HighContrast?SystemColors.WindowText:(effectiveDark?Color.White:Color.FromArgb(24,30,38));
                        PointF[] bolt={new PointF(28.8f,2.0f),new PointF(25.6f,6.4f),new PointF(27.7f,6.4f),new PointF(26.7f,10.2f),new PointF(30.2f,5.2f),new PointF(28.1f,5.2f)};
                        using(var brush=new SolidBrush(boltColor))g.FillPolygon(brush,bolt);
                    }
                }
                var result=new Bitmap(size,size,PixelFormat.Format32bppPArgb);
                try{
                    using(var g=Graphics.FromImage(result))using(var attributes=new ImageAttributes()){
                        g.CompositingMode=CompositingMode.SourceCopy;g.InterpolationMode=InterpolationMode.HighQualityBicubic;g.PixelOffsetMode=PixelOffsetMode.HighQuality;
                        attributes.SetWrapMode(WrapMode.TileFlipXY);g.DrawImage(large,new Rectangle(0,0,size,size),0,0,canvas,canvas,GraphicsUnit.Pixel,attributes);
                    }
                    if(size==16){
                        Color fg=VisualDesign.HighContrast?SystemColors.WindowText:LevelColor(stale?(int?)null:percent,effectiveDark);
                        string text=FormatPercentText(percent);
                        if(charge)DrawPixelDigits(result,text,fg,PixelFont5x8,5,8,updateBadge.HasValue?6:5,1,1,size,true,updateBadge.HasValue);
                        else DrawPixelDigits(result,text,fg,PixelFont6x10,6,10,updateBadge.HasValue?4:3,2,1,size,false,updateBadge.HasValue);
                    }
                    result.SetPixel(0,0,Color.Transparent);result.SetPixel(size-1,0,Color.Transparent);
                    result.SetPixel(0,size-1,Color.Transparent);result.SetPixel(size-1,size-1,Color.Transparent);
                    if(updateBadge.HasValue)UpdateBadge.Paint(result,updateBadge.Value,effectiveDark);
                    return result;
                }catch{
                    result.Dispose();
                    throw;
                }
            }
        }
        public static Bitmap Render(int? percent,bool charge,bool dark,bool stale,int size,bool approximate=false,Color? updateBadge=null,bool? taskbarDark=null) {
            size=Math.Max(16,Math.Min(64,size));int canvas=size*4;
            using(var large=new Bitmap(canvas,canvas,PixelFormat.Format32bppPArgb)) {
                using(var g=Graphics.FromImage(large)) {
                    g.Clear(Color.Transparent);g.SmoothingMode=SmoothingMode.AntiAlias;g.PixelOffsetMode=PixelOffsetMode.HighQuality;
                    g.ScaleTransform(canvas/32f,canvas/32f);
                    // The level color occupies the entire badge so it remains
                    // visible at 16px. Dark digits contrast with all three bands.
                    Color fill=NumberFill(percent,stale);
                    Color fg=VisualDesign.HighContrast?SystemColors.WindowText:percent.HasValue?Color.FromArgb(12,17,21):Color.White;
                    Color halo=Color.Transparent;
                    var badgeRect=new RectangleF(.8f,.8f,30.4f,30.4f);
                    using(var badge=new SolidBrush(fill))g.FillEllipse(badge,badgeRect);
                    using(var edge=new Pen(VisualDesign.HighContrast?SystemColors.WindowText:Color.FromArgb(65,Color.White),.8f))g.DrawEllipse(edge,badgeRect);
                    // Leave a full native pixel between the digit tops and the dot.
                    if(size>16){
                        if(updateBadge.HasValue)g.TranslateTransform(0,32f/size);
                        // Omit "~" prefix on the tiny 16-32px tray badge so approximate readings keep full two-digit
                        // legibility and never resemble a minus sign ("-"); tooltip and panel still disclose approximation.
                        DrawDigits(g,FormatPercentText(percent),charge,fg,halo);
                        if(updateBadge.HasValue)g.TranslateTransform(0,-32f/size);
                    }
                    if(charge) {
                        if(updateBadge.HasValue)g.TranslateTransform(-24,0);
                        using(var marker=new SolidBrush(Color.FromArgb(12,17,21)))g.FillEllipse(marker,25f,1.2f,6.4f,9.6f);
                        PointF[] bolt={new PointF(29.1f,2.2f),new PointF(26.2f,6.2f),new PointF(28.1f,6.2f),new PointF(27.2f,9.6f),new PointF(30.2f,5.2f),new PointF(28.4f,5.2f)};
                        using(var brush=new SolidBrush(Color.White))g.FillPolygon(brush,bolt);
                    }
                }
                var result=new Bitmap(size,size,PixelFormat.Format32bppPArgb);
                try{
                    using(var g=Graphics.FromImage(result)) {
                        g.CompositingMode=CompositingMode.SourceCopy;g.InterpolationMode=InterpolationMode.HighQualityBicubic;g.PixelOffsetMode=PixelOffsetMode.HighQuality;
                        using(var attributes=new ImageAttributes()){attributes.SetWrapMode(WrapMode.TileFlipXY);g.DrawImage(large,new Rectangle(0,0,size,size),0,0,canvas,canvas,GraphicsUnit.Pixel,attributes);}
                    }
                    if(size==16){
                        Color fg=VisualDesign.HighContrast?SystemColors.WindowText:percent.HasValue?Color.FromArgb(12,17,21):Color.White;
                        string text=FormatPercentText(percent);
                        DrawPixelDigits(result,text,fg,PixelFont5x8,5,8,updateBadge.HasValue?5:4,charge?1:2,1,size,charge,updateBadge.HasValue);
                    }
                    result.SetPixel(0,0,Color.Transparent);result.SetPixel(size-1,0,Color.Transparent);
                    result.SetPixel(0,size-1,Color.Transparent);result.SetPixel(size-1,size-1,Color.Transparent);
                    if(updateBadge.HasValue)UpdateBadge.Paint(result,updateBadge.Value,taskbarDark??dark);
                    return result;
                }catch{
                    result.Dispose();
                    throw;
                }
            }
        }
        public static Bitmap RenderDevice(int? percent,bool charge,bool dark,bool stale,int size,string kind,Color? updateBadge=null,bool? taskbarDark=null){
            size=Math.Max(16,Math.Min(64,size));int canvas=size*4;
            bool effectiveDark=taskbarDark??dark;
            using(var large=new Bitmap(canvas,canvas,PixelFormat.Format32bppPArgb)){
                using(var g=Graphics.FromImage(large)){
                    g.Clear(Color.Transparent);g.SmoothingMode=SmoothingMode.AntiAlias;g.PixelOffsetMode=PixelOffsetMode.HighQuality;g.ScaleTransform(canvas/32f,canvas/32f);
                    Color gray=LevelColor(null,effectiveDark),foreground=VisualDesign.HighContrast?SystemColors.WindowText:effectiveDark?Color.FromArgb(244,246,248):Color.FromArgb(27,36,48);
                    Color symbol=percent.HasValue&&!stale?foreground:gray;
                    if(updateBadge.HasValue)g.TranslateTransform(-4,0);
                    if(kind=="mouse"||kind=="keyboard"||kind=="headset"||kind=="gamepad")CompactRenderer.DrawSymbol(g,kind,new RectangleF(4,1,24,19),symbol);
                    else {
                        using(var pen=new Pen(symbol,1.9f))using(var shape=VisualDesign.RoundRect(7,2,18,17,3)){
                            g.DrawPath(pen,shape);g.DrawLine(pen,12,6,20,6);g.DrawLine(pen,12,10,20,10);g.DrawEllipse(pen,14.5f,13,3,3);
                        }
                    }
                    if(updateBadge.HasValue)g.TranslateTransform(4,0);
                    if(charge){
                        if(updateBadge.HasValue)g.TranslateTransform(-24,0);
                        using(var marker=new SolidBrush(Color.FromArgb(12,17,21)))g.FillEllipse(marker,25f,1.2f,6.4f,9.6f);
                        PointF[] bolt={new PointF(29.1f,2.2f),new PointF(26.2f,6.2f),new PointF(28.1f,6.2f),new PointF(27.2f,9.6f),new PointF(30.2f,5.2f),new PointF(28.4f,5.2f)};
                        using(var brush=new SolidBrush(percent.HasValue&&!stale?Color.White:gray))g.FillPolygon(brush,bolt);
                    }
                }
                var result=new Bitmap(size,size,PixelFormat.Format32bppPArgb);
                try{
                    using(var g=Graphics.FromImage(result))using(var attributes=new ImageAttributes()){
                        g.CompositingMode=CompositingMode.SourceCopy;g.InterpolationMode=InterpolationMode.HighQualityBicubic;g.PixelOffsetMode=PixelOffsetMode.HighQuality;
                        attributes.SetWrapMode(WrapMode.TileFlipXY);g.DrawImage(large,new Rectangle(0,0,size,size),0,0,canvas,canvas,GraphicsUnit.Pixel,attributes);
                        // Paint the bar at native resolution so resampling cannot
                        // brighten its colors or blur a one-pixel positive reading.
                        g.CompositingMode=CompositingMode.SourceOver;g.SmoothingMode=SmoothingMode.AntiAlias;
                        float barHeight=(float)Math.Round(size*.26f),barWidth=size-2,barTop=size-1-barHeight;
                        Color gray=LevelColor(null,effectiveDark);
                        using(var track=VisualDesign.RoundRect(1,barTop,barWidth,barHeight,1))
                        using(var brush=new SolidBrush(Color.FromArgb(100,gray)))g.FillPath(brush,track);
                        if(percent.HasValue&&percent.Value>0){
                            float filled=Math.Max(1,barWidth*Math.Min(100,percent.Value)/100f);
                            using(var fill=VisualDesign.RoundRect(1,barTop,filled,barHeight,1))
                            using(var brush=new SolidBrush(stale?gray:LevelColor(percent,effectiveDark)))g.FillPath(brush,fill);
                        }
                    }
                    // Keep the native margin transparent after bicubic downsampling.
                    for(int pixel=0;pixel<size;pixel++){result.SetPixel(pixel,0,Color.Transparent);result.SetPixel(pixel,size-1,Color.Transparent);result.SetPixel(0,pixel,Color.Transparent);result.SetPixel(size-1,pixel,Color.Transparent);}
                    if(updateBadge.HasValue)UpdateBadge.Paint(result,updateBadge.Value,effectiveDark);
                    return result;
                }catch{
                    result.Dispose();
                    throw;
                }
            }
        }
        static FontFamily ResolveDigitFontFamily(bool preferBahnschrift){
            if(preferBahnschrift){
                try{return new FontFamily("Bahnschrift");}
                catch(ArgumentException ex){AtkBattery.SafeDiagnostic.Transition("tray_glyph","font_bahnschrift:"+ex.GetType().Name);}
            }
            try{return new FontFamily("Segoe UI");}
            catch(ArgumentException ex){AtkBattery.SafeDiagnostic.Transition("tray_glyph","font_segoe:"+ex.GetType().Name);}
            return new FontFamily(GenericFontFamilies.SansSerif);
        }
        static void DrawDigits(Graphics g,string text,bool charge,Color fg,Color halo,float twoDigitHeight=18.2f,float threeDigitHeight=16.5f,float twoDigitWidth=24.4f,float threeDigitWidth=23f,float centerY=16.2f,float? centerX=null) {
            if(text=="--") {
                using(var pen=new Pen(fg,2.3f)) {
                    pen.StartCap=LineCap.Round;pen.EndCap=LineCap.Round;
                    float dashCx=centerX??16f;
                    g.DrawLine(pen,dashCx-6.5f,centerY,dashCx-2.5f,centerY);g.DrawLine(pen,dashCx+2.5f,centerY,dashCx+6.5f,centerY);
                }
                return;
            }
            using(var path=new GraphicsPath())
            using(var format=new StringFormat {FormatFlags=StringFormatFlags.NoWrap}) {
                using(var family=ResolveDigitFontFamily(true))path.AddString(text,family,(int)FontStyle.Bold,100f,PointF.Empty,format);
                var bounds=path.GetBounds();if(bounds.Width<=0.1f||bounds.Height<=0.1f)return;
                // Keep normal two-digit readouts large; 100 gets its own fit.
                float targetHeight=text.Length>=3?threeDigitHeight:twoDigitHeight;
                float sy=targetHeight/bounds.Height;
                float sx=Math.Min(sy,(text.Length>=3?threeDigitWidth:twoDigitWidth)/bounds.Width);
                if(Single.IsNaN(sx)||Single.IsInfinity(sx)||sx<=0f||Single.IsNaN(sy)||Single.IsInfinity(sy)||sy<=0f)return;
                float cx=centerX??(charge?14.8f:16f);
                using(var matrix=new Matrix()) {
                    matrix.Translate(cx,centerY);matrix.Scale(sx,sy);matrix.Translate(-bounds.X-bounds.Width/2f,-bounds.Y-bounds.Height/2f);path.Transform(matrix);
                }
                using(var brush=new SolidBrush(fg))g.FillPath(brush,path);
            }
        }
        // Pixel-aligned native-resolution glyph bitmaps for 16px (100% DPI) tray icons
        // and compact device_number pills, eliminating 4x bicubic subpixel blur & stroke collapse.
        static readonly string[][] PixelFont6x10={
            new[]{".####.","##..##","##..##","##..##","##..##","##..##","##..##","##..##","##..##",".####."},
            new[]{"..###.",".####.","##.##.","...##.","...##.","...##.","...##.","...##.","...##.","...##."},
            new[]{".####.","##..##","....##","....##","...##.","..##..",".##...","##....","##....","######"},
            new[]{".####.","##..##","....##","....##","..###.","....##","....##","....##","##..##",".####."},
            new[]{"...##.","..###.",".##.##","##..##","##..##","##..##","######","....##","....##","....##"},
            new[]{"######","##....","##....","#####.","....##","....##","....##","....##","##..##",".####."},
            new[]{"..####",".##...","##....","##....","#####.","##..##","##..##","##..##","##..##",".####."},
            new[]{"######","....##","....##","...##.","...##.","..##..","..##..",".##...",".##...",".##..."},
            new[]{".####.","##..##","##..##","##..##",".####.","##..##","##..##","##..##","##..##",".####."},
            new[]{".####.","##..##","##..##","##..##",".#####","....##","....##","....##","...##.","####.."}
        };
        static readonly string[][] PixelFont5x8={
            new[]{".###.","#...#","#...#","#...#","#...#","#...#","#...#",".###."},
            new[]{"..#..",".##..","..#..","..#..","..#..","..#..","..#..",".###."},
            new[]{".###.","#...#","....#","...#.","..#..",".#...","#....","#####"},
            new[]{".###.","#...#","....#","..##.","....#","....#","#...#",".###."},
            new[]{"...#.","..##.",".#.#.","#..#.","#####","...#.","...#.","...#."},
            new[]{"#####","#....","#....","####.","....#","....#","#...#",".###."},
            new[]{"..##.",".#...","#....","####.","#...#","#...#","#...#",".###."},
            new[]{"#####","....#","...#.","...#.","..#..","..#..",".#...",".#..."},
            new[]{".###.","#...#","#...#",".###.","#...#","#...#","#...#",".###."},
            new[]{".###.","#...#","#...#",".####","....#","....#","...#.",".##.."}
        };
        static readonly string[][] PixelFont5x7={
            new[]{".###.","#...#","#...#","#...#","#...#","#...#",".###."},
            new[]{"..#..",".##..","..#..","..#..","..#..","..#..",".###."},
            new[]{".###.","#...#","....#","..##.",".#...","#....","#####"},
            new[]{".###.","#...#","....#","..##.","....#","#...#",".###."},
            new[]{"...#.","..##.",".#.#.","#..#.","#####","...#.","...#."},
            new[]{"#####","#....","####.","....#","....#","#...#",".###."},
            new[]{"..##.",".#...","####.","#...#","#...#","#...#",".###."},
            new[]{"#####","....#","...#.","..#..","..#..",".#...",".#..."},
            new[]{".###.","#...#","#...#",".###.","#...#","#...#",".###."},
            new[]{".###.","#...#","#...#",".####","....#","...#.",".##.."}
        };
        static readonly string[][] PixelFont4x5={
            new[]{".##.","#..#","#..#","#..#",".##."},
            new[]{"..#.",".##.","..#.","..#.",".###"},
            new[]{"###.","...#",".##.","#...","####"},
            new[]{"###.","...#",".##.","...#","###."},
            new[]{"#..#","#..#","####","...#","...#"},
            new[]{"####","#...","###.","...#","###."},
            new[]{".###","#...","###.","#..#",".##."},
            new[]{"####","...#","..#.",".#..",".#.."},
            new[]{".##.","#..#",".##.","#..#",".##."},
            new[]{".##.","#..#",".###","...#","##.."}
        };
        static readonly string[] NarrowOne10={".#","##",".#",".#",".#",".#",".#",".#",".#",".#"};
        static readonly string[] NarrowZero10={".##.","#..#","#..#","#..#","#..#","#..#","#..#","#..#","#..#",".##."};
        static readonly string[] NarrowOne8={".#","##",".#",".#",".#",".#",".#",".#"};
        static readonly string[] NarrowZero8={".##.","#..#","#..#","#..#","#..#","#..#","#..#",".##."};
        static readonly string[] NarrowOne7={".#","##",".#",".#",".#",".#",".#"};
        static readonly string[] NarrowZero7={".##.","#..#","#..#","#..#","#..#","#..#",".##."};
        static readonly string[] NarrowOne5={".#","##",".#",".#",".#"};
        static readonly string[] NarrowZero5={".##.","#..#","#..#","#..#",".##."};
        static void StampMask(Bitmap bitmap,string[] mask,int x0,int y0,Color color){
            for(int r=0;r<mask.Length;r++){
                int py=y0+r;if(py<0||py>=bitmap.Height)continue;
                string row=mask[r];
                for(int c=0;c<row.Length;c++){
                    if(row[c]!='#')continue;
                    int px=x0+c;if(px<0||px>=bitmap.Width)continue;
                    bitmap.SetPixel(px,py,color);
                }
            }
        }
        static readonly string[][] PixelFont4x8={
            new[]{".##.","#..#","#..#","#..#","#..#","#..#","#..#",".##."},
            new[]{"..#.",".##.","..#.","..#.","..#.","..#.","..#.",".###"},
            new[]{".##.","#..#","...#","..#.",".#..","#...","#...","####"},
            new[]{"###.","...#","...#",".##.","...#","...#","#..#",".##."},
            new[]{"#..#","#..#","#..#","####","...#","...#","...#","...#"},
            new[]{"####","#...","#...","###.","...#","...#","#..#",".##."},
            new[]{".##.","#...","#...","###.","#..#","#..#","#..#",".##."},
            new[]{"####","...#","...#","..#.","..#.",".#..",".#..",".#.."},
            new[]{".##.","#..#","#..#",".##.","#..#","#..#","#..#",".##."},
            new[]{".##.","#..#","#..#",".###","...#","...#","..#.","##.."}
        };
        static readonly string[][] PixelFont3x7={
            new[]{"###","#.#","#.#","#.#","#.#","#.#","###"},
            new[]{".#.","##.",".#.",".#.",".#.",".#.","###"},
            new[]{"###","..#","..#","###","#..","#..","###"},
            new[]{"###","..#","..#","###","..#","..#","###"},
            new[]{"#.#","#.#","#.#","###","..#","..#","..#"},
            new[]{"###","#..","#..","###","..#","..#","###"},
            new[]{"###","#..","#..","###","#.#","#.#","###"},
            new[]{"###","..#","..#","..#",".#.",".#.",".#."},
            new[]{"###","#.#","#.#","###","#.#","#.#","###"},
            new[]{"###","#.#","#.#","###","..#","..#","###"}
        };
        static readonly string[] SideOne7={"#","#","#","#","#","#","#"};
        static readonly string[] SideOne8={"#","#","#","#","#","#","#","#"};
        static readonly string[] SideZero8={"###","#.#","#.#","#.#","#.#","#.#","#.#","###"};
        static void DrawSidePixelDigits(Bitmap bitmap,string text,Color color,int size,bool hasUpdateBadge){
            int rightX0=size==16?7:8;
            int rightW=size-rightX0;
            if(text=="--"){
                int dashW=size==16?3:4;
                int gap=1;
                int total=dashW*2+gap;
                int sx=rightX0+Math.Max(0,(rightW-total)/2);
                int sy=size==16?(hasUpdateBadge?7:6):(hasUpdateBadge?8:7);
                for(int dx=0;dx<dashW;dx++){
                    if(sx+dx<bitmap.Width)bitmap.SetPixel(sx+dx,sy,color);
                    if(sx+dashW+gap+dx<bitmap.Width)bitmap.SetPixel(sx+dashW+gap+dx,sy,color);
                }
                return;
            }
            if(size==16){
                int y0=hasUpdateBadge?5:3;
                if(text=="100"){
                    int sx=rightX0+Math.Max(0,(rightW-9)/2);
                    StampMask(bitmap,SideOne7,sx,y0,color);
                    StampMask(bitmap,PixelFont3x7[0],sx+2,y0,color);
                    StampMask(bitmap,PixelFont3x7[0],sx+6,y0,color);
                }else{
                    int w=text.Length*3+(text.Length-1);
                    int sx=rightX0+Math.Max(0,(rightW-w)/2);
                    for(int i=0;i<text.Length;i++){
                        if(text[i]>='0'&&text[i]<='9')StampMask(bitmap,PixelFont3x7[text[i]-'0'],sx+i*4,y0,color);
                    }
                }
            }else{
                int y0=hasUpdateBadge?6:4;
                if(text=="100"){
                    int sx=rightX0+Math.Max(0,(rightW-9)/2);
                    StampMask(bitmap,SideOne8,sx,y0,color);
                    StampMask(bitmap,SideZero8,sx+2,y0,color);
                    StampMask(bitmap,SideZero8,sx+6,y0,color);
                }else{
                    int w=text.Length*4+(text.Length-1);
                    int sx=rightX0+Math.Max(0,(rightW-w)/2);
                    for(int i=0;i<text.Length;i++){
                        if(text[i]>='0'&&text[i]<='9')StampMask(bitmap,PixelFont4x8[text[i]-'0'],sx+i*5,y0,color);
                    }
                }
            }
        }
        static void DrawPixelDigits(Bitmap bitmap,string text,Color color,string[][] font,int glyphWidth,int glyphHeight,int y0,int twoDigitGap,int threeDigitGap,int size,bool charge,bool hasUpdateBadge){
            if(text=="--"){
                int dashW=glyphWidth>=6?5:(glyphWidth>=5?4:4);
                int dashH=glyphHeight>=8?2:1;
                int gap=2;
                int total=dashW*2+gap;
                int startX=(size-total)/2;
                int dashY=y0+(glyphHeight-dashH)/2;
                for(int dy=0;dy<dashH;dy++){
                    for(int dx=0;dx<dashW;dx++){
                        int lx=startX+dx,rx=startX+dashW+gap+dx,py=dashY+dy;
                        if(py>=0&&py<bitmap.Height){
                            if(lx>=0&&lx<bitmap.Width)bitmap.SetPixel(lx,py,color);
                            if(rx>=0&&rx<bitmap.Width)bitmap.SetPixel(rx,py,color);
                        }
                    }
                }
                return;
            }
            if(text=="100"){
                // Compact 3-digit layout ("100"): 2px "1" + 1px + 4px "0" + 1px + 4px "0" = 12px wide.
                string[] one=glyphHeight>=10?NarrowOne10:(glyphHeight>=8?NarrowOne8:(glyphHeight>=7?NarrowOne7:NarrowOne5));
                string[] zero=glyphHeight>=10?NarrowZero10:(glyphHeight>=8?NarrowZero8:(glyphHeight>=7?NarrowZero7:NarrowZero5));
                int total=2+threeDigitGap+4+threeDigitGap+4;
                int x=(size-total)/2;
                if(charge&&!hasUpdateBadge)x=Math.Max(1,x-1);
                else if(charge)x=Math.Min(size-total-1,x+1);
                StampMask(bitmap,one,x,y0,color);
                StampMask(bitmap,zero,x+2+threeDigitGap,y0,color);
                StampMask(bitmap,zero,x+2+threeDigitGap+4+threeDigitGap,y0,color);
                return;
            }
            int gapPx=text.Length==2?twoDigitGap:0;
            int width=text.Length*glyphWidth+(text.Length-1)*gapPx;
            int start=(size-width)/2;
            if(charge){
                if(!hasUpdateBadge)start=Math.Max(1,start-1);
                else start=Math.Min(size-width-1,start+1);
            }
            for(int i=0;i<text.Length;i++){
                char ch=text[i];
                if(ch<'0'||ch>'9')continue;
                StampMask(bitmap,font[ch-'0'],start+i*(glyphWidth+gapPx),y0,color);
            }
        }
    }
}
