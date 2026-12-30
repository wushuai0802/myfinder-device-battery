using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AtkBattery;
using MyFinder.SharedUi;

namespace AtkBatteryTray {
    internal static class DialogVisibility {
        const int Hide=0,ShowNormal=1,Restore=9;
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool ShowWindow(IntPtr window,int command);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool IsIconic(IntPtr window);
        internal static void ConsumeStartupShowCommand(){
            // Older updaters launch us with STARTUPINFO/SW_HIDE. Windows applies that
            // startup command to the first ShowWindow call, hiding the first dialog.
            // Consume it before any dialogs exist. A message-only window can never
            // appear on screen or in the taskbar, even under a normal startup command.
            // https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-showwindow
            // https://learn.microsoft.com/windows/win32/winmsg/window-features#message-only-windows
            var helper=new NativeWindow();
            try{helper.CreateHandle(new CreateParams {Parent=new IntPtr(-3)});ShowWindow(helper.Handle,Hide);}
            finally{helper.DestroyHandle();}
        }
        internal static void EnsureShown(Form form){
            if(form==null||form.IsDisposed||form.Disposing||!form.IsHandleCreated)return;
            if(!IsWindowVisible(form.Handle)){ShowWindow(form.Handle,ShowNormal);form.Activate();}
        }
        internal static void RestoreAndActivate(Form form){
            if(form==null||form.IsDisposed||form.Disposing)return;
            if(!form.Visible)form.Show();
            if(form.IsDisposed||form.Disposing||!form.IsHandleCreated)return;
            if(IsIconic(form.Handle))ShowWindow(form.Handle,Restore);
            EnsureShown(form);
            if(!form.IsDisposed&&!form.Disposing&&form.IsHandleCreated)form.Activate();
        }
    }
    internal static class DialogDpi {
        // Reflection keeps the Graphics fallback usable on Frameworks before 4.7.
        static readonly System.Reflection.PropertyInfo deviceDpi=typeof(Control).GetProperty("DeviceDpi");
        internal static int DefaultDeviceDpi(Control control){
            int native=NativeDisplay.DpiForControl(control);
            if(native>0)return native;
            return deviceDpi==null?0:(int)deviceDpi.GetValue(control,null);
        }
        internal static Func<Control,int> DeviceDpiReader=DefaultDeviceDpi;
        internal static float SanitizeScale(float scale){
            if(Single.IsNaN(scale)||Single.IsInfinity(scale)||scale<=0f)return 1f;
            return Math.Max(0.5f,Math.Min(5f,scale));
        }
        internal static float Scale(Control control){
            if(control==null)return 1f;
            // Children may still have their old DPI during layout or reparenting.
            Control window=control.FindForm()??control;
            int dpi=DeviceDpiReader(window);if(dpi>0)return SanitizeScale(dpi/96f);
            using(var graphics=window.CreateGraphics())return SanitizeScale(graphics.DpiX/96f);
        }
    }

    internal static class DialogInteraction {
        internal static RectangleF Card(Control control,float scale,RectangleF rect){
            Control surface=control.Parent;float x=control.Left/scale,y=control.Top/scale;
            while(surface!=null){
                if(surface is Form)return new RectangleF(-x+.5f,-y+.5f,surface.ClientSize.Width/scale-1,surface.ClientSize.Height/scale-1);
                x+=surface.Left/scale;y+=surface.Top/scale;surface=surface.Parent;
            }
            // A preview control without a form has no enclosing surface. Its own bounds
            // still constrain feedback, exactly as a segment constrains its fill.
            rect.Inflate(8,8);return rect;
        }
        internal static RectangleF? ScrollViewport(Control control,float scale){
            RectangleF? viewport=null;
            for(Control parent=control.Parent;parent!=null;parent=parent.Parent){
                var scroll=parent as ScrollableControl;
                if(scroll==null||!scroll.AutoScroll)continue;
                var pixels=control.RectangleToClient(scroll.RectangleToScreen(scroll.ClientRectangle));
                var logical=new RectangleF(pixels.X/scale,pixels.Y/scale,pixels.Width/scale,pixels.Height/scale);
                viewport=viewport.HasValue?RectangleF.Intersect(viewport.Value,logical):logical;
            }
            return viewport;
        }
    }

    // Dialogs consume the panel's palette without deriving alternative control colors.
    internal sealed class DialogTheme {
        internal readonly bool Dark,HighContrast;
        internal readonly ThemePalette Palette;
        internal readonly Color Card,Section,Foreground,Muted,Accent,Border,Track,Selected,SelectedForeground,Error;
        internal DialogTheme(bool dark){
            Dark=dark;HighContrast=VisualDesign.HighContrast;Palette=ThemePalette.Current(dark);
            Card=Section=Palette.Card;Foreground=Palette.Foreground;Border=Palette.Border;Track=Palette.Track;
            Selected=Palette.Selected;SelectedForeground=Palette.SelectedForeground;
            Muted=Palette.Muted;Accent=Palette.Accent;
            Error=HighContrast?SystemColors.WindowText:ThemePalette.LevelColor(0,dark);
        }
        internal Color Interaction(Color fill,bool pressed){
            if(HighContrast)return Selected;
            var overlay=Palette.Interaction(pressed);return ThemePalette.Blend(fill,overlay,overlay.A);
        }
    }

    internal static class ThemedTitleBar {
        [DllImport("dwmapi.dll",PreserveSig=true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int DwmSetWindowAttribute(IntPtr window,int attribute,ref int value,int size);
        [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct NativeVersion {
            internal uint Size,Major,Minor,Build,Platform;
            [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] internal string ServicePack;
        }
        [DllImport("ntdll.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int RtlGetVersion(ref NativeVersion version);
        internal static int CornerPreferenceFor(DialogTheme theme){
            if(theme==null||VisualDesign.HighContrast||theme.HighContrast)return 0; // DWMWCP_DEFAULT
            if(theme.Palette!=null)return ThemedContextMenu.ResolveDwmCornerPreference(theme.Palette.ThemeKey,false);
            return 2;
        }
        internal static Color BorderColorFor(DialogTheme theme,Color borderColor){
            if(!borderColor.IsEmpty)return borderColor;
            if(theme!=null&&theme.Palette!=null&&theme.Palette.Tokens!=null)
                return ThemedContextMenu.ResolveMenuBorderColor(theme.Palette.Tokens,VisualDesign.HighContrast||theme.HighContrast);
            return theme==null?SystemColors.WindowText:ThemePalette.Blend(theme.Card,theme.Border,theme.Dark?185:160);
        }
        internal static void Apply(IntPtr window,DialogTheme theme){
            Apply(window,theme,theme==null?Color.Empty:theme.Card);
        }
        internal static void Apply(IntPtr window,DialogTheme theme,Color captionColor){
            Apply(window,theme,captionColor,Color.Empty);
        }
        internal static void Apply(IntPtr window,DialogTheme theme,Color captionColor,Color borderColor){
            if(theme==null||VisualDesign.HighContrast||theme.HighContrast)return;
            try{
                var version=new NativeVersion {Size=(uint)Marshal.SizeOf(typeof(NativeVersion)),ServicePack=String.Empty};
                bool windows11=RtlGetVersion(ref version)==0&&version.Major>=10&&version.Build>=22000;
                Apply(theme,windows11,delegate(int attribute,int value){return DwmSetWindowAttribute(window,attribute,ref value,4);},captionColor,borderColor);
            }catch(DllNotFoundException ex){SafeDiagnostic.Transition("themed_titlebar",ex.GetType().Name);}catch(EntryPointNotFoundException ex){SafeDiagnostic.Transition("themed_titlebar",ex.GetType().Name);}
        }
        internal static void Apply(DialogTheme theme,bool windows11,Func<int,int,int> set){
            Apply(theme,windows11,set,theme==null?Color.Empty:theme.Card);
        }
        internal static void Apply(DialogTheme theme,bool windows11,Func<int,int,int> set,Color captionColor){
            if(theme==null||set==null||VisualDesign.HighContrast||theme.HighContrast)return;
            int dark=theme.Dark?1:0;if(set(20,dark)!=0)set(19,dark);
            Color cap=captionColor.IsEmpty?theme.Card:captionColor;
            if(windows11){set(33,CornerPreferenceFor(theme));set(35,ColorTranslator.ToWin32(cap));set(36,ColorTranslator.ToWin32(theme.Foreground));}
        }
        internal static void Apply(DialogTheme theme,bool windows11,Func<int,int,int> set,Color captionColor,Color borderColor){
            if(theme==null||set==null||VisualDesign.HighContrast||theme.HighContrast)return;
            Apply(theme,windows11,set,captionColor);
            if(windows11)set(34,ColorTranslator.ToWin32(BorderColorFor(theme,borderColor)));
        }
    }

    internal static class DialogScrollbars {
        [DllImport("uxtheme.dll",EntryPoint="SetWindowTheme",CharSet=CharSet.Unicode,ExactSpelling=true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int NativeSetWindowTheme(IntPtr window,string theme,string subId);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SendMessage(IntPtr window,int message,IntPtr wParam,IntPtr lParam);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SendMessage(IntPtr window,int message,IntPtr wParam,ref RectangleRect rect);
        [StructLayout(LayoutKind.Sequential)] struct RectangleRect {internal int Left,Top,Right,Bottom;}
        internal static Func<IntPtr,string,string,int> SetWindowTheme=NativeSetWindowTheme;
        internal static void Track(Control control,DialogTheme theme){
            control.HandleCreated+=delegate{Apply(control,theme);};if(control.IsHandleCreated)Apply(control,theme);
        }
        static void Apply(Control control,DialogTheme theme){
            if(theme.HighContrast||VisualDesign.HighContrast)return;
            try{SetWindowTheme(control.Handle,theme.Dark?"DarkMode_Explorer":"Explorer",null);}
            catch(DllNotFoundException ex){SafeDiagnostic.Transition("dialog_scrollbars",ex.GetType().Name);}catch(EntryPointNotFoundException ex){SafeDiagnostic.Transition("dialog_scrollbars",ex.GetType().Name);}catch(ExternalException ex){SafeDiagnostic.Transition("dialog_scrollbars",ex.GetType().Name);}
        }
        internal static void Attach(TextBox input,DialogTheme theme){
            Track(input,theme);bool updating=false,ready=input.IsHandleCreated;
            EventHandler update=delegate{
                if(updating||!ready||!input.IsHandleCreated||!input.Multiline)return;
                updating=true;try{Update(input);}finally{updating=false;}
            };
            // ScrollBars recreates the EDIT handle. Wait until its creation has fully returned.
            input.HandleCreated+=delegate{ready=false;input.BeginInvoke((MethodInvoker)delegate{if(input.IsDisposed||input.Disposing||!input.IsHandleCreated)return;ready=true;update(input,EventArgs.Empty);});};
            input.HandleDestroyed+=delegate{ready=false;};input.TextChanged+=update;input.ClientSizeChanged+=update;input.FontChanged+=update;
            update(input,EventArgs.Empty);
        }
        static RectangleRect TextRect(TextBox input){var rect=new RectangleRect();SendMessage(input.Handle,0x00B2,IntPtr.Zero,ref rect);return rect;}
        // A wrapped text can need a vertical scrollbar only because the bar narrows it:
        // without the bar it fits, with the bar it does not. Each ScrollBars change
        // recreates the EDIT handle and runs Update again, so such a boundary text
        // toggled forever on the UI thread (#87, "我的反馈" Not Responding). Once the
        // decision has flipped for the same text, font and outer size, keep the
        // vertical bar: with it the text is always fully reachable.
        sealed class ScrollState {internal string Key;internal int Flips;}
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TextBox,ScrollState> scrollStates=new System.Runtime.CompilerServices.ConditionalWeakTable<TextBox,ScrollState>();
        static void SetScrollBars(TextBox input,ScrollBars wanted){
            if(input.ScrollBars==wanted)return;
            var state=scrollStates.GetOrCreateValue(input);
            string key=input.TextLength+":"+input.Text.GetHashCode()+":"+input.Font.GetHashCode()+":"+input.Width+"x"+input.Height+":"+input.WordWrap;
            if(state.Key!=key){state.Key=key;state.Flips=0;}
            if(state.Flips>=2){wanted|=ScrollBars.Vertical;if(input.ScrollBars==wanted)return;}
            state.Flips++;input.ScrollBars=wanted;
        }
        static void Update(TextBox input){
            var rect=TextRect(input);bool hadVertical=(input.ScrollBars&ScrollBars.Vertical)!=0,hadHorizontal=(input.ScrollBars&ScrollBars.Horizontal)!=0;
            int width=Math.Max(1,rect.Right-rect.Left+(hadVertical?SystemInformation.VerticalScrollBarWidth:0));
            int height=Math.Max(1,rect.Bottom-rect.Top+(hadHorizontal?SystemInformation.HorizontalScrollBarHeight:0));
            int nativeLines=SendMessage(input.Handle,0x00BA,IntPtr.Zero,IntPtr.Zero).ToInt32();
            bool vertical=false,horizontal=false;var flags=TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix|TextFormatFlags.TextBoxControl|TextFormatFlags.ExpandTabs;
            // Start with the full viewport, then account for either scrollbar taking space.
            for(int pass=0;pass<3;pass++){
                int availableWidth=Math.Max(1,width-(vertical?SystemInformation.VerticalScrollBarWidth:0));
                var size=TextRenderer.MeasureText(input.Text+"\u200b",input.Font,new Size(input.WordWrap?availableWidth:Int32.MaxValue,Int32.MaxValue),flags|(input.WordWrap?TextFormatFlags.WordBreak:0));
                horizontal=!input.WordWrap&&size.Width>availableWidth;
                // Unwrapped diagnostic lines do not depend on scrollbar width.
                // Use EDIT's line metrics before recreating its handle: a GDI
                // estimate can disagree by one line at a short-window boundary,
                // then the native correction below would undo it on every turn.
                long textHeight=input.WordWrap?size.Height:(long)nativeLines*input.Font.Height;
                vertical=textHeight>height-(horizontal?SystemInformation.HorizontalScrollBarHeight:0);
            }
            var wanted=(vertical?ScrollBars.Vertical:ScrollBars.None)|(horizontal?ScrollBars.Horizontal:ScrollBars.None);
            SetScrollBars(input,wanted);
            // The native EDIT control is authoritative for wrapped lines and trailing newlines.
            rect=TextRect(input);int lines=SendMessage(input.Handle,0x00BA,IntPtr.Zero,IntPtr.Zero).ToInt32();
            bool actualVertical=(long)lines*input.Font.Height>rect.Bottom-rect.Top;
            if(actualVertical!=vertical){wanted=(actualVertical?ScrollBars.Vertical:ScrollBars.None)|(horizontal?ScrollBars.Horizontal:ScrollBars.None);SetScrollBars(input,wanted);}
        }
    }

    internal sealed class DialogCaret:NativeWindow {
        [DllImport("user32.dll",EntryPoint="HideCaret")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool NativeHideCaret(IntPtr window);
        internal static Func<IntPtr,bool> HideCaret=NativeHideCaret;
        readonly TextBoxBase input;
        internal DialogCaret(TextBoxBase input){
            this.input=input;
            input.Enter+=delegate{Hide();};input.GotFocus+=delegate{Hide();};
            var rich=input as RichTextBox;if(rich!=null)rich.SelectionChanged+=delegate{Hide();};
            input.HandleCreated+=delegate{AssignHandle(input.Handle);};
            input.HandleDestroyed+=delegate{if(Handle!=IntPtr.Zero)ReleaseHandle();};
            if(input.IsHandleCreated)AssignHandle(input.Handle);
        }
        void Hide(){if(input.IsHandleCreated&&input.ReadOnly&&input.Multiline)HideCaret(input.Handle);}
        protected override void WndProc(ref Message message){
            base.WndProc(ref message);
            if(!input.Focused)return;
            // EDIT has no SelectionChanged event. Hide after native focus/selection
            // processing as well: WM_SETFOCUS can create the caret after GotFocus.
            switch(message.Msg){
                case 0x0007: // WM_SETFOCUS
                case 0x00B1: // EM_SETSEL
                case 0x0437: // EM_EXSETSEL (RichEdit)
                case 0x0100: // WM_KEYDOWN
                case 0x0101: // WM_KEYUP
                case 0x0102: // WM_CHAR
                case 0x0201: // WM_LBUTTONDOWN
                case 0x0202: // WM_LBUTTONUP
                case 0x0203: // WM_LBUTTONDBLCLK
                    Hide();break;
                case 0x0200: // WM_MOUSEMOVE while selecting
                    if((message.WParam.ToInt64()&1)!=0)Hide();break;
            }
        }
    }

    internal class ThemedDialog:Form {
        internal readonly DialogTheme Theme;
        Font bodyFont,titleFont,descriptionFont,cardTitleFont;
        Icon ownedWindowIcon;
        // Tests supply physical pixel work areas, independent of the host monitor.
        internal static Func<Control,Rectangle> WorkingAreaProvider=delegate(Control control){
            var form=control as Form;
            return (control.Visible?Screen.FromControl(control):form!=null&&form.Owner!=null?Screen.FromControl(form.Owner):Screen.FromPoint(Cursor.Position)).WorkingArea;
        };
        TableLayoutPanel content,frame;Panel viewport;Control buttons,fixedHeader;
        Func<int,int> minimumContentHeight,preferredContentHeight;
        Size preferredClientSize,baseLogicalClientSize;Rectangle lastWorkArea;bool fitting,layingOut,loaded,scaling,movingOrSizing;
        float appliedDpiScale=1f,appliedFontScale=1f;
        internal ThemedDialog():this(Style.Dark){}
        internal ThemedDialog(bool dark){
            Theme=new DialogTheme(dark);
            bodyFont=new Font("Microsoft YaHei UI",VisualDesign.BodyFontSize,FontStyle.Regular,GraphicsUnit.Pixel);
            titleFont=new Font("Microsoft YaHei UI",VisualDesign.DialogTitleFontSize,FontStyle.Bold,GraphicsUnit.Pixel);
            cardTitleFont=new Font("Microsoft YaHei UI",VisualDesign.DeviceNameFontSize,FontStyle.Bold,GraphicsUnit.Pixel);
            descriptionFont=new Font("Microsoft YaHei UI",VisualDesign.SubtitleFontSize,FontStyle.Regular,GraphicsUnit.Pixel);
            AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;Font=bodyFont;
            BackColor=Theme.Card;ForeColor=Theme.Foreground;Padding=new Padding(20);
            FormBorderStyle=FormBorderStyle.FixedDialog;MaximizeBox=false;MinimizeBox=false;
            StartPosition=FormStartPosition.Manual;ShowInTaskbar=false;
            bool ownsIcon;
            var appIcon=ControlCenterIconLoader.LoadWindowIcon(out ownsIcon);
            if(appIcon!=null){Icon=appIcon;if(ownsIcon)ownedWindowIcon=appIcon;}
        }
        // Keep the optional frameless header and button bar fixed; only the content regions scroll on small screens.
        internal void ConfigureLayout(TableLayoutPanel body,Control buttonBar,Func<int,int> minimum,Func<int,int> preferred=null,Control headerBar=null){
            var accept=AcceptButton;var cancel=CancelButton;var active=ActiveControl;
            content=body;buttons=buttonBar;fixedHeader=headerBar;minimumContentHeight=minimum;preferredContentHeight=preferred;
            if(VisualDesign.LargeFont)ClientSize=new Size((int)Math.Round(ClientSize.Width*VisualDesign.DialogScale),(int)Math.Round(ClientSize.Height*VisualDesign.DialogScale));
            preferredClientSize=ClientSize;baseLogicalClientSize=ClientSize;StartPosition=FormStartPosition.Manual;
            content.Controls.Remove(buttons);content.RowStyles.RemoveAt(content.RowStyles.Count-1);content.RowCount--;
            Controls.Remove(content);content.Dock=DockStyle.None;content.Anchor=AnchorStyles.Top|AnchorStyles.Left;
            viewport=new Panel {Name="DialogContentViewport",Dock=DockStyle.Fill,Margin=Padding.Empty};
            DialogScrollbars.Track(viewport,Theme);viewport.Controls.Add(content);
            if(fixedHeader!=null){
                frame=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=3,Margin=Padding.Empty,BackColor=BackColor};
                frame.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
                frame.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                frame.RowStyles.Add(new RowStyle(SizeType.Percent,100));
                frame.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                fixedHeader.Dock=DockStyle.Top;
                frame.Controls.Add(fixedHeader,0,0);
                frame.Controls.Add(viewport,0,1);
                frame.Controls.Add(buttons,0,2);
            }else{
                frame=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Margin=Padding.Empty};
                frame.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));frame.RowStyles.Add(new RowStyle(SizeType.Percent,100));frame.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                frame.Controls.Add(viewport,0,0);frame.Controls.Add(buttons,0,1);
            }
            Controls.Add(frame);AcceptButton=accept;CancelButton=cancel;ActiveControl=active;
            frame.Layout+=delegate{LayoutClientArea();};
        }
        internal void FitToWorkingArea(bool center){
            if(!loaded||fitting||scaling||IsDisposed||Disposing)return;fitting=true;
            try{
                var area=WorkingAreaProvider(this);if(area.Width<=0||area.Height<=0)return;
                center|=area!=lastWorkArea;lastWorkArea=area;
                // The work area determines the requested size. Windows (or a caller's
                // MaximumSize) can still grant a smaller actual client rectangle.
                int chromeWidth=Width-ClientSize.Width,chromeHeight=Height-ClientSize.Height;
                int width=Math.Max(1,Math.Min(preferredClientSize.Width>0?preferredClientSize.Width:ClientSize.Width,area.Width-chromeWidth));
                int height=preferredClientSize.Height>0?preferredClientSize.Height:ClientSize.Height;
                if(content!=null&&preferredContentHeight!=null){
                    int bodyWidth=Math.Max(1,width-Padding.Horizontal);
                    int headerHeight=fixedHeader!=null?(fixedHeader.Height+fixedHeader.Margin.Vertical):0;
                    height=Padding.Vertical+headerHeight+buttons.GetPreferredSize(new Size(bodyWidth,0)).Height+buttons.Margin.Vertical+preferredContentHeight(bodyWidth);
                }
                height=Math.Max(1,Math.Min(height,area.Height-chromeHeight));
                if(ClientSize!=new Size(width,height))ClientSize=new Size(width,height);
                int x=center?area.Left+(area.Width-Width)/2:Math.Max(area.Left,Math.Min(Left,area.Right-Width));
                int y=center?area.Top+(area.Height-Height)/2:Math.Max(area.Top,Math.Min(Top,area.Bottom-Height));
                Location=new Point(x,y);
            }finally{fitting=false;LayoutClientArea();}
        }
        void LayoutClientArea(){
            if(!loaded||content==null||fitting||layingOut||scaling||IsDisposed||Disposing)return;layingOut=true;
            try{
                // Client-size notifications can precede dock layout. Bound the frame
                // explicitly so no measurement uses the previously requested height.
                frame.Bounds=new Rectangle(Padding.Left,Padding.Top,Math.Max(0,ClientSize.Width-Padding.Horizontal),Math.Max(0,ClientSize.Height-Padding.Vertical));
                frame.PerformLayout();
                // Keep the existing flexible rows: shrink them to their readable
                // minimum first, then scroll only the content above the button bar.
                // The scrollbar reduces width, so remeasure wrapping with it present.
                for(int pass=0;pass<3;pass++){
                    int bodyWidth=Math.Max(1,viewport.ClientSize.Width);
                    content.Width=bodyWidth;content.PerformLayout();
                    int minimum=Math.Max(1,minimumContentHeight(bodyWidth));
                    bool scroll=minimum>viewport.ClientSize.Height;
                    viewport.AutoScroll=scroll;viewport.AutoScrollMinSize=new Size(0,scroll?minimum:0);
                    content.SetBounds(0,scroll?viewport.AutoScrollPosition.Y:0,Math.Max(1,viewport.ClientSize.Width),Math.Max(viewport.ClientSize.Height,minimum));
                    content.PerformLayout();
                }
            }finally{layingOut=false;}
        }
        static void ReplaceDialogFonts(Control root,Font oldBody,Font newBody,Font oldTitle,Font newTitle,Font oldCard,Font newCard,Font oldDesc,Font newDesc){
            if(ReferenceEquals(root.Font,oldBody))root.Font=newBody;
            else if(ReferenceEquals(root.Font,oldTitle))root.Font=newTitle;
            else if(ReferenceEquals(root.Font,oldCard))root.Font=newCard;
            else if(ReferenceEquals(root.Font,oldDesc))root.Font=newDesc;
            foreach(Control child in root.Controls)ReplaceDialogFonts(child,oldBody,newBody,oldTitle,newTitle,oldCard,newCard,oldDesc,newDesc);
        }
        internal void ApplyDpiScale(float targetScale){
            if(Single.IsNaN(targetScale)||Single.IsInfinity(targetScale)||targetScale<=0f)targetScale=1f;
            targetScale=Math.Max(1f,Math.Min(5f,targetScale));
            bool needFonts=Math.Abs(targetScale-appliedFontScale)>=0.01f;
            bool needScale=Math.Abs(targetScale-appliedDpiScale)>=0.01f;
            if(!needFonts&&!needScale)return;
            if(needFonts){
                var oldBody=bodyFont;var oldTitle=titleFont;var oldCard=cardTitleFont;var oldDesc=descriptionFont;
                bodyFont=new Font("Microsoft YaHei UI",VisualDesign.BodyFontSize*targetScale,FontStyle.Regular,GraphicsUnit.Pixel);
                titleFont=new Font("Microsoft YaHei UI",VisualDesign.DialogTitleFontSize*targetScale,FontStyle.Bold,GraphicsUnit.Pixel);
                cardTitleFont=new Font("Microsoft YaHei UI",VisualDesign.DeviceNameFontSize*targetScale,FontStyle.Bold,GraphicsUnit.Pixel);
                descriptionFont=new Font("Microsoft YaHei UI",VisualDesign.SubtitleFontSize*targetScale,FontStyle.Regular,GraphicsUnit.Pixel);
                ReplaceDialogFonts(this,oldBody,bodyFont,oldTitle,titleFont,oldCard,cardTitleFont,oldDesc,descriptionFont);
                appliedFontScale=targetScale;
                if(oldBody!=null)oldBody.Dispose();
                if(oldTitle!=null)oldTitle.Dispose();
                if(oldCard!=null)oldCard.Dispose();
                if(oldDesc!=null)oldDesc.Dispose();
            }
            if(needScale){
                float ratio=targetScale/appliedDpiScale;
                Scale(new SizeF(ratio,ratio));
                OnDpiScaled(appliedDpiScale);
            }
        }
        // Runs after every child has been scaled. Set absolute sizes here: values assigned inside
        // ScaleControl are scaled a second time when WinForms moves on to the children.
        protected virtual void OnDpiScaled(float scale){}
        protected override void OnLoad(EventArgs e){loaded=true;ApplyDpiScale(DialogDpi.Scale(this));FitToWorkingArea(true);base.OnLoad(e);}
        protected override void OnShown(EventArgs e){
            base.OnShown(e);LayoutClientArea();DialogVisibility.EnsureShown(this);
            ClearInitialReadOnlySelection(this);
            // RichEdit formatting/scrollbar creation can briefly select text during
            // handle creation. Reapply the dialog's chosen action after initial layout.
            var action=ActiveControl as Button;
            if(action!=null)action.Focus();
        }
        static void ClearInitialReadOnlySelection(Control root){
            var text=root as TextBoxBase;if(text!=null&&text.ReadOnly){text.HideSelection=true;text.Select(0,0);}
            foreach(Control child in root.Controls)ClearInitialReadOnlySelection(child);
        }
        protected override void OnLayout(LayoutEventArgs e){base.OnLayout(e);LayoutClientArea();}
        protected override void OnClientSizeChanged(EventArgs e){base.OnClientSizeChanged(e);LayoutClientArea();}
        protected override void OnLocationChanged(EventArgs e){
            base.OnLocationChanged(e);if(loaded&&!fitting&&!movingOrSizing&&WorkingAreaProvider(this)!=lastWorkArea)FitToWorkingArea(true);
        }
        protected override void ScaleControl(SizeF factor,BoundsSpecified specified){
            bool wasScaling=scaling;scaling=true;
            try{
                base.ScaleControl(factor,specified);
                if(factor.Width>0)appliedDpiScale*=factor.Width;
                if(baseLogicalClientSize.Width>0&&baseLogicalClientSize.Height>0)
                    preferredClientSize=new Size((int)Math.Round(baseLogicalClientSize.Width*appliedDpiScale),(int)Math.Round(baseLogicalClientSize.Height*appliedDpiScale));
                else
                    preferredClientSize=new Size((int)Math.Round(preferredClientSize.Width*factor.Width),(int)Math.Round(preferredClientSize.Height*factor.Height));
            }finally{scaling=wasScaling;}
        }
        void ConstrainNativeBounds(){
            if(!loaded||fitting||scaling||movingOrSizing||IsDisposed||Disposing||WindowState!=FormWindowState.Normal)return;
            var area=WorkingAreaProvider(this);if(area.Width<=0||area.Height<=0||area.Contains(Bounds))return;
            fitting=true;
            try{
                // Windows can apply a later move/resize after the initial fit,
                // even without a monitor change. Constrain the actual outer
                // bounds, not the preferred client size: keep valid user resizes.
                Size=new Size(Math.Min(Width,area.Width),Math.Min(Height,area.Height));
                Location=new Point(Math.Max(area.Left,Math.Min(Left,area.Right-Width)),Math.Max(area.Top,Math.Min(Top,area.Bottom-Height)));
            }finally{fitting=false;LayoutClientArea();}
        }
        protected override void WndProc(ref Message message){
            if(message.Msg==0x0231)movingOrSizing=true; // WM_ENTERSIZEMOVE
            base.WndProc(ref message);
            // Let a user drag across monitor boundaries before constraining the
            // completed position to the destination work area.
            if(message.Msg==0x0232){
                movingOrSizing=false;
                ConstrainNativeBounds();
                if(loaded&&!IsDisposed&&!Disposing){var area=WorkingAreaProvider(this);if(area.Width>0&&area.Height>0)lastWorkArea=area;}
            } // WM_EXITSIZEMOVE
            // WM_DPICHANGED also covers Framework configurations without automatic DPI events.
            if(message.Msg==0x02E0&&loaded){
                int msgDpi=(int)(message.WParam.ToInt64()&0xFFFF);
                float nextScale=(DialogDpi.DeviceDpiReader==DialogDpi.DefaultDeviceDpi&&msgDpi>=96)?(msgDpi/96f):DialogDpi.Scale(this);
                ApplyDpiScale(nextScale);
                FitToWorkingArea(true);
            }
            // Run after WinForms has consumed both WM_MOVE and WM_SIZE, rather
            // than correcting an intermediate ClientSizeChanged notification.
            if(message.Msg==0x0047)ConstrainNativeBounds(); // WM_WINDOWPOSCHANGED
        }
        internal Label Caption(string text,bool title=false,bool description=false,bool cardTitle=false){
            return new Label {Text=text,AutoSize=true,UseMnemonic=false,BackColor=Theme.Card,ForeColor=description?Theme.Muted:Theme.Foreground,Font=title?titleFont:cardTitle?cardTitleFont:description?descriptionFont:bodyFont,Margin=new Padding(0,0,0,4)};
        }
        protected override void OnHandleCreated(EventArgs e){base.OnHandleCreated(e);ThemedTitleBar.Apply(Handle,Theme,BackColor,Color.Empty);}
        protected override void OnBackColorChanged(EventArgs e){base.OnBackColorChanged(e);if(IsHandleCreated&&Theme!=null)ThemedTitleBar.Apply(Handle,Theme,BackColor,Color.Empty);}
        protected override void Dispose(bool disposing){
            base.Dispose(disposing);
            if(disposing){
                bodyFont.Dispose();titleFont.Dispose();descriptionFont.Dispose();cardTitleFont.Dispose();
                if(ownedWindowIcon!=null){ownedWindowIcon.Dispose();ownedWindowIcon=null;}
            }
        }
    }

    internal enum ThemedButtonKind {Primary,Secondary,Text}
    internal static class DialogPaint {
        internal static void Background(Control control,PaintEventArgs e,Color color){
            using(var brush=new SolidBrush(color))e.Graphics.FillRectangle(brush,control.ClientRectangle);
        }
        internal static void InheritBackground(Control control){
            if(control.Parent!=null)control.BackColor=control.Parent.BackColor;
        }
    }
    internal sealed class ThemedButton:Button {
        readonly DialogTheme theme;readonly ThemedButtonKind baseKind;
        bool hovered,pressed,softened;
        object motionHandle;
        readonly SpringChannel hoverT=new SpringChannel(0f,SpringParams.Gentle);
        readonly SpringChannel pressT=new SpringChannel(0f,SpringParams.Snappy);
        // A softened primary stays clickable but paints like a secondary until its input is ready.
        internal bool Softened {get{return softened;}set{if(softened==value)return;softened=value;Invalidate();}}
        ThemedButtonKind kind {get{return softened&&baseKind==ThemedButtonKind.Primary?ThemedButtonKind.Secondary:baseKind;}}
        internal ThemedButton(DialogTheme theme,ThemedButtonKind kind=ThemedButtonKind.Secondary){
            this.theme=theme;baseKind=kind;
            FlatStyle=theme.HighContrast?FlatStyle.Standard:FlatStyle.Flat;FlatAppearance.BorderSize=0;UseVisualStyleBackColor=theme.HighContrast;
            SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,!theme.HighContrast);
            SetStyle(ControlStyles.Opaque|ControlStyles.SupportsTransparentBackColor,false);
            BackColor=theme.HighContrast?SystemColors.Control:theme.Card;ForeColor=theme.Foreground;Height=VisualDesign.SelectionHeight;Padding=new Padding(14,0,14,0);Margin=new Padding(VisualDesign.CardGap,0,0,0);
            AccessibleRole=AccessibleRole.PushButton;
        }
        float ScaleFactor {get{return DialogDpi.Scale(this);}}
        public override Size GetPreferredSize(Size proposedSize){
            Size text;using(var font=new Font(Font.FontFamily,VisualDesign.DeviceNameFontSize*ScaleFactor,baseKind==ThemedButtonKind.Primary?FontStyle.Bold:FontStyle.Regular,GraphicsUnit.Pixel))text=TextRenderer.MeasureText(Text,font,Size.Empty,TextFormatFlags.SingleLine);
            int width=Math.Max(MinimumSize.Width,text.Width+Padding.Horizontal),height=Math.Max(MinimumSize.Height,(int)Math.Round(VisualDesign.SelectionHeight*ScaleFactor));
            return new Size(MaximumSize.Width>0?Math.Min(width,MaximumSize.Width):width,MaximumSize.Height>0?Math.Min(height,MaximumSize.Height):height);
        }
        internal Color FillFor(bool hover,bool down){
            Color fill=kind==ThemedButtonKind.Text?theme.Card:Enabled&&kind==ThemedButtonKind.Primary?theme.Selected:theme.Track;
            if(kind==ThemedButtonKind.Primary&&Enabled&&(hover||down)&&!theme.HighContrast){
                // Tint away from the label colour so hover/pressed never lowers text contrast on the solid accent.
                bool lightInk=theme.SelectedForeground.GetBrightness()>theme.Selected.GetBrightness();
                return ThemePalette.Blend(fill,lightInk?Color.Black:Color.White,down?38:22);
            }
            return Enabled&&(hover||down)?theme.Interaction(fill,down):fill;
        }
        // Continuous fill between the discrete rest, hover and pressed colours. At 0/1 the
        // endpoints return FillFor() verbatim, so reduced-motion and settled paints stay exact.
        internal Color FillForMotion(float hover,float down){
            Color rest=FillFor(false,false);Color hot=FillFor(true,false);Color downFill=FillFor(true,true);
            Color fill=hover<=0f?rest:hover>=1f?hot:SharedMotionDriver.LerpColor(rest,hot,hover);
            if(down<=0f)return fill;
            return down>=1f?downFill:SharedMotionDriver.LerpColor(fill,downFill,down);
        }
        bool MotionAllowed {get{return SharedMotionDriver.MotionEnabled&&IsHandleCreated&&Visible;}}
        void SyncMotion(){
            bool allow=MotionAllowed;
            hoverT.SetTarget(hovered?1f:0f,allow);
            pressT.SetTarget(pressed?1f:0f,allow);
            if(!hoverT.Settled||!pressT.Settled)EnsureMotion();
            Invalidate();
        }
        void EnsureMotion(){
            if(motionHandle!=null||IsDisposed)return;
            motionHandle=SharedMotionDriver.Subscribe(delegate(float dt){
                if(IsDisposed||Disposing){motionHandle=null;return false;}
                bool active=hoverT.Step(dt)|pressT.Step(dt);
                Invalidate();
                if(!active)motionHandle=null;
                return active;
            });
        }
        protected override void Dispose(bool disposing){
            if(disposing&&motionHandle!=null){SharedMotionDriver.Unsubscribe(motionHandle);motionHandle=null;}
            base.Dispose(disposing);
        }
        internal static Color OutlineColor(DialogTheme theme){return ThemePalette.Blend(theme.Track,theme.Foreground,theme.Dark?96:84);}
        internal Color TextFor(bool hover,bool down){
            if(!Enabled)return theme.Muted;
            if(theme.HighContrast&&(hover||down))return theme.SelectedForeground;
            return kind==ThemedButtonKind.Primary?theme.SelectedForeground:kind==ThemedButtonKind.Text?theme.Accent:theme.Foreground;
        }
        static void DrawRoundedOutline(Graphics g,RectangleF r,Color color,float width,float radius){
            if(r.Width<2f||r.Height<2f)return;
            using(var path=VisualDesign.RoundRect(r.X+.5f,r.Y+.5f,r.Width-1f,r.Height-1f,Math.Max(0f,radius-.5f)))
            using(var pen=new Pen(color,width)){
                g.DrawPath(pen,path);
            }
        }
        static void DrawTopHighlight(Graphics g,RectangleF face,float radius,int alpha){
            if(face.Width<=radius*2f+2f||face.Height<4f)return;
            float y=face.Top+1f;
            using(var hi=new Pen(Color.FromArgb(alpha,Color.White),1f)){
                g.DrawLine(hi,face.Left+radius,y,face.Right-radius,y);
            }
        }
        void DrawStyledButtonFace(Graphics g,RectangleF rect,Color fill,bool primary,float radius,out RectangleF face){
            string key=theme.Palette!=null?theme.Palette.ThemeKey:ThemeTokens6.Nordic;
            bool dark=theme.Dark;
            face=rect;
            if(key==ThemeTokens6.Retro&&rect.Height>=10f){
                float lip=2f;
                face=new RectangleF(rect.X,rect.Y,rect.Width,rect.Height-lip);
                var lipRect=new RectangleF(rect.X,rect.Y+lip,rect.Width,face.Height);
                Color lipColor=primary
                    ?ThemePalette.Blend(fill,Color.Black,dark?115:82)
                    :(dark?Color.FromArgb(17,20,23):Color.FromArgb(168,178,177));
                Color edge=primary
                    ?ThemePalette.Blend(fill,Color.Black,dark?95:64)
                    :(dark?Color.FromArgb(64,72,83):Color.FromArgb(174,183,182));
                CompactRenderer.Fill(g,lipRect,lipColor,radius);
                CompactRenderer.Fill(g,face,fill,radius);
                DrawTopHighlight(g,face,radius,primary?(dark?44:72):(dark?24:225));
                DrawRoundedOutline(g,face,edge,1f,radius);
            }else if(key==ThemeTokens6.Leica){
                CompactRenderer.Fill(g,face,fill,radius);
                DrawTopHighlight(g,face,radius,primary?(dark?42:82):(dark?26:235));
                Color edge=primary
                    ?ThemePalette.Blend(fill,dark?Color.White:Color.Black,dark?36:48)
                    :OutlineColor(theme);
                DrawRoundedOutline(g,face,edge,1f,radius);
            }else if(key==ThemeTokens6.Neumorphic){
                CompactRenderer.Fill(g,face,fill,radius);
                if(face.Width>=6f&&face.Height>=6f){
                    var saved=g.Save();
                    try{
                        using(var clip=VisualDesign.RoundRect(face.X,face.Y,face.Width,face.Height,radius)){
                            g.SetClip(clip,CombineMode.Intersect);
                            Color hiEdge=primary
                                ?Color.FromArgb(dark?52:90,Color.White)
                                :Color.FromArgb(dark?44:210,Color.White);
                            Color shEdge=primary
                                ?Color.FromArgb(dark?95:62,Color.Black)
                                :Color.FromArgb(dark?98:68,dark?Color.Black:Color.FromArgb(148,162,182));
                            using(var pHi=new Pen(hiEdge,1.1f))
                            using(var pSh=new Pen(shEdge,1.1f)){
                                g.DrawLine(pHi,face.X+1f,face.Y+.5f,face.Right-2f,face.Y+.5f);
                                g.DrawLine(pHi,face.X+.5f,face.Y+1f,face.X+.5f,face.Bottom-2f);
                                g.DrawLine(pSh,face.X+2f,face.Bottom-.5f,face.Right-1f,face.Bottom-.5f);
                                g.DrawLine(pSh,face.Right-.5f,face.Y+2f,face.Right-.5f,face.Bottom-1f);
                            }
                        }
                    }finally{g.Restore(saved);}
                }
            }else if(key==ThemeTokens6.Nothing){
                CompactRenderer.Fill(g,face,fill,radius);
                Color edge=primary
                    ?ThemePalette.Blend(fill,theme.Foreground,dark?56:44)
                    :(dark?Color.FromArgb(72,82,96):Color.FromArgb(148,158,172));
                DrawRoundedOutline(g,face,edge,1f,radius);
            }else if(key==ThemeTokens6.Mica){
                CompactRenderer.Fill(g,face,fill,radius);
                DrawTopHighlight(g,face,radius,primary?(dark?48:92):(dark?42:220));
                if(!primary){
                    Color edge=ThemePalette.Blend(fill,theme.Foreground,dark?52:40);
                    DrawRoundedOutline(g,face,edge,1f,radius);
                }
            }else{
                CompactRenderer.Fill(g,face,fill,radius);
                if(!primary)DrawRoundedOutline(g,face,OutlineColor(theme),1f,radius);
            }
        }
        protected override void OnPaint(PaintEventArgs e){
            if(Width<=0||Height<=0)return;
            if(theme.HighContrast){base.OnPaint(e);return;}
            float scale=ScaleFactor;var state=e.Graphics.Save();e.Graphics.ScaleTransform(scale,scale);e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;e.Graphics.TextRenderingHint=System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            var rect=new RectangleF(0,0,Width/scale,Height/scale);
            float radius=theme.Palette!=null?theme.Palette.ButtonRadius:VisualDesign.SelectionRadius;
            float ht=Math.Max(0f,Math.Min(1f,hoverT.Value));
            float pt=Math.Max(0f,Math.Min(1f,pressT.Value));
            if(kind!=ThemedButtonKind.Text&&pt>0.005f&&Enabled){
                // Subtle press scale, matching the Control Center swatch cards.
                float sc=1f-0.018f*pt;
                e.Graphics.TranslateTransform(rect.Width/2f,rect.Height/2f);
                e.Graphics.ScaleTransform(sc,sc);
                e.Graphics.TranslateTransform(-rect.Width/2f,-rect.Height/2f);
            }
            if(kind==ThemedButtonKind.Primary){
                // Solid accent call-to-action: Selected fill with SelectedForeground text; hover/pressed tint the fill, disabled falls back to the track.
                RectangleF face;
                DrawStyledButtonFace(e.Graphics,rect,FillForMotion(ht,pt),true,radius,out face);
                if(face.Width>=12f&&face.Height>4f)InteractionLayout.Paint(e.Graphics,DialogInteraction.Card(this,scale,rect),face,0,Enabled?new PanelFeedback {HoverAction=hovered?0:-1,PressedAction=pressed?0:-1,KeyboardFocus=Focused&&ShowFocusCues?0:-1}:null,theme.Dark,true,delegate{CompactRenderer.DrawLabel(e.Graphics,Text,VisualDesign.SelectionTextRect(face),VisualDesign.DeviceNameFontSize,true,TextFor(hovered,pressed),StringAlignment.Center);},false,1,2,VisualDesign.SelectionFocusRect(face));
            }else if(kind==ThemedButtonKind.Secondary&&Enabled){
                // Enabled: theme-styled surface/edge with full-strength text. Disabled falls through to the flat, muted track below.
                RectangleF face;
                DrawStyledButtonFace(e.Graphics,rect,FillForMotion(ht,pt),false,radius,out face);
                if(face.Width>=12f&&face.Height>4f)InteractionLayout.Paint(e.Graphics,DialogInteraction.Card(this,scale,rect),face,0,new PanelFeedback {HoverAction=-1,PressedAction=-1,KeyboardFocus=Focused&&ShowFocusCues?0:-1},theme.Dark,false,delegate{CompactRenderer.DrawLabel(e.Graphics,Text,VisualDesign.SelectionTextRect(face),VisualDesign.DeviceNameFontSize,false,TextFor(hovered,pressed),StringAlignment.Center);},false,1,2,VisualDesign.SelectionFocusRect(face));
            }else if(kind!=ThemedButtonKind.Text){
                CompactRenderer.Fill(e.Graphics,rect,theme.Track,radius);
                if(rect.Width>=12f&&rect.Height>4f)CompactRenderer.Selection(e.Graphics,rect,Text,null,kind==ThemedButtonKind.Primary,Enabled,hovered,pressed,false,theme.Dark,Focused&&ShowFocusCues,DialogInteraction.Card(this,scale,rect));
            }else if(rect.Width>=1f&&rect.Height>=1f){
                InteractionLayout.Paint(e.Graphics,DialogInteraction.Card(this,scale,rect),rect,0,Enabled?new PanelFeedback {HoverAction=hovered?0:-1,PressedAction=pressed?0:-1,KeyboardFocus=Focused&&ShowFocusCues?0:-1}:null,theme.Dark,false,delegate{CompactRenderer.DrawLabel(e.Graphics,Text,rect,VisualDesign.DeviceNameFontSize,false,TextFor(hovered,pressed),StringAlignment.Center);});
            }
            e.Graphics.Restore(state);
        }
        protected override void OnParentChanged(EventArgs e){base.OnParentChanged(e);if(!theme.HighContrast)DialogPaint.InheritBackground(this);}
        protected override void OnParentBackColorChanged(EventArgs e){base.OnParentBackColorChanged(e);if(!theme.HighContrast)DialogPaint.InheritBackground(this);}
        protected override void OnPaintBackground(PaintEventArgs e){if(theme.HighContrast)base.OnPaintBackground(e);else DialogPaint.Background(this,e,BackColor);}
        public override void NotifyDefault(bool value){base.NotifyDefault(value);Invalidate();}
        protected override void OnMouseEnter(EventArgs e){hovered=true;SyncMotion();base.OnMouseEnter(e);}
        protected override void OnMouseLeave(EventArgs e){hovered=false;SyncMotion();base.OnMouseLeave(e);}
        protected override void OnMouseDown(MouseEventArgs e){if(e.Button==MouseButtons.Left)pressed=true;SyncMotion();base.OnMouseDown(e);}
        protected override void OnMouseUp(MouseEventArgs e){pressed=false;SyncMotion();base.OnMouseUp(e);}
        protected override void OnMouseCaptureChanged(EventArgs e){pressed=false;SyncMotion();base.OnMouseCaptureChanged(e);}
        protected override void OnKeyDown(KeyEventArgs e){if(e.KeyCode==Keys.Space)pressed=true;SyncMotion();base.OnKeyDown(e);}
        protected override void OnKeyUp(KeyEventArgs e){pressed=false;SyncMotion();base.OnKeyUp(e);}
        protected override void OnGotFocus(EventArgs e){Invalidate();base.OnGotFocus(e);}
        protected override void OnLostFocus(EventArgs e){pressed=false;SyncMotion();base.OnLostFocus(e);}
        protected override void OnEnabledChanged(EventArgs e){hovered=pressed=false;SyncMotion();base.OnEnabledChanged(e);}
    }

    internal class ThemedSection:Panel {
        protected readonly DialogTheme theme;
        internal ThemedSection(DialogTheme theme){
            this.theme=theme;
            SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,!theme.HighContrast);
            SetStyle(ControlStyles.Opaque|ControlStyles.SupportsTransparentBackColor,false);
            BackColor=theme.HighContrast?SystemColors.Window:theme.Card;ForeColor=theme.Foreground;Padding=Padding.Empty;
            Margin=new Padding(0,0,0,14);
        }
        protected float ScaleFactor {get{return DialogDpi.Scale(this);}}
        protected override void OnPaintBackground(PaintEventArgs e){
            if(theme.HighContrast)base.OnPaintBackground(e);
            // Layout-only regions share the client's flat surface. Never replay
            // the parent's children into this DC, including around inset corners.
            else DialogPaint.Background(this,e,Parent==null?BackColor:Parent.BackColor);
        }
    }
    internal sealed class ThemedTextBox:ThemedSection {
        internal readonly TextBoxBase Input;
        internal ThemedTextBox(DialogTheme theme,TextBoxBase input):base(theme){
            Input=input;Padding=new Padding(10);TabStop=false;
            input.BorderStyle=theme.HighContrast?BorderStyle.Fixed3D:BorderStyle.None;input.BackColor=theme.HighContrast?SystemColors.Window:theme.Track;input.ForeColor=theme.Foreground;
            input.Dock=DockStyle.Fill;input.Margin=Padding.Empty;Controls.Add(input);
            input.GotFocus+=delegate{Invalidate();};input.LostFocus+=delegate{Invalidate();};
            var plain=input as TextBox;if(plain!=null&&plain.Multiline)DialogScrollbars.Attach(plain,theme);
            Height=input.PreferredHeight+Padding.Vertical;
        }
        protected override void OnFontChanged(EventArgs e){base.OnFontChanged(e);if(Input!=null&&!Input.Multiline)Height=Input.PreferredHeight+Padding.Vertical;}
        protected override void OnPaint(PaintEventArgs e){
            if(theme.HighContrast||Width<=0||Height<=0)return;
            float scale=ScaleFactor;var state=e.Graphics.Save();e.Graphics.ScaleTransform(scale,scale);e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
            var rect=new RectangleF(0,0,Width/scale,Height/scale);CompactRenderer.Fill(e.Graphics,rect,theme.Track,VisualDesign.SelectionRadius);
            if(Input.ContainsFocus)CompactRenderer.Outline(e.Graphics,rect,theme.Accent,1);e.Graphics.Restore(state);
        }
    }

    // One HWND owns the complete track; accessible children retain radio semantics.
    internal sealed class ThemedSegments:Control {
        readonly DialogTheme theme;readonly List<SegmentAccessibleObject> options=new List<SegmentAccessibleObject>();
        int columns=4,selectedIndex=-1,hovered=-1,pressed=-1;bool arranging;
        internal ThemedSegments(DialogTheme theme){
            this.theme=theme;TabStop=true;AccessibleRole=AccessibleRole.Grouping;
            SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
            SetStyle(ControlStyles.Opaque|ControlStyles.SupportsTransparentBackColor,false);
            BackColor=theme.HighContrast?SystemColors.Window:theme.Card;
        }
        float ScaleFactor {get{return DialogDpi.Scale(this);}}
        internal int OptionCount {get{return options.Count;}}
        internal string SelectedValue {get{return selectedIndex<0?null:options[selectedIndex].SelectionValue;}}
        internal event EventHandler SelectedIndexChanged;
        internal int SelectedIndex {
            get{return selectedIndex;}
            set{
                if(value<0||value>=options.Count)throw new ArgumentOutOfRangeException("value");
                if(selectedIndex==value)return;
                int previous=selectedIndex;selectedIndex=value;Invalidate();
                if(previous>=0)AccessibilityNotifyClients(AccessibleEvents.StateChange,previous);
                AccessibilityNotifyClients(AccessibleEvents.StateChange,value);AccessibilityNotifyClients(AccessibleEvents.Selection,value);
                if(Focused)AccessibilityNotifyClients(AccessibleEvents.Focus,value);
                var changed=SelectedIndexChanged;
                if(changed!=null)changed(this,EventArgs.Empty);
            }
        }
        internal void AddOption(string name,string text,string value){
            options.Add(new SegmentAccessibleObject(this,options.Count,name,text,value));
            if(selectedIndex<0)selectedIndex=0;PerformLayout();Invalidate();
        }
        internal void ClearSelection(){
            if(selectedIndex<0)return;
            int previous=selectedIndex;selectedIndex=-1;Invalidate();
            AccessibilityNotifyClients(AccessibleEvents.StateChange,previous);
            var changed=SelectedIndexChanged;
            if(changed!=null)changed(this,EventArgs.Empty);
        }
        // Keep the existing Category-* identifiers independently of native child controls.
        internal AccessibleObject GetOption(string name){foreach(var option in options)if(option.ControlName==name)return option;throw new ArgumentException("Unknown segment: "+name);}
        protected override void OnParentChanged(EventArgs e){base.OnParentChanged(e);DialogPaint.InheritBackground(this);}
        protected override void OnParentBackColorChanged(EventArgs e){base.OnParentBackColorChanged(e);DialogPaint.InheritBackground(this);}
        protected override void OnPaintBackground(PaintEventArgs e){if(theme.HighContrast)base.OnPaintBackground(e);else DialogPaint.Background(this,e,BackColor);}
        int ColumnsFor(int width){
            int minimum=0;
            using(var font=new Font(Font.FontFamily,VisualDesign.DeviceNameFontSize*ScaleFactor,FontStyle.Regular,GraphicsUnit.Pixel))
                foreach(var option in options)minimum=Math.Max(minimum,TextRenderer.MeasureText(option.Name,theme.HighContrast?Font:font,Size.Empty,TextFormatFlags.NoPadding|TextFormatFlags.SingleLine).Width+(int)Math.Round(20*ScaleFactor));
            return width>=minimum*4+6*ScaleFactor?4:2;
        }
        int Rows(int count){return Math.Max(1,(options.Count+count-1)/count);}
        int RowHeight {get{return (int)Math.Round(VisualDesign.SelectionHeight*ScaleFactor);}}
        int Gap {get{return (int)Math.Round(2*ScaleFactor);}}
        public override Size GetPreferredSize(Size proposedSize){int width=proposedSize.Width>0?proposedSize.Width:Width;int rows=Rows(ColumnsFor(width));return new Size(width,rows*RowHeight+(rows-1)*Gap);}
        internal Rectangle SegmentBounds(int index){
            int width=Math.Max(1,(ClientSize.Width-(columns-1)*Gap)/columns),column=index%columns;
            return new Rectangle(column*(width+Gap),index/columns*(RowHeight+Gap),column==columns-1?Math.Max(0,ClientSize.Width-column*(width+Gap)):width,RowHeight);
        }
        protected override void OnLayout(LayoutEventArgs e){
            base.OnLayout(e);if(arranging||options==null||options.Count==0)return;arranging=true;
            try{
                columns=ColumnsFor(ClientSize.Width);Height=Rows(columns)*RowHeight+(Rows(columns)-1)*Gap;Invalidate();
            }finally{arranging=false;}
        }
        RectangleF? ScrollViewport(float scale){
            RectangleF? viewport=null;
            for(Control parent=Parent;parent!=null;parent=parent.Parent){
                var scroll=parent as ScrollableControl;
                if(scroll==null||!scroll.AutoScroll)continue;
                var pixels=RectangleToClient(scroll.RectangleToScreen(scroll.ClientRectangle));
                var logical=new RectangleF(pixels.X/scale,pixels.Y/scale,pixels.Width/scale,pixels.Height/scale);
                viewport=viewport.HasValue?RectangleF.Intersect(viewport.Value,logical):logical;
            }
            return viewport;
        }
        protected override void OnPaint(PaintEventArgs e){
            base.OnPaint(e);
            if(Width<=0||Height<=0)return;
            float scale=ScaleFactor;var state=e.Graphics.Save();e.Graphics.SetClip(ClientRectangle,CombineMode.Intersect);
            RectangleF? viewport=null;
            if(!theme.HighContrast){
                e.Graphics.ScaleTransform(scale,scale);e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;e.Graphics.TextRenderingHint=System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                viewport=ScrollViewport(scale);
                if(viewport.HasValue)e.Graphics.SetClip(viewport.Value,CombineMode.Intersect);
                for(int row=0;row<Rows(columns);row++)CompactRenderer.Fill(e.Graphics,new RectangleF(0,row*(RowHeight+Gap)/scale,Width/scale,RowHeight/scale),theme.Track,VisualDesign.SelectionRadius);
            }
            for(int i=0;i<options.Count;i++){
                var bounds=SegmentBounds(i);
                if(bounds.Width<=0||bounds.Height<=0)continue;
                var segmentState=e.Graphics.Save();
                var rect=new RectangleF(bounds.X/scale,bounds.Y/scale,bounds.Width/scale,bounds.Height/scale);
                e.Graphics.SetClip(theme.HighContrast?(RectangleF)bounds:rect,CombineMode.Intersect);
                if(theme.HighContrast){
                    var radioState=!Enabled?(i==selectedIndex?System.Windows.Forms.VisualStyles.RadioButtonState.CheckedDisabled:System.Windows.Forms.VisualStyles.RadioButtonState.UncheckedDisabled):i==selectedIndex?System.Windows.Forms.VisualStyles.RadioButtonState.CheckedNormal:System.Windows.Forms.VisualStyles.RadioButtonState.UncheckedNormal;
                    var glyph=RadioButtonRenderer.GetGlyphSize(e.Graphics,radioState);
                    RadioButtonRenderer.DrawRadioButton(e.Graphics,new Point(bounds.Left,bounds.Top+(bounds.Height-glyph.Height)/2),radioState);
                    int textLeft=Math.Min(bounds.Right,bounds.Left+glyph.Width+3);
                    var textBounds=Rectangle.FromLTRB(textLeft,bounds.Top,bounds.Right,bounds.Bottom);
                    if(textBounds.Width>0&&textBounds.Height>0){
                        TextRenderer.DrawText(e.Graphics,options[i].Name,Font,textBounds,Enabled?SystemColors.WindowText:SystemColors.GrayText,TextFormatFlags.Left|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis|TextFormatFlags.PreserveGraphicsClipping);
                        if(Focused&&ShowFocusCues&&i==selectedIndex)ControlPaint.DrawFocusRectangle(e.Graphics,textBounds);
                    }
                }else if(rect.Width>=12f&&rect.Height>4f){
                    var card=DialogInteraction.Card(this,scale,rect);
                    if(viewport.HasValue){
                        // Measure the full segment while the scroll viewport clips its visible pixels.
                        var segmentCard=rect;
                        segmentCard.Inflate(8,8);
                        card=RectangleF.Union(card,segmentCard);
                    }
                    CompactRenderer.Selection(e.Graphics,rect,options[i].Name,null,i==selectedIndex,Enabled,
                        i==hovered,i==pressed,false,theme.Dark,Focused&&ShowFocusCues&&i==selectedIndex,card,viewport:viewport);
                }
                e.Graphics.Restore(segmentState);
            }
            e.Graphics.Restore(state);
        }
        int HitTest(Point point){for(int i=0;i<options.Count;i++)if(SegmentBounds(i).Contains(point)&&ClientRectangle.Contains(point))return i;return -1;}
        protected override bool ProcessDialogKey(Keys keyData){
            Keys key=keyData&Keys.KeyCode;
            int step=key==Keys.Left?-1:key==Keys.Right?1:key==Keys.Up?-columns:key==Keys.Down?columns:0;
            if((keyData&Keys.Modifiers)==Keys.None&&step!=0&&Enabled&&options.Count>0){SelectedIndex=((selectedIndex+step)%options.Count+options.Count)%options.Count;return true;}
            return base.ProcessDialogKey(keyData);
        }
        protected override void OnMouseMove(MouseEventArgs e){hovered=Enabled?HitTest(e.Location):-1;Invalidate();base.OnMouseMove(e);}
        protected override void OnMouseLeave(EventArgs e){hovered=-1;Invalidate();base.OnMouseLeave(e);}
        protected override void OnMouseDown(MouseEventArgs e){if(Enabled&&e.Button==MouseButtons.Left){Focus();pressed=HitTest(e.Location);Capture=true;Invalidate();}base.OnMouseDown(e);}
        protected override void OnMouseUp(MouseEventArgs e){
            int target=pressed;pressed=-1;Capture=false;
            if(Enabled&&e.Button==MouseButtons.Left&&target>=0&&HitTest(e.Location)==target)SelectedIndex=target;
            Invalidate();base.OnMouseUp(e);
        }
        protected override void OnMouseCaptureChanged(EventArgs e){pressed=-1;Invalidate();base.OnMouseCaptureChanged(e);}
        protected override void OnGotFocus(EventArgs e){Invalidate();base.OnGotFocus(e);if(selectedIndex>=0)AccessibilityNotifyClients(AccessibleEvents.Focus,selectedIndex);}
        protected override void OnLostFocus(EventArgs e){pressed=-1;Invalidate();base.OnLostFocus(e);}
        protected override void OnEnabledChanged(EventArgs e){hovered=pressed=-1;Invalidate();base.OnEnabledChanged(e);}
        protected override AccessibleObject CreateAccessibilityInstance(){return new SegmentsAccessibleObject(this);}
        sealed class SegmentsAccessibleObject:ControlAccessibleObject {
            readonly ThemedSegments owner;
            internal SegmentsAccessibleObject(ThemedSegments owner):base(owner){this.owner=owner;}
            public override int GetChildCount(){return owner.options.Count;}
            public override AccessibleObject GetChild(int index){return index>=0&&index<owner.options.Count?owner.options[index]:null;}
            public override AccessibleObject GetSelected(){return GetChild(owner.selectedIndex);}
            public override AccessibleObject GetFocused(){return owner.Focused?GetSelected():null;}
            public override AccessibleObject HitTest(int x,int y){return GetChild(owner.HitTest(owner.PointToClient(new Point(x,y))))??base.HitTest(x,y);}
            public override AccessibleObject Navigate(AccessibleNavigation direction){if(direction==AccessibleNavigation.FirstChild)return GetChild(0);if(direction==AccessibleNavigation.LastChild)return GetChild(GetChildCount()-1);return base.Navigate(direction);}
        }
        sealed class SegmentAccessibleObject:AccessibleObject {
            readonly ThemedSegments owner;readonly int index;readonly string label;
            internal readonly string ControlName,SelectionValue;
            internal SegmentAccessibleObject(ThemedSegments owner,int index,string name,string text,string value){this.owner=owner;this.index=index;ControlName=name;label=text;SelectionValue=value;}
            public override string Name {get{return label;}set{}}
            public override AccessibleRole Role {get{return AccessibleRole.RadioButton;}}
            public override AccessibleObject Parent {get{return owner.AccessibilityObject;}}
            public override Rectangle Bounds {get{return owner.RectangleToScreen(owner.SegmentBounds(index));}}
            public override string DefaultAction {get{return "选择";}}
            public override AccessibleStates State {get{return AccessibleStates.Focusable|AccessibleStates.Selectable|(owner.selectedIndex==index?AccessibleStates.Checked|AccessibleStates.Selected:0)|(owner.Focused&&owner.selectedIndex==index?AccessibleStates.Focused:0)|(!owner.Enabled?AccessibleStates.Unavailable:0)|(!owner.Visible?AccessibleStates.Invisible:0);}}
            public override void DoDefaultAction(){if(owner.Enabled){owner.Focus();owner.SelectedIndex=index;}}
            public override void Select(AccessibleSelection flags){if(!owner.Enabled)return;if((flags&AccessibleSelection.TakeFocus)!=0)owner.Focus();if((flags&(AccessibleSelection.TakeFocus|AccessibleSelection.TakeSelection|AccessibleSelection.AddSelection))!=0)owner.SelectedIndex=index;}
            public override AccessibleObject Navigate(AccessibleNavigation direction){
                int step=direction==AccessibleNavigation.Next||direction==AccessibleNavigation.Right?1:direction==AccessibleNavigation.Previous||direction==AccessibleNavigation.Left?-1:direction==AccessibleNavigation.Down?owner.columns:direction==AccessibleNavigation.Up?-owner.columns:0;
                return step==0?null:owner.AccessibilityObject.GetChild(index+step);
            }
        }
    }
    internal sealed class ThemedSwitch:CheckBox {
        readonly DialogTheme theme;bool hovered,pressed;
        internal ThemedSwitch(DialogTheme theme){
            this.theme=theme;AutoSize=true;
            SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,!theme.HighContrast);
            SetStyle(ControlStyles.Opaque|ControlStyles.SupportsTransparentBackColor,false);
            BackColor=theme.HighContrast?SystemColors.Window:theme.Card;ForeColor=theme.Foreground;
        }
        float ScaleFactor {get{return DialogDpi.Scale(this);}}
        public override Size GetPreferredSize(Size proposedSize){
            if(theme.HighContrast)return base.GetPreferredSize(proposedSize);
            using(var font=new Font(Font.FontFamily,VisualDesign.BodyFontSize*ScaleFactor,FontStyle.Regular,GraphicsUnit.Pixel))return new Size(TextRenderer.MeasureText(Text,font).Width+(int)Math.Round(57*ScaleFactor),(int)Math.Round(VisualDesign.SelectionHeight*ScaleFactor));
        }
        protected override void OnPaintBackground(PaintEventArgs e){if(theme.HighContrast)base.OnPaintBackground(e);else DialogPaint.Background(this,e,BackColor);}
        protected override void OnPaint(PaintEventArgs e){
            if(Width<=0||Height<=0)return;
            if(theme.HighContrast){base.OnPaint(e);return;}
            float scale=ScaleFactor;
            var rect=new RectangleF(0,0,Width/scale,Height/scale);
            if(rect.Width<37f||rect.Height<VisualDesign.ToggleHeight)return;
            var state=e.Graphics.Save();e.Graphics.ScaleTransform(scale,scale);e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;e.Graphics.TextRenderingHint=System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            var viewport=DialogInteraction.ScrollViewport(this,scale);
            if(viewport.HasValue)e.Graphics.SetClip(viewport.Value,CombineMode.Intersect);
            var card=DialogInteraction.Card(this,scale,rect);
            if(viewport.HasValue){var switchCard=rect;switchCard.Inflate(8,8);card=RectangleF.Union(card,switchCard);}
            InteractionLayout.Paint(e.Graphics,card,rect,0,Enabled?new PanelFeedback {HoverAction=hovered?0:-1,PressedAction=pressed?0:-1,KeyboardFocus=Focused&&ShowFocusCues?0:-1}:null,theme.Dark,false,delegate{
            float labelWidth=Math.Max(0f,rect.Width-51f);
            if(labelWidth>0f)CompactRenderer.DrawLabel(e.Graphics,Text,new RectangleF(6,0,labelWidth,rect.Height),VisualDesign.DeviceNameFontSize,false,Enabled?theme.Foreground:theme.Muted,StringAlignment.Near);
            PopupPages.DrawToggle(e.Graphics,rect,Checked,Enabled,theme.Dark);
            },viewport:viewport);e.Graphics.Restore(state);
        }
        protected override void OnParentChanged(EventArgs e){base.OnParentChanged(e);DialogPaint.InheritBackground(this);}
        protected override void OnParentBackColorChanged(EventArgs e){base.OnParentBackColorChanged(e);DialogPaint.InheritBackground(this);}
        protected override void OnCheckedChanged(EventArgs e){base.OnCheckedChanged(e);Invalidate();}
        protected override void OnMouseEnter(EventArgs e){hovered=true;Invalidate();base.OnMouseEnter(e);}
        protected override void OnMouseLeave(EventArgs e){hovered=pressed=false;Invalidate();base.OnMouseLeave(e);}
        protected override void OnMouseDown(MouseEventArgs e){pressed=e.Button==MouseButtons.Left;Invalidate();base.OnMouseDown(e);}
        protected override void OnMouseUp(MouseEventArgs e){pressed=false;Invalidate();base.OnMouseUp(e);}
        protected override void OnGotFocus(EventArgs e){Invalidate();base.OnGotFocus(e);}
        protected override void OnLostFocus(EventArgs e){pressed=false;Invalidate();base.OnLostFocus(e);}
        protected override void OnEnabledChanged(EventArgs e){hovered=pressed=false;Invalidate();base.OnEnabledChanged(e);}
    }

    internal sealed class ThemedReleaseNotes:RichTextBox {
        readonly DialogTheme theme;bool updating,ready;
        [StructLayout(LayoutKind.Sequential)] struct Paragraph {
            internal uint Size,Mask;internal ushort Numbering,Effects;internal int StartIndent,RightIndent,Offset;internal ushort Alignment,TabCount;
            [MarshalAs(UnmanagedType.ByValArray,SizeConst=32)] internal int[] Tabs;
            internal int SpaceBefore,SpaceAfter,LineSpacing;internal short Style;internal byte LineRule,Outline;internal ushort ShadingWeight,ShadingStyle,NumberingStart,NumberingStyle,NumberingTab,BorderSpace,BorderWidth,Borders;
        }
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SendMessage(IntPtr window,int message,IntPtr wParam,ref Paragraph paragraph);
        internal ThemedReleaseNotes(DialogTheme theme){
            this.theme=theme;ReadOnly=true;Multiline=true;WordWrap=true;DetectUrls=false;BorderStyle=theme.HighContrast?BorderStyle.Fixed3D:BorderStyle.None;
            BackColor=theme.HighContrast?SystemColors.Window:theme.Track;ForeColor=theme.Foreground;ScrollBars=RichTextBoxScrollBars.None;HideSelection=true;SelectionLength=0;
            new DialogCaret(this);
            DialogScrollbars.Track(this,theme);TextChanged+=delegate{FormatLines();UpdateViewport();};
        }
        internal int LineHeight {get{return (int)Math.Ceiling(Font.Height*1.4);}}
        internal int LineCountFor(int width){
            var flags=TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix|TextFormatFlags.TextBoxControl|TextFormatFlags.WordBreak|TextFormatFlags.ExpandTabs;
            var size=TextRenderer.MeasureText(Text+"\u200b",Font,new Size(Math.Max(1,width-4),Int32.MaxValue),flags);
            // GDI's line metric can differ from Font.Height (GDI+), notably for YaHei.
            int line=TextRenderer.MeasureText("A",Font,new Size(Int32.MaxValue,Int32.MaxValue),flags).Height;
            return Math.Max(1,(int)Math.Ceiling(size.Height/(double)Math.Max(1,line)));
        }
        internal int PreferredNotesHeight(int width){return Math.Max(2,Math.Min(14,LineCountFor(width)))*LineHeight+4;}
        void FormatLines(){
            if(!IsHandleCreated||theme.HighContrast)return;
            int start=SelectionStart,length=SelectionLength;SelectAll();
            float dpi;using(var g=CreateGraphics())dpi=g.DpiY;
            if(Single.IsNaN(dpi)||Single.IsInfinity(dpi)||dpi<=0f)dpi=96f;
            var paragraph=new Paragraph {Size=(uint)Marshal.SizeOf(typeof(Paragraph)),Mask=0x100,LineRule=4,LineSpacing=(int)Math.Round(LineHeight*1440f/dpi),Tabs=new int[32]};
            SendMessage(Handle,0x0447,IntPtr.Zero,ref paragraph);Select(start,length);
        }
        void UpdateViewport(){
            if(updating||!ready||!IsHandleCreated)return;updating=true;
            try{
                int width=ClientSize.Width+(ScrollBars==RichTextBoxScrollBars.Vertical?SystemInformation.VerticalScrollBarWidth:0);
                bool overflow=LineCountFor(width)*LineHeight+4>ClientSize.Height;
                var wanted=overflow?RichTextBoxScrollBars.Vertical:RichTextBoxScrollBars.None;if(ScrollBars!=wanted)ScrollBars=wanted;
            }finally{updating=false;}
        }
        // ScrollBars recreates RichEdit's handle; wait for creation and initial layout.
        protected override void OnHandleCreated(EventArgs e){ready=false;base.OnHandleCreated(e);FormatLines();BeginInvoke((MethodInvoker)delegate{if(!IsDisposed&&!Disposing&&IsHandleCreated){ready=true;UpdateViewport();}});}
        protected override void OnHandleDestroyed(EventArgs e){ready=false;base.OnHandleDestroyed(e);}
        protected override void OnSizeChanged(EventArgs e){base.OnSizeChanged(e);UpdateViewport();}
        protected override void OnFontChanged(EventArgs e){base.OnFontChanged(e);FormatLines();UpdateViewport();}
    }

    internal sealed class ThemedMessageBody:Panel {
        readonly Label message;bool arranging;
        internal ThemedMessageBody(DialogTheme theme,string title,string text){
            SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,!theme.HighContrast);
            SetStyle(ControlStyles.Opaque|ControlStyles.SupportsTransparentBackColor,false);
            BackColor=theme.Card;
            message=new Label {Name="MessageText",AccessibleName=title,Text=text,UseMnemonic=false,ForeColor=theme.Foreground,BackColor=theme.Card};
            Controls.Add(message);DialogScrollbars.Track(this,theme);
        }
        public override Size GetPreferredSize(Size proposedSize){return message.GetPreferredSize(new Size(Math.Max(1,proposedSize.Width),0));}
        protected override void OnPaintBackground(PaintEventArgs e){DialogPaint.Background(this,e,BackColor);}
        protected override void OnLayout(LayoutEventArgs e){
            if(arranging||message==null){base.OnLayout(e);return;}
            arranging=true;
            try{
                int width=Math.Max(1,ClientSize.Width+(VerticalScroll.Visible?SystemInformation.VerticalScrollBarWidth:0));
                var size=GetPreferredSize(new Size(width,0));bool overflow=size.Height>ClientSize.Height;
                if(overflow){width=Math.Max(1,width-SystemInformation.VerticalScrollBarWidth);size=GetPreferredSize(new Size(width,0));}
                AutoScroll=overflow;AutoScrollMinSize=new Size(0,overflow?size.Height:0);
                message.SetBounds(0,AutoScrollPosition.Y,width,size.Height);base.OnLayout(e);
            }finally{arranging=false;}
        }
    }

    internal sealed class ThemedProgress:ProgressBar {
        readonly DialogTheme theme;readonly Timer animation=new Timer {Interval=30};
        readonly System.Diagnostics.Stopwatch clock=new System.Diagnostics.Stopwatch();
        bool indeterminate;int value;
        internal ThemedProgress(DialogTheme theme){
            this.theme=theme;Height=VisualDesign.VolumeTrackHeight;TabStop=false;AccessibleRole=AccessibleRole.ProgressBar;
            SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,!theme.HighContrast);
            SetStyle(ControlStyles.Opaque|ControlStyles.SupportsTransparentBackColor,false);BackColor=theme.HighContrast?SystemColors.Control:theme.Card;
            animation.Tick+=delegate{UpdateAnimation();Invalidate();};
        }
        bool Reduced {get{return PopupPages.Reduced||theme.HighContrast;}}
        internal bool AnimationRunning {get{return animation.Enabled;}}
        internal bool Indeterminate {get{return indeterminate;}set{if(indeterminate==value)return;indeterminate=value;AccessibleDescription=value?"进度未知":this.value+"%";clock.Restart();if(theme.HighContrast)base.Value=value?100:this.value;UpdateAnimation();Invalidate();}}
        internal new int Value {get{return value;}set{this.value=Math.Max(0,Math.Min(100,value));base.Value=indeterminate&&theme.HighContrast?100:this.value;AccessibleDescription=indeterminate?"进度未知":this.value+"%";Invalidate();}}
        void UpdateAnimation(){if(indeterminate&&Visible&&IsHandleCreated&&!Reduced)animation.Start();else animation.Stop();}
        protected override void OnHandleCreated(EventArgs e){base.OnHandleCreated(e);UpdateAnimation();}
        protected override void OnVisibleChanged(EventArgs e){base.OnVisibleChanged(e);UpdateAnimation();}
        protected override void OnParentChanged(EventArgs e){base.OnParentChanged(e);if(!theme.HighContrast)DialogPaint.InheritBackground(this);}
        protected override void OnParentBackColorChanged(EventArgs e){base.OnParentBackColorChanged(e);if(!theme.HighContrast)DialogPaint.InheritBackground(this);}
        protected override void OnPaintBackground(PaintEventArgs e){if(theme.HighContrast)base.OnPaintBackground(e);else DialogPaint.Background(this,e,BackColor);}
        protected override void OnPaint(PaintEventArgs e){
            if(theme.HighContrast){base.OnPaint(e);return;}if(Width<=0||Height<=0)return;UpdateAnimation();
            float scale=DialogDpi.Scale(this);var state=e.Graphics.Save();e.Graphics.ScaleTransform(scale,scale);e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
            float fraction=indeterminate?(Reduced?1:.28f):value/100f;
            float start=indeterminate&&!Reduced?(1-fraction)*(float)((Math.Sin(clock.Elapsed.TotalSeconds*Math.PI)+1)/2):0;
            CompactRenderer.DrawVolumeTrack(e.Graphics,new RectangleF(0,0,Width/scale,Height/scale),theme.Dark,fraction,start);e.Graphics.Restore(state);
        }
        protected override void Dispose(bool disposing){if(disposing)animation.Dispose();base.Dispose(disposing);}
    }

    internal sealed class ThemedAliasDialog:ThemedDialog {
        internal readonly TextBox Input;
        internal ThemedAliasDialog(string title,string value,int maxLength){
            Text=title;ClientSize=new Size(360,136);
            var layout=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Margin=Padding.Empty};layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Input=new TextBox {Name="AliasInput",AccessibleName=title,Text=value,MaxLength=maxLength};
            var input=new ThemedTextBox(Theme,Input) {Dock=DockStyle.Top,Margin=Padding.Empty};
            var card=new ThemedSection(Theme) {Name="AliasCard",Dock=DockStyle.Fill};card.Controls.Add(input);
            var buttons=new FlowLayoutPanel {AutoSize=true,Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,WrapContents=false,Margin=Padding.Empty};
            var save=new ThemedButton(Theme,ThemedButtonKind.Primary) {Text=Localization.T("dialog.save","保存"),DialogResult=DialogResult.OK,AutoSize=true,TabIndex=2};
            var cancel=new ThemedButton(Theme) {Text=Localization.T("dialog.cancel","取消"),DialogResult=DialogResult.Cancel,AutoSize=true,TabIndex=1};
            buttons.Controls.AddRange(new Control[]{save,cancel});layout.Controls.Add(card,0,0);layout.Controls.Add(buttons,0,1);Controls.Add(layout);AcceptButton=save;CancelButton=cancel;ActiveControl=Input;
            ConfigureLayout(layout,buttons,delegate(int width){return card.Padding.Vertical+card.Margin.Vertical+input.Height;});
        }
    }

    internal static class ThemedMessage {
        internal static DialogResult Show(IWin32Window owner,string title,string text,MessageBoxButtons buttons){return Show(owner,title,text,buttons,MessageBoxDefaultButton.Button1);}
        internal static DialogResult Show(IWin32Window owner,string title,string text,MessageBoxButtons buttons,MessageBoxDefaultButton defaultButton){
            using(var dialog=Create(title,text,buttons,defaultButton))return dialog.ShowDialog(owner);
        }
        internal static ThemedDialog Create(string title,string text,MessageBoxButtons buttons,MessageBoxDefaultButton defaultButton=MessageBoxDefaultButton.Button1){
            var dialog=new ThemedDialog {Text=title,ClientSize=new Size(440,210)};
            var layout=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Margin=Padding.Empty};layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var card=new ThemedSection(dialog.Theme) {Name="MessageCard",Dock=DockStyle.Fill};
            var content=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Margin=Padding.Empty};content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            content.RowStyles.Add(new RowStyle(SizeType.AutoSize));content.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            var heading=dialog.Caption(title,false,false,true);content.Controls.Add(heading,0,0);
            var message=new ThemedMessageBody(dialog.Theme,title,text) {Dock=DockStyle.Fill,Margin=new Padding(0,VisualDesign.CardGap,0,0)};
            content.Controls.Add(message,0,1);card.Controls.Add(content);layout.Controls.Add(card,0,0);
            var bar=new FlowLayoutPanel {Dock=DockStyle.Fill,AutoSize=true,WrapContents=false,FlowDirection=FlowDirection.RightToLeft,Margin=Padding.Empty};
            DialogResult[] results;
            switch(buttons){
                case MessageBoxButtons.OK:results=new[]{DialogResult.OK};break;
                case MessageBoxButtons.OKCancel:results=new[]{DialogResult.OK,DialogResult.Cancel};break;
                case MessageBoxButtons.YesNo:results=new[]{DialogResult.Yes,DialogResult.No};break;
                case MessageBoxButtons.YesNoCancel:results=new[]{DialogResult.Yes,DialogResult.No,DialogResult.Cancel};break;
                case MessageBoxButtons.RetryCancel:results=new[]{DialogResult.Retry,DialogResult.Cancel};break;
                case MessageBoxButtons.AbortRetryIgnore:results=new[]{DialogResult.Abort,DialogResult.Retry,DialogResult.Ignore};break;
                default:dialog.Dispose();throw new ArgumentOutOfRangeException("buttons");
            }
            int selected=Math.Min(results.Length-1,(int)defaultButton/256);
            ThemedButton defaultControl=null,cancelControl=null;
            for(int i=results.Length-1;i>=0;i--){
                var result=results[i];string label=result==DialogResult.OK?Localization.T("dialog.ok","确定"):result==DialogResult.Cancel?Localization.T("dialog.cancel","取消"):result==DialogResult.Yes?Localization.T("dialog.yes","是"):result==DialogResult.No?Localization.T("dialog.no","否"):result==DialogResult.Retry?Localization.T("dialog.retry","重试"):result==DialogResult.Abort?Localization.T("dialog.abort","中止"):Localization.T("dialog.ignore","忽略");
                var button=new ThemedButton(dialog.Theme,i==0?ThemedButtonKind.Primary:ThemedButtonKind.Secondary) {Name="Message"+result,Text=label,DialogResult=result,AutoSize=true,TabIndex=i};
                bar.Controls.Add(button);if(i==selected)defaultControl=button;
                if(result==DialogResult.Cancel||buttons==MessageBoxButtons.OK)cancelControl=button;
            }
            // Yes/No and Abort/Retry/Ignore have no cancel result, like MessageBox.
            if(cancelControl==null){dialog.ControlBox=false;dialog.FormClosing+=delegate(object sender,FormClosingEventArgs e){if(e.CloseReason==CloseReason.UserClosing&&dialog.DialogResult==DialogResult.Cancel)e.Cancel=true;};}
            else if(buttons==MessageBoxButtons.OK)dialog.FormClosing+=delegate{if(dialog.DialogResult==DialogResult.Cancel||dialog.DialogResult==DialogResult.None)dialog.DialogResult=DialogResult.OK;};
            layout.Controls.Add(bar,0,1);dialog.Controls.Add(layout);
            Func<int,int> surrounding=delegate(int width){return card.Padding.Vertical+card.Margin.Vertical+heading.GetPreferredSize(new Size(Math.Max(1,width-card.Padding.Horizontal),0)).Height+heading.Margin.Vertical+message.Margin.Vertical;};
            dialog.ConfigureLayout(layout,bar,delegate(int width){return surrounding(width)+Math.Min(3*message.Font.Height,message.GetPreferredSize(new Size(Math.Max(1,width-card.Padding.Horizontal),0)).Height);},delegate(int width){
                float scale=DialogDpi.Scale(dialog);
                int maximum=(int)Math.Round(560*scale)-dialog.Padding.Vertical-bar.GetPreferredSize(new Size(width,0)).Height;
                return Math.Min(maximum,surrounding(width)+message.GetPreferredSize(new Size(Math.Max(1,width-card.Padding.Horizontal),0)).Height);
            });
            dialog.AcceptButton=defaultControl;dialog.CancelButton=cancelControl;dialog.ActiveControl=defaultControl;return dialog;
        }
    }
    internal sealed class ThemedLinkLabel:LinkLabel {
        protected override void OnMouseMove(MouseEventArgs e) {
            base.OnMouseMove(e);
            if(OverrideCursor!=null&&(OverrideCursor==Cursors.Hand||OverrideCursor.Handle==Cursors.Hand.Handle))OverrideCursor=NativeCursors.Hand;
        }
    }
}
