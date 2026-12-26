using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AtkBattery {
    public static class AppRuntime {
        public static string Version {get{var values=Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute),false);return values.Length>0?((AssemblyInformationalVersionAttribute)values[0]).InformationalVersion:"unknown";}}
        internal static string ReadLineBounded(StreamReader reader,int limit){
            if(reader==null)throw new ArgumentNullException("reader");
            if(limit<0)throw new ArgumentOutOfRangeException("limit");
            var result=new StringBuilder();
            for(;;){int c=reader.Read();if(c<0)return result.Length==0?null:result.ToString();if(c=='\n')return result.ToString();if(c=='\r')continue;if(result.Length>=limit)throw new InvalidDataException("Reader response exceeds its limit.");result.Append((char)c);}
        }
    }
    internal static class SystemShutdown {
        const int SmShuttingDown=0x2000;
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetSystemMetrics(int index);
        static volatile bool sessionEnding;
        internal static bool IsShuttingDown {
            get {
                if(sessionEnding||Environment.HasShutdownStarted)return true;
                try{return GetSystemMetrics(SmShuttingDown)!=0;}
                catch(DllNotFoundException){return false;}
                catch(EntryPointNotFoundException){return false;}
            }
        }
        internal static void NotifySessionEnding(){sessionEnding=true;}
        internal static void ClearSessionEnding(){sessionEnding=false;}
    }
    internal sealed class ChildProcessJob:IDisposable {
        IntPtr handle;
        [StructLayout(LayoutKind.Sequential)] struct BasicLimits {public long ProcessTime,JobTime;public uint Flags;public UIntPtr MinWorking,MaxWorking;public uint ActiveLimit;public UIntPtr Affinity;public uint Priority,Scheduling;}
        [StructLayout(LayoutKind.Sequential)] struct Counters {public ulong Read,Write,Other,ReadBytes,WriteBytes,OtherBytes;}
        [StructLayout(LayoutKind.Sequential)] struct ExtendedLimits {public BasicLimits Basic;public Counters Io;public UIntPtr ProcessMemory,JobMemory,PeakProcess,PeakJob;}
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr CreateJobObject(IntPtr security,string name);
        [DllImport("kernel32.dll",SetLastError=true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool SetInformationJobObject(IntPtr job,int kind,ref ExtendedLimits limits,uint length);
        [DllImport("kernel32.dll",SetLastError=true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool AssignProcessToJobObject(IntPtr job,IntPtr process);
        [DllImport("kernel32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool CloseHandle(IntPtr handle);
        internal ChildProcessJob(Process process){
            if(process==null)throw new ArgumentNullException("process");
            handle=CreateJobObject(IntPtr.Zero,null);
            try{
                var limits=new ExtendedLimits();limits.Basic.Flags=0x2000;
                if(handle==IntPtr.Zero||!SetInformationJobObject(handle,9,ref limits,(uint)Marshal.SizeOf(typeof(ExtendedLimits)))||!AssignProcessToJobObject(handle,process.Handle)){
                    throw new IOException("Unable to contain the device reader process.");
                }
            }catch{
                Dispose();
                try{if(!process.HasExited)process.Kill();}catch(InvalidOperationException ex){SafeDiagnostic.Transition("app_runtime","job_kill:"+ex.GetType().Name);}catch(System.ComponentModel.Win32Exception ex){SafeDiagnostic.Transition("app_runtime","job_kill:"+ex.GetType().Name);}
                throw;
            }
        }
        ~ChildProcessJob(){Dispose(false);}
        public void Dispose(){Dispose(true);GC.SuppressFinalize(this);}
        void Dispose(bool disposing){IntPtr owned=Interlocked.Exchange(ref handle,IntPtr.Zero);if(owned!=IntPtr.Zero)CloseHandle(owned);}
    }
}
