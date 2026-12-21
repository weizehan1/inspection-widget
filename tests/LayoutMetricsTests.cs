using System;
using System.Drawing;
using InspectionWidget.Config;
using InspectionWidget.Presentation.Layout;

namespace InspectionWidget.Tests
{
    public static class LayoutMetricsTests
    {
        public static void RunAll()
        {
            TestRunner.Run("布局度量：WindowMetrics 25组 DPI×缩放矩阵单调且无二次缩放", () =>
            {
                double[] dpis = { 96, 120, 144, 168, 192 };
                int[] percents = { 100, 125, 150, 175, 200 };
                for (int i = 0; i < dpis.Length; i++)
                {
                    int prevBtn = 0;
                    for (int j = 0; j < percents.Length; j++)
                    {
                        var m = WindowMetrics.FromDpi(dpis[i], percents[j]);
                        double expected = (dpis[i] / 96.0) * (percents[j] / 100.0);
                        Assert.True(Math.Abs(m.Scale - expected) < 0.001, "Scale mismatch");
                        Assert.True(m.StandardButtonHeight >= 32, "Standard min height");
                        Assert.True(m.CompactButtonHeight >= 28, "Compact min height");
                        Assert.True(m.ButtonPaddingX >= 8, "PadX min 8");
                        Assert.True(m.ButtonPaddingY >= 4, "PadY min 4");
                        Assert.True(m.StandardButtonHeight >= prevBtn, "Monotonic height");
                        prevBtn = m.StandardButtonHeight;
                    }
                }
            });

            TestRunner.Run("布局度量：非法缩放档位归一为 100% 且非法 DPI 回退 96", () =>
            {
                var m = WindowMetrics.FromDpi(double.NaN, 999);
                Assert.Equal(100, m.UserScalePercent);
                Assert.True(Math.Abs(m.Dpi - 96.0) < 0.01);
                Assert.True(Math.Abs(m.Scale - 1.0) < 0.001);
            });

            TestRunner.Run("布局度量：UiTheme.GetFonts 窗口级字体隔离不互覆", () =>
            {
                UiTheme.UiFontSet f1 = UiTheme.GetFonts(1.0);
                UiTheme.UiFontSet f2 = UiTheme.GetFonts(1.5);
                Assert.True(f2.Body.Size > f1.Body.Size, "1.5x font must be larger than 1.0x");
                Assert.True(ReferenceEquals(f1, UiTheme.GetFonts(1.0)), "Same scale reuses cached FontSet");
            });

            TestRunner.Run("防裁切矩阵：PlanCardLayout 在 25 组 DPI×缩放下不裁切且距底 >=10 逻辑px", () =>
            {
                double[] dpis = { 96, 120, 144, 168, 192 };
                int[] percents = { 100, 125, 150, 175, 200 };
                for (int i = 0; i < dpis.Length; i++)
                {
                    for (int j = 0; j < percents.Length; j++)
                    {
                        var m = WindowMetrics.FromDpi(dpis[i], percents[j]);
                        UiTheme.UiFontSet fonts = UiTheme.GetFonts(m.Scale);
                        int cardWidth = m.Px(324);

                        Size titleSz = TextMetrics.MeasureSingleLine("今日巡检计划", fonts.SmallBold);
                        Size toggleSz = TextMetrics.MeasureLongestButtonSize(new[] { "已开启", "已关闭" }, fonts.Small, m, true);
                        Size recSz = TextMetrics.MeasureLongestButtonSize(new[] { "恢复进度", "重试保存" }, fonts.Small, m, true);
                        Size progSz = TextMetrics.MeasureSingleLine("已点过", fonts.Subtitle);
                        Size cntSz = TextMetrics.MeasureSingleLine("99 / 99", fonts.MonoCounter);
                        Size showSz = TextMetrics.MeasureLongestButtonSize(new[] { "查看已点过", "只看未点过" }, fonts.Small, m, true);
                        Size resetSz = TextMetrics.MeasureButtonSize("重置本轮", fonts.Small, m, true);

                        PlanCardLayoutResult res = PlanCardLayout.Compute(new PlanCardLayoutInput
                        {
                            CardWidth = cardWidth,
                            PlanModeEnabled = true,
                            ShowRecoveryButton = true,
                            ShowVisitedButton = true,
                            TitleSize = titleSz,
                            ToggleSize = toggleSz,
                            RecoverySize = recSz,
                            ProgressLabelSize = progSz,
                            CountLabelSize = cntSz,
                            ShowVisitedSize = showSz,
                            ResetSize = resetSz
                        }, m);

                        Assert.True(res.CardHeight - res.ActionPanelBounds.Bottom >= m.Px(10),
                            "Bottom pad < 10 logical px");
                        Assert.True(res.ShowVisitedBounds.Height == res.ResetBounds.Height,
                            "Action buttons must share equal height");
                        Assert.True(res.ToggleBounds.Right <= cardWidth,
                            "Toggle out of bounds: dpi=" + dpis[i] + " scale=" + percents[j]
                            + " cardW=" + cardWidth + " toggle=" + res.ToggleBounds + " measured=" + toggleSz);
                        Assert.True(res.RecoveryBounds.Width > 0 && res.RecoveryBounds.Height >= m.CompactButtonHeight,
                            "Recovery button sized safely even before parent shown");

                        string reason;
                        Assert.True(TextMetrics.CheckNoClip("查看已点过", fonts.Small, res.ShowVisitedBounds.Size, m.ButtonPaddingX, m.ButtonPaddingY, 1, out reason), reason);
                        Assert.True(TextMetrics.CheckNoClip("只看未点过", fonts.Small, res.ShowVisitedBounds.Size, m.ButtonPaddingX, m.ButtonPaddingY, 1, out reason), reason);
                        Assert.True(TextMetrics.CheckNoClip("重置本轮", fonts.Small, res.ResetBounds.Size, m.ButtonPaddingX, m.ButtonPaddingY, 1, out reason), reason);
                        Assert.True(TextMetrics.CheckNoClip("恢复进度", fonts.Small, res.RecoveryBounds.Size, m.ButtonPaddingX, m.ButtonPaddingY, 1, out reason), reason);
                        Assert.True(TextMetrics.CheckNoClip("已开启", fonts.Small, res.ToggleBounds.Size, m.ButtonPaddingX, m.ButtonPaddingY, 1, out reason), reason);
                    }
                }
            });

            TestRunner.Run("防裁切负例：旧式过小尺寸(54x20 / 68x20 / 82x20)被 CheckNoClip 检出", () =>
            {
                var m = WindowMetrics.FromDpi(96, 100);
                UiTheme.UiFontSet fonts = UiTheme.GetFonts(1.0);
                string reason;
                Assert.False(TextMetrics.CheckNoClip("查看已点过", fonts.Small, new Size(82, 20), m.ButtonPaddingX, m.ButtonPaddingY, 1, out reason),
                    "Legacy 82x20 must fail no-clip");
                Assert.False(TextMetrics.CheckNoClip("重置本轮", fonts.Small, new Size(68, 20), m.ButtonPaddingX, m.ButtonPaddingY, 1, out reason),
                    "Legacy 68x20 must fail no-clip");
                Assert.False(TextMetrics.CheckNoClip("已开启", fonts.Small, new Size(54, 20), m.ButtonPaddingX, m.ButtonPaddingY, 1, out reason),
                    "Legacy 54x20 must fail no-clip");
            });

            TestRunner.Run("布局退化：PlanCardLayout 窄宽先换行恢复键再纵排双键", () =>
            {
                var m = WindowMetrics.FromDpi(96, 100);
                UiTheme.UiFontSet fonts = UiTheme.GetFonts(1.0);
                PlanCardLayoutResult res = PlanCardLayout.Compute(new PlanCardLayoutInput
                {
                    CardWidth = 175,
                    PlanModeEnabled = true,
                    ShowRecoveryButton = true,
                    ShowVisitedButton = true,
                    TitleSize = TextMetrics.MeasureSingleLine("今日巡检计划", fonts.SmallBold),
                    ToggleSize = TextMetrics.MeasureLongestButtonSize(new[] { "已开启", "已关闭" }, fonts.Small, m, true),
                    RecoverySize = TextMetrics.MeasureLongestButtonSize(new[] { "恢复进度", "重试保存" }, fonts.Small, m, true),
                    ProgressLabelSize = TextMetrics.MeasureSingleLine("已点过", fonts.Subtitle),
                    CountLabelSize = TextMetrics.MeasureSingleLine("10 / 20", fonts.MonoCounter),
                    ShowVisitedSize = TextMetrics.MeasureLongestButtonSize(new[] { "查看已点过", "只看未点过" }, fonts.Small, m, true),
                    ResetSize = TextMetrics.MeasureButtonSize("重置本轮", fonts.Small, m, true)
                }, m);

                Assert.True(res.RecoveryWrapped, "Recovery button should wrap when card width is narrow");
                Assert.True(res.ActionsStacked, "Action buttons should stack vertically when narrow");
                Assert.True(res.CardHeight >= res.ActionPanelBounds.Bottom + 10);
            });

            TestRunner.Run("布局退化：DeviceRowLayout 窄宽时操作按钮换行且不裁切", () =>
            {
                var m = WindowMetrics.FromDpi(96, 100);
                UiTheme.UiFontSet fonts = UiTheme.GetFonts(1.0);
                Size unmarkSz = TextMetrics.MeasureButtonSize("恢复未点", fonts.Small, m, true);
                Size statusSz = TextMetrics.MeasureLongestButtonSize(new[] { "待截图", "已点过", "等待选窗" }, fonts.Small, m, true, 0);

                DeviceRowLayoutResult wide = DeviceRowLayout.Compute(320, 42, m, true, unmarkSz, statusSz, 20);
                Assert.False(wide.Stacked);
                Assert.True(wide.UnmarkBounds.Right <= 320);
                Assert.True(wide.NameBounds.Right <= wide.StatusBounds.Left);

                DeviceRowLayoutResult narrow = DeviceRowLayout.Compute(170, 42, m, true, unmarkSz, statusSz, 20);
                Assert.True(narrow.Stacked, "Narrow device row must stack unmark button: unmark=" + unmarkSz + " status=" + statusSz);
                Assert.True(narrow.RowHeight >= narrow.UnmarkBounds.Bottom);
            });

            TestRunner.Run("布局度量：PlanCardLayout 关闭态紧凑且不返回操作区", () =>
            {
                var m = WindowMetrics.FromDpi(96, 100);
                PlanCardLayoutResult res = PlanCardLayout.Compute(new PlanCardLayoutInput
                {
                    CardWidth = 324,
                    PlanModeEnabled = false,
                    ShowRecoveryButton = false,
                    ShowVisitedButton = true,
                    TitleSize = new Size(90, 18),
                    ToggleSize = new Size(64, 28)
                }, m);
                Assert.True(res.CardHeight >= 48 && res.CardHeight <= 64, "Collapsed height=" + res.CardHeight);
                Assert.Equal(Rectangle.Empty, res.RecoveryBounds);
                Assert.Equal(Rectangle.Empty, res.ShowVisitedBounds);
            });
        }
    }
}
