using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using InspectionWidget.Config;
using InspectionWidget.Native;
using InspectionWidget.Presentation.Layout;

namespace InspectionWidget.Presentation.Settings
{
    /// <summary>
    /// 扁平化单滚动「存储与显示」设置页：
    /// - 零嵌套 TableLayoutPanel / FlowLayoutPanel / AutoSize 瀑布重排；
    /// - 卡片边框与标题轻量绘制，原生输入控件提供完整辅助名称；
    /// - 差异化 Bounds 写入 + 局部 Suspend/Resume + 防重入保留末次尺寸；
    /// - 80ms 尾沿防抖刷新路径预览（失焦/应用立即刷新）；
    /// - 切页/滚动/绘制中同步文件 I/O 为 0。
    /// </summary>
    public sealed class StoragePage : Panel, ISelfScaledLayout
    {
        public readonly TextBox RootPathTextBox;
        public readonly Button ChangeRootButton;
        public readonly Label RootStatusLabel;
        public readonly TextBox UsbRootPathTextBox;
        public readonly Button UsbSelectButton;
        public readonly Button UsbClearButton;
        public readonly TextBox FolderPatternTextBox;
        public readonly TextBox FolderPreviewTextBox;
        public readonly CheckBox AutoClearCheckBox;
        public readonly CheckBox PrivacyModeCheckBox;
        public readonly CheckBox ReduceMotionCheckBox;
        public readonly ComboBox UiScaleComboBox;
        public readonly CheckBox PlanModeCheckBox;
        public readonly RadioButton HideVisitedTrueRadio;
        public readonly RadioButton HideVisitedFalseRadio;
        public readonly RadioButton ModeAutoRadio;
        public readonly RadioButton ModePrintWindowRadio;
        public readonly RadioButton ModeBitBltRadio;

        private readonly Label _titleLabel;
        private readonly Label _rootCaption;
        private readonly Label _usbCaption;
        private readonly Label _patternCaption;
        private readonly Label _patternHelp;
        private readonly Label _previewCaption;
        private readonly Label _scaleCaption;
        private readonly Label _hideTitle;

        private readonly StorageLayout _layout = new StorageLayout();
        private readonly Timer _previewDebounceTimer;
        private readonly ToolTip _toolTip;

        private StorageLayoutResult _lastLayout;
        private WindowMetrics _metrics;
        private int _contentVersion;
        private bool _statusVisible;
        private bool _isLayingOut;
        private bool _relayoutPending;
        private string _pendingPreviewRoot;
        private string _pendingPreviewPattern;

        public event Action ChangeRootRequested;
        public event Action ChangeUsbRootRequested;
        public event Action ClearUsbRootRequested;
        public event Action<string> FolderPatternEdited;
        public event Action<bool> AutoClearChanged;
        public event Action<bool> PrivacyModeChanged;
        public event Action<bool> ReduceMotionChanged;
        public event Action<int> UiScaleIndexChanged;
        public event Action<bool> PlanModeChanged;
        public event Action<bool> HideVisitedChanged;
        public event Action<CaptureMode> CaptureModeChanged;

        private bool _suppressEvents;

        public StoragePage(WindowMetrics metrics, ToolTip toolTip)
        {
            _metrics = metrics ?? WindowMetrics.FromDpi(96, 100);
            _toolTip = toolTip;

            Dock = DockStyle.Fill;
            AutoScroll = true;
            DoubleBuffered = true;
            BackColor = UiTheme.EffectivePageBack;
            AccessibleName = "存储与显示设置页";
            AccessibleRole = AccessibleRole.Client;

            UiTheme.UiFontSet fonts = UiTheme.GetFonts(_metrics.Scale);

            _titleLabel = new Label
            {
                Text = "存储与显示",
                Font = fonts.Title,
                ForeColor = UiTheme.EffectivePrimaryText,
                BackColor = UiTheme.EffectivePageBack,
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleLeft
            };

            _rootCaption = MakeCaption("截图根目录", fonts.Body);
            RootPathTextBox = new TextBox
            {
                ReadOnly = true,
                Font = fonts.Body,
                BackColor = UiTheme.PageBackColor,
                AccessibleName = "截图根目录"
            };
            ChangeRootButton = MakeActionButton("更改…", fonts.Body, "更改截图保存根目录");
            ChangeRootButton.Click += delegate { if (ChangeRootRequested != null) ChangeRootRequested(); };

            RootStatusLabel = new Label
            {
                AutoSize = false,
                Font = fonts.Small,
                ForeColor = UiTheme.WeakTextColor,
                BackColor = UiTheme.CardBackColor,
                Visible = false
            };

            _usbCaption = MakeCaption("U盘目录", fonts.Body);
            UsbRootPathTextBox = new TextBox
            {
                ReadOnly = true,
                Font = fonts.Body,
                BackColor = UiTheme.PageBackColor,
                AccessibleName = "U盘联动目录"
            };
            NativeMethods.SetCueBanner(UsbRootPathTextBox, "未设置（如 D:\\巡检）");
            UsbSelectButton = MakeActionButton("选择…", fonts.Body, "选择 U盘巡检根目录");
            UsbSelectButton.Click += delegate { if (ChangeUsbRootRequested != null) ChangeUsbRootRequested(); };
            UsbClearButton = MakeActionButton("清除", fonts.Body, "清除 U盘巡检根目录");
            UsbClearButton.Click += delegate { if (ClearUsbRootRequested != null) ClearUsbRootRequested(); };

            _patternCaption = MakeCaption("日期文件夹名", fonts.Body);
            FolderPatternTextBox = new TextBox
            {
                Font = fonts.Body,
                AccessibleName = "日期文件夹名模式"
            };
            FolderPatternTextBox.TextChanged += delegate
            {
                if (_suppressEvents) return;
                if (FolderPatternEdited != null) FolderPatternEdited(FolderPatternTextBox.Text);
                SchedulePreviewRefresh(_pendingPreviewRoot, FolderPatternTextBox.Text);
            };
            FolderPatternTextBox.Leave += delegate { FlushPreview(); };

            _patternHelp = new Label
            {
                Text = "示例：巡检-yyyy-MM-dd",
                AutoSize = false,
                Font = fonts.Small,
                ForeColor = UiTheme.WeakTextColor,
                BackColor = UiTheme.CardBackColor
            };

            _previewCaption = MakeCaption("当前路径预览", fonts.Body);
            FolderPreviewTextBox = new TextBox
            {
                ReadOnly = true,
                Font = fonts.Small,
                BackColor = UiTheme.PageBackColor,
                AccessibleName = "当前日期文件夹完整路径预览"
            };

            AutoClearCheckBox = new CheckBox
            {
                Text = "复制凭据后 30 秒自动清空剪贴板",
                AutoSize = false,
                UseCompatibleTextRendering = false,
                Font = fonts.Body,
                ForeColor = UiTheme.PrimaryTextColor,
                BackColor = UiTheme.CardBackColor,
                AccessibleName = "复制后自动清空剪贴板"
            };
            AutoClearCheckBox.CheckedChanged += delegate
            {
                if (!_suppressEvents && AutoClearChanged != null)
                    AutoClearChanged(AutoClearCheckBox.Checked);
            };

            PrivacyModeCheckBox = new CheckBox
            {
                Text = "回看条隐私模式（隐藏缩略图）",
                AutoSize = false,
                UseCompatibleTextRendering = false,
                Font = fonts.Body,
                ForeColor = UiTheme.PrimaryTextColor,
                BackColor = UiTheme.CardBackColor,
                AccessibleName = "回看条隐私模式"
            };
            PrivacyModeCheckBox.CheckedChanged += delegate
            {
                if (!_suppressEvents && PrivacyModeChanged != null)
                    PrivacyModeChanged(PrivacyModeCheckBox.Checked);
            };

            ReduceMotionCheckBox = new CheckBox
            {
                Text = "减少动效（直达终态）",
                AutoSize = false,
                UseCompatibleTextRendering = false,
                Font = fonts.Body,
                ForeColor = UiTheme.PrimaryTextColor,
                BackColor = UiTheme.CardBackColor,
                AccessibleName = "减少动效"
            };
            ReduceMotionCheckBox.CheckedChanged += delegate
            {
                if (!_suppressEvents && ReduceMotionChanged != null)
                    ReduceMotionChanged(ReduceMotionCheckBox.Checked);
            };

            _scaleCaption = MakeCaption("界面缩放", fonts.Body);
            UiScaleComboBox = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Font = fonts.Body,
                AccessibleName = "界面缩放"
            };
            for (int i = 0; i < UiScale.Count; i++)
                UiScaleComboBox.Items.Add(UiScale.TextForIndex(i));
            UiScaleComboBox.SelectedIndexChanged += delegate
            {
                if (!_suppressEvents && UiScaleIndexChanged != null)
                    UiScaleIndexChanged(UiScaleComboBox.SelectedIndex);
            };

            PlanModeCheckBox = new CheckBox
            {
                Text = "开启今日巡检计划",
                AutoSize = false,
                UseCompatibleTextRendering = false,
                Font = fonts.Body,
                ForeColor = UiTheme.PrimaryTextColor,
                BackColor = UiTheme.CardBackColor,
                AccessibleName = "开启今日巡检计划"
            };
            PlanModeCheckBox.CheckedChanged += delegate
            {
                if (!_suppressEvents && PlanModeChanged != null)
                    PlanModeChanged(PlanModeCheckBox.Checked);
            };

            _hideTitle = new Label
            {
                Text = "已点过设备",
                AutoSize = false,
                Font = fonts.Small,
                ForeColor = UiTheme.SecondaryTextColor,
                BackColor = UiTheme.CardBackColor
            };
            HideVisitedTrueRadio = new RadioButton
            {
                Text = "隐藏已点过",
                AutoSize = false,
                UseCompatibleTextRendering = false,
                Font = fonts.Body,
                ForeColor = UiTheme.PrimaryTextColor,
                BackColor = UiTheme.CardBackColor,
                AccessibleName = "隐藏已点过设备"
            };
            HideVisitedFalseRadio = new RadioButton
            {
                Text = "保留并显示已点过",
                AutoSize = false,
                UseCompatibleTextRendering = false,
                Font = fonts.Body,
                ForeColor = UiTheme.PrimaryTextColor,
                BackColor = UiTheme.CardBackColor,
                AccessibleName = "保留已点过设备并显示对勾"
            };
            HideVisitedTrueRadio.CheckedChanged += delegate
            {
                if (!_suppressEvents && HideVisitedTrueRadio.Checked && HideVisitedChanged != null)
                    HideVisitedChanged(true);
            };
            HideVisitedFalseRadio.CheckedChanged += delegate
            {
                if (!_suppressEvents && HideVisitedFalseRadio.Checked && HideVisitedChanged != null)
                    HideVisitedChanged(false);
            };

            // 单一扁平容器内给三组单选独立 GroupBox 隔离是不必要的；直接用辅助 Panel 分组避免互斥串组
            ModeAutoRadio = new RadioButton
            {
                Text = "自动（推荐）",
                AutoSize = false,
                UseCompatibleTextRendering = false,
                Font = fonts.Body,
                ForeColor = UiTheme.PrimaryTextColor,
                BackColor = UiTheme.CardBackColor,
                AccessibleName = "截图模式：自动推荐"
            };
            ModePrintWindowRadio = new RadioButton
            {
                Text = "仅 PrintWindow",
                AutoSize = false,
                UseCompatibleTextRendering = false,
                Font = fonts.Body,
                ForeColor = UiTheme.PrimaryTextColor,
                BackColor = UiTheme.CardBackColor,
                AccessibleName = "截图模式：仅 PrintWindow"
            };
            ModeBitBltRadio = new RadioButton
            {
                Text = "仅屏幕拷贝",
                AutoSize = false,
                UseCompatibleTextRendering = false,
                Font = fonts.Body,
                ForeColor = UiTheme.PrimaryTextColor,
                BackColor = UiTheme.CardBackColor,
                AccessibleName = "截图模式：仅屏幕拷贝"
            };
            ModeAutoRadio.CheckedChanged += delegate
            {
                if (!_suppressEvents && ModeAutoRadio.Checked && CaptureModeChanged != null)
                    CaptureModeChanged(CaptureMode.Auto);
            };
            ModePrintWindowRadio.CheckedChanged += delegate
            {
                if (!_suppressEvents && ModePrintWindowRadio.Checked && CaptureModeChanged != null)
                    CaptureModeChanged(CaptureMode.PrintWindowOnly);
            };
            ModeBitBltRadio.CheckedChanged += delegate
            {
                if (!_suppressEvents && ModeBitBltRadio.Checked && CaptureModeChanged != null)
                    CaptureModeChanged(CaptureMode.BitBltOnly);
            };

            // 扁平直接挂在滚动容器上（仅模式组使用轻量无边框 Panel 隔离互斥单选）
            var modeGroupHost = new Panel
            {
                BackColor = UiTheme.CardBackColor,
                AutoScroll = false
            };
            modeGroupHost.Controls.Add(ModeAutoRadio);
            modeGroupHost.Controls.Add(ModePrintWindowRadio);
            modeGroupHost.Controls.Add(ModeBitBltRadio);
            _modeGroupHost = modeGroupHost;

            Controls.Add(_titleLabel);
            Controls.Add(_rootCaption);
            Controls.Add(RootPathTextBox);
            Controls.Add(ChangeRootButton);
            Controls.Add(RootStatusLabel);
            Controls.Add(_usbCaption);
            Controls.Add(UsbRootPathTextBox);
            Controls.Add(UsbSelectButton);
            Controls.Add(UsbClearButton);
            Controls.Add(_patternCaption);
            Controls.Add(FolderPatternTextBox);
            Controls.Add(_patternHelp);
            Controls.Add(_previewCaption);
            Controls.Add(FolderPreviewTextBox);
            Controls.Add(AutoClearCheckBox);
            Controls.Add(PrivacyModeCheckBox);
            Controls.Add(ReduceMotionCheckBox);
            Controls.Add(_scaleCaption);
            Controls.Add(UiScaleComboBox);
            Controls.Add(PlanModeCheckBox);
            Controls.Add(_hideTitle);
            Controls.Add(HideVisitedTrueRadio);
            Controls.Add(HideVisitedFalseRadio);
            Controls.Add(_modeGroupHost);

            _previewDebounceTimer = new Timer { Interval = 80 };
            _previewDebounceTimer.Tick += delegate
            {
                _previewDebounceTimer.Stop();
                ApplyPreviewNow(_pendingPreviewRoot, _pendingPreviewPattern);
            };

            SizeChanged += delegate { PerformFlatLayout(false); };
            Scroll += delegate { Invalidate(false); };
        }

        private readonly Panel _modeGroupHost;

        public StorageLayout StorageLayoutEngine
        {
            get { return _layout; }
        }

        public void UpdateMetrics(WindowMetrics metrics)
        {
            if (metrics == null) return;
            _metrics = metrics;
            _layout.Invalidate();
            PerformFlatLayout(true);
        }

        public int ContentVersion
        {
            get { return _contentVersion; }
        }

        public void SetRootStatus(bool visible, string text, Color color)
        {
            string nextText = text ?? string.Empty;
            bool visChanged = _statusVisible != visible;
            bool textChanged = !string.Equals(RootStatusLabel.Text, nextText, StringComparison.Ordinal);
            _statusVisible = visible;
            if (textChanged)
                RootStatusLabel.Text = nextText;
            if (RootStatusLabel.ForeColor != color)
                RootStatusLabel.ForeColor = color;
            // P1-02：直接显式赋值 Visible，绝不依赖读取继承 Visible 做条件比较
            RootStatusLabel.Visible = visible;
            // P2-02：同一可见状态下提示文字变更亦递增内容版本，防止布局高度缓存陈旧
            if (visChanged || (visible && textChanged))
            {
                _contentVersion++;
                PerformFlatLayout(false);
                Invalidate(true);
            }
        }

        public void SyncFromDraft(SettingsDraft draft, bool rootStatusVisible, string rootStatusText, Color rootStatusColor)
        {
            if (draft == null) return;
            _suppressEvents = true;
            try
            {
                RootPathTextBox.Text = draft.RootPath ?? string.Empty;
                UsbRootPathTextBox.Text = draft.UsbSyncRootPath ?? string.Empty;
                if (_toolTip != null)
                {
                    _toolTip.SetToolTip(RootPathTextBox, RootPathTextBox.Text);
                    _toolTip.SetToolTip(UsbRootPathTextBox, UsbRootPathTextBox.Text);
                }
                FolderPatternTextBox.Text = FolderNamePattern.Normalize(draft.FolderPattern);
                AutoClearCheckBox.Checked = draft.AutoClearClipboard;
                PrivacyModeCheckBox.Checked = draft.PrivacyMode;
                ReduceMotionCheckBox.Checked = draft.ReduceMotion;
                UiScaleComboBox.SelectedIndex = UiScale.IndexForPercent(draft.UiScalePercent);
                PlanModeCheckBox.Checked = draft.PlanModeEnabled;
                HideVisitedTrueRadio.Checked = draft.HideVisitedDevices;
                HideVisitedFalseRadio.Checked = !draft.HideVisitedDevices;
                ModeAutoRadio.Checked = draft.CaptureMode == CaptureMode.Auto;
                ModePrintWindowRadio.Checked = draft.CaptureMode == CaptureMode.PrintWindowOnly;
                ModeBitBltRadio.Checked = draft.CaptureMode == CaptureMode.BitBltOnly;

                _pendingPreviewRoot = draft.RootPath;
                _pendingPreviewPattern = draft.FolderPattern;
                ApplyPreviewNow(draft.RootPath, draft.FolderPattern);
                SetRootStatus(rootStatusVisible, rootStatusText, rootStatusColor);
            }
            finally
            {
                _suppressEvents = false;
            }
        }

        public void SchedulePreviewRefresh(string rootPath, string pattern)
        {
            _pendingPreviewRoot = rootPath;
            _pendingPreviewPattern = pattern;
            _previewDebounceTimer.Stop();
            _previewDebounceTimer.Start();
        }

        public void FlushPreview()
        {
            _previewDebounceTimer.Stop();
            ApplyPreviewNow(_pendingPreviewRoot, _pendingPreviewPattern);
        }

        private void ApplyPreviewNow(string rootPath, string pattern)
        {
            string normalized = FolderNamePattern.Normalize(pattern);
            string folder = FolderNamePattern.Format(normalized, DateTime.Now);
            string preview = string.IsNullOrEmpty(rootPath)
                ? folder + "（未设置根目录）"
                : Path.Combine(rootPath, folder);
            if (!string.Equals(FolderPreviewTextBox.Text, preview, StringComparison.Ordinal))
            {
                FolderPreviewTextBox.Text = preview;
                if (_toolTip != null)
                    _toolTip.SetToolTip(FolderPreviewTextBox, preview);
            }
        }

        public void PerformFlatLayout(bool force)
        {
            if (IsDisposed || ClientSize.Width <= 0)
                return;
            if (_isLayingOut)
            {
                _relayoutPending = true;
                return;
            }
            _isLayingOut = true;
            try
            {
                do
                {
                    _relayoutPending = false;
                    ApplyFlatLayoutOnce(force);
                    force = false;
                } while (_relayoutPending && !IsDisposed);
            }
            finally
            {
                _isLayingOut = false;
            }
        }

        private void ApplyFlatLayoutOnce(bool force)
        {
            if (force)
                _layout.Invalidate();

            int w = ClientSize.Width;
            int h = ClientSize.Height;
            var cacheKey = new StorageLayoutKey
            {
                ClientWidth = w,
                ClientHeight = h,
                DpiRounded = (int)Math.Round(_metrics.Dpi),
                ScalePercent = _metrics.UserScalePercent,
                ContentVersion = _contentVersion,
                StatusVisible = _statusVisible
            };
            StorageLayoutResult res;
            if (!force && _layout.TryGetCached(cacheKey, out res))
            {
                _lastLayout = res;
                ApplyLayoutPositions(res);
                return;
            }

            UiTheme.UiFontSet fonts = UiTheme.GetFonts(_metrics.Scale);
            int statusH = _statusVisible
                ? TextMetrics.MeasureWrappedHeight(RootStatusLabel.Text, fonts.Small, Math.Max(160, w - _metrics.Px(72)), _metrics.Px(18))
                : 0;

            var input = new StorageLayoutInput
            {
                ClientWidth = w,
                ClientHeight = h,
                Metrics = _metrics,
                ScrollBarWidth = SystemInformation.VerticalScrollBarWidth,
                ContentVersion = _contentVersion,
                StatusVisible = _statusVisible,
                StatusWrappedHeight = statusH,
                InputHeight = Math.Max(_metrics.Px(26), RootPathTextBox.PreferredHeight),
                LabelWidth = Math.Max(_metrics.Px(96), TextMetrics.MeasureSingleLine("当前路径预览", fonts.Body).Width + _metrics.Px(6)),
                ChangeBtnSize = TextMetrics.MeasureButtonSize("更改…", fonts.Body, _metrics, false),
                UsbSelectBtnSize = TextMetrics.MeasureButtonSize("选择…", fonts.Body, _metrics, false),
                UsbClearBtnSize = TextMetrics.MeasureButtonSize("清除", fonts.Body, _metrics, false),
                AutoClearSize = new Size(0, TextMetrics.MeasureSingleLine(AutoClearCheckBox.Text, fonts.Body).Height + _metrics.Px(6)),
                PrivacyModeSize = new Size(0, TextMetrics.MeasureSingleLine(PrivacyModeCheckBox.Text, fonts.Body).Height + _metrics.Px(6)),
                ReduceMotionSize = new Size(0, TextMetrics.MeasureSingleLine(ReduceMotionCheckBox.Text, fonts.Body).Height + _metrics.Px(6)),
                PlanModeSize = new Size(0, TextMetrics.MeasureSingleLine(PlanModeCheckBox.Text, fonts.Body).Height + _metrics.Px(6)),
                HideTrueSize = new Size(0, TextMetrics.MeasureSingleLine(HideVisitedTrueRadio.Text, fonts.Body).Height + _metrics.Px(6)),
                HideFalseSize = new Size(0, TextMetrics.MeasureSingleLine(HideVisitedFalseRadio.Text, fonts.Body).Height + _metrics.Px(6)),
                ModeAutoSize = new Size(TextMetrics.MeasureSingleLine(ModeAutoRadio.Text, fonts.Body).Width + _metrics.Px(28), _metrics.Px(24)),
                ModePrintWindowSize = new Size(TextMetrics.MeasureSingleLine(ModePrintWindowRadio.Text, fonts.Body).Width + _metrics.Px(28), _metrics.Px(24)),
                ModeBitBltSize = new Size(TextMetrics.MeasureSingleLine(ModeBitBltRadio.Text, fonts.Body).Width + _metrics.Px(28), _metrics.Px(24))
            };

            res = _layout.Measure(input);
            _lastLayout = res;
            ApplyLayoutPositions(res);
        }

        private void ApplyLayoutPositions(StorageLayoutResult res)
        {
            int ox = AutoScrollPosition.X;
            int oy = AutoScrollPosition.Y;

            SuspendLayout();
            try
            {
                SetBoundsOffset(_titleLabel, res.TitleBounds, ox, oy);
                SetBoundsOffset(_rootCaption, res.RootCaptionBounds, ox, oy);
                SetBoundsOffset(RootPathTextBox, res.RootBoxBounds, ox, oy);
                SetBoundsOffset(ChangeRootButton, res.ChangeBtnBounds, ox, oy);
                if (_statusVisible)
                    SetBoundsOffset(RootStatusLabel, res.RootStatusBounds, ox, oy);

                SetBoundsOffset(_usbCaption, res.UsbCaptionBounds, ox, oy);
                SetBoundsOffset(UsbRootPathTextBox, res.UsbBoxBounds, ox, oy);
                SetBoundsOffset(UsbSelectButton, res.UsbSelectBtnBounds, ox, oy);
                SetBoundsOffset(UsbClearButton, res.UsbClearBtnBounds, ox, oy);

                SetBoundsOffset(_patternCaption, res.PatternCaptionBounds, ox, oy);
                SetBoundsOffset(FolderPatternTextBox, res.PatternBoxBounds, ox, oy);
                SetBoundsOffset(_patternHelp, res.PatternHelpBounds, ox, oy);

                SetBoundsOffset(_previewCaption, res.PreviewCaptionBounds, ox, oy);
                SetBoundsOffset(FolderPreviewTextBox, res.PreviewBoxBounds, ox, oy);

                SetBoundsOffset(AutoClearCheckBox, res.AutoClearBounds, ox, oy);
                SetBoundsOffset(PrivacyModeCheckBox, res.PrivacyModeBounds, ox, oy);
                SetBoundsOffset(ReduceMotionCheckBox, res.ReduceMotionBounds, ox, oy);
                SetBoundsOffset(_scaleCaption, res.ScaleCaptionBounds, ox, oy);
                SetBoundsOffset(UiScaleComboBox, res.ScaleComboBounds, ox, oy);

                SetBoundsOffset(PlanModeCheckBox, res.PlanModeBounds, ox, oy);
                SetBoundsOffset(_hideTitle, res.HideTitleBounds, ox, oy);
                SetBoundsOffset(HideVisitedTrueRadio, res.HideTrueBounds, ox, oy);
                SetBoundsOffset(HideVisitedFalseRadio, res.HideFalseBounds, ox, oy);

                Rectangle modeHostRect = new Rectangle(
                    res.ModeCardBounds.X + _metrics.Px(14),
                    res.ModeAutoBounds.Y,
                    Math.Max(1, res.ModeCardBounds.Width - _metrics.Px(28)),
                    Math.Max(1, res.ModeBitBltBounds.Bottom - res.ModeAutoBounds.Y));
                SetBoundsOffset(_modeGroupHost, modeHostRect, ox, oy);
                SetBoundsIfChanged(ModeAutoRadio, new Rectangle(res.ModeAutoBounds.X - modeHostRect.X, res.ModeAutoBounds.Y - modeHostRect.Y, res.ModeAutoBounds.Width, res.ModeAutoBounds.Height));
                SetBoundsIfChanged(ModePrintWindowRadio, new Rectangle(res.ModePrintWindowBounds.X - modeHostRect.X, res.ModePrintWindowBounds.Y - modeHostRect.Y, res.ModePrintWindowBounds.Width, res.ModePrintWindowBounds.Height));
                SetBoundsIfChanged(ModeBitBltRadio, new Rectangle(res.ModeBitBltBounds.X - modeHostRect.X, res.ModeBitBltBounds.Y - modeHostRect.Y, res.ModeBitBltBounds.Width, res.ModeBitBltBounds.Height));

                Size minSize = new Size(0, res.TotalContentHeight);
                if (AutoScrollMinSize != minSize)
                    AutoScrollMinSize = minSize;
            }
            finally
            {
                ResumeLayout(false);
            }
            Invalidate(false);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            StorageLayoutResult res = _lastLayout;
            if (res == null) return;
            int ox = AutoScrollPosition.X;
            int oy = AutoScrollPosition.Y;
            UiTheme.UiFontSet fonts = UiTheme.GetFonts(_metrics.Scale);
            using (var cardBrush = new SolidBrush(UiTheme.EffectiveCardBack))
            using (var borderPen = new Pen(UiTheme.EffectiveBorder, 1f))
            {
                DrawCard(e.Graphics, res.StorageCardBounds, res.StorageCardHeadingBounds, "存储与界面", fonts.BodyBold, cardBrush, borderPen, ox, oy);
                DrawCard(e.Graphics, res.PlanCardBounds, res.PlanCardHeadingBounds, "巡检计划", fonts.BodyBold, cardBrush, borderPen, ox, oy);
                DrawCard(e.Graphics, res.ModeCardBounds, res.ModeCardHeadingBounds, "截图模式", fonts.BodyBold, cardBrush, borderPen, ox, oy);
            }
        }

        private static void DrawCard(Graphics g, Rectangle card, Rectangle headingRect, string heading, Font font, Brush fill, Pen border, int ox, int oy)
        {
            var r = new Rectangle(card.X + ox, card.Y + oy, card.Width, card.Height);
            if (r.Width <= 1 || r.Height <= 1) return;
            g.FillRectangle(fill, r);
            g.DrawRectangle(border, r.X, r.Y, r.Width - 1, r.Height - 1);
            var hr = new Rectangle(headingRect.X + ox, headingRect.Y + oy, headingRect.Width, headingRect.Height);
            TextMetrics.DrawSingleLine(g, heading, font, hr, UiTheme.EffectivePrimaryText, TextFormatFlags.Left);
        }

        private static void SetBoundsOffset(Control control, Rectangle rect, int ox, int oy)
        {
            if (control == null || rect.IsEmpty) return;
            SetBoundsIfChanged(control, new Rectangle(rect.X + ox, rect.Y + oy, rect.Width, rect.Height));
        }

        private static void SetBoundsIfChanged(Control control, Rectangle target)
        {
            if (control == null) return;
            if (control.Bounds != target)
                control.Bounds = target;
        }

        private static Label MakeCaption(string text, Font font)
        {
            return new Label
            {
                Text = text,
                Font = font,
                ForeColor = UiTheme.SecondaryTextColor,
                BackColor = UiTheme.CardBackColor,
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleLeft
            };
        }

        private static Button MakeActionButton(string text, Font font, string accessibleName)
        {
            var btn = UiTheme.SecondaryButton(text);
            btn.Font = font;
            btn.UseCompatibleTextRendering = false;
            btn.Margin = new Padding(0);
            btn.AccessibleName = accessibleName;
            return btn;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _previewDebounceTimer.Stop();
                _previewDebounceTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
