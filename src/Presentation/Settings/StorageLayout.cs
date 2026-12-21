using System;
using System.Drawing;
using System.Windows.Forms;
using InspectionWidget.Presentation.Layout;

namespace InspectionWidget.Presentation.Settings
{
    public struct StorageLayoutKey : IEquatable<StorageLayoutKey>
    {
        public int ClientWidth;
        public int ClientHeight;
        public int DpiRounded;
        public int ScalePercent;
        public int ContentVersion;
        public bool StatusVisible;

        public bool Equals(StorageLayoutKey other)
        {
            return ClientWidth == other.ClientWidth
                && ClientHeight == other.ClientHeight
                && DpiRounded == other.DpiRounded
                && ScalePercent == other.ScalePercent
                && ContentVersion == other.ContentVersion
                && StatusVisible == other.StatusVisible;
        }

        public override bool Equals(object obj)
        {
            return obj is StorageLayoutKey && Equals((StorageLayoutKey)obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int h = ClientWidth;
                h = (h * 397) ^ ClientHeight;
                h = (h * 397) ^ DpiRounded;
                h = (h * 397) ^ ScalePercent;
                h = (h * 397) ^ ContentVersion;
                h = (h * 397) ^ (StatusVisible ? 1 : 0);
                return h;
            }
        }
    }

    public sealed class StorageLayoutInput
    {
        public int ClientWidth;
        public int ClientHeight;
        public WindowMetrics Metrics;
        public int ScrollBarWidth;
        public int ContentVersion;
        public bool StatusVisible;
        public int StatusWrappedHeight;
        public int InputHeight;
        public int LabelWidth;
        public Size ChangeBtnSize;
        public Size UsbSelectBtnSize;
        public Size UsbClearBtnSize;
        public Size AutoClearSize;
        public Size PrivacyModeSize;
        public Size ReduceMotionSize;
        public Size PlanModeSize;
        public Size HideTrueSize;
        public Size HideFalseSize;
        public Size ModeAutoSize;
        public Size ModePrintWindowSize;
        public Size ModeBitBltSize;
    }

    public sealed class StorageLayoutResult
    {
        public StorageLayoutKey Key;
        public int PassCount;
        public bool NeedsVerticalScroll;
        public int TotalContentHeight;

        public Rectangle TitleBounds;
        public Rectangle StorageCardBounds;
        public Rectangle StorageCardHeadingBounds;

        public Rectangle RootCaptionBounds;
        public Rectangle RootBoxBounds;
        public Rectangle ChangeBtnBounds;
        public Rectangle RootStatusBounds;

        public Rectangle UsbCaptionBounds;
        public Rectangle UsbBoxBounds;
        public Rectangle UsbSelectBtnBounds;
        public Rectangle UsbClearBtnBounds;

        public Rectangle PatternCaptionBounds;
        public Rectangle PatternBoxBounds;
        public Rectangle PatternHelpBounds;

        public Rectangle PreviewCaptionBounds;
        public Rectangle PreviewBoxBounds;

        public Rectangle AutoClearBounds;
        public Rectangle PrivacyModeBounds;
        public Rectangle ReduceMotionBounds;
        public Rectangle ScaleCaptionBounds;
        public Rectangle ScaleComboBounds;

        public Rectangle PlanCardBounds;
        public Rectangle PlanCardHeadingBounds;
        public Rectangle PlanModeBounds;
        public Rectangle HideTitleBounds;
        public Rectangle HideTrueBounds;
        public Rectangle HideFalseBounds;

        public Rectangle ModeCardBounds;
        public Rectangle ModeCardHeadingBounds;
        public Rectangle ModeAutoBounds;
        public Rectangle ModePrintWindowBounds;
        public Rectangle ModeBitBltBounds;
    }

    /// <summary>
    /// 扁平化「存储与显示」页纯度量计算器：
    /// 无副作用、最多两遍计算（无滚动条 → 若溢出扣一次滚动条宽重算）、按 Key 缓存。
    /// </summary>
    public sealed class StorageLayout
    {
        private bool _hasCache;
        private StorageLayoutKey _lastKey;
        private StorageLayoutResult _lastResult;

        public int CacheHits { get; private set; }
        public int CacheMisses { get; private set; }

        public bool TryGetCached(StorageLayoutKey key, out StorageLayoutResult result)
        {
            if (_hasCache && _lastKey.Equals(key))
            {
                CacheHits++;
                result = _lastResult;
                return true;
            }
            result = null;
            return false;
        }

        public StorageLayoutResult Measure(StorageLayoutInput input)
        {
            if (input == null) throw new ArgumentNullException("input");
            WindowMetrics m = input.Metrics ?? WindowMetrics.FromDpi(96, 100);
            var key = new StorageLayoutKey
            {
                ClientWidth = input.ClientWidth,
                ClientHeight = input.ClientHeight,
                DpiRounded = (int)Math.Round(m.Dpi),
                ScalePercent = m.UserScalePercent,
                ContentVersion = input.ContentVersion,
                StatusVisible = input.StatusVisible
            };
            if (_hasCache && _lastKey.Equals(key))
            {
                CacheHits++;
                return _lastResult;
            }
            CacheMisses++;

            int scrollReserve = Math.Max(0, input.ScrollBarWidth);
            StorageLayoutResult pass1 = ComputeSinglePass(input, m, input.ClientWidth, 1, false);
            StorageLayoutResult finalResult = pass1;
            if (pass1.TotalContentHeight > input.ClientHeight && input.ClientHeight > 0 && scrollReserve > 0)
            {
                int reducedWidth = Math.Max(m.Px(240), input.ClientWidth - scrollReserve);
                finalResult = ComputeSinglePass(input, m, reducedWidth, 2, true);
            }
            finalResult.Key = key;
            _lastKey = key;
            _lastResult = finalResult;
            _hasCache = true;
            return finalResult;
        }

        public void Invalidate()
        {
            _hasCache = false;
        }

        private static StorageLayoutResult ComputeSinglePass(
            StorageLayoutInput input,
            WindowMetrics m,
            int availableWidth,
            int passCount,
            bool needsVScroll)
        {
            var r = new StorageLayoutResult
            {
                PassCount = passCount,
                NeedsVerticalScroll = needsVScroll
            };

            int padX = m.Px(22);
            int padTop = m.Px(16);
            int padBottom = m.Px(18);
            int cardPadX = m.Px(14);
            int cardPadY = m.Px(12);
            int cardGap = m.Px(12);
            int rowGap = m.Px(10);
            int colGap = m.Px(8);
            int contentW = Math.Max(m.Px(220), availableWidth - padX * 2);

            int inputH = Math.Max(m.Px(26), input.InputHeight);
            int labelW = Math.Max(m.Px(96), input.LabelWidth);
            int stdBtnH = m.StandardButtonHeight;
            int rowH = Math.Max(inputH, stdBtnH);

            int y = padTop;
            int titleH = m.Px(28);
            r.TitleBounds = new Rectangle(padX, y, contentW, titleH);
            y += titleH + m.Px(12);

            // Card 1: 存储与界面
            int cardInnerX = padX + cardPadX;
            int cardInnerW = Math.Max(m.Px(180), contentW - cardPadX * 2);
            int fieldX = cardInnerX + labelW + colGap;
            int fieldW = Math.Max(m.Px(100), cardInnerW - labelW - colGap);
            bool stackLabels = cardInnerW < m.Px(340);
            if (stackLabels)
            {
                fieldX = cardInnerX;
                fieldW = cardInnerW;
            }

            int cy = y + cardPadY;
            int headingH = m.Px(20);
            r.StorageCardHeadingBounds = new Rectangle(cardInnerX, cy, cardInnerW, headingH);
            cy += headingH + m.Px(10);

            // 根目录行
            int changeW = Math.Max(m.Px(76), input.ChangeBtnSize.Width);
            int changeH = Math.Max(stdBtnH, input.ChangeBtnSize.Height);
            int rootRowH = Math.Max(rowH, changeH);
            if (stackLabels)
            {
                r.RootCaptionBounds = new Rectangle(cardInnerX, cy, cardInnerW, m.Px(18));
                cy += m.Px(20);
            }
            else
            {
                r.RootCaptionBounds = new Rectangle(cardInnerX, cy + (rootRowH - m.Px(20)) / 2, labelW, m.Px(20));
            }
            int rootBoxW = Math.Max(m.Px(60), fieldW - changeW - colGap);
            r.RootBoxBounds = new Rectangle(fieldX, cy + (rootRowH - inputH) / 2, rootBoxW, inputH);
            r.ChangeBtnBounds = new Rectangle(fieldX + rootBoxW + colGap, cy + (rootRowH - changeH) / 2, changeW, changeH);
            cy += rootRowH;

            if (input.StatusVisible)
            {
                cy += m.Px(4);
                int statusH = Math.Max(m.Px(18), input.StatusWrappedHeight);
                r.RootStatusBounds = new Rectangle(cardInnerX, cy, cardInnerW, statusH);
                cy += statusH;
            }
            else
            {
                r.RootStatusBounds = Rectangle.Empty;
            }
            cy += rowGap;

            // U盘目录行
            int usbSelW = Math.Max(m.Px(72), input.UsbSelectBtnSize.Width);
            int usbClrW = Math.Max(m.Px(60), input.UsbClearBtnSize.Width);
            int usbBtnH = Math.Max(stdBtnH, Math.Max(input.UsbSelectBtnSize.Height, input.UsbClearBtnSize.Height));
            int usbRowH = Math.Max(rowH, usbBtnH);
            if (stackLabels)
            {
                r.UsbCaptionBounds = new Rectangle(cardInnerX, cy, cardInnerW, m.Px(18));
                cy += m.Px(20);
            }
            else
            {
                r.UsbCaptionBounds = new Rectangle(cardInnerX, cy + (usbRowH - m.Px(20)) / 2, labelW, m.Px(20));
            }
            int usbBoxW = Math.Max(m.Px(60), fieldW - usbSelW - usbClrW - colGap * 2);
            r.UsbBoxBounds = new Rectangle(fieldX, cy + (usbRowH - inputH) / 2, usbBoxW, inputH);
            r.UsbSelectBtnBounds = new Rectangle(fieldX + usbBoxW + colGap, cy + (usbRowH - usbBtnH) / 2, usbSelW, usbBtnH);
            r.UsbClearBtnBounds = new Rectangle(r.UsbSelectBtnBounds.Right + colGap, cy + (usbRowH - usbBtnH) / 2, usbClrW, usbBtnH);
            cy += usbRowH + rowGap;

            // 日期文件夹名模式
            if (stackLabels)
            {
                r.PatternCaptionBounds = new Rectangle(cardInnerX, cy, cardInnerW, m.Px(18));
                cy += m.Px(20);
            }
            else
            {
                r.PatternCaptionBounds = new Rectangle(cardInnerX, cy + (inputH - m.Px(20)) / 2, labelW, m.Px(20));
            }
            r.PatternBoxBounds = new Rectangle(fieldX, cy, fieldW, inputH);
            cy += inputH + m.Px(4);
            r.PatternHelpBounds = new Rectangle(fieldX, cy, fieldW, m.Px(18));
            cy += m.Px(18) + rowGap;

            // 当前路径预览
            if (stackLabels)
            {
                r.PreviewCaptionBounds = new Rectangle(cardInnerX, cy, cardInnerW, m.Px(18));
                cy += m.Px(20);
            }
            else
            {
                r.PreviewCaptionBounds = new Rectangle(cardInnerX, cy + (inputH - m.Px(20)) / 2, labelW, m.Px(20));
            }
            r.PreviewBoxBounds = new Rectangle(fieldX, cy, fieldW, inputH);
            cy += inputH + rowGap;

            // 自动清空剪贴板
            int autoH = Math.Max(m.Px(22), input.AutoClearSize.Height);
            r.AutoClearBounds = new Rectangle(cardInnerX, cy, cardInnerW, autoH);
            cy += autoH + m.Px(6);

            // 回看条隐私模式（P1-04）
            int privH = Math.Max(m.Px(22), input.PrivacyModeSize.Height);
            r.PrivacyModeBounds = new Rectangle(cardInnerX, cy, cardInnerW, privH);
            cy += privH + m.Px(6);

            // 减少动效（P1-04）
            int motionH = Math.Max(m.Px(22), input.ReduceMotionSize.Height);
            r.ReduceMotionBounds = new Rectangle(cardInnerX, cy, cardInnerW, motionH);
            cy += motionH + rowGap;

            // 界面缩放
            int comboH = Math.Max(inputH, m.Px(28));
            if (stackLabels)
            {
                r.ScaleCaptionBounds = new Rectangle(cardInnerX, cy, cardInnerW, m.Px(18));
                cy += m.Px(20);
            }
            else
            {
                r.ScaleCaptionBounds = new Rectangle(cardInnerX, cy + (comboH - m.Px(20)) / 2, labelW, m.Px(20));
            }
            int comboW = Math.Min(fieldW, Math.Max(m.Px(140), m.Px(160)));
            r.ScaleComboBounds = new Rectangle(fieldX, cy, comboW, comboH);
            cy += comboH + cardPadY;

            r.StorageCardBounds = new Rectangle(padX, y, contentW, cy - y);
            y = cy + cardGap;

            // Card 2: 巡检计划
            cy = y + cardPadY;
            r.PlanCardHeadingBounds = new Rectangle(cardInnerX, cy, cardInnerW, headingH);
            cy += headingH + m.Px(8);
            int planModeH = Math.Max(m.Px(22), input.PlanModeSize.Height);
            r.PlanModeBounds = new Rectangle(cardInnerX, cy, cardInnerW, planModeH);
            cy += planModeH + m.Px(8);
            r.HideTitleBounds = new Rectangle(cardInnerX, cy, cardInnerW, m.Px(18));
            cy += m.Px(20);
            int hideTrueH = Math.Max(m.Px(22), input.HideTrueSize.Height);
            r.HideTrueBounds = new Rectangle(cardInnerX, cy, cardInnerW, hideTrueH);
            cy += hideTrueH + m.Px(4);
            int hideFalseH = Math.Max(m.Px(22), input.HideFalseSize.Height);
            r.HideFalseBounds = new Rectangle(cardInnerX, cy, cardInnerW, hideFalseH);
            cy += hideFalseH + cardPadY;

            r.PlanCardBounds = new Rectangle(padX, y, contentW, cy - y);
            y = cy + cardGap;

            // Card 3: 截图模式（宽排横置，窄宽自动换行）
            cy = y + cardPadY;
            r.ModeCardHeadingBounds = new Rectangle(cardInnerX, cy, cardInnerW, headingH);
            cy += headingH + m.Px(8);

            int modeGap = m.Px(14);
            int m1W = Math.Max(m.Px(80), input.ModeAutoSize.Width);
            int m2W = Math.Max(m.Px(100), input.ModePrintWindowSize.Width);
            int m3W = Math.Max(m.Px(90), input.ModeBitBltSize.Width);
            int mH = Math.Max(m.Px(24), Math.Max(input.ModeAutoSize.Height, Math.Max(input.ModePrintWindowSize.Height, input.ModeBitBltSize.Height)));

            int rx = cardInnerX;
            int ry = cy;
            if (rx + m1W > cardInnerX + cardInnerW) { rx = cardInnerX; ry += mH + m.Px(6); }
            r.ModeAutoBounds = new Rectangle(rx, ry, Math.Min(cardInnerW, m1W), mH);
            rx += r.ModeAutoBounds.Width + modeGap;

            if (rx + m2W > cardInnerX + cardInnerW) { rx = cardInnerX; ry += mH + m.Px(6); }
            r.ModePrintWindowBounds = new Rectangle(rx, ry, Math.Min(cardInnerW, m2W), mH);
            rx += r.ModePrintWindowBounds.Width + modeGap;

            if (rx + m3W > cardInnerX + cardInnerW) { rx = cardInnerX; ry += mH + m.Px(6); }
            r.ModeBitBltBounds = new Rectangle(rx, ry, Math.Min(cardInnerW, m3W), mH);
            cy = ry + mH + cardPadY;

            r.ModeCardBounds = new Rectangle(padX, y, contentW, cy - y);
            y = cy + padBottom;

            r.TotalContentHeight = y;
            return r;
        }
    }
}
