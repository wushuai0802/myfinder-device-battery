using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace AtkBatteryTray {
    public static class NativeDisplay {
        [StructLayout(LayoutKind.Sequential)] struct NativePoint {public int X,Y;public NativePoint(Point point){X=point.X;Y=point.Y;}}
        [StructLayout(LayoutKind.Sequential)] struct NativeRect {public int Left,Top,Right,Bottom;}
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("shcore.dll")] static extern int SetProcessDpiAwareness(int awareness);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(NativePoint point,uint flags);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd,uint flags);
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor,int kind,out uint x,out uint y);
        [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window,out NativeRect rect);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] static extern short GetKeyState(int key);
        [DllImport("user32.dll")] static extern IntPtr LoadCursor(IntPtr hInstance,IntPtr lpCursorName);
        static readonly object handCursorGate=new object();
        static IntPtr cachedHandHandle;
        static Cursor cachedHandCursor;
        public static Cursor HandCursor {
            get {
                // .NET Framework 4.x Cursors.Hand loads an unscaled 32x32 legacy hand.cur resource
                // that renders at half size under Per-Monitor V2 200% DPI. Resolve the shared Win32
                // IDC_HAND (32649) handle on read (re-wrapping only if SPI_SETCURSORS replaces it)
                // so DWM scales the cursor to the monitor DPI and live pointer size/theme settings.
                IntPtr handle=IntPtr.Zero;
                try{handle=LoadCursor(IntPtr.Zero,(IntPtr)32649);}
                catch(Exception){handle=IntPtr.Zero;}
                if(handle==IntPtr.Zero)return Cursors.Hand;
                lock(handCursorGate){
                    if(cachedHandCursor!=null&&cachedHandHandle==handle)return cachedHandCursor;
                    cachedHandHandle=handle;
                    cachedHandCursor=new Cursor(handle);
                    return cachedHandCursor;
                }
            }
        }
        internal static bool IsLeftButtonPressed(){return (GetAsyncKeyState(SystemInformation.MouseButtonsSwapped?2:1)&0x8000)!=0;}
        internal static bool IsWinKeyPressed(){return (GetKeyState(0x5B)&0x8000)!=0||(GetKeyState(0x5C)&0x8000)!=0;}
        public static void EnableDpiAwareness() {
            try{if(SetProcessDpiAwarenessContext(new IntPtr(-4)))return;}catch(EntryPointNotFoundException){}
            try{if(SetProcessDpiAwareness(2)==0)return;}catch(DllNotFoundException){}catch(EntryPointNotFoundException){}
            SetProcessDPIAware();
        }
        public static int DpiAt(Point point) {
            try {uint x,y;if(GetDpiForMonitor(MonitorFromPoint(new NativePoint(point),2),0,out x,out y)==0&&x>=96)return (int)x;}
            catch(DllNotFoundException){return 0;}catch(EntryPointNotFoundException){return 0;}
            return 0;
        }
        public static int DpiForWindow(IntPtr hwnd) {
            if(hwnd==IntPtr.Zero)return 0;
            uint dpi=0;
            try {dpi=GetDpiForWindow(hwnd);}
            catch(DllNotFoundException){dpi=0;}catch(EntryPointNotFoundException){dpi=0;}
            if(dpi>=96)return (int)dpi;
            try {uint x,y;if(GetDpiForMonitor(MonitorFromWindow(hwnd,2),0,out x,out y)==0&&x>=96)return (int)x;}
            catch(DllNotFoundException){return 0;}catch(EntryPointNotFoundException){return 0;}
            return 0;
        }
        public static int DpiForControl(Control control) {
            if(control!=null&&!control.IsDisposed) {
                Control top=control;
                for(Control cur=control;cur!=null;cur=cur.Parent) {
                    if(cur.IsDisposed)continue;
                    top=cur;
                    if(cur.IsHandleCreated) {
                        int hwndDpi=DpiForWindow(cur.Handle);
                        if(hwndDpi>=96)return hwndDpi;
                    }
                }
                var form=top as Form;
                if(form!=null&&!form.IsDisposed&&form.Owner!=null&&!form.Owner.IsDisposed&&form.Owner.IsHandleCreated) {
                    int ownerDpi=DpiForWindow(form.Owner.Handle);
                    if(ownerDpi>=96)return ownerDpi;
                }
            }
            int cursorDpi=DpiAt(Cursor.Position);
            if(cursorDpi>=96)return cursorDpi;
            return 0;
        }
        public static float ScaleAt(Point point) {
            int dpi=DpiAt(point);if(dpi>=96)return dpi/96f;
            using(var graphics=Graphics.FromHwnd(IntPtr.Zero))return Math.Max(1f,graphics.DpiX/96f);
        }
        public static bool MayNotify() {
            try{int state;if(SHQueryUserNotificationState(out state)!=0||state!=5)return false;}
            catch(EntryPointNotFoundException){return false;}
            var window=GetForegroundWindow();
            if(window==IntPtr.Zero||window==GetShellWindow())return true;
            NativeRect rect;if(!GetWindowRect(window,out rect))return false;
            var bounds=Screen.FromHandle(window).Bounds;
            return !(rect.Left<=bounds.Left&&rect.Top<=bounds.Top&&rect.Right>=bounds.Right&&rect.Bottom>=bounds.Bottom);
        }
    }
    // A hidden broadcast window, not a polling service or input hook.
    internal sealed class DeviceEventsWindow:NativeWindow,IDisposable {
        readonly Action changed;
        readonly Action appearance;readonly Action<bool> session;
        readonly Action taskbarCreated;
        readonly Action sessionEnding;readonly Action<bool> endSession;
        readonly Action<int> hotKey;
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int RegisterWindowMessage(string message);
        internal static readonly int TaskbarCreated=RegisterWindowMessage("TaskbarCreated");
        [DllImport("wtsapi32.dll")] static extern bool WTSRegisterSessionNotification(IntPtr hwnd,int flags);
        [DllImport("wtsapi32.dll")] static extern bool WTSUnRegisterSessionNotification(IntPtr hwnd);
        public DeviceEventsWindow(Action callback,Action appearanceChanged=null,Action<bool> sessionChanged=null,Action trayRecreated=null,Action onSessionEnding=null,Action<bool> onEndSession=null,Action<int> onHotKey=null) {
            changed=callback;appearance=appearanceChanged;session=sessionChanged;taskbarCreated=trayRecreated;sessionEnding=onSessionEnding;endSession=onEndSession;hotKey=onHotKey;CreateHandle(new CreateParams {Caption="MyFinder Device Battery Events"});
            if(session!=null)try{WTSRegisterSessionNotification(Handle,0);}catch(DllNotFoundException){}
        }
        protected override void WndProc(ref Message message) {
            if(message.Msg==0x0312&&hotKey!=null){
                hotKey(message.WParam.ToInt32());
                message.Result=IntPtr.Zero;
                return;
            }
            if(message.Msg==0x0011){
                if(sessionEnding!=null)sessionEnding();
                message.Result=new IntPtr(1);
                return;
            }
            if(message.Msg==0x0016){
                if(endSession!=null)endSession(message.WParam!=IntPtr.Zero);
                message.Result=IntPtr.Zero;
                return;
            }
            int value=message.WParam.ToInt32();
            if(message.Msg==0x219&&(value==7||value==0x8000||value==0x8004)||
                message.Msg==0x218&&(value==7||value==18))changed();
            if(message.Msg==0x001A&&appearance!=null)appearance();
            if(message.Msg==0x02B1&&session!=null&&(value==7||value==8))session(value==7);
            if(message.Msg==TaskbarCreated&&taskbarCreated!=null)taskbarCreated();
            base.WndProc(ref message);
        }
        public void Dispose(){if(session!=null)try{WTSUnRegisterSessionNotification(Handle);}catch(DllNotFoundException){}DestroyHandle();}
    }
    internal sealed class ShowPanelSignal:IDisposable {
        readonly EventWaitHandle signal;
        RegisteredWaitHandle registration;
        public ShowPanelSignal(string name=null) {signal=new EventWaitHandle(false,EventResetMode.AutoReset,name??"Local\\MyFinderDeviceBattery.ShowPanel");}
        public void Request(){signal.Set();}
        public void Listen(Action callback) {
            registration=ThreadPool.RegisterWaitForSingleObject(signal,delegate {callback();},null,Timeout.Infinite,false);
        }
        public void Dispose(){if(registration!=null)registration.Unregister(null);signal.Dispose();}
    }
}
