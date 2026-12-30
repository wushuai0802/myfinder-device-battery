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

namespace AtkBattery {
    // Reporting only: do not use manifest-independent versions for feature gates.
    internal static class WindowsVersion {
        [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct RtlVersionInfo {
            internal uint Size,Major,Minor,Build,Platform;
            [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] internal string ServicePack;
        }
        [DllImport("ntdll.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int RtlGetVersion(ref RtlVersionInfo version);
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
    // Executables opened straight out of an archive preview live in throw-away folders that vanish
    // once the archiver closes. Ordinary extracted folders (Downloads, Desktop, D:\Tools...) are fine.
    internal static class TransientLocation {
        internal static Func<string,bool> Override {get;set;}
        static readonly string[] Markers={
            @"\appdata\local\temp\",@"\windows\temp\",@"\inetcache\",@"\temporary internet files\",@"\content.ie5\"
        };
        // Archiver preview folders even when %TEMP% is redirected: 7zO1A2B3C4, Rar$EXa1234.5678, wz9f3a, Bandizip/360zip/HaoZip/PeaZip.
        static readonly Regex ArchivePreview=new Regex(@"\\temp\\(?:7z[a-z][0-9a-f]{4,}|rar\$[a-z]{2,4}[0-9]+(?:\.[0-9]+)?|wz[0-9a-f]{2,}|bandizip|360zip|haozip|peazip)[^\\]*\\",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        internal static bool IsTransient(string executablePath){
            if(Override!=null)return Override(executablePath);
            return IsTransient(executablePath,SafeTempPath());
        }
        internal static bool IsTransient(string executablePath,string tempDirectory){
            if(String.IsNullOrWhiteSpace(executablePath))return false;
            string full;
            try{full=Path.GetFullPath(executablePath.Trim());}catch(Exception){return false;}
            string probe=full.Replace('/','\\');
            if(!probe.EndsWith("\\",StringComparison.Ordinal))probe+="\\";
            if(!String.IsNullOrWhiteSpace(tempDirectory)){
                try{
                    string temp=Path.GetFullPath(tempDirectory.Trim()).Replace('/','\\').TrimEnd('\\')+"\\";
                    if(probe.StartsWith(temp,StringComparison.OrdinalIgnoreCase))return true;
                }catch(Exception ex){SafeDiagnostic.Transition("transient_path","temp_invalid:"+ex.GetType().Name);}
            }
            for(int i=0;i<Markers.Length;i++)if(probe.IndexOf(Markers[i],StringComparison.OrdinalIgnoreCase)>=0)return true;
            return ArchivePreview.IsMatch(probe);
        }
        static string SafeTempPath(){try{return Path.GetTempPath();}catch(Exception){return null;}}
    }
    internal static class AtomicText {
        const uint MoveFileReplaceExisting=0x1;
        [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode,ExactSpelling=true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool MoveFileExW(string existingFileName,string newFileName,uint flags);
        static bool IsDeterministicAccessDenied(string destinationPath){
            try{
                if(Directory.Exists(destinationPath))return true;
                if(File.Exists(destinationPath)&&(File.GetAttributes(destinationPath)&FileAttributes.ReadOnly)!=0)return true;
            }catch(IOException){return false;}
            catch(UnauthorizedAccessException){return false;}
            return false;
        }
        internal static void ReplaceFile(string sourcePath,string destinationPath){
            if(String.IsNullOrEmpty(sourcePath))throw new ArgumentNullException("sourcePath");
            if(String.IsNullOrEmpty(destinationPath))throw new ArgumentNullException("destinationPath");
            string fullSource=Path.GetFullPath(sourcePath);
            string fullDestination=Path.GetFullPath(destinationPath);
            int[] backoffMs={4,8,16,32};
            int error=0;
            for(int attempt=0;;attempt++){
                if(MoveFileExW(fullSource,fullDestination,MoveFileReplaceExisting))return;
                error=Marshal.GetLastWin32Error();
                bool transient=(error==5||error==32)&&!IsDeterministicAccessDenied(fullDestination);
                if(!transient||attempt>=backoffMs.Length)break;
                Thread.Sleep(backoffMs[attempt]);
            }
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
            string dir=Path.GetDirectoryName(full);
            if(!String.IsNullOrEmpty(dir))Directory.CreateDirectory(dir);
            string temp=full+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{File.WriteAllText(temp,text,new UTF8Encoding(false));ReplaceFile(temp,full);}
            finally{try{if(File.Exists(temp))File.Delete(temp);}catch(IOException ex){SafeDiagnostic.Transition("atomic_text","temp_cleanup_"+ex.GetType().Name);}catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("atomic_text","temp_cleanup_"+ex.GetType().Name);}}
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
        sealed class Item {internal string Text;internal int Retries;internal Action Saved;internal Item(string text,Action saved){Text=text;Saved=saved;}}
        readonly object gate=new object();
        readonly Dictionary<string,Item> pending=new Dictionary<string,Item>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string,string> written=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string,SnapshotHealth> health=new Dictionary<string,SnapshotHealth>(StringComparer.OrdinalIgnoreCase);
        readonly Action<string,string> write;
        readonly ManualResetEvent idle=new ManualResetEvent(true);
        string writingPath;bool running,disposed,idleDisposed;int flushWaiters;
        internal SnapshotWriter(Action<string,string> writer=null){write=writer??AtomicText.Write;}
        internal void Enqueue(string path,string text){Enqueue(path,text,null);}
        // "saved" runs once this exact text is on disk, on the writer thread and outside the lock. A newer
        // text replaces it, so only the last queued version is ever acknowledged.
        internal void Enqueue(string path,string text,Action saved){if(String.IsNullOrWhiteSpace(path))return;bool stored=false;lock(gate){
            if(disposed||!health.ContainsKey(path)&&health.Count>=16)return;
            if(!health.ContainsKey(path))health[path]=new SnapshotHealth();
            string old;
            // A previous committed A cannot suppress a new A while B is in flight.
            if(!String.Equals(writingPath,path,StringComparison.OrdinalIgnoreCase)&&written.TryGetValue(path,out old)&&old==text&&!pending.ContainsKey(path)&&String.IsNullOrEmpty(health[path].ErrorCode))stored=true;
            else pending[path]=new Item(text,saved);
            if(!stored&&!running){
                running=true;
                idle.Reset();
                try{ThreadPool.QueueUserWorkItem(delegate{Run();});}
                catch(Exception ex){running=false;idle.Set();SafeDiagnostic.Transition("snapshot_writer","queue_error:"+ex.GetType().Name);}
            }
        }if(stored)Acknowledge(saved);}
        static void Acknowledge(Action saved){if(saved!=null)try{saved();}catch(Exception ex){SafeDiagnostic.Transition("snapshot_writer","saved_callback:"+ex.GetType().Name);}}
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
            if(failure==null)Acknowledge(item.Saved);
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
        public void Dispose(){Close(2000);}
        // False when queued writes were still running at the deadline.
        internal bool Close(int milliseconds){
            lock(gate){if(disposed)return idleDisposed||!running;disposed=true;}
            bool drained=Flush(milliseconds);
            bool disposeIdle=false;
            lock(gate){if(!running&&flushWaiters==0&&!idleDisposed){idleDisposed=true;disposeIdle=true;}}
            if(disposeIdle)idle.Dispose();
            return drained;
        }
    }
    internal static class SafeDiagnostic {
        const int MaxCategories=256;
        static readonly object gate=new object();static readonly Dictionary<string,string> last=new Dictionary<string,string>();
        static bool IsReparse(string filePath){try{return File.Exists(filePath)&&(File.GetAttributes(filePath)&FileAttributes.ReparsePoint)!=0&&!AdaptationEvidence.IsCloudPlaceholderReparsePoint(filePath);}catch(Exception){return true;}}
        static bool IsBidiOrLineSeparator(char c){return c=='\u061C'||c=='\u200E'||c=='\u200F'||c=='\u2028'||c=='\u2029'||(c>='\u202A'&&c<='\u202E')||(c>='\u2066'&&c<='\u2069');}
        static string ClampMessage(string value,int maxLen){if(String.IsNullOrEmpty(value)||value.Length<=maxLen)return value??"";int cut=maxLen;if(cut>0&&Char.IsHighSurrogate(value[cut-1]))cut--;return value.Substring(0,cut);}
        internal static string Clean(string value){
            value=AdaptationEvidence.RedactSensitiveTokens(value??"");
            try{
                value=Regex.Replace(
                    value,
                    @"(?i)(?:(?<![A-Za-z0-9_])[a-z]:[\\/]|\\\\|(?:hid|usb|bthenum|bthledevice)[\\#])(?:[^\r\n""'|\s]| (?!(?:[A-Za-z][A-Za-z0-9+.-]*://|\\\\|[A-Za-z]:[\\/]))[^\r\n""'|\s]*[\\/])*",
                    "[path]",
                    RegexOptions.CultureInvariant,
                    TimeSpan.FromSeconds(1));
                value=Regex.Replace(value,@"(?i)\b(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}\b","[device]",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
            }catch(RegexMatchTimeoutException){
                return "[redacted]";
            }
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
        internal static string FormatUnhandledException(Exception ex){
            string raw=ex==null?"(null)":(ex.GetType().FullName+": "+ex.Message+" | "+(ex.StackTrace??""));
            return ClampMessage(Clean(raw),1800);
        }
        static void AppendLogLineUnsafe(string category,string message,int maxLen){
            string dataDir=DeviceSettings.DataDirectory;
            string path=Path.Combine(dataDir,"diagnostics.log");
            if(ReadingCache.HasReparsePointInPath(dataDir)||ReadingCache.HasReparsePointInPath(path))return;
            Directory.CreateDirectory(dataDir);
            if(ReadingCache.HasReparsePointInPath(path)||IsReparse(path))return;
            if(File.Exists(path)&&new FileInfo(path).Length>1048576){
                string two=path+".2",one=path+".1";
                if(IsReparse(two)||IsReparse(one))return;
                if(File.Exists(two))File.Delete(two);
                if(File.Exists(one))File.Move(one,two);
                File.Move(path,one);
            }
            File.AppendAllText(path,DateTime.UtcNow.ToString("o")+" "+category+" "+ClampMessage(message,maxLen)+Environment.NewLine,new UTF8Encoding(false));
        }
        internal static void LogUnhandled(string kind,Exception ex){
            string category=String.IsNullOrWhiteSpace(kind)?"unhandled":Clean(kind);
            string message=FormatUnhandledException(ex);
            lock(gate){
                try{AppendLogLineUnsafe(category,message,1800);}
                catch(Exception logEx){System.Diagnostics.Debug.WriteLine("SafeDiagnostic.LogUnhandled: "+logEx.GetType().Name);}
            }
        }
        internal static void Transition(string category,string state){category=String.IsNullOrWhiteSpace(category)?"general":Clean(category);state=Clean(state);lock(gate){string old;if(last.TryGetValue(category,out old)&&old==state)return;if(!last.ContainsKey(category)&&last.Count>=MaxCategories)last.Clear();last[category]=state;
            try{AppendLogLineUnsafe(category,state,320);}catch(IOException ex){System.Diagnostics.Debug.WriteLine("SafeDiagnostic: "+ex.GetType().Name);}catch(UnauthorizedAccessException ex){System.Diagnostics.Debug.WriteLine("SafeDiagnostic: "+ex.GetType().Name);}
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
        internal static Func<string,string> TargetVersionReaderOverride {get;set;}
        internal static Func<string,bool> InstallReceiptOverride {get;set;}
        internal static Func<string> CurrentVersionOverride {get;set;}
        // Windows StartupApproved: odd first byte (0x03, 0x07...) means the user disabled the entry.
        internal static bool IsDisabledApproval(byte[] approval){return approval!=null&&approval.Length>0&&(approval[0]&1)!=0;}
        internal static bool HasDisabledApproval(){
            try{byte[] approval;return TryReadApproval(ShortcutFileName,out approval)&&IsDisabledApproval(approval);}
            catch(Exception ex){SafeDiagnostic.Transition("startup","approval_read_error:"+Unwrap(ex).GetType().Name);return false;}
        }
        static string ReadTargetVersion(string target){
            if(TargetVersionReaderOverride!=null)return TargetVersionReaderOverride(target);
            try{var info=System.Diagnostics.FileVersionInfo.GetVersionInfo(target);return info==null?null:info.ProductVersion;}catch(Exception){return null;}
        }
        internal static string ResolveSlotLauncherPath(string currentExe){
            try{
                if(String.IsNullOrWhiteSpace(currentExe))return null;
                string exeDir=Path.GetDirectoryName(Path.GetFullPath(currentExe));
                if(String.IsNullOrEmpty(exeDir))return null;
                string payloadRoot=Path.GetDirectoryName(exeDir);
                string installRoot,slotName;
                if(!UpdateProcess.TryResolveSlotRoot(payloadRoot,out installRoot,out slotName))return null;
                string launcher=Path.Combine(installRoot,"MyFinder Device Battery.exe");
                if(!File.Exists(launcher)||ReadingCache.HasReparsePointInPath(launcher)||(File.GetAttributes(launcher)&FileAttributes.ReparsePoint)!=0)return null;
                return Path.GetFullPath(launcher);
            }catch(Exception ex){
                SafeDiagnostic.Transition("startup","slot_launcher_resolve:"+ex.GetType().Name);
                return null;
            }
        }
        // A live shortcut target that is a fixed install (matching install receipt) or a same-or-newer
        // build must never be silently re-pointed at another (portable/temporary) copy.
        internal static bool IsProtectedTarget(string target,string currentExe){
            try{
                if(String.IsNullOrWhiteSpace(target)||!File.Exists(target))return false;
                if(!String.IsNullOrWhiteSpace(currentExe)&&String.Equals(Path.GetFullPath(target),Path.GetFullPath(currentExe),StringComparison.OrdinalIgnoreCase))return false;
                string targetFull=Path.GetFullPath(target);
                if(String.Equals(Path.GetFileName(targetFull),"MyFinder Device Battery.exe",StringComparison.OrdinalIgnoreCase)){
                    string targetDir=Path.GetDirectoryName(targetFull);
                    if(!String.IsNullOrEmpty(targetDir)&&File.Exists(Path.Combine(targetDir,"current.json"))){
                        string receiptPath=Path.Combine(DeviceSettings.DataDirectory,"install.json");
                        if(File.Exists(receiptPath)&&!ReadingCache.HasReparsePointInPath(receiptPath)&&(File.GetAttributes(receiptPath)&FileAttributes.ReparsePoint)==0){
                            var props=UpdateJson.Read<Dictionary<string,object>>(UpdateJson.ReadBytes(receiptPath,2097152),true);
                            object locObj;
                            if(props.TryGetValue("InstallDirectory",out locObj)&&locObj is string&&!String.IsNullOrWhiteSpace((string)locObj)&&Path.IsPathRooted((string)locObj)&&Path.GetFullPath((string)locObj).TrimEnd('\\').Equals(targetDir.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase)){
                                return true;
                            }
                        }
                    }
                }
                bool receipt=InstallReceiptOverride!=null?InstallReceiptOverride(target):UpdateProcess.HasMatchingStableReceipt(target,DeviceSettings.DataDirectory);
                if(receipt)return true;
                UpdateVersion targetVersion,currentVersion;
                string current=CurrentVersionOverride!=null?CurrentVersionOverride():AppRuntime.Version;
                if(!UpdateVersion.TryParse((ReadTargetVersion(target)??"").Trim(),out targetVersion)||!UpdateVersion.TryParse((current??"").Trim(),out currentVersion))return false;
                return targetVersion.CompareTo(currentVersion)>=0;
            }catch(Exception ex){SafeDiagnostic.Transition("startup","protected_target_error:"+Unwrap(ex).GetType().Name);return false;}
        }
        static bool ExistingShortcutIsProtected(string path,string currentExe){
            if(!File.Exists(path))return false;
            string target,args;
            try{ReadShortcut(path,out target,out args);}catch(Exception){return false;}
            return IsProtectedTarget(target,currentExe);
        }
        internal static void InvalidateCache(){lock(CacheLock){cached=null;System.Threading.Interlocked.Increment(ref stateVersion);}}
        internal static bool IsEnabled(){return Describe()=="已启用";}
        static string ResolveStartupDirectory(){return StartupDirectoryOverride!=null?StartupDirectoryOverride():Environment.GetFolderPath(Environment.SpecialFolder.Startup);}
        static string ResolveExecutablePath(){return ExecutablePathOverride!=null?ExecutablePathOverride():Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"AtkMouseBattery.exe");}
        static Exception Unwrap(Exception ex){var tie=ex as TargetInvocationException;return tie!=null&&tie.InnerException!=null?tie.InnerException:ex;}
        static void ReadShortcut(string path,out string target,out string args) {
            string fullPath=Path.GetFullPath(path);
            FileAttributes attributes=File.GetAttributes(fullPath);
            if((attributes&FileAttributes.Directory)!=0||((attributes&FileAttributes.ReparsePoint)!=0&&!AdaptationEvidence.IsCloudPlaceholderReparsePoint(fullPath)))throw new IOException("Refusing to load reparse-point or directory shortcut.");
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
            string launcher=ResolveSlotLauncherPath(fullExe);
            string shortcutTarget=!String.IsNullOrEmpty(launcher)?launcher:fullExe;
            string shortcutArgs=!String.IsNullOrEmpty(launcher)?"--silent":"";
            object native=new ShellLink();
            try {
                var link=(IShellLinkW)native;
                link.SetPath(shortcutTarget);
                link.SetArguments(shortcutArgs);
                link.SetWorkingDirectory(Path.GetDirectoryName(shortcutTarget)??"");
                link.SetDescription("MyFinder Device Battery - start quietly at login.");
                link.SetShowCmd(1);
                link.SetIconLocation(shortcutTarget,0);
                ((IPersistFile)native).Save(Path.GetFullPath(path),true);
            } finally {
                if(Marshal.IsComObject(native))Marshal.FinalReleaseComObject(native);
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
                    if(TransientLocation.IsTransient(exe)){InvalidateCache();status=Describe();message="当前程序运行在临时目录或压缩包预览中，请先解压到固定文件夹后再开启开机自启";return false;}
                    bool shortcutExists=File.Exists(path);
                    if(ExistingShortcutIsProtected(path,exe)){InvalidateCache();status=Describe();message="开机自启已指向已安装或更新版本的程序，未改写；如需改用当前副本，请先关闭再重新开启";return false;}
                    byte[] approval;
                    bool approvalOk=TryReadApproval(ShortcutFileName,out approval);
                    if(!shortcutExists&&(!approvalOk||(approval!=null&&!IsDisabledApproval(approval)&&(approval.Length==0||(approval[0]!=2&&approval[0]!=6))))) {
                        // Orphan malformed StartupApproved entry with no shortcut: clear it so the user isn't deadlocked.
                        // A user's explicit disable (odd byte) is never cleared here.
                        ClearApproval(ShortcutFileName);
                        approvalOk=TryReadApproval(ShortcutFileName,out approval);
                    }
                    if(!approvalOk){status="无法确认";message="无法读取 Windows 启动应用状态，请检查任务管理器「启动应用」";return false;}
                    if(!shortcutExists&&IsDisabledApproval(approval)){
                        // Recreate the entry so it is visible again in Task Manager, but keep the user's disable record.
                        string orphanExe=Path.GetFullPath(exe);
                        Directory.CreateDirectory(dir);
                        WriteShortcut(path,orphanExe);
                        InvalidateCache();status=Describe();
                        message="Windows 任务管理器已禁用此启动项，请到「任务管理器 → 启动应用」中重新启用";return false;
                    }
                    if(approval!=null&&(approval.Length==0||(approval[0]!=2&&approval[0]!=6))){
                        if(approval.Length>0&&(approval[0]==3||approval[0]==7)){status="Windows 已禁用";message="Windows 任务管理器已禁用此启动项，请到「任务管理器 → 启动应用」中重新启用";return false;}
                        status="无法确认";message="Windows 启动项状态异常，请先检查任务管理器「启动应用」";return false;
                    }
                    string fullExe=Path.GetFullPath(exe);
                    Directory.CreateDirectory(dir);
                    WriteShortcut(path,fullExe);
                    InvalidateCache();status=Describe();
                    if(status=="已启用"){message="已开启开机自启（开机后将在托盘静默运行）";return true;}
                    message="启动快捷方式已写入，但当前状态为："+status;return false;
                } else {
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
                if(TransientLocation.IsTransient(exe))return false;
                string path=Path.Combine(dir,ShortcutFileName);
                if(!File.Exists(path))return false;
                string target,args;
                ReadShortcut(path,out target,out args);
                if(!String.IsNullOrEmpty(args)||String.IsNullOrWhiteSpace(target))return false;
                if(IsProtectedTarget(target,exe))return false;
                if(!String.Equals(Path.GetFileName(target),"AtkMouseBattery.exe",StringComparison.OrdinalIgnoreCase)&&!String.Equals(Path.GetFileName(target),"MyFinder Device Battery.exe",StringComparison.OrdinalIgnoreCase))return false;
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
            try{
                if(!File.Exists(target))return "目标失效";
                string targetFull=Path.GetFullPath(target);
                string expectedFull=Path.GetFullPath(expected);
                bool matchesDirect=String.Equals(targetFull,expectedFull,StringComparison.OrdinalIgnoreCase)&&String.IsNullOrEmpty(args);
                bool matchesLauncher=false;
                if(!matchesDirect){
                    string launcher=ResolveSlotLauncherPath(expected);
                    matchesLauncher=!String.IsNullOrEmpty(launcher)&&String.Equals(targetFull,Path.GetFullPath(launcher),StringComparison.OrdinalIgnoreCase)&&(String.Equals(args,"--silent",StringComparison.Ordinal)||String.Equals(args,"--quiet",StringComparison.Ordinal));
                }
                if(!matchesDirect&&!matchesLauncher)return "目标失效";
            }catch(Exception){return "目标失效";}
            if(approval!=null){if(approval.Length==0||approval[0]!=2&&approval[0]!=3&&approval[0]!=6&&approval[0]!=7)return "无法确认";if(approval[0]==3||approval[0]==7)return "Windows 已禁用";}return "已启用";
        }
    }
}
