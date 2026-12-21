using System;
using System.Drawing;
using System.Windows.Forms;
using InspectionWidget.Presentation.Layout;

namespace InspectionWidget.Presentation.Controls
{
    /// <summary>
    /// 8 秒非抢焦点即时回看条：
    /// 截图提交成功后内嵌展示设备名、缩略图（隐私模式隐藏）、暂存标记及「查看」「重截」「撤销已点」。
    /// 鼠标悬停或键盘聚焦期间暂停倒计时；不抢夺外部前台窗口焦点。
    /// </summary>
    public sealed class ReviewStrip : Panel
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
        private bool _privacyMode;
        private string _currentPath;
        private string _currentDevice;
        private WindowMetrics _metrics;
        private Bitmap _ownedThumb;

        public event Action<string> ViewRequested;
        public event Action<string> RecaptureRequested;
        public event Action<string> UnmarkRequested;
        public event Action Dismissed;

        public bool IsCountdownPaused
        {
            get { return _hovered || ContainsFocus; }
        }

        public bool PrivacyMode
        {
            get { return _privacyMode; }
            set
            {
                _privacyMode = value;
                _thumbBox.Visible = !value;
                PerformStripLayout();
                Invalidate();
            }
        }

        public ReviewStrip(WindowMetrics metrics)
        {
            _metrics = metrics ?? WindowMetrics.FromDpi(96, 100);
            DoubleBuffered = true;
            Visible = false;
            BackColor = UiTheme.SuccessSoftColor;
            AccessibleName = "最近截图即时回看条";

            UiTheme.UiFontSet fonts = UiTheme.GetFonts(_metrics.Scale);

            _thumbBox = new PictureBox
            {
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = UiTheme.CardBackColor,
                BorderStyle = BorderStyle.FixedSingle,
                AccessibleName = "最近截图缩略图"
            };
            _titleLabel = new Label
            {
                AutoSize = false,
                AutoEllipsis = true,
                Font = fonts.SmallBold,
                ForeColor = UiTheme.PrimaryTextColor,
                BackColor = Color.Transparent,
                TextAlign = ContentAlignment.MiddleLeft
            };
            _metaLabel = new Label
            {
                AutoSize = false,
                AutoEllipsis = true,
                Font = fonts.Small,
                ForeColor = UiTheme.SecondaryTextColor,
                BackColor = Color.Transparent,
                TextAlign = ContentAlignment.MiddleLeft
            };

            _viewButton = MakeButton("查看", fonts.Small, "查看刚保存的截图");
            _viewButton.Click += delegate { if (ViewRequested != null && !string.IsNullOrEmpty(_currentPath)) ViewRequested(_currentPath); };
            _recaptureButton = MakeButton("重截", fonts.Small, "重新截取此设备（Ctrl+Z）");
            _recaptureButton.ForeColor = UiTheme.AccentColor;
            _recaptureButton.Click += delegate { if (RecaptureRequested != null && !string.IsNullOrEmpty(_currentDevice)) RecaptureRequested(_currentDevice); };
            _unmarkButton = MakeButton("撤销", fonts.Small, "撤销此设备已点标记");
            _unmarkButton.ForeColor = UiTheme.ErrorColor;
            _unmarkButton.Click += delegate { if (UnmarkRequested != null && !string.IsNullOrEmpty(_currentDevice)) UnmarkRequested(_currentDevice); };
            _closeButton = MakeButton("×", fonts.Small, "收起回看条");
            _closeButton.Click += delegate { Dismiss(); };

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
                    Dismiss();
                else
                    Invalidate();
            };

            SizeChanged += delegate { PerformStripLayout(); };
        }

        private void WireHover(Control c)
        {
            c.MouseEnter += delegate { _hovered = true; };
            c.MouseLeave += delegate
            {
                if (!ClientRectangle.Contains(PointToClient(Cursor.Position)))
                    _hovered = false;
            };
        }

        public void ShowCapture(string deviceName, string filePath, bool isStaged, Bitmap thumbnail)
        {
            _currentDevice = deviceName ?? string.Empty;
            _currentPath = filePath ?? string.Empty;
            _titleLabel.Text = "已保存：" + _currentDevice;
            _metaLabel.Text = isStaged ? "已暂存（待核对） · Ctrl+Z 重截" : "Ctrl+Z 一键重截";
            SetThumbnail(thumbnail);
            _remainingMs = DefaultDurationMs;
            Visible = true;
            PerformStripLayout();
            _countdownTimer.Start();
            Invalidate();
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
            int btnH = Math.Max(_metrics.CompactButtonHeight, TextMetrics.MeasureButtonSize("重截", fonts.Small, _metrics, true).Height);
            int textH = _metrics.Px(18) * 2 + _metrics.Px(4);
            return Math.Max(_metrics.Px(74), _metrics.Px(8) + textH + _metrics.Px(6) + btnH + _metrics.Px(8));
        }

        public void Dismiss()
        {
            _countdownTimer.Stop();
            Visible = false;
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
            int closeW = Math.Max(_metrics.CompactButtonHeight, _metrics.Px(26));
            int btnH = Math.Max(_metrics.CompactButtonHeight, TextMetrics.MeasureButtonSize("撤销", fonts.Small, _metrics, true).Height);

            int textX = pad;
            if (!_privacyMode && _ownedThumb != null)
            {
                int thumbSize = Math.Max(_metrics.Px(44), Math.Min(_metrics.Px(56), Height - pad * 2));
                _thumbBox.Bounds = new Rectangle(pad, (Height - thumbSize) / 2, thumbSize, thumbSize);
                textX = _thumbBox.Right + _metrics.Px(8);
            }

            _closeButton.Bounds = new Rectangle(Width - pad - closeW, pad, closeW, _metrics.CompactButtonHeight);
            int textW = Math.Max(_metrics.Px(60), _closeButton.Left - textX - gap);
            _titleLabel.Bounds = new Rectangle(textX, pad, textW, _metrics.Px(18));
            _metaLabel.Bounds = new Rectangle(textX, _titleLabel.Bottom + _metrics.Px(2), textW, _metrics.Px(16));

            int btnY = Height - pad - btnH;
            int wView = TextMetrics.MeasureButtonSize("查看", fonts.Small, _metrics, true).Width;
            int wRecap = TextMetrics.MeasureButtonSize("重截", fonts.Small, _metrics, true).Width;
            int wUnmark = TextMetrics.MeasureButtonSize("撤销", fonts.Small, _metrics, true).Width;

            _viewButton.Bounds = new Rectangle(textX, btnY, wView, btnH);
            _recaptureButton.Bounds = new Rectangle(_viewButton.Right + gap, btnY, wRecap, btnH);
            _unmarkButton.Bounds = new Rectangle(_recaptureButton.Right + gap, btnY, wUnmark, btnH);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Width <= 1 || Height <= 1) return;
            using (var pen = new Pen(UiTheme.SuccessBorderColor, 1f))
            {
                e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            }
            // 底部 2px 倒计时进度线
            if (_remainingMs > 0)
            {
                double ratio = Math.Max(0.0, Math.Min(1.0, _remainingMs / (double)DefaultDurationMs));
                int barW = (int)Math.Round(Width * ratio);
                using (var brush = new SolidBrush(UiTheme.SuccessColor))
                {
                    e.Graphics.FillRectangle(brush, 0, Height - 2, barW, 2);
                }
            }
        }

        private static Button MakeButton(string text, Font font, string accessibleName)
        {
            return new Button
            {
                Text = text,
                Font = font,
                FlatStyle = FlatStyle.Flat,
                UseCompatibleTextRendering = false,
                BackColor = UiTheme.CardBackColor,
                ForeColor = UiTheme.PrimaryTextColor,
                Cursor = Cursors.Hand,
                AccessibleName = accessibleName
            };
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
