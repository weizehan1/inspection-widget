using System;
using System.Drawing;
using System.Windows.Forms;

namespace InspectionWidget.Presentation.Layout
{
    /// <summary>
    /// 统一文本度量与绘制规范（单一 TextRenderer 参数源）。
    /// 固定操作按钮严禁测量时加省略；说明文字限宽 WordBreak。
    /// </summary>
    public static class TextMetrics
    {
        /// <summary>测量用标志：严禁传入 VerticalCenter/HorizontalCenter，避免 Win32 DrawTextEx 返回居中半高度。</summary>
        public const TextFormatFlags MeasureFlags =
            TextFormatFlags.SingleLine
            | TextFormatFlags.NoPrefix
            | TextFormatFlags.NoPadding;

        public const TextFormatFlags ButtonFlags =
            TextFormatFlags.SingleLine
            | TextFormatFlags.VerticalCenter
            | TextFormatFlags.NoPrefix
            | TextFormatFlags.NoPadding;

        public const TextFormatFlags ButtonDrawFlags =
            TextFormatFlags.SingleLine
            | TextFormatFlags.VerticalCenter
            | TextFormatFlags.HorizontalCenter
            | TextFormatFlags.NoPrefix;

        public const TextFormatFlags LabelSingleLineFlags =
            TextFormatFlags.SingleLine
            | TextFormatFlags.VerticalCenter
            | TextFormatFlags.NoPrefix;

        public const TextFormatFlags WrapFlags =
            TextFormatFlags.WordBreak
            | TextFormatFlags.TextBoxControl
            | TextFormatFlags.NoPrefix;

        /// <summary>量测单行文本渲染尺寸（不含省略号）。</summary>
        public static Size MeasureSingleLine(string text, Font font)
        {
            if (string.IsNullOrEmpty(text))
                return Size.Empty;
            // 传入 Size.Empty 且不带 VerticalCenter，确保 Win32 DT_CALCRECT 返回真实紧凑文本宽高。
            Size raw = TextRenderer.MeasureText(text, font, Size.Empty, MeasureFlags);
            // 补偿 GDI/libgdiplus 轻微字距差异（+2px 安全余量）
            return new Size(Math.Max(0, raw.Width + 2), Math.Max(0, raw.Height));
        }

        /// <summary>量测固定操作按钮所需最小尺寸（含内容留白、边框与最小逻辑高度）。</summary>
        public static Size MeasureButtonSize(
            string text,
            Font font,
            WindowMetrics metrics,
            bool compact,
            int borderPx = 1,
            int extraLeftPx = 0,
            int extraRightPx = 0)
        {
            if (metrics == null)
                metrics = WindowMetrics.FromDpi(WindowMetrics.BaseDpi, 100);
            Size textSize = MeasureSingleLine(text, font);
            int padX = metrics.ButtonPaddingX;
            int padY = metrics.ButtonPaddingY;
            int border = Math.Max(0, borderPx) * 2;
            int focusReserve = WindowMetrics.ButtonFocusReserve;

            int minH = compact ? metrics.CompactButtonHeight : metrics.StandardButtonHeight;
            int minContentH = textSize.Height + padY * 2 + border;
            int h = Math.Max(minH, minContentH);

            int w = textSize.Width + padX * 2 + border + focusReserve
                + Math.Max(0, extraLeftPx) + Math.Max(0, extraRightPx);
            return new Size(Math.Max(h, w), h);
        }

        /// <summary>按一组状态文案（如「查看已点过」/「只看未点过」）取最长宽度与最高高度，避免状态切换抖动或裁切。</summary>
        public static Size MeasureLongestButtonSize(
            string[] candidates,
            Font font,
            WindowMetrics metrics,
            bool compact,
            int borderPx = 1,
            int extraLeftPx = 0,
            int extraRightPx = 0)
        {
            if (candidates == null || candidates.Length == 0)
                return MeasureButtonSize(string.Empty, font, metrics, compact, borderPx, extraLeftPx, extraRightPx);
            int maxW = 0;
            int maxH = 0;
            for (int i = 0; i < candidates.Length; i++)
            {
                Size s = MeasureButtonSize(candidates[i], font, metrics, compact, borderPx, extraLeftPx, extraRightPx);
                if (s.Width > maxW) maxW = s.Width;
                if (s.Height > maxH) maxH = s.Height;
            }
            return new Size(maxW, maxH);
        }

        /// <summary>量测限宽自动换行说明文字高度。</summary>
        public static int MeasureWrappedHeight(string text, Font font, int maxWidth, int minHeight = 0)
        {
            if (string.IsNullOrEmpty(text))
                return Math.Max(0, minHeight);
            int w = Math.Max(24, maxWidth);
            Size measured = TextRenderer.MeasureText(text, font, new Size(w, 0), WrapFlags);
            return Math.Max(minHeight, measured.Height + 2);
        }

        /// <summary>
        /// 统一将系统按钮设为 UseCompatibleTextRendering = false 并取 PreferredSize / 度量较大值。
        /// </summary>
        public static Size ApplyButtonMetrics(
            Button button,
            WindowMetrics metrics,
            bool compact,
            string[] stateTexts = null,
            int borderPx = 1,
            int extraLeftPx = 0,
            int extraRightPx = 0)
        {
            if (button == null)
                return Size.Empty;
            button.UseCompatibleTextRendering = false;
            string[] texts = (stateTexts != null && stateTexts.Length > 0)
                ? stateTexts
                : new[] { button.Text ?? string.Empty };
            Size measured = MeasureLongestButtonSize(texts, button.Font, metrics, compact, borderPx, extraLeftPx, extraRightPx);
            Size preferred = Size.Empty;
            try
            {
                preferred = button.GetPreferredSize(Size.Empty);
            }
            catch
            {
                preferred = Size.Empty;
            }
            int w = Math.Max(measured.Width, preferred.Width + Math.Max(0, extraLeftPx) + Math.Max(0, extraRightPx));
            int h = Math.Max(measured.Height, preferred.Height);
            return new Size(w, h);
        }

        /// <summary>使用与量测完全一致的参数绘制单行文字。</summary>
        public static void DrawSingleLine(Graphics g, string text, Font font, Rectangle rect, Color color, TextFormatFlags alignFlags = TextFormatFlags.HorizontalCenter)
        {
            if (g == null || string.IsNullOrEmpty(text) || rect.Width <= 0 || rect.Height <= 0)
                return;
            TextRenderer.DrawText(g, text, font, rect, color, ButtonFlags | alignFlags);
        }

        /// <summary>校验文本在给定控件客户区内是否发生水平或垂直裁切。</summary>
        public static bool CheckNoClip(
            string text,
            Font font,
            Size controlSize,
            int padX,
            int padY,
            int borderPx,
            out string reason)
        {
            reason = null;
            if (string.IsNullOrEmpty(text))
                return true;
            Size measured = MeasureSingleLine(text, font);
            int availW = controlSize.Width - Math.Max(0, padX) * 2 - Math.Max(0, borderPx) * 2;
            int availH = controlSize.Height - Math.Max(0, padY) * 2 - Math.Max(0, borderPx) * 2;
            if (availW + 2 < measured.Width)
            {
                reason = "水平裁切：「" + text + "」需要 " + measured.Width + "px，可用 " + availW + "px（控件宽 " + controlSize.Width + "px）";
                return false;
            }
            if (availH + 2 < measured.Height)
            {
                reason = "垂直裁切：「" + text + "」需要 " + measured.Height + "px，可用 " + availH + "px（控件高 " + controlSize.Height + "px）";
                return false;
            }
            return true;
        }
    }
}
