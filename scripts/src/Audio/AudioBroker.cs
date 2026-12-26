using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AtkBattery {
    [DataContract] internal sealed class AudioCommand {
        [DataMember] internal long Id;
        [DataMember] internal string Operation;
        [DataMember] internal string Target;
        [DataMember] internal string Endpoint;
        [DataMember] internal int Percent;
        [DataMember] internal bool Mute;
        [DataMember] internal string SessionKey;
        [DataMember(EmitDefaultValue=false)] internal string TargetEndpoint;
        [DataMember] internal bool IncludeSessions;
        [DataMember] internal AudioBindings Settings;
    }
    [DataContract] internal sealed class AudioResponse {
        [DataMember] internal long Id;
        [DataMember] internal AudioReading Reading;
    }
    internal sealed class AudioBrokerClient:IDisposable {
        static readonly AudioBrokerClient shared=new AudioBrokerClient();
        readonly object gate=new object();readonly string executable;
        readonly int testBudget;
        readonly Func<bool> isSystemShuttingDown;
        Process process;StreamWriter inputWriter;ChildProcessJob job;long sequence;volatile bool disposed,shuttingDown;bool quarantined;
        internal AudioBrokerClient(string executablePath=null,int timeoutMilliseconds=0,Func<bool> shutdownCheck=null){executable=executablePath??System.Reflection.Assembly.GetExecutingAssembly().Location;testBudget=timeoutMilliseconds;isSystemShuttingDown=shutdownCheck??new Func<bool>(delegate{return SystemShutdown.IsShuttingDown;});}
        internal static AudioReading Read(){return shared.Query(new AudioCommand {Operation="read"});}
        internal static AudioReading ReadWithSessions(){return shared.Query(new AudioCommand {Operation="read",IncludeSessions=true});}
        internal static AudioReading Switch(string target){return shared.Query(new AudioCommand {Operation="output",Target=target});}
        internal static AudioReading Mute(bool value){return shared.Query(new AudioCommand {Operation="mute",Mute=value});}
        internal static AudioReading Volume(string endpoint,int value){return shared.Query(new AudioCommand {Operation="volume",Endpoint=endpoint,Percent=value});}
        internal static AudioReading SessionVolume(string endpoint,string sessionKey,int value){return shared.Query(new AudioCommand {Operation="session-volume",Endpoint=endpoint,SessionKey=sessionKey,Percent=value,IncludeSessions=true});}
        internal static AudioReading SessionMute(string endpoint,string sessionKey,bool mute){return shared.Query(new AudioCommand {Operation="session-mute",Endpoint=endpoint,SessionKey=sessionKey,Mute=mute,IncludeSessions=true});}
        internal static AudioReading SessionRoute(string endpoint,string sessionKey,string targetEndpoint){return shared.Query(new AudioCommand {Operation="session-route",Endpoint=endpoint,SessionKey=sessionKey,TargetEndpoint=targetEndpoint,IncludeSessions=true});}
        internal static AudioReading Execute(AudioCommand command){return shared.Query(command);}
        internal static void BeginShutdown(){shared.shuttingDown=true;shared.DisposeJob();ThreadPool.QueueUserWorkItem(delegate{shared.StopForShutdown();});}
        internal static void CancelShutdown(){lock(shared.gate){if(!shared.disposed)shared.shuttingDown=false;}}
        internal static void Shutdown(){shared.disposed=true;shared.DisposeJob();ThreadPool.QueueUserWorkItem(delegate{shared.Dispose();});}
        void DisposeJob(){var owned=Interlocked.Exchange(ref job,null);if(owned!=null)owned.Dispose();}
        void StopForShutdown(){lock(gate){if(shuttingDown)Stop();}}
        internal AudioReading Query(AudioCommand command){
            // Capture before waiting for the broker lock or starting its process.
            // A settings change must never retarget an operation already submitted.
            if(command==null)return Unknown("无效的音频请求。",false);
            if(disposed||shuttingDown||isSystemShuttingDown())return Unknown("音频组件已退出。",false);
            var bindings=command.Settings??DeviceSettings.Current??new AudioBindings();
            var captured=new AudioBindings {SpeakerEndpointId=bindings.SpeakerEndpointId,HeadsetEndpointId=bindings.HeadsetEndpointId,MicrophoneEndpointId=bindings.MicrophoneEndpointId,ExplicitAudioBindingsOnly=bindings.ExplicitAudioBindingsOnly};
            if(bindings.ShowcaseDevices!=null&&bindings.ShowcaseDevices.Count>0) {
                captured.ShowcaseDevices=new System.Collections.Generic.List<ShowcaseDeviceEntry>();
                for(int si=0;si<bindings.ShowcaseDevices.Count;si++) {
                    var sd=bindings.ShowcaseDevices[si];
                    if(sd==null||!sd.HasAudioCapability)continue;
                    captured.ShowcaseDevices.Add(new ShowcaseDeviceEntry { Id=sd.Id, Name=sd.Name, AudioRole=sd.AudioRole, OutputEndpointId=sd.OutputEndpointId, InputEndpointId=sd.InputEndpointId });
                }
            }
            command=new AudioCommand {Operation=command.Operation,Target=command.Target,Endpoint=command.Endpoint,Percent=command.Percent,Mute=command.Mute,SessionKey=command.SessionKey,TargetEndpoint=command.TargetEndpoint,IncludeSessions=command.IncludeSessions,Settings=captured};
            var clock=Stopwatch.StartNew();
            int budget=testBudget>0?testBudget:command.Operation=="read"?3500:6000;
            if(!Monitor.TryEnter(gate,budget))return Unknown("音频组件暂不可用，结果未确认。",false);
            try{
            if(disposed||shuttingDown||isSystemShuttingDown())return Unknown("音频组件已退出。",false);
            try{
                if(quarantined&&!Stop())return Unknown("上次音频进程仍未退出，控制继续停用。",true);
                if(process!=null&&process.HasExited){DisposeInputWriter();process.Dispose();process=null;DisposeJob();}
                if(process==null){
                    var info=new ProcessStartInfo(executable,"--audio-broker") {UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
                    process=Process.Start(info);if(process==null)throw new IOException("Audio broker process could not start.");process.ErrorDataReceived+=delegate{};process.BeginErrorReadLine();
                    // ProcessStartInfo in .NET Framework has no StandardInputEncoding and defaults to OEM/ANSI (e.g. CP936 GBK on Chinese Windows).
                    // Wrap BaseStream in UTF-8 without BOM (leaveOpen: true) so non-ASCII SessionKey paths match RunServer's UTF-8 StreamReader.
                    inputWriter=new StreamWriter(process.StandardInput.BaseStream,new UTF8Encoding(false),1024,true) {AutoFlush=true};
                    var prevJob=Interlocked.Exchange(ref job,new ChildProcessJob(process));
                    if(prevJob!=null)prevJob.Dispose();
                    if(disposed||shuttingDown||isSystemShuttingDown()){Stop();return Unknown("音频组件已退出。",false);}
                }
                command.Id=++sequence;
                var writer=inputWriter;var input=process.StandardOutput;
                var line=Task.Factory.StartNew(delegate{
                    try{
                        string request=Encode(command);
                        if(clock.ElapsedMilliseconds>=budget||disposed||shuttingDown)return null;
                        writer.WriteLine(request);
                        return AppRuntime.ReadLineBounded(input,262144);
                    }catch(Exception ex){SafeDiagnostic.Transition("audio_broker","exchange:"+ex.GetType().Name);return null;}
                },CancellationToken.None,TaskCreationOptions.None,TaskScheduler.Default);
                if(!line.Wait(Math.Max(0,budget-(int)clock.ElapsedMilliseconds))||clock.ElapsedMilliseconds>=budget){bool stopped=Stop();return Unknown(stopped?"音频响应超时，结果未确认；正在重新核对。":"音频操作仍未退出，暂停新的控制请求。",command.Operation!="read");}
                var response=Decode<AudioResponse>(line.Result);if(response==null||response.Id!=command.Id||response.Reading==null){Stop();return Unknown("音频返回结果无效，正在重新核对。",command.Operation!="read");}
                return response.Reading;
            }catch(Exception ex){SafeDiagnostic.Transition("audio_broker","query:"+ex.GetType().Name);Stop();return Unknown("音频组件暂不可用，结果未确认。",command.Operation!="read");}
        }finally{Monitor.Exit(gate);}}
        static AudioReading Unknown(string message,bool outcome){return new AudioReading {Error=message,OutcomeUnknown=outcome,OperationSucceeded=false,TimestampUtc=DateTime.UtcNow};}
        void DisposeInputWriter(){
            if(inputWriter==null)return;
            try{inputWriter.Dispose();}catch(Exception ex){SafeDiagnostic.Transition("audio_broker","writer_dispose:"+ex.GetType().Name);}
            inputWriter=null;
        }
        bool Stop(){
            DisposeJob();
            if(process==null){DisposeInputWriter();quarantined=false;return true;}
            try{if(!process.HasExited)process.Kill();if(!process.WaitForExit(2500)){quarantined=true;return false;}}
            catch(InvalidOperationException ex){SafeDiagnostic.Transition("audio_broker","kill:"+ex.GetType().Name);}
            catch(System.ComponentModel.Win32Exception ex){
                SafeDiagnostic.Transition("audio_broker","kill:"+ex.GetType().Name);
                bool alreadyExited=false;
                try{alreadyExited=process.HasExited||process.WaitForExit(250);}catch(Exception exitEx){SafeDiagnostic.Transition("audio_broker","kill_check:"+exitEx.GetType().Name);}
                if(!alreadyExited){quarantined=true;return false;}
            }
            DisposeInputWriter();
            process.Dispose();process=null;quarantined=false;return true;
        }
        internal static string Encode<T>(T value){using(var output=new MemoryStream()){new DataContractJsonSerializer(typeof(T)).WriteObject(output,value);return Encoding.UTF8.GetString(output.ToArray());}}
        internal static T Decode<T>(string text){
            if(String.IsNullOrEmpty(text)||text.Length>262144)return default(T);
            try{using(var input=new MemoryStream(Encoding.UTF8.GetBytes(text)))return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(input);}
            catch(Exception ex){SafeDiagnostic.Transition("audio_broker","decode:"+ex.GetType().Name);return default(T);}
        }
        internal static void RunServer(){
            using(var input=new StreamReader(Console.OpenStandardInput(),Encoding.UTF8))using(var output=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)) {AutoFlush=true}){
                string line;while((line=AppRuntime.ReadLineBounded(input,131072))!=null){
                    var command=Decode<AudioCommand>(line);if(command==null)break;if(command.Operation=="exit")break;
                    AudioReading result;
                    try{
                        DeviceSettings.UseTransientConfiguration(command.Settings??new AudioBindings());
                        if(command.Operation=="read")result=command.IncludeSessions?AudioControl.ReadWithSessions():AudioControl.Read();
                        else if(command.Operation=="output")result=AudioControl.SwitchOutput(command.Target,command.Endpoint);
                        else if(command.Operation=="output-id")result=AudioControl.SwitchOutputById(command.Endpoint);
                        else if(command.Operation=="input")result=AudioControl.SwitchInput(command.Endpoint);
                        else if(command.Operation=="mute")result=AudioControl.SetHeadsetMicrophoneMute(command.Mute,command.Endpoint);
                        else if(command.Operation=="endpoint-mute")result=AudioControl.SetEndpointMute(command.Endpoint,command.Mute);
                        else if(command.Operation=="volume")result=AudioControl.SetOutputVolume(command.Endpoint,command.Percent);
                        else if(command.Operation=="session-volume")result=AudioControl.SetAppSessionVolume(command.Endpoint,command.SessionKey,command.Percent);
                        else if(command.Operation=="session-mute")result=AudioControl.SetAppSessionMute(command.Endpoint,command.SessionKey,command.Mute);
                        else if(command.Operation=="session-route")result=AudioControl.SetAppSessionOutput(command.Endpoint,command.SessionKey,command.TargetEndpoint);
                        else result=Unknown("无效的音频请求。",false);
                    }catch(Exception ex){SafeDiagnostic.Transition("audio_broker","server:"+ex.GetType().Name);result=Unknown("音频请求失败。",command.Operation!="read");}
                    output.WriteLine(Encode(new AudioResponse {Id=command.Id,Reading=result}));
                }
            }
        }
        public void Dispose(){lock(gate){disposed=true;Stop();}}
    }
}
