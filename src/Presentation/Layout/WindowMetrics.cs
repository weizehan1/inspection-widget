using System;
using System.Drawing;
using System.Windows.Forms;
using InspectionWidget.Config;

namespace InspectionWidget.Presentation.Layout
{
    /// <summary>标记控件自行管理 DPI/缩放布局，UiTheme.ScaleLayout 跳过递归以避免二次缩放。</summary>
    public interface ISelfScaledLayout
    {
    }

    /// <summary>
    /// 统一逻辑度量与 DPI 缩放计算器（96 DPI 基准，AutoScaleMode.None 下唯一缩放源）。
    /// s = (窗口实际 DPI / 96) * (UiScale.Normalize(档位) / 100)。
    /// 严禁对已缩放的 Bounds 二次缩放。
    /// </summary>
    public sealed class WindowMetrics
    {
        public const double BaseDpi = 96.0;

        // 控件与间距逻辑基准（96 DPI / 100%）
        public const int StandardButtonMinHeight = 32;
        public const int CompactButtonMinHeight = 28;
        public const int ButtonPadX = 8;
        public const int ButtonPadY = 4;
        public const int ButtonFocusReserve = 2;

        public const int SpacingXS = 4;
        public const int SpacingSM = 8;
        public const int SpacingMD = 12;
        public const int SpacingLG = 16;
        public const int SpacingXL = 24;

        public const int ButtonCornerRadius = 6;
        public const int CardCornerRadius = 10;
        public const int PlanCardBottomPadding = 10;
        public const int PlanCardSidePadLeft = 14;
        public const int PlanCardSidePadRight = 12;
        public const int PlanCardTopPadding = 10;

        public double Dpi { get; private set; }
        public double DpiScale { get; private set; }
        public int UserScalePercent { get; private set; }
        public double Scale { get; private set; }

        private WindowMetrics(double dpi, int userScalePercent)
        {
            double safeDpi = (double.IsNaN(dpi) || double.IsInfinity(dpi) || dpi <= 0)
                ? BaseDpi
                : dpi;
            if (safeDpi < 72.0) safeDpi = BaseDpi;
            Dpi = safeDpi;
            DpiScale = safeDpi / BaseDpi;
            UserScalePercent = UiScale.Normalize(userScalePercent);
            Scale = DpiScale * (UserScalePercent / 100.0);
        }

        public static WindowMetrics FromDpi(double dpi, int userScalePercent)
        {
            return new WindowMetrics(dpi, userScalePercent);
        }

        public static WindowMetrics FromScale(double combinedScale, int userScalePercent = UiScale.DefaultPercent)
        {
            if (double.IsNaN(combinedScale) || double.IsInfinity(combinedScale) || combinedScale <= 0)
                combinedScale = 1.0;
            int normalized = UiScale.Normalize(userScalePercent);
            double userFactor = normalized / 100.0;
            double dpi = (combinedScale / userFactor) * BaseDpi;
            return new WindowMetrics(dpi, normalized);
        }

        public static WindowMetrics FromControl(Control control, int userScalePercent)
        {
            double dpi = BaseDpi;
            if (control != null && !control.IsDisposed)
            {
                try
                {
                    int deviceDpi = control.DeviceDpi;
                    if (deviceDpi > 0)
                        dpi = deviceDpi;
                }
                catch
                {
                    dpi = BaseDpi;
                }
            }
            return new WindowMetrics(dpi, userScalePercent);
        }

        public int Px(int logical)
        {
            return (int)Math.Round(logical * Scale, MidpointRounding.AwayFromZero);
        }

        public int Px(double logical)
        {
            return (int)Math.Round(logical * Scale, MidpointRounding.AwayFromZero);
        }

        public int PxAtLeast(int logical, int minPixels)
        {
            int scaled = Px(logical);
            return scaled < minPixels ? minPixels : scaled;
        }

        public Size Px(Size logical)
        {
            return new Size(Px(logical.Width), Px(logical.Height));
        }

        public Padding Px(Padding logical)
        {
            return new Padding(
                Px(logical.Left),
                Px(logical.Top),
                Px(logical.Right),
                Px(logical.Bottom));
        }

        public int StandardButtonHeight
        {
            get { return PxAtLeast(StandardButtonMinHeight, StandardButtonMinHeight); }
        }

        public int CompactButtonHeight
        {
            get { return PxAtLeast(CompactButtonMinHeight, CompactButtonMinHeight); }
        }

        public int ButtonPaddingX
        {
            get { return PxAtLeast(ButtonPadX, ButtonPadX); }
        }

        public int ButtonPaddingY
        {
            get { return PxAtLeast(ButtonPadY, ButtonPadY); }
        }

        public bool ApproximatelyEquals(WindowMetrics other)
        {
            if (other == null) return false;
            return Math.Abs(Scale - other.Scale) < 0.0005
                && Math.Abs(Dpi - other.Dpi) < 0.5
                && UserScalePercent == other.UserScalePercent;
        }

        public static int ClampHeight(int naturalHeight, int workingAreaHeight, int screenMarginPx)
        {
            if (workingAreaHeight <= 0)
                return Math.Max(1, naturalHeight);
            int maxHeight = Math.Max(120, workingAreaHeight - Math.Max(0, screenMarginPx) * 2);
            return Math.Max(1, Math.Min(naturalHeight, maxHeight));
        }

        public static Rectangle ClampBoundsToWorkingArea(Rectangle bounds, Rectangle workingArea)
        {
            if (workingArea.Width <= 0 || workingArea.Height <= 0)
                return bounds;
            int w = Math.Min(bounds.Width, workingArea.Width);
            int h = Math.Min(bounds.Height, workingArea.Height);
            int x = bounds.X;
            int y = bounds.Y;
            if (x + w > workingArea.Right) x = workingArea.Right - w;
            if (y + h > workingArea.Bottom) y = workingArea.Bottom - h;
            if (x < workingArea.Left) x = workingArea.Left;
            if (y < workingArea.Top) y = workingArea.Top;
            return new Rectangle(x, y, w, h);
        }
    }
}
