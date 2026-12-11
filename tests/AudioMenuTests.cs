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

            Console.WriteLine("PASS "+passed+" audio-menu checks; no hardware, tray icon or user settings accessed");
            return 0;
        } catch(Exception error){Console.Error.WriteLine(error);return 1;}
        finally {menu.Dispose();cached.SetValue(null,old);}
    }
}
