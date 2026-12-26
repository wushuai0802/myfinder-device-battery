using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    internal enum PanelOpenRequest {None,Launcher,Updated}
    internal static class PanelStartup {
        internal const string UpdatedSignalName="Local\\MyFinderDeviceBattery.ShowUpdatedPanel";
        static PanelOpenRequest TryParseArgs(string[] args,out bool takeover) {
            takeover=false;
            if(args==null||args.Length==0)return PanelOpenRequest.None;
            PanelOpenRequest request=PanelOpenRequest.None;
            for(int i=0;i<args.Length;i++){
                string arg=args[i];
                if(arg=="--show"){
                    if(request!=PanelOpenRequest.None){takeover=false;return PanelOpenRequest.None;}
                    request=PanelOpenRequest.Launcher;
                }else if(arg=="--show-updated"){
                    if(request!=PanelOpenRequest.None){takeover=false;return PanelOpenRequest.None;}
                    request=PanelOpenRequest.Updated;
                }else if(arg=="--takeover"){
                    if(takeover){takeover=false;return PanelOpenRequest.None;}
                    takeover=true;
                }else{
                    takeover=false;
                    return PanelOpenRequest.None;
                }
            }
            return request;
        }
        internal static PanelOpenRequest Parse(string[] args) {
            bool unused;
            return TryParseArgs(args,out unused);
        }
        internal static bool HasTakeover(string[] args) {
            bool takeover;
            TryParseArgs(args,out takeover);
            return takeover;
        }
        internal static void Forward(PanelOpenRequest request,ShowPanelSignal launcher,ShowPanelSignal updated) {
            if(request==PanelOpenRequest.Launcher&&launcher!=null)launcher.Request();
            else if(request==PanelOpenRequest.Updated&&updated!=null)updated.Request();
        }
    }
    [DataContract] internal sealed class RunningInstanceState {
        internal const string FileName="running-instance.json";
        [DataMember(Name="schema")] public int Schema {get;set;}
        [DataMember(Name="pid")] public int Pid {get;set;}
        [DataMember(Name="executablePath")] public string ExecutablePath {get;set;}
        [DataMember(Name="version")] public string Version {get;set;}
        [DataMember(Name="startedAtUtc")] public string StartedAtUtc {get;set;}
        internal static string PathFor(string dataDirectory){return Path.Combine(dataDirectory,FileName);}
        static string NormalizePath(string path){
            if(String.IsNullOrWhiteSpace(path))return "";
            try{return Path.GetFullPath(path.Trim()).TrimEnd('\\','/');}
            catch(Exception ex){SafeDiagnostic.Transition("startup","instance_path_normalize_failed:"+ex.GetType().Name);return "";}
        }
        internal static void Save(string dataDirectory,int pid,string executablePath,string version){
            if(String.IsNullOrWhiteSpace(dataDirectory)||pid<=0)return;
            try{
                string path=PathFor(dataDirectory);
                UpdatePaths.NoLinks(path);
                var payload=new RunningInstanceState {
                    Schema=1,
                    Pid=pid,
                    ExecutablePath=NormalizePath(executablePath),
                    Version=(version??"").Trim(),
                    StartedAtUtc=DateTime.UtcNow.ToString("o")
                };
                AtomicText.Write(path,UpdateJson.Text(payload));
            }catch(Exception ex){
                SafeDiagnostic.Transition("startup","instance_state_save_failed:"+ex.GetType().Name);
            }
        }
        internal static bool StateFileExists(string dataDirectory){
            if(String.IsNullOrWhiteSpace(dataDirectory))return false;
            try{return File.Exists(PathFor(dataDirectory));}
            catch(Exception){return true;}
        }
        internal static RunningInstanceState TryLoad(string dataDirectory){
            if(String.IsNullOrWhiteSpace(dataDirectory))return null;
            try{
                string path=PathFor(dataDirectory);
                if(!File.Exists(path))return null;
                var state=UpdateJson.ReadFile<RunningInstanceState>(path,16384);
                if(state==null||state.Schema!=1||state.Pid<=0)return null;
                return state;
            }catch(Exception ex){
                SafeDiagnostic.Transition("startup","instance_state_load_failed:"+ex.GetType().Name);
                return null;
            }
        }
        internal static void TryDelete(string dataDirectory,int pid){
            if(String.IsNullOrWhiteSpace(dataDirectory)||pid<=0)return;
            try{
                string path=PathFor(dataDirectory);
                if(!File.Exists(path))return;
                UpdatePaths.NoLinks(path);
                var current=TryLoad(dataDirectory);
                if(current==null||current.Pid==pid)File.Delete(path);
            }catch(Exception ex){
                SafeDiagnostic.Transition("startup","instance_state_delete_failed:"+ex.GetType().Name);
            }
        }
        internal static bool NeedsTakeover(RunningInstanceState running,string currentExecutablePath,string currentVersion){
            if(running==null)return true;
            string runningExe=NormalizePath(running.ExecutablePath);
            string currentExe=NormalizePath(currentExecutablePath);
            if(String.IsNullOrEmpty(runningExe)||String.IsNullOrEmpty(currentExe)||!String.Equals(runningExe,currentExe,StringComparison.OrdinalIgnoreCase))return true;
            return !String.Equals((running.Version??"").Trim(),(currentVersion??"").Trim(),StringComparison.OrdinalIgnoreCase);
        }
    }
    internal enum TakeoverDecision {Allow,NotNeeded,TransientLocation,Downgrade,UnknownVersion}
    internal static class TakeoverGuard {
        // Only two cases are refused: running from a temp/archive-preview folder, or an older (or unparseable)
        // build trying to kill a newer one. Pre-2026-12-10 versions never wrote running-instance.json, so an
        // absent state file allows upgrade takeover for a parseable non-transient build; a present-but-corrupt
        // file still fails closed with UnknownVersion.
        internal static TakeoverDecision Decide(RunningInstanceState running,string currentExecutablePath,string currentVersion,bool currentIsTransient,bool stateFilePresent=true){
            if(running!=null&&!RunningInstanceState.NeedsTakeover(running,currentExecutablePath,currentVersion))return TakeoverDecision.NotNeeded;
            if(currentIsTransient)return TakeoverDecision.TransientLocation;
            UpdateVersion next,current;
            if(!UpdateVersion.TryParse((currentVersion??"").Trim(),out next))return TakeoverDecision.UnknownVersion;
            if(running==null)return stateFilePresent?TakeoverDecision.UnknownVersion:TakeoverDecision.Allow;
            if(!UpdateVersion.TryParse((running.Version??"").Trim(),out current))return TakeoverDecision.UnknownVersion;
            return next.CompareTo(current)<0?TakeoverDecision.Downgrade:TakeoverDecision.Allow;
        }
        internal static TakeoverDecision Decide(RunningInstanceState running,string currentExecutablePath,string currentVersion){
            return Decide(running,currentExecutablePath,currentVersion,TransientLocation.IsTransient(currentExecutablePath),true);
        }
    }
    // Matches ABE_LEFT/TOP/RIGHT/BOTTOM in APPBARDATA.
    internal enum TaskbarEdge {Left,Top,Right,Bottom}
    internal struct TrayPanelAnchor {
        internal readonly Point Point;
        internal readonly Rectangle WorkArea;
        internal readonly TaskbarEdge Edge;
        internal TrayPanelAnchor(Point point,Rectangle workArea,TaskbarEdge edge){Point=point;WorkArea=workArea;Edge=edge;}
    }
    internal static class TrayPanelPlacement {
        [StructLayout(LayoutKind.Sequential)] struct NativeRect {internal int Left,Top,Right,Bottom;internal Rectangle Rectangle {get{return Rectangle.FromLTRB(Left,Top,Right,Bottom);}}}
        [StructLayout(LayoutKind.Sequential)] struct NotifyIconIdentifier {internal uint Size;internal IntPtr Window;internal uint Id;internal Guid Guid;}
        [StructLayout(LayoutKind.Sequential)] struct AppBarData {internal uint Size;internal IntPtr Window;internal uint CallbackMessage,Edge;internal NativeRect Rect;internal IntPtr Param;}
        [DllImport("shell32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier identifier,out NativeRect rect);
        [DllImport("shell32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern UIntPtr SHAppBarMessage(uint message,ref AppBarData data);
        internal static TrayPanelAnchor Anchor(Rectangle? icon,Rectangle workArea,TaskbarEdge edge) {
            var point=icon.HasValue?Center(icon.Value):new Point(edge==TaskbarEdge.Left?workArea.Left:workArea.Right-1,edge==TaskbarEdge.Top?workArea.Top:workArea.Bottom-1);
            return new TrayPanelAnchor(point,workArea,edge);
        }
        static Point Center(Rectangle rect){return new Point(rect.Left+rect.Width/2,rect.Top+rect.Height/2);}
        // Only reserve the overlapping part of an auto-hidden, full-screen-edge
        // taskbar. WorkArea may already exclude some/all of it (or an MDF bar).
        internal static Rectangle Reserved(Rectangle screen,Rectangle workArea,Rectangle? taskbar,TaskbarEdge edge,bool autoHide) {
            if(!autoHide||!taskbar.HasValue)return workArea;
            var bar=taskbar.Value;
            if(bar.Width<=0||bar.Height<=0||!screen.Contains(bar)||!workArea.IntersectsWith(bar))return workArea;
            int left=workArea.Left,top=workArea.Top,right=workArea.Right,bottom=workArea.Bottom;
            if((edge==TaskbarEdge.Top||edge==TaskbarEdge.Bottom)&&bar.Left==screen.Left&&bar.Right==screen.Right) {
                if(edge==TaskbarEdge.Top&&bar.Top==screen.Top)top=Math.Max(top,bar.Bottom);
                else if(edge==TaskbarEdge.Bottom&&bar.Bottom==screen.Bottom)bottom=Math.Min(bottom,bar.Top);
            } else if((edge==TaskbarEdge.Left||edge==TaskbarEdge.Right)&&bar.Top==screen.Top&&bar.Bottom==screen.Bottom) {
                if(edge==TaskbarEdge.Left&&bar.Left==screen.Left)left=Math.Max(left,bar.Right);
                else if(edge==TaskbarEdge.Right&&bar.Right==screen.Right)right=Math.Min(right,bar.Left);
            }
            return right>left&&bottom>top?Rectangle.FromLTRB(left,top,right,bottom):workArea;
        }
        internal static Rectangle WorkingArea(Screen screen) {
            if(screen==null)return Rectangle.Empty;
            Rectangle taskbar;TaskbarEdge edge;
            return TryTaskbar(out taskbar,out edge)?Reserved(screen.Bounds,screen.WorkingArea,taskbar,edge,TaskbarAutoHide()):screen.WorkingArea;
        }
        internal static TrayPanelAnchor ForIcon(Rectangle icon,TaskbarEdge edge,Func<Point,Rectangle> workingArea) {
            if(workingArea==null)throw new ArgumentNullException("workingArea");
            return Anchor(icon,workingArea(Center(icon)),edge);
        }
        static TaskbarEdge NearestEdge(Point point,Rectangle bounds){
            long distance=Math.Abs((long)point.Y-bounds.Bottom);var edge=TaskbarEdge.Bottom;
            long next=Math.Abs((long)point.Y-bounds.Top);if(next<distance){distance=next;edge=TaskbarEdge.Top;}
            next=Math.Abs((long)point.X-bounds.Left);if(next<distance){distance=next;edge=TaskbarEdge.Left;}
            next=Math.Abs((long)point.X-bounds.Right);if(next<distance)edge=TaskbarEdge.Right;
            return edge;
        }
        // Pure priority resolution. A shell rectangle on an auto-hidden taskbar
        // may describe an invisible Windows icon instead of MDF's visible mirror.
        internal static TrayPanelAnchor? FindAnchor(Point? lastPoint,Rectangle? lastScreen,Rectangle? icon,bool autoHide,Rectangle[] screens,Rectangle[] workAreas,Rectangle? taskbar,TaskbarEdge edge){
            if(screens==null||workAreas==null||screens.Length!=workAreas.Length)throw new ArgumentException("Screen/work-area mismatch");
            for(int i=0;i<screens.Length;i++)
                if(lastPoint.HasValue&&lastScreen.HasValue&&lastScreen.Value==screens[i]&&screens[i].Width>0&&screens[i].Height>0&&screens[i].Contains(lastPoint.Value))
                    return new TrayPanelAnchor(lastPoint.Value,Reserved(screens[i],workAreas[i],taskbar,edge,autoHide),NearestEdge(lastPoint.Value,screens[i]));
            if(!autoHide&&icon.HasValue&&icon.Value.Width>0&&icon.Value.Height>0)
                for(int i=0;i<screens.Length;i++)if(screens[i].Contains(icon.Value)){
                    var iconEdge=taskbar.HasValue&&screens[i].Contains(Center(taskbar.Value))?edge:NearestEdge(Center(icon.Value),screens[i]);
                    return Anchor(icon,Reserved(screens[i],workAreas[i],taskbar,edge,autoHide),iconEdge);
                }
            return null;
        }
        internal static TrayPanelAnchor Fallback(Rectangle screen,Rectangle workArea,TaskbarEdge edge,Rectangle? taskbar=null,bool autoHide=false){
            return Anchor(null,Reserved(screen,workArea,taskbar,edge,autoHide),workArea.Top>screen.Top?TaskbarEdge.Top:edge);
        }
        internal static TrayPanelAnchor SettingsFallback(Rectangle screen, Rectangle workArea, Rectangle? taskbar,
            TaskbarEdge edge, bool autoHide, TrayPanelAnchor? remembered) {
            if (!taskbar.HasValue) return remembered ?? Fallback(screen, workArea, edge);
            return Anchor(null, Reserved(screen, workArea, taskbar, edge, autoHide), edge);
        }
        // Physical coordinates throughout. The caller caps panel size to the work area.
        internal static Point Position(Point anchor,Rectangle workArea,Size panel,TaskbarEdge edge) {
            if(panel.Width<0||panel.Height<0||panel.Width>workArea.Width||panel.Height>workArea.Height)throw new ArgumentOutOfRangeException("panel");
            int x=anchor.X-panel.Width/2,y=anchor.Y-panel.Height-8;
            if(edge==TaskbarEdge.Top)y=anchor.Y+8;
            else if(edge==TaskbarEdge.Left){x=anchor.X+8;y=anchor.Y-panel.Height;}
            else if(edge==TaskbarEdge.Right){x=anchor.X-panel.Width-8;y=anchor.Y-panel.Height;}
            return new Point(Math.Max(workArea.Left,Math.Min(x,workArea.Right-panel.Width)),Math.Max(workArea.Top,Math.Min(y,workArea.Bottom-panel.Height)));
        }
        internal static bool TryIconIdentity(NotifyIcon icon,out IntPtr handle,out uint id) {
            handle=IntPtr.Zero;id=0;if(icon==null)return false;
            try {
                const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
                var type=typeof(NotifyIcon);
                var windowField=type.GetField("window",flags)??type.GetField("_window",flags);
                var idField=type.GetField("id",flags)??type.GetField("_id",flags);
                if(windowField==null||idField==null)return false;
                var window=windowField.GetValue(icon) as NativeWindow;
                var value=idField.GetValue(icon);
                if(window==null||window.Handle==IntPtr.Zero||!(value is int)&&!(value is uint))return false;
                handle=window.Handle;id=value is int?unchecked((uint)(int)value):(uint)value;return true;
            }catch(MemberAccessException){return false;}catch(System.Security.SecurityException){return false;}catch(InvalidOperationException){return false;}
        }
        internal static bool TryIconRect(NotifyIcon icon,out Rectangle rect) {
            rect=Rectangle.Empty;IntPtr handle;uint id;if(!TryIconIdentity(icon,out handle,out id))return false;
            var identifier=new NotifyIconIdentifier {Size=(uint)Marshal.SizeOf(typeof(NotifyIconIdentifier)),Window=handle,Id=id};
            try {
                NativeRect native;if(Shell_NotifyIconGetRect(ref identifier,out native)!=0||native.Right<=native.Left||native.Bottom<=native.Top)return false;
                rect=native.Rectangle;return true;
            }catch(DllNotFoundException){return false;}catch(EntryPointNotFoundException){return false;}
        }
        static bool TryTaskbar(out Rectangle rect,out TaskbarEdge edge) {
            rect=Rectangle.Empty;edge=TaskbarEdge.Bottom;var data=new AppBarData {Size=(uint)Marshal.SizeOf(typeof(AppBarData))};
            try {
                if(SHAppBarMessage(5,ref data)==UIntPtr.Zero||data.Edge>3||data.Rect.Right<=data.Rect.Left||data.Rect.Bottom<=data.Rect.Top)return false;
                rect=data.Rect.Rectangle;edge=(TaskbarEdge)data.Edge;return true;
            }catch(DllNotFoundException){return false;}catch(EntryPointNotFoundException){return false;}
        }
        static bool TaskbarAutoHide(){
            var data=new AppBarData {Size=(uint)Marshal.SizeOf(typeof(AppBarData))};
            try{return (SHAppBarMessage(4,ref data).ToUInt64()&1)!=0;}
            catch(DllNotFoundException){return true;}catch(EntryPointNotFoundException){return true;}
        }
        internal static TrayPanelAnchor? FindIcon(NotifyIcon icon,TrayIconPosition last=null) {
            var displays=Screen.AllScreens??new Screen[0];var screens=new Rectangle[displays.Length];var areas=new Rectangle[displays.Length];
            for(int i=0;i<displays.Length;i++){if(displays[i]!=null){screens[i]=displays[i].Bounds;areas[i]=displays[i].WorkingArea;}}
            Point? point=last==null?(Point?)null:last.Point;Rectangle? bounds=last==null?(Rectangle?)null:last.Bounds;
            Rectangle rect,taskbar;TaskbarEdge edge;
            Rectangle? bar=TryTaskbar(out taskbar,out edge)?taskbar:(Rectangle?)null;
            bool autoHide=TaskbarAutoHide();
            var remembered=FindAnchor(point,bounds,null,autoHide,screens,areas,bar,edge);
            if(remembered.HasValue)return remembered;
            Rectangle? iconRect=TryIconRect(icon,out rect)?rect:(Rectangle?)null;
            return FindAnchor(null,null,iconRect,autoHide,screens,areas,bar,edge);
        }
        internal static TrayPanelAnchor ForSettings(NotifyIcon icon, TrayIconPosition last) {
            var iconAnchor = FindIcon(icon);
            if (iconAnchor.HasValue) return iconAnchor.Value;

            Rectangle taskbar;
            TaskbarEdge edge;
            bool foundTaskbar = TryTaskbar(out taskbar, out edge);
            var screen = foundTaskbar ? Screen.FromRectangle(taskbar) : Screen.PrimaryScreen;
            var remembered = foundTaskbar ? (TrayPanelAnchor?)null : FindIcon(null, last);
            if (screen == null) return remembered ?? Anchor(null, Rectangle.Empty, edge);
            return SettingsFallback(screen.Bounds, screen.WorkingArea,
                foundTaskbar ? taskbar : (Rectangle?)null, edge, TaskbarAutoHide(), remembered);
        }
        internal static TrayPanelAnchor Fallback() {
            Rectangle taskbar;TaskbarEdge edge;
            bool found=TryTaskbar(out taskbar,out edge);
            var screen=found?Screen.FromRectangle(taskbar):Screen.PrimaryScreen;
            if(screen==null)return Anchor(null,Rectangle.Empty,edge);
            return Fallback(screen.Bounds,screen.WorkingArea,edge,found?taskbar:(Rectangle?)null,TaskbarAutoHide());
        }
    }
    // UI-thread retries allow Explorer to register a newly-created NotifyIcon
    // without blocking the message loop. Only one opening may be pending.
    internal sealed class UpdatedPanelRequest:IDisposable {
        readonly Timer timer=new Timer {Interval=100};
        readonly Stopwatch clock=new Stopwatch();
        readonly Func<TrayPanelAnchor?> find;
        readonly Func<TrayPanelAnchor> fallback;
        readonly Action<TrayPanelAnchor> open;
        bool pending,disposed;
        internal UpdatedPanelRequest(Func<TrayPanelAnchor?> find,Func<TrayPanelAnchor> fallback,Action<TrayPanelAnchor> open) {
            if(find==null)throw new ArgumentNullException("find");
            if(fallback==null)throw new ArgumentNullException("fallback");
            if(open==null)throw new ArgumentNullException("open");
            this.find=find;this.fallback=fallback;this.open=open;timer.Tick+=delegate{TryOpen();};
        }
        internal void Start(){if(disposed||pending)return;pending=true;clock.Restart();TryOpen();if(!disposed&&pending)timer.Start();}
        void TryOpen() {
            if(disposed||!pending)return;
            var anchor=find();if(!anchor.HasValue&&clock.ElapsedMilliseconds<2000)return;
            pending=false;timer.Stop();clock.Stop();open(anchor??fallback());
        }
        public void Dispose(){if(disposed)return;disposed=true;pending=false;timer.Dispose();clock.Stop();}
    }
}
