using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace AtkBattery {
    public static partial class AudioControl {
        internal sealed class PropertyChangeThrottle {
            readonly long cooldownMs;
            readonly object gate=new object();
            long lastAcceptedMs=long.MinValue;
            internal PropertyChangeThrottle(long cooldownMs=1500){this.cooldownMs=Math.Max(0,cooldownMs);}
            internal bool ShouldAllow(long nowMs){
                lock(gate){
                    if(lastAcceptedMs!=long.MinValue&&nowMs>=lastAcceptedMs&&(nowMs-lastAcceptedMs)<cooldownMs)return false;
                    lastAcceptedMs=nowMs;
                    return true;
                }
            }
        }
        [StructLayout(LayoutKind.Sequential)] public struct NotificationKey {public Guid Format;public uint Id;}
        [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown),ComVisible(true)]
        public interface IEndpointNotifications {
            [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string id,uint state);
            [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string id);
            [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string id);
            [PreserveSig] int OnDefaultDeviceChanged(int flow,int role,[MarshalAs(UnmanagedType.LPWStr)] string id);
            [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string id,NotificationKey key);
        }
        [Guid("657804FA-D6AD-4496-8A60-352752AF4F89"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown),ComVisible(true)]
        public interface IVolumeNotifications {[PreserveSig] int OnNotify(IntPtr data);}
        [ComVisible(true),ClassInterface(ClassInterfaceType.None)]
        internal sealed class NotificationListener:IDisposable,IEndpointNotifications,IVolumeNotifications {
            readonly object gate=new object();readonly Action changed;readonly Action<bool> changedTopology;IMMDeviceEnumerator enumerator;IntPtr endpointPointer,volumePointer;bool endpointRegistered;
            readonly List<object> volumes=new List<object>();volatile bool disposed;int queued,pendingTopology,pendingNotify;string microphoneTarget;
            readonly PropertyChangeThrottle propertyThrottle=new PropertyChangeThrottle(1500);
            internal bool Ready {get;private set;}
            static long MonotonicMilliseconds(){return Stopwatch.GetTimestamp()/Math.Max(1L,Stopwatch.Frequency/1000L);}
            internal NotificationListener(Action callback){if(callback==null)throw new ArgumentNullException("callback");changed=callback;Initialize();}
            internal NotificationListener(Action<bool> callback){if(callback==null)throw new ArgumentNullException("callback");changedTopology=callback;Initialize();}
            void Initialize(){
                try{
                    enumerator=(IMMDeviceEnumerator)new MMDeviceEnumerator();
                    endpointPointer=Marshal.GetComInterfaceForObject(this,typeof(IEndpointNotifications));
                    volumePointer=Marshal.GetComInterfaceForObject(this,typeof(IVolumeNotifications));
                    Check(enumerator.RegisterEndpointNotificationCallback(endpointPointer),"注册音频变化通知");
                    endpointRegistered=true;
                    Ready=true;
                    Refresh();
                }catch{Dispose();throw;}}
            void Signal(bool topology){
                if(disposed)return;
                Interlocked.Exchange(ref pendingNotify,1);
                if(topology)Interlocked.Exchange(ref pendingTopology,1);
                if(Interlocked.Exchange(ref queued,1)!=0)return;
                try{
                    ThreadPool.QueueUserWorkItem(delegate{
                        try{
                            do{
                                bool rebind=Interlocked.Exchange(ref pendingTopology,0)!=0;
                                Interlocked.Exchange(ref pendingNotify,0);
                                if(disposed)break;
                                if(rebind)Refresh();
                                if(disposed)break;
                                if(changedTopology!=null)changedTopology(rebind);
                                else if(changed!=null)changed();
                            }while(!disposed&&(Interlocked.CompareExchange(ref pendingTopology,0,0)!=0||Interlocked.CompareExchange(ref pendingNotify,0,0)!=0));
                        }catch(Exception ex){SafeDiagnostic.Transition("audio_events","signal:"+ex.GetType().Name);}
                        finally{
                            Interlocked.Exchange(ref queued,0);
                            if(!disposed&&(Interlocked.CompareExchange(ref pendingTopology,0,0)!=0||Interlocked.CompareExchange(ref pendingNotify,0,0)!=0))Signal(false);
                        }
                    });
                }catch(Exception ex){
                    Interlocked.Exchange(ref queued,0);
                    SafeDiagnostic.Transition("audio_events","queue:"+ex.GetType().Name);
                }
            }
            internal void SetMicrophoneTarget(string id){string previous=Interlocked.Exchange(ref microphoneTarget,id);if(!String.Equals(previous,id,StringComparison.OrdinalIgnoreCase))Signal(true);}
            void Refresh(){lock(gate){
                try{
                    if(disposed||enumerator==null)return;
                    ClearVolumes();
                    var settings=DeviceSettings.Current;
                    foreach(int flow in new[]{0,1}){IMMDevice device=null;object volume=null;try{string selected=flow==1?(microphoneTarget??(settings!=null?settings.MicrophoneEndpointId:null)):null;int result=String.IsNullOrEmpty(selected)?enumerator.GetDefaultAudioEndpoint(flow,Role.Console,out device):enumerator.GetDevice(selected,out device);if(result<0||device==null)continue;Guid iid=VolumeInterfaceId;if(device.Activate(ref iid,23,IntPtr.Zero,out volume)<0||volume==null)continue;if(((IAudioEndpointVolume)volume).RegisterControlChangeNotify(volumePointer)>=0){volumes.Add(volume);volume=null;}}finally{ReleaseCom(volume);ReleaseCom(device);}}
                }finally{
                    // If Dispose() could not acquire gate within its 20ms non-blocking wait while Refresh() ran,
                    // finalize COM unregistration and pointer release right here before releasing gate.
                    if(disposed)CleanupResourcesLocked();
                }
            }}
            void ClearVolumes(){foreach(var value in volumes){try{((IAudioEndpointVolume)value).UnregisterControlChangeNotify(volumePointer);}catch(COMException ex){SafeDiagnostic.Transition("audio_events","unregister_volume:"+ex.GetType().Name);}catch(InvalidComObjectException ex){SafeDiagnostic.Transition("audio_events","unregister_volume:"+ex.GetType().Name);}ReleaseCom(value);}volumes.Clear();}
            void CleanupResourcesLocked(){
                ClearVolumes();
                if(endpointRegistered&&enumerator!=null&&endpointPointer!=IntPtr.Zero){endpointRegistered=false;try{enumerator.UnregisterEndpointNotificationCallback(endpointPointer);}catch(COMException ex){SafeDiagnostic.Transition("audio_events","unregister_endpoint:"+ex.GetType().Name);}catch(InvalidComObjectException ex){SafeDiagnostic.Transition("audio_events","unregister_endpoint:"+ex.GetType().Name);}}
                ReleaseCom(enumerator);enumerator=null;
                if(endpointPointer!=IntPtr.Zero){Marshal.Release(endpointPointer);endpointPointer=IntPtr.Zero;}
                if(volumePointer!=IntPtr.Zero){Marshal.Release(volumePointer);volumePointer=IntPtr.Zero;}
            }
            public int OnDeviceStateChanged(string id,uint state){Signal(true);return 0;}public int OnDeviceAdded(string id){Signal(true);return 0;}public int OnDeviceRemoved(string id){Signal(true);return 0;}public int OnDefaultDeviceChanged(int flow,int role,string id){Signal(true);return 0;}public int OnPropertyValueChanged(string id,NotificationKey key){if(propertyThrottle.ShouldAllow(MonotonicMilliseconds()))Signal(false);return 0;}public int OnNotify(IntPtr data){Signal(false);return 0;}
            public void Dispose(){disposed=true;Ready=false;if(!Monitor.TryEnter(gate,20))return;try{CleanupResourcesLocked();}finally{Monitor.Exit(gate);}}
        }
        internal static NotificationListener Listen(Action changed){return new NotificationListener(changed);}
        internal static NotificationListener ListenTopology(Action<bool> changed){return new NotificationListener(changed);}
    }
}
