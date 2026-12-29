using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using AtkBattery;
using MyFinder.SharedUi;

namespace AtkBatteryTray {
    internal sealed partial class ControlCenterForm : Form {
        // ==================== PAGE 2: APPEARANCE ====================
        Control BuildAppearancePage() {
            var root = CreatePageRoot(
                Localization.T("appearance.title", "外观"),
                Localization.T("appearance.subtitle", "自定义配色主题、深浅模式、面板布局与字体大小，右侧实时预览"));
            var pref = DeviceSettings.Current;
            string currentStyle = ThemePalette.ActiveStyle();
            bool entitled = SupporterBadgeVerifier.ResolveActive(pref) != null;

            var grid = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, RowCount = 1, AutoSize = true, BackColor = palette.WindowBackground };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(294)));
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var leftCard = CreateCard(new Padding(14, 14, 14, 10));
            leftCard.Dock = DockStyle.Top;
            leftCard.Margin = Sp(0, 0, 14, 0);

            var swatchSection = new Panel { Dock = DockStyle.Top, Height = S(292), BackColor = palette.Card, Padding = Sp(10, 8, 10, 8) };
            var swatchTitle = new Label { Name = "SwatchTitle", Text = Localization.T("appearance.palette", "主题配色"), Font = bodyFont, ForeColor = palette.Foreground, BackColor = palette.Card, AutoSize = true, Dock = DockStyle.Top, Padding = Sp(0, 2, 0, 10) };
            var swatchGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 2, BackColor = palette.Card, Margin = Padding.Empty };
            for (int c = 0; c < 3; c++) swatchGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 3f));
            for (int r = 0; r < 2; r++) swatchGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
            for (int i = 0; i < ThemeTokens6.Keys.Length; i++) {
                string k = ThemeTokens6.Keys[i];
                bool locked = ThemeTokens6.IsDonorOnly(k) && !entitled;
                var card = new ControlCenterSwatchCard(k, ThemePalette.Name(k), locked, palette, dark, uiScale);
                card.Dock = DockStyle.Fill;
                card.UpdateState(palette, dark, currentStyle == k);
                card.Margin = Sp(3, 0, 3, 5);
                card.Chosen += delegate {
                    if (ThemeTokens6.IsDonorOnly(k) && SupporterBadgeVerifier.ResolveActive(DeviceSettings.Current) == null) {
                        ShowNotice(ThemePalette.Name(k) + " · " + Localization.T("appearance.palette.supporter", "Supporters only"));
                        return;
                    }
                    UpdatePreference(delegate(AudioBindings p) { p.ThemeStyle = k; }, false, true);
                };
                swatchGrid.Controls.Add(card, i % 3, i / 3);
            }
            swatchSection.Controls.Add(swatchGrid);
            swatchSection.Controls.Add(swatchTitle);

            int themeIdx = pref.Theme == "light" ? 1 : pref.Theme == "dark" ? 2 : 0;
            var themeRow = CreateSettingRow(
                Localization.T("appearance.theme.title", "明暗模式"),
                Localization.T("appearance.theme.desc", "跟随系统深浅色或手动锁定"),
                CreateSegmentedChoices(new[] {
                    Localization.T("appearance.theme.auto", "跟随系统"),
                    Localization.T("appearance.theme.light", "浅色"),
                    Localization.T("appearance.theme.dark", "深色")
                }, themeIdx, delegate(int idx) {
                    if (!UpdatePreference(delegate(AudioBindings p) { p.Theme = idx == 1 ? "light" : idx == 2 ? "dark" : "auto"; }, false, true)) {
                        RebuildCurrentPage();
                    }
                }, new[] { "theme-auto", "sun", "moon" }), true);

            var preview = new ControlCenterLivePreview(owner, palette, dark, uiScale) { Dock = DockStyle.Top, Height = S(360) };
            appearanceLivePreview = preview;

            int layoutIdx = Array.IndexOf(PanelLayouts.Keys, PanelLayouts.Normalize(pref.PanelLayout));
            if (layoutIdx < 0) layoutIdx = 0;
            var layoutRow = CreateSettingRow(
                Localization.T("appearance.layout.title", "主面板布局"),
                Localization.T("appearance.layout.desc", "环形、电量条或网格三种样式"),
                CreateSegmentedChoices(PanelLayouts.Names, layoutIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.PanelLayout = PanelLayouts.Keys[idx]; }, delegate { preview.Invalidate(); });
                }), true);

            string curVisualMode = AudioBindings.NormalizePopupDeviceVisualMode(pref.PopupDeviceVisualMode);
            int visualModeIdx = curVisualMode == "icon" ? 0 : (curVisualMode == "photo_everywhere" ? 2 : 1);
            var visualModeSeg = CreateSegmentedChoices(new[] { "简笔图标", "弹窗显示真机图", "全部显示真机图" }, visualModeIdx, delegate(int idx) {
                string nextMode = idx == 0 ? "icon" : (idx == 2 ? "photo_everywhere" : "photo");
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.PopupDeviceVisualMode = nextMode; }, delegate { preview.Invalidate(); });
            });
            visualModeSeg.Name = "PopupDeviceVisualModeSegments";
            var visualModeRow = CreateSettingRow(
                Localization.T("appearance.popup_device_visual.title", "弹出卡片与浮层设备图标"),
                Localization.T("appearance.popup_device_visual.desc", "已配置真机图时，可自由选择托盘弹出卡片与任务栏显示简笔图标还是真机缩略图（控制中心设备墙与左侧列表始终显示真机图）"),
                visualModeSeg, true);
            visualModeRow.Name = "PopupDeviceVisualModeRow";

            int fontIdx = pref.FontSize == "large" ? 1 : 0;
            var fontRow = CreateSettingRow(
                Localization.T("appearance.font.title", "字体大小"),
                Localization.T("appearance.font.desc", "同步缩放托盘弹出面板与控制中心文字"),
                CreateSegmentedChoices(new[] {
                    Localization.T("appearance.font.normal", "标准"),
                    Localization.T("appearance.font.large", "偏大")
                }, fontIdx, delegate(int idx) {
                    if (!UpdatePreference(delegate(AudioBindings p) { p.FontSize = idx == 1 ? "large" : "normal"; }, false, true)) {
                        RebuildCurrentPage();
                    }
                }), true);

            var motionToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "ReducedMotionToggle", Checked = pref.ReducedMotion || AudioBindings.NormalizeVisualTactileMode(pref.VisualTactileMode) == VisualTactilePolicy.ModeMinimal };
            motionToggle.Toggled += delegate {
                bool nextReduced = motionToggle.Checked;
                if (nextReduced) VisualTactilePolicy.SetTrialVivid(false);
                UpdatePreferenceInPlace(delegate(AudioBindings p) {
                    p.ReducedMotion = nextReduced;
                    if (!nextReduced && AudioBindings.NormalizeVisualTactileMode(p.VisualTactileMode) == VisualTactilePolicy.ModeMinimal) {
                        p.VisualTactileMode = VisualTactilePolicy.ModeStandard;
                    }
                });
            };
            var motionRow = CreateSettingRow(
                Localization.T("appearance.reduced_motion.title", "减弱动画效果"),
                Localization.T("appearance.reduced_motion.desc", "减少面板展开、切换与进度条过渡动画"),
                motionToggle, true);

            // Docking requires reverse insertion order. Keyboard focus should start at the top.
            swatchSection.TabIndex = 0;
            themeRow.TabIndex = 1;
            layoutRow.TabIndex = 2;
            visualModeRow.TabIndex = 3;
            fontRow.TabIndex = 4;
            motionRow.TabIndex = 5;
            leftCard.Controls.Add(motionRow);
            leftCard.Controls.Add(fontRow);
            leftCard.Controls.Add(visualModeRow);
            leftCard.Controls.Add(layoutRow);
            leftCard.Controls.Add(themeRow);
            leftCard.Controls.Add(swatchSection);

            var rightWrap = new Panel { Dock = DockStyle.Top, AutoSize = true, BackColor = palette.WindowBackground };
            var previewLbl = new Label { Text = Localization.T("appearance.preview", "实时预览（当前主面板）"), Font = subFont, ForeColor = secondary, BackColor = palette.WindowBackground, AutoSize = true, Dock = DockStyle.Top, Padding = Sp(4, 0, 0, 8) };
            rightWrap.Controls.Add(preview);
            rightWrap.Controls.Add(previewLbl);

            grid.Controls.Add(leftCard, 0, 0);
            grid.Controls.Add(rightWrap, 1, 0);
            // Keep all six swatches reachable alongside the compact navigation rail.
            // Height and cell changes below raise SizeChanged synchronously, so coalesce every
            // re-entrant notification into one idempotent pass that stops as soon as the geometry
            // is stable. This keeps a resize from bouncing between two layouts (flicker) or
            // recursing without bound while the page is being built. Each round re-reads
            // grid.ClientSize.Width after ResumeLayout so a scrollbar appearing or disappearing,
            // which only changes the client width once layout runs, gets its own bounded round.
            bool syncingSwatchLayout = false;
            Action syncSwatchLayout = null;
            syncSwatchLayout = delegate {
                if (syncingSwatchLayout || grid.IsDisposed || grid.Disposing || swatchSection.IsDisposed || swatchTitle.IsDisposed || leftCard.IsDisposed || rightWrap.IsDisposed) return;
                syncingSwatchLayout = true;
                bool layoutChanged = false;
                try {
                    for (int round = 0; round < 4; round++) {
                        int width = grid.ClientSize.Width;
                        bool roundChanged = false;
                        grid.SuspendLayout();
                        try {
                            bool stack = width < S(736);
                            // Size the section before docking its grid. Changing a parent's height from
                            // a docked child's SizeChanged leaves that child at the previous height.
                            int contentWidth = width - (stack ? 0 : S(294) + S(14))
                                - leftCard.Padding.Horizontal - swatchSection.Padding.Horizontal;
                            // Allow 6px between cards, 10px around the image and 5px below each row.
                            int imageWidth = Math.Max(0, contentWidth / 3 - S(16));
                            int rowHeight = (int)Math.Ceiling(imageWidth / ControlCenterSwatchCard.PreviewAspect) + S(35);
                            int height = Math.Max(S(292), Math.Min(S(420), swatchSection.Padding.Vertical + swatchTitle.PreferredHeight + 2 * rowHeight));
                            if (swatchSection.Height != height) {
                                swatchSection.Height = height;
                                roundChanged = true;
                            }
                            if (stack != (grid.RowCount == 2)) {
                                if (stack && grid.RowStyles.Count < 2) grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                                grid.ColumnStyles[1].Width = stack ? 0 : S(294);
                                grid.RowCount = stack ? 2 : 1;
                                grid.SetCellPosition(rightWrap, stack ? new TableLayoutPanelCellPosition(0, 1) : new TableLayoutPanelCellPosition(1, 0));
                                leftCard.Margin = stack ? Sp(0, 0, 0, 14) : Sp(0, 0, 14, 0);
                                roundChanged = true;
                            }
                        } finally { grid.ResumeLayout(true); }
                        layoutChanged = layoutChanged || roundChanged;
                        if (grid.IsDisposed || grid.Disposing) break;
                        if (!roundChanged && grid.ClientSize.Width == width) break;
                    }
                } finally { syncingSwatchLayout = false; }
                if (layoutChanged && !grid.IsDisposed && !grid.Disposing) {
                    // grid.Invalidate(true) is the single repaint call: it invalidates the whole
                    // grid and every child recursively (swatchSection, its swatch grid and cards,
                    // and the setting rows that shift), which a swatchSection-only call would miss.
                    grid.Invalidate(true);
                }
            };
            grid.SizeChanged += delegate { syncSwatchLayout(); };
            root.Controls.Add(grid);
            root.Controls.SetChildIndex(grid, 0);
            syncSwatchLayout();
            return root;
        }

        // ==================== PAGE 3: PLACEMENT ====================
        // taskbarOnly renders the standalone "Taskbar" page: the same rows and settings keys as the taskbar
        // tab of this page, without the placement chooser.
        Control BuildPlacementPage(bool taskbarOnly = false) {
            int placementCard = taskbarOnly ? 2 : selectedPlacementCard;
            var pluginsJumpBtn = CreateActionButton(Localization.T("placement.plugins_btn", "常驻桌面插件"), delegate {
                SelectPage(ControlCenterPage.DesktopPlugins);
            });
            pluginsJumpBtn.Name = "PlacementOpenDesktopPluginsButton";
            Control root;
            if (taskbarOnly) {
                pluginsJumpBtn.Dispose();
                var openPanelBtn = CreateActionButton(Localization.T("taskbar.page.open_panel", "打开设备电量面板"), delegate {
                    owner.ShowDetailsFromOverlay();
                });
                openPanelBtn.Name = "TaskbarOpenDevicePanelButton";
                root = CreatePageRoot(
                    Localization.T("taskbar.page.title", "任务栏"),
                    Localization.T("taskbar.page.subtitle", "任务栏电量的样式、位置与显示内容；右键菜单里收起的选项都在这里"),
                    openPanelBtn);
            } else {
                root = CreatePageRoot(
                    Localization.T("placement.title", "显示位置"),
                    Localization.T("placement.subtitle", "选择在系统托盘、桌面悬浮胶囊或任务栏旁查看外设电量"),
                    pluginsJumpBtn);
            }
            var pref = DeviceSettings.Current;

            var cardsGrid = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 3, RowCount = 1, Height = S(128), BackColor = palette.WindowBackground, Margin = Sp(0, 0, 0, 14) };
            cardsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            cardsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            cardsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));

            bool trayHidden = pref.HideTrayIcon;
            bool trayFallbackVisible = trayHidden && TrayVisibilityPolicy.ShouldShowTrayIcon(pref, owner.TaskbarOverlayStatusCode);
            string trayTag = !trayHidden ? Localization.T("placement.tag.enabled", "已启用") : (trayFallbackVisible ? Localization.T("placement.tag.temp_restored", "临时恢复") : Localization.T("placement.tag.hidden", "已隐藏"));
            var trayTone = !trayHidden ? ControlCenterBadgeTone.Positive : (trayFallbackVisible ? ControlCenterBadgeTone.Accent : ControlCenterBadgeTone.Muted);
            cardsGrid.Controls.Add(CreatePlacementOptionCard(0, Localization.T("placement.card.tray.title", "托盘图标"), Localization.T("placement.card.tray.desc", "通知区显示电量，点击打开主面板"), trayTag, trayTone), 0, 0);
            bool dwOn = pref.DesktopWidget != null && pref.DesktopWidget.Enabled;
            cardsGrid.Controls.Add(CreatePlacementOptionCard(1, Localization.T("placement.card.widget.title", "桌面小组件"), Localization.T("placement.card.widget.desc", "悬浮电量胶囊，支持贴边与防打扰"), dwOn ? Localization.T("placement.tag.enabled", "已启用") : Localization.T("placement.tag.disabled", "未启用"), dwOn ? ControlCenterBadgeTone.Positive : ControlCenterBadgeTone.Muted), 1, 0);
            bool tbOn = pref.TaskbarOverlay != null && pref.TaskbarOverlay.Enabled;
            cardsGrid.Controls.Add(CreatePlacementOptionCard(2, Localization.T("placement.card.taskbar.title", "任务栏电量"), Localization.T("placement.card.taskbar.desc", "任务栏旁直接显示（顶/底/侧边）"), tbOn ? Localization.T("placement.tag.exp_enabled", "已启用") : Localization.T("placement.tag.exp_disabled", "未启用"), tbOn ? ControlCenterBadgeTone.Positive : ControlCenterBadgeTone.Muted), 2, 0);

            var detailCard = CreateCard(new Padding(16, 14, 16, 16));
            detailCard.Dock = DockStyle.Top;

            if (selectedPlacementPreset < 0) selectedPlacementPreset = dark ? 0 : 1;

            var preview = new ControlCenterPlacementPreview(palette, dark, uiScale) { Name = "PlacementLivePreview", Dock = DockStyle.Top, Height = S(152), Margin = Sp(8, 2, 8, 6) };
            preview.SetBackdropPreset(selectedPlacementPreset);
            preview.UpdateLiveState(palette, dark, placementCard, pref);

            Action refreshPreview = delegate {
                if (!preview.IsDisposed) preview.UpdateLiveState(palette, dark, placementCard, DeviceSettings.Current);
            };

            string[] previewBgLabels = {
                Localization.T("placement.preview.bg.dark", "深色"),
                Localization.T("placement.preview.bg.light", "浅色"),
                Localization.T("placement.preview.bg.accent", "彩色主题栏"),
                Localization.T("placement.preview.bg.pattern", "透明花纹")
            };
            var bgSeg = CreateSegmentedChoices(previewBgLabels, selectedPlacementPreset, delegate(int idx) {
                selectedPlacementPreset = idx;
                preview.SetBackdropPreset(idx);
            });
            bgSeg.Name = "PlacementPreviewBackdropSegments";
            bgSeg.Location = new Point(S(2), S(3));

            Control playAnimBtn = null;
            if (placementCard == 1 || placementCard == 2) {
                var btn = CreateActionButton(Localization.T("placement.preview_anim_btn", "▶ 试看动效"), delegate {
                    string cap = preview.TriggerNextPreviewAnimation();
                    if (!String.IsNullOrEmpty(cap)) ShowNotice(cap);
                });
                btn.Name = "PlacementPreviewPlayAnimButton";
                btn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                playAnimBtn = btn;
            }
            int initialBarH = Math.Max(S(40), Math.Max(bgSeg.Height, playAnimBtn != null ? playAnimBtn.Height : S(ControlCenterTokens.ButtonHeight)) + S(8));
            var previewBar = new BufferedPanel { Name = "PlacementPreviewToolbar", Dock = DockStyle.Top, Height = initialBarH, BackColor = palette.Card, Padding = Sp(2, 4, 2, 4) };
            previewBar.Controls.Add(bgSeg);
            if (playAnimBtn != null) previewBar.Controls.Add(playAnimBtn);
            Action layoutPreviewBar = delegate {
                int minBarH = Math.Max(S(40), Math.Max(bgSeg.Height, playAnimBtn != null ? playAnimBtn.Height : S(ControlCenterTokens.ButtonHeight)) + S(8));
                if (previewBar.Height != minBarH) previewBar.Height = minBarH;
                int cw = previewBar.ClientSize.Width;
                if (cw <= 0) return;
                bgSeg.Location = new Point(S(2), Math.Max(0, (previewBar.Height - bgSeg.Height) / 2));
                if (playAnimBtn != null) {
                    int rx = Math.Max(bgSeg.Right + S(8), cw - playAnimBtn.Width - S(2));
                    playAnimBtn.Location = new Point(rx, Math.Max(0, (previewBar.Height - playAnimBtn.Height) / 2));
                }
                previewBar.Invalidate(true);
            };
            previewBar.Resize += delegate { layoutPreviewBar(); };
            layoutPreviewBar();

            string[] surfaceKeys = { "auto_blend", "transparent", "card" };
            string[] surfaceLabels = {
                Localization.T("placement.surface.auto_blend", "自动融合"),
                Localization.T("placement.surface.transparent", "全透明"),
                Localization.T("placement.surface.card", "纯平卡片")
            };
            string[] semanticKeys = { "neutral", "tricolor", "mono" };
            string[] semanticLabels = {
                Localization.T("placement.semantic.neutral", "中性静谧"),
                Localization.T("placement.semantic.tricolor", "经典三色"),
                Localization.T("placement.semantic.mono", "极简单色")
            };
            string[] tbStyleKeys = { "native", "matrix", "ring" };
            string[] tbStyleLabels = {
                Localization.T("placement.tb_style.native", "极简细条"),
                Localization.T("placement.tb_style.matrix", "精密刻度"),
                Localization.T("placement.tb_style.ring", "极简微环")
            };

            var rows = new List<Control>();
            if (placementCard == 0) {
                rows.Add(CreateShowTrayIconRow(trayFallbackVisible, "PlacementShowTrayToggle"));

                int iconStyleIdx = Math.Max(0, Array.IndexOf(TrayConfiguration.TrayIconStyleKeys, TrayConfiguration.NormalizeTrayIconStyle(pref.TrayIconStyle)));
                rows.Add(CreateSettingRow(Localization.T("placement.tray.style.title", "托盘图标样式"), "选择圆形数字、圆角白字、纯数字、设备+数字或设备图标（系统托盘固定为 16px，如需更大号显示可改用「任务栏电量」）", CreateSegmentedChoices(TrayConfiguration.TrayIconStyleNames, iconStyleIdx, delegate(int idx) {
                    string nextStyle = TrayConfiguration.TrayIconStyleKeys[idx];
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TrayIconStyle = nextStyle; }, delegate {
                        preview.UpdateLiveState(palette, dark, placementCard, DeviceSettings.Current, nextStyle);
                    });
                }), true));
                string[] ruleKeys = { "active", "lowest", "auto", "mouse", "headset", "keyboard" };
                string[] ruleLabels = { "当前使用", "最低电量", "自动", "鼠标优先", "耳机优先", "键盘优先" };
                int ruleIdx = Array.IndexOf(ruleKeys, pref.TraySource);
                rows.Add(CreateSettingRow(Localization.T("placement.tray.rule.title", "主托盘显示规则"), String.IsNullOrEmpty(pref.TrayDeviceId) ? "当未固定单台设备时生效" : "当前已固定单台设备，点击任意规则可解除固定", CreateSegmentedChoices(ruleLabels, String.IsNullOrEmpty(pref.TrayDeviceId) ? ruleIdx : -1, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TraySource = ruleKeys[idx]; p.TrayDeviceId = null; }, refreshPreview);
                }), true));
                if (pref.TrayGroups != null && pref.TrayGroups.Count > 0) {
                    foreach (var grp in pref.TrayGroups) {
                        if (grp == null) continue;
                        string groupId = grp.Id;
                        string normalizedGroupStyle = TrayConfiguration.NormalizeGroupTrayIconStyle(grp.IconStyle);
                        int grpStyleIdx = Math.Max(0, Array.IndexOf(TrayConfiguration.GroupTrayIconStyleKeys, normalizedGroupStyle ?? ""));
                        string grpSub = "此托盘分组的独立图标样式，设为「跟随全局」则与上方默认样式保持一致";
                        rows.Add(CreateSettingRow("分组样式 · " + grp.Name, grpSub, CreateSegmentedChoices(TrayConfiguration.GroupTrayIconStyleNames, grpStyleIdx, delegate(int idx) {
                            string nextGroupKey = TrayConfiguration.GroupTrayIconStyleKeys[idx];
                            UpdatePreferenceInPlace(delegate(AudioBindings p) {
                                var target = TrayConfiguration.Find(p, groupId);
                                if (target != null) target.IconStyle = TrayConfiguration.NormalizeGroupTrayIconStyle(nextGroupKey);
                            }, delegate {
                                string previewStyle = String.IsNullOrEmpty(nextGroupKey) ? DeviceSettings.Current.TrayIconStyle : nextGroupKey;
                                preview.UpdateLiveState(palette, dark, placementCard, DeviceSettings.Current, previewStyle);
                            });
                        }), true));
                    }
                }
            } else if (placementCard == 1) {
                var w = pref.DesktopWidget ?? new DesktopWidgetSettings();
                var enableToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "PlacementWidgetEnableToggle", Checked = w.Enabled };
                enableToggle.Toggled += delegate {
                    bool nextEnabled = enableToggle.Checked;
                    bool wasHidden = DeviceSettings.Current.HideTrayIcon;
                    if (UpdatePreference(delegate(AudioBindings p) { p.DesktopWidget.Enabled = nextEnabled; })) {
                        if (wasHidden && !DeviceSettings.Current.HideTrayIcon) ShowNotice("已自动恢复托盘图标，确保可随时打开控制中心");
                    } else {
                        RebuildCurrentPage();
                    }
                };
                rows.Add(CreateSettingRow(Localization.T("placement.widget.enable.title", "启用桌面小组件"), "在桌面显示独立悬浮电量胶囊，左键按住可自由拖动，单击展开、右键可调样式与重置位置", enableToggle, true));

                int styleIdx = Array.IndexOf(DesktopWidgetGeometry.StyleKeys, DesktopWidgetGeometry.NormalizeStyle(w.Style));
                rows.Add(CreateSettingRow(Localization.T("placement.widget.style.title", "收起形态"), "平时停靠在桌面上的紧凑外观，上方实时预览", CreateSegmentedChoices(DesktopWidgetGeometry.StyleNames, styleIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.Style = DesktopWidgetGeometry.StyleKeys[idx]; }, refreshPreview);
                }), true));

                string dwSurface = BackdropColorSampler.NormalizeSurfaceMode(w.SurfaceMode);
                int dwSurfaceIdx = Math.Max(0, Array.IndexOf(surfaceKeys, dwSurface));
                var dwSurfaceSeg = CreateSegmentedChoices(surfaceLabels, dwSurfaceIdx, delegate(int idx) {
                    string nextSurface = surfaceKeys[idx];
                    if (!UpdatePreference(delegate(AudioBindings p) {
                        p.DesktopWidget.SurfaceMode = nextSurface;
                        if (nextSurface != "transparent" && p.DesktopWidget.BackgroundOpacityPercent <= 0) {
                            p.DesktopWidget.BackgroundOpacityPercent = 100;
                        }
                    })) {
                        RebuildCurrentPage();
                    }
                });
                dwSurfaceSeg.Name = "WidgetSurfaceModeSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.widget.surface.title", "外观融合模式"), "自动融合根据背后壁纸明暗自适应文字与轻柔底板，花纹壁纸下自动加保护幕", dwSurfaceSeg, true));

                var dwShellToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "WidgetStudioShellToggle", Checked = w.UseStudioShell };
                dwShellToggle.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.UseStudioShell = dwShellToggle.Checked; }, refreshPreview);
                };
                var dwShellRow = CreateSettingRow(Localization.T("placement.studio_shell.title", "实体棚拍表壳"), Localization.T("placement.studio_shell.desc", "支持者及以上档位默认开启，关闭后恢复纯色 / 自动融合样式；切换全透明或自定义配色时自动让位"), dwShellToggle, true);
                dwShellRow.Name = "WidgetStudioShellRow";
                rows.Add(dwShellRow);

                if (dwSurface != "transparent") {
                    int bgOpIdx = DesktopWidgetGeometry.NearestBackgroundOpacityIndex(w.BackgroundOpacityPercent);
                    var bgOpRow = CreateSettingRow(Localization.T("placement.widget.opacity.title", "背景不透明度"), "调节底板透明度；全透明时隐藏卡片并自动加文字反差描边", CreateSegmentedChoices(DesktopWidgetGeometry.BackgroundOpacityNames, bgOpIdx, delegate(int idx) {
                        int nextPct = DesktopWidgetGeometry.BackgroundOpacitySteps[idx];
                        if (!UpdatePreference(delegate(AudioBindings p) {
                            p.DesktopWidget.BackgroundOpacityPercent = nextPct;
                            if (nextPct <= 0) {
                                p.DesktopWidget.SurfaceMode = "transparent";
                            } else if (BackdropColorSampler.NormalizeSurfaceMode(p.DesktopWidget.SurfaceMode) == "transparent") {
                                p.DesktopWidget.SurfaceMode = "card";
                            }
                        })) {
                            RebuildCurrentPage();
                        }
                    }), true);
                    bgOpRow.Name = "WidgetBackgroundOpacityRow";
                    rows.Add(bgOpRow);
                }

                if (dwSurface == "transparent" || w.BackgroundOpacityPercent <= 50) {
                    int toneIdx = Math.Max(0, Array.IndexOf(DesktopWidgetGeometry.TextToneKeys, DesktopWidgetGeometry.NormalizeTextTone(w.TransparentTextTone)));
                    var toneRow = CreateSettingRow(Localization.T("placement.widget.text_tone.title", "透明文字反差"), "低底板透明度下默认自动探测壁纸明暗，也可手动指定浅色或深色文字", CreateSegmentedChoices(DesktopWidgetGeometry.TextToneNames, toneIdx, delegate(int idx) {
                        UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.TransparentTextTone = DesktopWidgetGeometry.TextToneKeys[idx]; }, refreshPreview);
                    }), true);
                    toneRow.Name = "WidgetTextToneRow";
                    rows.Add(toneRow);
                }

                var dwColorCtrl = CreateCustomColorControl(
                    w.CustomBackgroundColor,
                    w.CustomTextColor,
                    dark ? Color.FromArgb(27, 29, 34) : Color.FromArgb(255, 255, 255),
                    dark ? Color.FromArgb(248, 250, 252) : Color.FromArgb(20, 24, 32),
                    delegate(string hex, Action onSaved) {
                        UpdatePreferenceInPlace(delegate(AudioBindings p) {
                            p.DesktopWidget.CustomBackgroundColor = hex;
                            if (!String.IsNullOrEmpty(hex) && p.DesktopWidget.BackgroundOpacityPercent <= 0) {
                                p.DesktopWidget.BackgroundOpacityPercent = 100;
                            }
                        }, delegate {
                            if (onSaved != null) onSaved();
                            refreshPreview();
                        });
                    },
                    delegate(string hex, Action onSaved) {
                        UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.CustomTextColor = hex; }, delegate {
                            if (onSaved != null) onSaved();
                            refreshPreview();
                        });
                    },
                    delegate(Action onSaved) {
                        UpdatePreferenceInPlace(delegate(AudioBindings p) {
                            p.DesktopWidget.CustomBackgroundColor = null;
                            p.DesktopWidget.CustomTextColor = null;
                        }, delegate {
                            if (onSaved != null) onSaved();
                            refreshPreview();
                        });
                    },
                    "WidgetCustom",
                    dwSurface == "transparent");
                var dwColorRow = CreateSettingRow(Localization.T("placement.widget.colors.title", "自定义配色（背景 / 文字）"), "可选自定义底板与文字颜色（#RRGGBB）；全透明模式下仅文字色生效，系统高对比度下自动遵循系统配色", dwColorCtrl, true);
                dwColorRow.Name = "WidgetCustomColorsRow";
                rows.Add(dwColorRow);

                int dwSemIdx = Math.Max(0, Array.IndexOf(semanticKeys, MicroAnimationEngine.NormalizeSemanticMode(pref.BatterySemanticColorMode)));
                var dwSemSeg = CreateSegmentedChoices(semanticLabels, dwSemIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.BatterySemanticColorMode = semanticKeys[idx]; }, refreshPreview);
                });
                dwSemSeg.Name = "WidgetSemanticColorSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.widget.semantic.title", "电量语义色"), Localization.T("placement.semantic.desc", "中性静谧仅在充电与低电时着色；经典三色按绿/黄/红区分；极简单色全黑白灰"), dwSemSeg, true));

                var dwMicroToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "WidgetMicroAnimToggle", Checked = pref.EnableMicroAnimations };
                dwMicroToggle.Toggled += delegate {
                    bool nextOn = dwMicroToggle.Checked;
                    UpdatePreferenceInPlace(delegate(AudioBindings p) {
                        p.EnableMicroAnimations = nextOn;
                    }, delegate {
                        refreshPreview();
                        var cur = DeviceSettings.Current;
                        if (nextOn && (cur.ReducedMotion || AudioBindings.NormalizeVisualTactileMode(cur.VisualTactileMode) == VisualTactilePolicy.ModeMinimal)) {
                            ShowNotice(Localization.T("placement.micro_anim.pending_reduced", "已开启微动画；当前处于「减弱动画 / 极简省电」模式，退出后自动生效"));
                        }
                    });
                };
                rows.Add(CreateSettingRow(Localization.T("placement.widget.micro_anim.title", "趣味状态微动画"), Localization.T("placement.widget.micro_anim.desc", "插入充电、外设连断与新设备首次适配时展示克制的纯平微动效（静置 0% CPU）"), dwMicroToggle, true));

                var clickThroughToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "WidgetClickThroughToggle", Checked = w.ClickThrough };
                clickThroughToggle.Toggled += delegate {
                    bool nextClickThrough = clickThroughToggle.Checked;
                    bool wasHidden = DeviceSettings.Current.HideTrayIcon;
                    if (UpdatePreference(delegate(AudioBindings p) { p.DesktopWidget.ClickThrough = nextClickThrough; })) {
                        if (nextClickThrough && wasHidden && !DeviceSettings.Current.HideTrayIcon) {
                            ShowNotice("已开启鼠标穿透并自动恢复托盘图标，确保可随时解锁");
                        } else if (nextClickThrough) {
                            ShowNotice("已开启鼠标穿透 · 按住 Ctrl+Alt 悬停小组件可临时拖动或右键解锁");
                        }
                    } else {
                        RebuildCurrentPage();
                    }
                };
                var ctRow = CreateSettingRow(Localization.T("placement.widget.click_through.title", "锁定位置（鼠标穿透）"), "点击直接穿透不挡桌面操作；按住 Ctrl+Alt 悬停可临时拖动，或在托盘右键/此处关闭", clickThroughToggle, true);
                ctRow.Name = "WidgetClickThroughRow";
                rows.Add(ctRow);

                int edgeIdx = Array.IndexOf(DesktopWidgetGeometry.EdgeKeys, DesktopWidgetGeometry.NormalizeEdge(w.DockEdge));
                rows.Add(CreateSettingRow(Localization.T("placement.widget.dock_edge.title", "贴边停靠"), "拖近或推到屏幕四边会自动吸附并记住所在显示器", CreateSegmentedChoices(DesktopWidgetGeometry.EdgeNames, edgeIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.DockEdge = DesktopWidgetGeometry.EdgeKeys[idx]; }, refreshPreview);
                }), true));

                var autoHideToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = w.AutoHideOnEdge };
                autoHideToggle.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.AutoHideOnEdge = autoHideToggle.Checked; }, refreshPreview);
                };
                rows.Add(CreateSettingRow(Localization.T("placement.widget.auto_hide.title", "贴边自动隐藏"), "缩为全壁纸高反差边缘样式，鼠标移近弹性滑出", autoHideToggle, true));

                int hiddenStyleIdx = Array.IndexOf(DesktopWidgetGeometry.HiddenStyleKeys, DesktopWidgetGeometry.NormalizeHiddenStyle(w.HiddenStyle));
                rows.Add(CreateSettingRow(Localization.T("placement.widget.hidden_style.title", "贴边隐藏样式"), "贴边缩起后的现代琉璃外观：琉璃丝带、凹角灵动耳翼或微光露珠", CreateSegmentedChoices(DesktopWidgetGeometry.HiddenStyleNames, hiddenStyleIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.HiddenStyle = DesktopWidgetGeometry.HiddenStyleKeys[idx]; }, refreshPreview);
                }), true));

                var topToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = w.TopMost };
                topToggle.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.TopMost = topToggle.Checked; });
                };
                rows.Add(CreateSettingRow(Localization.T("placement.widget.topmost.title", "总在最前"), "关闭后小组件像普通窗口一样可被其他应用遮挡", topToggle, true));

                string[] fsKeys = { "hide", "edge", "ignore" };
                string[] fsLabels = { "全屏隐藏", "缩为指示条", "不处理" };
                int fsIdx = Array.IndexOf(fsKeys, DesktopDisplayWatch.NormalizePolicy(w.FullscreenPolicy));
                rows.Add(CreateSettingRow(Localization.T("placement.widget.fullscreen.title", "全屏游戏 / 视频防打扰"), "不确定全屏信号时不会永久消失，仅缩为指示条", CreateSegmentedChoices(fsLabels, fsIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.FullscreenPolicy = fsKeys[idx]; });
                }), true));

                var maxToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = w.CompactOnMaximized };
                maxToggle.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.CompactOnMaximized = maxToggle.Checked; });
                };
                rows.Add(CreateSettingRow(Localization.T("placement.widget.maximized.title", "窗口最大化时缩为指示条"), "当前屏幕有窗口最大化时自动收窄，减少遮挡", maxToggle, true));

                int[] maxOpts = { 1, 2, 3, 4, 5, 6 };
                int maxIdx = Array.IndexOf(maxOpts, w.MaxDevices);
                if (maxIdx < 0) maxIdx = 2;
                var dwMaxSeg = CreateSegmentedChoices(new[] { "1", "2", "3", "4", "5", "6" }, maxIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.MaxDevices = maxOpts[idx]; }, refreshPreview);
                });
                dwMaxSeg.Name = "DesktopWidgetMaxDevicesSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.widget.max_devices.title", "收起时最多显示设备数"), "默认 3 台，可按外设数量调整至 1–6 台", dwMaxSeg, true));
            } else {
                var tb = pref.TaskbarOverlay ?? new TaskbarOverlaySettings();
                var tbEnable = new ControlCenterToggle(palette, dark, uiScale) { Name = "PlacementTaskbarEnableToggle", Checked = tb.Enabled };
                tbEnable.Toggled += delegate {
                    bool nextEnabled = tbEnable.Checked;
                    bool wasHidden = DeviceSettings.Current.HideTrayIcon;
                    if (UpdatePreference(delegate(AudioBindings p) { p.TaskbarOverlay.Enabled = nextEnabled; })) {
                        if (wasHidden && !DeviceSettings.Current.HideTrayIcon) ShowNotice("已自动恢复托盘图标，确保可随时打开控制中心");
                    } else {
                        RebuildCurrentPage();
                    }
                };
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.enable.title", "启用任务栏电量"), Localization.T("placement.taskbar.enable.desc", "采用独立无焦点贴合层，绝不注入 Explorer；不支持环境自动降级隐藏"), tbEnable, true));

                string tbSurface = BackdropColorSampler.NormalizeSurfaceMode(tb.SurfaceMode);
                int tbSurfaceIdx = Math.Max(0, Array.IndexOf(surfaceKeys, tbSurface));
                var tbSurfaceSeg = CreateSegmentedChoices(surfaceLabels, tbSurfaceIdx, delegate(int idx) {
                    string nextSurface = surfaceKeys[idx];
                    if (!UpdatePreference(delegate(AudioBindings p) {
                        p.TaskbarOverlay.SurfaceMode = nextSurface;
                        if (nextSurface != "transparent" && p.TaskbarOverlay.OpacityPercent <= 0) {
                            p.TaskbarOverlay.OpacityPercent = 100;
                        }
                    })) {
                        RebuildCurrentPage();
                    }
                });
                tbSurfaceSeg.Name = "TaskbarSurfaceModeSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.widget.surface.title", "外观融合模式"), Localization.T("placement.taskbar.surface.desc", "自动融合实时贴合任务栏主题色与明暗，全透明隐藏底板，纯平卡片可自定义不透明度"), tbSurfaceSeg, true));

                var tbShellToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "TaskbarStudioShellToggle", Checked = tb.UseStudioShell };
                tbShellToggle.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.UseStudioShell = tbShellToggle.Checked; }, refreshPreview);
                };
                var tbShellRow = CreateSettingRow(Localization.T("placement.studio_shell.title", "实体棚拍表壳"), Localization.T("placement.studio_shell.desc", "支持者及以上档位默认开启，关闭后恢复纯色 / 自动融合样式；切换全透明或自定义配色时自动让位"), tbShellToggle, true);
                tbShellRow.Name = "TaskbarStudioShellRow";
                rows.Add(tbShellRow);

                if (tbSurface == "card") {
                    int tbOpIdx = DesktopWidgetGeometry.NearestBackgroundOpacityIndex(tb.OpacityPercent);
                    string[] tbOpacityLabels = {
                        Localization.T("placement.opacity.transparent", "全透明"),
                        "25%", "50%", "75%",
                        Localization.T("placement.opacity.opaque", "不透明")
                    };
                    var tbOpSeg = CreateSegmentedChoices(tbOpacityLabels, tbOpIdx, delegate(int idx) {
                        int nextPct = DesktopWidgetGeometry.BackgroundOpacitySteps[idx];
                        if (nextPct <= 0) {
                            if (!UpdatePreference(delegate(AudioBindings p) {
                                p.TaskbarOverlay.OpacityPercent = 0;
                                p.TaskbarOverlay.SurfaceMode = "transparent";
                            })) {
                                RebuildCurrentPage();
                            }
                        } else {
                            UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.OpacityPercent = nextPct; }, refreshPreview);
                        }
                    });
                    tbOpSeg.Name = "TaskbarOpacitySegments";
                    rows.Add(CreateSettingRow(Localization.T("placement.taskbar.card_opacity.title", "卡片不透明度"), Localization.T("placement.taskbar.card_opacity.desc", "调节纯平卡片底板的不透明度，上方实时预览"), tbOpSeg, true));
                }

                var tbColorCtrl = CreateCustomColorControl(
                    tb.CustomBackgroundColor,
                    tb.CustomTextColor,
                    dark ? Color.FromArgb(35, 37, 43) : Color.FromArgb(255, 255, 255),
                    dark ? Color.FromArgb(243, 244, 246) : Color.FromArgb(20, 23, 31),
                    delegate(string hex, Action onSaved) {
                        UpdatePreferenceInPlace(delegate(AudioBindings p) {
                            p.TaskbarOverlay.CustomBackgroundColor = hex;
                            if (!String.IsNullOrEmpty(hex) && p.TaskbarOverlay.OpacityPercent <= 0) {
                                p.TaskbarOverlay.OpacityPercent = 100;
                            }
                        }, delegate {
                            if (onSaved != null) onSaved();
                            refreshPreview();
                        });
                    },
                    delegate(string hex, Action onSaved) {
                        UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.CustomTextColor = hex; }, delegate {
                            if (onSaved != null) onSaved();
                            refreshPreview();
                        });
                    },
                    delegate(Action onSaved) {
                        UpdatePreferenceInPlace(delegate(AudioBindings p) {
                            p.TaskbarOverlay.CustomBackgroundColor = null;
                            p.TaskbarOverlay.CustomTextColor = null;
                        }, delegate {
                            if (onSaved != null) onSaved();
                            refreshPreview();
                        });
                    },
                    "TaskbarCustom",
                    tbSurface == "transparent");
                var tbColorRow = CreateSettingRow(Localization.T("placement.widget.colors.title", "自定义配色（背景 / 文字）"), Localization.T("placement.colors.desc", "可选自定义底板与文字颜色（#RRGGBB）；全透明模式下仅文字色生效，系统高对比度下自动遵循系统配色"), tbColorCtrl, true);
                tbColorRow.Name = "TaskbarCustomColorsRow";
                rows.Add(tbColorRow);

                int tbStyleIdx = Math.Max(0, Array.IndexOf(tbStyleKeys, MicroAnimationEngine.NormalizeStyle(pref.TaskbarOverlayStyle)));
                var tbStyleSeg = CreateSegmentedChoices(tbStyleLabels, tbStyleIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlayStyle = tbStyleKeys[idx]; }, refreshPreview);
                });
                tbStyleSeg.Name = "TaskbarStyleSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.geo_style.title", "几何风格"), Localization.T("placement.taskbar.geo_style.desc", "纯平无阴影高精度绘制：极简细条、精密刻度与极简微环"), tbStyleSeg, true));

                int tbSemIdx = Math.Max(0, Array.IndexOf(semanticKeys, MicroAnimationEngine.NormalizeSemanticMode(pref.BatterySemanticColorMode)));
                var tbSemSeg = CreateSegmentedChoices(semanticLabels, tbSemIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.BatterySemanticColorMode = semanticKeys[idx]; }, refreshPreview);
                });
                tbSemSeg.Name = "TaskbarSemanticColorSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.widget.semantic.title", "电量语义色"), Localization.T("placement.semantic.desc", "中性静谧仅在充电与低电时着色；经典三色按绿/黄/红区分；极简单色全黑白灰"), tbSemSeg, true));

                var tbMicroToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "TaskbarMicroAnimToggle", Checked = pref.EnableMicroAnimations };
                tbMicroToggle.Toggled += delegate {
                    bool nextOn = tbMicroToggle.Checked;
                    UpdatePreferenceInPlace(delegate(AudioBindings p) {
                        p.EnableMicroAnimations = nextOn;
                    }, delegate {
                        refreshPreview();
                        var cur = DeviceSettings.Current;
                        if (nextOn && (cur.ReducedMotion || AudioBindings.NormalizeVisualTactileMode(cur.VisualTactileMode) == VisualTactilePolicy.ModeMinimal)) {
                            ShowNotice(Localization.T("placement.micro_anim.pending_reduced", "已开启微动画；当前处于「减弱动画 / 极简省电」模式，退出后自动生效"));
                        }
                    });
                };
                rows.Add(CreateSettingRow(Localization.T("placement.widget.micro_anim.title", "趣味状态微动画"), Localization.T("placement.taskbar.micro_anim.desc", "插入充电、外设连断、首次适配与充满时呈现克制的临界阻尼微动效（静置 0% CPU）"), tbMicroToggle, true));

                var tbIconsSeg = CreateSegmentedChoices(new[] {
                    Localization.T("placement.taskbar.display_style.icon_and_pct", "图标 + 数字"),
                    Localization.T("placement.taskbar.display_style.pct_only", "仅数字")
                }, tb.ShowIcons ? 0 : 1, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.ShowIcons = idx == 0; }, refreshPreview);
                });
                tbIconsSeg.Name = "TaskbarShowIconsSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.display_style.title", "显示样式"), Localization.T("placement.taskbar.display_style.desc", "水平任务栏横向排布，左/右侧边任务栏自动切换纵向紧凑排布"), tbIconsSeg, true));

                bool tbPreferPhoto = tb.PreferDevicePhoto.HasValue
                    ? tb.PreferDevicePhoto.Value
                    : String.Equals(AudioBindings.NormalizePopupDeviceVisualMode(pref.PopupDeviceVisualMode), "photo_everywhere", StringComparison.Ordinal);
                var tbPhotoToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "TaskbarPreferDevicePhotoToggle", Checked = tbPreferPhoto };
                tbPhotoToggle.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.PreferDevicePhoto = tbPhotoToggle.Checked; }, refreshPreview);
                };
                rows.Add(CreateSettingRow(
                    Localization.T("placement.taskbar.prefer_photo.title", "优先显示设备真机图"),
                    Localization.T("placement.taskbar.prefer_photo.desc", "任务栏有图标时优先绘制已配置的设备真机缩略图，关闭则始终显示简笔图标（未配图自动回退简笔图标）"),
                    tbPhotoToggle, true));

                string[] tbLayoutKeys = { "standard", "stacked" };
                int tbLayoutIdx = String.Equals(TaskbarOverlaySettings.NormalizeLayoutMode(tb.LayoutMode), "stacked", StringComparison.Ordinal) ? 1 : 0;
                var tbLayoutSeg = CreateSegmentedChoices(new[] {
                    Localization.T("placement.taskbar.layout_density.standard", "标准横排"),
                    Localization.T("placement.taskbar.layout_density.stacked", "上下窄版（省宽）")
                }, tbLayoutIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.LayoutMode = tbLayoutKeys[idx]; }, refreshPreview);
                });
                tbLayoutSeg.Name = "TaskbarLayoutModeSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.layout_density.title", "排版密度"), Localization.T("placement.taskbar.layout_density.desc", "上下窄版将图标置于百分比上方，横向宽度约减半，适合应用图标较多的任务栏"), tbLayoutSeg, true));

                var tbCrowdToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "TaskbarCrowdFallbackToggle", Checked = tb.AutoCrowdFallback };
                tbCrowdToggle.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.AutoCrowdFallback = tbCrowdToggle.Checked; }, refreshPreview);
                };
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.crowd_fallback.title", "拥挤自动分级退避"), Localization.T("placement.taskbar.crowd_fallback.desc", "任务栏空间紧张时自动从常规 → 上下窄版 → 极简微环 → 隐藏并回落托盘图标，空出后自动恢复"), tbCrowdToggle, true));

                string[] tbBudKeys = { "inline", "stacked", "lowest" };
                string curBudMode = TaskbarOverlaySettings.NormalizeEarbudsDisplayMode(tb.EarbudsDisplayMode);
                int tbBudIdx = Math.Max(0, Array.IndexOf(tbBudKeys, curBudMode));
                var tbBudSeg = CreateSegmentedChoices(new[] {
                    Localization.T("placement.taskbar.earbuds_mode.inline", "单行 L/R"),
                    Localization.T("placement.taskbar.earbuds_mode.stacked", "上下两行"),
                    Localization.T("placement.taskbar.earbuds_mode.lowest", "仅显较低值")
                }, tbBudIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.EarbudsDisplayMode = tbBudKeys[idx]; }, refreshPreview);
                });
                tbBudSeg.Name = "TaskbarEarbudsModeSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.earbuds_mode.title", "真无线双耳排版"), Localization.T("placement.taskbar.earbuds_mode.desc", "AirPods / TWS 双耳在任务栏的显示方式；入盒或离线单耳自动置灰"), tbBudSeg, true));

                string[] tbScaleKeys = { "standard", "large" };
                int tbScaleIdx = String.Equals(TaskbarOverlaySettings.NormalizeScaleMode(tb.ScaleMode), "large", StringComparison.Ordinal) ? 1 : 0;
                var tbScaleSeg = CreateSegmentedChoices(new[] {
                    Localization.T("placement.taskbar.scale.standard", "标准"),
                    Localization.T("placement.taskbar.scale.large", "大号")
                }, tbScaleIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.ScaleMode = tbScaleKeys[idx]; }, refreshPreview);
                });
                tbScaleSeg.Name = "TaskbarScaleModeSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.scale.title", "显示大小"), Localization.T("placement.taskbar.scale.desc", "选择标准尺寸或更大号的字体与图标（自动适配任务栏高度不裁切）"), tbScaleSeg, true));

                int[] tbMaxOpts = { 1, 2, 3, 4, 5, 6 };
                int tbMaxIdx = Array.IndexOf(tbMaxOpts, tb.MaxDevices);
                if (tbMaxIdx < 0) tbMaxIdx = 2;
                var tbMaxSeg = CreateSegmentedChoices(new[] { "1", "2", "3", "4", "5", "6" }, tbMaxIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.MaxDevices = tbMaxOpts[idx]; }, refreshPreview);
                });
                tbMaxSeg.Name = "TaskbarOverlayMaxDevicesSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.max_devices.title", "最多显示设备数"), Localization.T("placement.taskbar.max_devices.desc", "默认 3 台，可按外设数量调整至 1–6 台；空间不足时自动缩减显示"), tbMaxSeg, true));

                var tbNetToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "TaskbarOverlayNetworkSpeedToggle", Checked = tb.ShowNetworkSpeed };
                tbNetToggle.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.ShowNetworkSpeed = tbNetToggle.Checked; }, refreshPreview);
                };
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.network_speed.title", "显示实时网速"), Localization.T("placement.taskbar.network_speed.desc", "默认关闭；开启后在任务栏浮层末尾显示实时上下行网速（读取系统性能计数器），关闭即停止采样"), tbNetToggle, true));

                var tbDiskToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "TaskbarOverlayDiskReadToggle", Checked = tb.ShowDiskRead };
                tbDiskToggle.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.ShowDiskRead = tbDiskToggle.Checked; }, refreshPreview);
                };
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.disk_read.title", "显示硬盘实时读取"), Localization.T("placement.taskbar.disk_read.desc", "默认关闭；开启后在任务栏浮层末尾显示物理磁盘实时读取速率，关闭即停止采样"), tbDiskToggle, true));

                var tbHideOffline = new ControlCenterToggle(palette, dark, uiScale) { Name = "TaskbarOverlayHideOfflineToggle", Checked = tb.HideOfflineDevices };
                tbHideOffline.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.HideOfflineDevices = tbHideOffline.Checked; }, refreshPreview);
                };
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.hide_offline.title", "设备休眠 / 离线时隐藏"), Localization.T("placement.taskbar.hide_offline.desc", "开启后外设休眠或断开即自动隐藏；关闭后在任务栏常驻显示并标注「休眠」"), tbHideOffline, true));

                string[] tbOfflineKeys = { "sleep_label", "dimmed_percent" };
                int tbOfflineIdx = String.Equals(TaskbarOverlaySettings.NormalizeOfflineDisplayMode(tb.OfflineDisplayMode), "dimmed_percent", StringComparison.Ordinal) ? 1 : 0;
                var tbOfflineSeg = CreateSegmentedChoices(new[] {
                    Localization.T("placement.taskbar.offline_display.sleep_label", "显示「休眠」"),
                    Localization.T("placement.taskbar.offline_display.dimmed_percent", "淡色上次电量")
                }, tbOfflineIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.OfflineDisplayMode = tbOfflineKeys[idx]; }, refreshPreview);
                });
                tbOfflineSeg.Name = "TaskbarOfflineDisplaySegments";
                rows.Add(CreateSettingRow(
                    Localization.T("placement.taskbar.offline_display.title", "休眠 / 离线显示样式"),
                    Localization.T("placement.taskbar.offline_display.desc", "关闭上方隐藏开关后生效：保留休眠或离线设备时，可显示「休眠」字样或淡色上次电量"),
                    tbOfflineSeg, true));

                var tbLowest = new ControlCenterToggle(palette, dark, uiScale) { Name = "TaskbarOverlayPrioritizeLowestToggle", Checked = tb.PrioritizeLowestBattery };
                tbLowest.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.PrioritizeLowestBattery = tbLowest.Checked; }, refreshPreview);
                };
                rows.Add(CreateSettingRow(
                    Localization.T("placement.taskbar.prioritize_lowest.title", "优先显示最低电量设备"),
                    Localization.T("placement.taskbar.prioritize_lowest.desc", "按电量从低到高排序，仅显示 1 个图标时自动盯紧最低电量设备"),
                    tbLowest, true));

                {
                    Screen[] screens = Screen.AllScreens ?? new Screen[0];
                    var monLabels = new List<string> { Localization.T("placement.taskbar.monitor.primary", "主屏任务栏") };
                    var monValues = new List<string> { null };
                    int secNum = 1;
                    for (int si = 0; si < screens.Length && monLabels.Count < 4; si++) {
                        if (screens[si] == null || screens[si].Primary) continue;
                        monLabels.Add(Localization.Format("placement.taskbar.monitor.secondary", "副屏 {0}", secNum));
                        monValues.Add(screens[si].DeviceName);
                        secNum++;
                    }
                    int monSelected = 0;
                    if (!String.IsNullOrWhiteSpace(tb.MonitorDeviceName)) {
                        for (int mi = 1; mi < monValues.Count; mi++) {
                            if (String.Equals(monValues[mi], tb.MonitorDeviceName, StringComparison.OrdinalIgnoreCase)) {
                                monSelected = mi;
                                break;
                            }
                        }
                    }
                    string monDesc = monLabels.Count > 1
                        ? Localization.T("placement.taskbar.monitor.desc_multi", "支持固定显示在副屏任务栏，主屏全屏游戏时副屏电量仍保持可见（需系统开启多屏任务栏）")
                        : Localization.T("placement.taskbar.monitor.desc_single", "当前为单屏环境；连接副屏后可选择固定显示在副屏任务栏");
                    var tbMonSeg = CreateSegmentedChoices(monLabels.ToArray(), monSelected, delegate(int idx) {
                        string chosen = idx >= 0 && idx < monValues.Count ? monValues[idx] : null;
                        if (!UpdatePreference(delegate(AudioBindings p) {
                            p.TaskbarOverlay.MonitorDeviceName = chosen;
                            p.TaskbarOverlay.OffsetX = 0;
                        })) {
                            RebuildCurrentPage();
                        }
                    });
                    tbMonSeg.Name = "TaskbarOverlayMonitorSegments";
                    rows.Add(CreateSettingRow(Localization.T("placement.taskbar.monitor.title", "显示屏幕"), monDesc, tbMonSeg, true));

                    var tbMirrorToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "TaskbarMirrorMonitorsToggle", Checked = tb.MirrorOtherMonitors };
                    tbMirrorToggle.Toggled += delegate {
                        bool nextMirror = tbMirrorToggle.Checked;
                        if (!UpdatePreference(delegate(AudioBindings p) { p.TaskbarOverlay.MirrorOtherMonitors = nextMirror; })) {
                            RebuildCurrentPage();
                        }
                    };
                    rows.Add(CreateSettingRow(Localization.T("placement.taskbar.mirror.title", "仅在所选屏幕显示"), Localization.T("placement.taskbar.mirror.desc", "默认仅在上方所选单屏显示；关闭后可在所有已连接显示器的任务栏同时显示，并独立配置偏移、排版与风格"), tbMirrorToggle, true));

                    if (!tb.MirrorOtherMonitors && screens.Length > 0) {
                        int secLayoutNum = 0;
                        for (int mi = 0; mi < screens.Length && mi < 4; mi++) {
                            var sc = screens[mi];
                            if (sc == null) continue;
                            string devName = sc.DeviceName;
                            if (!sc.Primary) secLayoutNum++;
                            string scrLabel = FormatMonitorLayoutLabel(sc.Primary, secLayoutNum);
                            string friendlyDisplay = FormatFriendlyMonitorName(sc, mi + 1);
                            string curLm = tb.EffectiveLayoutMode(devName);
                            int lmIdx = curLm == "stacked" ? 1 : 0;
                            var monLmSeg = CreateSegmentedChoices(new[] {
                                Localization.T("placement.taskbar.layout_mode.standard", "标准"),
                                Localization.T("placement.taskbar.layout_mode.stacked", "上下窄版")
                            }, lmIdx, delegate(int idx) {
                                if (!UpdatePreference(delegate(AudioBindings p) {
                                    var ov = p.TaskbarOverlay.GetOrCreateMonitorOverride(devName);
                                    if (ov != null) ov.LayoutMode = idx == 1 ? "stacked" : "standard";
                                })) {
                                    RebuildCurrentPage();
                                }
                            });
                            rows.Add(CreateSettingRow(scrLabel, Localization.Format("placement.taskbar.monitor_layout.desc", "{0} · 拖动该屏浮层可独立保存偏移量", friendlyDisplay), monLmSeg, true));
                        }
                    }
                }

                if (tb.MirrorOtherMonitors) {
                    AddTaskbarPositionRows(rows, tb, null, "");
                } else {
                    // Independent screens keep their own dock side and offset, exactly what the old
                    // right-click menu edited on the screen it was opened from.
                    Screen[] positionScreens = Screen.AllScreens ?? new Screen[0];
                    int secPositionNum = 0;
                    for (int si = 0; si < positionScreens.Length && si < 4; si++) {
                        if (positionScreens[si] == null) continue;
                        if (!positionScreens[si].Primary) secPositionNum++;
                        string screenLabel = positionScreens[si].Primary
                            ? Localization.T("placement.taskbar.screen.primary", "主屏")
                            : Localization.Format("placement.taskbar.screen.secondary", "副屏 {0}", secPositionNum);
                        AddTaskbarPositionRows(rows, tb, positionScreens[si].DeviceName, screenLabel + " · ");
                    }
                }

                AddTaskbarDeviceRows(rows, tb);
                if (taskbarOnly) rows.Add(CreateShowTrayIconRow(
                    pref.HideTrayIcon && TrayVisibilityPolicy.ShouldShowTrayIcon(pref, owner.TaskbarOverlayStatusCode),
                    "TaskbarShowTrayToggle"));

                bool tbReady = owner.TaskbarOverlayStatusCode == "ready" || owner.TaskbarOverlayStatusCode == "ready_avoided";
                var statusTone = tbReady ? ControlCenterBadgeTone.Positive : ControlCenterBadgeTone.Muted;
                string badgeText = tbReady
                    ? Localization.T("placement.taskbar.env_status.ready", "环境就绪")
                    : (tb.Enabled ? owner.TaskbarOverlayShortStatus : Localization.T("placement.taskbar.env_status.off", "未开启"));
                var diagBadge = new ControlCenterBadge(badgeText, palette, dark, subFont, statusTone, false, true, uiScale);
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.env_status.title", "当前环境状态"), owner.TaskbarOverlayStatusMessage, diagBadge, true));
            }

            // WinForms DockStyle.Top docks controls in reverse child order (last added = top-most).
            // Place live preview + toolbar at the top of detailCard so every change is immediately visible.
            for (int i = rows.Count - 1; i >= 0; i--) {
                rows[i].Dock = DockStyle.Top;
                detailCard.Controls.Add(rows[i]);
            }
            detailCard.Controls.Add(CreateSpacer(8, palette.Card));
            detailCard.Controls.Add(previewBar);
            detailCard.Controls.Add(preview);

            Control trayGroupsHeading = null;
            Control trayGroupsCard = null;
            if (placementCard == 0) {
                trayGroupsHeading = CreateSectionHeading(Localization.T("placement.tray.groups_heading", "多托盘图标分组"), 16);
                trayGroupsCard = BuildTrayGroupsCard(pref);
            }

            var gap = CreateSpacer(16);
            int childIdx = 0;
            if (trayGroupsCard != null) {
                root.Controls.Add(trayGroupsCard);
                root.Controls.Add(trayGroupsHeading);
                root.Controls.SetChildIndex(trayGroupsCard, childIdx++);
                root.Controls.SetChildIndex(trayGroupsHeading, childIdx++);
            }
            root.Controls.Add(detailCard);
            root.Controls.SetChildIndex(detailCard, childIdx++);
            if (taskbarOnly) {
                gap.Dispose();
                cardsGrid.Dispose();
            } else {
                root.Controls.Add(gap);
                root.Controls.Add(cardsGrid);
                root.Controls.SetChildIndex(gap, childIdx++);
                root.Controls.SetChildIndex(cardsGrid, childIdx++);
            }
            return root;
        }

        Control CreateShowTrayIconRow(bool trayFallbackVisible, string toggleName) {
            var showTrayToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = toggleName, Checked = !DeviceSettings.Current.HideTrayIcon };
            showTrayToggle.Toggled += delegate {
                bool nextShow = showTrayToggle.Checked;
                if (!nextShow && !TrayVisibilityPolicy.HasAlternativeSurface(DeviceSettings.Current)) {
                    showTrayToggle.Checked = true;
                    showTrayToggle.Invalidate();
                    ShowNotice(Localization.T("placement.tray.show.need_alternative", "请先开启「任务栏电量」或「桌面小组件」，再隐藏托盘图标"));
                    return;
                }
                if (!UpdatePreference(delegate(AudioBindings p) { p.HideTrayIcon = !nextShow; })) {
                    RebuildCurrentPage();
                }
            };
            string trayToggleDesc = trayFallbackVisible
                ? (Localization.T("placement.tray.show.desc_fallback", "任务栏电量当前处于降级隐藏状态，已临时恢复托盘图标以确保可随时打开控制中心") +
                    (!String.IsNullOrWhiteSpace(owner.TaskbarOverlayStatusMessage) ? " (" + owner.TaskbarOverlayStatusMessage + ")" : ""))
                : Localization.T("placement.tray.show.desc", "开启任务栏电量或桌面小组件后可独立关闭，避免与任务栏电量重复显示");
            return CreateSettingRow(Localization.T("placement.tray.show.title", "显示托盘图标"), trayToggleDesc, showTrayToggle, true);
        }

        // monitorKey == null edits the shared position; otherwise that screen's override.
        void AddTaskbarPositionRows(List<Control> rows, TaskbarOverlaySettings tb, string monitorKey, string titlePrefix) {
            string dockSide = monitorKey == null ? TaskbarOverlaySettings.NormalizeDockSide(tb.DockSide) : tb.EffectiveDockSide(monitorKey);
            int offset = monitorKey == null ? tb.OffsetX : tb.EffectiveOffsetX(monitorKey);
            string[] dockKeys = { "right", "left" };
            var dockSeg = CreateSegmentedChoices(new[] {
                Localization.T("placement.taskbar.dock_side.right", "通知区左侧（默认）"),
                Localization.T("placement.taskbar.dock_side.left", "任务栏左侧（居中适用）")
            }, dockSide == "left" ? 1 : 0, delegate(int idx) {
                string nextSide = idx >= 0 && idx < dockKeys.Length ? dockKeys[idx] : "right";
                if (!UpdatePreference(delegate(AudioBindings p) {
                    if (monitorKey == null) {
                        p.TaskbarOverlay.DockSide = nextSide;
                        p.TaskbarOverlay.OffsetX = 0;
                    } else {
                        var ov = p.TaskbarOverlay.GetOrCreateMonitorOverride(monitorKey);
                        ov.DockSide = nextSide;
                        ov.OffsetX = 0;
                    }
                })) {
                    RebuildCurrentPage();
                }
            });
            dockSeg.Name = "TaskbarDockSideSegments";
            rows.Add(CreateSettingRow(
                titlePrefix + Localization.T("placement.taskbar.dock_side.title", "水平停靠位置"),
                Localization.T("placement.taskbar.dock_side.desc", "默认紧贴通知区左侧；Windows 11 任务栏居中对齐时可切至任务栏左侧，避免右侧插件拥挤与图标重叠"),
                dockSeg, true));

            string offsetDesc = dockSide == "left"
                ? Localization.T("placement.taskbar.offset.desc_left", "默认紧贴任务栏左边缘（向右微调以避开小组件按钮），也可直接沿任务栏拖动微调")
                : Localization.T("placement.taskbar.offset.desc_right", "默认紧贴通知区边缘（水平向左 / 侧边向上），也可直接沿任务栏拖动微调");
            rows.Add(CreateSettingRow(titlePrefix + Localization.T("placement.taskbar.offset.title", "位置偏移微调"), offsetDesc,
                CreateTaskbarOffsetStepper(offset, dockSide, monitorKey), true, false, 300));
        }

        // Per-device visibility. Also lists hidden devices so a remembered offline one can be restored here.
        void AddTaskbarDeviceRows(List<Control> rows, TaskbarOverlaySettings tb) {
            var pref = DeviceSettings.Current;
            var hidden = pref.HiddenDeviceIds ?? new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var devices = new List<KeyValuePair<string, string>>();
            foreach (var item in TaskbarOverlayRenderer.CollectItems(owner, TaskbarOverlaySettings.MaxAllowedDevices, tb.HideOfflineDevices)) {
                if (item == null || String.IsNullOrEmpty(item.Id) || !seen.Add(item.Id)) continue;
                string label = String.IsNullOrWhiteSpace(item.Name) ? Localization.T("taskbar.page.device.fallback", "设备") : item.Name;
                devices.Add(new KeyValuePair<string, string>(item.Id, item.Fresh ? label : Localization.Format("taskbar.page.device.sleeping", "{0}（休眠）", label)));
            }
            WirelessDevice[] cached = null;
            foreach (string id in hidden) {
                if (String.IsNullOrEmpty(id) || id == "native:audio" || AudioBindings.IsShowcaseDeviceKey(id) || !seen.Add(id)) continue;
                string name = null;
                if (id == "native:mouse") name = pref.MouseAlias;
                else if (id == "native:headset") name = pref.HeadsetAlias;
                else if (pref.DeviceAliases != null) pref.DeviceAliases.TryGetValue(id, out name);
                if (String.IsNullOrWhiteSpace(name)) {
                    if (cached == null) cached = new List<WirelessDevice>(owner.SnapshotCachedWirelessDevices()).ToArray();
                    foreach (var device in cached) {
                        if (device != null && device.Id == id) { name = device.Name; break; }
                    }
                }
                devices.Add(new KeyValuePair<string, string>(id, String.IsNullOrWhiteSpace(name) ? Localization.T("taskbar.page.device.hidden_fallback", "已隐藏的设备") : name));
            }
            foreach (var entry in devices) {
                string deviceId = entry.Key;
                var toggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "TaskbarDeviceVisibleToggle", Tag = deviceId, Checked = !hidden.Contains(deviceId) };
                toggle.Toggled += delegate {
                    bool visible = toggle.Checked;
                    if (!UpdatePreference(delegate(AudioBindings p) {
                        if (p.HiddenDeviceIds == null) p.HiddenDeviceIds = new List<string>();
                        if (visible) p.HiddenDeviceIds.Remove(deviceId);
                        else if (!p.HiddenDeviceIds.Contains(deviceId)) p.HiddenDeviceIds.Add(deviceId);
                    })) {
                        RebuildCurrentPage();
                    }
                };
                rows.Add(CreateSettingRow(
                    Localization.Format("taskbar.page.device.title", "显示设备 · {0}", entry.Value),
                    Localization.T("taskbar.page.device.desc", "关闭后该设备会从任务栏、主面板和托盘中隐藏，可随时在这里恢复"),
                    toggle, true));
            }
        }

        void ClearPickerMenu() {
            if (pickerMenu.Visible) pickerMenu.Close();
            while (pickerMenu.Items.Count > 0) {
                var item = pickerMenu.Items[0];
                pickerMenu.Items.RemoveAt(0);
                item.Dispose();
            }
        }

        internal static string FormatMonitorLayoutLabel(bool primary, int secondaryIndex) {
            return primary
                ? Localization.T("placement.taskbar.monitor_layout.primary", "主屏独立排版")
                : Localization.Format("placement.taskbar.monitor_layout.secondary", "副屏 {0} 独立排版", Math.Max(1, secondaryIndex));
        }

        List<WirelessCard> CollectTrayMemberCandidates(AudioBindings pref) {
            var cards = WirelessLayout.Build(owner, 0, 100000, true).All.FindAll(delegate(WirelessCard card) {
                return card != null && card.Id != "empty" && !card.AudioOnly && card.Id != "native:audio" && !card.ShowcaseAudio && !AudioBindings.IsShowcaseDeviceKey(card.Id);
            });
            if (pref != null && pref.TrayGroups != null) {
                foreach (var group in pref.TrayGroups) {
                    if (group == null || group.Members == null) continue;
                    foreach (string id in group.Members) {
                        if (String.IsNullOrEmpty(id)) continue;
                        if (!cards.Exists(delegate(WirelessCard c) { return c.Id == id; })) {
                            string alias = null;
                            string name = id == "native:mouse" ? pref.MouseAlias :
                                id == "native:headset" ? pref.HeadsetAlias :
                                (pref.DeviceAliases != null && pref.DeviceAliases.TryGetValue(id, out alias) ? alias : null);
                            if (String.IsNullOrWhiteSpace(name)) name = "已断开的设备";
                            cards.Add(new WirelessCard { Id = id, Name = name, Kind = "device" });
                        }
                    }
                }
            }
            return cards;
        }

        Control BuildTrayGroupsCard(AudioBindings pref) {
            var card = CreateCard(new Padding(16, 8, 16, 8));
            card.Dock = DockStyle.Top;
            card.Name = "TrayGroupsCard";
            var groupRows = new List<Control>();
            var groups = pref.TrayGroups ?? new List<TrayGroup>();

            var addBtn = CreateActionButton("添加托盘图标", delegate {
                if (UpdatePreference(delegate(AudioBindings p) {
                    TrayConfiguration.Add(p);
                    p.TrayGroupHintShown = true;
                })) {
                    ShowNotice("已添加附加托盘图标（若被收纳，请在任务栏设置中展开）");
                }
            }, false, false);
            addBtn.Name = "AddTrayGroupButton";
            addBtn.Enabled = groups.Count < 3;
            string primaryName = TrayConfiguration.PrimaryName(pref);
            var hdrRow = CreateSettingRow(
                "附加托盘图标（" + (groups.Count + 1) + " / 4）",
                "主托盘「" + primaryName + "」自动包含未分组设备；" + TrayConfiguration.HiddenIconHint,
                addBtn,
                false);
            hdrRow.Name = "TrayGroupsHeaderRow";
            groupRows.Add(hdrRow);

            var primaryNameInput = new ControlCenterTextBox(primaryName, palette, dark, subFont, 150, uiScale);
            primaryNameInput.Name = "TrayGroupNameInput_" + TrayConfiguration.FirstId;
            primaryNameInput.Committed += delegate {
                if (rebuilding || closing || IsDisposed) return;
                string nextPrimary = TrayConfiguration.CleanName(primaryNameInput.ValueText, primaryName);
                if (nextPrimary == primaryName) {
                    if (deferredDataRefresh) RefreshData();
                    return;
                }
                if (UpdatePreference(delegate(AudioBindings p) {
                    TrayConfiguration.Rename(p, TrayConfiguration.FirstId, nextPrimary);
                })) {
                    ShowNotice("主托盘分组名称已保存");
                } else {
                    RebuildCurrentPage();
                }
            };
            var primaryNameRow = CreateSettingRow("分组名称 · " + primaryName, "最多 12 个字符，回车或失焦保存；主托盘不可删除，自动包含未分组设备", primaryNameInput, true);
            primaryNameRow.Name = "TrayGroupRow_" + TrayConfiguration.FirstId;
            groupRows.Add(primaryNameRow);

            var candidates = CollectTrayMemberCandidates(pref);
            for (int gIdx = 0; gIdx < groups.Count; gIdx++) {
                var grp = groups[gIdx];
                if (grp == null) continue;
                string gid = grp.Id;
                string gName = grp.Name;

                var nameAndDel = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
                var nameInput = new ControlCenterTextBox(gName, palette, dark, subFont, 150, uiScale);
                nameInput.Name = "TrayGroupNameInput_" + gid;
                nameInput.Margin = Sp(0, 0, 8, 0);
                nameInput.Committed += delegate {
                    if (rebuilding || closing || IsDisposed) return;
                    string nextName = TrayConfiguration.CleanName(nameInput.ValueText, gName);
                    if (nextName == gName) {
                        if (deferredDataRefresh) RefreshData();
                        return;
                    }
                    if (UpdatePreference(delegate(AudioBindings p) {
                        if (TrayConfiguration.Find(p, gid) != null) TrayConfiguration.Rename(p, gid, nextName);
                    })) {
                        ShowNotice("分组名称已保存");
                    } else {
                        RebuildCurrentPage();
                    }
                };
                var delBtn = CreateActionButton("删除", delegate {
                    if (UpdatePreference(delegate(AudioBindings p) {
                        if (TrayConfiguration.Find(p, gid) != null) TrayConfiguration.Remove(p, gid);
                    })) {
                        ShowNotice("已删除「" + gName + "」，成员已回到主托盘图标");
                    }
                }, true);
                delBtn.Name = "DeleteTrayGroupButton_" + gid;
                delBtn.Margin = Padding.Empty;
                nameAndDel.Controls.Add(nameInput);
                nameAndDel.Controls.Add(delBtn);
                nameAndDel.PerformLayout();
                var ndSize = nameAndDel.GetPreferredSize(Size.Empty);
                nameAndDel.Size = new Size(Math.Max(S(180), ndSize.Width + S(4)), Math.Max(S(ControlCenterTokens.ButtonHeight), ndSize.Height));
                var nameRow = CreateSettingRow("分组名称 · " + gName, "最多 12 个字符，回车或失焦保存；删除后设备自动回归主托盘", nameAndDel, true);
                nameRow.Name = "TrayGroupRow_" + gid;
                groupRows.Add(nameRow);

                var ruleAndPin = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
                int grpRuleIdx = !String.IsNullOrEmpty(grp.DeviceId) ? -1 : (grp.Source == "active" ? 1 : 0);
                var ruleSeg = CreateSegmentedChoices(new[] { "最低电量", "当前使用" }, grpRuleIdx, delegate(int idx) {
                    if (!UpdatePreference(delegate(AudioBindings p) {
                        var target = TrayConfiguration.Find(p, gid);
                        if (target != null) {
                            target.Source = idx == 1 ? "active" : "lowest";
                            target.DeviceId = null;
                        }
                    })) {
                        RebuildCurrentPage();
                    }
                });
                ruleSeg.Margin = Sp(0, 0, 8, 0);
                ruleAndPin.Controls.Add(ruleSeg);

                string pinnedLabel = "固定设备";
                if (!String.IsNullOrEmpty(grp.DeviceId)) {
                    var pinnedCard = candidates.Find(delegate(WirelessCard c) { return c.Id == grp.DeviceId; });
                    string pinnedName = pinnedCard != null && !String.IsNullOrWhiteSpace(pinnedCard.Name) ? pinnedCard.Name : "已断开设备";
                    pinnedLabel = "固定：" + pinnedName;
                }
                ControlCenterButton pinBtn = null;
                pinBtn = CreateActionButton(pinnedLabel, delegate {
                    ClearPickerMenu();
                    var latestPref = DeviceSettings.Current;
                    var latestGroup = TrayConfiguration.Find(latestPref, gid);
                    if (latestGroup == null) return;
                    var autoItem = new ToolStripMenuItem("按规则自动（不固定）") { Checked = String.IsNullOrEmpty(latestGroup.DeviceId) };
                    autoItem.Click += delegate {
                        UpdatePreference(delegate(AudioBindings p) {
                            var target = TrayConfiguration.Find(p, gid);
                            if (target != null) target.DeviceId = null;
                        });
                    };
                    pickerMenu.Items.Add(autoItem);
                    if (latestGroup.Members != null && latestGroup.Members.Count > 0) {
                        pickerMenu.Items.Add(new ToolStripSeparator());
                        var latestCandidates = CollectTrayMemberCandidates(latestPref);
                        foreach (string memberId in latestGroup.Members) {
                            if (String.IsNullOrEmpty(memberId)) continue;
                            string mid = memberId;
                            var cardInfo = latestCandidates.Find(delegate(WirelessCard c) { return c.Id == mid; });
                            string mName = (cardInfo != null && !String.IsNullOrWhiteSpace(cardInfo.Name)) ? cardInfo.Name : "已断开设备";
                            var mItem = new ToolStripMenuItem(mName.Replace("&", "&&")) { Checked = latestGroup.DeviceId == mid };
                            mItem.Click += delegate {
                                UpdatePreference(delegate(AudioBindings p) {
                                    var target = TrayConfiguration.Find(p, gid);
                                    if (target != null && target.Members != null && target.Members.Contains(mid)) target.DeviceId = mid;
                                });
                            };
                            pickerMenu.Items.Add(mItem);
                        }
                    } else {
                        pickerMenu.Items.Add(new ToolStripSeparator());
                        pickerMenu.Items.Add(new ToolStripMenuItem("请先在下方为分组添加成员设备") { Enabled = false });
                    }
                    ThemedDropdownHelper.ShowSharedToggleMenu(pinBtn, pickerMenu, null, "placement_pin_menu");
                });
                pinBtn.Name = "PinTrayGroupDeviceButton_" + gid;
                pinBtn.Margin = Padding.Empty;
                ruleAndPin.Controls.Add(pinBtn);
                ruleAndPin.PerformLayout();
                var rpSize = ruleAndPin.GetPreferredSize(Size.Empty);
                ruleAndPin.Size = new Size(Math.Max(S(200), rpSize.Width + S(4)), Math.Max(S(ControlCenterTokens.ButtonHeight), rpSize.Height));
                groupRows.Add(CreateSettingRow("显示规则 · " + gName, "选择此托盘图标的展示策略，或固定为组内某台设备", ruleAndPin, true, false, 220));

                var memberNames = new List<string>();
                if (grp.Members != null) {
                    foreach (string mid in grp.Members) {
                        if (String.IsNullOrEmpty(mid)) continue;
                        var cardInfo = candidates.Find(delegate(WirelessCard c) { return c.Id == mid; });
                        memberNames.Add(cardInfo != null && !String.IsNullOrWhiteSpace(cardInfo.Name) ? cardInfo.Name : "已断开设备");
                    }
                }
                string memberDesc = memberNames.Count > 0
                    ? "已包含：" + String.Join("、", memberNames.ToArray())
                    : "尚未分配设备，点击右侧选择归入此托盘图标的设备";
                ControlCenterButton membersBtn = null;
                membersBtn = CreateActionButton("选择设备 (" + memberNames.Count + " 台)", delegate {
                    ClearPickerMenu();
                    var latestPref = DeviceSettings.Current;
                    var latestGroup = TrayConfiguration.Find(latestPref, gid);
                    if (latestGroup == null) return;
                    var latestCandidates = CollectTrayMemberCandidates(latestPref);
                    if (latestCandidates.Count == 0) {
                        pickerMenu.Items.Add(new ToolStripMenuItem("当前暂无可分配设备") { Enabled = false });
                    } else {
                        foreach (var c in latestCandidates) {
                            string cid = c.Id;
                            bool inThis = latestGroup.Members != null && latestGroup.Members.Contains(cid);
                            string ownerGroupId = TrayConfiguration.Owner(latestPref, cid);
                            string suffix = (!inThis && ownerGroupId != TrayConfiguration.FirstId)
                                ? "（当前在 " + TrayConfiguration.Name(latestPref, ownerGroupId) + "）"
                                : "";
                            string cName = String.IsNullOrWhiteSpace(c.Name) ? "已断开设备" : c.Name;
                            var item = new ToolStripMenuItem((cName + suffix).Replace("&", "&&")) { Checked = inThis };
                            item.Click += delegate {
                                UpdatePreference(delegate(AudioBindings p) {
                                    var target = TrayConfiguration.Find(p, gid);
                                    if (target != null) {
                                        bool alreadyIn = target.Members != null && target.Members.Contains(cid);
                                        TrayConfiguration.Move(p, cid, alreadyIn ? TrayConfiguration.FirstId : gid);
                                    }
                                });
                            };
                            pickerMenu.Items.Add(item);
                        }
                    }
                    ThemedDropdownHelper.ShowSharedToggleMenu(membersBtn, pickerMenu, null, "placement_members_menu");
                });
                membersBtn.Name = "PickTrayGroupMembersButton_" + gid;
                groupRows.Add(CreateSettingRow("包含设备 · " + gName, memberDesc, membersBtn, true));
            }

            for (int i = groupRows.Count - 1; i >= 0; i--) card.Controls.Add(groupRows[i]);
            return card;
        }

        Control CreateTaskbarOffsetStepper(int initialOffset, string dockSide = "right", string monitorKey = null) {
            bool dockLeft = String.Equals(TaskbarOverlaySettings.NormalizeDockSide(dockSide), "left", StringComparison.Ordinal);
            int minBound = dockLeft ? 0 : -1200;
            int maxBound = dockLeft ? 1200 : 0;
            int current = Math.Max(minBound, Math.Min(maxBound, initialOffset));
            int btnH = S(ControlCenterTokens.ButtonHeight);
            // One connected control: shared rounded frame with inner dividers (each segment paints its own slice of the frame).
            var frame = new Panel { Height = btnH, BackColor = palette.Card };
            var panel = new Panel { Height = btnH, BackColor = palette.Card };
            ControlCenterButton leftBtn = null, rightBtn = null, valBtn = null, resetBtn = null;

            Action syncUi = delegate {
                if (valBtn != null) {
                    valBtn.Text = current == 0
                        ? Localization.T("placement.taskbar.offset.default", "0 px (默认)")
                        : (dockLeft
                            ? Localization.Format("placement.taskbar.offset.right_shift", "右移 {0} px", Math.Abs(current))
                            : Localization.Format("placement.taskbar.offset.left_shift", "左移 {0} px", Math.Abs(current)));
                    valBtn.AccessibleName = valBtn.Text;
                    valBtn.Invalidate();
                }
                if (leftBtn != null) { leftBtn.Enabled = current > minBound; leftBtn.Invalidate(); }
                if (rightBtn != null) { rightBtn.Enabled = current < maxBound; rightBtn.Invalidate(); }
                if (resetBtn != null) { resetBtn.Enabled = current != 0; resetBtn.Invalidate(); }
            };
            Action<int> applyOffset = delegate(int next) {
                int clamped = Math.Max(minBound, Math.Min(maxBound, next));
                if (clamped == current) return;
                UpdatePreferenceInPlace(delegate(AudioBindings p) {
                    if (monitorKey == null) p.TaskbarOverlay.OffsetX = clamped;
                    else p.TaskbarOverlay.GetOrCreateMonitorOverride(monitorKey).OffsetX = clamped;
                }, delegate {
                    current = clamped;
                    if (!panel.IsDisposed) syncUi();
                });
            };

            leftBtn = new ControlCenterButton("← 20px", palette, dark, subFont, ControlCenterButtonVariant.Segment, null, uiScale) { Name = "TaskbarOffsetLeftButton" };
            valBtn = new ControlCenterButton(Localization.T("placement.taskbar.offset.default", "0 px (默认)"), palette, dark, subFont, ControlCenterButtonVariant.Segment, null, uiScale) { Name = "TaskbarOffsetValueButton" };
            rightBtn = new ControlCenterButton("20px →", palette, dark, subFont, ControlCenterButtonVariant.Segment, null, uiScale) { Name = "TaskbarOffsetRightButton" };
            resetBtn = new ControlCenterButton(Localization.T("placement.taskbar.offset.reset", "重置"), palette, dark, subFont, ControlCenterButtonVariant.Quiet, null, uiScale) { Name = "TaskbarOffsetResetButton" };
            leftBtn.Click += delegate { applyOffset(current - 20); };
            rightBtn.Click += delegate { applyOffset(current + 20); };
            resetBtn.Click += delegate { applyOffset(0); };
            valBtn.MakeStatic();

            Func<string, int> measureStepperText = delegate(string txt) {
                return TextRenderer.MeasureText(txt ?? "", subFont, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width;
            };
            int stepSideW = Math.Max(S(74), Math.Max(measureStepperText(leftBtn.Text), measureStepperText(rightBtn.Text)) + S(20));
            int maxValTextW = Math.Max(
                measureStepperText(Localization.T("placement.taskbar.offset.default", "0 px (默认)")),
                Math.Max(
                    measureStepperText(Localization.Format("placement.taskbar.offset.right_shift", "右移 {0} px", 1200)),
                    measureStepperText(Localization.Format("placement.taskbar.offset.left_shift", "左移 {0} px", 1200))));
            int stepValW = Math.Max(S(108), maxValTextW + S(22));
            int stepResetW = Math.Max(S(52), measureStepperText(resetBtn.Text) + S(20));

            leftBtn.Width = stepSideW; valBtn.Width = stepValW; rightBtn.Width = stepSideW; resetBtn.Width = stepResetW;
            foreach (var seg in new[] { leftBtn, valBtn, rightBtn }) { seg.Height = btnH; seg.FrameOwner = frame; }
            rightBtn.SegmentLast = true;
            leftBtn.Location = new Point(0, 0);
            valBtn.Location = new Point(leftBtn.Right, 0);
            rightBtn.Location = new Point(valBtn.Right, 0);
            frame.Width = rightBtn.Right;
            frame.Controls.Add(leftBtn);
            frame.Controls.Add(valBtn);
            frame.Controls.Add(rightBtn);
            frame.Location = new Point(0, 0);
            resetBtn.Location = new Point(frame.Right + S(6), 0);
            panel.Width = resetBtn.Right;
            panel.Controls.Add(frame);
            panel.Controls.Add(resetBtn);
            syncUi();
            return panel;
        }

        internal static string FormatFriendlyMonitorName(Screen sc, int fallbackIndex1Based) {
            int displayNum = Math.Max(1, fallbackIndex1Based);
            string raw = sc != null ? (sc.DeviceName ?? "") : "";
            int idx = raw.IndexOf("DISPLAY", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0) {
                int p = idx + 7;
                int n = 0;
                bool hasDigit = false;
                while (p < raw.Length && raw[p] >= '0' && raw[p] <= '9') {
                    n = n * 10 + (raw[p] - '0');
                    hasDigit = true;
                    p++;
                }
                if (hasDigit && n > 0) displayNum = n;
            }
            if (sc != null && sc.Bounds.Width > 0 && sc.Bounds.Height > 0) {
                return Localization.Format("placement.monitor.friendly_res", "显示器 {0} ({1}×{2})", displayNum, sc.Bounds.Width, sc.Bounds.Height);
            }
            return Localization.Format("placement.monitor.friendly", "显示器 {0}", displayNum);
        }

        string PickHexColorDialog(string currentHex, Color fallbackColor) {
            Color initial = fallbackColor;
            Color parsed;
            if (BackdropColorSampler.TryParseHexColor(currentHex, out parsed)) initial = parsed;
            using (var dlg = new ColorDialog { FullOpen = true, AnyColor = true, Color = initial }) {
                if (dlg.ShowDialog(this) != DialogResult.OK) return null;
                return String.Format("#{0:X2}{1:X2}{2:X2}", dlg.Color.R, dlg.Color.G, dlg.Color.B);
            }
        }

        Control CreateCustomColorControl(string initialBg, string initialText, Color fallbackBg, Color fallbackText, Action<string, Action> onBg, Action<string, Action> onText, Action<Action> onReset, string namePrefix, bool bgDisabledForTransparent = false) {
            string curBg = BackdropColorSampler.NormalizeHexColor(initialBg);
            string curText = BackdropColorSampler.NormalizeHexColor(initialText);
            int btnH = S(ControlCenterTokens.ButtonHeight);
            var panel = new Panel { Height = btnH, BackColor = palette.Card };
            var bgBtn = new ControlCenterButton(Localization.T("placement.color.bg_transparent", "背景 · 全透明"), palette, dark, subFont, ControlCenterButtonVariant.Secondary, null, uiScale) { Name = namePrefix + "BgColorButton", Height = btnH };
            var textBtn = new ControlCenterButton(Localization.Format("placement.color.text_value", "文字 {0}", "#FFFFFF"), palette, dark, subFont, ControlCenterButtonVariant.Secondary, null, uiScale) { Name = namePrefix + "TextColorButton", Height = btnH };
            var resetBtn = new ControlCenterButton(Localization.T("placement.color.reset", "恢复自动"), palette, dark, subFont, ControlCenterButtonVariant.Quiet, null, uiScale) { Name = namePrefix + "ResetColorButton", Height = btnH };
            bgBtn.Width = Math.Max(S(112), bgBtn.Width);
            textBtn.Width = Math.Max(S(112), textBtn.Width);
            resetBtn.Width = Math.Max(S(84), resetBtn.Width);

            Action syncUi = delegate {
                if (panel.IsDisposed) return;
                bgBtn.Enabled = !bgDisabledForTransparent;
                bgBtn.Text = bgDisabledForTransparent
                    ? Localization.T("placement.color.bg_transparent", "背景 · 全透明")
                    : (curBg != null
                        ? Localization.Format("placement.color.bg_value", "背景 {0}", curBg)
                        : Localization.T("placement.color.bg_auto", "背景 · 自动"));
                bgBtn.AccessibleName = bgBtn.Text;
                bgBtn.Invalidate();
                textBtn.Text = curText != null
                    ? Localization.Format("placement.color.text_value", "文字 {0}", curText)
                    : Localization.T("placement.color.text_auto", "文字 · 自动");
                textBtn.AccessibleName = textBtn.Text;
                textBtn.Invalidate();
                resetBtn.Enabled = curBg != null || curText != null;
                resetBtn.Invalidate();
            };

            bgBtn.Click += delegate {
                string picked = PickHexColorDialog(curBg, fallbackBg);
                if (picked == null || closing || IsDisposed || panel.IsDisposed) return;
                if (onBg != null) {
                    onBg(picked, delegate { curBg = picked; syncUi(); });
                } else {
                    curBg = picked;
                    syncUi();
                }
            };
            textBtn.Click += delegate {
                string picked = PickHexColorDialog(curText, fallbackText);
                if (picked == null || closing || IsDisposed || panel.IsDisposed) return;
                if (onText != null) {
                    onText(picked, delegate { curText = picked; syncUi(); });
                } else {
                    curText = picked;
                    syncUi();
                }
            };
            resetBtn.Click += delegate {
                if (curBg == null && curText == null) return;
                if (onReset != null) {
                    onReset(delegate { curBg = null; curText = null; syncUi(); });
                } else {
                    curBg = null;
                    curText = null;
                    syncUi();
                }
            };

            bgBtn.Location = new Point(0, 0);
            textBtn.Location = new Point(bgBtn.Right + S(6), 0);
            resetBtn.Location = new Point(textBtn.Right + S(6), 0);
            panel.Width = resetBtn.Right;
            panel.Controls.Add(bgBtn);
            panel.Controls.Add(textBtn);
            panel.Controls.Add(resetBtn);
            syncUi();
            return panel;
        }

        sealed class PlacementOptionCard : Control {
            readonly ThemePalette palette;
            readonly bool dark;
            readonly bool active;
            readonly string title;
            readonly string desc;
            readonly string tag;
            readonly ControlCenterBadgeTone tone;
            readonly Font titleFont;
            readonly Font descFont;
            readonly Font tagBoldFont;
            readonly Color secondaryColor;
            readonly float cardScale;
            bool hovered;

            internal PlacementOptionCard(
                int mode,
                string cardTitle,
                string cardDesc,
                string cardTag,
                ControlCenterBadgeTone badgeTone,
                bool isActive,
                ThemePalette pal,
                bool isDark,
                Font boldF,
                Font subF,
                Font subBoldF,
                Color secColor,
                float scale) {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.Selectable, true);
                Name = "PlacementOptionCard-" + mode;
                Dock = DockStyle.Fill;
                BackColor = pal.WindowBackground;
                Cursor = NativeCursors.Hand;
                TabStop = true;
                AccessibleRole = AccessibleRole.RadioButton;
                AccessibleName = cardTitle + "（" + cardTag + "）";
                AccessibleDescription = cardDesc;
                palette = pal;
                dark = isDark;
                active = isActive;
                title = cardTitle ?? "";
                desc = cardDesc ?? "";
                tag = cardTag ?? "";
                tone = badgeTone;
                titleFont = boldF;
                descFont = subF;
                tagBoldFont = subBoldF;
                secondaryColor = secColor;
                cardScale = scale > 0.1f ? scale : 1f;
            }

            protected override void OnMouseEnter(EventArgs e) {
                base.OnMouseEnter(e);
                hovered = true;
                Invalidate();
            }

            protected override void OnMouseLeave(EventArgs e) {
                base.OnMouseLeave(e);
                hovered = false;
                Invalidate();
            }

            protected override void OnKeyDown(KeyEventArgs e) {
                base.OnKeyDown(e);
                if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) {
                    e.Handled = true;
                    OnClick(EventArgs.Empty);
                }
            }

            protected override void OnPaint(PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.WindowBackground);
                float scale = ControlCenterTokens.ScaleFor(this, cardScale);
                Color cardFill = hovered && !active && !VisualDesign.HighContrast ? palette.RaisedSurface : palette.Card;

                var st = g.Save();
                g.ScaleTransform(scale, scale);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    float lw = Math.Max(20f, Width / scale);
                    float lh = Math.Max(20f, Height / scale);
                    var r = new RectangleF(1f, 1f, lw - 2f, lh - 2f);
                    CompactRenderer.Fill(g, r, cardFill, ControlCenterTokens.RadiusCard);
                    if (!VisualDesign.HighContrast && dark && active) {
                        using (var rim = new Pen(Color.FromArgb(24, 255, 255, 255), 1f)) g.DrawLine(rim, r.Left + 10, r.Top + 1, r.Right - 10, r.Top + 1);
                    }
                    using (var p = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, ControlCenterTokens.RadiusCard))
                    using (var pen = new Pen(active ? palette.Foreground : palette.Border, active ? 1.5f : 1f)) g.DrawPath(pen, p);
                } finally {
                    g.Restore(st);
                }

                int cw = ClientSize.Width;
                int ch = ClientSize.Height;
                int padX = Math.Max(8, (int)Math.Round(10f * scale));
                int innerW = Math.Max(48, cw - padX * 2);

                const TextFormatFlags titleFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
                const TextFormatFlags descFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
                const TextFormatFlags pillTextFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;

                Size titleSz = TextRenderer.MeasureText(g, title, titleFont, new Size(innerW, (int)Math.Round(28f * scale)), titleFlags);
                Size descSz = TextRenderer.MeasureText(g, desc, descFont, new Size(innerW, (int)Math.Round(44f * scale)), descFlags);

                Color pillFill, pillFg, dotColor;
                if (VisualDesign.HighContrast) {
                    pillFill = SystemColors.Window;
                    pillFg = SystemColors.WindowText;
                    dotColor = SystemColors.Highlight;
                } else if (tone == ControlCenterBadgeTone.Positive) {
                    dotColor = ThemePalette.LevelColor(90, dark);
                    pillFill = Color.FromArgb(dark ? 38 : 26, dotColor);
                    pillFg = dark ? Color.FromArgb(148, 232, 184) : Color.FromArgb(20, 118, 68);
                } else if (tone == ControlCenterBadgeTone.Accent) {
                    dotColor = ThemePalette.LevelColor(40, dark);
                    pillFill = Color.FromArgb(dark ? 34 : 24, dotColor);
                    pillFg = dark ? Color.FromArgb(245, 206, 128) : Color.FromArgb(148, 92, 12);
                } else {
                    dotColor = palette.Muted;
                    pillFill = hovered && !active ? palette.Card : palette.RaisedSurface;
                    pillFg = secondaryColor;
                }

                Font pillFont = tone != ControlCenterBadgeTone.Muted ? tagBoldFont : descFont;
                Size tagSz = TextRenderer.MeasureText(g, tag, pillFont, new Size(innerW, (int)Math.Round(24f * scale)), pillTextFlags);
                bool showDot = !VisualDesign.HighContrast && tone != ControlCenterBadgeTone.Muted;
                int dotPx = Math.Max(4, (int)Math.Round(6f * scale));
                int dotGap = Math.Max(3, (int)Math.Round(4f * scale));
                int pillPadX = Math.Max(8, (int)Math.Round(10f * scale));
                int pillH = Math.Max(tagSz.Height + (int)Math.Round(4f * scale), (int)Math.Round(22f * scale));
                int pillContentW = (showDot ? dotPx + dotGap : 0) + tagSz.Width;
                int pillW = Math.Min(innerW, pillContentW + pillPadX * 2);

                int gap1 = Math.Max(3, (int)Math.Round(6f * scale));
                int gap2 = Math.Max(6, (int)Math.Round(10f * scale));
                int totalH = titleSz.Height + gap1 + descSz.Height + gap2 + pillH;
                int topY = Math.Max((int)Math.Round(8f * scale), (ch - totalH) / 2);

                Color titleColor = VisualDesign.HighContrast ? SystemColors.WindowText : palette.Foreground;
                Color descColor = VisualDesign.HighContrast ? SystemColors.WindowText : secondaryColor;

                TextRenderer.DrawText(g, title, titleFont, new Rectangle(padX, topY, innerW, titleSz.Height + 2), titleColor, titleFlags);
                int descY = topY + titleSz.Height + gap1;
                TextRenderer.DrawText(g, desc, descFont, new Rectangle(padX, descY, innerW, descSz.Height + 2), descColor, descFlags);

                int pillX = (cw - pillW) / 2;
                int pillY = descY + descSz.Height + gap2;
                var prevSmooth = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                try {
                    var pillRect = new RectangleF(pillX, pillY, pillW, pillH);
                    CompactRenderer.Fill(g, pillRect, pillFill, pillH / 2f);
                    if (VisualDesign.HighContrast) {
                        using (var hp = VisualDesign.RoundRect(pillRect.X, pillRect.Y, pillRect.Width, pillRect.Height, pillH / 2f))
                        using (var hpen = new Pen(SystemColors.WindowText, 1f)) g.DrawPath(hpen, hp);
                    }
                    int contentStartX = pillX + Math.Max(4, (pillW - pillContentW) / 2);
                    if (showDot) {
                        using (var db = new SolidBrush(dotColor)) {
                            g.FillEllipse(db, contentStartX, pillY + (pillH - dotPx) / 2f, dotPx, dotPx);
                        }
                        contentStartX += dotPx + dotGap;
                    }
                    TextRenderer.DrawText(g, tag, pillFont, new Rectangle(contentStartX - 1, pillY, tagSz.Width + 4, pillH), pillFg, pillTextFlags);
                } finally {
                    g.SmoothingMode = prevSmooth;
                }
            }
        }

        Control CreatePlacementOptionCard(int mode, string title, string desc, string tag, ControlCenterBadgeTone tone) {
            bool active = selectedPlacementCard == mode;
            var card = new PlacementOptionCard(mode, title, desc, tag, tone, active, palette, dark, boldFont, subFont, subBoldFont, secondary, uiScale) {
                Margin = Sp(mode == 0 ? 0 : 6, 0, mode == 2 ? 0 : 6, 0)
            };
            card.Click += delegate {
                if (selectedPlacementCard != mode) { selectedPlacementCard = mode; RebuildCurrentPage(); }
            };
            return card;
        }

        public void SelectPlacementCard(int mode) {
            int clamped = mode < 0 ? 0 : (mode > 2 ? 2 : mode);
            if (currentPage != ControlCenterPage.Placement) {
                selectedPlacementCard = clamped;
                SelectPage(ControlCenterPage.Placement);
                return;
            }
            if (selectedPlacementCard != clamped) {
                selectedPlacementCard = clamped;
                RebuildCurrentPage(true);
            }
        }

    }
}
