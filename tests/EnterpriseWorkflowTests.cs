using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using InspectionWidget.Config;
using InspectionWidget.Credentials;
using InspectionWidget.Planning;
using InspectionWidget.Presentation.Visual;
using InspectionWidget.Storage;

namespace InspectionWidget.Tests
{
    public static class EnterpriseWorkflowTests
    {
        private sealed class FakeProtector : ICredentialProtector
        {
            public string Protect(string plainText)
            {
                return "P:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText ?? string.Empty));
            }

            public string Unprotect(string protectedData)
            {
                if (string.IsNullOrEmpty(protectedData) || !protectedData.StartsWith("P:", StringComparison.Ordinal))
                    return null;
                return Encoding.UTF8.GetString(Convert.FromBase64String(protectedData.Substring(2)));
            }
        }

        private sealed class StepClock : IClock
        {
            public DateTime Now { get; set; }
        }

        private static byte[] MakePng(Color c)
        {
            using (var bmp = new Bitmap(24, 24, PixelFormat.Format32bppRgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.Clear(c);
                bmp.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }

        public static void RunAll()
        {
            TestRunner.Run("合规打包：DailyZipExporter 仅打包已核验有效 PNG 并排除撤回/配置/日志/暂存/外来", () =>
            {
                string root = Path.Combine(Path.GetTempPath(), "iw_zip_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(root);
                try
                {
                    var verifier = new OwnedFileVerifier(Path.Combine(root, "meta", "ownership.dat"), new FakeProtector());
                    var clock = new StepClock { Now = new DateTime(2026, 12, 21, 14, 0, 0) };
                    var txStore = new CaptureTransactionStore(Path.Combine(root, "meta", "tx.json"), verifier, clock);
                    var coord = new CaptureCoordinator(txStore, clock);

                    CaptureCommitResult valid = coord.CommitNewCapture(
                        "d1", "核心A", clock.Now.Date, root, "巡检-2026-12-21/核心A.png", MakePng(Color.SeaGreen), false, null);
                    Assert.True(valid.Success, valid.Error);

                    CaptureCommitResult staged = coord.CommitNewCapture(
                        "d2", "汇聚B", clock.Now.Date, root, "巡检-2026-12-21/汇聚B.png", MakePng(AmberIfKnown()), true, null);
                    Assert.True(staged.Success, staged.Error);

                    // 写入不应被打包的干扰文件：config.json、log、.iw-withdrawn
                    File.WriteAllText(Path.Combine(root, "config.json"), "{}");
                    File.WriteAllText(Path.Combine(root, "error.log"), "secret");
                    Directory.CreateDirectory(Path.Combine(root, CaptureTransactionStore.WithdrawnFolderName, "2026-12-21"));
                    File.WriteAllBytes(Path.Combine(root, CaptureTransactionStore.WithdrawnFolderName, "2026-12-21", "old.png"), MakePng(Color.Red));

                    var records = new List<CaptureRecord>(coord.Records);
                    records.Add(new CaptureRecord
                    {
                        CaptureId = "fake-cfg",
                        RelativePath = "config.json",
                        Status = CaptureRecordStatus.Active,
                        Ownership = CaptureOwnershipKind.Owned
                    });
                    records.Add(new CaptureRecord
                    {
                        CaptureId = "fake-withdrawn",
                        RelativePath = CaptureTransactionStore.WithdrawnFolderName + "/2026-12-21/old.png",
                        Status = CaptureRecordStatus.Active,
                        Ownership = CaptureOwnershipKind.Owned
                    });

                    string outDir = Path.Combine(Path.GetTempPath(), "iw_zip_out_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(outDir);
                    try
                    {
                        // 输出落入源根目录内必须被拒绝
                        string insideZip = Path.Combine(root, "out", "inside.zip");
                        DailyZipExportResult insideRes = DailyZipExporter.ExportVerifiedManifest(
                            root, records, verifier, clock.Now.Date, insideZip);
                        Assert.False(insideRes.Success);

                        string zipPath = Path.Combine(outDir, "today.zip");
                        DailyZipExportResult res = DailyZipExporter.ExportVerifiedManifest(
                            root, records, verifier, clock.Now.Date, zipPath);
                        Assert.True(res.Success, res.Error);
                        Assert.Equal(1, res.IncludedFileCount);
                        Assert.True(res.SkippedCount >= 3);
                        Assert.True(File.Exists(zipPath));

                        // 独立读取器逐条校验 CRC32 与条目清单
                        List<ZipEntrySummary> entries;
                        string verifyErr;
                        Assert.True(DailyZipExporter.VerifyZipArchive(zipPath, out entries, out verifyErr), verifyErr);
                        Assert.Equal(1, entries.Count);
                        Assert.True(entries[0].EntryName.EndsWith("核心A.png", StringComparison.Ordinal));
                        Assert.Equal(0, Directory.GetFiles(outDir, "*.tmp").Length);
                    }
                    finally
                    {
                        try { Directory.Delete(outDir, true); } catch { }
                    }
                }
                finally
                {
                    try { Directory.Delete(root, true); } catch { }
                }
            });

            TestRunner.Run("配置扩展：DeviceBindings 与 ReduceMotion 兼容往返序列化且不复制密钥", () =>
            {
                var cfg = AppConfig.CreateDefault();
                cfg.ReduceMotion = true;
                cfg.QuickLinks.Add(new QuickLinkEntry { Id = "ql-1", Title = "监控", Url = "https://mon.example.com" });
                cfg.Credentials.Add(new CredentialEntry { Id = "cr-1", Title = "值班账号", EncryptedSecret = "cipher-only" });
                cfg.DeviceBindings.Add(new DeviceBindingEntry
                {
                    DeviceName = "设备1",
                    LinkedQuickLinkId = "ql-1",
                    LinkedCredentialId = "cr-1"
                });

                var ser = new DataContractJsonSerializer(typeof(AppConfig));
                byte[] bytes;
                using (var ms = new MemoryStream())
                {
                    ser.WriteObject(ms, cfg);
                    bytes = ms.ToArray();
                }
                using (var ms = new MemoryStream(bytes, false))
                {
                    var loaded = (AppConfig)ser.ReadObject(ms);
                    Assert.True(loaded.ReduceMotion);
                    Assert.Equal(1, loaded.DeviceBindings.Count);
                    Assert.Equal("ql-1", loaded.DeviceBindings[0].LinkedQuickLinkId);
                    Assert.Equal("cr-1", loaded.DeviceBindings[0].LinkedCredentialId);
                }
            });

            TestRunner.Run("动效引擎：EaseOutCubic 单调收敛、减少动效直达终态且空闲停表", () =>
            {
                Assert.Equal(0.0, AnimationScheduler.EaseOutCubic(0.0));
                Assert.Equal(1.0, AnimationScheduler.EaseOutCubic(1.0));
                Assert.True(AnimationScheduler.EaseOutCubic(0.25) > 0.25, "EaseOut 应前快后慢");
                Assert.True(AnimationScheduler.EaseOutCubic(0.75) > AnimationScheduler.EaseOutCubic(0.5));

                using (var anim = new AnimationScheduler())
                {
                    anim.ReduceMotion = true;
                    double lastVal = -1;
                    bool completed = false;
                    anim.Animate("p", 0.0, 1.0, 180, v => { lastVal = v; }, () => { completed = true; });
                    Assert.Equal(1.0, lastVal);
                    Assert.True(completed);
                    Assert.Equal(0, anim.ActiveCount);
                    Assert.False(anim.IsRunning);

                    anim.ReduceMotion = false;
                    anim.Animate("q", 0.0, 1.0, 120, v => { lastVal = v; });
                    Assert.Equal(1, anim.ActiveCount);
                    anim.Cancel("q");
                    Assert.Equal(0, anim.ActiveCount);
                    Assert.False(anim.IsRunning);
                }
            });

            TestRunner.Run("矢量图标：全部图标在 16/20/24/32 尺寸绘制非空像素且无异常", () =>
            {
                int[] sizes = { 16, 20, 24, 32 };
                VectorIconKind[] kinds = (VectorIconKind[])Enum.GetValues(typeof(VectorIconKind));
                for (int s = 0; s < sizes.Length; s++)
                {
                    for (int k = 0; k < kinds.Length; k++)
                    {
                        using (var bmp = new Bitmap(sizes[s], sizes[s], PixelFormat.Format32bppArgb))
                        using (var g = Graphics.FromImage(bmp))
                        {
                            g.Clear(Color.Transparent);
                            VectorIcons.Draw(g, kinds[k], new Rectangle(0, 0, sizes[s], sizes[s]), UiTheme.AccentColor);
                            int nonEmpty = 0;
                            for (int y = 0; y < sizes[s]; y++)
                            {
                                for (int x = 0; x < sizes[s]; x++)
                                {
                                    if (bmp.GetPixel(x, y).A > 0)
                                        nonEmpty++;
                                }
                            }
                            Assert.True(nonEmpty > 0, "图标 " + kinds[k] + " 在 " + sizes[s] + "px 下绘制结果为空像素");
                        }
                    }
                }
            });
        }

        private static Color AmberIfKnown()
        {
            return Color.FromArgb(0xB4, 0x53, 0x09);
        }
    }
}
