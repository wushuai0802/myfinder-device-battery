using System;
using System.Drawing;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    public sealed class SettingsForm:Form {
        sealed class Choice {
            public string Id,Name;
            public override string ToString(){return Name??"";}
        }
        readonly TrayContext owner;
        readonly Font formFont;
        readonly TableLayoutPanel layout;
        readonly ComboBox speaker=Picker(),headset=Picker(),microphone=Picker(),traySource=Picker();
        readonly Label actual=new Label {AutoSize=true,MaximumSize=new Size(420,0),Margin=new Padding(0,4,0,12)};
        readonly Label status=new Label {AutoSize=true,MaximumSize=new Size(420,0),Margin=new Padding(0,8,0,8)};
        readonly CheckBox notify=new CheckBox {Text="低电量提醒（20%及以下，每轮放电一次）",AutoSize=true};
        readonly Button refreshDevices=new Button {Text="刷新设备",AutoSize=true};
        readonly bool darkTheme;
        readonly ThemePalette palette;
        readonly DialogTheme dialogTheme;
        AudioBindings settings;
        bool pendingList;
        Color NormalStatusColor {get{return VisualDesign.HighContrast?SystemColors.WindowText:palette.Foreground;}}
        Color ErrorStatusColor {get{return VisualDesign.HighContrast?SystemColors.WindowText:ThemePalette.LevelColor(10,darkTheme);}}
        public SettingsForm(TrayContext context) {
            if(context==null)throw new ArgumentNullException("context");
            owner=context;Text=Localization.T("settings.legacy.title","设备电量 · 设置");ShowInTaskbar=false;StartPosition=FormStartPosition.CenterScreen;
            darkTheme=Style.Dark;
            palette=ThemePalette.Current(darkTheme);
            dialogTheme=new DialogTheme(darkTheme);
            AutoScaleMode=AutoScaleMode.Dpi;AutoScaleDimensions=new SizeF(96,96);
            formFont=new Font("Microsoft YaHei UI",VisualDesign.LargeFont?10.5f:9f);
            try {
                Font=formFont;FormBorderStyle=FormBorderStyle.FixedDialog;MaximizeBox=false;MinimizeBox=false;
                BackColor=VisualDesign.HighContrast?SystemColors.Window:palette.WindowBackground;
                ForeColor=VisualDesign.HighContrast?SystemColors.WindowText:palette.Foreground;
                HandleCreated+=delegate{ThemedTitleBar.Apply(Handle,dialogTheme,BackColor,palette.Border);};
                ClientSize=new Size(484,480);Padding=new Padding(20);AutoSize=true;AutoSizeMode=AutoSizeMode.GrowAndShrink;MinimumSize=new Size(500,490);
                layout=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=2,RowCount=9,AutoSize=true,BackColor=BackColor};
                layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,94));layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
                Controls.Add(layout);
                foreach(var pk in new[]{speaker,headset,microphone,traySource}){
                    pk.BackColor=VisualDesign.HighContrast?SystemColors.Window:(darkTheme?palette.Card:SystemColors.Window);
                    pk.ForeColor=ForeColor;
                    if(darkTheme&&!VisualDesign.HighContrast)pk.FlatStyle=FlatStyle.Flat;
                }
                actual.ForeColor=ForeColor;actual.BackColor=BackColor;
                status.ForeColor=NormalStatusColor;status.BackColor=BackColor;
                notify.ForeColor=ForeColor;notify.BackColor=BackColor;
                AddRow(layout,0,"扬声器按钮",speaker,ForeColor,BackColor);AddRow(layout,1,"耳机按钮",headset,ForeColor,BackColor);AddRow(layout,2,"麦克风按钮",microphone,ForeColor,BackColor);
                layout.Controls.Add(actual,0,3);layout.SetColumnSpan(actual,2);
                AddRow(layout,4,"托盘电量",traySource,ForeColor,BackColor);
                traySource.Items.AddRange(new object[]{new Choice {Id="active",Name="当前使用的设备"},new Choice {Id="auto",Name="自动选择有数据的设备"},new Choice {Id="mouse",Name="鼠标优先"},new Choice {Id="headset",Name="耳机优先"},new Choice {Id="keyboard",Name="键盘优先"},new Choice {Id="lowest",Name="新鲜读数中的最低电量"}});
                layout.Controls.Add(notify,0,5);layout.SetColumnSpan(notify,2);
                var help=new Label {Text="当前使用的设备：仅跟随 USB 鼠标活动，固定设备优先。\n保存不会切换音源或改变静音。\n全屏、演示或系统不允许通知时延后提醒。",AutoSize=true,ForeColor=VisualDesign.HighContrast?SystemColors.GrayText:ControlCenterTokens.SecondaryText(palette,darkTheme),BackColor=BackColor,Margin=new Padding(0,8,0,4)};
                layout.Controls.Add(help,0,6);layout.SetColumnSpan(help,2);
                layout.Controls.Add(status,0,7);layout.SetColumnSpan(status,2);
                var actions=new FlowLayoutPanel {AutoSize=true,Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,WrapContents=false,BackColor=BackColor};
                var save=new Button {Text=Localization.T("dialog.save","保存"),AutoSize=true};var close=new Button {Text=Localization.T("plugins.look.close","关闭"),AutoSize=true,DialogResult=DialogResult.Cancel};
                var reset=new Button {Text="重置音源",AutoSize=true};
                StyleActionButton(save,true);StyleActionButton(close,false);StyleActionButton(reset,false);StyleActionButton(refreshDevices,false);
                actions.Controls.Add(save);actions.Controls.Add(close);actions.Controls.Add(reset);actions.Controls.Add(refreshDevices);
                layout.Controls.Add(actions,0,8);layout.SetColumnSpan(actions,2);AcceptButton=save;CancelButton=close;
                save.Click+=delegate {Save();};close.Click+=delegate {Close();};
                reset.Click+=delegate {if(speaker.Items.Count>0)speaker.SelectedIndex=0;if(headset.Items.Count>0)headset.SelectedIndex=0;if(microphone.Items.Count>0)microphone.SelectedIndex=0;status.ForeColor=NormalStatusColor;status.Text="默认音源识别将在保存后生效。";};
                refreshDevices.Click+=delegate {
                    refreshDevices.Enabled=false;status.ForeColor=NormalStatusColor;status.Text="正在读取音频设备…";
                    try{owner.RefreshAudioDevices();}
                    catch(Exception error){refreshDevices.Enabled=true;status.ForeColor=ErrorStatusColor;status.Text="刷新失败："+error.Message;}
                };
                foreach(var picker in new[]{speaker,headset,microphone})picker.DropDownClosed+=delegate {if(pendingList)AudioUpdated();};
                bool loadedOk=false;
                try {
                    settings=DeviceSettings.Current??new AudioBindings();
                    loadedOk=true;
                } catch(Exception error) {
                    settings=new AudioBindings();
                    status.ForeColor=ErrorStatusColor;status.Text="设置读取失败："+error.Message;
                }
                traySource.SelectedIndex=0;
                for(int i=0;i<traySource.Items.Count;i++)if(((Choice)traySource.Items[i]).Id==settings.TraySource)traySource.SelectedIndex=i;
                if(!String.IsNullOrEmpty(settings.TrayDeviceId)){traySource.Items.Add(new Choice {Id="fixed",Name="固定设备（在设备详情中选择）"});traySource.SelectedIndex=traySource.Items.Count-1;}
                notify.Checked=settings.LowBatteryNotifications;notify.Text="低电量提醒（"+settings.WarningThreshold+"%及以下，每轮放电一次）";
                try {
                    if(loadedOk)Populate(false);
                    else {Fill(speaker,null,0);Fill(headset,null,0);Fill(microphone,null,1);}
                } catch(Exception error) {
                    status.ForeColor=ErrorStatusColor;status.Text="设备列表加载失败："+error.Message;
                }
            } catch {
                formFont.Dispose();
                throw;
            }
        }
        void StyleActionButton(Button btn,bool primary){
            if(btn==null||VisualDesign.HighContrast)return;
            btn.UseVisualStyleBackColor=false;
            btn.FlatStyle=FlatStyle.Flat;
            btn.Padding=new Padding(8,2,8,2);
            if(primary){
                btn.BackColor=palette.Accent;
                btn.ForeColor=palette.SelectedForeground;
                btn.FlatAppearance.BorderColor=palette.Accent;
                btn.FlatAppearance.MouseOverBackColor=ThemePalette.Blend(palette.Accent,Color.White,28);
            }else{
                btn.BackColor=palette.Card;
                btn.ForeColor=palette.Foreground;
                btn.FlatAppearance.BorderColor=palette.Border;
                btn.FlatAppearance.MouseOverBackColor=palette.RaisedSurface;
            }
        }
        static int SafeScaleDim(int value,float factor){
            if(value<=0||Single.IsNaN(factor)||Single.IsInfinity(factor)||factor<=0f)return Math.Max(0,value);
            double scaled=Math.Round((double)value*factor);
            if(Double.IsNaN(scaled)||scaled<=0.0)return 0;
            if(scaled>=16384.0)return 16384;
            return (int)scaled;
        }
        protected override void ScaleControl(SizeF factor,BoundsSpecified specified) {
            if(Single.IsNaN(factor.Width)||Single.IsInfinity(factor.Width)||factor.Width<=0f||Single.IsNaN(factor.Height)||Single.IsInfinity(factor.Height)||factor.Height<=0f)return;
            Size minimum=MinimumSize;
            base.ScaleControl(factor,specified);
            MinimumSize=new Size(SafeScaleDim(minimum.Width,factor.Width),SafeScaleDim(minimum.Height,factor.Height));
        }
        protected override void OnLoad(EventArgs e) {
            base.OnLoad(e);
            Rectangle area=Screen.FromControl(this).WorkingArea;
            if(Width>area.Width||Height>area.Height) {
                AutoSize=false;layout.Dock=DockStyle.Top;AutoScroll=true;MinimumSize=Size.Empty;
                Size=new Size(Math.Min(Width,area.Width),Math.Min(Height,area.Height));
            }
        }
        protected override void Dispose(bool disposing) {
            try { base.Dispose(disposing); }
            finally { if(disposing&&formFont!=null)formFont.Dispose(); }
        }
        static ComboBox Picker(){return new ComboBox {DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Top,Margin=new Padding(0,4,0,10)};}
        static void AddRow(TableLayoutPanel layout,int row,string text,Control control,Color fg,Color bg){layout.Controls.Add(new Label {Text=text,AutoSize=true,ForeColor=fg,BackColor=bg,Margin=new Padding(0,8,8,8)},0,row);layout.Controls.Add(control,1,row);}
        static string SelectedId(ComboBox picker){var choice=picker.SelectedItem as Choice;return choice==null?null:choice.Id;}
        static string SanitizeDisplayText(string value){
            if(String.IsNullOrEmpty(value))return "";
            var sb=new System.Text.StringBuilder(value.Length);
            for(int i=0;i<value.Length;i++){
                char c=value[i];
                if(Char.IsHighSurrogate(c)){if(i+1<value.Length&&Char.IsLowSurrogate(value[i+1])){sb.Append(c);sb.Append(value[++i]);}continue;}
                if(Char.IsLowSurrogate(c))continue;
                if(c=='\u061C'||c=='\u200E'||c=='\u200F'||(c>='\u202A'&&c<='\u202E')||(c>='\u2066'&&c<='\u2069'))continue;
                if(Char.IsControl(c))continue;
                sb.Append(c);
            }
            return sb.ToString();
        }
        void Fill(ComboBox picker,string id,int flow) {
            picker.Items.Clear();picker.Items.Add(new Choice {Name="自动识别（默认）"});int selected=0;
            if(owner.Audio!=null&&owner.Audio.Devices!=null)foreach(var device in owner.Audio.Devices) {
                if(device==null||device.Flow!=flow)continue;
                picker.Items.Add(new Choice {Id=device.Id,Name=SanitizeDisplayText(device.Name)});
                if(!String.IsNullOrEmpty(id)&&!String.IsNullOrEmpty(device.Id)&&String.Equals(device.Id,id,StringComparison.OrdinalIgnoreCase))selected=picker.Items.Count-1;
            }
            if(!String.IsNullOrEmpty(id)&&selected==0){picker.Items.Add(new Choice {Id=id,Name="已绑定设备未连接（保留）"});selected=picker.Items.Count-1;}
            picker.SelectedIndex=selected;
        }
        public void Populate(bool preserveSelection) {
            string a=preserveSelection?SelectedId(speaker):settings.SpeakerEndpointId;
            string b=preserveSelection?SelectedId(headset):settings.HeadsetEndpointId;
            string c=preserveSelection?SelectedId(microphone):settings.MicrophoneEndpointId;
            Fill(speaker,a,0);Fill(headset,b,0);Fill(microphone,c,1);
            AudioReading audio=owner.Audio;
            actual.Text="当前系统输出："+UiState.EndpointName(audio,audio==null?null:audio.ConsoleOutputId)+
                (audio!=null&&audio.OutputRolesDiffer?"\n媒体输出："+UiState.EndpointName(audio,audio.MultimediaOutputId):"");
            refreshDevices.Enabled=true;
            status.ForeColor=audio!=null&&!String.IsNullOrEmpty(audio.Error)?ErrorStatusColor:NormalStatusColor;
            status.Text=audio!=null&&!String.IsNullOrEmpty(audio.Error)?"读取失败："+audio.Error:"绑定设备与当前输出可以不同；点击卡片按钮才切换。";
        }
        public void AudioUpdated() {
            if(IsDisposed||Disposing)return;
            if(InvokeRequired){
                try{BeginInvoke((MethodInvoker)AudioUpdated);}
                catch(ObjectDisposedException){return;}
                catch(InvalidOperationException){return;}
                return;
            }
            if(speaker.DroppedDown||headset.DroppedDown||microphone.DroppedDown){pendingList=true;return;}
            pendingList=false;Populate(true);
        }
        void Save() {
            try {
                var next=(settings??new AudioBindings()).Clone();next.SetEndpoint("speaker",SelectedId(speaker));next.SetEndpoint("headset",SelectedId(headset));next.SetEndpoint("microphone",SelectedId(microphone));
                string source=SelectedId(traySource);if(source!="fixed"){next.TraySource=source??"auto";next.TrayDeviceId=null;}next.LowBatteryNotifications=notify.Checked;
                DeviceSettings.SaveConfiguration(next);settings=next;owner.ConfigurationChanged();Close();
            } catch(Exception error){status.ForeColor=Color.Firebrick;status.Text="保存失败，未切换音源："+error.Message;}
        }
    }
}
