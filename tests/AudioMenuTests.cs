using System;
using System.Reflection;
using System.Runtime.Serialization;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

static class AudioMenuTests {
    static int passed;
    static void Check(bool value,string name){if(!value)throw new Exception("FAIL "+name);passed++;}
    [STAThread]
    static int Main() {
        const BindingFlags fields=BindingFlags.NonPublic|BindingFlags.Instance;
        var cached=typeof(DeviceSettings).GetField("current",BindingFlags.NonPublic|BindingFlags.Static);
        object old=cached.GetValue(null);
        var menu=new ToolStripMenuItem("Audio settings");
        try {
            // Exercise the actual menu builder without constructing the tray,
            // starting timers, opening hardware, or reading/writing user files.
            var context=(TrayContext)FormatterServices.GetUninitializedObject(typeof(TrayContext));
            typeof(TrayContext).GetField("audioSettingsMenu",fields).SetValue(context,menu);
            context.Audio=new AudioReading {Devices=new[] {
                new AudioDeviceChoice {Id="render",Name="DAC & Speakers",Flow=0},
                new AudioDeviceChoice {Id="capture",Name="USB microphone",Flow=1}
            }};
            var build=typeof(TrayContext).GetMethod("BuildAudioSettingsMenu",fields);
            cached.SetValue(null,new AudioBindings());
            build.Invoke(context,null);
            Check(menu.HasDropDownItems&&menu.DropDownItems.Count==6,"audio settings contains the three roles and refresh/reset actions");
            var speaker=(ToolStripMenuItem)menu.DropDownItems[0];
            var headset=(ToolStripMenuItem)menu.DropDownItems[1];
            var microphone=(ToolStripMenuItem)menu.DropDownItems[2];
            Check(((ToolStripMenuItem)speaker.DropDownItems[0]).Checked,"automatic binding is checked by default");
            Check(speaker.DropDownItems.Count==3&&speaker.DropDownItems[2].Text=="DAC && Speakers","speaker lists playback endpoints and preserves literal ampersands");
            Check(headset.DropDownItems.Count==3&&headset.DropDownItems[2].Text=="DAC && Speakers","headset lists playback endpoints");
            Check(microphone.DropDownItems.Count==3&&microphone.DropDownItems[2].Text=="USB microphone","microphone lists capture endpoints only");
            cached.SetValue(null,new AudioBindings {SpeakerEndpointId="render",MicrophoneEndpointId="missing"});
            build.Invoke(context,null);
            speaker=(ToolStripMenuItem)menu.DropDownItems[0];
            microphone=(ToolStripMenuItem)menu.DropDownItems[2];
            Check(menu.DropDownItems.Count==6,"reopening rebuilds without duplicating menu entries");
            Check(!((ToolStripMenuItem)speaker.DropDownItems[0]).Checked&&((ToolStripMenuItem)speaker.DropDownItems[2]).Checked,"saved endpoint is checked after reopening");
            Check(microphone.DropDownItems.Count==4&&!microphone.DropDownItems[3].Enabled&&((ToolStripMenuItem)microphone.DropDownItems[3]).Checked,"disconnected binding is visible without changing selection");
            context.Audio.Devices=new AudioDeviceChoice[0];
            build.Invoke(context,null);
            speaker=(ToolStripMenuItem)menu.DropDownItems[0];
            Check(speaker.DropDownItems.Count==4&&!speaker.DropDownItems[2].Enabled,"empty device list remains usable and reports the missing binding");

            // TrayConfiguration Bidi/surrogate sanitization, member pin invariant, and unnormalized Move/Name guards
            Check(!TrayConfiguration.ValidId("dev\u202E1")&&!TrayConfiguration.ValidId("dev\u061C1")&&!TrayConfiguration.ValidId("dev\uD8001"),
                "TrayConfiguration.ValidId rejects Bidi controls and surrogates");
            string mousePair="\uD83D\uDDB1";
            Check(TrayConfiguration.CleanName("\uD800A\u061C"+mousePair+"\uDC00","fb")=="A"+mousePair,
                "TrayConfiguration.CleanName strips lone surrogates and U+061C while keeping valid surrogate pairs");
            Check(TrayConfiguration.CleanName("\u202E\u061C","Safe\u202E\x07Name")=="SafeName",
                "TrayConfiguration.CleanName sanitizes fallback when primary name is empty");
            var grpPref=new AudioBindings {
                TrayGroups=new System.Collections.Generic.List<TrayGroup> {
                    new TrayGroup {Id="g2",Name=null,DeviceId="ghost-dev",Members=new System.Collections.Generic.List<string>{"real-dev"}}
                }
            };
            Check(TrayConfiguration.Name(grpPref,"g2")==TrayConfiguration.FirstName,"TrayConfiguration.Name never returns null for unnormalized group");
            TrayConfiguration.Normalize(grpPref);
            Check(grpPref.TrayGroups[0].DeviceId==null,"TrayConfiguration.Normalize clears DeviceId not present in group Members");
            var dupPref=new AudioBindings {
                TrayGroups=new System.Collections.Generic.List<TrayGroup> {
                    new TrayGroup {Id=TrayConfiguration.FirstId,Name="stray",Members=new System.Collections.Generic.List<string>{"dev-x"}},
                    new TrayGroup {Id="g2",Name="G2",DeviceId="dev-x",Members=new System.Collections.Generic.List<string>{"dev-x","dev-x"}}
                }
            };
            TrayConfiguration.Move(dupPref,"dev-x",TrayConfiguration.FirstId);
            Check(dupPref.TrayGroups[0].Members.Count==0&&dupPref.TrayGroups[1].Members.Count==0&&dupPref.TrayGroups[1].DeviceId==null,
                "TrayConfiguration.Move to FirstId clears duplicate members, stale pins, and stray g1 group");

            // BatteryAlertMedia WAV path hardening, disposed lifecycle guards, and System32 DLL search paths
            Check(!LowBatterySoundEngine.IsValidWavFile(@"\/192.0.2.1\share\alert.wav"),
                "LowBatterySoundEngine rejects backslash-slash mixed UNC path");
            Check(!LowBatterySoundEngine.IsValidWavFile(@"/\192.0.2.1/share/alert.wav"),
                "LowBatterySoundEngine rejects slash-backslash mixed UNC path");
            Check(!LowBatterySoundEngine.IsValidWavFile(@"\\?\C:\Windows\Media\chimes.wav"),
                "LowBatterySoundEngine rejects Win32 device namespace path");
            Check(!LowBatterySoundEngine.IsValidWavFile("alert.wav")&&!LowBatterySoundEngine.IsValidWavFile("C:alert.wav"),
                "LowBatterySoundEngine rejects relative and drive-relative WAV paths");
            Check(!LowBatterySoundEngine.IsValidWavFile(@"C:\temp\alert.wav:ads"),
                "LowBatterySoundEngine rejects NTFS alternate data stream syntax");
            Check(!LowBatterySoundEngine.IsValidWavFile("C:\\temp\\a\u202E.wav")
                &&!LowBatterySoundEngine.IsValidWavFile("C:\\temp\\a\u061C.wav")
                &&!LowBatterySoundEngine.IsValidWavFile("C:\\temp\\a\u2028.wav")
                &&!LowBatterySoundEngine.IsValidWavFile("C:\\temp\\a\uD800.wav"),
                "LowBatterySoundEngine rejects Bidi format chars, line separators, and lone surrogates");

            int disposedSoundCalls=0;
            var disposedSound=new LowBatterySoundEngine(delegate(string src,BatteryAlertSeverity sev){disposedSoundCalls++;});
            disposedSound.Dispose();
            Check(!disposedSound.TestPlay(new LowBatterySoundAlertSettings {Enabled=true,Mode="system"})&&disposedSoundCalls==0,
                "disposed LowBatterySoundEngine ignores TestPlay");

            int disposedVibeCalls=0;
            var disposedVibe=new GamepadVibrationEngine(
                delegate(uint slot,ushort l,ushort r){disposedVibeCalls++;},
                delegate(int slot){disposedVibeCalls++;return true;});
            disposedVibe.Dispose();
            disposedVibe.ExecutePulsePatternSync(new GamepadVibrationAlertSettings {Enabled=true,PulseCount=1,DurationMs=100},0);
            Check(disposedVibeCalls==0,"disposed GamepadVibrationEngine ignores ExecutePulsePatternSync");

            var xi14=typeof(GamepadVibrationEngine).GetMethod("XInputSetState14",BindingFlags.NonPublic|BindingFlags.Static);
            var xi91=typeof(GamepadVibrationEngine).GetMethod("XInputSetState910",BindingFlags.NonPublic|BindingFlags.Static);
            var attr14=(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute)Attribute.GetCustomAttribute(
                xi14,typeof(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute));
            var attr91=(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute)Attribute.GetCustomAttribute(
                xi91,typeof(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute));
            Check(attr14!=null&&attr14.Paths==System.Runtime.InteropServices.DllImportSearchPath.System32
                &&attr91!=null&&attr91.Paths==System.Runtime.InteropServices.DllImportSearchPath.System32,
                "XInput P/Invokes restrict DLL search order to System32");

            string wavTmpDir=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"mf_alert_media_"+Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(wavTmpDir);
            try {
                string okWav=System.IO.Path.Combine(wavTmpDir,"ok.wav");
                byte[] okBytes=new byte[44];
                okBytes[0]=(byte)'R';okBytes[1]=(byte)'I';okBytes[2]=(byte)'F';okBytes[3]=(byte)'F';
                okBytes[8]=(byte)'W';okBytes[9]=(byte)'A';okBytes[10]=(byte)'V';okBytes[11]=(byte)'E';
                System.IO.File.WriteAllBytes(okWav,okBytes);
                Check(LowBatterySoundEngine.IsValidWavFile(okWav),"valid local drive RIFF/WAVE file accepted");
                using(var sharedHold=new System.IO.FileStream(okWav,System.IO.FileMode.Open,System.IO.FileAccess.ReadWrite,System.IO.FileShare.ReadWrite|System.IO.FileShare.Delete)){
                    Check(LowBatterySoundEngine.IsValidWavFile(okWav),"valid WAV file remains readable while another handle holds shared read/write access");
                }
                string unicodeWav=System.IO.Path.Combine(wavTmpDir,"ok\u200C\u200D.wav");
                System.IO.File.WriteAllBytes(unicodeWav,okBytes);
                Check(LowBatterySoundEngine.IsValidWavFile(unicodeWav),"WAV filename with ZWNJ and ZWJ is accepted");
                string linkDir=System.IO.Path.Combine(wavTmpDir,"junc");
                var psi=new System.Diagnostics.ProcessStartInfo("cmd.exe","/c mklink /J \""+linkDir+"\" \""+wavTmpDir+"\"") {
                    UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true
                };
                using(var proc=System.Diagnostics.Process.Start(psi)){proc.WaitForExit(5000);}
                if(System.IO.Directory.Exists(linkDir)){
                    Check(LowBatterySoundEngine.IsValidWavFile(System.IO.Path.Combine(linkDir,"ok.wav")),
                        "WAV under a directory junction still accepted");
                    System.IO.Directory.Delete(linkDir);
                }
            } finally {
                if(System.IO.Directory.Exists(wavTmpDir))System.IO.Directory.Delete(wavTmpDir,true);
            }

            Console.WriteLine("PASS "+passed+" audio-menu checks; no hardware, tray icon or user settings accessed");
            return 0;
        } catch(Exception error){Console.Error.WriteLine(error);return 1;}
        finally {menu.Dispose();cached.SetValue(null,old);}
    }
}
