using System;
using System.Drawing;

namespace InspectionWidget.Presentation.Layout
{
    public sealed class PlanCardLayoutInput
    {
        public int CardWidth;
        public bool PlanModeEnabled;
        public bool ShowRecoveryButton;
        public bool ShowVisitedButton;
        public Size TitleSize;
        public Size ToggleSize;
        public Size RecoverySize;
        public Size ProgressLabelSize;
        public Size CountLabelSize;
        public Size ShowVisitedSize;
        public Size ResetSize;
    }

    public sealed class PlanCardLayoutResult
    {
        public int CardHeight;
        public Rectangle TitleBounds;
        public Rectangle ToggleBounds;
        public Rectangle RecoveryBounds;
        public bool RecoveryWrapped;
        public Rectangle ProgressLabelBounds;
        public Rectangle CountLabelBounds;
        public Rectangle TrackBounds;
        public Rectangle ActionPanelBounds;
        public Rectangle ShowVisitedBounds;
        public Rectangle ResetBounds;
        public bool ActionsStacked;
    }

    /// <summary>
    /// 计划卡片单一布局计算源（绝不读取任何控件 Visible 属性）。
    /// ComputePlanCardHeight 与 LayoutPlanCardInner 共用此计算结果，彻底消除双份手算不一致。
    /// 窄宽退化顺序：1) 恢复按钮先换行到标题下方；2) 操作双按钮空间不足时由并排退为纵排。
    /// </summary>
    public static class PlanCardLayout
    {
        public static PlanCardLayoutResult Compute(PlanCardLayoutInput input, WindowMetrics metrics)
        {
            if (input == null) throw new ArgumentNullException("input");
            if (metrics == null) metrics = WindowMetrics.FromDpi(WindowMetrics.BaseDpi, 100);

            int leftPad = metrics.Px(WindowMetrics.PlanCardSidePadLeft);
            int rightPad = metrics.Px(WindowMetrics.PlanCardSidePadRight);
            int topPad = metrics.Px(WindowMetrics.PlanCardTopPadding);
            int bottomPad = metrics.Px(WindowMetrics.PlanCardBottomPadding);
            int gap = metrics.Px(WindowMetrics.SpacingSM);
            int innerW = Math.Max(metrics.Px(120), input.CardWidth - leftPad - rightPad);

            var res = new PlanCardLayoutResult();

            int toggleW = Math.Max(metrics.Px(56), input.ToggleSize.Width);
            int toggleH = Math.Max(metrics.CompactButtonHeight, input.ToggleSize.Height);
            int titleH = Math.Max(metrics.Px(18), input.TitleSize.Height);
            int titleW = Math.Max(0, input.TitleSize.Width);

            int headerRowH = Math.Max(titleH, toggleH);
            int headerBottomY = topPad + headerRowH;

            res.ToggleBounds = new Rectangle(
                Math.Max(leftPad, input.CardWidth - rightPad - toggleW),
                topPad + (headerRowH - toggleH) / 2,
                toggleW,
                toggleH);
            res.TitleBounds = new Rectangle(
                leftPad,
                topPad + (headerRowH - titleH) / 2,
                Math.Min(Math.Max(metrics.Px(40), res.ToggleBounds.Left - leftPad - gap), titleW > 0 ? titleW : innerW),
                titleH);

            if (input.ShowRecoveryButton)
            {
                int recW = Math.Max(metrics.Px(76), input.RecoverySize.Width);
                int recH = Math.Max(metrics.CompactButtonHeight, input.RecoverySize.Height);
                int availBetween = res.ToggleBounds.Left - gap - (leftPad + titleW + gap);
                if (availBetween >= recW)
                {
                    int rowH = Math.Max(headerRowH, recH);
                    res.ToggleBounds = new Rectangle(res.ToggleBounds.X, topPad + (rowH - toggleH) / 2, toggleW, toggleH);
                    res.TitleBounds = new Rectangle(res.TitleBounds.X, topPad + (rowH - titleH) / 2, res.TitleBounds.Width, titleH);
                    res.RecoveryBounds = new Rectangle(res.ToggleBounds.Left - gap - recW, topPad + (rowH - recH) / 2, recW, recH);
                    res.RecoveryWrapped = false;
                    headerBottomY = topPad + rowH;
                }
                else
                {
                    // 空间不足：先将恢复按钮换行到标题行下方
                    int recY = headerBottomY + metrics.Px(6);
                    int actualRecW = Math.Min(innerW, recW);
                    res.RecoveryBounds = new Rectangle(leftPad, recY, actualRecW, recH);
                    res.RecoveryWrapped = true;
                    headerBottomY = recY + recH;
                }
            }
            else
            {
                res.RecoveryBounds = Rectangle.Empty;
                res.RecoveryWrapped = false;
            }

            if (!input.PlanModeEnabled)
            {
                res.CardHeight = headerBottomY + bottomPad;
                return res;
            }

            int row2Y = headerBottomY + metrics.Px(8);
            int countH = Math.Max(metrics.Px(22), input.CountLabelSize.Height);
            int countW = Math.Max(metrics.Px(40), input.CountLabelSize.Width);
            int progH = Math.Max(metrics.Px(16), input.ProgressLabelSize.Height);
            int progW = Math.Max(metrics.Px(40), input.ProgressLabelSize.Width);
            int statsRowH = Math.Max(countH, progH);

            res.CountLabelBounds = new Rectangle(
                Math.Max(leftPad, input.CardWidth - rightPad - countW),
                row2Y + (statsRowH - countH) / 2,
                countW,
                countH);
            res.ProgressLabelBounds = new Rectangle(
                leftPad,
                row2Y + (statsRowH - progH) / 2,
                Math.Min(Math.Max(metrics.Px(40), res.CountLabelBounds.Left - leftPad - gap), progW),
                progH);

            int barY = row2Y + statsRowH + metrics.Px(6);
            int trackH = Math.Max(5, metrics.Px(6));
            res.TrackBounds = new Rectangle(leftPad, barY, innerW, trackH);

            int actionY = barY + trackH + metrics.Px(10);
            int resetW = Math.Max(metrics.Px(76), input.ResetSize.Width);
            int resetH = Math.Max(metrics.CompactButtonHeight, input.ResetSize.Height);
            int showW = Math.Max(metrics.Px(88), input.ShowVisitedSize.Width);
            int showH = Math.Max(metrics.CompactButtonHeight, input.ShowVisitedSize.Height);
            int sharedBtnH = Math.Max(resetH, input.ShowVisitedButton ? showH : resetH);

            if (input.ShowVisitedButton)
            {
                int neededSideBySide = showW + gap + resetW;
                if (innerW >= neededSideBySide)
                {
                    res.ActionsStacked = false;
                    res.ActionPanelBounds = new Rectangle(leftPad, actionY, innerW, sharedBtnH);
                    res.ResetBounds = new Rectangle(innerW - resetW, 0, resetW, sharedBtnH);
                    res.ShowVisitedBounds = new Rectangle(res.ResetBounds.Left - gap - showW, 0, showW, sharedBtnH);
                }
                else
                {
                    // 空间不足：纵排双键，保证任何宽屏/窄屏/200% DPI 均不裁切
                    res.ActionsStacked = true;
                    int btnGapY = metrics.Px(6);
                    int fullBtnW = Math.Max(metrics.Px(80), innerW);
                    res.ActionPanelBounds = new Rectangle(leftPad, actionY, innerW, sharedBtnH * 2 + btnGapY);
                    res.ShowVisitedBounds = new Rectangle(0, 0, fullBtnW, sharedBtnH);
                    res.ResetBounds = new Rectangle(0, sharedBtnH + btnGapY, fullBtnW, sharedBtnH);
                }
            }
            else
            {
                res.ActionsStacked = false;
                res.ActionPanelBounds = new Rectangle(leftPad, actionY, innerW, resetH);
                int clampedResetW = Math.Min(innerW, resetW);
                res.ResetBounds = new Rectangle(innerW - clampedResetW, 0, clampedResetW, resetH);
                res.ShowVisitedBounds = Rectangle.Empty;
            }

            // 距卡底至少 10 逻辑像素
            res.CardHeight = res.ActionPanelBounds.Bottom + bottomPad;
            return res;
        }
    }
}
