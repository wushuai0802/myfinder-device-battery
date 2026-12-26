using System;
using System.Collections.Generic;
using System.Drawing;
using AtkBattery;

namespace AtkBatteryTray {
    internal sealed class WirelessCard {
        internal string Id,Name,Kind,Subtitle;
        internal string MergedPartnerId,MergedPartnerName;
        internal BatteryView Battery;
        internal WirelessDevice Device;
        internal WirelessBudsInfo Buds;
        internal bool NativeMouse,NativeHeadset,AudioOnly,ShowcaseAudio,ShowcaseDisplay,Hidden;
        internal bool IsShowcase {get{return ShowcaseAudio||ShowcaseDisplay;}}
        internal ShowcaseDeviceEntry Showcase;
        internal int Height {get{return VisualDesign.GridLayout?GridLayout.TileHeight:NativeMouse?VisualDesign.MouseCardHeight(Dpi):NativeHeadset||AudioOnly||ShowcaseAudio?VisualDesign.HeadsetCardHeight:ShowcaseDisplay?VisualDesign.GenericCardHeight:WirelessLayout.DpiStageCount(Device)>0?WirelessLayout.DpiStageCount(Device)>4?VisualDesign.CardHeightExpanded:VisualDesign.CardHeightNormal:VisualDesign.GenericCardHeight;}}
        internal DpiConfig Dpi;
        internal float Top;
        internal RectangleF Tile;
        internal RectangleF DpiTrack;
    }
    internal sealed class WirelessLayout {
        // One physical mouse seen twice: the native receiver path and the same model on its
        // own cable (charging). Native receiver -> exact wired VID/PID of that model (#T61:
        // ATK A9 Air+ receiver 373B:1278, cable 373B:1293). Only these pairs merge.
        internal static readonly int[][] NativeWiredTwins={new[]{0x373B,0x1293}};
        // The unique wired twin of the native mouse, or null (none, or more than one: a
        // second mouse of the same model must never be folded into the native card).
        internal static WirelessDevice WiredTwin(IEnumerable<WirelessDevice> devices) {
            WirelessDevice found=null;
            if(devices==null)return null;
            foreach(var device in devices) {
                if(device==null||device.Kind!="mouse"||!device.VendorId.HasValue||!device.ProductId.HasValue)continue;
                foreach(var twin in NativeWiredTwins)if(device.VendorId.Value==twin[0]&&device.ProductId.Value==twin[1]){if(found!=null)return null;found=device;}
            }
            return found;
        }
        // Merge only when it is the cable of the same mouse: the receiver reading is stale
        // (the mouse talks over the cable now) or the cable reports charging. A fresh
        // receiver reading next to a fresh, not charging wired one is two mice: keep both.
        // The merged card keeps the native name, position and DPI; the battery and charging
        // state come from whichever reading is current, preferring the cable's.
        internal static bool FoldTwin(BatteryView native,BatteryView wired,out BatteryView merged) {
            merged=native;
            if(native==null||wired==null)return false;
            if(native.Fresh&&wired.Fresh&&!wired.Charging)return false;
            if(wired.Fresh)merged=new BatteryView {Name=native.Name,Percent=wired.Percent,Fresh=true,Charging=wired.Charging,WiredCharging=wired.Fresh&&!wired.SystemProvided&&wired.Charging&&wired.Percent.HasValue,ConfirmedAt=wired.ConfirmedAt,Approximate=wired.Approximate,Unconfirmed=wired.Unconfirmed,SystemProvided=wired.SystemProvided,QueriedAt=wired.QueriedAt};
            return true;
        }

        internal static bool IsExplicitWiredDevice(WirelessDevice device) {
            if(device==null)return false;
            if(device.ChargingSource=="wired")return true;
            string t=(device.Transport??"").ToLowerInvariant();
            if(t.Contains("2.4g")||t.Contains("bluetooth")||t.Contains("蓝牙")||t.Contains("receiver")||t.Contains("接收器")||t.Contains("wireless")||t.Contains("无线"))return false;
            if(t.Contains("有线")||t.Contains("wired")||t=="usb"||t=="usb cable")return true;
            string n=(device.Name??"").ToLowerInvariant();
            if((n.Contains("有线")||n.Contains("wired"))&&!n.Contains("2.4g")&&!n.Contains("wireless")&&!n.Contains("无线"))return true;
            return false;
        }

        static readonly string[] TwinNoiseTokens = new[] {
            "2.4ghz","2.4g","wireless","wired","bluetooth","ble","usb","receiver","dongle","adapter","cable","charging",
            "无线","有线","蓝牙","双模","三模","接收器","模式","充电中","充电"
        };

        internal static string NormalizeTwinStem(string name) {
            if(String.IsNullOrWhiteSpace(name))return "";
            string s=name.ToLowerInvariant();
            s=System.Text.RegularExpressions.Regex.Replace(s,@"\([0-9a-f]{4}:[0-9a-f]{4}\)"," ");
            for(int i=0;i<TwinNoiseTokens.Length;i++)s=s.Replace(TwinNoiseTokens[i]," ");
            var sb=new System.Text.StringBuilder(s.Length);
            for(int i=0;i<s.Length;i++){
                char ch=s[i];
                if(Char.IsLetterOrDigit(ch))sb.Append(ch);
            }
            return sb.ToString();
        }

        internal static Dictionary<string,WirelessDevice> FindGenericWiredTwins(WirelessDevice[] devices,Func<WirelessDevice,BatteryView> viewOf) {
            var map=new Dictionary<string,WirelessDevice>(StringComparer.Ordinal);
            if(devices==null||devices.Length<2||viewOf==null)return map;
            var wiredCandidates=new List<WirelessDevice>();
            var wirelessCandidates=new List<WirelessDevice>();
            for(int i=0;i<devices.Length;i++){
                var d=devices[i];
                if(d==null||String.IsNullOrEmpty(d.Id)||String.IsNullOrEmpty(d.Kind))continue;
                if(IsExplicitWiredDevice(d))wiredCandidates.Add(d);
                else wirelessCandidates.Add(d);
            }
            if(wiredCandidates.Count==0||wirelessCandidates.Count==0)return map;
            var consumedWired=new HashSet<string>(StringComparer.Ordinal);
            for(int i=0;i<wirelessCandidates.Count;i++){
                var wl=wirelessCandidates[i];
                var wlView=viewOf(wl);
                string stem=NormalizeTwinStem(wl.Name);
                if(stem.Length<3)continue;
                // Count how many wireless devices share this exact Kind + Stem to avoid folding two identical mice
                int sameWirelessCount=0;
                for(int j=0;j<wirelessCandidates.Count;j++){
                    if(wirelessCandidates[j].Kind==wl.Kind&&NormalizeTwinStem(wirelessCandidates[j].Name)==stem)sameWirelessCount++;
                }
                if(sameWirelessCount!=1)continue;

                WirelessDevice matchedWired=null;
                int matchCount=0;
                for(int j=0;j<wiredCandidates.Count;j++){
                    var wd=wiredCandidates[j];
                    if(consumedWired.Contains(wd.Id)||wd.Kind!=wl.Kind)continue;
                    if(wl.VendorId.HasValue&&wd.VendorId.HasValue&&wl.VendorId.Value!=wd.VendorId.Value)continue;
                    if(NormalizeTwinStem(wd.Name)==stem){
                        matchedWired=wd;
                        matchCount++;
                    }
                }
                if(matchCount!=1||matchedWired==null)continue;
                var wdView=viewOf(matchedWired);
                BatteryView dummy;
                if(!FoldTwin(wlView,wdView,out dummy))continue;
                consumedWired.Add(matchedWired.Id);
                map[wl.Id]=matchedWired;
            }
            return map;
        }
        internal readonly List<WirelessCard> Cards=new List<WirelessCard>();
        internal readonly List<WirelessCard> All=new List<WirelessCard>();
        internal int Start,End;
        internal float Footer;
        internal bool ReaderNotice;
        internal const int ReaderNoticeHeight=24;
        internal bool HasVolume=true;
        internal bool VolumeCollapsed;
        internal bool AllHidden;
        internal bool HasSupporterStrip;
        internal bool HasCompactSupporterBadge;
        internal float SupporterStripTop;
        internal RectangleF SupporterStripRect;
        internal RectangleF CompactSupporterRect;
        internal const float SupporterStripHeight=28f;
        internal const float SupporterStripGap=6f;
        internal const float CompactSupporterWidth=78f;
        internal bool InlineApps;
        internal bool InlineLoaded;
        internal int InlineTotal;
        internal float InlineAppsTop, InlineAppsBottom;
        internal RectangleF InlineHeaderRect, InlineHeaderTextRect, InlineRefreshRect, InlineEmptyRect, InlineMoreRect;
        internal readonly List<InlineAppRow> InlineRows = new List<InlineAppRow>();
        internal sealed class InlineAppRow {
            internal AudioAppSession Session;
            internal RectangleF Rect;
            internal int Volume;
            internal bool Muted;
        }
        internal GridLayout Grid;
        internal float VolumeTop;
        internal RectangleF VolumeRect {get{return HasVolume?new RectangleF(0,VolumeTop,VisualDesign.PanelWidth,VisualDesign.SystemVolumeHeightFor(VolumeCollapsed)):new RectangleF(0,VolumeTop,VisualDesign.PanelWidth,0f);}}
        internal bool Paged {get{return Start>0||End<All.Count;}}
        internal Size Size {get{return new Size(VisualDesign.PanelWidth,(int)Footer+VisualDesign.FooterHeight+(ReaderNotice?ReaderNoticeHeight:0));}}
        internal const float InlineAppRowHeight=54f;
        internal const float InlineAppHeaderHeight=26f;
        internal const float InlineAppMoreHeight=26f;
        internal const float InlineAppEmptyHeight=32f;
        internal const float InlineAppPadding=6f;
        internal static float InlineAppSectionHeight(int count) {
            float body=count<=0?InlineAppEmptyHeight:Math.Min(2,count)*InlineAppRowHeight+(count>2?InlineAppMoreHeight:0);
            return InlineAppPadding+InlineAppHeaderHeight+body+InlineAppPadding;
        }
        internal static List<AudioAppSession> InlineSessionsFor(TrayContext owner) {
            var list=new List<AudioAppSession>();
            if(owner==null||owner.Audio==null||owner.Audio.AppSessions==null)return list;
            foreach(var session in owner.Audio.AppSessions) {
                if(session==null||String.IsNullOrEmpty(session.Key))continue;
                list.Add(session);
                if(list.Count>=2)break;
            }
            return list;
        }
        internal static int InlineSessionTotal(TrayContext owner) {
            if(owner==null||owner.Audio==null||owner.Audio.AppSessions==null)return 0;
            int count=0;
            foreach(var session in owner.Audio.AppSessions)if(session!=null&&!String.IsNullOrEmpty(session.Key))count++;
            return count;
        }
        internal static bool CanShowInlineAppVolume(TrayContext owner) {
            var pref=DeviceSettings.Current;
            return owner!=null&&pref!=null&&pref.InlineAppVolume&&owner.AudioControlsAvailable&&VisualDesign.RingLayout&&!VisualDesign.GridLayout;
        }
        internal static WirelessLayout Build(TrayContext owner,int offset,int maximumHeight,bool includeHidden=false,int controlOffset=0,bool includeInlineAppVolume=false) {
            var layout=new WirelessLayout();if(owner==null)return layout;
            var pref=DeviceSettings.Current??new AudioBindings();var now=owner.ClockNow;
            var wirelessDevices=owner.WirelessDevices??new WirelessDevice[0];
            layout.VolumeCollapsed=pref.VolumeCollapsed;layout.HasVolume=!pref.HideMainPanelVolume;string folded=null;
            layout.InlineApps=includeInlineAppVolume&&CanShowInlineAppVolume(owner)&&layout.HasVolume;
            layout.InlineLoaded=owner.Audio!=null&&owner.Audio.AppSessionsLoaded;
            layout.InlineTotal=layout.InlineApps?InlineSessionTotal(owner):0;
            float inlineReserve=layout.InlineApps?InlineAppSectionHeight(layout.InlineTotal):0f;
            layout.ReaderNotice=owner.ReaderFailureVisible;
            if(layout.ReaderNotice)maximumHeight-=ReaderNoticeHeight;
            if(owner.NativeMousePresent){
                var mouse=UiState.Mouse(owner.Current,owner.LastGood,now,owner.NativeMouseLastInputUtc);
                var twin=WiredTwin(wirelessDevices);BatteryView merged;
                if(twin!=null&&FoldTwin(mouse,owner.ViewWirelessDevice(twin,now),out merged))folded=twin.Id;else merged=mouse;
                layout.All.Add(new WirelessCard {Id="native:mouse",Name=owner.EffectiveNativeMouseName(pref),Kind="mouse",Battery=merged,NativeMouse=true,Dpi=owner.Dpi});
            }
            WirelessDevice[] genericCandidates=wirelessDevices;
            if(folded!=null){
                var filtered=new List<WirelessDevice>(wirelessDevices.Length);
                for(int i=0;i<wirelessDevices.Length;i++)if(wirelessDevices[i]!=null&&wirelessDevices[i].Id!=folded)filtered.Add(wirelessDevices[i]);
                genericCandidates=filtered.ToArray();
            }
            var genericTwins=FindGenericWiredTwins(genericCandidates,delegate(WirelessDevice d){return owner.ViewWirelessDevice(d,now);});
            var foldedWiredIds=new HashSet<string>(StringComparer.Ordinal);
            foreach(var kv in genericTwins)if(kv.Value!=null)foldedWiredIds.Add(kv.Value.Id);
            foreach(var device in wirelessDevices) {
                if(device==null||String.IsNullOrEmpty(device.Id))continue;
                if(folded!=null&&device.Id==folded)continue;
                if(foldedWiredIds.Contains(device.Id))continue;
                string alias;string name=pref.DeviceAliases!=null&&pref.DeviceAliases.TryGetValue(device.Id,out alias)&&!String.IsNullOrWhiteSpace(alias)?alias:(!String.IsNullOrWhiteSpace(device.Name)?device.Name:"无线设备");
                var view=owner.ViewWirelessDevice(device,now);
                WirelessDevice wiredPartner;
                if(genericTwins.TryGetValue(device.Id,out wiredPartner)&&wiredPartner!=null){
                    var wdView=owner.ViewWirelessDevice(wiredPartner,now);
                    BatteryView mergedGeneric;
                    if(FoldTwin(view,wdView,out mergedGeneric)){
                        mergedGeneric.Name=name;
                        view=mergedGeneric;
                    }
                }
                string eta=owner.EstimatedRemainingText(device.Id,view,true);
                string baseSub=view.WiredCharging&&view.Fresh?"有线充电中":Subtitle(device,view);
                string sub=!String.IsNullOrEmpty(eta)?baseSub+" · "+eta:(view.WiredCharging&&view.Fresh?baseSub:null);
                layout.All.Add(new WirelessCard {Id=device.Id,Name=name,Kind=device.Kind,Device=device,Buds=device.Buds,Battery=view,Subtitle=sub});
            }
            if(VisualDesign.ShouldShowHeadset(owner.Headset))layout.All.Add(new WirelessCard {Id="native:headset",Name=!String.IsNullOrWhiteSpace(pref.HeadsetAlias)?pref.HeadsetAlias:"HyperX Cloud Alpha",Kind="headset",Battery=UiState.Headset(owner.Headset,now),NativeHeadset=true});
            else {
                var audio=UiState.AudioCard(owner.Audio,pref,owner.Headset,wirelessDevices);
                if(audio!=null)layout.All.Add(new WirelessCard {Id="native:audio",Name=audio.Title??"耳机",Kind=audio.Kind??"headset",Subtitle=audio.Subtitle,AudioOnly=true});
            }
            if(pref.ShowcaseDevices!=null&&pref.ShowcaseDevices.Count>0){
                DateTime todayLocal=DateTime.Now;
                for(int si=0;si<pref.ShowcaseDevices.Count;si++){
                    var sd=pref.ShowcaseDevices[si];
                    if(sd==null||sd.Hidden||!sd.ShowInTrayPanel||String.IsNullOrEmpty(sd.Id))continue;
                    if(FindMatchedActiveDeviceForShowcaseCore(sd,owner.NativeMousePresent,owner.Headset,wirelessDevices,owner.Audio,pref)!=null)continue;
                    if(sd.HasAudioCapability){
                        layout.All.Add(new WirelessCard {
                            Id=sd.Id,
                            Name=sd.Name??"音频设备",
                            Kind=ShowcaseDeviceEntry.NormalizeKind(sd.Kind),
                            Subtitle=ShowcaseAudioSubtitle(sd,owner.Audio),
                            ShowcaseAudio=true,
                            Showcase=sd.Clone()
                        });
                    }else{
                        layout.All.Add(new WirelessCard {
                            Id=sd.Id,
                            Name=sd.Name??"桌面设备",
                            Kind=ShowcaseDeviceEntry.NormalizeKind(sd.Kind),
                            Subtitle=sd.FormatCardSubtitle(todayLocal,false),
                            ShowcaseDisplay=true,
                            Showcase=sd.Clone()
                        });
                    }
                }
            }
            ApplyManualMerges(layout.All, pref);
            var hiddenIds=pref.HiddenDeviceIds??new List<string>();
            var hidden=new HashSet<string>(hiddenIds,StringComparer.Ordinal);
            var suppressedHidden=new HashSet<string>(StringComparer.Ordinal);
            foreach(var card in layout.All)if(card!=null&&!String.IsNullOrEmpty(card.MergedPartnerId))suppressedHidden.Add(card.MergedPartnerId);
            if(pref.ManualMergedPairs!=null)foreach(var pair in pref.ManualMergedPairs){
                if(pair==null||String.IsNullOrEmpty(pair.PrimaryId)||String.IsNullOrEmpty(pair.SecondaryId)||String.Equals(pair.PrimaryId,pair.SecondaryId,StringComparison.Ordinal))continue;
                if(hidden.Contains(pair.PrimaryId)&&hidden.Contains(pair.SecondaryId))suppressedHidden.Add(pair.SecondaryId);
            }
            if(includeHidden)foreach(string id in hiddenIds)if(!String.IsNullOrEmpty(id)&&!AudioBindings.IsShowcaseDeviceKey(id)&&!suppressedHidden.Contains(id)&&!layout.All.Exists(delegate(WirelessCard card){return card.Id==id;})) {
                bool isAudio=id=="native:audio";
                string alias;string name=id=="native:mouse"?(!String.IsNullOrWhiteSpace(pref.MouseAlias)?pref.MouseAlias:"ATK A9 Air+"):id=="native:headset"?(!String.IsNullOrWhiteSpace(pref.HeadsetAlias)?pref.HeadsetAlias:"HyperX Cloud Alpha"):isAudio?"耳机":(pref.DeviceAliases!=null&&pref.DeviceAliases.TryGetValue(id,out alias)&&!String.IsNullOrWhiteSpace(alias)?alias:"已隐藏设备");
                var offlineCard=new WirelessCard {Id=id,Name=name,Kind=isAudio?"headset":"device",AudioOnly=isAudio,Battery=isAudio?null:new BatteryView {Name=name},Subtitle=isAudio?"音频设备未连接":"设备未连接"};
                if(pref.ManualMergedPairs!=null)foreach(var pair in pref.ManualMergedPairs){
                    if(pair!=null&&String.Equals(pair.PrimaryId,id,StringComparison.Ordinal)&&!String.IsNullOrEmpty(pair.SecondaryId)&&!String.Equals(pair.PrimaryId,pair.SecondaryId,StringComparison.Ordinal)){
                        offlineCard.MergedPartnerId=pair.SecondaryId;
                        offlineCard.MergedPartnerName=String.IsNullOrWhiteSpace(pair.SecondaryName)?pair.SecondaryId:pair.SecondaryName;
                        break;
                    }
                }
                layout.All.Add(offlineCard);
            }
            var discovered=new List<WirelessCard>(layout.All);layout.All.Clear();var added=new HashSet<string>(StringComparer.Ordinal);
            Action<WirelessCard> add=delegate(WirelessCard card){if(card==null||!added.Add(card.Id))return;card.Hidden=hidden.Contains(card.Id);if(includeHidden||!card.Hidden)layout.All.Add(card);};
            if(pref.DeviceOrder!=null)foreach(string id in pref.DeviceOrder)add(discovered.Find(delegate(WirelessCard card){return card.Id==id;}));
            foreach(var card in discovered)add(card);
            layout.AllHidden=layout.All.Count==0&&discovered.Count>0;
            if(layout.All.Count==0)layout.All.Add(new WirelessCard {Id="empty",Name="无线设备",Kind="device",Battery=new BatteryView {Name="无线设备"},Subtitle=owner.GenericScanning?"正在识别设备…":layout.AllHidden?EmptyReason(owner,true):"点这里查看原因"});
            var activeSupporter=SupporterBadgeVerifier.ResolveActive(pref);
            bool trialActive=activeSupporter==null&&SupporterTrialManager.IsTrialActive;
            string supMode=AudioBindings.NormalizePopupSupporterMode(pref.PopupSupporterMode);
            layout.HasSupporterStrip=(activeSupporter!=null&&supMode=="card")||trialActive;
            layout.HasCompactSupporterBadge=activeSupporter!=null&&supMode=="compact";
            float stripReserve=layout.HasSupporterStrip?(SupporterStripHeight+SupporterStripGap):0f;
            if(VisualDesign.GridLayout){GridLayout.Arrange(layout,offset,maximumHeight,controlOffset);return layout;}
            layout.Start=Math.Max(0,Math.Min(offset,layout.All.Count-1));
            float y=0;int end=layout.Start;
            foreach(var card in layout.All.GetRange(layout.Start,layout.All.Count-layout.Start)) {
                if(layout.Cards.Count>0&&y+card.Height+VisualDesign.DeviceGap+layout.VolumeRect.Height+inlineReserve+stripReserve+VisualDesign.MainFooterGap+VisualDesign.FooterHeight>maximumHeight)break;
                card.Top=y;layout.Cards.Add(card);y+=card.Height+VisualDesign.DeviceGap;end++;
            }
            layout.End=end;layout.VolumeTop=Math.Max(0,y-(!layout.HasVolume&&layout.Cards.Count>0?VisualDesign.DeviceGap:0));
            float afterMainBottom=layout.VolumeRect.Bottom;
            if(layout.InlineApps) {
                layout.InlineAppsTop=layout.VolumeRect.Bottom;
                layout.InlineAppsBottom=layout.InlineAppsTop+InlineAppSectionHeight(layout.InlineTotal);
                layout.InlineHeaderRect=new RectangleF(8f,layout.InlineAppsTop+InlineAppPadding,VisualDesign.PanelWidth-16f,InlineAppHeaderHeight);
                layout.InlineHeaderTextRect=new RectangleF(32f,layout.InlineHeaderRect.Y+3f,VisualDesign.PanelWidth-88f,InlineAppHeaderHeight-4f);
                layout.InlineRefreshRect=new RectangleF(VisualDesign.PanelWidth-52f,layout.InlineHeaderRect.Y+1f,42f,InlineAppHeaderHeight-2f);
                float rowTop=layout.InlineHeaderRect.Bottom;
                var sessions=InlineSessionsFor(owner);
                for(int i=0;i<sessions.Count;i++) {
                    var session=sessions[i];
                    var row=new InlineAppRow {Session=session,Rect=new RectangleF(8f,rowTop,VisualDesign.PanelWidth-16f,InlineAppRowHeight)};
                    int? desired=owner.DesiredSessionVolume(session.Key);
                    bool? muted=owner.DesiredSessionMute(session.Key);
                    row.Volume=Math.Max(0,Math.Min(100,desired??session.VolumePercent));
                    row.Muted=muted??session.Muted;
                    layout.InlineRows.Add(row);
                    rowTop+=InlineAppRowHeight;
                }
                if(layout.InlineTotal==0) {
                    layout.InlineEmptyRect=new RectangleF(8f,rowTop,VisualDesign.PanelWidth-16f,InlineAppEmptyHeight);
                }else if(layout.InlineTotal>2) {
                    layout.InlineMoreRect=new RectangleF(8f,rowTop,VisualDesign.PanelWidth-16f,InlineAppMoreHeight);
                }
                afterMainBottom=layout.InlineAppsBottom;
            }
            if(layout.HasSupporterStrip){
                layout.SupporterStripTop=afterMainBottom+SupporterStripGap;
                layout.SupporterStripRect=new RectangleF(0f,layout.SupporterStripTop,VisualDesign.PanelWidth,SupporterStripHeight);
                layout.Footer=layout.SupporterStripRect.Bottom+VisualDesign.MainFooterGap;
            }else{
                layout.Footer=afterMainBottom+VisualDesign.MainFooterGap;
            }
            if(layout.HasCompactSupporterBadge){
                var moreRect=VisualDesign.FooterMoreRect(layout.Footer);
                float rightEdge=(layout.Paged?VisualDesign.FooterPageRect(layout.Footer,false).Left:moreRect.Left)-5f;
                layout.CompactSupporterRect=new RectangleF(rightEdge-CompactSupporterWidth,moreRect.Y,CompactSupporterWidth,moreRect.Height);
            }
            return layout;
        }
        static readonly string[] AudioModelNoiseTokens = new[] {
            "headphones","headphone","headset","earphones","earphone","earbuds","microphone","speakers","speaker",
            "hands-free","ag audio","stereo","wireless","gaming","transceiver","edition","bluetooth","ble","adapter","rgb",
            "2.4ghz","2.4g","dongle","receiver","usb audio",
            "chat","game","audio","usb","蓝牙","无线","接收器","头戴式耳机","头戴耳机","耳机","麦克风","扬声器","音箱"
        };

        internal static string ExtractAudioModelStem(string rawName) {
            if (String.IsNullOrWhiteSpace(rawName)) return "";
            string candidate = rawName.Trim();
            int openIdx = candidate.LastIndexOf('(');
            int closeIdx = candidate.LastIndexOf(')');
            if (openIdx >= 0 && closeIdx > openIdx + 2) {
                string inside = candidate.Substring(openIdx + 1, closeIdx - openIdx - 1).Trim();
                if (inside.Length >= 4) candidate = inside;
            }
            string s = candidate.ToLowerInvariant();
            for (int i = 0; i < AudioModelNoiseTokens.Length; i++) {
                s = s.Replace(AudioModelNoiseTokens[i], " ");
            }
            var sb = new System.Text.StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++) {
                char ch = s[i];
                if (Char.IsLetterOrDigit(ch)) sb.Append(ch);
            }
            return sb.ToString();
        }

        static void AddAudioStemIfValid(List<string> dst, string raw) {
            string stem = ExtractAudioModelStem(raw);
            if (stem.Length >= 6 && !dst.Contains(stem)) dst.Add(stem);
        }

        static bool StemsMatch(string a, string b) {
            if (String.IsNullOrEmpty(a) || String.IsNullOrEmpty(b)) return false;
            if (a.Length < 6 || b.Length < 6) return false;
            if (String.Equals(a, b, StringComparison.Ordinal)) return true;
            string shorter = a.Length <= b.Length ? a : b;
            string longer = a.Length <= b.Length ? b : a;
            return shorter.Length >= 8 && longer.IndexOf(shorter, StringComparison.Ordinal) >= 0;
        }

        static readonly string[] UniversalTransportNoiseTokens = new[] {
            "headphones","headphone","headset","earphones","earphone","earbuds","microphone","speakers","speaker",
            "hands-free","ag audio","stereo","wireless","wired","gaming","transceiver","edition","bluetooth","ble",
            "adapter","rgb","2.4ghz","2.4g","dongle","receiver","usb audio","keyboard","mouse","gamepad","controller",
            "chat","game","audio","usb","蓝牙","无线","有线","接收器","头戴式耳机","头戴耳机","耳机","麦克风",
            "扬声器","音箱","鼠标","键盘","手柄","桌面展示"
        };

        static readonly string[] ModelVariantSuffixTokens = new[] {
            "ultra","plus","mini","lite","pro","max","air","se","v2","v3","v4","he","rt","gt","fe","xl","xs","x","2","3"
        };

        internal static string ExtractUniversalModelStem(string rawName) {
            if (String.IsNullOrWhiteSpace(rawName)) return "";
            string candidate = rawName.Trim();
            int openIdx = candidate.LastIndexOf('(');
            int closeIdx = candidate.LastIndexOf(')');
            if (openIdx >= 0 && closeIdx > openIdx + 2) {
                string inside = candidate.Substring(openIdx + 1, closeIdx - openIdx - 1).Trim();
                if (inside.Length >= 4) candidate = inside;
            }
            string s = candidate.ToLowerInvariant().Replace("+", "plus");
            for (int i = 0; i < UniversalTransportNoiseTokens.Length; i++) {
                s = s.Replace(UniversalTransportNoiseTokens[i], " ");
            }
            var sb = new System.Text.StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++) {
                char ch = s[i];
                if (Char.IsLetterOrDigit(ch)) sb.Append(ch);
            }
            return sb.ToString();
        }

        static bool HasVariantSuffixMarker(string leftover) {
            if (String.IsNullOrEmpty(leftover)) return false;
            string clean = leftover.ToLowerInvariant();
            for (int i = 0; i < ModelVariantSuffixTokens.Length; i++) {
                string tok = ModelVariantSuffixTokens[i];
                if (String.Equals(clean, tok, StringComparison.Ordinal)) return true;
                if (tok.Length >= 2 && clean.IndexOf(tok, StringComparison.Ordinal) >= 0) return true;
            }
            // Trailing digit(s) also distinguish model generations (e.g. X1 vs X12)
            for (int i = 0; i < clean.Length; i++) {
                if (Char.IsDigit(clean[i])) return true;
            }
            return false;
        }

        internal static bool UniversalStemsMatch(string a, string b) {
            if (String.IsNullOrEmpty(a) || String.IsNullOrEmpty(b)) return false;
            if (a.Length < 5 || b.Length < 5) return false;
            if (String.Equals(a, b, StringComparison.Ordinal)) return true;
            string shorter = a.Length <= b.Length ? a : b;
            string longer = a.Length <= b.Length ? b : a;
            if (shorter.Length < 8) return false;
            int idx = longer.IndexOf(shorter, StringComparison.Ordinal);
            if (idx < 0) return false;
            string prefix = idx > 0 ? longer.Substring(0, idx) : "";
            string suffix = idx + shorter.Length < longer.Length ? longer.Substring(idx + shorter.Length) : "";
            if (HasVariantSuffixMarker(prefix) || HasVariantSuffixMarker(suffix)) return false;
            return true;
        }

        static void AddUniversalStemIfValid(List<string> dst, string raw) {
            string stem = ExtractUniversalModelStem(raw);
            if (stem.Length >= 5 && !dst.Contains(stem)) dst.Add(stem);
        }

        internal static string FindMatchedActiveDeviceForShowcase(ShowcaseDeviceEntry sd, TrayContext owner, AudioBindings pref) {
            if (sd == null || owner == null) return null;
            return FindMatchedActiveDeviceForShowcaseCore(sd, owner.NativeMousePresent, owner.Headset, owner.WirelessDevices, owner.Audio, pref);
        }

        internal static string FindMatchedActiveDeviceForShowcaseCore(ShowcaseDeviceEntry sd, bool nativeMousePresent, HeadsetReading headset, WirelessDevice[] wirelessDevices, AudioReading audio, AudioBindings pref) {
            if (sd == null) return null;
            var activeByVidPid = new Dictionary<long, string>();
            if (nativeMousePresent) activeByVidPid[((long)0x373B << 16) | 0x1278] = "native:mouse";
            bool headsetLive = VisualDesign.ShouldShowHeadset(headset);
            if (headsetLive) activeByVidPid[((long)0x03F0 << 16) | 0x098D] = "native:headset";
            if (wirelessDevices != null) {
                for (int wi = 0; wi < wirelessDevices.Length; wi++) {
                    var wd = wirelessDevices[wi];
                    if (wd != null && wd.VendorId.HasValue && wd.ProductId.HasValue && !String.IsNullOrEmpty(wd.Id)) {
                        long vp = ((long)(wd.VendorId.Value & 0xFFFF) << 16) | (uint)(wd.ProductId.Value & 0xFFFF);
                        if (!activeByVidPid.ContainsKey(vp)) activeByVidPid[vp] = wd.Id;
                    }
                }
            }
            // Rule 1: Exact VID:PID match across all device kinds
            if (sd.VendorId.HasValue && sd.ProductId.HasValue) {
                long vp = ((long)(sd.VendorId.Value & 0xFFFF) << 16) | (uint)(sd.ProductId.Value & 0xFFFF);
                string vidPidTarget;
                if (activeByVidPid.TryGetValue(vp, out vidPidTarget)) return vidPidTarget;
            }

            // Rule 2: Audio showcase card <-> live headset/earbuds (never merge standalone mic or speaker)
            string normKind = ShowcaseDeviceEntry.NormalizeKind(sd.Kind);
            string normRole = ShowcaseDeviceEntry.NormalizeAudioRole(sd.AudioRole);
            if (sd.HasAudioCapability && (normKind == "headset" || normKind == "earbuds") && normRole != "input") {
                AudioDeviceChoice outEp = !String.IsNullOrWhiteSpace(sd.OutputEndpointId) ? FindAudioEndpoint(audio, sd.OutputEndpointId, 0) : null;
                AudioDeviceChoice inEp = !String.IsNullOrWhiteSpace(sd.InputEndpointId) ? FindAudioEndpoint(audio, sd.InputEndpointId, 1) : null;

                // 2A: Native HyperX headset strong match
                if (headsetLive) {
                    if (!String.IsNullOrWhiteSpace(sd.OutputEndpointId)) {
                        if (audio != null && !String.IsNullOrWhiteSpace(audio.HeadsetId) && AudioControl.SameId(sd.OutputEndpointId, audio.HeadsetId)) return "native:headset";
                        if (pref != null && !String.IsNullOrWhiteSpace(pref.HeadsetEndpointId) && AudioControl.SameId(sd.OutputEndpointId, pref.HeadsetEndpointId)) return "native:headset";
                    }
                    if (outEp != null && AudioControl.IsHyperXEndpoint(outEp.InterfaceName, outEp.Name, outEp.Flow)) return "native:headset";
                    if (inEp != null && AudioControl.IsHyperXEndpoint(inEp.InterfaceName, inEp.Name, inEp.Flow)) return "native:headset";
                    string nameStem = ExtractAudioModelStem(sd.Name);
                    if (nameStem.IndexOf("hyperxcloudalpha", StringComparison.Ordinal) >= 0) return "native:headset";
                }

                // 2B: Generic wireless headset/earbuds model stem match (unique match only)
                var showcaseAudioStems = new List<string>();
                AddAudioStemIfValid(showcaseAudioStems, sd.Name);
                if (outEp != null) {
                    AddAudioStemIfValid(showcaseAudioStems, outEp.InterfaceName);
                    AddAudioStemIfValid(showcaseAudioStems, outEp.Name);
                }
                if (inEp != null) {
                    AddAudioStemIfValid(showcaseAudioStems, inEp.InterfaceName);
                }
                if (showcaseAudioStems.Count > 0) {
                    string uniqueAudioHit = null;
                    Action<string, List<string>> testAudioCandidate = delegate(string candId, List<string> candStems) {
                        if (String.IsNullOrEmpty(candId) || candStems.Count == 0) return;
                        bool hit = false;
                        for (int i = 0; i < showcaseAudioStems.Count && !hit; i++) {
                            for (int j = 0; j < candStems.Count; j++) {
                                if (StemsMatch(showcaseAudioStems[i], candStems[j])) {
                                    hit = true;
                                    break;
                                }
                            }
                        }
                        if (!hit) return;
                        if (uniqueAudioHit == null) uniqueAudioHit = candId;
                        else if (!String.Equals(uniqueAudioHit, candId, StringComparison.Ordinal)) uniqueAudioHit = "__AMBIGUOUS__";
                    };

                    if (headsetLive) {
                        var hxStems = new List<string>();
                        if (headset != null) AddAudioStemIfValid(hxStems, headset.Product);
                        AddAudioStemIfValid(hxStems, "HyperX Cloud Alpha");
                        testAudioCandidate("native:headset", hxStems);
                    }
                    if (wirelessDevices != null) {
                        for (int wi = 0; wi < wirelessDevices.Length; wi++) {
                            var wd = wirelessDevices[wi];
                            if (wd == null || String.IsNullOrEmpty(wd.Id)) continue;
                            if (wd.Kind != "headset" && wd.Kind != "earbuds") continue;
                            var wdStems = new List<string>();
                            AddAudioStemIfValid(wdStems, wd.Name);
                            testAudioCandidate(wd.Id, wdStems);
                        }
                    }
                    if (uniqueAudioHit != null && uniqueAudioHit != "__AMBIGUOUS__") return uniqueAudioHit;
                }
            }

            // Rule 3: Universal kind + normalized model stem unique match for all peripheral kinds
            // (mouse, keyboard, gamepad, headset, earbuds). Strictly excludes standalone mic/speaker/other & pure inputs.
            if (normKind != "mouse" && normKind != "keyboard" && normKind != "gamepad" && normKind != "headset" && normKind != "earbuds") return null;
            if (normRole == "input") return null;
            string showcaseStem = ExtractUniversalModelStem(sd.Name);
            if (showcaseStem.Length < 5) return null;

            string uniqueHit = null;
            Action<string, List<string>> testUniversal = delegate(string candId, List<string> candStems) {
                if (String.IsNullOrEmpty(candId) || candStems.Count == 0) return;
                bool hit = false;
                for (int i = 0; i < candStems.Count; i++) {
                    if (UniversalStemsMatch(showcaseStem, candStems[i])) {
                        hit = true;
                        break;
                    }
                }
                if (!hit) return;
                if (uniqueHit == null) uniqueHit = candId;
                else if (!String.Equals(uniqueHit, candId, StringComparison.Ordinal)) uniqueHit = "__AMBIGUOUS__";
            };

            if (nativeMousePresent && normKind == "mouse") {
                var mStems = new List<string>();
                AddUniversalStemIfValid(mStems, "ATK A9 Air+");
                if (pref != null && !String.IsNullOrWhiteSpace(pref.MouseAlias)) AddUniversalStemIfValid(mStems, pref.MouseAlias);
                testUniversal("native:mouse", mStems);
            }
            if (headsetLive && normKind == "headset") {
                var hStems = new List<string>();
                if (headset != null) AddUniversalStemIfValid(hStems, headset.Product);
                AddUniversalStemIfValid(hStems, "HyperX Cloud Alpha");
                if (pref != null && !String.IsNullOrWhiteSpace(pref.HeadsetAlias)) AddUniversalStemIfValid(hStems, pref.HeadsetAlias);
                testUniversal("native:headset", hStems);
            }
            if (wirelessDevices != null) {
                for (int wi = 0; wi < wirelessDevices.Length; wi++) {
                    var wd = wirelessDevices[wi];
                    if (wd == null || String.IsNullOrEmpty(wd.Id)) continue;
                    string wdKind = ShowcaseDeviceEntry.NormalizeKind(wd.Kind);
                    if (!String.Equals(wdKind, normKind, StringComparison.Ordinal)) continue;
                    var wdStems = new List<string>();
                    AddUniversalStemIfValid(wdStems, wd.Name);
                    string alias;
                    if (pref != null && pref.DeviceAliases != null && pref.DeviceAliases.TryGetValue(wd.Id, out alias) && !String.IsNullOrWhiteSpace(alias)) {
                        AddUniversalStemIfValid(wdStems, alias);
                    }
                    testUniversal(wd.Id, wdStems);
                }
            }
            return (uniqueHit != null && uniqueHit != "__AMBIGUOUS__") ? uniqueHit : null;
        }

        internal static AudioDeviceChoice FindAudioEndpoint(AudioReading audio, string endpointId, int flow) {
            if (audio == null || audio.Devices == null || String.IsNullOrWhiteSpace(endpointId)) return null;
            for (int i = 0; i < audio.Devices.Length; i++) {
                var d = audio.Devices[i];
                if (d != null && d.Flow == flow && AudioControl.SameId(d.Id, endpointId)) return d;
            }
            return null;
        }
        internal static bool HasTrayShowcaseAudioCards(AudioBindings pref) {
            if (pref == null || pref.ShowcaseDevices == null) return false;
            for (int i = 0; i < pref.ShowcaseDevices.Count; i++) {
                var sd = pref.ShowcaseDevices[i];
                if (sd != null && !sd.Hidden && sd.ShowInTrayPanel && sd.HasAudioCapability) return true;
            }
            return false;
        }
        internal static bool HasTrayShowcaseCards(AudioBindings pref) {
            if (pref == null || pref.ShowcaseDevices == null) return false;
            for (int i = 0; i < pref.ShowcaseDevices.Count; i++) {
                var sd = pref.ShowcaseDevices[i];
                if (sd != null && !sd.Hidden && sd.ShowInTrayPanel && !String.IsNullOrEmpty(sd.Id)) return true;
            }
            return false;
        }
        internal static string ShowcaseAudioSubtitle(ShowcaseDeviceEntry entry, AudioReading audio) {
            if (entry == null) return "桌面展示";
            string role = ShowcaseDeviceEntry.NormalizeAudioRole(entry.AudioRole);
            if (role == "none" || !entry.HasAudioCapability) {
                return !String.IsNullOrWhiteSpace(entry.Subtitle) ? entry.Subtitle : (!String.IsNullOrWhiteSpace(entry.TransportLabel) ? entry.TransportLabel : "桌面展示");
            }
            bool outAvail = !String.IsNullOrWhiteSpace(entry.OutputEndpointId) && FindAudioEndpoint(audio, entry.OutputEndpointId, 0) != null;
            var inDev = !String.IsNullOrWhiteSpace(entry.InputEndpointId) ? FindAudioEndpoint(audio, entry.InputEndpointId, 1) : null;
            bool inAvail = inDev != null;
            bool isDefOut = outAvail && audio != null && AudioControl.SameId(audio.ConsoleOutputId, entry.OutputEndpointId);
            bool isDefIn = inAvail && audio != null && AudioControl.SameId(audio.ConsoleInputId, entry.InputEndpointId);
            bool micMuted = inDev != null && inDev.Muted == true;
            if (role == "output") {
                if (!outAvail) return "输出设备未连接";
                return isDefOut ? "当前默认输出" : "输出就绪";
            }
            if (role == "input") {
                if (!inAvail) return "麦克风未连接";
                if (micMuted) return isDefIn ? "默认麦克风 · 已静音" : "麦克风已静音";
                return isDefIn ? "当前默认麦克风 · 开麦中" : "麦克风就绪";
            }
            // combo
            if (!outAvail && !inAvail) return "音频设备未连接";
            var parts = new List<string>();
            if (outAvail) parts.Add(isDefOut ? "默认输出" : "输出就绪");
            if (inAvail) parts.Add(micMuted ? "已静音" : (isDefIn ? "默认麦" : "开麦"));
            return String.Join(" · ", parts.ToArray());
        }
        internal static string ShowcaseAudioGridLabel(ShowcaseDeviceEntry entry, AudioReading audio) {
            if (entry == null) return "展示";
            string role = ShowcaseDeviceEntry.NormalizeAudioRole(entry.AudioRole);
            if (role == "output") {
                bool outAvail = !String.IsNullOrWhiteSpace(entry.OutputEndpointId) && FindAudioEndpoint(audio, entry.OutputEndpointId, 0) != null;
                if (!outAvail) return "未连接";
                return audio != null && AudioControl.SameId(audio.ConsoleOutputId, entry.OutputEndpointId) ? "默认输出" : "输出就绪";
            }
            var inDev = !String.IsNullOrWhiteSpace(entry.InputEndpointId) ? FindAudioEndpoint(audio, entry.InputEndpointId, 1) : null;
            if (inDev != null) {
                if (inDev.Muted == true) return "已静音";
                if (audio != null && AudioControl.SameId(audio.ConsoleInputId, entry.InputEndpointId)) return "默认麦";
                return "开麦";
            }
            if (role == "combo" && !String.IsNullOrWhiteSpace(entry.OutputEndpointId) && FindAudioEndpoint(audio, entry.OutputEndpointId, 0) != null) {
                return audio != null && AudioControl.SameId(audio.ConsoleOutputId, entry.OutputEndpointId) ? "默认输出" : "输出就绪";
            }
            return "未连接";
        }
        internal static void ApplyManualMerges(List<WirelessCard> cards, AudioBindings pref) {
            if(cards==null||cards.Count==0||pref==null||pref.ManualMergedPairs==null||pref.ManualMergedPairs.Count==0)return;
            for(int p=0;p<pref.ManualMergedPairs.Count;p++) {
                var pair=pref.ManualMergedPairs[p];
                if(pair==null||String.IsNullOrEmpty(pair.PrimaryId)||String.IsNullOrEmpty(pair.SecondaryId)||String.Equals(pair.PrimaryId,pair.SecondaryId,StringComparison.Ordinal))continue;
                int priIdx=-1, secIdx=-1;
                for(int i=0;i<cards.Count;i++) {
                    var c=cards[i];
                    if(c==null||c.AudioOnly||c.ShowcaseAudio||AudioBindings.IsShowcaseDeviceKey(c.Id))continue;
                    if(priIdx<0&&String.Equals(c.Id,pair.PrimaryId,StringComparison.Ordinal))priIdx=i;
                    else if(secIdx<0&&String.Equals(c.Id,pair.SecondaryId,StringComparison.Ordinal))secIdx=i;
                }
                if(priIdx>=0&&secIdx>=0&&priIdx!=secIdx) {
                    var pri=cards[priIdx];
                    var sec=cards[secIdx];
                    var best=DeviceMergeHelper.SelectBestView(pri.Battery,sec.Battery,pri.Name);
                    pri.Battery=best;
                    pri.MergedPartnerId=sec.Id;
                    pri.MergedPartnerName=String.IsNullOrWhiteSpace(sec.Name)?pair.SecondaryName:sec.Name;
                    if(pri.Device==null&&sec.Device!=null)pri.Device=sec.Device;
                    string tag="双连接已合并";
                    if(String.IsNullOrEmpty(pri.Subtitle))pri.Subtitle=tag;
                    else if(!pri.Subtitle.StartsWith(tag,StringComparison.Ordinal))pri.Subtitle=tag+" · "+pri.Subtitle;
                    cards.RemoveAt(secIdx);
                } else if(priIdx>=0) {
                    var pri=cards[priIdx];
                    pri.MergedPartnerId=pair.SecondaryId;
                    pri.MergedPartnerName=String.IsNullOrWhiteSpace(pair.SecondaryName)?pair.SecondaryId:pair.SecondaryName;
                } else if(secIdx>=0) {
                    // Primary connection is offline/absent while secondary connection is present: project under PrimaryId so history/alerts/order stay unified!
                    var sec=cards[secIdx];
                    string alias;
                    string fallbackName=!String.IsNullOrWhiteSpace(pair.PrimaryName)?pair.PrimaryName:sec.Name;
                    string priName=pair.PrimaryId=="native:mouse"?(!String.IsNullOrWhiteSpace(pref.MouseAlias)?pref.MouseAlias:fallbackName)
                        :(pair.PrimaryId=="native:headset"?(!String.IsNullOrWhiteSpace(pref.HeadsetAlias)?pref.HeadsetAlias:fallbackName)
                        :(pref.DeviceAliases!=null&&pref.DeviceAliases.TryGetValue(pair.PrimaryId,out alias)&&!String.IsNullOrWhiteSpace(alias)?alias
                        :fallbackName));
                    sec.Id=pair.PrimaryId;
                    sec.Name=priName;
                    if(sec.Battery!=null)sec.Battery=DeviceMergeHelper.SelectBestView(null,sec.Battery,priName);
                    sec.MergedPartnerId=pair.SecondaryId;
                    sec.MergedPartnerName=String.IsNullOrWhiteSpace(pair.SecondaryName)?pair.SecondaryId:pair.SecondaryName;
                    string tag="双连接已合并";
                    if(String.IsNullOrEmpty(sec.Subtitle))sec.Subtitle=tag;
                    else if(!sec.Subtitle.StartsWith(tag,StringComparison.Ordinal))sec.Subtitle=tag+" · "+sec.Subtitle;
                }
            }
        }
        internal static string EmptyReason(TrayContext owner,bool allHidden) {
            if(allHidden)return "设备已隐藏，可在设备管理中恢复";
            if(owner==null)return "尚未连接兼容设备";
            if(owner.GenericScanning)return "正在识别设备…";
            if(!String.IsNullOrEmpty(owner.GenericError))return "设备读取组件暂不可用";
            var stepAside=VendorStepAsideHelper.Collect(owner.GenericHealth);
            if(stepAside.Count>0)return "检测到官方驱动正在运行，退出后恢复读取";
            return owner.GenericFailureCount>0||!String.IsNullOrEmpty(owner.GenericHealthSummary)?"部分读取器暂不可用":!String.IsNullOrEmpty(owner.GenericIdleSummary)?"设备暂未取得读数":!owner.GenericReady?"设备读取组件尚未就绪":"尚未连接兼容设备";
        }
        internal static BatteryView View(WirelessDevice device) {
            return View(device,DateTime.UtcNow,false,DateTime.MinValue);
        }
        internal static BatteryView View(WirelessDevice device,DateTime now,bool sessionConfirmed,DateTime lastActiveInputUtc,bool pollSkippedForIdleKeyboard=false) {
            if(device==null)return new BatteryView();
            double window=UiState.FreshWindowSeconds();
            bool system=device.SourceQuality=="system_property";
            bool directFresh=device.Fresh&&device.Online&&device.ConnectionState!="unconfirmed"&&device.ConnectionState!="disconnected"&&!system&&device.MeasurementState!="cached"&&UiState.Recent(device.ConfirmedTime,now,window);
            bool connectedSystemFresh=system&&device.Percent.HasValue&&device.Online&&device.ConnectionState!="disconnected"&&device.ConnectionState!="unconfirmed"&&device.MeasurementState!="cached"&&(device.QueryTime==DateTime.MinValue||UiState.Recent(device.QueryTime,now,window));
            bool passiveWindowFresh=!system&&device.Kind!="gamepad"&&sessionConfirmed&&device.Percent.HasValue&&device.ConnectionState!="disconnected"&&UiState.Recent(device.ConfirmedTime,now,window);
            DateTime chargeTime;bool chargeKnown=DateTime.TryParse(device.ChargingCheckedAtUtc,System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.AssumeUniversal|System.Globalization.DateTimeStyles.AdjustToUniversal,out chargeTime);
            bool staleChargingCache=device.Charging==true&&chargeKnown&&!UiState.Recent(chargeTime,now,window);
            bool activeInputFresh=!system&&!staleChargingCache&&sessionConfirmed&&device.Percent.HasValue&&device.ConnectionState!="disconnected"&&(device.Kind=="mouse"||device.Kind=="keyboard")&&UiState.Recent(device.ConfirmedTime,now,UiState.ActiveInputHoldCapSeconds)&&UiState.Recent(lastActiveInputUtc,now,window);
            bool idleKeyboardHold=pollSkippedForIdleKeyboard&&!system&&sessionConfirmed&&device.Kind=="keyboard"&&device.Online&&device.Percent.HasValue&&device.ConnectionState!="disconnected"&&device.ConnectionState!="unconfirmed"&&device.ConnectionState!="sleeping"&&device.MeasurementState!="sleeping"&&UiState.Recent(device.ConfirmedTime,now,1800.0);
            bool fresh=directFresh||connectedSystemFresh||passiveWindowFresh||activeInputFresh||idleKeyboardHold;
            bool charging=fresh&&!system&&device.Charging==true&&chargeKnown&&UiState.Recent(chargeTime,now,window);
            bool wiredCharging=charging&&(!String.IsNullOrEmpty(device.ChargingTwinId)||device.ChargingSource=="wired_twin"||device.ChargingSource=="wired");
            bool externalSpike=fresh&&!wiredCharging&&device.ExternalChargeSpike;
            return new BatteryView {Name=device.Name,Percent=device.Percent,Fresh=fresh,Charging=charging,WiredCharging=wiredCharging,ConfirmedAt=device.ConfirmedTime,Approximate=device.Approximate||externalSpike,Unconfirmed=device.Unconfirmed,ExternalChargeSpike=externalSpike,SystemProvided=system,QueriedAt=device.QueryTime};
        }
        internal static string Subtitle(WirelessDevice device,BatteryView value) {
            if(device==null||value==null)return "";
            if(device.Kind=="earbuds"&&device.Buds!=null&&device.Buds.HasAnyReading&&value.Fresh){
                return device.Buds.FormatTripleSummary();
            }
            if(!value.Fresh&&device.ConnectionState=="unconfirmed")return "连接待确认";
            if(device.ConnectionState=="disconnected"){
                if(device.Online&&value.Percent.HasValue&&!String.IsNullOrEmpty(value.TimeText))
                    return "设备休眠省电中 · 上次 "+value.TimeText;
                return value.Percent.HasValue&&!String.IsNullOrEmpty(value.TimeText)?"已断开 · 上次 "+value.TimeText:"设备已断开";
            }
            if(value.ExternalChargeSpike&&value.Fresh)return "外接充电中 · 电压虚高（拔线后更新真实电量）";
            if(value.WiredCharging&&value.Fresh)return "有线连接 · 充电中";
            if(value.SystemProvided&&value.Percent.HasValue)return "系统提供"+(String.IsNullOrEmpty(value.QueryText)?"":" · 最近查询 "+value.QueryText);
            if(value.Percent.HasValue&&!value.Fresh){
                if(device.Online&&(device.Kind=="mouse"||device.Kind=="keyboard")&&!String.IsNullOrEmpty(value.TimeText))
                    return "设备休眠省电中 · 上次 "+value.TimeText;
                return String.IsNullOrEmpty(value.TimeText)?"历史读数 · 时间未知":"上次确认 "+value.TimeText;
            }
            return value.Fresh?device.Transport+" · 已连接":device.Online?"电量暂不可读":"连接待确认";
        }
        internal static string RefreshText(WirelessDevice device){return device!=null&&device.RefreshScope=="provider"?"同步同组设备":"同步此设备";}
        internal static int[] EffectiveDpiStages(WirelessDevice device,AudioBindings pref=null){
            var cfg=pref??DeviceSettings.Current;
            if(cfg==null||!cfg.DpiControlEnabled||device==null||device.Kind!="mouse"||device.Dpi==null||!device.Dpi.Supported||device.Dpi.Stages==null||device.Dpi.Stages.Length==0)return new int[0];
            int[] custom=cfg.CustomDpiStagesForDevice(device.Id);
            if(custom==null){
                string partner=DeviceMergeHelper.PartnerId(cfg,device.Id);
                if(!String.IsNullOrEmpty(partner))custom=cfg.CustomDpiStagesForDevice(partner);
            }
            if(custom!=null&&custom.Length>0){
                var resolved=new List<int>();
                var seen=new HashSet<int>();
                if(device.Dpi.CanEditValue){
                    for(int i=0;i<custom.Length&&resolved.Count<6;i++){
                        int snapped=device.Dpi.SnapToStep(custom[i]);
                        if(WirelessDpi.ValidValue(snapped)&&seen.Add(snapped))resolved.Add(snapped);
                    }
                }else{
                    for(int i=0;i<custom.Length&&resolved.Count<6;i++){
                        int val=custom[i];
                        if(device.Dpi.HasStage(val)&&seen.Add(val))resolved.Add(val);
                    }
                }
                if(resolved.Count>0)return resolved.ToArray();
            }
            int cap=Math.Min(8,device.Dpi.Stages.Length);
            var fallback=new int[cap];
            Array.Copy(device.Dpi.Stages,fallback,cap);
            return fallback;
        }
        // Onboard stage lists may repeat a value (Razer V4 [800,800,1600]); when the shown list is the
        // hardware list in its original order, edit the slot at the same position instead of the first match.
        internal static int HardwareStageIndex(WirelessDevice device,int shownIndex,int value){
            int[] hw=device!=null&&device.Dpi!=null?device.Dpi.Stages:null;
            if(hw==null)return -1;
            if(!HasCustomDpiStages(device)&&shownIndex>=0&&shownIndex<hw.Length&&hw[shownIndex]==value)return shownIndex;
            return Array.IndexOf(hw,value);
        }
        internal static bool HasCustomDpiStages(WirelessDevice device,AudioBindings pref=null){
            var cfg=pref??DeviceSettings.Current;
            if(cfg==null||device==null)return false;
            if(cfg.CustomDpiStagesForDevice(device.Id)!=null)return true;
            string partner=DeviceMergeHelper.PartnerId(cfg,device.Id);
            return !String.IsNullOrEmpty(partner)&&cfg.CustomDpiStagesForDevice(partner)!=null;
        }
        internal static bool TryParseCustomDpiStages(string raw,int minDpi,int maxDpi,int stepDpi,int[] fixedAllowedStages,out int[] stages,out bool adjusted,out string error){
            stages=null;adjusted=false;error=null;
            string text=(raw??"").Trim();
            if(text.Length==0){error="请输入 1–6 个 DPI 数值（如 800, 1600, 3200）";return false;}
            string[] tokens=text.Split(new[] {',','，','、','/',';','；',' ','\t','\r','\n'},StringSplitOptions.RemoveEmptyEntries);
            if(tokens.Length==0){error="请输入 1–6 个 DPI 数值";return false;}
            if(tokens.Length>6){error="最多支持设置 6 个快捷档位";return false;}
            int lo=Math.Max(50,Math.Min(20000,minDpi));
            int hi=Math.Max(lo,Math.Min(65535,maxDpi));
            int step=Math.Max(1,Math.Min(1000,stepDpi));
            var list=new List<int>();
            var seen=new HashSet<int>();
            for(int i=0;i<tokens.Length;i++){
                int parsed;
                if(!Int32.TryParse(tokens[i].Trim(),System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out parsed)){
                    error="无效数值：「"+tokens[i].Trim()+"」（仅支持正整数，逗号或空格分隔）";return false;
                }
                if(fixedAllowedStages!=null&&fixedAllowedStages.Length>0){
                    if(Array.IndexOf(fixedAllowedStages,parsed)<0){
                        error="该鼠标仅支持从板载档位中选择（"+String.Join(" / ",Array.ConvertAll(fixedAllowedStages,delegate(int v){return v.ToString();}))+"）";
                        return false;
                    }
                    if(seen.Add(parsed))list.Add(parsed);
                    else adjusted=true;
                }else{
                    if(parsed<lo||parsed>hi){error="数值 "+parsed+" 超出范围（"+lo+"–"+hi+" DPI）";return false;}
                    int snapped=step>1?Math.Max(lo,Math.Min(hi,lo+(int)Math.Round((parsed-lo)/(double)step)*step)):parsed;
                    if(snapped!=parsed)adjusted=true;
                    if(seen.Add(snapped))list.Add(snapped);
                    else adjusted=true;
                }
            }
            if(list.Count==0){error="请至少保留 1 个有效 DPI 档位";return false;}
            stages=list.ToArray();
            return true;
        }
        internal static int DpiStageCount(WirelessDevice device){return EffectiveDpiStages(device).Length;}
        internal static string DpiLabel(WirelessDevice device){return HasCustomDpiStages(device)?"自定义DPI":(device!=null&&device.Dpi!=null&&device.Dpi.StageSource=="quick"?"快捷DPI":"DPI");}
        internal static bool DpiFresh(WirelessDevice device) {
            return DpiFreshAt(device,DateTime.UtcNow);
        }
        internal static bool DpiFreshAt(WirelessDevice device,DateTime now) {
            return device!=null&&device.Dpi!=null&&device.Dpi.Supported&&device.Dpi.Current.HasValue&&WirelessDpi.ValidValue(device.Dpi.Current.Value)&&String.IsNullOrEmpty(device.Dpi.Error)&&(!device.Dpi.CanSet||WirelessDpi.ValidToken(device.Dpi.TargetToken))&&device.Online&&device.ConnectionState=="connected"&&UiState.Recent(device.Dpi.CheckedTime,now,90);
        }
        internal static string DpiSubtitle(WirelessDevice device,int? pending,string failure) {
            return DpiSubtitleAt(device,pending,failure,DateTime.UtcNow);
        }
        internal static string DpiSubtitleAt(WirelessDevice device,int? pending,string failure,DateTime now) {
            string label=DpiLabel(device);if(pending.HasValue)return label+" · 等待 "+pending.Value;
            if(!String.IsNullOrEmpty(failure))return label+" · 状态待确认";
            if(device!=null&&device.Dpi!=null&&device.Dpi.Current.HasValue)return label+" · "+(DpiFreshAt(device,now)?"":"上次 ")+device.Dpi.Current.Value;
            return label+" · 未读取";
        }
        internal static RectangleF DpiRect(WirelessCard card,int stage) {if(card==null)return RectangleF.Empty;if(VisualDesign.GridLayout&&!card.DpiTrack.IsEmpty)return VisualDesign.SelectionSegmentRect(card.DpiTrack,stage,GridLayout.DpiCount(card));var rect=VisualDesign.StageRect(stage,DpiStageCount(card.Device));rect.Y+=card.Top;return rect;}
        internal static int DpiActionId(int cardIndex,int stage){return 3000+cardIndex*8+stage;}
    }
}
