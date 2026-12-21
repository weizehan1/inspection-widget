using System;
using System.Drawing;

namespace InspectionWidget.Presentation.Layout
{
    public sealed class DeviceRowLayoutResult
    {
        public int RowHeight;
        public Rectangle NameBounds;
        public Rectangle StatusBounds;
        public Rectangle UnmarkBounds;
        public bool Stacked;
    }

    /// <summary>
    /// 单台设备行布局计算（绝不读取任何控件 Visible 属性）。
    /// 优先保障操作按钮（恢复/撤销）与状态文案不裁切；窄宽时名称区自动收缩或操作下移换行。
    /// </summary>
    public static class DeviceRowLayout
    {
        public static DeviceRowLayoutResult Compute(
            int rowWidth,
            int baseRowHeight,
            WindowMetrics metrics,
            bool showUnmark,
            Size unmarkSize,
            Size statusSize,
            int nameHeight)
        {
            if (metrics == null) metrics = WindowMetrics.FromDpi(WindowMetrics.BaseDpi, 100);
            int leftX = metrics.Px(34);
            int rightPad = metrics.Px(10);
            int gap = metrics.Px(6);
            int btnW = showUnmark ? Math.Max(metrics.Px(56), unmarkSize.Width) : 0;
            int btnH = showUnmark ? Math.Max(metrics.CompactButtonHeight, unmarkSize.Height) : 0;
            int statusW = Math.Max(metrics.Px(46), statusSize.Width);
            int statusH = Math.Max(metrics.Px(18), statusSize.Height);
            int nameH = Math.Max(metrics.Px(20), nameHeight);

            int rowH = Math.Max(baseRowHeight, Math.Max(btnH + metrics.Px(8), Math.Max(statusH, nameH) + metrics.Px(10)));
            int rightEdge = Math.Max(leftX + metrics.Px(40), rowWidth - rightPad);

            int reservedRight = statusW + (showUnmark ? (btnW + gap) : 0);
            int remainingNameW = rightEdge - leftX - reservedRight - gap;
            int minNameW = metrics.Px(64);

            var res = new DeviceRowLayoutResult();
            if (showUnmark && remainingNameW < minNameW && rowWidth - leftX - rightPad >= btnW)
            {
                // 极窄宽退化：第一行放名称+状态，第二行放操作按钮
                res.Stacked = true;
                int topH = Math.Max(nameH, statusH) + metrics.Px(8);
                int stackedH = topH + btnH + metrics.Px(8);
                res.RowHeight = Math.Max(rowH, stackedH);
                int sRight = Math.Max(leftX + metrics.Px(36), rowWidth - rightPad);
                res.StatusBounds = new Rectangle(sRight - statusW, (topH - statusH) / 2, statusW, statusH);
                res.NameBounds = new Rectangle(leftX, (topH - nameH) / 2, Math.Max(metrics.Px(30), res.StatusBounds.Left - leftX - gap), nameH);
                res.UnmarkBounds = new Rectangle(sRight - btnW, topH + metrics.Px(2), btnW, btnH);
                return res;
            }

            res.Stacked = false;
            res.RowHeight = rowH;
            if (showUnmark)
            {
                res.UnmarkBounds = new Rectangle(rightEdge - btnW, (rowH - btnH) / 2, btnW, btnH);
                rightEdge = res.UnmarkBounds.Left - gap;
            }
            else
            {
                res.UnmarkBounds = Rectangle.Empty;
            }

            res.StatusBounds = new Rectangle(rightEdge - statusW, (rowH - statusH) / 2, statusW, statusH);
            int nameW = Math.Max(metrics.Px(36), res.StatusBounds.Left - leftX - gap);
            res.NameBounds = new Rectangle(leftX, (rowH - nameH) / 2, nameW, nameH);
            return res;
        }
    }
}
