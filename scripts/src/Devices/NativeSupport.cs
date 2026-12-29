using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace AtkBatteryTray {
    public static class NativeDisplay {
        [StructLayout(LayoutKind.Sequential)] struct NativePoint {public int X,Y;public NativePoint(Point point){X=point.X;Y=point.Y;}}
        [StructLayout(LayoutKind.Sequential)] struct NativeRect {public int Left,Top,Right,Bottom;}
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool SetProcessDPIAware();
        [DllImport("shcore.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int SetProcessDpiAwareness(int awareness);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr MonitorFromPoint(NativePoint point,uint flags);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr MonitorFromWindow(IntPtr hwnd,uint flags);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("shcore.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetDpiForMonitor(IntPtr monitor,int kind,out uint x,out uint y);
        [DllImport("shell32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int SHQueryUserNotificationState(out int state);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool GetWindowRect(IntPtr window,out NativeRect rect);
        [DllImport("user32.dll", CharSet=CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool IsZoomed(IntPtr hWnd);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        const int GwlStyle = -16;
        const int WsCaption = 0x00C00000;
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern short GetKeyState(int key);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr LoadCursor(IntPtr hInstance,IntPtr lpCursorName);
        static readonly uint CurrentProcessId = ResolveCurrentProcessId();
        static uint ResolveCurrentProcessId() {
            using (var proc = System.Diagnostics.Process.GetCurrentProcess()) {
                return unchecked((uint)proc.Id);
            }
        }
        static readonly object handCursorGate=new object();
        static IntPtr cachedHandHandle;
        static Cursor cachedHandCursor;
        public static Cursor HandCursor {
            get {
                IntPtr handle=IntPtr.Zero;
                try{handle=LoadCursor(IntPtr.Zero,(IntPtr)32649);}
                catch(Exception ex){AtkBattery.SafeDiagnostic.Transition("native_display","hand_cursor:"+ex.GetType().Name);handle=IntPtr.Zero;}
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
            try{if(SetProcessDpiAwarenessContext(new IntPtr(-4)))return;}catch(EntryPointNotFoundException ex){AtkBattery.SafeDiagnostic.Transition("dpi_awareness","context_"+ex.GetType().Name);}
            try{if(SetProcessDpiAwareness(2)==0)return;}catch(DllNotFoundException ex){AtkBattery.SafeDiagnostic.Transition("dpi_awareness","shcore_"+ex.GetType().Name);}catch(EntryPointNotFoundException ex){AtkBattery.SafeDiagnostic.Transition("dpi_awareness","shcore_"+ex.GetType().Name);}
            SetProcessDPIAware();
        }
        public static int DpiAt(Point point) {
            try {IntPtr monitor=MonitorFromPoint(new NativePoint(point),2);if(monitor==IntPtr.Zero)return 0;uint x,y;if(GetDpiForMonitor(monitor,0,out x,out y)==0&&x>=96&&x<=Int32.MaxValue)return (int)x;}
            catch(DllNotFoundException ex){AtkBattery.SafeDiagnostic.Transition("native_display","dpi_at:"+ex.GetType().Name);return 0;}
            catch(EntryPointNotFoundException ex){AtkBattery.SafeDiagnostic.Transition("native_display","dpi_at:"+ex.GetType().Name);return 0;}
            return 0;
        }
        public static int DpiForWindow(IntPtr hwnd) {
            if(hwnd==IntPtr.Zero)return 0;
            uint dpi=0;
            try {dpi=GetDpiForWindow(hwnd);}
            catch(DllNotFoundException ex){AtkBattery.SafeDiagnostic.Transition("native_display","dpi_win:"+ex.GetType().Name);dpi=0;}
            catch(EntryPointNotFoundException ex){AtkBattery.SafeDiagnostic.Transition("native_display","dpi_win:"+ex.GetType().Name);dpi=0;}
            if(dpi>=96&&dpi<=Int32.MaxValue)return (int)dpi;
            try {IntPtr monitor=MonitorFromWindow(hwnd,2);if(monitor==IntPtr.Zero)return 0;uint x,y;if(GetDpiForMonitor(monitor,0,out x,out y)==0&&x>=96&&x<=Int32.MaxValue)return (int)x;}
            catch(DllNotFoundException ex){AtkBattery.SafeDiagnostic.Transition("native_display","dpi_mon:"+ex.GetType().Name);return 0;}
            catch(EntryPointNotFoundException ex){AtkBattery.SafeDiagnostic.Transition("native_display","dpi_mon:"+ex.GetType().Name);return 0;}
            return 0;
        }
        public static int DpiForControl(Control control) {
            if(control!=null&&!control.IsDisposed&&!control.Disposing) {
                Control top=control;
                for(Control cur=control;cur!=null;cur=cur.Parent) {
                    if(cur.IsDisposed||cur.Disposing)continue;
                    top=cur;
                    if(cur.IsHandleCreated) {
                        int hwndDpi=DpiForWindow(cur.Handle);
                        if(hwndDpi>=96)return hwndDpi;
                    }
                }
                var form=top as Form;
                if(form!=null&&!form.IsDisposed&&!form.Disposing&&form.Owner!=null&&!form.Owner.IsDisposed&&!form.Owner.Disposing&&form.Owner.IsHandleCreated) {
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
            using(var graphics=Graphics.FromHwnd(IntPtr.Zero)){float scale=graphics.DpiX/96f;return Single.IsNaN(scale)||Single.IsInfinity(scale)||scale<1f?1f:scale;}
        }
        public static bool IsFullscreenAppActive() {
            var window=GetForegroundWindow();
            if(window==IntPtr.Zero||window==GetShellWindow())return false;
            try {
                uint pid;
                GetWindowThreadProcessId(window,out pid);
                if(pid==CurrentProcessId)return false;
                var cls=new System.Text.StringBuilder(64);
                if(GetClassName(window,cls,cls.Capacity)>0){
                    string name=cls.ToString();
                    if(name=="Progman"||name=="WorkerW"||name=="Shell_TrayWnd"||name=="Shell_SecondaryTrayWnd")return false;
                }
                if(IsZoomed(window)&&(GetWindowLong(window,GwlStyle)&WsCaption)==WsCaption)return false;
            }catch(Exception ex){AtkBattery.SafeDiagnostic.Transition("fullscreen_probe",ex.GetType().Name);}
            NativeRect rect;if(!GetWindowRect(window,out rect))return false;
            var screen=Screen.FromHandle(window);
            if(screen==null)return false;
            var bounds=screen.Bounds;
            return rect.Left<=bounds.Left&&rect.Top<=bounds.Top&&rect.Right>=bounds.Right&&rect.Bottom>=bounds.Bottom;
        }
        public static bool MayNotify() {
            try{int state;if(SHQueryUserNotificationState(out state)!=0||state!=5)return false;}
            catch(DllNotFoundException ex){AtkBattery.SafeDiagnostic.Transition("native_display","shquery:"+ex.GetType().Name);return false;}
            catch(EntryPointNotFoundException ex){AtkBattery.SafeDiagnostic.Transition("native_display","shquery:"+ex.GetType().Name);return false;}
            return !IsFullscreenAppActive();
        }
    }
    // Pure deterministic classifier and 350ms burst coalescer for WM_DEVICECHANGE hotplug events.
    internal sealed class HotplugDebouncePolicy {
        internal const int DefaultDebounceMs = 350;
        internal const int WmDeviceChange = 0x0219;
        internal const int WmPowerBroadcast = 0x0218;
        internal const int DbtDevNodesChanged = 0x0007;
        internal const int DbtDeviceArrival = 0x8000;
        internal const int DbtDeviceRemoveComplete = 0x8004;

        readonly int debounceMs;
        bool pending;
        DateTime lastEventUtc;
        int coalescedCount;

        internal HotplugDebouncePolicy(int debounceMs = DefaultDebounceMs) {
            this.debounceMs = Math.Max(50, debounceMs);
        }

        internal int DebounceMs { get { return debounceMs; } }
        internal bool Pending { get { return pending; } }
        internal int CoalescedCount { get { return coalescedCount; } }

        internal static bool IsHotplugDeviceChange(int msg, long wParam) {
            return msg == WmDeviceChange && (wParam == DbtDevNodesChanged || wParam == DbtDeviceArrival || wParam == DbtDeviceRemoveComplete);
        }

        internal static bool IsPowerResume(int msg, long wParam) {
            return msg == WmPowerBroadcast && (wParam == 7 || wParam == 18);
        }

        internal void Observe(DateTime nowUtc) {
            if (pending) coalescedCount++;
            pending = true;
            lastEventUtc = nowUtc;
        }

        internal bool IsDue(DateTime nowUtc) {
            if (!pending) return false;
            if (nowUtc < lastEventUtc) {
                lastEventUtc = nowUtc;
                return false;
            }
            return (nowUtc - lastEventUtc).TotalMilliseconds >= debounceMs;
        }

        internal bool TryConsume(DateTime nowUtc) {
            if (!IsDue(nowUtc)) return false;
            pending = false;
            return true;
        }

        internal void Reset() {
            pending = false;
            lastEventUtc = DateTime.MinValue;
        }
    }
    // A hidden broadcast window, not a polling service or input hook.
    internal sealed class DeviceEventsWindow:NativeWindow,IDisposable {
        const int DBT_DEVTYP_DEVICEINTERFACE = 5;
        const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;
        static readonly Guid[] HotplugInterfaceGuids = {
            new Guid("4D1E55B2-F16F-11CF-88CB-001111000030"), // GUID_DEVINTERFACE_HID
            new Guid("A5DCBF10-6530-11D2-901F-00C04FB951ED"), // GUID_DEVINTERFACE_USB_DEVICE
            new Guid("0850302A-B344-4FDA-9BE9-90576B8D46F0"), // GUID_BTHPORT_DEVICE_INTERFACE
            new Guid("00F40965-E89D-4487-9890-87C3ABB211F4"), // GUID_DEVINTERFACE_BLUETOOTH_DEVICE
            new Guid("781AEE18-7733-4CE4-ADD0-91F41C67B592")  // GUID_BLUETOOTHLE_DEVICE_INTERFACE
        };
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DEV_BROADCAST_DEVICEINTERFACE {
            internal int dbcc_size;
            internal int dbcc_devicetype;
            internal int dbcc_reserved;
            internal Guid dbcc_classguid;
            internal short dbcc_name;
        }
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr RegisterDeviceNotification(IntPtr hRecipient, ref DEV_BROADCAST_DEVICEINTERFACE notificationFilter, uint flags);
        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool UnregisterDeviceNotification(IntPtr handle);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, uint flags);
        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool UnregisterPowerSettingNotification(IntPtr handle);
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        struct POWERBROADCAST_SETTING {
            internal Guid PowerSetting;
            internal uint DataLength;
            internal byte Data;
        }
        internal const int WmPowerBroadcast = 0x0218;
        internal const long PbtPowerSettingChange = 0x8013;
        internal static readonly Guid GuidConsoleDisplayState = new Guid("6FE69556-704A-47A0-8F24-C28D936FDA47");
        const int WM_CLOSE = 0x0010;
        readonly object disposeGate = new object();
        readonly int creatorThreadId;
        readonly Action changed;
        readonly Action hotplug;
        readonly Action appearance;readonly Action<bool> session;
        readonly Action taskbarCreated;
        readonly Action sessionEnding;readonly Action<bool> endSession;
        readonly Action<int> hotKey;
        readonly Action<bool> displayOffChanged;
        readonly List<IntPtr> deviceNotifications = new List<IntPtr>();
        IntPtr displayPowerNotification;
        int disposed;
        bool wtsRegistered;
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int RegisterWindowMessage(string message);
        internal static readonly int TaskbarCreated=RegisterWindowMessage("TaskbarCreated");
        [DllImport("wtsapi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool WTSRegisterSessionNotification(IntPtr hwnd,int flags);
        [DllImport("wtsapi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool WTSUnRegisterSessionNotification(IntPtr hwnd);
        internal int RegisteredDeviceNotificationCount { get { lock (disposeGate) { return deviceNotifications.Count; } } }
        internal static bool TryParseConsoleDisplayState(Guid settingGuid, uint dataLength, byte data, out bool displayOff) {
            displayOff = false;
            if (settingGuid != GuidConsoleDisplayState || dataLength == 0) return false;
            if (data == 0) { displayOff = true; return true; }
            if (data == 1 || data == 2) { displayOff = false; return true; }
            return false;
        }
        internal static bool TryParsePowerSettingBroadcast(int msg, IntPtr wParam, IntPtr lParam, out bool displayOff) {
            displayOff = false;
            if (msg != WmPowerBroadcast || wParam.ToInt64() != PbtPowerSettingChange || lParam == IntPtr.Zero) return false;
            try {
                var setting = (POWERBROADCAST_SETTING)Marshal.PtrToStructure(lParam, typeof(POWERBROADCAST_SETTING));
                return TryParseConsoleDisplayState(setting.PowerSetting, setting.DataLength, setting.Data, out displayOff);
            } catch (Exception ex) {
                AtkBattery.SafeDiagnostic.Transition("display_power", "parse:" + ex.GetType().Name);
                return false;
            }
        }
        public DeviceEventsWindow(Action callback,Action appearanceChanged=null,Action<bool> sessionChanged=null,Action trayRecreated=null,Action onSessionEnding=null,Action<bool> onEndSession=null,Action<int> onHotKey=null,Action onHotplug=null,Action<bool> onDisplayOffChanged=null) {
            creatorThreadId = Thread.CurrentThread.ManagedThreadId;
            changed=callback;hotplug=onHotplug;appearance=appearanceChanged;session=sessionChanged;taskbarCreated=trayRecreated;sessionEnding=onSessionEnding;endSession=onEndSession;hotKey=onHotKey;displayOffChanged=onDisplayOffChanged;
            try {
                CreateHandle(new CreateParams {Caption="MyFinder Device Battery Events"});
                if(session!=null)try{wtsRegistered=WTSRegisterSessionNotification(Handle,0);}catch(DllNotFoundException){AtkBattery.SafeDiagnostic.Transition("session_notifications","wts_unavailable");}catch(EntryPointNotFoundException){AtkBattery.SafeDiagnostic.Transition("session_notifications","wts_unavailable");}
                if(displayOffChanged!=null){
                    try{
                        Guid displayGuid=GuidConsoleDisplayState;
                        displayPowerNotification=RegisterPowerSettingNotification(Handle,ref displayGuid,DEVICE_NOTIFY_WINDOW_HANDLE);
                    }catch(DllNotFoundException){AtkBattery.SafeDiagnostic.Transition("display_power","unavailable");}
                    catch(EntryPointNotFoundException){AtkBattery.SafeDiagnostic.Transition("display_power","unavailable");}
                }
                RegisterHotplugInterfaces();
            } catch {
                Dispose();
                throw;
            }
        }
        void RegisterHotplugInterfaces() {
            if(Handle==IntPtr.Zero)return;
            int size=Marshal.SizeOf(typeof(DEV_BROADCAST_DEVICEINTERFACE));
            foreach(Guid guid in HotplugInterfaceGuids) {
                var filter=new DEV_BROADCAST_DEVICEINTERFACE {
                    dbcc_size=size,
                    dbcc_devicetype=DBT_DEVTYP_DEVICEINTERFACE,
                    dbcc_classguid=guid
                };
                try {
                    IntPtr token=RegisterDeviceNotification(Handle,ref filter,DEVICE_NOTIFY_WINDOW_HANDLE);
                    if(token!=IntPtr.Zero)deviceNotifications.Add(token);
                } catch(DllNotFoundException) {
                    break;
                } catch(EntryPointNotFoundException) {
                    break;
                }
            }
        }
        const int WM_SETTINGCHANGE = 0x001A;
        const int WM_THEMECHANGED = 0x031A;
        const long SPI_SETNONCLIENTMETRICS = 0x002A;
        const long SPI_SETHIGHCONTRAST = 0x0043;
        internal static bool IsAppearanceSettingChange(IntPtr wParam,string area) {
            if(String.Equals(area,"ImmersiveColorSet",StringComparison.OrdinalIgnoreCase))return true;
            if(String.Equals(area,"WindowsThemeElement",StringComparison.OrdinalIgnoreCase))return true;
            if(String.Equals(area,"VisualEffects",StringComparison.OrdinalIgnoreCase))return true;
            if(String.Equals(area,"Accessibility",StringComparison.OrdinalIgnoreCase))return true;
            if(String.Equals(area,"WindowMetrics",StringComparison.OrdinalIgnoreCase))return true;
            long spi=wParam.ToInt64();
            return spi==SPI_SETHIGHCONTRAST||spi==SPI_SETNONCLIENTMETRICS;
        }
        internal static bool ShouldReadSettingChangeArea(IntPtr wParam, IntPtr lParam) {
            return unchecked((ulong)lParam.ToInt64()) > 0xFFFFUL;
        }
        protected override void WndProc(ref Message message) {
            if(Interlocked.CompareExchange(ref disposed,0,0)!=0){
                if(message.Msg==WM_CLOSE&&Handle!=IntPtr.Zero){
                    try{DestroyHandle();}catch(Exception ex){AtkBattery.SafeDiagnostic.Transition("device_events","destroy_handle_msg:"+ex.GetType().Name);}
                    return;
                }
                base.WndProc(ref message);
                return;
            }
            if(message.Msg==0x0312&&hotKey!=null){
                hotKey(unchecked((int)message.WParam.ToInt64()));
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
            long value=message.WParam.ToInt64();
            if(HotplugDebouncePolicy.IsHotplugDeviceChange(message.Msg,value)){
                if(hotplug!=null)hotplug();
                else if(changed!=null)changed();
            }else if(HotplugDebouncePolicy.IsPowerResume(message.Msg,value)){
                if(changed!=null)changed();
            }
            if(Interlocked.CompareExchange(ref disposed,0,0)==0&&message.Msg==WM_SETTINGCHANGE&&appearance!=null){
                if(IsAppearanceSettingChange(message.WParam,null)){
                    appearance();
                }else if(ShouldReadSettingChangeArea(message.WParam,message.LParam)){
                    string area=null;
                    try{area=Marshal.PtrToStringUni(message.LParam);}
                    catch(Exception ex){AtkBattery.SafeDiagnostic.Transition("appearance_events","setting_change_lparam:"+ex.GetType().Name);}
                    if(IsAppearanceSettingChange(message.WParam,area))appearance();
                }
            }
            if(Interlocked.CompareExchange(ref disposed,0,0)==0&&(message.Msg==WM_THEMECHANGED||message.Msg==BackdropColorSampler.WmDwmColorizationColorChanged)&&appearance!=null)appearance();
            if(Interlocked.CompareExchange(ref disposed,0,0)==0&&message.Msg==WmPowerBroadcast&&displayOffChanged!=null){
                bool isOff;
                if(TryParsePowerSettingBroadcast(message.Msg,message.WParam,message.LParam,out isOff))displayOffChanged(isOff);
            }
            if(Interlocked.CompareExchange(ref disposed,0,0)==0&&message.Msg==0x02B1&&session!=null&&(value==7||value==8))session(value==7);
            if(Interlocked.CompareExchange(ref disposed,0,0)==0&&TaskbarCreated!=0&&message.Msg==TaskbarCreated&&taskbarCreated!=null)taskbarCreated();
            base.WndProc(ref message);
        }
        public void Dispose(){
            if(Interlocked.Exchange(ref disposed,1)!=0)return;
            IntPtr[] tokens;
            IntPtr displayToken;
            bool unregisterWts;
            lock(disposeGate){
                tokens=deviceNotifications.ToArray();
                deviceNotifications.Clear();
                displayToken=displayPowerNotification;
                displayPowerNotification=IntPtr.Zero;
                unregisterWts=wtsRegistered;
                wtsRegistered=false;
            }
            try{
                if(displayToken!=IntPtr.Zero){
                    try{UnregisterPowerSettingNotification(displayToken);}
                    catch(DllNotFoundException){AtkBattery.SafeDiagnostic.Transition("display_power","unavailable");}
                    catch(EntryPointNotFoundException){AtkBattery.SafeDiagnostic.Transition("display_power","unavailable");}
                    catch(Exception ex){AtkBattery.SafeDiagnostic.Transition("display_power","unregister:"+ex.GetType().Name);}
                }
                for(int i=0;i<tokens.Length;i++){
                    IntPtr token=tokens[i];
                    if(token==IntPtr.Zero)continue;
                    try{UnregisterDeviceNotification(token);}catch(DllNotFoundException){break;}catch(EntryPointNotFoundException){break;}catch(Exception ex){AtkBattery.SafeDiagnostic.Transition("device_events","unregister_dev:"+ex.GetType().Name);}
                }
                IntPtr hwnd=Handle;
                if(unregisterWts&&hwnd!=IntPtr.Zero){
                    try{WTSUnRegisterSessionNotification(hwnd);}
                    catch(DllNotFoundException){AtkBattery.SafeDiagnostic.Transition("session_notifications","wts_unavailable");}
                    catch(EntryPointNotFoundException){AtkBattery.SafeDiagnostic.Transition("session_notifications","wts_unavailable");}
                    catch(Exception ex){AtkBattery.SafeDiagnostic.Transition("session_notifications","wts_unregister:"+ex.GetType().Name);}
                }
            }finally{
                IntPtr hwnd=Handle;
                if(hwnd!=IntPtr.Zero){
                    try{
                        if(Thread.CurrentThread.ManagedThreadId==creatorThreadId)DestroyHandle();
                        else PostMessage(hwnd,WM_CLOSE,IntPtr.Zero,IntPtr.Zero);
                    }
                    catch(Exception ex){AtkBattery.SafeDiagnostic.Transition("device_events","destroy_handle:"+ex.GetType().Name);}
                }
            }
        }
    }
    internal sealed class ShowPanelSignal:IDisposable {
        [ThreadStatic] static ShowPanelSignal currentCallbackOwner;
        readonly object gate=new object();
        readonly EventWaitHandle signal;
        RegisteredWaitHandle registration;
        int listenGeneration;
        int activeCallbacks;
        bool disposed;
        bool signalDisposed;
        public ShowPanelSignal(string name=null) {
            string safeName=String.IsNullOrWhiteSpace(name)?"Local\\MyFinderDeviceBattery.ShowPanel":name;
            signal=new EventWaitHandle(false,EventResetMode.AutoReset,safeName);
        }
        public void Request(){lock(gate){if(disposed||signalDisposed)return;signal.Set();}}
        void UnregisterHandle(RegisteredWaitHandle handle) {
            if(handle==null)return;
            try{handle.Unregister(null);}
            catch(Exception ex){AtkBattery.SafeDiagnostic.Transition("show_panel_signal","unregister:"+ex.GetType().Name);}
            if(ReferenceEquals(currentCallbackOwner,this))return;
            var sw=System.Diagnostics.Stopwatch.StartNew();
            lock(gate){
                while(activeCallbacks>0){
                    int remaining=2000-(int)sw.ElapsedMilliseconds;
                    if(remaining<=0)break;
                    Monitor.Wait(gate,remaining);
                }
            }
        }
        public void Listen(Action callback) {
            if(callback==null)throw new ArgumentNullException("callback");
            RegisteredWaitHandle previous=null;
            int gen;
            lock(gate){
                if(disposed)return;
                gen=++listenGeneration;
                previous=registration;
                registration=null;
            }
            UnregisterHandle(previous);
            lock(gate){
                if(disposed||gen!=listenGeneration)return;
                registration=ThreadPool.RegisterWaitForSingleObject(signal,delegate {
                    lock(gate){
                        if(disposed||gen!=listenGeneration)return;
                        activeCallbacks++;
                    }
                    var prevOwner=currentCallbackOwner;
                    currentCallbackOwner=this;
                    try{callback();}
                    finally{
                        currentCallbackOwner=prevOwner;
                        EventWaitHandle toDispose=null;
                        lock(gate){
                            activeCallbacks--;
                            if(activeCallbacks==0){
                                Monitor.PulseAll(gate);
                                if(disposed&&!signalDisposed){
                                    signalDisposed=true;
                                    toDispose=signal;
                                }
                            }
                        }
                        if(toDispose!=null)toDispose.Dispose();
                    }
                },null,Timeout.Infinite,false);
            }
        }
        public void Dispose(){
            RegisteredWaitHandle previous=null;
            lock(gate){
                if(disposed)return;
                disposed=true;
                listenGeneration++;
                previous=registration;
                registration=null;
            }
            UnregisterHandle(previous);
            EventWaitHandle toDispose=null;
            lock(gate){
                if(activeCallbacks==0&&!signalDisposed){
                    signalDisposed=true;
                    toDispose=signal;
                }
            }
            if(toDispose!=null)toDispose.Dispose();
        }
    }
    public static class NativeCursors {
        public static Cursor Hand { get { return NativeDisplay.HandCursor; } }
    }
}
