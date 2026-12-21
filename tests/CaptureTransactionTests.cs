using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using InspectionWidget.Credentials;
using InspectionWidget.Planning;
using InspectionWidget.Presentation.Controls;
using InspectionWidget.Storage;

namespace InspectionWidget.Tests
{
    public static class CaptureTransactionTests
    {
        private sealed class FixedClock : IClock
        {
            public DateTime Now { get; set; }
        }

        private sealed class TestProtector : ICredentialProtector
        {
            public string Protect(string plainText)
            {
                return "ENC:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText ?? string.Empty));
            }

            public string Unprotect(string protectedData)
            {
                if (string.IsNullOrEmpty(protectedData) || !protectedData.StartsWith("ENC:", StringComparison.Ordinal))
                    return null;
                try
                {
                    return Encoding.UTF8.GetString(Convert.FromBase64String(protectedData.Substring(4)));
                }
                catch
                {
                    return null;
                }
            }
        }

        private static byte[] MakeValidPngBytes(Color color, int width = 32, int height = 24)
        {
            using (var bmp = new Bitmap(width, height, PixelFormat.Format32bppRgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.Clear(color);
                bmp.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }

        public static void RunAll()
        {
            TestRunner.Run("迁移v1→v2：保留原进度、旧图归属标未知且隔离外来路径", () =>
            {
                string root = CreateTempDir();
                try
                {
                    string inside = Path.Combine(root, "巡检-2026-12-21", "核心A.png");
                    string outside = Path.Combine(Path.GetTempPath(), "foreign-" + Guid.NewGuid().ToString("N") + ".png");
                    var v1 = new InspectionProgressSnapshot
                    {
                        SchemaVersion = 1,
                        Date = new DateTime(2026, 12, 21),
                        RoundId = "round-abc",
                        Devices = new List<string> { "核心A", "汇聚B" },
                        VisitedDevices = new List<string> { "核心A" },
                        CompletionPrompted = false,
                        CompletionPending = false,
                        SavedPaths = new List<string> { inside, outside }
                    };

                    string warning;
                    InspectionProgressSnapshot v2 = ProgressMigration.MigrateV1ToV2(v1, root, out warning);
                    Assert.Equal(2, v2.SchemaVersion);
                    Assert.Equal(v1.RoundId, v2.RoundId);
                    Assert.Equal(1, v2.VisitedDevices.Count);
                    Assert.Equal("核心A", v2.VisitedDevices[0]);
                    Assert.Equal(1, v2.CaptureRecords.Count);
                    Assert.Equal(CaptureOwnershipKind.Unknown, v2.CaptureRecords[0].Ownership);
                    Assert.Equal(1, v2.LegacyExternalPaths.Count);
                    Assert.Equal(outside, v2.LegacyExternalPaths[0]);
                    Assert.True(!string.IsNullOrEmpty(warning));
                    Assert.True(v2.DeviceIds.ContainsKey("核心A"));
                }
                finally { CleanupDir(root); }
            });

            TestRunner.Run("安全归属：拒绝路径穿越/ADS/绝对路径并检出内容篡改", () =>
            {
                string root = CreateTempDir();
                try
                {
                    Assert.False(OwnedFileVerifier.IsSafeRelativePath("../evil.png"));
                    Assert.False(OwnedFileVerifier.IsSafeRelativePath("a/b/../../c.png"));
                    Assert.False(OwnedFileVerifier.IsSafeRelativePath("a/file.png:stream"));
                    Assert.False(OwnedFileVerifier.IsSafeRelativePath("/etc/passwd"));
                    Assert.True(OwnedFileVerifier.IsSafeRelativePath("巡检-2026-12-21/核心A.png"));

                    string ledger = Path.Combine(root, "meta", "ownership.dat");
                    var verifier = new OwnedFileVerifier(ledger, new TestProtector());
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 10, 0, 0) };
                    var txStore = new CaptureTransactionStore(Path.Combine(root, "meta", "tx.json"), verifier, clock);
                    byte[] png = MakeValidPngBytes(Color.SteelBlue);
                    string rel = "巡检-2026-12-21/核心A.png";

                    CaptureCommitResult commit = txStore.CommitImageBytes(
                        "cap-1", "dev-1", clock.Now.Date, root, rel, png, false, null);
                    Assert.True(commit.Success, commit.Error);

                    // 归属索引已加密落盘（不含明文路径）
                    string rawLedger = File.ReadAllText(ledger);
                    Assert.True(rawLedger.StartsWith("ENC:", StringComparison.Ordinal));
                    Assert.False(rawLedger.Contains("核心A.png"));

                    string reason;
                    Assert.Equal(CaptureOwnershipKind.Owned,
                        verifier.VerifyFileOwnership("cap-1", root, "dev-1", clock.Now.Date, rel, out reason));

                    // 篡改磁盘文件内容后必须判为 Tampered
                    File.WriteAllBytes(commit.FullPath, MakeValidPngBytes(Color.Red));
                    Assert.Equal(CaptureOwnershipKind.Tampered,
                        verifier.VerifyFileOwnership("cap-1", root, "dev-1", clock.Now.Date, rel, out reason));

                    // 错误设备 ID 伪造必须被拒绝
                    Assert.Equal(CaptureOwnershipKind.Tampered,
                        verifier.VerifyFileOwnership("cap-1", root, "dev-fake", clock.Now.Date, rel, out reason));
                }
                finally { CleanupDir(root); }
            });

            TestRunner.Run("事务恢复：故障注入 Prepared 自动清理，ImageApplied 冻结待核对", () =>
            {
                string root = CreateTempDir();
                try
                {
                    string ledger = Path.Combine(root, "meta", "ownership.dat");
                    string journal = Path.Combine(root, "meta", "tx.json");
                    var verifier = new OwnedFileVerifier(ledger, new TestProtector());
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 10, 5, 0) };
                    var txStore = new CaptureTransactionStore(journal, verifier, clock);

                    // 1. 注入 after-prepared 故障：目标文件不应存在，临时文件应被恢复清理
                    txStore.FaultInjector = delegate(string stage)
                    {
                        if (stage == "after-prepared") throw new IOException("模拟断电");
                    };
                    CaptureCommitResult r1 = txStore.CommitImageBytes(
                        "cap-p", "dev-1", clock.Now.Date, root, "2026-12-21/a.png", MakeValidPngBytes(Color.Green), false, null);
                    Assert.False(r1.Success);
                    Assert.False(File.Exists(Path.Combine(root, "2026-12-21", "a.png")));

                    List<string> warn1;
                    var frozen1 = txStore.RecoverPendingTransactions(out warn1);
                    Assert.Equal(0, frozen1.Count);
                    Assert.Equal(0, Directory.GetFiles(Path.Combine(root, "2026-12-21"), ".iw-tmp-*").Length);

                    // 2. 注入 after-image-applied 故障：文件保留但被冻结为 NeedsReview（不静默删除）
                    txStore.FaultInjector = delegate(string stage)
                    {
                        if (stage == "after-image-applied") throw new IOException("模拟写入进度前崩溃");
                    };
                    CaptureCommitResult r2 = txStore.CommitImageBytes(
                        "cap-ia", "dev-1", clock.Now.Date, root, "2026-12-21/b.png", MakeValidPngBytes(Color.Blue), false, null);
                    Assert.False(r2.Success);
                    Assert.True(r2.FrozenForReview);
                    Assert.True(File.Exists(Path.Combine(root, "2026-12-21", "b.png")), "不得静默删除用户已落盘文件");

                    txStore.FaultInjector = null;
                    var coord = new CaptureCoordinator(txStore, clock);
                    List<string> warn2 = coord.RunRecoveryOnStartup();
                    Assert.True(warn2.Count > 0);
                    CaptureRecord frozenRec = coord.FindByCaptureId("cap-ia");
                    Assert.NotNull(frozenRec);
                    Assert.Equal(CaptureRecordStatus.NeedsReview, frozenRec.Status);
                }
                finally { CleanupDir(root); }
            });

            TestRunner.Run("无损纠错：原位重截、撤回备份与原位恢复闭环且拒覆未知归属", () =>
            {
                string root = CreateTempDir();
                try
                {
                    var verifier = new OwnedFileVerifier(Path.Combine(root, "meta", "ownership.dat"), new TestProtector());
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 11, 0, 0) };
                    var txStore = new CaptureTransactionStore(Path.Combine(root, "meta", "tx.json"), verifier, clock);
                    var coord = new CaptureCoordinator(txStore, clock);

                    byte[] img1 = MakeValidPngBytes(Color.Navy);
                    byte[] img2 = MakeValidPngBytes(Color.DarkOrange);
                    string rel = "巡检-2026-12-21/交换机A.png";

                    CaptureCommitResult c1 = coord.CommitNewCapture("dev-sw", "交换机A", clock.Now.Date, root, rel, img1, false, null);
                    Assert.True(c1.Success, c1.Error);
                    Assert.NotNull(coord.LastCorrectable);
                    Assert.Equal(1, coord.Revision);

                    // 坏图重截必须失败且原图字节毫发无损
                    CorrectionResult badRecap = coord.RecaptureInPlace(coord.LastCorrectable, clock.Now.Date, root, new byte[] { 1, 2, 3 }, null);
                    Assert.False(badRecap.Success);
                    Assert.Equal(OwnedFileVerifier.ComputeSha256Hex(img1), OwnedFileVerifier.ComputeSha256Hex(c1.FullPath));

                    // 合法原位重截：同路径更新、修订 +1
                    CorrectionResult goodRecap = coord.RecaptureInPlace(coord.LastCorrectable, clock.Now.Date, root, img2, null);
                    Assert.True(goodRecap.Success, goodRecap.Error);
                    Assert.Equal(2, coord.Revision);
                    Assert.Equal(OwnedFileVerifier.ComputeSha256Hex(img2), OwnedFileVerifier.ComputeSha256Hex(c1.FullPath));

                    // 未知归属文件拒绝原位重截
                    var unknown = goodRecap.UpdatedRecord.Clone();
                    unknown.Ownership = CaptureOwnershipKind.Unknown;
                    Assert.False(coord.RecaptureInPlace(unknown, clock.Now.Date, root, img1, null).Success);

                    // 撤回至受保护备份区 + 原位恢复
                    CorrectionResult w = coord.WithdrawCapture(goodRecap.UpdatedRecord, root, clock.Now.Date);
                    Assert.True(w.Success, w.Error);
                    Assert.False(File.Exists(c1.FullPath));
                    Assert.True(File.Exists(Path.Combine(root, w.WithdrawnBackupPath.Replace('/', Path.DirectorySeparatorChar))));

                    CorrectionResult rest = coord.RestoreWithdrawn(w.UpdatedRecord, root, clock.Now.Date);
                    Assert.True(rest.Success, rest.Error);
                    Assert.True(File.Exists(c1.FullPath));
                    Assert.Equal(OwnedFileVerifier.ComputeSha256Hex(img2), OwnedFileVerifier.ComputeSha256Hex(c1.FullPath));
                }
                finally { CleanupDir(root); }
            });

            TestRunner.Run("缩略图缓存：LRU 上限 8 张且解码后立即释放文件句柄不锁盘", () =>
            {
                string root = CreateTempDir();
                try
                {
                    using (var cache = new ThumbnailCache())
                    {
                        string path = Path.Combine(root, "sample.png");
                        File.WriteAllBytes(path, MakeValidPngBytes(Color.Teal, 64, 48));
                        Bitmap thumb = ThumbnailCache.DecodeThumbnailUnbuffered(path, 48, 48);
                        Assert.NotNull(thumb);
                        // 解码完毕立刻删除原文件：Windows/POSIX 均不得因流未关而锁死
                        File.Delete(path);
                        Assert.False(File.Exists(path));
                        cache.Put("k0", thumb);

                        for (int i = 1; i <= 12; i++)
                            cache.Put("k" + i, new Bitmap(32, 32));
                        Assert.Equal(ThumbnailCache.MaxEntries, cache.Count);
                        Bitmap evicted;
                        Assert.False(cache.TryGetClone("k0", out evicted));
                        Bitmap kept;
                        Assert.True(cache.TryGetClone("k12", out kept));
                        if (kept != null) kept.Dispose();
                    }
                }
                finally { CleanupDir(root); }
            });
        }

        private static string CreateTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "iw_tx_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void CleanupDir(string dir)
        {
            try
            {
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    Directory.Delete(dir, true);
            }
            catch
            {
            }
        }
    }
}
