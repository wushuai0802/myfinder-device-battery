using System;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

// Fake hardware, transient settings and uniquely named events only.
static class UpdateAnchorTests {
    static int checks;
    const BindingFlags Private=BindingFlags.Instance|BindingFlags.NonPublic;
    static void Check(bool value,string name){if(!value)throw new Exception("FAIL "+name);checks++;}
    static object Field(object target,string name){return target.GetType().GetField(name,Private).GetValue(target);}
    [StructLayout(LayoutKind.Sequential)] struct NativeMessage {
        internal IntPtr Window;internal uint Id;internal IntPtr WParam,LParam;
        internal uint Time;internal Point Point;internal uint Private;
    }
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern bool PeekMessage(out NativeMessage message,IntPtr window,uint minimum,uint maximum,uint remove);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref NativeMessage message);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern IntPtr DispatchMessage(ref NativeMessage message);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window,uint message,IntPtr wParam,IntPtr lParam);
    sealed class PostedAction:NativeWindow,IDisposable {
        readonly Action action;
        internal PostedAction(Action action){this.action=action;CreateHandle(new CreateParams {Parent=new IntPtr(-3)});}
        internal void Post(){if(!PostMessage(Handle,0x8001,IntPtr.Zero,IntPtr.Zero))throw new Exception("Cannot post fixture action");}
        protected override void WndProc(ref Message message){if(message.Msg==0x8001)action();else base.WndProc(ref message);}
        public void Dispose(){DestroyHandle();}
    }
    // DoEvents drains the whole queue: a forwarded launcher can open and then
    // legitimately close on focus loss before its caller observes completion.
    // Observe each dispatch boundary, leaving later dismissal messages queued.
    static void Pump(Func<bool> done,int timeout=10000,string name="asynchronous request completes"){
        var clock=Stopwatch.StartNew();
        while(!done()&&clock.ElapsedMilliseconds<timeout){
            NativeMessage message;
            if(PeekMessage(out message,IntPtr.Zero,0,0,1)){
                if(message.Id==0x12)throw new Exception("UI thread quit while waiting for "+name);
                TranslateMessage(ref message);DispatchMessage(ref message);
            }else Thread.Sleep(5);
        }
        Check(done(),name);
    }
    static void ArgumentsAndForwarding() {
        Check(PanelStartup.Parse(new[]{"--show"})==PanelOpenRequest.Launcher,"legacy show uses launcher placement");
        Check(PanelStartup.Parse(new[]{"--show-updated"})==PanelOpenRequest.Updated,"updated show uses tray placement");
        Check(PanelStartup.Parse(new string[0])==PanelOpenRequest.None,"ordinary startup stays quiet");
        Check(PanelStartup.Parse(new[]{"--show-updated","extra"})==PanelOpenRequest.None,"extra arguments do not open a panel");
        Check(PanelStartup.Parse(new[]{"--show","--takeover"})==PanelOpenRequest.Launcher&&PanelStartup.HasTakeover(new[]{"--show","--takeover"}),"show with takeover parses cleanly");
        Check(PanelStartup.Parse(new[]{"--show-updated","--takeover"})==PanelOpenRequest.Updated&&PanelStartup.HasTakeover(new[]{"--show-updated","--takeover"}),"show-updated with takeover parses cleanly");
        Check(PanelStartup.Parse(new[]{"--takeover"})==PanelOpenRequest.None&&PanelStartup.HasTakeover(new[]{"--takeover"}),"takeover alone stays quiet unless taking over");
        Check(!PanelStartup.HasTakeover(new[]{"--show-updated","--takeover","extra"}),"unrecognized extra arg suppresses takeover flag as well");
        Check(PanelStartup.Parse(new[]{"--show","--show-updated"})==PanelOpenRequest.None,"conflicting panel flags rejected");
        string name="Local\\UpdateAnchorTests-"+Guid.NewGuid().ToString("N");int launcher=0,updated=0;
        using(var legacy=new ShowPanelSignal(name))using(var newer=new ShowPanelSignal(name+"-updated"))
        using(var legacySender=new ShowPanelSignal(name))using(var updatedSender=new ShowPanelSignal(name+"-updated")) {
            legacy.Listen(delegate{Interlocked.Increment(ref launcher);});newer.Listen(delegate{Interlocked.Increment(ref updated);});
            PanelStartup.Forward(PanelStartup.Parse(new[]{"--show"}),legacySender,updatedSender);
            Pump(delegate{return Volatile.Read(ref launcher)==1;});Check(updated==0,"legacy forwarding never signals updated mode");
            PanelStartup.Forward(PanelStartup.Parse(new[]{"--show-updated"}),legacySender,updatedSender);
            Pump(delegate{return Volatile.Read(ref updated)==1;});Check(launcher==1,"updated forwarding never signals launcher mode");
            PanelStartup.Forward(PanelOpenRequest.None,legacySender,updatedSender);
            Check(launcher==1&&updated==1,"quiet startup has no show forwarding");
        }
    }
    static void Positions() {
        var mdf=TrayPanelPlacement.Fallback(new Rectangle(0,0,2560,1440),new Rectangle(0,24,2560,1392),TaskbarEdge.Bottom);
        Check(mdf.Point==new Point(2559,24)&&mdf.Edge==TaskbarEdge.Top,"auto-hidden bottom taskbar with MDF uses the upper-right work area");
        var area=new Rectangle(0,0,1600,900);var size=new Size(260,300);
        var anchors=new[]{new Point(900,920),new Point(900,-20),new Point(-20,600),new Point(1620,600)};
        var edges=new[]{TaskbarEdge.Bottom,TaskbarEdge.Top,TaskbarEdge.Left,TaskbarEdge.Right};
        var expected=new[]{new Point(770,600),new Point(770,0),new Point(0,300),new Point(1340,300)};
        var fallbackExpected=new[]{new Point(1340,591),new Point(1340,8),new Point(8,599),new Point(1331,599)};
        for(int i=0;i<edges.Length;i++) {
            var icon=new Rectangle(anchors[i].X-10,anchors[i].Y-10,20,20);
            var resolved=TrayPanelPlacement.Anchor(icon,area,edges[i]);
            Check(resolved.Point==anchors[i],"icon center anchors "+edges[i]);
            var location=TrayPanelPlacement.Position(resolved.Point,area,size,edges[i]);
            Check(location==expected[i]&&area.Contains(new Rectangle(location,size)),"icon placement stays close and inside "+edges[i]);
            var fallback=TrayPanelPlacement.Anchor(null,area,edges[i]);
            location=TrayPanelPlacement.Position(fallback.Point,area,size,edges[i]);
            Check(location==fallbackExpected[i]&&area.Contains(new Rectangle(location,size)),"notification corner fallback "+edges[i]);
            var offset=new Point(-1920,-1080);var second=new Rectangle(offset,area.Size);
            icon.Offset(offset);var secondary=TrayPanelPlacement.Anchor(icon,second,edges[i]);
            location=TrayPanelPlacement.Position(secondary.Point,second,size,edges[i]);
            Check(location==new Point(expected[i].X+offset.X,expected[i].Y+offset.Y)&&second.Contains(new Rectangle(location,size)),"negative-coordinate monitor "+edges[i]);
            Check(TrayPanelPlacement.Position(secondary.Point,second,second.Size,edges[i])==second.Location,"exact-fit panel stays inside "+edges[i]);
            foreach(var extreme in new[]{new Point(-5000,-5000),new Point(5000,5000)})
                Check(area.Contains(new Rectangle(TrayPanelPlacement.Position(extreme,area,size,edges[i]),size)),"outlying anchor clamped "+edges[i]);
        }
        var primary=new Rectangle(0,0,1920,1040);var secondaryArea=new Rectangle(-1920,40,1920,1040);
        var iconRect=new Rectangle(-120,8,20,24);Point selected=Point.Empty;
        var monitor=TrayPanelPlacement.ForIcon(iconRect,TaskbarEdge.Top,delegate(Point point){selected=point;return point.X<0?secondaryArea:primary;});
        Check(selected==new Point(-110,20)&&monitor.WorkArea==secondaryArea,"monitor selected from the icon, not cursor or primary screen");
    }
    static void AnchorPriority(){
        var screen=new Rectangle(0,0,2560,1440);var area=new Rectangle(0,24,2560,1392);
        var taskbar=new Rectangle(0,1392,2560,48);var icon=new Rectangle(2480,1400,24,24);var click=new Point(2100,12);
        var screens=new[]{screen,new Rectangle(-1920,0,1920,1080)};var areas=new[]{area,new Rectangle(-1920,0,1920,1040)};
        var chosen=TrayPanelPlacement.FindAnchor(click,screen,icon,true,screens,areas,taskbar,TaskbarEdge.Bottom);
        Check(chosen.HasValue&&chosen.Value.Point==click&&chosen.Value.WorkArea==new Rectangle(0,24,2560,1368)&&chosen.Value.Edge==TaskbarEdge.Top,"MDF click wins over the hidden bottom tray while reserving its overlap");
        var location=TrayPanelPlacement.Position(chosen.Value.Point,area,new Size(260,300),chosen.Value.Edge);
        Check(location==new Point(1970,24),"MDF remembered click opens below the top icon");
        Check(TrayPanelPlacement.FindAnchor(click,screen,icon,false,screens,areas,taskbar,TaskbarEdge.Bottom).Value.Point==click,"remembered click also wins over a visible shell icon");
        Check(!TrayPanelPlacement.FindAnchor(null,null,icon,true,screens,areas,taskbar,TaskbarEdge.Bottom).HasValue,"auto-hidden taskbar rectangle is ignored without a last click");
        var stale=new Rectangle(0,0,2560,1600);
        Check(!TrayPanelPlacement.FindAnchor(click,stale,icon,true,screens,areas,taskbar,TaskbarEdge.Bottom).HasValue,"screen bounds must match exactly");
        Check(!TrayPanelPlacement.FindAnchor(new Point(3000,10),screen,null,false,screens,areas,null,TaskbarEdge.Bottom).HasValue,"saved point outside its screen is ignored");
        chosen=TrayPanelPlacement.FindAnchor(click,stale,icon,false,screens,areas,taskbar,TaskbarEdge.Bottom);
        Check(chosen.HasValue&&chosen.Value.Point==new Point(2492,1412)&&chosen.Value.Edge==TaskbarEdge.Bottom,"valid visible shell icon follows stale remembered screen");
        foreach(var hidden in new[]{new Rectangle(2570,1400,24,24),new Rectangle(2550,1400,24,24),Rectangle.Empty})
            Check(!TrayPanelPlacement.FindAnchor(null,null,hidden,false,screens,areas,taskbar,TaskbarEdge.Bottom).HasValue,"shell icon must be fully inside a current screen");
        chosen=TrayPanelPlacement.FindAnchor(new Point(-100,20),screens[1],icon,true,screens,areas,taskbar,TaskbarEdge.Bottom);
        Check(chosen.Value.WorkArea==areas[1]&&chosen.Value.Edge==TaskbarEdge.Top,"remembered click selects its negative-coordinate monitor");
        chosen=TrayPanelPlacement.FindAnchor(null,null,new Rectangle(-150,2,20,20),false,screens,areas,taskbar,TaskbarEdge.Bottom);
        Check(chosen.Value.WorkArea==areas[1]&&chosen.Value.Edge==TaskbarEdge.Top,"secondary shell icon uses its own screen edge");
        foreach(TaskbarEdge edge in Enum.GetValues(typeof(TaskbarEdge))){
            var fallback=TrayPanelPlacement.Fallback(screens[1],areas[1],edge);
            Check(fallback.Edge==edge&&fallback.Point==TrayPanelPlacement.Anchor(null,areas[1],edge).Point,"no top reservation preserves taskbar corner: "+edge);
        }
    }
    static void AutoHiddenTaskbarAreas(){
        var screen=new Rectangle(0,0,1600,900);
        var edges=new[]{TaskbarEdge.Left,TaskbarEdge.Top,TaskbarEdge.Right,TaskbarEdge.Bottom};
        var bars=new[]{new Rectangle(0,0,60,900),new Rectangle(0,0,1600,60),new Rectangle(1540,0,60,900),new Rectangle(0,840,1600,60)};
        var expected=new[]{new Rectangle(60,0,1540,900),new Rectangle(0,60,1600,840),new Rectangle(0,0,1540,900),new Rectangle(0,0,1600,840)};
        var partial=new[]{new Rectangle(2,0,1598,900),new Rectangle(0,2,1600,898),new Rectangle(0,0,1598,900),new Rectangle(0,0,1600,898)};
        var screens=new[]{screen,new Rectangle(-1600,0,1600,900),new Rectangle(0,-900,1600,900)};
        for(int i=0;i<edges.Length;i++){
            var edge=edges[i];var bar=bars[i];
            var reserved=TrayPanelPlacement.Reserved(screen,screen,bar,edge,true);
            Check(reserved==expected[i],"reserve full auto-hidden taskbar thickness: "+edge);
            Check(TrayPanelPlacement.Reserved(screen,screen,bar,edge,false)==screen,"visible state never reserves an overlapping bar: "+edge);
            Check(TrayPanelPlacement.Reserved(screen,reserved,bar,edge,false)==reserved,"visible taskbar is not deducted twice: "+edge);
            Check(TrayPanelPlacement.Reserved(screen,reserved,bar,edge,true)==reserved,"reservation is idempotent: "+edge);
            Check(TrayPanelPlacement.Reserved(screen,partial[i],bar,edge,true)==reserved,"only remaining overlap is deducted: "+edge);
            var floating=bar;floating.Inflate(-1,-1);
            Check(TrayPanelPlacement.Reserved(screen,screen,floating,edge,true)==screen,"floating appbar is ignored: "+edge);
            var inset=bar;inset.Offset(edge==TaskbarEdge.Left?10:edge==TaskbarEdge.Right?-10:0,edge==TaskbarEdge.Top?10:edge==TaskbarEdge.Bottom?-10:0);
            Check(TrayPanelPlacement.Reserved(screen,screen,inset,edge,true)==screen,"full-span bar away from screen edge is ignored: "+edge);
            var shortBar=bar;if(edge==TaskbarEdge.Left||edge==TaskbarEdge.Right)shortBar.Height--;else shortBar.Width--;
            Check(TrayPanelPlacement.Reserved(screen,screen,shortBar,edge,true)==screen,"partial-edge bar is ignored: "+edge);
            for(int monitor=1;monitor<screens.Length;monitor++)
                Check(TrayPanelPlacement.Reserved(screens[monitor],screens[monitor],bar,edge,true)==screens[monitor],"other monitor is unaffected: "+edge+"/"+monitor);
            var shiftedBar=bar;shiftedBar.Offset(-1600,0);var shiftedArea=reserved;shiftedArea.Offset(-1600,0);
            Check(TrayPanelPlacement.Reserved(screens[1],screens[1],shiftedBar,edge,true)==shiftedArea,"taskbar on negative-coordinate monitor: "+edge);
            var click=new Point(bar.Left+bar.Width/2,bar.Top+bar.Height/2);
            var remembered=TrayPanelPlacement.FindAnchor(click,screen,null,true,screens,screens,bar,edge).Value;
            Check(remembered.Point==click&&remembered.WorkArea==reserved&&remembered.Edge==edge,"saved tray click reserves work area: "+edge);
            var icon=new Rectangle(click.X-1,click.Y-1,2,2);
            var visible=TrayPanelPlacement.FindAnchor(null,null,icon,false,new[]{screen},new[]{reserved},bar,edge).Value;
            Check(visible.WorkArea==reserved&&visible.Edge==edge,"shell icon keeps already-reserved visible work area: "+edge);
            var fallback=TrayPanelPlacement.Fallback(screen,screen,edge,bar,true);
            Check(fallback.WorkArea==reserved&&fallback.Edge==edge,"missing icon fallback reserves work area: "+edge);
            foreach(var anchor in new[]{remembered,fallback}){
                var size=new Size(260,300);var bounds=new Rectangle(TrayPanelPlacement.Position(anchor.Point,anchor.WorkArea,size,anchor.Edge),size);
                Check(reserved.Contains(bounds)&&!bar.IntersectsWith(bounds),"panel clears revealed taskbar: "+edge);
                Check(TrayPanelPlacement.Position(anchor.Point,anchor.WorkArea,reserved.Size,anchor.Edge)==reserved.Location,"maximum-size panel fits reserved area: "+edge);
            }
        }
        Check(TrayPanelPlacement.Reserved(screen,screen,null,TaskbarEdge.Bottom,true)==screen,"missing taskbar leaves area unchanged");
        Check(TrayPanelPlacement.Reserved(screen,screen,Rectangle.Empty,TaskbarEdge.Bottom,true)==screen,"empty taskbar leaves area unchanged");
        var mdfScreen=new Rectangle(0,0,2560,1440);var mdfArea=new Rectangle(0,24,2560,1416);var bottom=new Rectangle(0,1368,2560,72);
        var mdfExpected=new Rectangle(0,24,2560,1344);
        Check(TrayPanelPlacement.Reserved(mdfScreen,mdfArea,bottom,TaskbarEdge.Bottom,true)==mdfExpected,"MDF top reservation survives measured 72px bottom taskbar");
        var mdf=TrayPanelPlacement.Fallback(mdfScreen,mdfArea,TaskbarEdge.Bottom,bottom,true);
        Check(mdf.WorkArea==mdfExpected&&mdf.Point==new Point(2559,24)&&mdf.Edge==TaskbarEdge.Top,"MDF fallback keeps upper-right placement");
        var saved=TrayPanelPlacement.FindAnchor(new Point(2100,12),mdfScreen,null,true,new[]{mdfScreen},new[]{mdfArea},bottom,TaskbarEdge.Bottom).Value;
        Check(saved.WorkArea==mdfExpected&&saved.Edge==TaskbarEdge.Top&&saved.Point==new Point(2100,12),"MDF saved top icon keeps priority with bottom reservation");
    }
    static void ReservedPanelLimits(){
        DeviceSettings.UseTransientConfiguration(new AudioBindings {ReducedMotion=true,RememberReadings=false});
        using(var owner=new TrayContext(false,delegate(bool battery){return new MouseSnapshot();},delegate(int stage){throw new Exception("unexpected hardware write");})){
            owner.NativeMousePresent=false;owner.GenericReady=true;owner.WirelessDevices=new WirelessDevice[30];
            for(int i=0;i<owner.WirelessDevices.Length;i++)owner.WirelessDevices[i]=new WirelessDevice {Id="fixture-"+i,Name="Fixture keyboard",Kind="keyboard"};
            using(var popup=new Details(owner))foreach(float scale in new[]{1f,1.5f,2f}){
                var screen=new Rectangle(0,0,1600,900);var bar=new Rectangle(0,828,1600,72);
                var placement=TrayPanelPlacement.Fallback(screen,screen,TaskbarEdge.Bottom,bar,true);
                typeof(Details).GetField("updatedAnchor",Private).SetValue(popup,placement);
                typeof(Details).GetField("anchor",Private).SetValue(popup,placement.Point);
                typeof(Details).GetField("dpiScale",Private).SetValue(popup,scale);
                typeof(Details).GetMethod("UpdateLayoutSize",Private).Invoke(popup,null);
                var layout=(WirelessLayout)typeof(Details).GetMethod("MainWireless",Private).Invoke(popup,null);
                Check(layout.Paged&&layout.Size.Height<=(int)(placement.WorkArea.Height/scale)-24,"wireless cards paginate within reserved height at "+scale);
                Check(popup.ClientSize==UiState.ScaleSize(layout.Size,scale),"footer is laid out rather than clipped by the size cap at "+scale);
                Check(placement.WorkArea.Contains(popup.Bounds)&&!bar.IntersectsWith(popup.Bounds),"panel fits above taskbar at "+scale);
                typeof(Details).GetMethod("ControlsForPage",Private).Invoke(popup,null);
                var navigation=(PopupNavigation)Field(popup,"navigation");
                Check(navigation.MaximumHeight==(int)(placement.WorkArea.Height/scale)-24,"menu size limit uses the same reserved area at "+scale);
            }
            owner.ExitThread();
        }
    }
    static void SettingsMenuPositions() {
        var screen = new Rectangle(0,0,1600,900);
        var size = new Size(260,300);
        var remembered = new TrayPanelAnchor(new Point(140,100), screen, TaskbarEdge.Left);
        var edges = new[]{TaskbarEdge.Left,TaskbarEdge.Top,TaskbarEdge.Right,TaskbarEdge.Bottom};
        var bars = new[]{
            new Rectangle(0,0,40,900), new Rectangle(0,0,1600,40),
            new Rectangle(1560,0,40,900), new Rectangle(0,860,1600,40)
        };
        var areas = new[]{
            new Rectangle(40,24,1560,876), new Rectangle(0,40,1600,860),
            new Rectangle(0,24,1560,876), new Rectangle(0,24,1600,836)
        };
        var expected = new[]{new Point(48,599),new Point(1340,48),new Point(1291,599),new Point(1340,551)};
        for (int i=0;i<edges.Length;i++) {
            var anchor = TrayPanelPlacement.SettingsFallback(screen,areas[i],bars[i],edges[i],false,remembered);
            var position = TrayPanelPlacement.Position(anchor.Point,anchor.WorkArea,size,anchor.Edge);
            Check(anchor.Edge==edges[i] && position==expected[i] && areas[i].Contains(new Rectangle(position,size)),
                "settings preserve the actual taskbar edge and fit its work area: "+edges[i]);
        }
        var fallback = TrayPanelPlacement.SettingsFallback(screen,screen,null,TaskbarEdge.Bottom,false,remembered);
        Check(fallback.Point==remembered.Point && fallback.Edge==remembered.Edge,"settings use the remembered panel position when taskbar is unknown");
    }
    static void PositionSettings(){
        string path=System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"tray-position-settings.json");
        var settings=new AudioBindings {Theme="dark",MouseAlias="保留名称"};
        DeviceSettings.SaveBindings(path,settings);
        Check(!System.IO.File.ReadAllText(path).Contains("LastTrayIconPosition")&&DeviceSettings.LoadBindings(path).LastTrayIconPosition==null,"old configuration omits the optional position and loads empty");
        settings.LastTrayIconPosition=TrayIconPosition.Capture(new Point(-100,12),new Rectangle(-1920,0,1920,1080));
        DeviceSettings.SaveBindings(path,settings);var restored=DeviceSettings.LoadBindings(path);
        Check(restored.LastTrayIconPosition.Point==new Point(-100,12)&&restored.LastTrayIconPosition.Bounds==new Rectangle(-1920,0,1920,1080),"last click and complete screen bounds survive config reload");
        var copy=restored.Clone();copy.LastTrayIconPosition.X=999;
        Check(restored.LastTrayIconPosition.X==-100&&copy.Theme=="dark"&&copy.MouseAlias=="保留名称","configuration clones isolate the position and preserve preferences");
    }
    static void Retries() {
        var anchor=TrayPanelPlacement.Anchor(null,new Rectangle(0,0,800,600),TaskbarEdge.Bottom);
        int probes=0,opens=0,fallbacks=0;
        using(var request=new UpdatedPanelRequest(delegate{probes++;return probes<3?(TrayPanelAnchor?)null:anchor;},delegate{fallbacks++;return anchor;},delegate{opens++;})) {
            request.Start();request.Start();Pump(delegate{return opens==1;});
            Check(probes==3&&fallbacks==0,"startup retries missing icon and coalesces duplicate requests");
        }
        probes=opens=fallbacks=0;var clock=Stopwatch.StartNew();
        using(var request=new UpdatedPanelRequest(delegate{probes++;return null;},delegate{fallbacks++;return anchor;},delegate{opens++;})) {
            request.Start();Pump(delegate{return opens==1;});
            Check(clock.ElapsedMilliseconds>=1900&&clock.ElapsedMilliseconds<2800&&probes<=23&&fallbacks==1,"missing icon falls back once after about two seconds");
        }
        opens=0;using(var request=new UpdatedPanelRequest(delegate{return null;},delegate{return anchor;},delegate{opens++;})){request.Start();}
        var until=Stopwatch.StartNew();while(until.ElapsedMilliseconds<150){Application.DoEvents();Thread.Sleep(5);}
        Check(opens==0,"disposal cancels a pending opening");
        Rectangle rect;Check(!TrayPanelPlacement.TryIconRect(null,out rect),"missing icon fails safely");
        using(var icon=new NotifyIcon()) {
            IntPtr handle;uint id;Check(!TrayPanelPlacement.TryIconIdentity(icon,out handle,out id),"not-yet-created NotifyIcon handle fails safely");
            // Create only this fixture's hidden callback window; never register a
            // tray icon with Explorer or touch the installed application.
            var window=(NativeWindow)typeof(NotifyIcon).GetField("window",Private).GetValue(icon);window.CreateHandle(new CreateParams());
            Check(TrayPanelPlacement.TryIconIdentity(icon,out handle,out id)&&handle==window.Handle&&id==unchecked((uint)(int)typeof(NotifyIcon).GetField("id",Private).GetValue(icon)),"Framework reflection obtains this NotifyIcon's window and ID");
            Check(!TrayPanelPlacement.TryIconRect(icon,out rect),"unregistered icon rectangle fails safely");
        }
    }
    static void OpeningThenDeactivation() {
        DeviceSettings.UseTransientConfiguration(new AudioBindings {ReducedMotion=true,RememberReadings=false});
        using(var owner=new TrayContext(false,delegate(bool battery){return new MouseSnapshot();},delegate(int stage){throw new Exception("unexpected hardware write");},null,null,leftButtonReader:delegate{return false;})){
            Details popup=null;PostedAction action=null;
            using(action=new PostedAction(delegate{
                if(popup==null){
                    owner.OpenUpdatedPanel(TrayPanelPlacement.Anchor(null,Screen.PrimaryScreen.WorkingArea,TaskbarEdge.Bottom));
                    popup=(Details)Field(owner,"details");
                    // Queue a focus loss after the opening guard is released, as
                    // another application can do while DoEvents drains messages.
                    popup.BeginInvoke((MethodInvoker)delegate{action.Post();});
                }else typeof(Form).GetMethod("OnDeactivate",Private).Invoke(popup,new object[]{EventArgs.Empty});
            })){
                action.Post();
                Pump(delegate{return popup!=null&&!popup.IsDisposed;},name:"opening is observed before queued focus loss");
                Check(popup.Visible,"completed opening is visible even with a dismissal queued");
                Pump(delegate{return popup.IsDisposed;},name:"later focus loss still dismisses the popup");
            }
            owner.ExitThread();
        }
    }
    static void PopupRouting() {
        DeviceSettings.UseTransientConfiguration(new AudioBindings {ReducedMotion=true,RememberReadings=false,Theme="light"});
        int saves=0,reads=0;var fixedPoint=new Point(Screen.PrimaryScreen.Bounds.Left+150,Screen.PrimaryScreen.Bounds.Top+12);
        using(var owner=new TrayContext(false,delegate(bool battery){return new MouseSnapshot();},delegate(int stage){throw new Exception("unexpected hardware write");},null,null,configurationWriter:delegate(AudioBindings settings){saves++;DeviceSettings.UseTransientConfiguration(settings);})) {
            owner.CursorPosition=delegate{reads++;return fixedPoint;};
            var screen=Screen.PrimaryScreen.WorkingArea;
            var anchor=TrayPanelPlacement.Anchor(null,screen,TaskbarEdge.Bottom);
            string name="Local\\UpdateAnchorPopup-"+Guid.NewGuid().ToString("N");
            using(var launcher=new ShowPanelSignal(name))using(var updated=new ShowPanelSignal(name+"-updated")) {
            owner.ListenForShowRequest(launcher);owner.ListenForShowRequest(updated,true);
            PanelStartup.Forward(PanelOpenRequest.Updated,launcher,updated);
            Pump(delegate{return Field(owner,"details")!=null;},name:"forwarded updated request completes");var popup=(Details)Field(owner,"details");
            var placement=(TrayPanelAnchor)Field(popup,"updatedAnchor");
            Check(popup.Visible&&placement.WorkArea.Contains(popup.Bounds),"forwarded updated request opens inside tray fallback work area");
            var feedback=(PanelFeedback)typeof(Details).GetMethod("Feedback",Private).Invoke(popup,null);
            Check(feedback.UpdatedNotice=="已更新到 "+AppRuntime.Version,"updated version is supplied to the main-panel renderer");
            using(var bitmap=new Bitmap(popup.ClientSize.Width,popup.ClientSize.Height))using(var graphics=Graphics.FromImage(bitmap)) {
                graphics.Clear(Color.White);typeof(Details).GetMethod("PaintContent",Private).Invoke(popup,new object[]{graphics});
                bitmap.Save(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"update-panel.png"));
            }
            var noticeTimer=(System.Windows.Forms.Timer)Field(popup,"updatedNoticeTimer");
            typeof(System.Windows.Forms.Timer).GetMethod("OnTick",Private).Invoke(noticeTimer,new object[]{EventArgs.Empty});
            Check(String.IsNullOrEmpty(((PanelFeedback)typeof(Details).GetMethod("Feedback",Private).Invoke(popup,null)).UpdatedNotice)&&!noticeTimer.Enabled,"version notice expires without repeating");
            owner.OpenUpdatedPanel(anchor);
            feedback=(PanelFeedback)typeof(Details).GetMethod("Feedback",Private).Invoke(popup,null);
            Check(String.IsNullOrEmpty(feedback.UpdatedNotice),"repeated updated requests do not repeat the notice");
            popup.Close();
            PanelStartup.Forward(PanelOpenRequest.Launcher,launcher,updated);
            Pump(delegate{var current=(Details)Field(owner,"details");return current!=null&&current!=popup&&!current.IsDisposed;},name:"forwarded launcher request creates a live replacement");popup=(Details)Field(owner,"details");
            var cursorScreen=TrayPanelPlacement.WorkingArea(Screen.FromPoint(fixedPoint));
            Check((Point)Field(popup,"anchor")==new Point(cursorScreen.Right-24,cursorScreen.Top+16),"launcher keeps its existing upper-right anchor");
            Check(saves==0,"updated and legacy launcher paths do not record an icon click");
            popup.Close();owner.ShowSettings();popup=(Details)Field(owner,"details");
            Check(Field(popup,"updatedAnchor") is TrayPanelAnchor,"tray settings use tray placement instead of the launcher anchor");
            popup.Close();reads=0;owner.HandleTrayMouseUp(MouseButtons.Left);popup=(Details)Field(owner,"details");
            Check((Point)Field(popup,"anchor")==fixedPoint&&reads==1,"tray click samples the injected cursor once and keeps that anchor");
            var stored=DeviceSettings.Current.LastTrayIconPosition;
            Check(saves==1&&stored.Point==fixedPoint&&stored.Bounds==Screen.FromPoint(fixedPoint).Bounds,"up-only MDF click saves the point and screen bounds");
            owner.HandleTrayMouseUp(MouseButtons.Right);Check(saves==1,"right click does not overwrite the last opening");
            popup.Close();fixedPoint.Offset(50,0);owner.HandleTrayMouseDown(MouseButtons.Left);owner.HandleTrayMouseUp(MouseButtons.Left);popup=(Details)Field(owner,"details");
            Check(saves==2&&DeviceSettings.Current.LastTrayIconPosition.Point==fixedPoint,"paired tray clicks update the saved position");
            owner.HandleTrayMouseDown(MouseButtons.Left);owner.HandleTrayMouseUp(MouseButtons.Left);Check(saves==2,"closing a panel does not record another opening");
            popup.Close();owner.RequestUpdatedPanel();popup=(Details)Field(owner,"details");
            Check(((TrayPanelAnchor)Field(popup,"updatedAnchor")).Point==fixedPoint&&saves==2,"updated request reads the saved click without rewriting it");
            popup.Close();
            var savedSettings=DeviceSettings.Current;
            try{
                typeof(DeviceSettings).GetMethod("UseDefaults",BindingFlags.Static|BindingFlags.NonPublic).Invoke(null,null);
                owner.HandleTrayMouseUp(MouseButtons.Left);popup=(Details)Field(owner,"details");
                Check(saves==2&&DeviceSettings.UsingDefaults,"tray click does not overwrite unreadable settings with defaults");
                popup.Close();
            }finally{DeviceSettings.UseTransientConfiguration(savedSettings);}
            }
            owner.ExitThread();
        }
    }
    static void TakeoverInstanceStateTests() {
        string dir=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"myfinder-instance-"+Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try {
            string exeA=System.IO.Path.Combine(dir,"old","AtkMouseBattery.exe");
            string exeB=System.IO.Path.Combine(dir,"new","AtkMouseBattery.exe");
            Check(RunningInstanceState.NeedsTakeover(null,exeB,"1.4.4"),"missing running-instance state allows takeover when flag requested");
            RunningInstanceState.Save(dir,12345,exeA+"\\..\\AtkMouseBattery.exe","1.4.3");
            var loaded=RunningInstanceState.TryLoad(dir);
            Check(loaded!=null&&loaded.Schema==1&&loaded.Pid==12345&&loaded.Version=="1.4.3","running instance state round-trips cleanly");
            Check(!RunningInstanceState.NeedsTakeover(loaded,exeA,"1.4.3"),"same canonical executable and version does not kill existing instance");
            Check(RunningInstanceState.NeedsTakeover(loaded,exeB,"1.4.3"),"different executable directory triggers takeover");
            Check(RunningInstanceState.NeedsTakeover(loaded,exeA,"1.4.4"),"different version triggers takeover");
            // WP-02: elastic takeover. Only temp/archive-preview copies and downgrades (or unparseable versions) are refused.
            Check(TakeoverGuard.Decide(loaded,exeB,"1.4.4",false)==TakeoverDecision.Allow,"WP-02: newer build in an ordinary extracted folder takes over");
            Check(TakeoverGuard.Decide(loaded,exeB,"1.4.3",false)==TakeoverDecision.Allow,"WP-02: same version from another extracted folder still switches over");
            Check(TakeoverGuard.Decide(loaded,exeA,"1.4.3",false)==TakeoverDecision.NotNeeded,"WP-02: same exe and version never kills itself");
            Check(TakeoverGuard.Decide(loaded,exeB,"1.4.2",false)==TakeoverDecision.Downgrade,"WP-02: older build never kills a newer running build");
            Check(TakeoverGuard.Decide(loaded,exeB,"1.4.3-beta.2",false)==TakeoverDecision.Downgrade,"WP-02: beta of the same release is older than the stable build");
            Check(TakeoverGuard.Decide(loaded,exeB,"unknown",false)==TakeoverDecision.UnknownVersion,"WP-02: unparseable new version refuses automatic takeover");
            Check(TakeoverGuard.Decide(null,exeB,"1.4.4",false)==TakeoverDecision.UnknownVersion,"WP-02: present-but-corrupt running-instance state refuses automatic takeover");
            Check(TakeoverGuard.Decide(null,exeB,"2.0.10",false,false)==TakeoverDecision.Allow,"WP-02: absent running-instance state (<2026-12-10 legacy build) allows valid non-transient upgrade takeover");
            Check(TakeoverGuard.Decide(null,exeB,"unknown",false,false)==TakeoverDecision.UnknownVersion,"WP-02: absent running-instance state still refuses unparseable new version");
            Check(TakeoverGuard.Decide(null,exeB,"2.0.10",true,false)==TakeoverDecision.TransientLocation,"WP-02: absent running-instance state still refuses transient copy");
            Check(TakeoverGuard.Decide(loaded,exeB,"9.9.9",true)==TakeoverDecision.TransientLocation,"WP-02: temp/archive-preview copy never takes over, even if newer");
            string temp=@"C:\Users\u\AppData\Local\Temp";
            Check(TransientLocation.IsTransient(temp+@"\7zO1A2B3C4D\outputs\AtkMouseBattery.exe",temp),"WP-02: 7-Zip preview under %TEMP% is transient");
            Check(TransientLocation.IsTransient(@"E:\Scratch\Temp\Rar$EXa1234.5678\outputs\AtkMouseBattery.exe",temp),"WP-02: WinRAR preview folder is transient even outside %TEMP%");
            Check(TransientLocation.IsTransient(@"E:\Scratch\Temp\wz9f3a\AtkMouseBattery.exe",temp),"WP-02: WinZip preview folder is transient");
            Check(TransientLocation.IsTransient(@"C:\Users\u\AppData\Local\Microsoft\Windows\INetCache\IE\X\AtkMouseBattery.exe",temp),"WP-02: INetCache copy is transient");
            Check(!TransientLocation.IsTransient(@"C:\Users\u\Downloads\MyFinder-2.0.9\outputs\AtkMouseBattery.exe",temp),"WP-02: extracted Downloads folder is NOT transient");
            Check(!TransientLocation.IsTransient(@"D:\Tools\MyFinder\outputs\AtkMouseBattery.exe",temp),"WP-02: ordinary extracted folder is NOT transient");
            Check(!TransientLocation.IsTransient(@"D:\Temp\7zip-tools\MyFinder\AtkMouseBattery.exe",temp),"WP-02: user folder named Temp\\7zip-tools is NOT an archive preview");
            Check(!TransientLocation.IsTransient(@"C:\Users\u\AppData\Local\Templates\AtkMouseBattery.exe",temp),"WP-02: Temp prefix match respects folder boundaries");
            RunningInstanceState.TryDelete(dir,99999);
            Check(RunningInstanceState.TryLoad(dir)!=null,"mismatched PID cannot delete another instance state");
            RunningInstanceState.TryDelete(dir,12345);
            Check(RunningInstanceState.TryLoad(dir)==null,"matching PID deletes running-instance.json cleanly");
        } finally {
            if(System.IO.Directory.Exists(dir))System.IO.Directory.Delete(dir,true);
        }
    }
    static void NullAndReentrantDisposeGuards() {
        Check(PanelStartup.Parse(null)==PanelOpenRequest.None,"PanelStartup.Parse tolerates null args");
        PanelStartup.Forward(PanelOpenRequest.Launcher,null,null);
        PanelStartup.Forward(PanelOpenRequest.Updated,null,null);
        bool badScreens=false;try{TrayPanelPlacement.FindAnchor(null,null,null,false,null,new Rectangle[0],null,TaskbarEdge.Bottom);}catch(ArgumentException){badScreens=true;}
        Check(badScreens,"FindAnchor rejects null screens array cleanly");
        bool badWorkingArea=false;try{TrayPanelPlacement.ForIcon(new Rectangle(0,0,16,16),TaskbarEdge.Bottom,null);}catch(ArgumentNullException){badWorkingArea=true;}
        Check(badWorkingArea,"ForIcon rejects null workingArea delegate");
        bool badCtor=false;try{using(new UpdatedPanelRequest(null,delegate{return default(TrayPanelAnchor);},delegate{})){}}catch(ArgumentNullException){badCtor=true;}
        Check(badCtor,"UpdatedPanelRequest rejects null callbacks");
        var anchor=TrayPanelPlacement.Anchor(null,new Rectangle(0,0,800,600),TaskbarEdge.Bottom);
        UpdatedPanelRequest selfDisposing=null;
        int opened=0;
        selfDisposing=new UpdatedPanelRequest(delegate{return anchor;},delegate{return anchor;},delegate{opened++;selfDisposing.Dispose();});
        selfDisposing.Start();
        selfDisposing.Dispose();
        selfDisposing.Start();
        Check(opened==1,"UpdatedPanelRequest survives reentrant Dispose inside synchronous open callback and stays idempotent");
        Check(TrayPanelPlacement.WorkingArea(null)==Rectangle.Empty,"WorkingArea returns Rectangle.Empty for null screen");
        var extremeScreen=new Rectangle(Int32.MinValue+100,-100,200,200);
        var extremeAnchor=TrayPanelPlacement.FindAnchor(new Point(Int32.MinValue+150,0),extremeScreen,null,false,new[]{extremeScreen},new[]{extremeScreen},null,TaskbarEdge.Bottom);
        Check(extremeAnchor.HasValue,"NearestEdge handles extreme screen coordinates without integer overflow");
    }
    static void ManifestV2HardeningTests() {
        using(var rsa=new System.Security.Cryptography.RSACryptoServiceProvider(2048)) {
            rsa.PersistKeyInCsp=false;
            string pubXml=rsa.ToXmlString(false);
            byte[] badSig=new byte[256];

            // 1. Signature verification must run BEFORE JSON deserialization (malformed/deeply-nested JSON fails with signature error, not SerializationException).
            byte[] malformed=System.Text.Encoding.UTF8.GetBytes("{not-valid-json");
            string sigErr=null;
            try{UpdateManifestV2Validator.VerifyAndParse(malformed,badSig,0,pubXml,DateTime.UtcNow);}
            catch(System.IO.InvalidDataException ex){sigErr=ex.Message;}
            Check(sigErr!=null&&sigErr.IndexOf("signature",StringComparison.OrdinalIgnoreCase)>=0,"malformed manifest with bad signature fails at signature verification before JSON deserialization");

            byte[] deepNest=System.Text.Encoding.UTF8.GetBytes(new string('[',2000)+new string(']',2000));
            string deepErr=null;
            try{UpdateManifestV2Validator.VerifyAndParse(deepNest,badSig,0,pubXml,DateTime.UtcNow);}
            catch(System.IO.InvalidDataException ex){deepErr=ex.Message;}
            Check(deepErr!=null&&deepErr.IndexOf("signature",StringComparison.OrdinalIgnoreCase)>=0,"deeply nested payload with bad signature fails at signature verification before JSON deserialization");

            // 2. Top-level key_id scanner rejects unknown key_id before parse, while ignoring nested "key_id" inside strings/subobjects.
            byte[] unknownKeyBytes=System.Text.Encoding.UTF8.GetBytes("{\"schema\":2,\"key_id\":\"rogue-key\",\"app_id\":\"myfinder-device-battery\"}");
            string keyErr=null;
            try{UpdateManifestV2Validator.VerifyAndParse(unknownKeyBytes,badSig,0,null,DateTime.UtcNow);}
            catch(System.IO.InvalidDataException ex){keyErr=ex.Message;}
            Check(keyErr!=null&&keyErr.IndexOf("signing key",StringComparison.OrdinalIgnoreCase)>=0,"unknown top-level key_id rejected before parsing");

            byte[] nestedKeyBytes=System.Text.Encoding.UTF8.GetBytes("{\"notice\":\"contains \\\"key_id\\\": \\\"rogue\\\"\",\"nested\":{\"key_id\":\"rogue\"}}");
            string nestedErr=null;
            try{UpdateManifestV2Validator.VerifyAndParse(nestedKeyBytes,badSig,0,null,DateTime.UtcNow);}
            catch(System.IO.InvalidDataException ex){nestedErr=ex.Message;}
            Check(nestedErr!=null&&nestedErr.IndexOf("signature",StringComparison.OrdinalIgnoreCase)>=0,"nested key_id text does not hijack top-level key resolution");

            // 3. Mirror URL hardening: whitespace, backslash, single/double percent-encoded traversal rejected.
            string[] badUrls=new[]{
                " https://pan.quark.cn/s/abc123",
                "https://pan.quark.cn/s/abc123 ",
                "https://pan.quark.cn/s/abc\r\n123",
                "https://pan.quark.cn/s/%2e%2e/admin",
                "https://pan.quark.cn/s/%252e%252e/admin",
                "https://pan.quark.cn/s/foo\\bar"
            };
            for(int i=0;i<badUrls.Length;i++) {
                bool rejected=false;
                try{
                    UpdateManifestV2Validator.ValidateMirrorEntries(new[]{
                        new UpdateMirrorEntry{Id="quark",Label="Quark",Url=badUrls[i]}
                    },true);
                }catch(System.IO.InvalidDataException){rejected=true;}
                Check(rejected,"unsafe mirror URL rejected: "+i);
            }

            // 4. Surrogate-safe truncation, Bidi/line-separator stripping, and trimmed truncated notice.
            string longLabel=new string('A',39)+"\uD83D\uDE80"+"\u202Etail";
            var mirrors=UpdateManifestV2Validator.ToCloudMirrors(new[]{
                new UpdateMirrorEntry{Id="quark",Label=longLabel,Url="https://pan.quark.cn/s/abc123"}
            });
            Check(mirrors.Length==1&&mirrors[0].Name==new string('A',39),"mirror label truncation preserves surrogate boundary without dangling high surrogate");
            Check(mirrors[0].Url=="https://pan.quark.cn/s/abc123","canonical mirror URI preserved");

            string trickyNotice=new string('x',UpdateManifestV2Validator.MaxNoticeLength-1)+"\uD83D\uDE80\u202E\u2066\u200F\u2028tail";
            string trickyHighlight="Fix \u202E\u2066\u200E\u061C\u2028"+new string('b',UpdateManifestV2Validator.MaxHighlightLength);
            DateTime now=new DateTime(2026,12,11,0,0,0,DateTimeKind.Utc);
            string json="{"
                +"\"schema\":2,\"app_id\":\"myfinder-device-battery\",\"key_id\":\"primary\",\"seq\":10,"
                +"\"published_at_utc\":\"2026-12-10T00:00:00Z\",\"expires_at_utc\":\"2027-01-10T00:00:00Z\","
                +"\"notice\":\""+trickyNotice.Replace("\\","\\\\").Replace("\"","\\\"")+"\","
                +"\"mirrors\":[{\"id\":\"quark\",\"label\":\"Quark \u202E\u200FCloud\",\"url\":\"https://pan.quark.cn/s/abc123\"}],"
                +"\"channels\":{\"stable\":{\"version\":\"1.4.4\",\"highlights\":[\""+trickyHighlight+"\"]}}"
                +"}";
            byte[] signedBytes=System.Text.Encoding.UTF8.GetBytes(json);
            byte[] validSig=rsa.SignData(signedBytes,System.Security.Cryptography.CryptoConfig.MapNameToOID("SHA256"));
            var verified=UpdateManifestV2Validator.VerifyAndParse(signedBytes,validSig,10,pubXml,now);
            var releases=UpdateManifestV2Validator.ToReleases(verified);
            Check(releases.Length==1,"signed manifest verifies and converts cleanly");
            Check(releases[0].CloudMirrors[0].Name.IndexOf('\u202E')<0&&releases[0].CloudMirrors[0].Name.IndexOf('\u200F')<0,"mirror label strips bidi characters");
            Check(releases[0].CloudNotice.Length==UpdateManifestV2Validator.MaxNoticeLength-1&&!Char.IsSurrogate(releases[0].CloudNotice[releases[0].CloudNotice.Length-1]),"notice truncation strips bidi and never leaves dangling high surrogate");
            Check(releases[0].Highlights.Length==1&&releases[0].Highlights[0].IndexOf('\u202E')<0&&releases[0].Highlights[0].IndexOf('\u2028')<0,"highlights strip bidi and Unicode line separator");
        }
    }
    static void SupporterConfettiGuards() {
        Check(SupporterConfettiOverlay.SafeScale(float.NaN)==1f
            &&SupporterConfettiOverlay.SafeScale(float.PositiveInfinity)==1f
            &&SupporterConfettiOverlay.SafeScale(float.NegativeInfinity)==1f
            &&SupporterConfettiOverlay.SafeScale(0f)==1f
            &&SupporterConfettiOverlay.SafeScale(10f)==4f
            &&Math.Abs(SupporterConfettiOverlay.SafeScale(1.75f)-1.75f)<0.001f,
            "SupporterConfettiOverlay.SafeScale sanitizes non-finite values and clamps to [1,4]");

        SupporterConfettiOverlay.ResetTestTelemetry();
        bool prevSuppress=SupporterConfettiOverlay.SuppressAnimationForTests;
        bool? prevHc=VisualDesign.HighContrastOverride;
        var prevDpi=DialogDpi.DeviceDpiReader;
        var activeField=typeof(SupporterConfettiOverlay).GetField("activeOverlay",BindingFlags.Static|BindingFlags.NonPublic);
        try {
            SupporterConfettiOverlay.SuppressAnimationForTests=false;
            VisualDesign.HighContrastOverride=false;
            DeviceSettings.UseTransientConfiguration(new AudioBindings {ReducedMotion=false});

            // Null or handle-less owner fails safely without setting activeOverlay.
            Check(!SupporterConfettiOverlay.LaunchFromControl(null,null,SupporterConfettiStyle.Coffee),"null owner returns false cleanly");
            using(var uncreated=new Form()) {
                Check(!SupporterConfettiOverlay.LaunchFromControl(uncreated,null,SupporterConfettiStyle.Coffee),"uncreated handle owner returns false cleanly");
            }

            // Failed DPI reader inside try block leaves activeOverlay null and cleans up without leaking.
            using(var owner=new Form {ShowInTaskbar=false,Opacity=0,FormBorderStyle=FormBorderStyle.None,StartPosition=FormStartPosition.Manual,Bounds=new Rectangle(40,40,120,80)}) {
                owner.Show();Application.DoEvents();
                DialogDpi.DeviceDpiReader=delegate {throw new InvalidOperationException("simulated dpi error");};
                Check(!SupporterConfettiOverlay.LaunchFromControl(owner,null,SupporterConfettiStyle.Founder),"LaunchFromControl catches startup errors and returns false");
                Check(activeField.GetValue(null)==null,"failed LaunchFromControl leaves activeOverlay null");

                // Normal launch under valid DPI cleans up activeOverlay cleanly when owner closes.
                DialogDpi.DeviceDpiReader=delegate {return 144;};
                bool launched=SupporterConfettiOverlay.LaunchFromControl(owner,null,SupporterConfettiStyle.Coffee);
                Check(launched==SystemInformation.IsMenuAnimationEnabled,"LaunchFromControl succeeds cleanly with valid owner and DPI");
                owner.Close();Application.DoEvents();
                Check(activeField.GetValue(null)==null,"closing owner shuts down and clears activeOverlay");
            }
        } finally {
            DialogDpi.DeviceDpiReader=prevDpi;
            VisualDesign.HighContrastOverride=prevHc;
            SupporterConfettiOverlay.SuppressAnimationForTests=prevSuppress;
            SupporterConfettiOverlay.ResetTestTelemetry();
            DeviceSettings.UseTransientConfiguration(new AudioBindings());
        }
    }
    [STAThread] static int Main() {
        try{Application.EnableVisualStyles();ArgumentsAndForwarding();TakeoverInstanceStateTests();Positions();AnchorPriority();AutoHiddenTaskbarAreas();ReservedPanelLimits();SettingsMenuPositions();PositionSettings();Retries();OpeningThenDeactivation();PopupRouting();NullAndReentrantDisposeGuards();ManifestV2HardeningTests();SupporterConfettiGuards();Console.WriteLine("PASS "+checks+" update anchor checks; shell visibility/overflow behavior still requires Explorer verification");return 0;}
        catch(Exception error){Console.Error.WriteLine(error);return 1;}
    }
}
