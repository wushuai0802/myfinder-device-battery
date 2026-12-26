using System;
using System.Collections.Generic;
using System.Drawing;
using AtkBattery;

namespace AtkBatteryTray {
    internal sealed class GridControlGroup {
        internal WirelessCard Card;
        internal RectangleF Title,Track;
        internal RectangleF Viewport;
        internal int Count;
        internal bool Audio;
        internal bool ShowcaseAudio;
    }
    // One composition for native rendering, universal rendering, input and size.
    internal sealed class GridLayout {
        internal readonly List<GridControlGroup> Groups=new List<GridControlGroup>();
        internal RectangleF Controls,Viewport;
        internal int VisibleRows,ContentHeight,ScrollOffset,MaximumScroll;
        internal bool Overflow {get{return MaximumScroll>0;}}
        // The uncut content surface is used for measuring feedback; only the
        // viewport is painted/hit. Volume never belongs to this surface's scroll.
        internal RectangleF GroupSurface {get{return VisualDesign.PanelCardSurface(new RectangleF(Controls.X,Controls.Y-ScrollOffset,Controls.Width,ContentHeight+Controls.Bottom-Viewport.Bottom));}}
        internal static int TileHeight {get{return VisualDesign.LargeFont?104:92;}}
        internal static int TileWidth {get{return (VisualDesign.PanelWidth-8)/2;}}
        internal static int Inset {get{return VisualDesign.LargeFont?12:11;}}
        internal static int TitleHeight {get{return VisualDesign.LargeFont?20:18;}}
        internal static int DpiCount(WirelessCard card){if(card==null||DeviceSettings.Current==null||!DeviceSettings.Current.DpiControlEnabled)return 0;return card.NativeMouse?card.Dpi==null||card.Dpi.Stages==null?0:Math.Min(8,card.Dpi.Stages.Count):WirelessLayout.DpiStageCount(card.Device);}
        internal static int DetailAction(WirelessLayout layout,WirelessCard card){
            if(card==null)return -1;
            if(card.NativeMouse)return 2;if(card.NativeHeadset)return 3;if(card.AudioOnly)return 200;
            if(layout==null)return -1;
            if(card.ShowcaseDisplay){
                int dIdx=0;
                for(int i=0;i<layout.All.Count;i++){
                    var c=layout.All[i];
                    if(c!=null&&c.ShowcaseDisplay){if(c==card)return PopupPages.ShowcaseActionIdBase+dIdx;dIdx++;}
                }
            }
            int index=layout.All.IndexOf(card);return index>=0?1000+index:-1;
        }
        internal static void Arrange(WirelessLayout layout,int offset,int maximumHeight,int controlOffset=0) {
            if(layout==null)return;
            int safeMaxHeight=Math.Max(0,maximumHeight);
            layout.Cards.Clear();
            var grid=new GridLayout();layout.Grid=grid;float y=9;
            var mice=layout.All.FindAll(delegate(WirelessCard card){return card!=null&&!card.Hidden&&DpiCount(card)>0;});
            mice.Sort(delegate(WirelessCard a,WirelessCard b){return a.NativeMouse==b.NativeMouse?layout.All.IndexOf(a).CompareTo(layout.All.IndexOf(b)):a.NativeMouse?-1:1;});
            foreach(var card in mice){int count=DpiCount(card);grid.Groups.Add(new GridControlGroup {Card=card,Count=count,Title=new RectangleF(12,y,VisualDesign.PanelWidth-24,TitleHeight),Track=new RectangleF(10,y+TitleHeight,VisualDesign.PanelWidth-20,VisualDesign.SelectionTrackHeight(count))});y+=TitleHeight+VisualDesign.SelectionTrackHeight(count)+8;}
            var audio=layout.All.Find(delegate(WirelessCard card){return card!=null&&!card.Hidden&&(card.NativeHeadset||card.AudioOnly);})??layout.All.Find(delegate(WirelessCard card){return card!=null&&!card.Hidden&&card.Kind=="headset"&&!card.IsShowcase;});
            if(audio!=null){grid.Groups.Add(new GridControlGroup {Card=audio,Audio=true,Count=2,Title=new RectangleF(12,y,VisualDesign.PanelWidth-24,TitleHeight),Track=new RectangleF(10,y+TitleHeight,VisualDesign.PanelWidth-VisualDesign.MicrophoneWidth-26,VisualDesign.SelectionHeight)});y+=TitleHeight+VisualDesign.SelectionHeight+8;}
            foreach(var sc in layout.All){
                if(sc==null||sc.Hidden||!sc.ShowcaseAudio||sc.Showcase==null||!sc.Showcase.HasAudioCapability)continue;
                string role=ShowcaseDeviceEntry.NormalizeAudioRole(sc.Showcase.AudioRole);
                bool hasMic=role=="input"||(role=="combo"&&!String.IsNullOrWhiteSpace(sc.Showcase.InputEndpointId));
                float trackW=hasMic?(VisualDesign.PanelWidth-VisualDesign.MicrophoneWidth-26):(VisualDesign.PanelWidth-20);
                grid.Groups.Add(new GridControlGroup {Card=sc,ShowcaseAudio=true,Count=1,Title=new RectangleF(12,y,VisualDesign.PanelWidth-24,TitleHeight),Track=new RectangleF(10,y+TitleHeight,trackW,VisualDesign.SelectionHeight)});
                y+=TitleHeight+VisualDesign.SelectionHeight+8;
            }
            if(grid.Groups.Count==0)y=0;
            grid.ContentHeight=(int)y;
            int volumeHeight=layout.HasVolume?VisualDesign.SystemVolumeHeightFor(layout.VolumeCollapsed)+2:0;
            float stripReserve=layout.HasSupporterStrip?(WirelessLayout.SupporterStripHeight+WirelessLayout.SupporterStripGap):0f;
            int groupHeight=Math.Min(grid.ContentHeight,Math.Max(0,safeMaxHeight-(TileHeight+8)-VisualDesign.FooterHeight-volumeHeight-(int)stripReserve));
            int controlsHeight=groupHeight+volumeHeight;
            grid.MaximumScroll=grid.ContentHeight-groupHeight;
            int rows=Math.Max(1,(layout.All.Count+1)/2),available=safeMaxHeight-controlsHeight-8-VisualDesign.FooterHeight-(int)stripReserve;
            long visibleCapacity=((long)available+8)/(TileHeight+8);
            grid.VisibleRows=Math.Min(rows,(int)Math.Max(1L,Math.Min((long)rows,visibleCapacity)));
            layout.Start=Math.Max(0,Math.Min(offset/2,rows-grid.VisibleRows))*2;
            layout.End=Math.Min(layout.All.Count,layout.Start+grid.VisibleRows*2);
            for(int i=layout.Start;i<layout.End;i++){
                var card=layout.All[i];if(card==null)continue;
                float top=(i-layout.Start)/2*(TileHeight+8);bool wide=i==layout.All.Count-1&&layout.All.Count%2==1;
                card.Top=top;card.Tile=new RectangleF(wide||i%2==0?0:TileWidth+8,top,wide?VisualDesign.PanelWidth:TileWidth,TileHeight);layout.Cards.Add(card);
            }
            float controlsTop=grid.VisibleRows*(TileHeight+8);
            grid.Controls=new RectangleF(0,controlsTop,VisualDesign.PanelWidth,controlsHeight);
            int topInset=grid.Overflow?8:0;
            grid.Viewport=new RectangleF(0,controlsTop+topInset,VisualDesign.PanelWidth,Math.Max(0,groupHeight-topInset));
            foreach(var group in grid.Groups){group.Viewport=grid.Viewport;group.Title.Offset(0,controlsTop);group.Track.Offset(0,controlsTop);if(!group.Audio)group.Card.DpiTrack=group.Track;}
            layout.VolumeTop=controlsTop+groupHeight;
            if(layout.HasSupporterStrip){
                layout.SupporterStripTop=grid.Controls.Bottom+WirelessLayout.SupporterStripGap;
                layout.SupporterStripRect=new RectangleF(0f,layout.SupporterStripTop,VisualDesign.PanelWidth,WirelessLayout.SupporterStripHeight);
                layout.Footer=layout.SupporterStripRect.Bottom+VisualDesign.MainFooterGap;
            }else{
                layout.Footer=grid.Controls.Bottom;
            }
            if(layout.HasCompactSupporterBadge){
                var moreRect=VisualDesign.FooterMoreRect(layout.Footer);
                float rightEdge=(layout.Paged?VisualDesign.FooterPageRect(layout.Footer,false).Left:moreRect.Left)-5f;
                layout.CompactSupporterRect=new RectangleF(rightEdge-WirelessLayout.CompactSupporterWidth,moreRect.Y,WirelessLayout.CompactSupporterWidth,moreRect.Height);
            }
            grid.ScrollTo(controlOffset);
        }
        internal void ScrollTo(int offset){
            int maxScroll=Math.Max(0,MaximumScroll);
            int next=Math.Max(0,Math.Min(offset,maxScroll)),delta=ScrollOffset-next;ScrollOffset=next;
            if(delta==0)return;
            foreach(var group in Groups){group.Title.Offset(0,delta);group.Track.Offset(0,delta);if(!group.Audio&&group.Card!=null)group.Card.DpiTrack=group.Track;}
        }
        internal int RevealOffset(RectangleF rect){
            int maxScroll=Math.Max(0,MaximumScroll);
            if(Single.IsNaN(rect.Top)||Single.IsInfinity(rect.Top)||Single.IsNaN(rect.Bottom)||Single.IsInfinity(rect.Bottom)||Single.IsNaN(Viewport.Top)||Single.IsInfinity(Viewport.Top)||Single.IsNaN(Viewport.Bottom)||Single.IsInfinity(Viewport.Bottom))
                return Math.Max(0,Math.Min(maxScroll,ScrollOffset));
            double delta=rect.Top<Viewport.Top?(double)rect.Top-Viewport.Top:rect.Bottom>Viewport.Bottom?(double)rect.Bottom-Viewport.Bottom:0.0;
            double rounded=delta<0?Math.Floor(delta):Math.Ceiling(delta);
            double target=ScrollOffset+rounded;
            if(target<=0)return 0;
            if(target>=maxScroll)return maxScroll;
            return (int)target;
        }
        internal static WirelessLayout Native(bool second,DpiConfig dpi) {
            var pref=DeviceSettings.Current??new AudioBindings();
            var layout=new WirelessLayout {VolumeCollapsed=pref.VolumeCollapsed,HasVolume=!pref.HideMainPanelVolume};
            var hidden=pref.HiddenDeviceIds;
            if(hidden==null||!hidden.Contains("native:mouse"))layout.All.Add(new WirelessCard {Id="native:mouse",Name=pref.MouseAlias,Kind="mouse",NativeMouse=true,Dpi=dpi});
            if(second&&(hidden==null||!hidden.Contains("native:headset")))layout.All.Add(new WirelessCard {Id="native:headset",Name=pref.HeadsetAlias,Kind="headset",NativeHeadset=true});
            if(layout.All.Count==0)layout.All.Add(new WirelessCard {Id="empty",Name="无线设备",Kind="device"});
            Arrange(layout,0,Int32.MaxValue);return layout;
        }
        internal static WirelessLayout Native(BatteryReading current,BatteryReading lastGood,DpiConfig dpi,HeadsetReading headset,AudioReading audio) {
            var audioCard=VisualDesign.AudioCardFor(headset,audio);var layout=Native(VisualDesign.ShouldShowHeadset(headset)||audioCard!=null,dpi);
            foreach(var card in layout.All){if(card.NativeMouse)card.Battery=UiState.Mouse(current,lastGood,DateTime.UtcNow);else if(card.NativeHeadset){if(audioCard==null)card.Battery=UiState.Headset(headset,DateTime.UtcNow);else{card.Id="native:audio";card.Name=audioCard.Title??"耳机";card.Kind=audioCard.Kind??"headset";card.Subtitle=audioCard.Subtitle;card.NativeHeadset=false;card.AudioOnly=true;}}}
            return layout;
        }
        internal GridControlGroup Group(WirelessCard card){return Groups.Find(delegate(GridControlGroup group){return group!=null&&group.Card==card&&!group.Audio;});}
        internal static RectangleF Segment(GridControlGroup group,int index){return group==null?RectangleF.Empty:VisualDesign.SelectionSegmentRect(group.Track,index,group.Count);}
        internal static RectangleF Microphone(GridControlGroup group){return group==null?RectangleF.Empty:new RectangleF(VisualDesign.PanelWidth-VisualDesign.MicrophoneWidth-10,group.Track.Y,VisualDesign.MicrophoneWidth,VisualDesign.SelectionHeight);}
        internal static RectangleF WideIconTile(RectangleF tile){int s=VisualDesign.LargeFont?38:34;return new RectangleF(tile.X+Inset,tile.Y+(VisualDesign.LargeFont?21:19),s,s);}
        internal static RectangleF Icon(RectangleF tile){int size=VisualDesign.LargeFont?18:16;if(tile.Width>TileWidth){var box=WideIconTile(tile);return new RectangleF(box.X+(box.Width-size)/2f,box.Y+(box.Height-size)/2f,size,size);}return new RectangleF(tile.X+Inset,tile.Y+Inset,size,size);}
        internal static RectangleF Bar(RectangleF tile){return new RectangleF(tile.X+Inset,tile.Bottom-Inset-4,Math.Max(0f,tile.Width-2*Inset),4);}
        internal static RectangleF Name(RectangleF tile){if(tile.Width>TileWidth){var box=WideIconTile(tile);float left=box.Right+10;return new RectangleF(left,tile.Y+(VisualDesign.LargeFont?18:17),Math.Max(1,tile.Right-Inset-left),VisualDesign.LargeFont?22:20);}return new RectangleF(tile.X+Inset,tile.Bottom-Inset-TitleHeight-8,Math.Max(1f,tile.Width-2*Inset),TitleHeight);}
        internal static RectangleF WideSubtitle(RectangleF tile,float rightLimit){var box=WideIconTile(tile);float left=box.Right+10;return new RectangleF(left,tile.Y+(VisualDesign.LargeFont?41:38),Math.Max(1,rightLimit-left),VisualDesign.LargeFont?18:16);}
        internal static RectangleF Number(RectangleF tile){return tile.Width>TileWidth?new RectangleF(tile.Right-Inset-106,tile.Y+(VisualDesign.LargeFont?27:23),106,VisualDesign.LargeFont?40:36):new RectangleF(tile.X+Inset,tile.Y+(VisualDesign.LargeFont?31:26),Math.Max(0f,tile.Width-2*Inset),VisualDesign.LargeFont?38:34);}
        internal static float NumberBaseline(RectangleF tile){return tile.Y+(VisualDesign.LargeFont?62:54);}
        internal static RectangleF Tag(RectangleF tile,string status){if(String.IsNullOrEmpty(status))return RectangleF.Empty;float height=VisualDesign.LargeFont?18:16,extra=(status=="充电"||status=="插线充")?10f:0f,width=status.Length*(VisualDesign.LargeFont?11:10)+12+extra;return new RectangleF(tile.Right-Inset-width,tile.Y+Inset,width,height);}
        internal static RectangleF Chevron(RectangleF tile,string status){return new RectangleF(String.IsNullOrEmpty(status)?tile.Right-Inset-7:Tag(tile,status).Left-13,tile.Y+Inset+3,7,10);}
        internal static string Status(BatteryView view,bool sleeping){
            var settings=DeviceSettings.Current;
            int threshold=settings!=null?settings.WarningThreshold:20;
            return sleeping?"休眠":view==null?null:view.Fresh&&view.ExternalChargeSpike?"外接充":view.Fresh&&view.Charging?(view.WiredCharging?"插线充":"充电"):ThemePalette.IsLow(view,threshold)?"电量低":view.Percent.HasValue&&!view.Fresh?"上次":null;
        }
        internal static string KindName(string kind){return kind=="mouse"?"鼠标":kind=="keyboard"?"键盘":kind=="headset"?"耳机":kind=="earbuds"?"真无线耳机":kind=="mic"?"麦克风":kind=="phone"?"手机":kind=="speaker"?"扬声器":kind=="gamepad"?"手柄":"设备";}
        internal static PopupControl Spatial(List<PopupControl> tiles,PopupControl current,int dx,int dy){
            if(tiles==null||tiles.Count==0)return null;
            if(current==null){foreach(var t in tiles)if(t!=null)return t;return null;}
            PopupControl best=null;float score=Single.MaxValue;
            float x=current.Rect.X+current.Rect.Width/2,y=current.Rect.Y+current.Rect.Height/2;
            foreach(var tile in tiles){if(tile==null||tile==current)continue;float tx=tile.Rect.X+tile.Rect.Width/2-x,ty=tile.Rect.Y+tile.Rect.Height/2-y;
                if(dx!=0&&(tx*dx<=0||Math.Abs(ty)>1)||dy!=0&&ty*dy<=0)continue;
                float distance=dx!=0?Math.Abs(tx):Math.Abs(ty)*1000+Math.Abs(tx);if(distance<score){score=distance;best=tile;}
            }
            return best??current;
        }
    }
}
