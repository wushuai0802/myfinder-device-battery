using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;
using MyFinder.SharedUi;

// All readers and writers are injected. Build/run under TEMP, never real settings.
static class ThemeTests {
    const BindingFlags Private=BindingFlags.Instance|BindingFlags.NonPublic;
    const BindingFlags Static=BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
    static readonly string[] Styles={"nordic","mica","leica","neumorphic","nothing","retro"};
    static string donorToken;
    const string HistoryNotice="关闭保留不删除历史，清除需单独操作";
    static readonly string[] Roles={"Card","Border","Foreground","Muted","Track","Accent","Selected","SelectedForeground"};
    static int checks,failures;
    static string output;
    static void Check(bool value,string message){if(!value)throw new Exception(message);checks++;}
    static void Run(string name,Action action){try{action();Console.WriteLine("PASS "+name);}catch(Exception e){failures++;Console.Error.WriteLine("FAIL "+name+": "+(e.InnerException??e).Message);}}
    static object Field(object target,string name){return target.GetType().GetField(name,Private).GetValue(target);}
    static void Set(object target,string name,object value){target.GetType().GetField(name,Private).SetValue(target,value);}
    static object Call(object target,string name,params object[] args){return target.GetType().GetMethod(name,Private|BindingFlags.Public).Invoke(target,args);}
    static Type PaletteType(){var type=typeof(CompactRenderer).Assembly.GetType("AtkBatteryTray.ThemePalette");Check(type!=null,"central ThemePalette exists");return type;}
    static object Palette(string style,bool dark){return PaletteType().GetMethod("For",Static).Invoke(null,new object[]{style,dark});}
    static Color Role(object palette,string role){return (Color)palette.GetType().GetField(role,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).GetValue(palette);}
    static void Style(AudioBindings pref,string style){var field=typeof(AudioBindings).GetField("ThemeStyle");Check(field!=null,"ThemeStyle is persisted");field.SetValue(pref,style);}
    static string Style(AudioBindings pref){var field=typeof(AudioBindings).GetField("ThemeStyle");Check(field!=null,"ThemeStyle is persisted");return (string)field.GetValue(pref);}
    static double Luminance(Color color){double[] v={color.R/255.0,color.G/255.0,color.B/255.0};for(int i=0;i<3;i++)v[i]=v[i]<=.04045?v[i]/12.92:Math.Pow((v[i]+.055)/1.055,2.4);return .2126*v[0]+.7152*v[1]+.0722*v[2];}
    static double Contrast(Color a,Color b){double x=Luminance(a),y=Luminance(b);return (Math.Max(x,y)+.05)/(Math.Min(x,y)+.05);}
    static Color Level(int? percent,bool dark){return (Color)PaletteType().GetMethod("LevelColor",Static).Invoke(null,new object[]{percent,dark});}
    static void Configuration(){
        string path=Path.Combine(output,"theme-settings.json");
        Check(Style(new AudioBindings())=="ocean","new configuration defaults to ocean");
        File.WriteAllText(path,"{\"SchemaVersion\":1,\"Theme\":\"dark\",\"MouseAlias\":\"保留名称\",\"WarningThreshold\":15}");
        var old=DeviceSettings.LoadBindings(path);Check(Style(old)=="nordic"&&old.Theme=="dark"&&old.MouseAlias=="保留名称"&&old.WarningThreshold==15,"old settings retain every other preference");
        var migrated=new[]{"nordic","mica","leica","mica","nordic","nordic","nordic"};
        int legacy=0;
        foreach(string style in new[]{"ocean","native","amber","mist","graphite","unknown",null}){
            var pref=old.Clone();Style(pref,style);DeviceSettings.SaveBindings(path,pref);var loaded=DeviceSettings.LoadBindings(path);
            Check(Style(loaded)==migrated[legacy++]&&loaded.Theme=="dark"&&loaded.MouseAlias==old.MouseAlias&&loaded.WarningThreshold==15,"round trip and unknown fallback preserve settings: "+style);
            Check(Style(loaded.Clone())==Style(loaded),"clone retains style");
        }
        File.WriteAllText(path,"{\"SchemaVersion\":1,\"ThemeStyle\":\"future\",\"Theme\":\"light\",\"MouseAlias\":\"未知配色不重置\"}");
        var unknown=DeviceSettings.LoadBindings(path);Check(Style(unknown)=="nordic"&&unknown.Theme=="light"&&unknown.MouseAlias=="未知配色不重置","unknown style in input JSON does not reset configuration");
        var attribute=(DataMemberAttribute)Attribute.GetCustomAttribute(typeof(AudioBindings).GetField("ThemeStyle"),typeof(DataMemberAttribute));Check(attribute!=null&&attribute.Order==21,"ThemeStyle uses next DataMember order");
    }
    static void Palettes(){
        VisualDesign.HighContrastOverride=false;
        Check(String.Join(",",Styles)==String.Join(",",ThemePalette.Keys),"six styles in frozen order");
        float[] cards = { 8f, 14f, 8f, 14f, 4f, 10f };
        float[] buttons = { 6f, 8f, 5f, 9f, 3f, 6f };
        float[] segments = { 6f, 9f, 5f, 10f, 3f, 7f };
        float[] thumbs = { 4f, 7f, 3f, 7f, 2f, 5f };
        float[] rails = { 6f, 8f, 5f, 10f, 3f, 6f };
        float[] meters = { 2f, 6f, 2f, 6f, 1f, 4f };
        foreach(string style in Styles)foreach(bool dark in new[]{true,false}){
            var t=ThemeTokens6.Get(style,dark);
            var p=ThemePalette.For(style,dark);
            int i = Array.IndexOf(Styles, style);
            bool outlined = style != "mica" && style != "neumorphic";
            Check(p.ThemeKey == style && p.Tokens == t && p.Elevated == (style != "nordic" && style != "nothing"), "S1 material " + style);
            Check(p.CardRadius == cards[i] && p.ButtonRadius == buttons[i] && p.RailItemRadius == rails[i], "S1 outer radii " + style);
            Check(p.SegmentRadius == segments[i] && p.SegmentButtonRadius == thumbs[i] && p.MeterBarRadius == meters[i], "S1 inner radii " + style);
            Check(p.HasCardBorder == outlined && p.CardBorderWidth == (outlined ? 1f : 0f) && p.Border.A == 255, "S1 outline and divider " + style);
            if (style == "leica") Check(p.Accent == (dark ? Color.FromArgb(212, 172, 98) : Color.FromArgb(142, 100, 32)), "S1 brass accent " + dark);
            var card=t.OpaqueSurface;
            var border=t[ThemeColor.CardBorder];
            Color[] colors={card,ThemeTokens6.Composite(border.A==0?t[ThemeColor.Rule]:border,card),
                t.Ink,t.SubInk,ThemeTokens6.Composite(t[ThemeColor.TrackBackground],card),t.Accent,
                t.Accent,ThemeTokens6.BestInk(t.Accent,Color.Black,Color.White)};
            for(int j=0;j<Roles.Length;j++)Check(Role(p,Roles[j]).ToArgb()==colors[j].ToArgb(),style+" "+dark+" exact "+Roles[j]);
            Check(p.WindowBackground==t.OpaqueWindow&&p.RailBackground==ThemeTokens6.Composite(t[ThemeColor.RailBackground],t.OpaqueWindow),"opaque window and rail");
            Check(Contrast(p.Foreground,card)>=4.5&&Contrast(p.Muted,card)>=4.5,"primary and secondary contrast");
            Check(Contrast(p.Accent,card)>=3&&Contrast(p.SelectedForeground,p.Selected)>=4.5,"accent and selection contrast");
            var pref=new AudioBindings {ThemeStyle=style};
            DeviceSettings.UseTransientConfiguration(pref);
            if(ThemeTokens6.IsDonorOnly(style)){
                Check(ThemePalette.Current(dark).StyleKey=="nordic"&&DeviceSettings.Current.ThemeStyle==style,"locked theme falls back without losing preference");
                pref.SupporterToken=donorToken;
                DeviceSettings.UseTransientConfiguration(pref);
            }
            foreach(int value in new[]{10,30,80})Check(Contrast(Level(value,dark),card)>=3,"semantic contrast "+style+" "+dark+" "+value);
            Check(Level(30,dark)==t[ThemeColor.Warn]&&Level(80,dark)==t[ThemeColor.OkGraphic],"level colors use token set");
            Check(PopupPages.Foreground(dark)==p.Foreground&&PopupPages.Muted(dark)==p.Muted&&PopupPages.Blue(dark)==p.Accent&&PopupPages.Track(dark)==p.Track,"popup colors use active palette");
        }
        foreach(bool dark in new[]{true,false})Check(ThemePalette.For("future",dark)==ThemePalette.For("ocean",dark),"unknown and ocean map to nordic");
    }
    static AudioReading Audio(){return new AudioReading {TimestampUtc=DateTime.UtcNow,SpeakerAvailable=true,SpeakerId="speaker",SpeakerName="桌面扬声器",HeadsetAvailable=true,HeadsetId="headset",HeadsetName="有线耳机",MicrophoneAvailable=true,MicrophoneId="mic",MicrophoneMuted=false,ActiveOutput="speaker",ConsoleOutputId="speaker",MultimediaOutputId="speaker",VolumeEndpointId="speaker",OutputVolumePercent=55,Devices=new[]{new AudioDeviceChoice {Id="headset",Name="有线耳机",Flow=0,FormFactor=3}}};}
    static DpiConfig Dpi(){var dpi=new DpiConfig {DeviceKey=MouseBattery.DeviceKey("theme-fixture"),TimestampUtc=DateTime.UtcNow,ActiveStage=1};foreach(int v in new[]{400,800,1600,3200})dpi.Stages.Add(new DpiStage {XDpi=v,YDpi=v});return dpi;}
    static WirelessDevice Device(string id,string name,int? percent,bool fresh=true,bool approximate=false){return new WirelessDevice {Id=id,Name=name,Kind="mouse",Transport="2.4 GHz",Percent=percent,Fresh=fresh,Approximate=approximate,Online=true,ConnectionState="connected",MeasurementState=fresh?"current":"cached",ConfirmedAtUtc=(fresh?DateTime.UtcNow:DateTime.UtcNow.AddHours(-2)).ToString("o")};}
    sealed class Fixture:IDisposable {
        internal readonly TrayContext Owner;internal readonly Details Popup;internal readonly PopupNavigation Nav;internal int Saves;
        internal Fixture(string style="ocean"){
            var pref=new AudioBindings {PanelLayout="bar",ReducedMotion=true,RememberReadings=false,VolumeCollapsed=false};Style(pref,style);if(!VisualDesign.HighContrast&&ThemeTokens6.IsDonorOnly(style))pref.SupporterToken=donorToken;DeviceSettings.UseTransientConfiguration(pref);
            Owner=new TrayContext(false,delegate(bool battery){return new MouseSnapshot {Battery=new BatteryReading {Percent=76,TimestampUtc=DateTime.UtcNow},Dpi=Dpi()};},delegate(int stage){throw new Exception("No device writes");},null,Audio,false,null,null,null,delegate{return false;},null,null,null,null,
                delegate(AudioBindings settings){Saves++;DeviceSettings.SaveBindings(Path.Combine(output,"theme-choice.json"),settings);DeviceSettings.UseTransientConfiguration(settings);});
            DateTime until=DateTime.UtcNow.AddSeconds(5);while((Owner.IsRefreshing||Owner.IsAudioBusy||Owner.Audio==null)&&DateTime.UtcNow<until){Application.DoEvents();Thread.Sleep(2);}Check(!Owner.IsRefreshing&&!Owner.IsAudioBusy&&Owner.Audio!=null,"fake readers settle");
            ((System.Windows.Forms.Timer)Field(Owner,"refresh")).Stop();Owner.Current=new BatteryReading {Percent=76,TimestampUtc=DateTime.UtcNow};Owner.Dpi=Dpi();Owner.Audio=Audio();Owner.NativeMousePresent=true;
            Popup=new Details(Owner);Set(Owner,"details",Popup);Nav=(PopupNavigation)Field(Popup,"navigation");
        }
        internal List<PopupControl> Rows(){return (List<PopupControl>)Call(Popup,"ControlsForPage");}
        internal void Activate(PopupControl row){Call(Popup,"PerformAction",row);}
        public void Dispose(){Owner.ExitThread();if(!Popup.IsDisposed)Popup.Dispose();Owner.Dispose();}
    }
    static void Choices(){
        using(var f=new Fixture()){
            Check(Enum.GetValues(typeof(PopupPage)).Length==4,"slim popup exposes exactly 4 quick-action pages");
            for(int i=0;i<Styles.Length;i++){
                var pref=DeviceSettings.Current.Clone();Style(pref,Styles[i]);pref.SupporterToken=donorToken;
                f.Owner.SavePreferences(pref);
                Check(Style(DeviceSettings.LoadBindings(Path.Combine(output,"theme-choice.json")))==Styles[i],"theme style saves cleanly through configuration writer: "+Styles[i]);
                Check(ThemePalette.Current(false).Accent==ThemePalette.For(Styles[i],false).Accent,"theme palette updates immediately: "+Styles[i]);
            }
        }
    }
    static void Groups(){
        using(var f=new Fixture()){
            var rows=PopupPages.Build(f.Owner,new PopupNavigation {Page=PopupPage.More,VisibleChoices=100},false);
            string actual=String.Join("|",rows.FindAll(delegate(PopupControl row){return row.Id!=6;}).ConvertAll(delegate(PopupControl row){return row.Text;}).ToArray());
            Check(actual=="打开控制中心|音源与麦克风|应用音量混音器|外观与设置|诊断与反馈|退出","slim More page exposes only the 6 quick actions: "+actual);
            foreach(int count in new[]{2,3,7}){
                var seen=new HashSet<string>();var nav=new PopupNavigation {Page=PopupPage.Audio,VisibleChoices=count};
                for(int page=0;page<20;page++){
                    rows=PopupPages.Build(f.Owner,nav,false);var size=PopupPages.SizeFor(rows);float bottom=0;foreach(var row in rows){if(row.Id==6||row.Id==PopupPages.VolumeMixerEntryId)continue;Check(row.Rect.Bottom<=size.Height&&row.Rect.Top>=bottom,"paged rows fit without overlap");bottom=row.Rect.Bottom;if(row.Id!=7&&row.Id!=8)seen.Add(row.Text);}
                    var next=rows.Find(delegate(PopupControl c){return c.Id==8;});if(next==null)break;nav.Offset+=count;
                }
                Check(seen.Count>=5,"every audio row remains reachable at "+count);
            }
        }
    }
    static string PageTexts(List<PopupControl> rows){return String.Join("|",rows.FindAll(delegate(PopupControl row){return row.Id!=6&&row.Id!=7&&row.Id!=8;}).ConvertAll(delegate(PopupControl row){return row.Text;}).ToArray());}
    static int PageOffset(List<PopupControl> rows,int id,int fallback){
        var row=rows.Find(delegate(PopupControl c){return c.Id==id;});Check(row!=null,"page navigation exists: "+id);
        var field=typeof(PopupControl).GetField("PageOffset");return field==null?fallback:(int)field.GetValue(row);
    }
    static Color Pixel(Bitmap image,float x,float y,int scale){return image.GetPixel((int)(x*scale),(int)(y*scale));}
    static int Pixels(Bitmap image,RectangleF area,int scale,Func<Color,bool> match){
        int count=0;for(int y=(int)(area.Top*scale);y<(int)(area.Bottom*scale);y++)for(int x=(int)(area.Left*scale);x<(int)(area.Right*scale);x++)if(match(image.GetPixel(x,y)))count++;return count;
    }
    static void PreferencePages(){
        using(var f=new Fixture()){
            foreach(var page in new[]{PopupPage.More,PopupPage.Audio,PopupPage.VolumeMixer})foreach(int limit in new[]{340,260,230,210}){
                var nav=new PopupNavigation {Page=page,VisibleChoices=Math.Max(2,Math.Min(7,(limit+24-88)/36-2)),MaximumHeight=limit};
                var starts=new HashSet<int>();int pages=0;
                while(true){
                    var rows=PopupPages.Build(f.Owner,nav,false);Check(starts.Add(nav.Offset),"bounded pagination advances without looping");pages++;
                    var size=PopupPages.SizeFor(rows);Check(size.Width==260&&size.Height<=limit,"slim page "+page+" fits the available logical work area: "+limit);
                    float bottom=0;foreach(var row in rows){if(row.Id==6||row.Id==PopupPages.VolumeMixerRefreshId||(page==PopupPage.Audio&&row.Id==PopupPages.VolumeMixerEntryId))continue;Check(row.Rect.Top>=bottom&&row.Rect.Bottom<=size.Height-28,"rows and footer never overlap on "+page);bottom=row.Rect.Bottom;}
                    foreach(float scale in new[]{1f,1.25f,1.5f,2f})Check(UiState.ScaleSize(size,scale).Height<=Math.Ceiling(limit*scale),"slim page fits after DPI scaling: "+page);
                    var next=rows.Find(delegate(PopupControl row){return row.Id==8;});if(next==null)break;nav.Offset=PageOffset(rows,8,nav.Offset+nav.VisibleChoices);Check(pages<20,"bounded pages finish");
                }
            }
        }
    }
    static void ToggleKnobs(){
        const int scale=4;VisualDesign.HighContrastOverride=false;
        foreach(string style in Styles)foreach(bool dark in new[]{true,false})foreach(bool on in new[]{false,true})using(var f=new Fixture(style)){
            var nav=new PopupNavigation {Page=PopupPage.Audio,VisibleChoices=100};
            var row=new PopupControl {Id=252,Rect=new RectangleF(10,44,240,34),Text="测试开关",Toggle=true,Checked=on,Enabled=true};
            var rows=new List<PopupControl>{row};
            var p=ThemePalette.Current(dark);float left=row.Rect.Right-37,top=row.Rect.Y+(row.Rect.Height-18)/2,cx=left+(on?21:9),cy=top+9;
            Color expected=on?p.SelectedForeground:dark?p.Muted:Color.White;
            using(var image=RenderPanel(PopupPages.SizeFor(rows),scale,delegate(Graphics g){PopupPages.Paint(g,f.Owner,nav,rows,dark,-1,-1,-1);})){
                Color center=Pixel(image,cx,cy,scale),track=Pixel(image,on?left+5:left+25,cy,scale);
                Check(center.ToArgb()==expected.ToArgb(),"toggle knob color: "+style+" "+dark+" "+on);
                Color boundary=!on&&!dark?p.Muted:center;Check(Contrast(boundary,track)>=3,"toggle boundary contrast: "+style+" "+dark+" "+on);
                if(!on&&!dark){var strip=new RectangleF(cx-7.5f,cy-2,1.5f,4);Check(Pixels(image,strip,scale,delegate(Color c){return c.ToArgb()==p.Muted.ToArgb();})>0,"light off toggle has a 1px secondary-text outline");}
            }
        }
    }
    static void EmbeddedThemePreviews() {
        var assembly = typeof(ControlCenterSwatchCard).Assembly;
        var names = Array.FindAll(assembly.GetManifestResourceNames(),
            delegate(string name) { return name.StartsWith("ThemePreview.", StringComparison.Ordinal); });
        Check(names.Length == 12, "exactly twelve embedded theme images");
        long total = 0;
        foreach (string style in Styles) foreach (string tone in new[] { "light", "dark" }) {
            string name = "ThemePreview.theme-" + style + "-" + tone + ".png";
            using (var stream = assembly.GetManifestResourceStream(name)) {
                Check(stream != null && stream.Length > 0 && stream.Length <= 22 * 1024, "preview size budget " + name);
                total += stream.Length;
                using (var image = Image.FromStream(stream, false, true))
                using (var pixels = new Bitmap(image)) {
                    Check(image.RawFormat.Guid == ImageFormat.Png.Guid && image.Width == 360 && image.Height == 202,
                        "decoded PNG dimensions " + name);
                    Check(pixels.GetPixel(0, 0).A == 255 && pixels.GetPixel(359, 201).A == 255,
                        "opaque control center canvas " + name);
                }
            }
        }
        Check(total <= 260000, "embedded theme preview total bytes " + total);
    }
    static void ThemeSwatches(){
        EmbeddedThemePreviews();
        foreach(string style in Styles)foreach(bool dark in new[]{true,false}){
            var p=ThemePalette.For(style,dark);
            Check(p.Card!=p.Accent&&p.Border!=p.Card&&p.Foreground!=p.Card,"each palette defines distinct card, border, foreground and accent: "+style+" "+dark);
        }
        using(var f=new Fixture("ocean")){
            var nav=new PopupNavigation {Page=PopupPage.Audio,VisibleChoices=100};var rows=PopupPages.Build(f.Owner,nav,false);
            var selected=rows.Find(delegate(PopupControl row){return row.Id==100;});
            Check(selected!=null,"audio output row exists");selected.Selected=true;
            using(var ordinary=RenderPanel(PopupPages.SizeFor(rows),4,delegate(Graphics g){PopupPages.Paint(g,f.Owner,nav,rows,false,-1,-1,-1);}))
                Check(Pixel(ordinary,180,selected.Rect.Y+selected.Rect.Height/2,4).ToArgb()==ThemePalette.Current(false).Selected.ToArgb(),"selected audio row keeps its selected fill");
        }
    }
    static Bitmap PopupRow(Fixture f,PopupNavigation nav,PopupControl row,bool dark,float scale,Action<Graphics> extra=null){
        var rows=new List<PopupControl>{row};
        return RenderPanel(PopupPages.SizeFor(rows),scale,delegate(Graphics g){PopupPages.Paint(g,f.Owner,nav,rows,dark,-1,-1,-1);if(extra!=null)extra(g);});
    }
    static Bitmap RowReference(Fixture f,PopupNavigation nav,PopupControl row,bool dark,float scale,Action<Graphics> draw){
        return PopupRow(f,nav,new PopupControl {Id=-1,Rect=row.Rect},dark,scale,draw);
    }
    static bool SameArea(Bitmap a,Bitmap b,RectangleF area,float scale){
        var crop=Rectangle.FromLTRB((int)Math.Floor(area.Left*scale),(int)Math.Floor(area.Top*scale),(int)Math.Ceiling(area.Right*scale),(int)Math.Ceiling(area.Bottom*scale));
        using(var left=a.Clone(crop,PixelFormat.Format32bppPArgb))using(var right=b.Clone(crop,PixelFormat.Format32bppPArgb))return SamePixels(left,right);
    }
    static void IconDetailRows(){
        foreach(bool dark in new[]{false,true})foreach(float scale in new[]{1f,1.25f,1.5f,2f})using(var f=new Fixture()){
            int count=0;
            var nav=new PopupNavigation {Page=PopupPage.Audio,VisibleChoices=100};
            foreach(var row in PopupPages.Build(f.Owner,nav,false))if(!String.IsNullOrEmpty(row.Icon)&&!String.IsNullOrEmpty(row.Detail)){
                count++;row.Selected=false;
                var rect=row.Rect;var icon=new RectangleF(16,rect.Top+4,16,16);var title=new RectangleF(40,rect.Top+1,187,22);
                var detail=new RectangleF(title.Left,rect.Top+22,rect.Right-title.Left-24,18);
                Check(icon.Top+icon.Height/2==title.Top+title.Height/2&&!icon.IntersectsWith(detail)&&detail.Left==title.Left,"reference icon aligns with the title and clears its detail column");
                using(var actual=PopupRow(f,nav,row,dark,scale))using(var expected=RowReference(f,nav,row,dark,scale,delegate(Graphics g){
                    var p=ThemePalette.Current(dark);VisualDesign.DrawSymbol(g,row.Icon,icon,p.Muted);
                    VisualDesign.DrawLabel(g,row.Text,title,11.5f,false,row.Enabled?p.Foreground:p.Muted,StringAlignment.Near);
                    var lines=row.Detail.Split('\n');for(int i=0;i<lines.Length;i++)VisualDesign.DrawLabel(g,lines[i],new RectangleF(detail.X,detail.Y+18*i,detail.Width,detail.Height),11,false,p.Muted,StringAlignment.Near);
                }))Check(SamePixels(actual,expected),"icon/title/detail rendering matches disjoint aligned rectangles: "+row.Id+" / "+scale+" / "+dark);
            }
            Check(count>=2,"covers both audio icon/detail rows");
        }
    }
    static void UnchangedRowContent(){
        foreach(bool dark in new[]{false,true})foreach(float scale in new[]{1f,1.25f,1.5f,2f})using(var f=new Fixture()){
            var nav=new PopupNavigation {Page=PopupPage.More};
            foreach(string detail in new[]{null,""}){
                var row=new PopupControl {Id=299,Rect=new RectangleF(10,44,240,34),Text="Single line",Icon="refresh",Detail=detail};
                using(var actual=PopupRow(f,nav,row,dark,scale))using(var expected=RowReference(f,nav,row,dark,scale,delegate(Graphics g){
                    var p=ThemePalette.Current(dark);VisualDesign.DrawSymbol(g,"refresh",new RectangleF(16,53,16,16),p.Muted);
                    VisualDesign.DrawLabel(g,row.Text,new RectangleF(40,44,187,34),11.5f,false,p.Foreground,StringAlignment.Near);
                }))Check(SamePixels(actual,expected),"single-line icon and text retain their original rectangles");
            }
            foreach(int id in new[]{217,299}){
                var row=new PopupControl {Id=id,Rect=new RectangleF(10,44,240,44),Text="Title",Detail="Description"};
                using(var actual=PopupRow(f,nav,row,dark,scale))using(var expected=RowReference(f,nav,row,dark,scale,delegate(Graphics g){
                    var p=ThemePalette.Current(dark);VisualDesign.DrawLabel(g,row.Text,new RectangleF(16,45,211,22),11.5f,false,p.Foreground,StringAlignment.Near);
                    VisualDesign.DrawLabel(g,row.Detail,new RectangleF(16,66,id==217?222:210,18),11,false,p.Muted,StringAlignment.Near);
                }))Check(SamePixels(actual,expected),"rows without icons retain their original title/detail rectangles: "+id);
            }
            foreach(string kind in new[]{"toggle","slider","wrapped"}){
                var row=new PopupControl {Id=299,Rect=new RectangleF(10,44,240,54),Text="Special row",Icon="refresh",Detail="Description",Toggle=kind=="toggle",Slider=kind=="slider",WrapText=kind=="wrapped"};
                using(var actual=PopupRow(f,nav,row,dark,scale)){
                    row.Detail=null;
                    using(var expected=PopupRow(f,nav,row,dark,scale))Check(SameArea(actual,expected,new RectangleF(15,44,19,54),scale),"special-row icon retains its single-line position: "+kind);
                }
            }
        }
    }
    static void Geometry(){
        Check(VisualDesign.PanelWidth==260&&VisualDesign.BatteryBarRect(0).Height==4&&VisualDesign.BatteryDigitSize==19&&VisualDesign.MainCardRadius==10&&VisualDesign.PanelRadius==12,"main geometry changes without changing dialog radius");
        using(var f=new Fixture()){
            var rows=PopupPages.Build(f.Owner,new PopupNavigation(),true);var expected=new Dictionary<int,RectangleF>{{0,new RectangleF(6,274,26,22)},{1,new RectangleF(193,274,60,22)},{2,new RectangleF(10,6,154,44)},{4,new RectangleF(168,6,80,44)},{200,new RectangleF(10,120,240,44)},{100,new RectangleF(12,180,97,26)},{101,new RectangleF(111,180,97,26)},{102,new RectangleF(216,178,34,30)},{240,new RectangleF(8,236,188,20)},{242,new RectangleF(200,234,28,24)},{241,new RectangleF(228,234,28,24)}};
            for(int i=0;i<4;i++)expected[10+i]=new RectangleF(12+i*59.5f,66,57.5f,26);
            foreach(var pair in expected){var row=rows.Find(delegate(PopupControl c){return c.Id==pair.Key;});Check(row!=null&&row.Rect==pair.Value,"classic hit region matches the redesigned geometry exactly: "+pair.Key);}
            f.Owner.GenericReady=true;f.Owner.NativeMousePresent=false;f.Owner.Audio.Devices=new AudioDeviceChoice[0];f.Owner.WirelessDevices=new[]{Device("theme-one","很长很长的设备名称",75)};
            var layout=WirelessLayout.Build(f.Owner,0,1000);rows=PopupPages.Build(f.Owner,new PopupNavigation(),false,layout);
            Check(rows.Find(delegate(PopupControl c){return c.Id==1000;}).Rect==new RectangleF(10,6,154,44)&&rows.Find(delegate(PopupControl c){return c.Id==2000;}).Rect==new RectangleF(168,6,80,44),"wireless name and meter use the same redesigned header hits");
        }
        using(var image=new Bitmap(520,100))using(var g=Graphics.FromImage(image))foreach(string style in Styles)foreach(float scale in new[]{1f,1.25f,1.5f,2f}){
            g.ResetTransform();g.ScaleTransform(scale,scale);
            foreach(string text in new[]{"0","100","≈100","--"}){
                float preferred=VisualDesign.BatteryDigitSize;float size=CompactRenderer.BatteryTextSize(g,text,preferred,VisualDesign.BatteryDigitsRect(0).Width);
                using(var font=new Font("Segoe UI",size,FontStyle.Bold,GraphicsUnit.Pixel))using(var format=new StringFormat {FormatFlags=StringFormatFlags.NoWrap}){
                    Check(size==preferred&&g.MeasureString(text,font,Int32.MaxValue,format).Width<=VisualDesign.BatteryDigitsRect(0).Width,"full sized battery label fits "+style+" "+text+" "+scale);
                    int fitted,lines;g.MeasureString(text,font,VisualDesign.BatteryDigitsRect(0).Size,format,out fitted,out lines);Check(fitted==text.Length&&lines==1,"all battery glyphs fit in one line");
                }
            }
            var bar=VisualDesign.BatteryBarRect(0);var digits=VisualDesign.BatteryDigitsRect(0);var percent=VisualDesign.BatteryPercentRect(0);
            Check(bar.X==12&&bar.Right==248&&bar.Height==4&&percent.Right==248,"battery track and percentage respect the right inset");
            Check(digits.Bottom<bar.Top&&percent.Bottom<bar.Top,"digits and percent remain above the battery bar");
            using(var font=new Font("Segoe UI",11,FontStyle.Regular,GraphicsUnit.Pixel))using(var format=new StringFormat {FormatFlags=StringFormatFlags.NoWrap}){int fitted,lines;g.MeasureString("%",font,percent.Size,format,out fitted,out lines);Check(fitted==1&&lines==1,"percent glyph fits at 11px");}
        }
    }
    static Bitmap Card(int percent,bool fresh,bool dark,bool wireless,string style="ocean",int threshold=20,bool headset=false){
        var pref=new AudioBindings {PanelLayout="bar",VolumeCollapsed=false,RememberReadings=false,WarningThreshold=threshold};Style(pref,style);DeviceSettings.UseTransientConfiguration(pref);
        var image=new Bitmap(260,400);using(var g=Graphics.FromImage(image)){
            g.Clear(Color.Transparent);
            if(wireless)using(var f=new Fixture(style)){DeviceSettings.UseTransientConfiguration(pref);f.Owner.GenericReady=true;f.Owner.NativeMousePresent=false;f.Owner.Audio.Devices=new AudioDeviceChoice[0];f.Owner.WirelessDevices=new[]{Device("theme-low","电量测试",percent,fresh)};CompactRenderer.PaintWireless(g,f.Owner,WirelessLayout.Build(f.Owner,0,1000),dark,new PanelFeedback());}
            else {
                var ear=headset?new HeadsetReading {Connected=true,ConnectionVerified=true,ReceiverPresent=true,Percent=percent,ConnectionTimestampUtc=DateTime.UtcNow,BatteryTimestampUtc=fresh?DateTime.UtcNow:DateTime.UtcNow.AddHours(-2)}:null;
                CompactRenderer.Paint(g,new BatteryReading {Percent=headset?76:percent,TimestampUtc=fresh||headset?DateTime.UtcNow:DateTime.UtcNow.AddHours(-2)},null,null,false,Dpi(),null,false,dark,ear,Audio());
            }
        }return image;
    }
    static void LowBattery(){
        VisualDesign.HighContrastOverride=false;
        foreach(string style in Styles)foreach(bool dark in new[]{true,false})foreach(int threshold in new[]{10,15,20})foreach(int kind in new[]{0,1,2}){
            bool wireless=kind==1,headset=kind==2;int y=headset?VisualDesign.MouseCardHeight(Dpi())+VisualDesign.CardGap:0;
            using(var low=Card(threshold,true,dark,wireless,style,threshold,headset))using(var above=Card(threshold+1,true,dark,wireless,style,threshold,headset))using(var history=Card(threshold,false,dark,wireless,style,threshold,headset)){
                Check(low.GetPixel(20,y+48)!=above.GetPixel(20,y+48),"fresh low battery tints "+style+" "+kind+" "+dark+" "+threshold);Check(history.GetPixel(20,y+48)==above.GetPixel(20,y+48),"above threshold and history do not tint");
                // Thin 11px percent strokes are antialiased; test their red hue,
                // independently of exact-color checks on the semantic palette.
                bool digit=false,percent=false;for(int x=199;x<248;x++)for(int row=y+13;row<y+37;row++){var pixel=low.GetPixel(x,row);if(pixel.R>100&&pixel.R-pixel.G>40&&pixel.R-pixel.B>40){if(x<235)digit=true;else percent=true;}}
                Check(digit&&!percent,"low digits use red while percent stays muted: "+style+" dark="+dark+" kind="+kind+" threshold="+threshold+" digits="+digit+" percent="+percent);
            }
            VisualDesign.HighContrastOverride=true;using(var low=Card(threshold,true,dark,wireless,style,threshold,headset))using(var above=Card(threshold+1,true,dark,wireless,style,threshold,headset))Check(low.GetPixel(20,y+48)==above.GetPixel(20,y+48),"high contrast does not tint");VisualDesign.HighContrastOverride=false;
        }
    }
    static bool SamePixels(Bitmap a,Bitmap b){
        if(a.Size!=b.Size)return false;
        var rect=new Rectangle(Point.Empty,a.Size);var x=a.LockBits(rect,ImageLockMode.ReadOnly,PixelFormat.Format32bppPArgb);var y=b.LockBits(rect,ImageLockMode.ReadOnly,PixelFormat.Format32bppPArgb);
        try{var left=new byte[x.Stride*x.Height];var right=new byte[y.Stride*y.Height];Marshal.Copy(x.Scan0,left,0,left.Length);Marshal.Copy(y.Scan0,right,0,right.Length);for(int i=0;i<left.Length;i++)if(left[i]!=right[i])return false;return true;}
        finally{a.UnlockBits(x);b.UnlockBits(y);}
    }
    static Bitmap ContrastFrame(string style,bool dark,int variant){
        using(var f=new Fixture(style)){
            if(variant==0)return RenderPanel(VisualDesign.PanelSizeFor(true,f.Owner.Dpi),1,delegate(Graphics g){CompactRenderer.Paint(g,f.Owner.Current,null,null,false,f.Owner.Dpi,null,false,dark,null,f.Owner.Audio,1,0,false,1,0,new PanelFeedback {HoverAction=240,PressedAction=1,KeyboardFocus=2});});
            if(variant==1){f.Owner.GenericReady=true;f.Owner.NativeMousePresent=false;f.Owner.Audio.Devices=new AudioDeviceChoice[0];f.Owner.WirelessDevices=new[]{Device("hc-low","低电量",12),Device("hc-full","满电量",100)};var layout=WirelessLayout.Build(f.Owner,0,1000);return RenderPanel(layout.Size,1,delegate(Graphics g){CompactRenderer.PaintWireless(g,f.Owner,layout,dark,new PanelFeedback {HoverAction=1000,PressedAction=0,KeyboardFocus=1});});}
            var nav=new PopupNavigation {Page=variant==2?PopupPage.More:variant==3?PopupPage.VolumeMixer:PopupPage.Audio,VisibleChoices=100};var rows=PopupPages.Build(f.Owner,nav,false);
            return RenderPanel(PopupPages.SizeFor(rows),1,delegate(Graphics g){PopupPages.Paint(g,f.Owner,nav,rows,dark,240,6,200);});
        }
    }
    static void HighContrast(){
        VisualDesign.HighContrastOverride=true;
        foreach(string style in Styles)foreach(bool dark in new[]{true,false}){
            var p=Palette(style,dark);Color[] system={SystemColors.Window,SystemColors.WindowText,SystemColors.WindowText,SystemColors.GrayText,SystemColors.Control,SystemColors.Highlight,SystemColors.Highlight,SystemColors.HighlightText};
            for(int i=0;i<Roles.Length;i++)Check(Role(p,Roles[i]).ToArgb()==system[i].ToArgb(),"high contrast system role "+Roles[i]);Check(Level(10,dark)==SystemColors.WindowText,"high contrast semantic colors are system colors");
        }
        try { for(int variant=0;variant<5;variant++)using(var expected=ContrastFrame("ocean",false,variant))foreach(string style in Styles)foreach(bool dark in new[]{true,false})using(var actual=ContrastFrame(style,dark,variant))Check(SamePixels(expected,actual),"high contrast rendered colors ignore style and mode in "+variant+" / "+style+" / "+dark); }
        finally { VisualDesign.HighContrastOverride=false; }
    }
    static void CheckMaterial(Bitmap image, ThemePalette p, string kind) {
        string label = kind + " " + p.ThemeKey + " " + p.Tokens.Tone;
        Color top = image.GetPixel(80, 20), bottom = image.GetPixel(80, 70);
        Check(top.A == 255 && bottom.A == 255, "opaque layered surface " + label);
        var gradient = p.Tokens.GradientOf(ThemeColor.CardBackground);
        if (gradient == null) {
            Check(top.ToArgb() == p.Card.ToArgb() && bottom.ToArgb() == p.Card.ToArgb(), "flat exact card fill " + label);
        } else {
            Check(Luminance(top) > Luminance(bottom), "top-lit gradient " + label);
        }
        if (p.ThemeKey == "nothing" || p.ThemeKey == "leica")
            Check(image.GetPixel(0, 48).A > 0 && image.GetPixel(0, 0).A == 0, "rounded structural edge " + label);
        if (p.ThemeKey == "nothing") {
            Check(image.GetPixel(20, 7).ToArgb() == p.Accent.ToArgb(), "vermilion dot " + label);
            Check(image.GetPixel(5, 8).ToArgb() != p.Card.ToArgb() && image.GetPixel(8, 5).ToArgb() != p.Card.ToArgb(),
                "corner crosshair " + label);
        }
        if (p.ThemeKey == "leica") Check(image.GetPixel(3, 48).ToArgb() == p.Accent.ToArgb(), "brass indicator " + label);
        if (p.ThemeKey == "retro") {
            Color lip = p.Tokens.IsNight ? Color.FromArgb(16, 19, 22) : p.Border;
            for (int y = 93; y < 96; y++)
                Check(image.GetPixel(100, y).ToArgb() == lip.ToArgb(), "three-pixel solid keycap lip " + label + " y=" + y);
        }
    }
    static void Surfaces(){
        foreach(string style in Styles)foreach(bool dark in new[]{true,false})using(var f=new Fixture(style)){
            var p=ThemePalette.Current(dark);
            Check(p.ThemeKey == style, "surface fixture has the requested theme " + style);
            using (var card = RenderPanel(new Size(260, 96), 1, delegate(Graphics g) {
                CompactRenderer.DrawSurface(g, new RectangleF(.5f, .5f, 259, 95), dark);
            })) CheckMaterial(card, p, "popup");
            using (var panel = RenderPanel(new Size(260, 98), 1, delegate(Graphics g) {
                CompactRenderer.DrawPanelSurface(g, VisualDesign.PanelCardRect(0, 96), dark, null);
            })) {
                CheckMaterial(panel, p, "panel");
                Check(panel.GetPixel(100, 96).A == 0, "no shadow overflow " + style);
            }
            // Retain the donor fixture for all six styles, even when system colors override them.
            try {
                VisualDesign.HighContrastOverride = true;
                using (var panel = RenderPanel(new Size(260, 98), 1, delegate(Graphics g) {
                    CompactRenderer.DrawPanelSurface(g, VisualDesign.PanelCardRect(0, 96), dark, null);
                })) {
                    Check(ThemePalette.Current(dark).ThemeKey == style, "high contrast fixture " + style);
                    Check(panel.GetPixel(0, 48).ToArgb() == SystemColors.WindowText.ToArgb()
                        && panel.GetPixel(20, 7).ToArgb() == SystemColors.Window.ToArgb()
                        && panel.GetPixel(100, 94).ToArgb() == SystemColors.Window.ToArgb(),
                        "one system outline, no marks or lip " + style);
                }
            } finally { VisualDesign.HighContrastOverride = false; }
            using(var main=RenderPanel(VisualDesign.PanelSizeFor(true,f.Owner.Dpi),1,delegate(Graphics g){CompactRenderer.Paint(g,f.Owner.Current,null,null,false,f.Owner.Dpi,null,false,dark,null,f.Owner.Audio);}))Check(main.GetPixel(78,71).ToArgb()==p.SegmentFill.ToArgb()&&main.GetPixel(100,90).ToArgb()==p.Accent.ToArgb(),"neutral floating selected segment and 12px accent pip");
            using(var image=new Bitmap(1,1))using(var g=Graphics.FromImage(image)){
                var status=VisualDesign.FooterTextRect(0,VisualDesign.FooterTextRight(false));
                Check(status.Left>VisualDesign.FooterRefreshRect(0).Right&&status.Right<VisualDesign.FooterMoreRect(0).Left,"footer status text sits cleanly between refresh icon and more menu pill");
                var pagedStatus=VisualDesign.FooterTextRect(0,VisualDesign.FooterTextRight(true));
                Check(pagedStatus.Left>VisualDesign.FooterRefreshRect(0).Right&&pagedStatus.Right<VisualDesign.FooterPageRect(0,false).Left,"paged footer status text sits cleanly before pagination buttons");
            }
            var rows=PopupPages.Build(f.Owner,new PopupNavigation {Page=PopupPage.More},false);
            Check(rows.Exists(delegate(PopupControl row){return row.Id==PopupPages.ControlCenterEntryId;}),"slim More page routes theme customization to Control Center");
            using(var normal=RenderPanel(new Size(260,96),1,delegate(Graphics g){CompactRenderer.Paint(g,f.Owner.Current,null,null,false,f.Owner.Dpi,null,false,dark,null,null);}))
            using(var hover=RenderPanel(new Size(260,96),1,delegate(Graphics g){CompactRenderer.Paint(g,f.Owner.Current,null,null,false,f.Owner.Dpi,null,false,dark,null,null,1,-1,false,1,-1,new PanelFeedback {HoverAction=2});})){
                bool changed=false;for(int x=12;x<164;x++)for(int y=10;y<40;y++)changed|=normal.GetPixel(x,y)!=hover.GetPixel(x,y);Check(changed,"name row hover remains visible without a persistent arrow");
                var symbols=new List<string>();CompactRenderer.SymbolObserver=delegate(string name,RectangleF rect){symbols.Add(name);};try{using(var frame=RenderPanel(new Size(260,VisualDesign.CardHeightNormal),1,delegate(Graphics g){CompactRenderer.Paint(g,f.Owner.Current,null,null,false,f.Owner.Dpi,null,false,dark,null,null,1,-1,false,1,-1,new PanelFeedback {HoverAction=2});})){}Check(!symbols.Contains("chevron"),"device title does not paint an arrow even on hover");}finally{CompactRenderer.SymbolObserver=null;}
            }
        }
    }
    static Rectangle KnobBounds(Bitmap image,Color color,PointF center,int scale){
        int left=image.Width,top=image.Height,right=-1,bottom=-1;
        // White knob and white card can share a color. Follow only the solid
        // interior connected to the center, enclosed by the accent outline.
        var pending=new Queue<Point>();var visited=new HashSet<int>();pending.Enqueue(new Point((int)(center.X*scale),(int)(center.Y*scale)));
        while(pending.Count>0){
            var point=pending.Dequeue();int x=point.X,y=point.Y;
            if(x<0||y<0||x>=image.Width||y>=image.Height||Math.Abs(x-center.X*scale)>=10*scale||Math.Abs(y-center.Y*scale)>=10*scale||!visited.Add(y*image.Width+x)||image.GetPixel(x,y).ToArgb()!=color.ToArgb())continue;
            left=Math.Min(left,x);top=Math.Min(top,y);right=Math.Max(right,x);bottom=Math.Max(bottom,y);
            pending.Enqueue(new Point(x-1,y));pending.Enqueue(new Point(x+1,y));pending.Enqueue(new Point(x,y-1));pending.Enqueue(new Point(x,y+1));
        }
        Check(right>=left&&bottom>=top,"knob has visible solid pixels");return Rectangle.FromLTRB(left,top,right+1,bottom+1);
    }
    static void VolumeKnobs(){
        const int scale=4;
        foreach(string style in Styles)foreach(bool dark in new[]{true,false})foreach(bool secondary in new[]{false,true})using(var f=new Fixture(style)){
            var nav=new PopupNavigation {Page=PopupPage.Audio,VisibleChoices=100};var rows=PopupPages.Build(f.Owner,nav,false);var row=rows.Find(delegate(PopupControl c){return c.Id==240;});
            var rect=secondary?row.Rect:VisualDesign.VolumeSliderRect(new RectangleF(0,0,260,VisualDesign.SystemVolumeHeight));var track=PopupPages.VolumeTrack(rect);var center=new PointF(track.X+track.Width*.55f,track.Y+track.Height/2);
            var palette=ThemePalette.Current(dark);Color expected=dark?palette.Foreground:Color.White;
            Check(palette.Knob.ToArgb()==expected.ToArgb(),"slider is white in light mode and retains the existing light knob in dark mode: "+style+" "+dark);
            Check(Contrast(dark?expected:palette.Accent,palette.Track)>=3,"slider fill or light-mode accent outline contrasts with the unfilled track");
            var bounds=new List<Rectangle>();
            for(int state=0;state<3;state++){
                var feedback=new PanelFeedback {HoverAction=state==1?240:-1,PressedAction=state==2?240:-1};
                using(var image=RenderPanel(secondary?PopupPages.SizeFor(rows):new Size(260,VisualDesign.SystemVolumeHeight),scale,delegate(Graphics g){
                    g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;g.PixelOffsetMode=System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    if(secondary)PopupPages.Paint(g,f.Owner,nav,rows,dark,feedback.HoverAction,feedback.PressedAction,-1);else CompactRenderer.SystemVolume(g,new RectangleF(0,0,260,VisualDesign.SystemVolumeHeight),f.Owner.Audio,dark,feedback);
                })){
                    Check(Pixel(image,center.X,center.Y,scale).ToArgb()==expected.ToArgb(),"both slider renderers use the correct knob fill");
                    Check(Pixels(image,new RectangleF(center.X-1,center.Y-(state==0?6:7)-.5f,2,1),scale,delegate(Color c){return c.ToArgb()==palette.Accent.ToArgb();})>0,"slider retains its accent outline above the track");
                    bounds.Add(KnobBounds(image,palette.Knob,center,scale));
                }
            }
            foreach(var bound in bounds)Check(Math.Abs(bound.Width-bound.Height)<=1,"volume knob stays circular");
            Check(Math.Abs(bounds[0].Width/(float)scale-11)<=.5f&&Math.Abs(bounds[1].Width/(float)scale-13)<=.5f&&bounds[1].Size==bounds[2].Size,"both sliders grow from 12px to 14px on hover/drag inside the 1px outline");
        }
    }
    static void RepaintCache(){
        using(var f=new Fixture()){
            Call(f.Popup,"UpdateLayoutSize");var handle=f.Popup.Handle;
            Check((bool)Call(f.Popup,"RenderLayeredFrame"),"hidden layered frame presents");var before=(string)Field(f.Popup,"lastPresentedKey");
            var pref=DeviceSettings.Current;Style(pref,"amber");DeviceSettings.UseTransientConfiguration(pref);
            Check((bool)Call(f.Popup,"RenderLayeredFrame"),"style change presents again");var after=(string)Field(f.Popup,"lastPresentedKey");Check(before!=after,"ThemeStyle invalidates the visible-content cache without another setting changing");
        }
    }
    static void RenderThemes(){
        RenderTrayIcons();
        const float scale=2;
        foreach(string style in Styles)foreach(bool dark in new[]{true,false})using(var f=new Fixture(style)){
            var pages=new List<Bitmap>();
            try {
                pages.Add(RenderPanel(VisualDesign.PanelSizeFor(true,f.Owner.Dpi),scale,delegate(Graphics g){CompactRenderer.Paint(g,f.Owner.Current,null,null,false,f.Owner.Dpi,null,false,dark,null,f.Owner.Audio,1,-1,false,1,-1,new PanelFeedback());}));
                f.Owner.GenericReady=true;f.Owner.NativeMousePresent=false;f.Owner.Audio.Devices=new AudioDeviceChoice[0];
                f.Owner.WirelessDevices=new[]{Device("preview-low","低电量 · 无线鼠标",14),Device("preview-full","满电 · 无线键盘",100),Device("preview-approx","估算电量 · 耳机",100,true,true),Device("preview-history","历史读数 · 仅供参考",12,false),Device("preview-long","这是一个很长很长的设备名称用于检查标题的省略显示和箭头预留区域",76)};
                f.Owner.WirelessDevices[1].Kind="keyboard";f.Owner.WirelessDevices[2].Kind="headset";
                var layout=WirelessLayout.Build(f.Owner,0,1000);
                pages.Add(RenderPanel(layout.Size,scale,delegate(Graphics g){CompactRenderer.PaintWireless(g,f.Owner,layout,dark,new PanelFeedback());}));
                var moreNav=new PopupNavigation {Page=PopupPage.More,VisibleChoices=10};var moreRows=PopupPages.Build(f.Owner,moreNav,false);
                pages.Add(RenderPanel(PopupPages.SizeFor(moreRows),scale,delegate(Graphics g){PopupPages.Paint(g,f.Owner,moreNav,moreRows,dark,-1,-1,-1);}));
                var audioNav=new PopupNavigation {Page=PopupPage.Audio,VisibleChoices=10};var audioRows=PopupPages.Build(f.Owner,audioNav,false);
                pages.Add(RenderPanel(PopupPages.SizeFor(audioRows),scale,delegate(Graphics g){PopupPages.Paint(g,f.Owner,audioNav,audioRows,dark,-1,-1,-1);}));
                int height=0;foreach(var page in pages)height=Math.Max(height,page.Height);
                using(var sheet=new Bitmap((260*4+24*5)*(int)scale,height+104*(int)scale,PixelFormat.Format32bppPArgb))using(var g=Graphics.FromImage(sheet)){
                    g.Clear(Color.FromArgb(128,128,128));g.ScaleTransform(scale,scale);
                    CompactRenderer.DrawLabel(g,ThemePalette.Name(style)+" / "+(dark?"深色":"浅色"),new RectangleF(24,12,1000,28),18,true,Color.White,StringAlignment.Near);
                    string[] titles={"主界面 / 音源与展开音量","多设备 / 低电量与历史读数","更多选项 / 精简快捷菜单","音源与麦克风"};
                    for(int i=0;i<pages.Count;i++){
                        float x=24+i*284;CompactRenderer.DrawLabel(g,titles[i],new RectangleF(x,48,260,24),12,false,Color.White,StringAlignment.Near);
                        g.DrawImage(pages[i],new RectangleF(x,80,260,pages[i].Height/scale));
                    }
                    string path=Path.Combine(output,style+"-"+(dark?"dark":"light")+".png");sheet.Save(path,ImageFormat.Png);Console.WriteLine(path);
                }
            }finally{foreach(var page in pages)page.Dispose();}
        }
    }
    static void RenderTrayIcons(){
        int?[] levels={0,1,15,46,80,100,null,46,46};string[] labels={"0%","1%","15%","46%","80%","100%","无读数","充电","历史"};
        string[] kinds={"mouse","keyboard","headset","device"};
        using(var sheet=new Bitmap(180+levels.Length*152+12,1088,PixelFormat.Format32bppPArgb))using(var g=Graphics.FromImage(sheet)){
            g.Clear(Color.FromArgb(115,120,128));
            CompactRenderer.DrawLabel(g,"托盘图标 / 原生像素尺寸；设备图标依次为鼠标、键盘、耳机、通用设备；1% 检查最小填充",new RectangleF(12,4,sheet.Width-24,28),15,true,Color.White,StringAlignment.Near);
            for(int state=0;state<levels.Length;state++)CompactRenderer.DrawLabel(g,labels[state],new RectangleF(180+state*152,32,152,24),13,true,Color.White,StringAlignment.Center);
            int row=0;foreach(bool dark in new[]{false,true})foreach(string style in new[]{"number","device"})foreach(int size in new[]{16,20,24,32}){
                int y=60+row++*64;Color background=dark?Color.FromArgb(32,32,32):Color.FromArgb(243,243,243);using(var brush=new SolidBrush(background))g.FillRectangle(brush,0,y,sheet.Width,64);
                CompactRenderer.DrawLabel(g,(dark?"深色":"浅色")+" / "+(style=="number"?"数字":"设备")+" / "+size+"px",new RectangleF(10,y,164,64),13,false,dark?Color.White:Color.Black,StringAlignment.Near);
                for(int state=0;state<levels.Length;state++){
                    int count=style=="device"?4:1;float start=180+state*152+(152-(count*size+(count-1)*4))/2f;
                    for(int kind=0;kind<count;kind++)using(var bitmap=style=="device"?TrayGlyph.RenderDevice(levels[state],state==7,dark,state==8,size,kinds[kind]):TrayGlyph.Render(levels[state],state==7,dark,state==8,size))g.DrawImageUnscaled(bitmap,(int)start+kind*(size+4),y+(64-size)/2);
                }
            }
            string path=Path.Combine(output,"tray-icons.png");sheet.Save(path,ImageFormat.Png);Console.WriteLine(path);
        }
    }
    static Bitmap RenderPanel(Size size,float scale,Action<Graphics> paint){
        var image=new Bitmap((int)Math.Ceiling(size.Width*scale),(int)Math.Ceiling(size.Height*scale),PixelFormat.Format32bppPArgb);
        using(var g=Graphics.FromImage(image)){g.Clear(Color.Transparent);g.ScaleTransform(scale,scale);paint(g);}return image;
    }
    static void TrayGlyphPercentClamping(){
        foreach(string style in new[]{"number","badge","minimal","device_number"})foreach(int size in new[]{16,24}){
            using(var zero=TrayGlyph.RenderStyle(style,0,false,true,false,size,"mouse"))
            using(var neg=TrayGlyph.RenderStyle(style,-5,false,true,false,size,"mouse"))
            using(var hundred=TrayGlyph.RenderStyle(style,100,false,true,false,size,"mouse"))
            using(var over=TrayGlyph.RenderStyle(style,150,false,true,false,size,"mouse")){
                Check(SamePixels(zero,neg),"TrayGlyph."+style+"("+size+"px) clamps negative percent to 0");
                Check(SamePixels(hundred,over),"TrayGlyph."+style+"("+size+"px) clamps >100 percent to 100");
            }
        }
        // #4763: speaker side glyph renders non-empty pixels and DeviceKindOverrides resolves & clones cleanly.
        using(var spk=TrayGlyph.RenderStyle("side",82,false,true,false,24,"speaker")){
            int opaque=0;for(int y=0;y<spk.Height;y++)for(int x=0;x<spk.Width;x++)if(spk.GetPixel(x,y).A>20)opaque++;
            Check(opaque>20,"TrayGlyph side speaker renders visible icon pixels");
        }
        Check(AudioBindings.NormalizeDeviceKindOverride(" Speaker ")=="speaker"&&AudioBindings.NormalizeDeviceKindOverride("invalid_kind")==null,"NormalizeDeviceKindOverride whitelists known device kinds");
        var kindPref=new AudioBindings();
        kindPref.SetDeviceKindOverride("dev-a","speaker");
        kindPref.SetDeviceKindOverride("dev-b","gamepad");
        kindPref.SetDeviceKindOverride("dev-b","auto");
        Check(kindPref.ResolveDisplayKind("dev-a","headset")=="speaker","ResolveDisplayKind applies explicit speaker override");
        Check(kindPref.ResolveDisplayKind("dev-b","mouse")=="mouse","SetDeviceKindOverride auto clears override");
        kindPref.ManualMergedPairs.Add(new DeviceMergePair {PrimaryId="dev-a",SecondaryId="dev-a-bt"});
        Check(kindPref.ResolveDisplayKind("dev-a-bt","headset")=="speaker","ResolveDisplayKind follows merged pair partner override");
        var kindClone=kindPref.Clone();
        kindClone.SetDeviceKindOverride("dev-a","earbuds");
        Check(kindPref.ResolveDisplayKind("dev-a","headset")=="speaker"&&kindClone.ResolveDisplayKind("dev-a","headset")=="earbuds","AudioBindings.Clone isolates DeviceKindOverrides dictionary");
    }
    static string BuildTestSupporterToken(System.Security.Cryptography.RSACryptoServiceProvider rsa,string nickname,string badge,string tier){
        string json="{\"v\":1,\"app\":\"myfinder-device-battery\",\"nick\":\""+nickname+"\",\"badge\":\""+badge+"\",\"tier\":\""+tier+"\",\"issued\":\"2026-12-10\",\"key_id\":\"primary\"}";
        byte[] payload=System.Text.Encoding.UTF8.GetBytes(json);
        byte[] sig=rsa.SignData(payload,System.Security.Cryptography.CryptoConfig.MapNameToOID("SHA256"));
        return SupporterBadgeVerifier.TokenPrefix+Convert.ToBase64String(payload).TrimEnd('=').Replace('+','-').Replace('/','_')+"."+Convert.ToBase64String(sig).TrimEnd('=').Replace('+','-').Replace('/','_');
    }
    static void ControlCenterFormHardening(){
        // 1. DPI normalization and ResolveMinimumSize non-finite guards
        Check(ControlCenterForm.NormalizeDpiScale(float.NaN)==1f,"NormalizeDpiScale maps NaN to 1");
        Check(ControlCenterForm.NormalizeDpiScale(float.PositiveInfinity)==1f,"NormalizeDpiScale maps +Infinity to 1");
        Check(ControlCenterForm.NormalizeDpiScale(float.NegativeInfinity)==1f,"NormalizeDpiScale maps -Infinity to 1");
        Check(ControlCenterForm.NormalizeDpiScale(0.5f)==1f,"NormalizeDpiScale clamps sub-1 to 1");
        Check(ControlCenterForm.NormalizeDpiScale(1.5f)==1.5f,"NormalizeDpiScale keeps valid 1.5");
        Check(ControlCenterForm.NormalizeDpiScale(10f)==5f,"NormalizeDpiScale caps extreme scale");
        var nanMin=ControlCenterForm.ResolveMinimumSize(new Rectangle(0,0,1920,1040),float.NaN);
        var infMin=ControlCenterForm.ResolveMinimumSize(new Rectangle(0,0,1920,1040),float.PositiveInfinity);
        Check(nanMin.Width==560&&nanMin.Height==500&&infMin.Width==560&&infMin.Height==500,"ResolveMinimumSize sanitizes NaN and Infinity scales");

        // 2. WM_DPICHANGED destination-monitor clamping helper
        var secondMonitor=new Rectangle(1920,0,2560,1400);
        var suggestedOnSecond=new Rectangle(2050,80,1500,980);
        Size nextMin;
        var resolved=ControlCenterForm.ResolveDpiChangedSuggestedBounds(suggestedOnSecond,secondMonitor,1.5f,out nextMin);
        Check(resolved.X==2050&&resolved.Y==80&&secondMonitor.Contains(resolved)&&nextMin.Width==840&&nextMin.Height==750,"ResolveDpiChangedSuggestedBounds clamps against destination monitor instead of old monitor");

        // 3. UTF-16 surrogate-safe truncation
        Check(ControlCenterForm.TruncateWithEllipsis(null,42)==""&&ControlCenterForm.TruncateWithEllipsis("abc",0)=="","TruncateWithEllipsis handles null and non-positive limits");
        Check(ControlCenterForm.TruncateWithEllipsis("short",42)=="short","TruncateWithEllipsis keeps short strings untouched");
        string withEmoji=new string('a',41)+"\uD83D\uDD0Btail";
        string trunc=ControlCenterForm.TruncateWithEllipsis(withEmoji,42);
        Check(trunc==new string('a',41)+"…"&&!Char.IsHighSurrogate(trunc[trunc.Length-2]),"TruncateWithEllipsis never splits a trailing UTF-16 surrogate pair");

        // 4. SortDevicesByUrgency null list and null entries
        Check(ControlCenterForm.SortDevicesByUrgency(null).Count==0,"SortDevicesByUrgency handles null list");
        var urgent=new ControlCenterDeviceItem {Key="low",Battery=new BatteryView {Fresh=true,Percent=15,Charging=false}};
        var charging=new ControlCenterDeviceItem {Key="chg",Battery=new BatteryView {Fresh=true,Percent=80,Charging=true}};
        var sorted=ControlCenterForm.SortDevicesByUrgency(new List<ControlCenterDeviceItem>{null,charging,null,urgent});
        Check(sorted.Count==4&&sorted[0]==urgent&&sorted[1]==charging&&sorted[2]==null&&sorted[3]==null,"SortDevicesByUrgency handles multiple null elements without NRE");

        // 5. Live ControlCenterForm regressions: theme sync, ApplyDpiScale re-entrancy/disposal, search collapse poll, supporter save failure, null HiddenDeviceIds
        var origPub=SupporterBadgeVerifier.PublicKeyOverride;
        bool failSaves=false;
        try {
            var pref=new AudioBindings {Theme="dark",ThemeStyle="ocean",PanelLayout="bar",ReducedMotion=true,RememberReadings=false};
            DeviceSettings.UseTransientConfiguration(pref);
            using(var owner=new TrayContext(false,delegate(bool b){return new MouseSnapshot {Battery=new BatteryReading {Percent=76,TimestampUtc=DateTime.UtcNow},Dpi=Dpi()};},delegate(int s){throw new Exception("No device writes");},null,Audio,false,null,null,null,delegate{return false;},null,null,null,null,
                delegate(AudioBindings settings){if(failSaves)throw new IOException("disk full");DeviceSettings.UseTransientConfiguration(settings);})){
                try {
                    DateTime until=DateTime.UtcNow.AddSeconds(5);while((owner.IsRefreshing||owner.IsAudioBusy||owner.Audio==null)&&DateTime.UtcNow<until){Application.DoEvents();Thread.Sleep(2);}
                    ((System.Windows.Forms.Timer)Field(owner,"refresh")).Stop();
                    owner.Current=new BatteryReading {Percent=76,TimestampUtc=DateTime.UtcNow};owner.Dpi=Dpi();owner.Audio=Audio();owner.NativeMousePresent=true;
                    using(var form=new ControlCenterForm(owner,ControlCenterPage.Devices,null,null)){
                        form.Opacity=0;form.ShowInTaskbar=false;form.Show();Application.DoEvents();
                        var hdrControls=form.Controls.Find("GlobalSearchHeader",true);
                        var scrollControls=form.Controls.Find("GlobalSearchScrollHost",true);
                        Check(hdrControls.Length==1&&scrollControls.Length==1,"global search exposes header and scroll host panels");
                        var darkCard=ThemePalette.For("ocean",true).Card;
                        var lightCard=ThemePalette.For("ocean",false).Card;
                        Check(hdrControls[0].BackColor.ToArgb()==darkCard.ToArgb()&&scrollControls[0].BackColor.ToArgb()==darkCard.ToArgb(),"global search header and scroll host start with dark card color");

                        var lightPref=DeviceSettings.Current.Clone();lightPref.Theme="light";DeviceSettings.UseTransientConfiguration(lightPref);
                        form.RefreshTheme();Application.DoEvents();
                        Check(hdrControls[0].BackColor.ToArgb()==lightCard.ToArgb()&&scrollControls[0].BackColor.ToArgb()==lightCard.ToArgb(),"RefreshTheme updates global search header and scroll host colors");

                        // ApplyDpiScale re-entrancy guard must not dispose live fonts
                        float beforeScale=form.CurrentDpiScale;
                        var liveFont=(Font)Field(form,"bodyFont");
                        Set(form,"rebuilding",true);
                        try{form.ApplyDpiScale(beforeScale+0.5f,false);}finally{Set(form,"rebuilding",false);}
                        Check(Math.Abs(form.CurrentDpiScale-beforeScale)<0.01f&&liveFont.Size>0f,"ApplyDpiScale during rebuilding returns early without disposing live fonts");
                        Check(((float?)Field(form,"pendingDpiScale")).HasValue,"ApplyDpiScale during rebuilding keeps the latest DPI request pending");
                        form.GetType().GetMethod("FlushPendingDpiScale",Private).Invoke(form,null);Application.DoEvents();
                        Check(Math.Abs(form.CurrentDpiScale-(beforeScale+0.5f))<0.01f&&!((float?)Field(form,"pendingDpiScale")).HasValue,"pending DPI request is applied once rebuilding ends");
                        form.ApplyDpiScale(beforeScale,false);Application.DoEvents();

                        // ApplyDpiScale with expanded dropdown updates dropdown geometry cleanly
                        form.ExpandGlobalSearch(false);Application.DoEvents();
                        form.ApplyDpiScale(beforeScale+0.5f,false);Application.DoEvents();
                        Check(Math.Abs(form.CurrentDpiScale-(beforeScale+0.5f))<0.01f,"ApplyDpiScale applies cleanly when not rebuilding");

                        // CollapseGlobalSearch starts deferredRefreshTimer if pointer is held when deferred refresh is pending
                        bool pointerHeld=true;
                        form.PointerPressedReader=delegate{return pointerHeld;};
                        Set(form,"deferredDataRefresh",true);
                        var deferTimer=(System.Windows.Forms.Timer)Field(form,"deferredRefreshTimer");
                        deferTimer.Stop();
                        form.CollapseGlobalSearch();
                        Check(form.HasDeferredDataRefresh&&deferTimer.Enabled,"CollapseGlobalSearch arms deferredRefreshTimer when pointer is held");
                        pointerHeld=false;
                        deferTimer.Stop();

                        // BuildDeviceItems tolerates null HiddenDeviceIds
                        var nullHidPref=DeviceSettings.Current.Clone();nullHidPref.HiddenDeviceIds=null;DeviceSettings.UseTransientConfiguration(nullHidPref);
                        Check(form.BuildDeviceItems().Count>0,"BuildDeviceItems tolerates null HiddenDeviceIds");

                        // ApplySupporterToken returns false and preserves save failure notice when persistence throws
                        using(var rsa=new System.Security.Cryptography.RSACryptoServiceProvider(2048)){
                            rsa.PersistKeyInCsp=false;
                            SupporterBadgeVerifier.PublicKeyOverride=rsa.ToXmlString(false);
                            string token=BuildTestSupporterToken(rsa,"测试支持者","star","supporter");
                            failSaves=true;
                            string err;
                            bool applied=form.ApplySupporterToken(token,out err);
                            var rail=(ControlCenterRail)Field(form,"rail");
                            var noticeLbl=(Label)Field(form,"noticeLabel");
                            Check(!applied&&!String.IsNullOrEmpty(err)&&rail.ActiveSupporterBadge==null&&noticeLbl.Text.Contains("disk full"),"ApplySupporterToken fails cleanly and keeps save error notice when persistence throws");
                        }

                        form.ExpandGlobalSearch(false);
                        Application.DoEvents();
                        form.Dispose();
                        form.ApplyDpiScale(2f,false);
                        form.Dispose();
                        Check(form.IsDisposed,"Dispose with expanded global search, ApplyDpiScale and double Dispose after disposal complete cleanly");
                    }
                } finally {
                    owner.ExitThread();
                }
            }
        } finally {
            SupporterBadgeVerifier.PublicKeyOverride=origPub;
        }
    }
    static void VisualDesignHardening() {
        var prev=DeviceSettings.Current;
        try {
            // AudioCardFor tolerates null HiddenDeviceIds without NRE
            var nullHid=new AudioBindings {PanelLayout="ring",HiddenDeviceIds=null};
            DeviceSettings.UseTransientConfiguration(nullHid);
            var card=VisualDesign.AudioCardFor(null,Audio());
            Check(card!=null,"AudioCardFor handles null HiddenDeviceIds cleanly");

            // HideMainPanelVolume and VolumeCollapsed produce consistent non-negative heights
            var collapsedPref=new AudioBindings {PanelLayout="bar",HideMainPanelVolume=false,VolumeCollapsed=true};
            DeviceSettings.UseTransientConfiguration(collapsedPref);
            Check(VisualDesign.CurrentSystemVolumeHeight==VisualDesign.SystemVolumeHeightFor(true),"CurrentSystemVolumeHeight matches collapsed height");
            var hiddenVolPref=new AudioBindings {PanelLayout="bar",HideMainPanelVolume=true,VolumeCollapsed=false};
            DeviceSettings.UseTransientConfiguration(hiddenVolPref);
            Check(VisualDesign.CurrentSystemVolumeHeight==0&&VisualDesign.SystemVolumeRectFor(false,null).Height==0,"HideMainPanelVolume collapses system volume height to 0");

            // SelectionIconRect stays clamped inside segment bounds for long labels, while keeping short labels centered
            var seg=new RectangleF(10f,20f,97f,26f);
            var shortIcon=VisualDesign.SelectionIconRect(seg,"扬声器");
            Check(shortIcon.X>seg.X+4f&&shortIcon.Right<=seg.Right,"short selection icon stays centered inside segment");
            var longIcon=VisualDesign.SelectionIconRect(seg,"VeryLongLocalizedAudioEndpointName");
            var longLabel=VisualDesign.SelectionIconLabelRect(seg,"VeryLongLocalizedAudioEndpointName");
            Check(longIcon.X>=seg.X+4f&&longLabel.X>=longIcon.Right&&longLabel.Width>=0f,"long selection label clamps icon inside segment left bound");

            // Non-finite inputs to SelectionIconRect / SelectionIconLabelRect / VolumeKnobRect return empty cleanly
            var nanRect=new RectangleF(Single.NaN,0f,50f,20f);
            Check(VisualDesign.SelectionIconRect(nanRect,"A").IsEmpty,"SelectionIconRect rejects NaN rect");
            Check(VisualDesign.SelectionIconLabelRect(nanRect,"A").IsEmpty,"SelectionIconLabelRect rejects NaN rect");
            Check(VisualDesign.VolumeKnobRect(new RectangleF(0f,0f,Single.PositiveInfinity,4f),50).IsEmpty,"VolumeKnobRect rejects infinite track");

            // ThemedToastPopup pins all native Win32 P/Invokes to System32 and guards 1x1 paint
            var toastType=typeof(ThemedToastPopup);
            var nativeToast=toastType.GetNestedType("NativeToastMethods",BindingFlags.NonPublic);
            Check(nativeToast!=null,"ThemedToastPopup.NativeToastMethods exists");
            foreach(string methodName in new[]{"ShowWindow","SetWindowPos","DwmSetWindowAttribute"}){
                var m=nativeToast.GetMethod(methodName,BindingFlags.NonPublic|BindingFlags.Static);
                Check(m!=null,"NativeToastMethods."+methodName+" exists");
                var attr=(DefaultDllImportSearchPathsAttribute)Attribute.GetCustomAttribute(m,typeof(DefaultDllImportSearchPathsAttribute));
                Check(attr!=null&&attr.Paths==DllImportSearchPath.System32,"NativeToastMethods."+methodName+" pinned to System32");
            }
            using(var toast=new ThemedToastPopup(new ThemedToastRequest {Severity=BatteryAlertSeverity.Warning,Title="T",Body="B",Percent=15},true,1f,null))
            using(var tinyBmp=new Bitmap(2,2))
            using(var tinyG=Graphics.FromImage(tinyBmp)){
                toast.ClientSize=new Size(1,1);
                var onPaint=toastType.GetMethod("OnPaint",BindingFlags.NonPublic|BindingFlags.Instance);
                onPaint.Invoke(toast,new object[]{new PaintEventArgs(tinyG,new Rectangle(0,0,1,1))});
                Check(true,"ThemedToastPopup.OnPaint skips degenerate 1x1 ClientSize cleanly");
            }

            // ThemedToastPopup hover/press motion: reduced motion snaps, a live handle eases
            bool? prevReduced=PopupPages.ReducedOverride;
            try {
                var motionReq=new ThemedToastRequest {Severity=BatteryAlertSeverity.Warning,Title="T",Body="B",Percent=15};
                PopupPages.ReducedOverride=true;
                using(var motionToast=new ThemedToastPopup(motionReq,true,1f,null)) {
                    int lastAction=motionToast.ButtonsForTest.Count-1;
                    Check(lastAction>=1,"toast exposes action buttons for hover motion");
                    var hit=motionToast.ButtonsForTest[lastAction];
                    int hx=(int)Math.Round(hit.Rect.X+hit.Rect.Width/2f);
                    int hy=(int)Math.Round(hit.Rect.Y+hit.Rect.Height/2f);
                    Check(motionToast.PressForTest==0f&&motionToast.ActionHoverForTest(lastAction)==0f&&motionToast.CloseHoverForTest==0f,"toast motion starts at rest");
                    Call(motionToast,"OnMouseMove",new MouseEventArgs(MouseButtons.None,0,hx,hy,0));
                    Check(Math.Abs(motionToast.ActionHoverForTest(lastAction)-1f)<0.001f,"reduced motion snaps toast action hover");
                    Check(motionToast.ActionHoverForTest(0)==0f,"unhovered toast action stays at rest");
                    Call(motionToast,"OnMouseDown",new MouseEventArgs(MouseButtons.Left,1,hx,hy,0));
                    Check(Math.Abs(motionToast.PressForTest-1f)<0.001f,"reduced motion snaps toast press");
                    Call(motionToast,"OnMouseUp",new MouseEventArgs(MouseButtons.Left,1,hx,hy,0));
                    Check(motionToast.PressForTest==0f,"toast press releases on mouse up");
                    var closeRect=motionToast.CloseButtonRectForTest;
                    Call(motionToast,"OnMouseMove",new MouseEventArgs(MouseButtons.None,0,(int)Math.Round(closeRect.X+closeRect.Width/2f),(int)Math.Round(closeRect.Y+closeRect.Height/2f),0));
                    Check(Math.Abs(motionToast.CloseHoverForTest-1f)<0.001f&&motionToast.ActionHoverForTest(lastAction)==0f,"toast close hover snaps while cleared actions rest");
                    Call(motionToast,"OnMouseLeave",EventArgs.Empty);
                    Check(motionToast.CloseHoverForTest==0f,"toast hover clears on leave");
                    using(var bmp=new Bitmap(Math.Max(1,motionToast.ClientSize.Width),Math.Max(1,motionToast.ClientSize.Height)))
                    using(var g=Graphics.FromImage(bmp))
                        Call(motionToast,"OnPaint",new PaintEventArgs(g,new Rectangle(Point.Empty,motionToast.ClientSize)));
                }
                DeviceSettings.UseTransientConfiguration(new AudioBindings {VisualTactileMode="standard",EnableMicroAnimations=true,ReducedMotion=false});
                PopupPages.ReducedOverride=false;
                using(var easedToast=new ThemedToastPopup(motionReq,true,1f,null)) {
                    IntPtr toastHandle=easedToast.Handle;
                    Check(toastHandle!=IntPtr.Zero&&easedToast.IsHandleCreated,"toast test window handle created for eased hover");
                    var hit=easedToast.ButtonsForTest[easedToast.ButtonsForTest.Count-1];
                    int hx=(int)Math.Round(hit.Rect.X+hit.Rect.Width/2f);
                    int hy=(int)Math.Round(hit.Rect.Y+hit.Rect.Height/2f);
                    Call(easedToast,"OnMouseMove",new MouseEventArgs(MouseButtons.None,0,hx,hy,0));
                    float eased=easedToast.ActionHoverForTest(easedToast.ButtonsForTest.Count-1);
                    if(SharedMotionDriver.MotionEnabled)
                        Check(eased>=0f&&eased<1f,"live toast hover eases from rest instead of snapping (value="+eased+")");
                    else
                        Check(Math.Abs(eased-1f)<0.001f,"motion disabled by environment snaps toast hover to target");
                }
            } finally { PopupPages.ReducedOverride=prevReduced; }
        } finally {
            DeviceSettings.UseTransientConfiguration(prev);
        }
    }
    [STAThread] static int Main(string[] args){
        bool render=args.Length>0&&args[0]=="--render";output=Path.GetFullPath(args[render?1:0]);Directory.CreateDirectory(output);var previous=DeviceSettings.Current;
        var oldOverride=SupporterBadgeVerifier.PublicKeyOverride;
        using(var rsa=new System.Security.Cryptography.RSACryptoServiceProvider(2048)){
            rsa.PersistKeyInCsp=false;
            SupporterBadgeVerifier.PublicKeyOverride=rsa.ToXmlString(false);
            donorToken=BuildTestSupporterToken(rsa,"Test","star","supporter");
        }
        try{VisualDesign.HighContrastOverride=false;if(render){RenderThemes();return 0;}Run("ThemeStyle compatibility",Configuration);Run("exact palette and WCAG contrast",Palettes);Run("choice save and stay",Choices);Run("noninteractive preference groups and paging",Groups);Run("group-aligned preferences and bounded fallback",PreferencePages);Run("toggle knob rendering and contrast",ToggleKnobs);Run("mini swatches, selection and label spacing",ThemeSwatches);Run("icon/detail aligned rendering",IconDetailRows);Run("unchanged single-line, icon-free and special rows",UnchangedRowContent);Run("geometry and hit targets",Geometry);Run("fresh low battery rendering",LowBattery);Run("high contrast system roles and rendered frames",HighContrast);Run("S1 surfaces, swatches, sync sizing and title feedback",Surfaces);Run("round volume knob states",VolumeKnobs);Run("ThemeStyle repaint cache",RepaintCache);Run("TrayGlyph percent clamping across render styles",TrayGlyphPercentClamping);Run("ControlCenterForm DPI, search theme, supporter save and null guards",ControlCenterFormHardening);Run("VisualDesign settings null guards and selection/knob bounds",VisualDesignHardening);Console.WriteLine(checks+" checks, "+failures+" failed groups; injected readers and TEMP settings only");return failures==0?0:1;}
        finally{SupporterBadgeVerifier.PublicKeyOverride=oldOverride;VisualDesign.HighContrastOverride=null;DeviceSettings.UseTransientConfiguration(previous);}
    }
}
