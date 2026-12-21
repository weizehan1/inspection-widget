using System.Drawing;
using System.Windows.Forms;
using InspectionWidget.Presentation.Layout;

namespace InspectionWidget
{
    /// <summary>
    /// 主面板调用的缩放内置弹窗（构造前由调用方经 UiTheme.UseFontScale 对齐字体缩放）：
    /// 进度损坏恢复、重置本轮确认与全部完成询问。
    /// </summary>
    internal static class DialogCardHelper
    {
        public static Panel CreateBodyHost(Color accentStripeColor, string bodyText)
        {
            var host = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = UiTheme.PageBackColor,
                Padding = new Padding(14)
            };
            var card = new Panel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                BackColor = UiTheme.CardBackColor,
                Padding = new Padding(17, 14, 14, 14)
            };
            card.Paint += delegate(object sender, PaintEventArgs e)
            {
                var p = (Panel)sender;
                if (p.Width <= 2 || p.Height <= 2) return;
                using (var pen = new Pen(UiTheme.BorderColor, 1f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
                }
                int barW = System.Math.Max(3, p.Padding.Left / 5);
                using (var brush = new SolidBrush(accentStripeColor))
                {
                    e.Graphics.FillRectangle(brush, 0, 0, barW, p.Height);
                }
            };
            var message = new Label
            {
                Text = bodyText,
                AutoSize = true,
                Location = new Point(card.Padding.Left, card.Padding.Top),
                MaximumSize = new Size(380, 0),
                Font = UiTheme.BodyFont,
                ForeColor = UiTheme.PrimaryTextColor,
                BackColor = UiTheme.CardBackColor
            };
            card.SizeChanged += delegate
            {
                int maxW = System.Math.Max(120, card.ClientSize.Width - card.Padding.Horizontal);
                if (message.MaximumSize.Width != maxW)
                    message.MaximumSize = new Size(maxW, 0);
                message.Location = new Point(card.Padding.Left, card.Padding.Top);
            };
            card.Controls.Add(message);
            host.Controls.Add(card);
            return host;
        }

        public static FlowLayoutPanel CreateButtonDock()
        {
            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(0, 56),
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = true,
                BackColor = UiTheme.CardBackColor,
                Padding = new Padding(14, 11, 14, 11)
            };
            buttons.Paint += delegate(object sender, PaintEventArgs e)
            {
                var p = (Control)sender;
                using (var pen = new Pen(UiTheme.BorderColor, 1f))
                {
                    e.Graphics.DrawLine(pen, 0, 0, p.Width, 0);
                }
            };
            return buttons;
        }

        public static void FitButton(Button button, double scaleFactor)
        {
            if (button == null) return;
            var metrics = WindowMetrics.FromScale(scaleFactor);
            Size sz = TextMetrics.ApplyButtonMetrics(button, metrics, false);
            button.Size = sz;
            button.MinimumSize = sz;
        }
    }

    internal sealed class ProgressRecoveryDialog : Form
    {
        public ProgressRecoveryDialog(string path, string error)
        {
            Text = "巡检进度恢复";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(468, 244);
            BackColor = UiTheme.PageBackColor;
            Font = UiTheme.BodyFont;

            string body = "进度文件读取或校验失败，已暂停覆盖原文件：\n"
                + (error ?? "未知错误")
                + (string.IsNullOrEmpty(path) ? string.Empty : "\n\n文件位置：" + path)
                + "\n\n你可以先检查或替换文件后「重试读取」，或将坏原件备份后再「备份并重置」开启今日新轮。";
            var content = DialogCardHelper.CreateBodyHost(UiTheme.ErrorColor, body);
            var buttons = DialogCardHelper.CreateButtonDock();

            var keep = UiTheme.SecondaryButton("保留原件");
            keep.Margin = new Padding(0);
            keep.DialogResult = DialogResult.Cancel;
            DialogCardHelper.FitButton(keep, 1.0);
            var backupReset = UiTheme.SecondaryButton("备份并重置");
            backupReset.ForeColor = UiTheme.ErrorColor;
            backupReset.Margin = new Padding(0, 0, 8, 0);
            backupReset.DialogResult = DialogResult.Yes;
            DialogCardHelper.FitButton(backupReset, 1.0);
            var retry = UiTheme.PrimaryButton("重试读取");
            retry.Margin = new Padding(0, 0, 8, 0);
            retry.DialogResult = DialogResult.Retry;
            DialogCardHelper.FitButton(retry, 1.0);
            buttons.Controls.Add(keep);
            buttons.Controls.Add(backupReset);
            buttons.Controls.Add(retry);
            Controls.Add(content);
            Controls.Add(buttons);
            AcceptButton = retry;
            CancelButton = keep;
        }
    }

    internal sealed class ResetRoundConfirmDialog : Form
    {
        public ResetRoundConfirmDialog()
        {
            Text = "重置本轮进度";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(428, 168);
            BackColor = UiTheme.PageBackColor;
            Font = UiTheme.BodyFont;

            var content = DialogCardHelper.CreateBodyHost(
                UiTheme.ErrorColor,
                "确定清空今日“已点过”记录并重新开始本轮吗？（不会删除截图文件）");
            var buttons = DialogCardHelper.CreateButtonDock();

            var confirm = UiTheme.DangerButton("确定重置");
            confirm.Margin = new Padding(0);
            confirm.DialogResult = DialogResult.Yes;
            DialogCardHelper.FitButton(confirm, 1.0);
            var cancel = UiTheme.SecondaryButton("取消");
            cancel.Margin = new Padding(0, 0, 8, 0);
            cancel.DialogResult = DialogResult.No;
            DialogCardHelper.FitButton(cancel, 1.0);
            buttons.Controls.Add(confirm);
            buttons.Controls.Add(cancel);
            Controls.Add(content);
            Controls.Add(buttons);
            AcceptButton = cancel;
            CancelButton = cancel;
        }
    }

    internal sealed class CompletionPromptDialog : Form
    {
        public CompletionPromptDialog(bool hasPendingFailure, bool hasSavedFiles, string progressSaveError)
        {
            Text = "今日巡检进度";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(448, string.IsNullOrEmpty(progressSaveError) ? 182 : 240);
            BackColor = UiTheme.PageBackColor;
            Font = UiTheme.BodyFont;

            string body;
            Color stripe;
            if (hasPendingFailure)
            {
                stripe = UiTheme.WarningColor;
                body = "今日所有设备均已点过，但当前仍有截图尚未保存成功，请先点击底部反馈区重试。\n\n是否仍要打开巡检文件夹？";
            }
            else if (!hasSavedFiles)
            {
                stripe = UiTheme.WarningColor;
                body = "今日所有设备均已点过，但本轮尚未记录到已保存的截图文件。\n\n是否检查并打开巡检文件夹？";
            }
            else
            {
                stripe = UiTheme.SuccessColor;
                body = "今日所有设备均已点过。\n\n是否立即打开巡检文件夹？";
            }
            if (!string.IsNullOrEmpty(progressSaveError))
            {
                body += "\n\n注意：本次“不再重复提醒”标记未能写入进度文件（"
                    + progressSaveError + "），下次重启后可能再次提示。";
            }

            var content = DialogCardHelper.CreateBodyHost(stripe, body);
            var buttons = DialogCardHelper.CreateButtonDock();

            var open = UiTheme.PrimaryButton("打开文件夹");
            open.Margin = new Padding(0);
            open.DialogResult = DialogResult.Yes;
            DialogCardHelper.FitButton(open, 1.0);
            var later = UiTheme.SecondaryButton("稍后");
            later.Margin = new Padding(0, 0, 8, 0);
            later.DialogResult = DialogResult.No;
            DialogCardHelper.FitButton(later, 1.0);
            buttons.Controls.Add(open);
            buttons.Controls.Add(later);
            Controls.Add(content);
            Controls.Add(buttons);
            AcceptButton = open;
            CancelButton = later;
        }
    }

    /// <summary>撤回并移入备份区二次确认弹窗：要求用户核对并输入目标文件名确认（P0-01）。</summary>
    internal sealed class WithdrawConfirmDialog : Form
    {
        private readonly TextBox _confirmBox;
        private readonly Button _confirmButton;
        private readonly string _expectedFileName;

        public string ConfirmedFileName
        {
            get { return _confirmBox != null ? _confirmBox.Text.Trim() : string.Empty; }
        }

        public WithdrawConfirmDialog(string deviceName, string fileName)
        {
            _expectedFileName = fileName ?? string.Empty;
            Text = "撤回并移入备份区";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(468, 250);
            BackColor = UiTheme.PageBackColor;
            Font = UiTheme.BodyFont;

            var host = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = UiTheme.PageBackColor,
                Padding = new Padding(14)
            };
            var card = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = UiTheme.CardBackColor,
                Padding = new Padding(16, 14, 14, 14)
            };
            card.Paint += delegate(object sender, PaintEventArgs e)
            {
                var p = (Panel)sender;
                using (var pen = new Pen(UiTheme.BorderColor, 1f))
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
                using (var brush = new SolidBrush(UiTheme.WarningColor))
                    e.Graphics.FillRectangle(brush, 0, 0, 3, p.Height);
            };

            var info = new Label
            {
                Text = "将把设备「" + (deviceName ?? string.Empty) + "」的以下截图移入同卷受保护撤回备份区（可一键原位恢复），并取消已点勾选。\n\n请输入文件名以确认：\n" + _expectedFileName,
                AutoSize = true,
                MaximumSize = new Size(408, 0),
                Location = new Point(16, 14),
                Font = UiTheme.BodyFont,
                ForeColor = UiTheme.PrimaryTextColor,
                BackColor = UiTheme.CardBackColor
            };
            _confirmBox = new TextBox
            {
                Location = new Point(16, 126),
                Width = 408,
                Font = UiTheme.BodyFont,
                AccessibleName = "确认移出的文件名"
            };
            var hint = new Label
            {
                Text = "若仅想取消对勾并保留原图在目录中，请点击取消并使用「撤销已点（仅取消勾选）」。",
                AutoSize = true,
                MaximumSize = new Size(408, 0),
                Location = new Point(16, 158),
                Font = UiTheme.SmallFont,
                ForeColor = UiTheme.WeakTextColor,
                BackColor = UiTheme.CardBackColor
            };

            card.Controls.Add(info);
            card.Controls.Add(_confirmBox);
            card.Controls.Add(hint);
            host.Controls.Add(card);

            var buttons = DialogCardHelper.CreateButtonDock();
            _confirmButton = UiTheme.DangerButton("确认撤回并移出");
            _confirmButton.Enabled = false;
            _confirmButton.Margin = new Padding(0);
            _confirmButton.DialogResult = DialogResult.Yes;
            DialogCardHelper.FitButton(_confirmButton, 1.0);

            var cancel = UiTheme.SecondaryButton("取消");
            cancel.Margin = new Padding(0, 0, 8, 0);
            cancel.DialogResult = DialogResult.Cancel;
            DialogCardHelper.FitButton(cancel, 1.0);

            _confirmBox.TextChanged += delegate
            {
                _confirmButton.Enabled = string.Equals(
                    _confirmBox.Text.Trim(),
                    _expectedFileName,
                    System.StringComparison.OrdinalIgnoreCase);
            };

            buttons.Controls.Add(_confirmButton);
            buttons.Controls.Add(cancel);
            Controls.Add(host);
            Controls.Add(buttons);
            AcceptButton = _confirmButton;
            CancelButton = cancel;
        }
    }

    /// <summary>打包今日截图 ZIP 预览对话框：实现 ISelfScaledLayout 单次精确缩放，避免双重放大重叠（P0-07 / P1-02）。</summary>
    internal sealed class DailyZipPreviewDialog : Form, ISelfScaledLayout
    {
        private readonly TextBox _outputPathBox;
        private readonly Label _summaryLabel;
        private readonly TextBox _detailsBox;
        private readonly Button _browseButton;
        private readonly Button _exportButton;
        private readonly string _rootPath;
        private readonly System.Collections.Generic.List<InspectionWidget.Planning.CaptureRecord> _records;
        private readonly InspectionWidget.Storage.OwnedFileVerifier _verifier;
        private readonly InspectionWidget.Storage.CaptureTransactionStore _txStore;
        private readonly System.DateTime _date;
        private readonly double _scaleFactor;
        private Timer _pathDebounceTimer;
        private bool _pathValid = true;
        private bool _hasExportableItems;
        private string _baseSummaryText;
        private Color _baseSummaryColor;

        public string SelectedOutputPath
        {
            get { return _outputPathBox.Text.Trim(); }
        }

        private int S(int px)
        {
            return (int)System.Math.Round(px * _scaleFactor);
        }

        public DailyZipPreviewDialog(
            string rootPath,
            System.Collections.Generic.IEnumerable<InspectionWidget.Planning.CaptureRecord> records,
            InspectionWidget.Storage.OwnedFileVerifier verifier,
            System.DateTime date,
            string defaultOutputPath)
            : this(rootPath, records, verifier, null, date, defaultOutputPath, 1.0)
        {
        }

        public DailyZipPreviewDialog(
            string rootPath,
            System.Collections.Generic.IEnumerable<InspectionWidget.Planning.CaptureRecord> records,
            InspectionWidget.Storage.OwnedFileVerifier verifier,
            InspectionWidget.Storage.CaptureTransactionStore txStore,
            System.DateTime date,
            string defaultOutputPath,
            double scaleFactor)
        {
            _rootPath = rootPath;
            _records = records != null
                ? new System.Collections.Generic.List<InspectionWidget.Planning.CaptureRecord>(records)
                : new System.Collections.Generic.List<InspectionWidget.Planning.CaptureRecord>();
            _verifier = verifier;
            _txStore = txStore;
            _date = date;
            _scaleFactor = scaleFactor > 0 ? scaleFactor : 1.0;

            int pad = S(14);
            int gap = S(8);
            int clientW = S(560);
            int cardInnerW = System.Math.Max(S(240), clientW - pad * 4);

            Text = "打包今日截图 ZIP 预览";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = UiTheme.EffectivePageBack;
            Font = UiTheme.BodyFont;

            var host = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = UiTheme.EffectivePageBack,
                Padding = new Padding(pad)
            };
            var card = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = UiTheme.EffectiveCardBack,
                Padding = new Padding(pad)
            };
            card.Paint += delegate(object sender, PaintEventArgs e)
            {
                var p = (Panel)sender;
                using (var pen = new Pen(UiTheme.EffectiveBorder, 1f))
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
            };

            _summaryLabel = new Label
            {
                Font = UiTheme.BodyBoldFont,
                ForeColor = UiTheme.EffectivePrimaryText,
                BackColor = UiTheme.EffectiveCardBack
            };

            var outCaption = new Label
            {
                Text = "输出 ZIP 路径（禁止保存到截图源目录内）：",
                Font = UiTheme.SmallFont,
                ForeColor = UiTheme.EffectiveSecondaryText,
                BackColor = UiTheme.EffectiveCardBack
            };

            _browseButton = UiTheme.SecondaryButton("浏览…");
            DialogCardHelper.FitButton(_browseButton, _scaleFactor);
            _browseButton.Click += delegate
            {
                using (var sfd = new SaveFileDialog())
                {
                    sfd.Filter = "ZIP 压缩包 (*.zip)|*.zip";
                    sfd.FileName = System.IO.Path.GetFileName(_outputPathBox.Text);
                    if (sfd.ShowDialog(this) == DialogResult.OK)
                        _outputPathBox.Text = sfd.FileName;
                }
            };

            _outputPathBox = new TextBox
            {
                Text = defaultOutputPath ?? string.Empty,
                Font = UiTheme.SmallFont,
                AccessibleName = "输出 ZIP 路径"
            };

            var listCaption = new Label
            {
                Text = "纳入与排除明细：",
                Font = UiTheme.SmallFont,
                ForeColor = UiTheme.EffectiveSecondaryText,
                BackColor = UiTheme.EffectiveCardBack
            };

            _detailsBox = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Font = UiTheme.SmallFont,
                BackColor = UiTheme.EffectivePageBack,
                ForeColor = UiTheme.EffectivePrimaryText,
                AccessibleName = "打包明细清单"
            };

            System.Action<int> layoutCard = delegate(int innerW)
            {
                int w = System.Math.Max(S(200), innerW);
                _summaryLabel.Location = new Point(pad, S(12));
                _summaryLabel.Size = new Size(w, S(40));

                outCaption.Location = new Point(pad, _summaryLabel.Bottom + S(6));
                outCaption.Size = new Size(w, System.Math.Max(S(20), outCaption.GetPreferredSize(new Size(w, 0)).Height));

                int pathRowTop = outCaption.Bottom + S(4);
                _browseButton.Location = new Point(pad + w - _browseButton.Width, pathRowTop);

                int pathBoxH = _outputPathBox.PreferredHeight;
                int pathBoxY = pathRowTop + System.Math.Max(0, (_browseButton.Height - pathBoxH) / 2);
                _outputPathBox.Location = new Point(pad, pathBoxY);
                _outputPathBox.Width = System.Math.Max(S(100), _browseButton.Left - pad - gap);

                int pathRowBottom = System.Math.Max(_browseButton.Bottom, _outputPathBox.Bottom);
                listCaption.Location = new Point(pad, pathRowBottom + S(10));
                listCaption.Size = new Size(w, System.Math.Max(S(20), listCaption.GetPreferredSize(new Size(w, 0)).Height));

                _detailsBox.Location = new Point(pad, listCaption.Bottom + S(4));
                _detailsBox.Size = new Size(w, S(186));
            };
            layoutCard(cardInnerW);
            card.SizeChanged += delegate
            {
                layoutCard(card.ClientSize.Width - pad * 2);
            };

            card.Controls.Add(_summaryLabel);
            card.Controls.Add(outCaption);
            card.Controls.Add(_outputPathBox);
            card.Controls.Add(_browseButton);
            card.Controls.Add(listCaption);
            card.Controls.Add(_detailsBox);
            host.Controls.Add(card);

            var buttons = DialogCardHelper.CreateButtonDock();
            _exportButton = UiTheme.PrimaryButton("开始打包");
            _exportButton.Margin = new Padding(0);
            _exportButton.DialogResult = DialogResult.OK;
            DialogCardHelper.FitButton(_exportButton, _scaleFactor);

            var cancel = UiTheme.SecondaryButton("取消");
            cancel.Margin = new Padding(0, 0, gap, 0);
            cancel.DialogResult = DialogResult.Cancel;
            DialogCardHelper.FitButton(cancel, _scaleFactor);

            int dockMinH = System.Math.Max(S(56), System.Math.Max(_exportButton.Height, cancel.Height) + S(22));
            buttons.Padding = new Padding(pad, S(11), pad, S(11));
            buttons.MinimumSize = new Size(0, dockMinH);

            buttons.Controls.Add(_exportButton);
            buttons.Controls.Add(cancel);
            Controls.Add(host);
            Controls.Add(buttons);
            AcceptButton = _exportButton;
            CancelButton = cancel;

            int cardH = _detailsBox.Bottom + pad;
            ClientSize = new Size(clientW, cardH + pad * 2 + dockMinH);

            _pathDebounceTimer = new Timer { Interval = 180 };
            _pathDebounceTimer.Tick += delegate
            {
                _pathDebounceTimer.Stop();
                ValidateOutputPathOnly();
            };
            _outputPathBox.TextChanged += delegate
            {
                _pathDebounceTimer.Stop();
                _pathDebounceTimer.Start();
            };
            RefreshPreview();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _pathDebounceTimer != null)
            {
                _pathDebounceTimer.Stop();
                _pathDebounceTimer.Dispose();
                _pathDebounceTimer = null;
            }
            base.Dispose(disposing);
        }

        private System.Collections.Generic.List<InspectionWidget.Storage.DailyZipManifestEntry> _selectedManifest =
            new System.Collections.Generic.List<InspectionWidget.Storage.DailyZipManifestEntry>();

        public System.Collections.Generic.List<InspectionWidget.Storage.DailyZipManifestEntry> SelectedManifest
        {
            get { return new System.Collections.Generic.List<InspectionWidget.Storage.DailyZipManifestEntry>(_selectedManifest); }
        }

        /// <summary>P1-03：修改输出路径仅做轻量路径合法性校验（防抖），不重扫记录集合。</summary>
        private void ValidateOutputPathOnly()
        {
            string pathErr;
            _pathValid = InspectionWidget.Storage.DailyZipExporter.ValidateOutputPath(
                _rootPath, _outputPathBox.Text.Trim(), out pathErr);
            if (!_pathValid)
            {
                _summaryLabel.Text = "输出路径不可用：" + pathErr;
                _summaryLabel.ForeColor = UiTheme.ErrorColor;
            }
            else if (!string.IsNullOrEmpty(_baseSummaryText))
            {
                _summaryLabel.Text = _baseSummaryText;
                _summaryLabel.ForeColor = _baseSummaryColor;
            }
            _exportButton.Enabled = _pathValid && _hasExportableItems;
        }

        private void RefreshPreview()
        {
            var preview = InspectionWidget.Storage.DailyZipExporter.PreviewExport(
                _rootPath, _records, _verifier, _txStore, _date, _outputPathBox.Text.Trim());
            _selectedManifest = preview.Manifest != null
                ? new System.Collections.Generic.List<InspectionWidget.Storage.DailyZipManifestEntry>(preview.Manifest)
                : new System.Collections.Generic.List<InspectionWidget.Storage.DailyZipManifestEntry>();
            _hasExportableItems = _selectedManifest.Count > 0;
            var sb = new System.Text.StringBuilder();
            if (!string.IsNullOrEmpty(preview.Error))
            {
                _baseSummaryText = "不可打包：" + preview.Error;
                _baseSummaryColor = UiTheme.ErrorColor;
                _pathValid = false;
            }
            else
            {
                _baseSummaryText = "将纳入 " + preview.Included.Count + " 张已核验截图，排除 " + preview.Excluded.Count + " 项。";
                _baseSummaryColor = UiTheme.SuccessColor;
                _pathValid = true;
            }
            _summaryLabel.Text = _baseSummaryText;
            _summaryLabel.ForeColor = _baseSummaryColor;
            for (int i = 0; i < preview.Included.Count; i++)
            {
                var item = preview.Included[i];
                sb.AppendLine("[纳入] " + item.EntryName + " (" + item.LengthBytes + " B)");
            }
            for (int i = 0; i < preview.Excluded.Count; i++)
            {
                var item = preview.Excluded[i];
                sb.AppendLine("[排除] " + item.EntryName + " — " + item.Reason);
            }
            _detailsBox.Text = sb.ToString();
            _exportButton.Enabled = preview.CanExport;
        }
    }
}
