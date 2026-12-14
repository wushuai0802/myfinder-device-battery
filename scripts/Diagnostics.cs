using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace AtkBattery {
    // Reporting only: do not use manifest-independent versions for feature gates.
    internal static class WindowsVersion {
        [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct RtlVersionInfo {
            internal uint Size,Major,Minor,Build,Platform;
            [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] internal string ServicePack;
        }
        [DllImport("ntdll.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern int RtlGetVersion(ref RtlVersionInfo version);
        internal static string Read(){return Read(ReadNative,ReadRegistry,delegate{return Environment.OSVersion.Version;});}
        internal static string Read(Func<Version> native,Func<string,object> registry,Func<Version> fallback){
            Version version=null;
            if(native!=null){try{version=native();}catch(Exception ex){System.Diagnostics.Debug.WriteLine("WindowsVersion.Read: "+ex.GetType().Name);}}
            if(version==null||version.Major<=0||version.Build<0){
                int? major=ReadNumber(registry,"CurrentMajorVersionNumber"),minor=ReadNumber(registry,"CurrentMinorVersionNumber"),build=ReadNumber(registry,"CurrentBuildNumber");
                if(!major.HasValue||major.Value<=0||!minor.HasValue||!build.HasValue){
                    Version fb=fallback!=null?fallback():Environment.OSVersion.Version;
                    return fb!=null?fb.ToString():"0.0.0";
                }
                version=new Version(major.Value,minor.Value,build.Value);
            }
            int? revision=ReadNumber(registry,"UBR");
            return version.Major.ToString(CultureInfo.InvariantCulture)+"."+version.Minor.ToString(CultureInfo.InvariantCulture)+"."+version.Build.ToString(CultureInfo.InvariantCulture)+(revision.HasValue?"."+revision.Value.ToString(CultureInfo.InvariantCulture):"");
        }
        static int? ReadNumber(Func<string,object> registry,string name){
            if(registry==null)return null;
            try{int value;return Int32.TryParse(Convert.ToString(registry(name),CultureInfo.InvariantCulture),NumberStyles.None,CultureInfo.InvariantCulture,out value)?(int?)value:null;}catch(Exception){return null;}
        }
        static Version ReadNative(){
            var value=new RtlVersionInfo {Size=(uint)Marshal.SizeOf(typeof(RtlVersionInfo)),ServicePack=String.Empty};
            return RtlGetVersion(ref value)==0?new Version(checked((int)value.Major),checked((int)value.Minor),checked((int)value.Build)):null;
        }
        static object ReadRegistry(string name){
            using(var machine=RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,RegistryView.Registry64))
            using(var key=machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))return key==null?null:key.GetValue(name);
        }
    }
    internal static class AtomicText {
        const uint MoveFileReplaceExisting=0x1;
        const uint FileNameNormalized=0x0;
        [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode,ExactSpelling=true)]
        static extern bool MoveFileExW(string existingFileName,string newFileName,uint flags);
        [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode,ExactSpelling=true)]
        static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile,StringBuilder lpszFilePath,uint cchFilePath,uint dwFlags);
        internal static bool HasNonCloudReparseOrDirectory(string path,bool rejectTargetDirectory){
            if(String.IsNullOrWhiteSpace(path))return true;
            string full;
            try{full=Path.GetFullPath(path);}
            catch(ArgumentException){return true;}
            catch(NotSupportedException){return true;}
            catch(PathTooLongException){return true;}
            if(full.StartsWith(@"\\",StringComparison.Ordinal))return true;
            bool isTarget=true;
            for(string part=full;!String.IsNullOrEmpty(part);part=Path.GetDirectoryName(part)){
                FileAttributes attributes;
                try{attributes=File.GetAttributes(part);}
                catch(FileNotFoundException){isTarget=false;continue;}
                catch(DirectoryNotFoundException){isTarget=false;continue;}
                catch(IOException){return true;}
                catch(UnauthorizedAccessException){return true;}
                if((attributes&FileAttributes.ReparsePoint)!=0&&!AdaptationEvidence.IsCloudPlaceholderReparsePoint(part))return true;
                if(rejectTargetDirectory&&isTarget&&(attributes&FileAttributes.Directory)!=0)return true;
                isTarget=false;
            }
            return false;
        }
        internal static bool TryVerifyOpenedLocalHandle(SafeFileHandle handle){
            if(handle==null||handle.IsInvalid||handle.IsClosed)return false;
            int cap=512;
            for(int attempt=0;attempt<2;attempt++){
                var buffer=new StringBuilder(cap);
                uint len=GetFinalPathNameByHandleW(handle,buffer,(uint)buffer.Capacity,FileNameNormalized);
                if(len==0)return false;
                if(len>=buffer.Capacity){
                    if(attempt==0&&len<=4096){cap=(int)len+1;continue;}
                    return false;
                }
                string finalPath=buffer.ToString(0,(int)len);
                if(finalPath.StartsWith(@"\\?\UNC\",StringComparison.OrdinalIgnoreCase))return false;
                if(finalPath.StartsWith(@"\\?\",StringComparison.Ordinal))finalPath=finalPath.Substring(4);
                if(finalPath.Length<3||finalPath[1]!=':'||(finalPath[2]!='\\'&&finalPath[2]!='/'))return false;
                return !HasNonCloudReparseOrDirectory(finalPath,false);
            }
            return false;
        }
        internal static void ReplaceFile(string sourcePath,string destinationPath){
            if(String.IsNullOrEmpty(sourcePath))throw new ArgumentNullException("sourcePath");
            if(String.IsNullOrEmpty(destinationPath))throw new ArgumentNullException("destinationPath");
            string fullSource=Path.GetFullPath(sourcePath);
            string fullDestination=Path.GetFullPath(destinationPath);
            if(MoveFileExW(fullSource,fullDestination,MoveFileReplaceExisting))return;
            int error=Marshal.GetLastWin32Error();
            if(error==5)throw new UnauthorizedAccessException("Access to the path is denied.");
            if(error==2)throw new FileNotFoundException("Could not find file.",fullSource);
            if(error==3)throw new DirectoryNotFoundException("Could not find part of the path.");
            if(error==123||error==161)throw new ArgumentException("Invalid file path.");
            throw new IOException("Atomic file replace failed (Win32 error "+error+").",unchecked((int)(0x80070000u|(uint)error)));
        }
        internal static void Write(string path,string text){
            if(String.IsNullOrWhiteSpace(path))throw new ArgumentNullException("path");
            if(text==null)throw new ArgumentNullException("text");
            string full=Path.GetFullPath(path);
            if(HasNonCloudReparseOrDirectory(full,true))throw new IOException("Refusing to write to a reparse point or directory target.");
            string dir=Path.GetDirectoryName(full);
            if(!String.IsNullOrEmpty(dir)){
                Directory.CreateDirectory(dir);
                if(HasNonCloudReparseOrDirectory(dir,false))throw new IOException("Refusing to write into a reparse point directory.");
            }
            string temp=full+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{
                byte[] payload=new UTF8Encoding(false).GetBytes(text);
                using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                    if(!TryVerifyOpenedLocalHandle(stream.SafeFileHandle))throw new IOException("Refusing to write through a redirected file handle.");
                    stream.Write(payload,0,payload.Length);
                    stream.Flush(true);
                }
                if(HasNonCloudReparseOrDirectory(full,true))throw new IOException("Refusing to overwrite a reparse point or directory target.");
                ReplaceFile(temp,full);
            }
            finally{try{if(!HasNonCloudReparseOrDirectory(temp,true)&&File.Exists(temp))File.Delete(temp);}catch(IOException ex){SafeDiagnostic.Transition("atomic_text","temp_cleanup_"+ex.GetType().Name);}catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("atomic_text","temp_cleanup_"+ex.GetType().Name);}}
        }
    }
    internal sealed class SnapshotHealth {
        internal DateTime LastAttemptUtc,LastSuccessUtc,LastFailureUtc;
        internal long FailureCount;
        internal string ErrorCode;
        internal bool InFlight,Pending;
        internal string Describe(DateTime now){
            DateTime utcNow=now.Kind==DateTimeKind.Local?now.ToUniversalTime():DateTime.SpecifyKind(now,DateTimeKind.Utc);
            if(InFlight&&LastAttemptUtc!=DateTime.MinValue&&(utcNow-LastAttemptUtc).TotalSeconds>=5)return "写入响应较慢";
            if(!String.IsNullOrEmpty(ErrorCode))return ErrorCode=="access_denied"?"保存失败：访问被拒绝":"保存失败：文件写入异常";
            return LastSuccessUtc!=DateTime.MinValue?"正常":InFlight||Pending?"正在保存":"尚未保存";
        }
    }
    internal sealed class SnapshotWriter:IDisposable {
        sealed class Item {internal string Text;internal int Retries;internal Item(string text){Text=text;}}
        readonly object gate=new object();
        readonly Dictionary<string,Item> pending=new Dictionary<string,Item>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string,string> written=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string,SnapshotHealth> health=new Dictionary<string,SnapshotHealth>(StringComparer.OrdinalIgnoreCase);
        readonly Action<string,string> write;
        readonly ManualResetEvent idle=new ManualResetEvent(true);
        string writingPath;bool running,disposed,idleDisposed;int flushWaiters;
        internal SnapshotWriter(Action<string,string> writer=null){write=writer??AtomicText.Write;}
        internal void Enqueue(string path,string text){if(String.IsNullOrWhiteSpace(path))return;lock(gate){
            if(disposed||!health.ContainsKey(path)&&health.Count>=16)return;
            if(!health.ContainsKey(path))health[path]=new SnapshotHealth();
            string old;
            // A previous committed A cannot suppress a new A while B is in flight.
            if(!String.Equals(writingPath,path,StringComparison.OrdinalIgnoreCase)&&written.TryGetValue(path,out old)&&old==text&&!pending.ContainsKey(path)&&String.IsNullOrEmpty(health[path].ErrorCode))return;
            pending[path]=new Item(text);
            if(!running){running=true;idle.Reset();ThreadPool.QueueUserWorkItem(delegate{Run();});}
        }}
        internal SnapshotHealth GetHealth(string path){if(String.IsNullOrWhiteSpace(path))return new SnapshotHealth();lock(gate){
            SnapshotHealth value;if(!health.TryGetValue(path,out value))return new SnapshotHealth();
            return new SnapshotHealth {LastAttemptUtc=value.LastAttemptUtc,LastSuccessUtc=value.LastSuccessUtc,LastFailureUtc=value.LastFailureUtc,FailureCount=value.FailureCount,ErrorCode=value.ErrorCode,InFlight=String.Equals(path,writingPath,StringComparison.OrdinalIgnoreCase),Pending=pending.ContainsKey(path)};
        }}
        void Run(){Thread.Sleep(100);for(;;){
            string path=null;Item item=null;bool disposeIdle=false;
            lock(gate){foreach(var entry in pending){path=entry.Key;item=entry.Value;break;}if(path==null){writingPath=null;running=false;if(!idleDisposed){idle.Set();if(disposed&&flushWaiters==0){idleDisposed=true;disposeIdle=true;}}}else{pending.Remove(path);writingPath=path;health[path].LastAttemptUtc=DateTime.UtcNow;}}
            if(path==null){if(disposeIdle)idle.Dispose();return;}
            string failure=null;
            try{write(path,item.Text);}catch(UnauthorizedAccessException){failure="access_denied";}catch(System.Security.SecurityException){failure="access_denied";}catch(IOException){failure="io_error";}catch(ArgumentException){failure="invalid_path";}catch(NotSupportedException){failure="invalid_path";}catch(Exception){failure="write_error";}
            int retryDelay=0;
            lock(gate){
                var state=health[path];writingPath=null;
                if(failure==null){written[path]=item.Text;state.LastSuccessUtc=DateTime.UtcNow;state.ErrorCode=null;}
                else {state.FailureCount++;state.LastFailureUtc=DateTime.UtcNow;state.ErrorCode=failure;
                    // Do not overwrite a newer queued value, or spawn unbounded retries.
                    if(!disposed&&!pending.ContainsKey(path)&&item.Retries<2){item.Retries++;pending[path]=item;retryDelay=100*item.Retries;}
                }
            }
            if(retryDelay>0)Thread.Sleep(retryDelay);
        }}
        internal bool Flush(int milliseconds){
            lock(gate){if(idleDisposed)return !running;flushWaiters++;}
            try{return idle.WaitOne(milliseconds);}
            finally{
                bool disposeIdle=false;
                lock(gate){flushWaiters--;if(disposed&&!running&&flushWaiters==0&&!idleDisposed){idleDisposed=true;disposeIdle=true;}}
                if(disposeIdle)idle.Dispose();
            }
        }
        internal void Forget(string path){if(String.IsNullOrWhiteSpace(path))return;lock(gate){if(String.Equals(writingPath,path,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Flush pending writes before clearing history.");pending.Remove(path);written.Remove(path);health.Remove(path);}}
        public void Dispose(){
            lock(gate){if(disposed)return;disposed=true;}
            Flush(2000);
            bool disposeIdle=false;
            lock(gate){if(!running&&flushWaiters==0&&!idleDisposed){idleDisposed=true;disposeIdle=true;}}
            if(disposeIdle)idle.Dispose();
        }
    }
    internal static class SafeDiagnostic {
        const int MaxCategories=256;
        static readonly object gate=new object();static readonly Dictionary<string,string> last=new Dictionary<string,string>();
        static bool IsReparse(string filePath){return AtomicText.HasNonCloudReparseOrDirectory(filePath,true);}
        static bool IsBidiOrLineSeparator(char c){return c=='\u061C'||c=='\u200E'||c=='\u200F'||c=='\u2028'||c=='\u2029'||(c>='\u202A'&&c<='\u202E')||(c>='\u2066'&&c<='\u2069');}
        static string ClampMessage(string value,int maxLen){if(String.IsNullOrEmpty(value)||value.Length<=maxLen)return value??"";int cut=maxLen;if(cut>0&&Char.IsHighSurrogate(value[cut-1]))cut--;return value.Substring(0,cut);}
        internal static string Clean(string value){
            value=Regex.Replace(value??"",@"(?i)(?:[a-z]:\\|\\\\\?\\)[^\r\n ]+","[path]");
            value=Regex.Replace(value,@"(?i)\b(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}\b","[device]");
            var sb=new StringBuilder(value.Length);
            for(int i=0;i<value.Length;i++){
                char c=value[i];
                if(c=='\r'||c=='\n'||c=='\t'){sb.Append(' ');continue;}
                if(Char.IsControl(c)||IsBidiOrLineSeparator(c))continue;
                if(Char.IsHighSurrogate(c)){
                    if(i+1<value.Length&&Char.IsLowSurrogate(value[i+1])){sb.Append(c);sb.Append(value[i+1]);i++;}
                    continue;
                }
                if(Char.IsLowSurrogate(c))continue;
                sb.Append(c);
            }
            return sb.ToString();
        }
        internal static void Transition(string category,string state){category=String.IsNullOrWhiteSpace(category)?"general":Clean(category);state=Clean(state);lock(gate){string old;if(last.TryGetValue(category,out old)&&old==state)return;if(!last.ContainsKey(category)&&last.Count>=MaxCategories)last.Clear();last[category]=state;
            try{
                string dir=DeviceSettings.DataDirectory;
                if(AtomicText.HasNonCloudReparseOrDirectory(dir,false))return;
                Directory.CreateDirectory(dir);
                if(AtomicText.HasNonCloudReparseOrDirectory(dir,false))return;
                string path=Path.Combine(dir,"diagnostics.log");
                if(IsReparse(path))return;
                if(File.Exists(path)&&new FileInfo(path).Length>1048576){string two=path+".2",one=path+".1";if(IsReparse(two)||IsReparse(one))return;if(File.Exists(two))File.Delete(two);if(File.Exists(one))File.Move(one,two);File.Move(path,one);}
                byte[] line=new UTF8Encoding(false).GetBytes(DateTime.UtcNow.ToString("o")+" "+category+" "+ClampMessage(state,320)+Environment.NewLine);
                using(var stream=new FileStream(path,FileMode.Append,FileAccess.Write,FileShare.Read)){
                    if(!AtomicText.TryVerifyOpenedLocalHandle(stream.SafeFileHandle))return;
                    stream.Write(line,0,line.Length);
                }
            }catch(IOException ex){System.Diagnostics.Debug.WriteLine("SafeDiagnostic: "+ex.GetType().Name);}catch(UnauthorizedAccessException ex){System.Diagnostics.Debug.WriteLine("SafeDiagnostic: "+ex.GetType().Name);}
        }}
    }
    public static class StartupDiagnostics {
        [ComImport,Guid("00021401-0000-0000-C000-000000000046")] class ShellLink {}
        [ComImport,Guid("000214F9-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellLinkW {
            void GetPath([Out,MarshalAs(UnmanagedType.LPWStr)] StringBuilder path,int length,IntPtr findData,uint flags);
            void GetIDList(out IntPtr list); void SetIDList(IntPtr list);
            void GetDescription([Out,MarshalAs(UnmanagedType.LPWStr)] StringBuilder value,int length);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string value);
            void GetWorkingDirectory([Out,MarshalAs(UnmanagedType.LPWStr)] StringBuilder value,int length);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string value);
            void GetArguments([Out,MarshalAs(UnmanagedType.LPWStr)] StringBuilder value,int length);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string value);
            void GetHotkey(out short value); void SetHotkey(short value);
            void GetShowCmd(out int value); void SetShowCmd(int value);
            void GetIconLocation([Out,MarshalAs(UnmanagedType.LPWStr)] StringBuilder value,int length,out int index);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string value,int index);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string value,uint reserved);
            void Resolve(IntPtr window,uint flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string value);
        }
        const string ShortcutFileName="MyFinder 设备电量.lnk";
        const long MaxShortcutBytes=256*1024;
        const string ApprovalRegistryPath=@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";
        const string CompatLayersRegistryPath=@"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
        static readonly object CacheLock=new object();
        static DateTime checkedAt;static string cached;
        static int stateVersion;
        internal static int StateVersion {get{return System.Threading.Interlocked.CompareExchange(ref stateVersion,0,0);}}
        internal static Func<string> StartupDirectoryOverride {get;set;}
        internal static Func<string> ExecutablePathOverride {get;set;}
        internal static Func<string,byte[]> ApprovalReaderOverride {get;set;}
        internal static Action<string> ApprovalClearOverride {get;set;}
        internal static Func<string,string> CompatLayerReaderOverride {get;set;}
        internal static void InvalidateCache(){lock(CacheLock){cached=null;System.Threading.Interlocked.Increment(ref stateVersion);}}
        internal static bool IsEnabled(){return Describe()=="已启用";}
        static string ResolveStartupDirectory(){return StartupDirectoryOverride!=null?StartupDirectoryOverride():Environment.GetFolderPath(Environment.SpecialFolder.Startup);}
        static string ResolveExecutablePath(){return ExecutablePathOverride!=null?ExecutablePathOverride():Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"AtkMouseBattery.exe");}
        static Exception Unwrap(Exception ex){var tie=ex as TargetInvocationException;return tie!=null&&tie.InnerException!=null?tie.InnerException:ex;}
        static void ReadShortcut(string path,out string target,out string args) {
            string fullPath=Path.GetFullPath(path);
            if(AtomicText.HasNonCloudReparseOrDirectory(fullPath,true))throw new IOException("Refusing to load reparse-point or directory shortcut.");
            long len=new FileInfo(fullPath).Length;
            if(len<=0||len>MaxShortcutBytes)throw new InvalidDataException("startup_shortcut_size");
            object native=new ShellLink();
            try {
                ((IPersistFile)native).Load(fullPath,0);
                var link=(IShellLinkW)native;
                var value=new StringBuilder(32768);
                link.GetPath(value,value.Capacity,IntPtr.Zero,4);
                string rawTarget=value.ToString();
                target=String.IsNullOrEmpty(rawTarget)?"":Environment.ExpandEnvironmentVariables(rawTarget);
                value.Length=0;
                link.GetArguments(value,value.Capacity);
                args=value.ToString();
            } finally {
                if(Marshal.IsComObject(native))Marshal.FinalReleaseComObject(native);
            }
        }
        static void WriteShortcut(string path,string fullExe) {
            string fullPath=Path.GetFullPath(path);
            if(AtomicText.HasNonCloudReparseOrDirectory(fullPath,true))throw new IOException("Refusing to overwrite reparse-point or directory shortcut.");
            string dir=Path.GetDirectoryName(fullPath);
            if(String.IsNullOrEmpty(dir)||AtomicText.HasNonCloudReparseOrDirectory(dir,false))throw new IOException("Refusing to write shortcut into reparse-point directory.");
            string temp=Path.Combine(dir,".startup-"+Guid.NewGuid().ToString("N")+".lnk");
            try {
                object native=new ShellLink();
                try {
                    var link=(IShellLinkW)native;
                    link.SetPath(fullExe);
                    link.SetArguments("");
                    link.SetWorkingDirectory(Path.GetDirectoryName(fullExe)??"");
                    link.SetDescription("MyFinder Device Battery - start quietly at login.");
                    link.SetShowCmd(1);
                    link.SetIconLocation(fullExe,0);
                    ((IPersistFile)native).Save(temp,true);
                } finally {
                    if(Marshal.IsComObject(native))Marshal.FinalReleaseComObject(native);
                }
                if(AtomicText.HasNonCloudReparseOrDirectory(fullPath,true))throw new IOException("Refusing to overwrite reparse-point or directory shortcut.");
                AtomicText.ReplaceFile(temp,fullPath);
            } finally {
                try{if(!AtomicText.HasNonCloudReparseOrDirectory(temp,true)&&File.Exists(temp))File.Delete(temp);}
                catch(IOException ex){SafeDiagnostic.Transition("startup","shortcut_tmp_cleanup:"+ex.GetType().Name);}
                catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("startup","shortcut_tmp_cleanup:"+ex.GetType().Name);}
            }
        }
        static bool TryReadApproval(string name,out byte[] approval) {
            approval=null;
            if(ApprovalReaderOverride!=null){approval=ApprovalReaderOverride(name);return true;}
            using(var key=Registry.CurrentUser.OpenSubKey(ApprovalRegistryPath))if(key!=null){object raw=key.GetValue(name);if(raw!=null&&!(raw is byte[]))return false;approval=raw as byte[];}
            return true;
        }
        static void ClearApproval(string name) {
            try {
                if(ApprovalClearOverride!=null){ApprovalClearOverride(name);return;}
                using(var key=Registry.CurrentUser.OpenSubKey(ApprovalRegistryPath,true))if(key!=null)key.DeleteValue(name,false);
            }catch(Exception ex){SafeDiagnostic.Transition("startup","approval_clear_error:"+Unwrap(ex).GetType().Name);}
        }
        public static string Describe(){
            int version;
            lock(CacheLock){version=stateVersion;double age=(DateTime.UtcNow-checkedAt).TotalSeconds;if(cached!=null&&age>=0&&age<5)return cached;}
            string result="无法确认";
            try{
                string dir=ResolveStartupDirectory();if(String.IsNullOrWhiteSpace(dir))result="无法确认";
                else{
                    string path=Path.Combine(dir,ShortcutFileName);
                    if(!File.Exists(path))result="未设置";
                    else{
                        string target,args;
                        ReadShortcut(path,out target,out args);
                        byte[] approval;
                        if(!TryReadApproval(ShortcutFileName,out approval))result="无法确认";
                        else result=Evaluate(target,args,ResolveExecutablePath(),approval);
                    }
                }
            }catch(Exception ex){SafeDiagnostic.Transition("startup","describe_error:"+Unwrap(ex).GetType().Name);result="无法确认";}
            lock(CacheLock){if(stateVersion==version){checkedAt=DateTime.UtcNow;cached=result;}}
            return result;
        }
        internal static bool TrySetEnabled(bool enable,out string status,out string message) {
            try {
                string dir=ResolveStartupDirectory();
                if(String.IsNullOrWhiteSpace(dir)){status="无法确认";message="无法定位 Windows 启动目录";return false;}
                string path=Path.Combine(dir,ShortcutFileName);
                if(enable) {
                    string exe=ResolveExecutablePath();
                    if(String.IsNullOrWhiteSpace(exe)||!File.Exists(exe)){InvalidateCache();status=Describe();message="未找到主程序可执行文件，无法开启开机自启";return false;}
                    bool shortcutExists=File.Exists(path);
                    byte[] approval;
                    bool approvalOk=TryReadApproval(ShortcutFileName,out approval);
                    if(!shortcutExists&&(!approvalOk||(approval!=null&&(approval.Length==0||(approval[0]!=2&&approval[0]!=6))))) {
                        // Orphan StartupApproved entry with no shortcut: clear stale registry state so user isn't deadlocked
                        ClearApproval(ShortcutFileName);
                        approvalOk=TryReadApproval(ShortcutFileName,out approval);
                    }
                    if(!approvalOk){status="无法确认";message="无法读取 Windows 启动应用状态，请检查任务管理器「启动应用」";return false;}
                    if(approval!=null&&(approval.Length==0||(approval[0]!=2&&approval[0]!=6))){
                        if(approval.Length>0&&(approval[0]==3||approval[0]==7)){status="Windows 已禁用";message="Windows 任务管理器已禁用此启动项，请到「任务管理器 → 启动应用」中重新启用";return false;}
                        status="无法确认";message="Windows 启动项状态异常，请先检查任务管理器「启动应用」";return false;
                    }
                    string fullExe=Path.GetFullPath(exe);
                    if(AtomicText.HasNonCloudReparseOrDirectory(dir,false))throw new IOException("Refusing to create startup shortcut in a reparse-point directory.");
                    Directory.CreateDirectory(dir);
                    WriteShortcut(path,fullExe);
                    InvalidateCache();status=Describe();
                    if(status=="已启用"){message="已开启开机自启（开机后将在托盘静默运行）";return true;}
                    message="启动快捷方式已写入，但当前状态为："+status;return false;
                } else {
                    if(AtomicText.HasNonCloudReparseOrDirectory(path,true))throw new IOException("Refusing to delete reparse-point or directory shortcut.");
                    if(File.Exists(path))File.Delete(path);
                    ClearApproval(ShortcutFileName);
                    InvalidateCache();status=Describe();
                    if(status=="未设置"){message="已关闭开机自启";return true;}
                    message="关闭开机自启后当前状态为："+status;return false;
                }
            }catch(Exception ex){
                Exception rootEx=Unwrap(ex);
                SafeDiagnostic.Transition("startup","toggle_error:"+rootEx.GetType().Name);
                InvalidateCache();status=Describe();
                message="切换开机自启失败，请检查启动目录权限";
                return false;
            }
        }
        static string ReadCompatLayerValue(string fullExe) {
            if(CompatLayerReaderOverride!=null)return CompatLayerReaderOverride(fullExe);
            try {
                using(var hkcu=Registry.CurrentUser.OpenSubKey(CompatLayersRegistryPath)){
                    object raw=hkcu==null?null:hkcu.GetValue(fullExe);
                    if(raw is string&&!String.IsNullOrWhiteSpace((string)raw))return (string)raw;
                }
            }catch(Exception ex){SafeDiagnostic.Transition("startup","compat_hkcu_err:"+Unwrap(ex).GetType().Name);}
            try {
                using(var hklm=Registry.LocalMachine.OpenSubKey(CompatLayersRegistryPath)){
                    object raw=hklm==null?null:hklm.GetValue(fullExe);
                    if(raw is string&&!String.IsNullOrWhiteSpace((string)raw))return (string)raw;
                }
            }catch(Exception ex){SafeDiagnostic.Transition("startup","compat_hklm_err:"+Unwrap(ex).GetType().Name);}
            return null;
        }
        internal static bool HasRunAsAdminCompatFlag(string exePath) {
            if(String.IsNullOrWhiteSpace(exePath))return false;
            string fullExe;
            try{fullExe=Path.GetFullPath(exePath);}catch(Exception){return false;}
            string raw=ReadCompatLayerValue(fullExe);
            if(String.IsNullOrWhiteSpace(raw))return false;
            string[] tokens=raw.Split(new[]{' ','\t'},StringSplitOptions.RemoveEmptyEntries);
            for(int i=0;i<tokens.Length;i++)if(String.Equals(tokens[i],"RUNASADMIN",StringComparison.OrdinalIgnoreCase))return true;
            return false;
        }
        internal static string DescribeWarning() {
            if(HasRunAsAdminCompatFlag(ResolveExecutablePath()))
                return "检测到程序已勾选「以管理员身份运行」，Windows 开机自启会静默跳过管理员程序；请右键程序属性 → 兼容性取消勾选";
            return null;
        }
        internal static bool TryRepairStaleShortcut() {
            try {
                if(Describe()!="目标失效")return false;
                string dir=ResolveStartupDirectory();
                string exe=ResolveExecutablePath();
                if(String.IsNullOrWhiteSpace(dir)||String.IsNullOrWhiteSpace(exe)||!File.Exists(exe))return false;
                string path=Path.Combine(dir,ShortcutFileName);
                if(!File.Exists(path))return false;
                string target,args;
                ReadShortcut(path,out target,out args);
                if(!String.IsNullOrEmpty(args)||String.IsNullOrWhiteSpace(target))return false;
                if(!String.Equals(Path.GetFileName(target),"AtkMouseBattery.exe",StringComparison.OrdinalIgnoreCase))return false;
                byte[] approval;
                if(!TryReadApproval(ShortcutFileName,out approval))return false;
                if(approval!=null&&(approval.Length==0||(approval[0]!=2&&approval[0]!=6)))return false;
                WriteShortcut(path,Path.GetFullPath(exe));
                InvalidateCache();
                return Describe()=="已启用";
            }catch(Exception ex){
                SafeDiagnostic.Transition("startup","repair_error:"+Unwrap(ex).GetType().Name);
                return false;
            }
        }
        internal static string Evaluate(string target,string args,string expected,byte[] approval){
            if(String.IsNullOrWhiteSpace(target)||String.IsNullOrWhiteSpace(expected))return "目标失效";
            try{if(!File.Exists(target)||!String.Equals(Path.GetFullPath(target),Path.GetFullPath(expected),StringComparison.OrdinalIgnoreCase)||!String.IsNullOrEmpty(args))return "目标失效";}catch(Exception){return "目标失效";}
            if(approval!=null){if(approval.Length==0||approval[0]!=2&&approval[0]!=3&&approval[0]!=6&&approval[0]!=7)return "无法确认";if(approval[0]==3||approval[0]==7)return "Windows 已禁用";}return "已启用";
        }
    }
}
