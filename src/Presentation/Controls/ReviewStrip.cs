using System;
using System.Drawing;
using System.Windows.Forms;
using InspectionWidget.Presentation.Layout;
using InspectionWidget.Presentation.Visual;

namespace InspectionWidget.Presentation.Controls
{
    /// <summary>
    /// 8 秒非抢焦点即时回看条（P1-04 / P1-05）：
    /// - 按 (CaptureId, Revision, Generation) 绑定当前显示项与异步缩略图回调，彻底消除错图/滞留；
    /// - 父窗隐藏时自动暂停倒计时，恢复显示后接续；
    /// - 使用 VectorIcons 绘制关闭与操作图标（消除粗糙字符 ×）；
    /// - 鼠标悬停或键盘聚焦期间暂停倒计时；不抢夺外部前台窗口焦点。
    /// </summary>
    public sealed class ReviewStrip : Panel, ISelfScaledLayout
    {
        public const int DefaultDurationMs = 8000;

        private readonly PictureBox _thumbBox;
        private readonly Label _titleLabel;
        private readonly Label _metaLabel;
        private readonly Button _viewButton;
        private readonly Button _recaptureButton;
        private readonly Button _unmarkButton;
        private readonly Button _closeButton;
        private readonly Timer _countdownTimer;

        private int _remainingMs;
        private bool _hovered;
        private bool _pausedByHost;
        private bool _privacyMode;
        private string _currentPath;
        private string _currentDevice;
        private string _currentCaptureId;
        private int _currentRevision;
        private int _generation;
        private WindowMetrics _metrics;
        private Bitmap _ownedThumb;
        private AnimationScheduler _hostAnimations;
        private int _restingTop;

        public event Action<string> ViewRequested;
        public event Action<string> RecaptureRequested;
        public event Action<string> UnmarkRequested;
        public event Action Dismissed;

        public string CurrentCaptureId { get { return _currentCaptureId; } }
        public int CurrentRevision { get { return _currentRevision; } }
        public int Generation { get { return _generation; } }
        public int RemainingMs { get { return _remainingMs; } }
        public string CurrentDevice { get { return _currentDevice; } }

        public void AttachAnimationScheduler(AnimationScheduler scheduler)
        {
            _hostAnimations = scheduler;
        }

        public void SetRestingTop(int top)
        {
            _restingTop = top;
        }

        /// <summary>供测试以确定性步进验证 8 秒倒计时到期自动收起（无需真实 Sleep 8 秒）。</summary>
        public void AdvanceCountdown(int elapsedMs)
        {
            if (!Visible || IsCountdownPaused || elapsedMs <= 0)
                return;
            _remainingMs -= elapsedMs;
            if (_remainingMs <= 0)
                Dismiss(true);
            else
                Invalidate(new Rectangle(0, Math.Max(0, Height - 3), Width, 3));
        }

        public bool IsCountdownPaused
        {
            get { return _pausedByHost || _hovered || ContainsFocus; }
        }

        public bool PrivacyMode
        {
            get { return _privacyMode; }
            set
            {
                _privacyMode = value;
                if (value && _ownedThumb != null)
                {
                    _thumbBox.Image = null;
                    _ownedThumb.Dispose();
                    _ownedThumb = null;
                }
                _thumbBox.Visible = !value && _ownedThumb != null;
                PerformStripLayout();
                Invalidate();
            }
        }

        public ReviewStrip(WindowMetrics metrics)
        {
            _metrics = metrics ?? WindowMetrics.FromDpi(96, 100);
            DoubleBuffered = true;
            Visible = false;
            BackColor = UiTheme.IsHighContrast() ? UiTheme.EffectiveCardBack : UiTheme.SuccessSoftColor;
            AccessibleName = "最近截图即时回看条";

            UiTheme.UiFontSet fonts = UiTheme.GetFonts(_metrics.Scale);

            _thumbBox = new PictureBox
            {
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = UiTheme.EffectiveCardBack,
                BorderStyle = BorderStyle.FixedSingle,
                AccessibleName = "最近截图缩略图"
            };
            _titleLabel = new Label
            {
                AutoSize = false,
                AutoEllipsis = true,
                Font = fonts.SmallBold,
                ForeColor = UiTheme.EffectivePrimaryText,
                BackColor = Color.Transparent,
                TextAlign = ContentAlignment.MiddleLeft
            };
            _metaLabel = new Label
            {
                AutoSize = false,
                AutoEllipsis = true,
                Font = fonts.Small,
                ForeColor = UiTheme.EffectiveSecondaryText,
                BackColor = Color.Transparent,
                TextAlign = ContentAlignment.MiddleLeft
            };

            _viewButton = MakeButton("查看", fonts.Small, "查看刚保存的截图");
            _viewButton.Click += delegate
            {
                if (ViewRequested != null && !string.IsNullOrEmpty(_currentPath))
                    ViewRequested(_currentPath);
            };
            _recaptureButton = MakeIconButton("重截", fonts.Small, "原位重新截取此设备（Ctrl+Z）", VectorIconKind.Refresh, UiTheme.EffectiveAccent);
            _recaptureButton.ForeColor = UiTheme.EffectiveAccent;
            _recaptureButton.Click += delegate
            {
                if (RecaptureRequested != null && !string.IsNullOrEmpty(_currentDevice))
                    RecaptureRequested(_currentDevice);
            };
            _unmarkButton = MakeButton("撤销", fonts.Small, "撤销此设备已点标记");
            _unmarkButton.ForeColor = UiTheme.IsHighContrast() ? UiTheme.EffectivePrimaryText : UiTheme.ErrorColor;
            _unmarkButton.Click += delegate
            {
                if (UnmarkRequested != null && !string.IsNullOrEmpty(_currentDevice))
                    UnmarkRequested(_currentDevice);
            };
            _closeButton = MakeButton(string.Empty, fonts.Small, "收起回看条");
            _closeButton.Paint += delegate(object sender, PaintEventArgs e)
            {
                var btn = (Button)sender;
                int s = Math.Max(10, Math.Min(btn.Width, btn.Height) - _metrics.Px(12));
                var rect = new Rectangle((btn.Width - s) / 2, (btn.Height - s) / 2, s, s);
                VectorIcons.Draw(e.Graphics, VectorIconKind.Close, rect, UiTheme.EffectiveSecondaryText, 1.6f);
            };
            _closeButton.Click += delegate { Dismiss(true); };

            Controls.Add(_thumbBox);
            Controls.Add(_titleLabel);
            Controls.Add(_metaLabel);
            Controls.Add(_viewButton);
            Controls.Add(_recaptureButton);
            Controls.Add(_unmarkButton);
            Controls.Add(_closeButton);

            WireHover(this);
            WireHover(_thumbBox);
            WireHover(_titleLabel);
            WireHover(_metaLabel);
            WireHover(_viewButton);
            WireHover(_recaptureButton);
            WireHover(_unmarkButton);
            WireHover(_closeButton);

            _countdownTimer = new Timer { Interval = 200 };
            _countdownTimer.Tick += delegate
            {
                if (!Visible)
                {
                    _countdownTimer.Stop();
                    return;
                }
                if (IsCountdownPaused)
                    return;
                _remainingMs -= _countdownTimer.Interval;
                if (_remainingMs <= 0)
                    Dismiss(true);
                else
                    Invalidate(new Rectangle(0, Math.Max(0, Height - 3), Width, 3));
            };

            SizeChanged += delegate { PerformStripLayout(); };
        }

        private void WireHover(Control c)
        {
            c.MouseEnter += delegate { _hovered = true; };
            c.MouseLeave += delegate
            {
                try
                {
                    if (!ClientRectangle.Contains(PointToClient(Cursor.Position)))
                        _hovered = false;
                }
                catch
                {
                    _hovered = false;
                }
            };
        }

        public void ShowCapture(string deviceName, string filePath, bool isStaged, Bitmap thumbnail)
        {
            ShowCapture(deviceName, filePath, null, 0, isStaged, thumbnail);
        }

        public int ShowCapture(string deviceName, string filePath, string captureId, int revision, bool isStaged, Bitmap thumbnail)
        {
            if (_hostAnimations != null)
                _hostAnimations.Cancel("review-strip-out");
            _generation++;
            _currentDevice = deviceName ?? string.Empty;
            _currentPath = filePath ?? string.Empty;
            _currentCaptureId = captureId ?? string.Empty;
            _currentRevision = revision;
            _pausedByHost = false;
            _titleLabel.Text = "已保存：" + _currentDevice;
            _metaLabel.Text = isStaged ? "已暂存（待核对） · Ctrl+Z 原位重截" : "Ctrl+Z 原位重截 · Esc 收起";
            SetThumbnail(thumbnail);
            _remainingMs = DefaultDurationMs;
            Visible = true;
            PerformStripLayout();
            _countdownTimer.Start();
            Invalidate();
            return _generation;
        }

        public bool MatchesToken(string captureId, int revision, int generation)
        {
            return Visible
                && _generation == generation
                && _currentRevision == revision
                && string.Equals(_currentCaptureId ?? string.Empty, captureId ?? string.Empty, StringComparison.Ordinal);
        }

        public void SetHostPaused(bool paused)
        {
            _pausedByHost = paused;
            if (!paused && Visible && _remainingMs > 0 && !_countdownTimer.Enabled)
                _countdownTimer.Start();
        }

        public void SetThumbnail(Bitmap thumbnail)
        {
            if (_ownedThumb != null)
            {
                _thumbBox.Image = null;
                _ownedThumb.Dispose();
                _ownedThumb = null;
            }
            if (!_privacyMode && thumbnail != null)
            {
                _ownedThumb = thumbnail;
                _thumbBox.Image = _ownedThumb;
                _thumbBox.Visible = true;
            }
            else
            {
                if (thumbnail != null) thumbnail.Dispose();
                _thumbBox.Visible = false;
            }
            PerformStripLayout();
        }

        public void UpdateMetrics(WindowMetrics metrics)
        {
            if (metrics == null) return;
            _metrics = metrics;
            UiTheme.UiFontSet fonts = UiTheme.GetFonts(_metrics.Scale);
            _titleLabel.Font = fonts.SmallBold;
            _metaLabel.Font = fonts.Small;
            _viewButton.Font = fonts.Small;
            _recaptureButton.Font = fonts.Small;
            _unmarkButton.Font = fonts.Small;
            _closeButton.Font = fonts.Small;
            PerformStripLayout();
        }

        public int ComputeDesiredHeight(int width)
        {
            UiTheme.UiFontSet fonts = UiTheme.GetFonts(_metrics.Scale);
            int btnH = Math.Max(_metrics.CompactButtonHeight, TextMetrics.MeasureButtonSize("重截", fonts.Small, _metrics, true, 1, _metrics.Px(14), 0).Height);
            int textH = _metrics.Px(18) * 2 + _metrics.Px(4);
            return Math.Max(_metrics.Px(76), _metrics.Px(8) + textH + _metrics.Px(6) + btnH + _metrics.Px(8));
        }

        public void Dismiss()
        {
            Dismiss(false);
        }

        public void Dismiss(bool animated)
        {
            _generation++;
            int dismissGen = _generation;
            _pausedByHost = false;
            _countdownTimer.Stop();
            if (animated && Visible && _hostAnimations != null && !_hostAnimations.ReduceMotion)
            {
                _hostAnimations.Cancel("review-strip-in");
                int startTop = Top;
                int endTop = (_restingTop > 0 ? _restingTop : startTop) + _metrics.Px(10);
                _hostAnimations.Animate(
                    "review-strip-out",
                    startTop,
                    endTop,
                    AnimationScheduler.StripOutMs,
                    delegate(double y)
                    {
                        if (!IsDisposed && _generation == dismissGen)
                            Top = (int)Math.Round(y);
                    },
                    delegate
                    {
                        if (!IsDisposed && _generation == dismissGen)
                            FinalizeDismiss();
                    });
                return;
            }
            FinalizeDismiss();
        }

        private void FinalizeDismiss()
        {
            Visible = false;
            _currentDevice = string.Empty;
            _currentPath = string.Empty;
            _currentCaptureId = string.Empty;
            _currentRevision = 0;
            SetThumbnail(null);
            if (Dismissed != null)
                Dismissed();
        }

        private void PerformStripLayout()
        {
            if (Width <= 0 || Height <= 0) return;
            UiTheme.UiFontSet fonts = UiTheme.GetFonts(_metrics.Scale);
            int pad = _metrics.Px(8);
            int gap = _metrics.Px(6);
            int closeSize = Math.Max(_metrics.CompactButtonHeight, _metrics.Px(28));
            int iconExtra = _metrics.Px(14);
            int btnH = Math.Max(_metrics.CompactButtonHeight, TextMetrics.MeasureButtonSize("撤销", fonts.Small, _metrics, true).Height);

            int textX = pad;
            if (!_privacyMode && _ownedThumb != null)
            {
                int thumbSize = Math.Max(_metrics.Px(44), Math.Min(_metrics.Px(56), Height - pad * 2));
                _thumbBox.Bounds = new Rectangle(pad, (Height - thumbSize) / 2, thumbSize, thumbSize);
                textX = _thumbBox.Right + _metrics.Px(8);
            }

            _closeButton.Bounds = new Rectangle(Width - pad - closeSize, pad, closeSize, closeSize);
            int textW = Math.Max(_metrics.Px(60), _closeButton.Left - textX - gap);
            _titleLabel.Bounds = new Rectangle(textX, pad, textW, _metrics.Px(18));
            _metaLabel.Bounds = new Rectangle(textX, _titleLabel.Bottom + _metrics.Px(2), textW, _metrics.Px(16));

            int btnY = Height - pad - btnH;
            int wView = TextMetrics.MeasureButtonSize("查看", fonts.Small, _metrics, true).Width;
            int wRecap = TextMetrics.MeasureButtonSize("重截", fonts.Small, _metrics, true, 1, iconExtra, 0).Width;
            int wUnmark = TextMetrics.MeasureButtonSize("撤销", fonts.Small, _metrics, true).Width;

            _viewButton.Bounds = new Rectangle(textX, btnY, wView, btnH);
            _recaptureButton.Bounds = new Rectangle(_viewButton.Right + gap, btnY, wRecap, btnH);
            _unmarkButton.Bounds = new Rectangle(_recaptureButton.Right + gap, btnY, wUnmark, btnH);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Width <= 1 || Height <= 1) return;
            using (var pen = new Pen(UiTheme.IsHighContrast() ? UiTheme.EffectiveBorder : UiTheme.SuccessBorderColor, 1f))
            {
                e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            }
            if (_remainingMs > 0)
            {
                double ratio = Math.Max(0.0, Math.Min(1.0, _remainingMs / (double)DefaultDurationMs));
                int barW = (int)Math.Round(Width * ratio);
                using (var brush = new SolidBrush(UiTheme.IsHighContrast() ? UiTheme.EffectiveAccent : UiTheme.SuccessColor))
                {
                    e.Graphics.FillRectangle(brush, 0, Height - 2, barW, 2);
                }
            }
        }

        private static Button MakeButton(string text, Font font, string accessibleName)
        {
            var btn = new Button
            {
                Text = text,
                Font = font,
                FlatStyle = FlatStyle.Flat,
                UseCompatibleTextRendering = false,
                BackColor = UiTheme.EffectiveCardBack,
                ForeColor = UiTheme.EffectivePrimaryText,
                Cursor = Cursors.Hand,
                AccessibleName = accessibleName
            };
            btn.FlatAppearance.BorderColor = UiTheme.EffectiveBorder;
            btn.FlatAppearance.BorderSize = 1;
            return btn;
        }

        private Button MakeIconButton(string text, Font font, string accessibleName, VectorIconKind kind, Color iconColor)
        {
            var btn = MakeButton(text, font, accessibleName);
            btn.Padding = new Padding(_metrics.Px(14), 0, 0, 0);
            btn.TextAlign = ContentAlignment.MiddleCenter;
            btn.Paint += delegate(object sender, PaintEventArgs e)
            {
                var b = (Button)sender;
                int s = Math.Max(11, _metrics.Px(12));
                var r = new Rectangle(_metrics.Px(6), (b.Height - s) / 2, s, s);
                VectorIcons.Draw(e.Graphics, kind, r, iconColor, 1.5f);
            };
            return btn;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _countdownTimer.Stop();
                _countdownTimer.Dispose();
                if (_ownedThumb != null)
                {
                    _thumbBox.Image = null;
                    _ownedThumb.Dispose();
                    _ownedThumb = null;
                }
            }
            base.Dispose(disposing);
        }
    }
}
