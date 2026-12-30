using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace AtkBattery {
    [DataContract] internal sealed class UpdateHealthRecord {
        internal const string FileName="update-health.json";
        [DataMember(Name="schema")] public int Schema {get;set;}
        [DataMember(Name="pid")] public int Pid {get;set;}
        [DataMember(Name="version")] public string Version {get;set;}
        [DataMember(Name="executablePath")] public string ExecutablePath {get;set;}
        [DataMember(Name="uiLoopAlive")] public bool UiLoopAlive {get;set;}
        [DataMember(Name="engineReady")] public bool EngineReady {get;set;}
        [DataMember(Name="deviceCount")] public int DeviceCount {get;set;}
        [DataMember(Name="bootToken",EmitDefaultValue=false)] public string BootToken {get;set;}
        [DataMember(Name="processStartTimeUtc",EmitDefaultValue=false)] public string ProcessStartTimeUtc {get;set;}
        [DataMember(Name="confirmedAtUtc")] public string ConfirmedAtUtc {get;set;}
    }

    internal static class UpdateHealthHandshake {
        internal const int DefaultGraceMilliseconds=25000;
        internal static string HealthPath(string dataDirectory){
            return Path.Combine(dataDirectory,UpdateHealthRecord.FileName);
        }
        internal static bool WriteConfirmed(string dataDirectory,int pid,string executablePath,string version,bool uiLoopAlive,bool engineReady,int deviceCount,string bootToken=null,bool includeProcessStartTime=true){
            if(String.IsNullOrWhiteSpace(dataDirectory)||pid<=0||String.IsNullOrWhiteSpace(executablePath)||String.IsNullOrWhiteSpace(version))return false;
            if(!uiLoopAlive||!engineReady)return false;
            try{
                string path=HealthPath(dataDirectory);
                UpdatePaths.NoLinks(path);
                string procStartUtc=null;
                if(includeProcessStartTime){
                    try{using(var self=Process.GetCurrentProcess()){procStartUtc=self.StartTime.ToUniversalTime().ToString("o");}}
                    catch(Exception ex){SafeDiagnostic.Transition("update_health","start_time:"+ex.GetType().Name);}
                }
                var record=new UpdateHealthRecord {
                    Schema=1,
                    Pid=pid,
                    Version=version.Trim(),
                    ExecutablePath=Path.GetFullPath(executablePath).TrimEnd('\\','/'),
                    UiLoopAlive=true,
                    EngineReady=true,
                    DeviceCount=Math.Max(0,deviceCount),
                    BootToken=String.IsNullOrWhiteSpace(bootToken)?null:bootToken.Trim(),
                    ProcessStartTimeUtc=procStartUtc,
                    ConfirmedAtUtc=DateTime.UtcNow.ToString("o")
                };
                AtomicText.Write(path,UpdateJson.Text(record));
                return true;
            }catch(Exception ex){
                SafeDiagnostic.Transition("update_health","write_failed:"+ex.GetType().Name);
                return false;
            }
        }
        internal static UpdateHealthRecord TryRead(string dataDirectory){
            if(String.IsNullOrWhiteSpace(dataDirectory))return null;
            try{
                string path=HealthPath(dataDirectory);
                if(!File.Exists(path))return null;
                UpdatePaths.NoLinks(path);
                var record=UpdateJson.ReadFile<UpdateHealthRecord>(path,65536);
                if(record==null||record.Schema!=1||record.Pid<=0)return null;
                return record;
            }catch(Exception ex){
                SafeDiagnostic.Transition("update_health","read_failed:"+ex.GetType().Name);
                return null;
            }
        }
        internal static bool IsValid(UpdateHealthRecord record,string expectedExecutable,string expectedVersion,int expectedPid,string expectedBootToken=null){
            if(record==null||record.Schema!=1||!record.UiLoopAlive||!record.EngineReady)return false;
            if(record.Pid!=expectedPid||!String.Equals(record.Version,expectedVersion,StringComparison.Ordinal))return false;
            if(String.IsNullOrWhiteSpace(record.ExecutablePath)||String.IsNullOrWhiteSpace(expectedExecutable))return false;
            string actualExe=Path.GetFullPath(record.ExecutablePath).TrimEnd('\\','/');
            string targetExe=Path.GetFullPath(expectedExecutable).TrimEnd('\\','/');
            if(!String.Equals(actualExe,targetExe,StringComparison.OrdinalIgnoreCase))return false;
            if(!String.IsNullOrWhiteSpace(expectedBootToken)&&!String.Equals(record.BootToken,expectedBootToken,StringComparison.Ordinal))return false;
            return true;
        }
        // 空载 IPC ready 探针：直接向 engine/server.py 发送 {"command":"ready"}，绝不枚举或打开硬件，允许 0 台设备。
        internal static bool ProbePythonEngineReady(string installRoot,int timeoutMilliseconds=20000){
            if(String.IsNullOrWhiteSpace(installRoot))return false;
            string engineRoot=Path.Combine(installRoot,"engine");
            string pythonExe=Path.Combine(engineRoot,"runtime","python.exe");
            string serverPy=Path.Combine(engineRoot,"server.py");
            if(!File.Exists(pythonExe)||!File.Exists(serverPy))return false;
            Process proc=null;
            try{
                UpdatePaths.NoLinks(pythonExe);
                UpdatePaths.NoLinks(serverPy);
                var info=new ProcessStartInfo(pythonExe,"-I -B -u "+UpdateProcess.Quote(serverPy)) {
                    WorkingDirectory=engineRoot,
                    UseShellExecute=false,
                    CreateNoWindow=true,
                    WindowStyle=ProcessWindowStyle.Hidden,
                    RedirectStandardInput=true,
                    RedirectStandardOutput=true,
                    RedirectStandardError=true,
                    StandardOutputEncoding=Encoding.UTF8,
                    StandardErrorEncoding=Encoding.UTF8
                };
                proc=Process.Start(info);
                if(proc==null)return false;
                proc.ErrorDataReceived+=delegate{};
                proc.BeginErrorReadLine();
                byte[] cmd=Encoding.ASCII.GetBytes("{\"command\":\"ready\",\"requestId\":1,\"generation\":1}\n");
                proc.StandardInput.BaseStream.Write(cmd,0,cmd.Length);
                proc.StandardInput.BaseStream.Flush();
                var readTask=proc.StandardOutput.ReadLineAsync();
                int budget=Math.Max(1000,Math.Min(DefaultGraceMilliseconds,timeoutMilliseconds));
                if(!readTask.Wait(budget))return false;
                string line=readTask.Result;
                if(String.IsNullOrWhiteSpace(line)||line.Length>524288)return false;
                var obj=UpdateJson.Read<Dictionary<string,object>>(Encoding.UTF8.GetBytes(line),true);
                if(obj==null)return false;
                object schemaObj,readyObj,errorObj;
                if(!obj.TryGetValue("schema",out schemaObj)||Convert.ToInt32(schemaObj)!=2)return false;
                if(!obj.TryGetValue("ready",out readyObj)||!(readyObj is bool)||!(bool)readyObj)return false;
                if(obj.TryGetValue("error",out errorObj)&&errorObj is string&&!String.IsNullOrEmpty((string)errorObj))return false;
                return true;
            }catch(Exception ex){
                SafeDiagnostic.Transition("update_health","engine_ready_probe:"+ex.GetType().Name);
                return false;
            }finally{
                if(proc!=null){
                    try{proc.StandardInput.BaseStream.Close();}catch(Exception ex){SafeDiagnostic.Transition("update_health","probe_stdin_close:"+ex.GetType().Name);}
                    try{if(!proc.HasExited&&!proc.WaitForExit(3000)){proc.Kill();proc.WaitForExit(2000);}}catch(Exception ex){SafeDiagnostic.Transition("update_health","probe_exit:"+ex.GetType().Name);}
                    proc.Dispose();
                }
            }
        }
    }

    internal sealed class UpdateProcess:IUpdateInstaller {
        internal static readonly Regex SlotDirRegex=new Regex(@"\Aapp-(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-beta\.(0|[1-9][0-9]*))?\z",RegexOptions.CultureInvariant);
        internal static bool TryResolveSlotRoot(string payloadRoot,out string installRoot,out string slotName){
            installRoot=payloadRoot;slotName=null;
            if(String.IsNullOrWhiteSpace(payloadRoot))return false;
            try{
                string full=Path.GetFullPath(payloadRoot).TrimEnd('\\','/');
                string leaf=Path.GetFileName(full);
                if(String.IsNullOrEmpty(leaf)||!SlotDirRegex.IsMatch(leaf))return false;
                string parent=Path.GetDirectoryName(full);
                if(String.IsNullOrEmpty(parent))return false;
                UpdatePaths.NoLinks(parent);
                if(!File.Exists(Path.Combine(parent,"current.json"))&&!File.Exists(Path.Combine(parent,".myfinder-device-battery-install.json")))return false;
                installRoot=parent;
                slotName=leaf;
                return true;
            }catch(Exception ex){
                SafeDiagnostic.Transition("update_process","slot_resolve_skip:"+ex.GetType().Name);
                return false;
            }
        }
        readonly string executable,dataDirectory,payloadRoot,root;
        internal UpdateProcess(string exe,string data){
            if(String.IsNullOrWhiteSpace(exe))throw new ArgumentException("Executable path is required.","exe");
            if(String.IsNullOrWhiteSpace(data))throw new ArgumentException("Data directory is required.","data");
            executable=Path.GetFullPath(exe);dataDirectory=Path.GetFullPath(data);
            string exeDir=Path.GetDirectoryName(executable);
            payloadRoot=String.IsNullOrEmpty(exeDir)?null:Path.GetDirectoryName(exeDir);
            string resolvedRoot,unusedSlot;
            TryResolveSlotRoot(payloadRoot,out resolvedRoot,out unusedSlot);
            root=resolvedRoot;
        }
        internal string InstallDirectory {get{return root;}}
        internal static string Quote(string value){
            if(value==null||value.IndexOf('\0')>=0)throw new ArgumentException("Invalid update argument.");
            var result=new StringBuilder("\"");int slashes=0;
            foreach(char c in value){if(c=='\\'){slashes++;continue;}if(c=='"')result.Append('\\',slashes*2+1);else result.Append('\\',slashes);result.Append(c);slashes=0;}result.Append('\\',slashes*2);return result.Append('"').ToString();
        }
        internal static ProcessStartInfo HelperStartInfo(string script,IEnumerable<string> arguments){
            string system=Environment.GetFolderPath(Environment.SpecialFolder.System);
            var info=new ProcessStartInfo(Path.Combine(system,@"WindowsPowerShell\v1.0\powershell.exe"));
            var command=new StringBuilder("-NoProfile -ExecutionPolicy Bypass -File "+Quote(Path.GetFullPath(script)));
            foreach(string arg in arguments)command.Append(' ').Append(Quote(arg));
            info.Arguments=command.ToString();info.UseShellExecute=false;info.CreateNoWindow=true;info.WindowStyle=ProcessWindowStyle.Hidden;
            // Windows PowerShell must discover its own modules, even when the app came from pwsh.
            info.EnvironmentVariables.Remove("PSModulePath");return info;
        }
        internal static bool HasMatchingStableReceipt(string executablePath,string dataDirectory){
            try{
                if(String.IsNullOrWhiteSpace(executablePath)||String.IsNullOrWhiteSpace(dataDirectory))return false;
                string exe=Path.GetFullPath(executablePath);
                string outputs=Path.GetDirectoryName(exe);
                if(String.IsNullOrEmpty(outputs))return false;
                string payloadDir=Path.GetDirectoryName(outputs);
                if(String.IsNullOrEmpty(payloadDir))return false;
                string installRoot,slotName;
                bool isSlot=TryResolveSlotRoot(payloadDir,out installRoot,out slotName);
                if(String.IsNullOrEmpty(installRoot))return false;
                if(!File.Exists(Path.Combine(payloadDir,@"scripts\Apply-Update.ps1")))return false;
                string receipt=Path.Combine(dataDirectory,"install.json");
                if(!File.Exists(receipt)||!File.Exists(Path.Combine(installRoot,".myfinder-device-battery-install.json")))return false;
                if(isSlot&&!File.Exists(Path.Combine(installRoot,"current.json")))return false;
                UpdatePaths.NoLinks(receipt);
                var properties=UpdateJson.Read<Dictionary<string,object>>(UpdateJson.ReadBytes(receipt,2097152),true);
                string location=null,recordedExe=null;int matches=0;
                foreach(var property in properties){
                    if(property.Key.Equals("InstallDirectory",StringComparison.OrdinalIgnoreCase)){location=property.Value as string;matches++;}
                    else if(property.Key.Equals("ExecutablePath",StringComparison.OrdinalIgnoreCase)){recordedExe=property.Value as string;}
                }
                if(matches!=1||String.IsNullOrWhiteSpace(location)||!Path.IsPathRooted(location)||!Path.GetFullPath(location).TrimEnd('\\').Equals(installRoot.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase))return false;
                if(isSlot&&!String.IsNullOrWhiteSpace(recordedExe)&&!Path.GetFullPath(recordedExe).TrimEnd('\\').Equals(exe.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase))return false;
                return true;
            }catch(Exception){return false;}
        }
        internal Func<ProcessStartInfo,Process> ProcessStarter;
        public bool IsStable(CancellationToken token){
            token.ThrowIfCancellationRequested();
            if(String.IsNullOrEmpty(payloadRoot))return false;
            string scriptsDir=Path.Combine(payloadRoot,"scripts");
            string script=Path.Combine(scriptsDir,"Apply-Update.ps1");
            try{
                UpdatePaths.NoLinks(scriptsDir);
                foreach(string name in HelperScriptNames){
                    string helperPath=Path.Combine(scriptsDir,name);
                    if(!File.Exists(helperPath))return false;
                    UpdatePaths.NoLinks(helperPath);
                }
                VerifyInstalledHelperScripts(payloadRoot);
            }catch(Exception ex){SafeDiagnostic.Transition("update_process","stable_integrity_reject:"+ex.GetType().Name);return false;}
            // Negative prefilter only: ordinary portable copies never start even a probe process.
            // A matching location still requires the installer's complete receipt/marker decision.
            if(!HasMatchingStableReceipt(executable,dataDirectory))return false;
            var info=HelperStartInfo(script,new[]{"-Probe","-ExecutablePath",executable,"-DataDirectory",dataDirectory});info.RedirectStandardOutput=true;
            try{
                using(var process=ProcessStarter!=null?ProcessStarter(info):Process.Start(info)){
                    if(process==null)return false;
                    var read=process.StandardOutput.ReadToEndAsync();var clock=Stopwatch.StartNew();
                    while(!process.WaitForExit(100)){
                        if(token.IsCancellationRequested||clock.Elapsed.TotalSeconds>30){
                            try{process.Kill();process.WaitForExit(1000);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("update_process","timeout_kill:"+ex.GetType().Name);}catch(System.ComponentModel.Win32Exception ex){SafeDiagnostic.Transition("update_process","timeout_kill:"+ex.GetType().Name);}
                            token.ThrowIfCancellationRequested();return false;
                        }
                    }
                    return read.Wait(1000)&&process.ExitCode==0&&read.Result=="stable";
                }
            }catch(OperationCanceledException){throw;}
            catch(System.ComponentModel.Win32Exception ex){SafeDiagnostic.Transition("update_process","stable_probe_failed:"+ex.GetType().Name);return false;}
            catch(IOException ex){SafeDiagnostic.Transition("update_process","stable_probe_failed:"+ex.GetType().Name);return false;}
            catch(InvalidOperationException ex){SafeDiagnostic.Transition("update_process","stable_probe_failed:"+ex.GetType().Name);return false;}
            catch(AggregateException ex){SafeDiagnostic.Transition("update_process","stable_probe_failed:"+ex.GetType().Name);return false;}
        }
        static readonly string[] HelperScriptNames={"Apply-Update.ps1","Update.Common.ps1","Install.Common.ps1","Manifest.Common.ps1"};
        internal bool CanInstallPortable {
            get {
                try {
                    if(String.IsNullOrWhiteSpace(payloadRoot)||!File.Exists(executable))return false;
                    foreach(string name in HelperScriptNames){
                        string path=Path.Combine(payloadRoot,"scripts",name);
                        if(!File.Exists(path))return false;
                        UpdatePaths.NoLinks(path);
                    }
                    return true;
                }catch(Exception ex){
                    SafeDiagnostic.Transition("updates","portable_install_probe_failed:"+ex.GetType().Name);
                    return false;
                }
            }
        }
        internal string DefaultPortableInstallTarget(){
            try {
                string receipt=Path.Combine(dataDirectory,"install.json");
                if(File.Exists(receipt)){
                    UpdatePaths.NoLinks(receipt);
                    var properties=UpdateJson.Read<Dictionary<string,object>>(UpdateJson.ReadBytes(receipt,2097152),true);
                    string location=null;int matches=0;
                    foreach(var property in properties)if(property.Key.Equals("InstallDirectory",StringComparison.OrdinalIgnoreCase)){location=property.Value as string;matches++;}
                    string normalized,unusedErr;
                    if(matches==1&&!String.IsNullOrWhiteSpace(location)&&!UpdateInstallPaths.IsSameDirectory(location,root)
                        &&UpdateInstallPaths.TryValidateTarget(location,root,dataDirectory,out normalized,out unusedErr,false)){
                        return normalized;
                    }
                }
            }catch(Exception ex){
                SafeDiagnostic.Transition("updates","portable_default_target_receipt_skip:"+ex.GetType().Name);
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),@"Programs\MyFinderDeviceBattery");
        }
        internal static void VerifyInstalledHelperScripts(string installRoot,string scriptsDirectory=null){
            string manifestPath=Path.Combine(installRoot,"package-manifest.json");
            if(!File.Exists(manifestPath))return;
            UpdatePaths.NoLinks(manifestPath);
            var manifest=UpdateJson.ReadFile<UpdateManifest>(manifestPath,2097152);
            if(manifest==null||manifest.Files==null)throw new InvalidDataException("Installed package manifest is invalid.");
            var byPath=new Dictionary<string,UpdateManifestFile>(StringComparer.OrdinalIgnoreCase);
            foreach(var entry in manifest.Files)if(entry!=null&&!String.IsNullOrEmpty(entry.Path))byPath[entry.Path]=entry;
            string verifyDir=String.IsNullOrWhiteSpace(scriptsDirectory)?Path.Combine(installRoot,"scripts"):scriptsDirectory;
            UpdatePaths.NoLinks(verifyDir);
            foreach(string name in HelperScriptNames){
                string relative="scripts/"+name;
                UpdateManifestFile expected;
                if(!byPath.TryGetValue(relative,out expected))throw new InvalidDataException("Installed manifest omits required update helper script.");
                string target=Path.Combine(verifyDir,name);
                UpdatePaths.NoLinks(target);
                if(!File.Exists(target)||new FileInfo(target).Length!=expected.Length||!UpdatePackageVerifier.HashFile(target).Equals(expected.Sha256,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Installed update helper script failed integrity check.");
            }
        }
        static void CreateProtectedDirectory(string directory){
            UpdatePaths.NoLinks(directory);
            var security=new DirectorySecurity();
            security.SetAccessRuleProtection(true,false);
            using(var identity=WindowsIdentity.GetCurrent()){
                var user=identity!=null?identity.User:null;
                if(user==null)throw new InvalidOperationException("Cannot resolve current Windows user SID.");
                security.AddAccessRule(new FileSystemAccessRule(user,FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
            }
            if(Directory.Exists(directory)){
                Directory.SetAccessControl(directory,security);
            }else{
                Directory.CreateDirectory(directory,security);
            }
            UpdatePaths.NoLinks(directory);
        }
        internal static string StageHelperDirectory(string installRoot,string workDirectory){
            if(String.IsNullOrEmpty(installRoot))throw new InvalidDataException("Install root directory is unavailable.");
            if(String.IsNullOrWhiteSpace(workDirectory))throw new InvalidDataException("Update work directory is unavailable.");
            UpdatePaths.NoLinks(workDirectory);
            string scriptsDir=Path.Combine(installRoot,"scripts");
            UpdatePaths.NoLinks(scriptsDir);
            string helper=Path.Combine(workDirectory,"helper-"+Guid.NewGuid().ToString("N"));
            CreateProtectedDirectory(helper);
            // The currently installed helper survives the replacement. Copy into a fresh
            // user-only ACL helper directory first, then verify hashes of the exact
            // copied scripts before launching PowerShell (eliminating copy->verify TOCTOU
            // and preventing retry collisions in an existing work directory).
            try{
                foreach(string name in HelperScriptNames){
                    string source=Path.Combine(scriptsDir,name);
                    UpdatePaths.NoLinks(source);
                    File.Copy(source,Path.Combine(helper,name),false);
                }
                VerifyInstalledHelperScripts(installRoot,helper);
                return helper;
            }catch{
                try{UpdatePaths.DeleteTree(helper);}catch(Exception cleanupEx){SafeDiagnostic.Transition("update_process","cleanup_helper:"+cleanupEx.GetType().Name);}
                throw;
            }
        }
        public void Start(PreparedUpdate update){
            if(update==null)throw new ArgumentNullException("update");
            if(String.IsNullOrEmpty(root)||String.IsNullOrEmpty(payloadRoot))throw new InvalidDataException("Install root directory is unavailable.");
            UpdateVersion.Parse(update.Version);
            if(update.PortableInstall&&String.IsNullOrWhiteSpace(update.InstallDirectory))throw new InvalidDataException("Portable update installation requires an explicit target directory.");
            string target=String.IsNullOrWhiteSpace(update.InstallDirectory)?root:UpdateInstallPaths.ValidateTargetOrThrow(update.InstallDirectory,root,dataDirectory,true);
            if(update.PortableInstall&&UpdateInstallPaths.IsSameDirectory(target,root))throw new InvalidDataException("Portable copies cannot be updated in place.");
            string helper=StageHelperDirectory(payloadRoot,update.WorkDirectory);
            bool started=false;
            try{
                using(var parent=Process.GetCurrentProcess()){
                    var args=new List<string>{"-ExecutablePath",executable,"-DataDirectory",dataDirectory,"-Version",update.Version,"-WorkDirectory",update.WorkDirectory,"-ParentId",parent.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),"-ParentStartUtc",parent.StartTime.ToUniversalTime().ToString("o",System.Globalization.CultureInfo.InvariantCulture)};
                    if(update.PortableInstall){
                        args.Add("-PortableInstall");
                        args.Add("-TargetInstallDirectory");
                        args.Add(target);
                    }else if(!UpdateInstallPaths.IsSameDirectory(target,root)){
                        args.Add("-TargetInstallDirectory");
                        args.Add(target);
                    }
                    var info=HelperStartInfo(Path.Combine(helper,"Apply-Update.ps1"),args);
                    using(var process=Process.Start(info)){if(process==null)throw new IOException("Update helper could not start.");}
                    started=true;
                }
            }finally{
                if(!started){
                    try{UpdatePaths.DeleteTree(helper);}catch(Exception cleanupEx){SafeDiagnostic.Transition("update_process","cleanup_start_helper:"+cleanupEx.GetType().Name);}
                }
            }
        }
        internal void RequestExit(){
            using(var process=Process.Start(new ProcessStartInfo(executable,"--exit") {UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden}))if(process==null)throw new IOException("The normal exit request could not start.");
        }
    }
}
