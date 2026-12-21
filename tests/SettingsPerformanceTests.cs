using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using InspectionWidget.Config;
using InspectionWidget.Presentation.Layout;
using InspectionWidget.Presentation.Settings;

namespace InspectionWidget.Tests
{
    public static class SettingsPerformanceTests
    {
        public static void RunAll()
        {
            TestRunner.Run("性能：1000台设备 O(n) 两遍查重 P95 <= 5ms", () =>
            {
                var names = new List<string>(1000);
                for (int i = 0; i < 1000; i++)
                    names.Add("核心节点-" + (i + 1).ToString("D4"));

                // 预热 JIT
                int idx;
                Assert.Null(DeviceNameValidator.ValidateAllWithIndex(names, false, out idx));
                Assert.Equal(-1, idx);

                var samples = new List<double>(25);
                var sw = new Stopwatch();
                for (int run = 0; run < 25; run++)
                {
                    sw.Restart();
                    string err = DeviceNameValidator.ValidateAllWithIndex(names, false, out idx);
                    sw.Stop();
                    Assert.Null(err);
                    samples.Add(sw.Elapsed.TotalMilliseconds);
                }
                samples.Sort();
                double p95 = samples[(int)Math.Ceiling(samples.Count * 0.95) - 1];
                Assert.True(p95 <= 5.0, "1000台校验 P95 超标: " + p95.ToString("F2") + " ms");
            });

            TestRunner.Run("查重语义：两遍哈希保持首错行顺序、大小写不敏感、空白策略与保留名", () =>
            {
                int idx;
                Assert.NotNull(DeviceNameValidator.ValidateAllWithIndex(new[] { "A", "", "B" }, false, out idx));
                Assert.Equal(1, idx);
                Assert.Null(DeviceNameValidator.ValidateAllWithIndex(new[] { "A", "", "B" }, true, out idx));
                Assert.Equal(-1, idx);
                Assert.NotNull(DeviceNameValidator.ValidateAllWithIndex(new[] { "srv01", "ok", "SRV01" }, false, out idx));
                Assert.Equal(0, idx);
                Assert.NotNull(DeviceNameValidator.ValidateAllWithIndex(new[] { "ok", "COM1.png" }, false, out idx));
                Assert.Equal(1, idx);
            });

            TestRunner.Run("设置布局：StorageLayout 缓存命中与最多两遍滚动条扣减", () =>
            {
                var layout = new StorageLayout();
                var m = WindowMetrics.FromDpi(96, 100);
                var input = new StorageLayoutInput
                {
                    ClientWidth = 560,
                    ClientHeight = 320,
                    Metrics = m,
                    ScrollBarWidth = 17,
                    ContentVersion = 1,
                    StatusVisible = false,
                    InputHeight = 28,
                    LabelWidth = 104,
                    ChangeBtnSize = new Size(80, 32),
                    UsbSelectBtnSize = new Size(80, 32),
                    UsbClearBtnSize = new Size(64, 32),
                    AutoClearSize = new Size(200, 24),
                    PlanModeSize = new Size(160, 24),
                    HideTrueSize = new Size(140, 24),
                    HideFalseSize = new Size(160, 24),
                    ModeAutoSize = new Size(110, 24),
                    ModePrintWindowSize = new Size(130, 24),
                    ModeBitBltSize = new Size(110, 24)
                };

                StorageLayoutResult r1 = layout.Measure(input);
                Assert.True(r1.PassCount <= 2, "Must not exceed 2 passes");
                Assert.True(r1.NeedsVerticalScroll, "Short height should trigger vertical scroll deduction");
                Assert.True(r1.ChangeBtnBounds.Height >= 32, "Standard button min height 32");
                Assert.True(r1.ChangeBtnBounds.Right <= 560 - 17, "Must fit inside scrollbar-deducted width");

                StorageLayoutResult r2 = layout.Measure(input);
                Assert.True(ReferenceEquals(r1, r2), "Identical key must hit cache");
                Assert.Equal(1, layout.CacheHits);
                Assert.Equal(1, layout.CacheMisses);

                input.StatusVisible = true;
                input.StatusWrappedHeight = 20;
                StorageLayoutResult r3 = layout.Measure(input);
                Assert.False(ReferenceEquals(r1, r3), "Status change must invalidate cache");
                Assert.True(r3.TotalContentHeight > r1.TotalContentHeight, "Visible status should expand height");
            });

            TestRunner.Run("设置Presenter：懒加载注册表与冻结保存快照隔离", () =>
            {
                int builtCount = 0;
                var presenter = new SettingsPresenter(5, delegate(int idx)
                {
                    builtCount++;
                    return true;
                });
                presenter.MarkPageBuilt(0);
                Assert.True(presenter.IsPageBuilt(0));
                Assert.False(presenter.IsPageBuilt(3));
                Assert.True(presenter.EnsurePageBuilt(3));
                Assert.Equal(1, builtCount);
                Assert.True(presenter.EnsurePageBuilt(3));
                Assert.Equal(1, builtCount);

                presenter.SaveScrollY(3, 148);
                Assert.Equal(148, presenter.GetScrollY(3));

                var draft = SettingsDraft.FromConfig(AppConfig.CreateDefault(), "rev-1");
                draft.Devices[0].Name = "A";
                SettingsSaveSnapshot snap = SettingsPresenter.FreezeSnapshot(draft, null);
                draft.Devices[0].Name = "B";
                Assert.Equal("A", snap.DeviceNames[0]);
                Assert.Equal("rev-1", snap.SavedRevision);
            });

            TestRunner.Run("性能：1000台设备绑定/草稿冻结资源有界且无 O(n^2) 退化", () =>
            {
                var cfg = AppConfig.CreateDefault();
                cfg.Devices = new List<string>(1000);
                for (int i = 0; i < 1000; i++)
                    cfg.Devices.Add("NODE-" + (i + 1).ToString("D4"));
                cfg.EnsureStableIds();

                var sw = Stopwatch.StartNew();
                var draft = SettingsDraft.FromConfig(cfg, "rev-1000");
                SettingsSaveSnapshot snap = SettingsPresenter.FreezeSnapshot(draft, null);
                sw.Stop();
                Assert.Equal(1000, snap.DeviceNames.Count);
                Assert.True(sw.ElapsedMilliseconds <= 500, "1000台草稿冻结耗时过长：" + sw.ElapsedMilliseconds + "ms");

                var preview = InspectionWidget.Storage.DailyZipExporter.PreviewExport(
                    null, new List<InspectionWidget.Planning.CaptureRecord>(), null, DateTime.Today, null);
                Assert.False(preview.CanExport);
                Assert.Equal(0, preview.Included.Count);
            });
        }
    }
}
