using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Threading;
using InspectionWidget.Capture;
using InspectionWidget.Config;
using InspectionWidget.Credentials;
using InspectionWidget.Planning;
using InspectionWidget.Storage;

namespace InspectionWidget.Tests
{
    /// <summary>
    /// 轮次 6 单点终极封口反例回归测试套件：
    /// 覆盖 Astra 轮次 5 唯一 P0（roots/default 旧账本与事务日志迁移顺序、占用/损坏/中断 fail-closed 阻断与幂等恢复），
    /// 以及 3 处微加固（跨日缺轮次预检拒绝、同修订 Ownership 改写内容冲突检测与 IsProgressConflict 状态）。
    /// </summary>
    public static class Round6CounterexampleTests
    {
        private sealed class FakeProtector : ICredentialProtector
        {
            public string Protect(string plainText)
            {
                return "R6:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText ?? string.Empty));
            }

            public string Unprotect(string protectedData)
            {
                if (string.IsNullOrEmpty(protectedData) || !protectedData.StartsWith("R6:", StringComparison.Ordinal))
                    throw new System.Security.Cryptography.CryptographicException("bad cipher");
                return Encoding.UTF8.GetString(Convert.FromBase64String(protectedData.Substring(3)));
            }
        }

        private sealed class FixedClock : IClock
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

        private static string TempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "iw-r6-" + Guid.NewGuid().ToString("N").Substring(0, 10));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void Cleanup(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        private static CaptureRecord SeedLegacyAfterProgressCrash(
            string defaultDir,
            string targetRoot,
            IClock clock,
            ICredentialProtector protector,
            out string relA,
            out string defaultJournalPath,
            out string defaultLedgerPath)
        {
            Directory.CreateDirectory(defaultDir);
            Directory.CreateDirectory(targetRoot);
            defaultLedgerPath = Path.Combine(defaultDir, "ownership.ledger.dat");
            defaultJournalPath = Path.Combine(defaultDir, "capture-tx.journal.json");

            var defaultVerifier = new OwnedFileVerifier(defaultLedgerPath, protector);
            var defaultTx = new CaptureTransactionStore(defaultJournalPath, defaultVerifier, clock);
            var defaultCoord = new CaptureCoordinator(defaultTx, clock);

            relA = "2026-12-21/A.png";
            byte[] pngA = MakePng(Color.DarkRed);

            // 模拟 after-progress 阶段强杀：文件已落位、归属凭证已写入 roots/default、事务日志停在 ProgressCommitted
            defaultTx.FaultInjector = delegate(string stage)
            {
                if (stage == "after-progress")
                    throw new IOException("模拟 after-progress 崩溃中断");
            };

            CaptureRecord captured = null;
            CaptureCommitResult res = defaultCoord.CommitNewCapture(
                "dev-a", "A", clock.Now.Date, "r-legacy", targetRoot, relA, pngA, false,
                delegate(CaptureRecord rec)
                {
                    captured = rec.Clone();
                    return true;
                });
            Assert.False(res.Success);
            Assert.NotNull(captured);

            // 将日志重置为尚未被恢复冻结的 ProgressCommitted 状态，模拟进程在 after-progress 瞬间被强杀
            var jRaw = new CaptureTransactionJournal(defaultJournalPath, new AtomicConfigWriter(), PlatformFileIdentityInspector.Instance);
            CaptureTxJournalDoc doc;
            string err;
            Assert.True(jRaw.TryLoad(out doc, out err), err);
            doc.FrozenItems.Clear();
            Assert.True(doc.Entries.Count > 0);
            doc.Entries[doc.Entries.Count - 1].Phase = CaptureTxPhase.ProgressCommitted;
            Assert.True(jRaw.TrySave(doc, out err), err);

            return captured;
        }

        private static void AssertPreviewAndExportReject(
            string targetRoot,
            CaptureRecord recA,
            OwnedFileVerifier targetVerifier,
            CaptureTransactionStore targetTx,
            DateTime date,
            string outZip,
            string context)
        {
            if (File.Exists(outZip))
                File.Delete(outZip);

            var records = new List<CaptureRecord> { recA.Clone() };
            DailyZipPreview preview = DailyZipExporter.PreviewExport(targetRoot, records, targetVerifier, targetTx, date, outZip);
            Assert.False(preview.CanExport, context + "：预览必须拒绝放行未完成图 A！");
            Assert.Equal(0, preview.Included.Count);

            DailyZipExportResult exp = DailyZipExporter.ExportVerifiedManifest(
                targetRoot,
                new[]
                {
                    new DailyZipManifestEntry
                    {
                        CaptureId = recA.CaptureId,
                        Revision = recA.Revision,
                        Sha256Hex = recA.Sha256Hex,
                        EntryName = recA.RelativePath,
                        DeviceId = recA.DeviceId,
                        DeviceName = recA.DeviceName,
                        LengthBytes = recA.LengthBytes
                    }
                },
                delegate { return records; },
                targetVerifier,
                targetTx,
                date,
                outZip,
                CancellationToken.None);
            Assert.False(exp.Success, context + "：最终导出必须拒绝放行未完成图 A！");
            Assert.False(File.Exists(outZip), context + "：不得产出包含 A 的 ZIP 文件！");
        }

        public static void RunAll()
        {
            TestRunner.Run("R6_LegacyMigration_LockedOldJournal_BlocksExportAndRestartsToFreezeA", () =>
            {
                string dir = TempDir();
                try
                {
                    string meta = Path.Combine(dir, "meta");
                    string defaultDir = Path.Combine(meta, "roots", "default");
                    string targetRoot = Path.Combine(dir, "target-root");
                    string isoTarget = CaptureDirectoryLock.BuildIsolatedMetadataDir(meta, targetRoot);
                    Directory.CreateDirectory(isoTarget);

                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 14, 0, 0) };
                    var protector = new FakeProtector();
                    string relA, defaultJournal, defaultLedger;
                    CaptureRecord recA = SeedLegacyAfterProgressCrash(
                        defaultDir, targetRoot, clock, protector, out relA, out defaultJournal, out defaultLedger);

                    string targetLedger = Path.Combine(isoTarget, "ownership.ledger.dat");
                    string targetJournal = Path.Combine(isoTarget, "capture-tx.journal.json");
                    string outZip = Path.Combine(dir, "r6-locked.zip");

                    // 1. 启动迁移期间用 FileShare.None 独占旧事务日志
                    var targetVerifier = new OwnedFileVerifier(targetLedger, protector);
                    var targetTx = new CaptureTransactionStore(targetJournal, targetVerifier, clock);
                    using (var lockStream = new FileStream(defaultJournal, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        List<string> warns = targetTx.MigrateLegacyDefaultArtifacts(defaultDir, targetRoot, targetVerifier, protector);
                        Assert.True(warns != null && warns.Count > 0, "旧日志被独占占用时必须产生迁移阻断告警。");

                        // 断言：归属凭证绝未提前迁走！
                        Assert.True(File.Exists(defaultLedger), "旧日志不可读时严禁迁走或删除默认归属账本！");
                        string reason;
                        Assert.True(
                            targetVerifier.VerifyFileOwnership(recA.CaptureId, targetRoot, recA.DeviceId, clock.Now.Date, relA, out reason) != CaptureOwnershipKind.Owned,
                            "旧日志不可读时目标根归属账本不得提前拥有 A！");
                    }

                    // 2. 释放占用后（不重启），从全新 Store 验证持久化阻断生效：预览与最终导出均拒绝放行 A
                    var freshVerifier1 = new OwnedFileVerifier(targetLedger, protector);
                    var freshTx1 = new CaptureTransactionStore(targetJournal, freshVerifier1, clock);
                    string blockReason;
                    Assert.True(freshTx1.IsLegacyMigrationBlocked(out blockReason), "阻断标记必须持久化落盘！");
                    AssertPreviewAndExportReject(targetRoot, recA, freshVerifier1, freshTx1, clock.Now.Date, outZip, "释放占用后未重启");

                    // 3. 再次重启执行统一迁移：自动迁入旧日志、恢复并冻结 A、迁入凭证并清除迁移阻断标记
                    var freshVerifier2 = new OwnedFileVerifier(targetLedger, protector);
                    var freshTx2 = new CaptureTransactionStore(targetJournal, freshVerifier2, clock);
                    var freshCoord2 = new CaptureCoordinator(freshTx2, clock);
                    List<string> restartWarns = freshTx2.MigrateLegacyDefaultArtifacts(defaultDir, targetRoot, freshVerifier2, protector);
                    Assert.True(restartWarns != null && restartWarns.Count > 0, "恢复冻结 A 应保留冻结告警。");
                    Assert.False(freshTx2.IsLegacyMigrationBlocked(out blockReason), "迁移与恢复完成后应清除迁移阻断标记。");
                    Assert.False(File.Exists(defaultJournal), "迁空后默认日志应已清理。");
                    Assert.False(File.Exists(defaultLedger), "迁空后默认账本应已清理。");

                    string freezeErr;
                    List<CaptureFrozenItem> frozen = freshTx2.GetFrozenItems(out freezeErr);
                    Assert.Null(freezeErr);
                    Assert.True(frozen.Exists(delegate(CaptureFrozenItem f) { return f.CaptureId == recA.CaptureId; }), "A 必须被持久冻结！");

                    freshCoord2.LoadRecords(new[] { recA.Clone() }, recA.Revision);
                    freshCoord2.RunRecoveryOnStartup(targetRoot);
                    Assert.Equal(CaptureRecordStatus.NeedsReview, freshCoord2.FindByCaptureId(recA.CaptureId).Status);

                    AssertPreviewAndExportReject(targetRoot, recA, freshVerifier2, freshTx2, clock.Now.Date, outZip, "解锁重启恢复后");
                }
                finally { Cleanup(dir); }
            });

            TestRunner.Run("R6_LegacyMigration_CorruptOldJournal_FailClosedEvenIfDeletedUntilRepaired", () =>
            {
                string dir = TempDir();
                try
                {
                    string meta = Path.Combine(dir, "meta");
                    string defaultDir = Path.Combine(meta, "roots", "default");
                    string targetRoot = Path.Combine(dir, "target-root");
                    string isoTarget = CaptureDirectoryLock.BuildIsolatedMetadataDir(meta, targetRoot);
                    Directory.CreateDirectory(isoTarget);

                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 14, 15, 0) };
                    var protector = new FakeProtector();
                    string relA, defaultJournal, defaultLedger;
                    CaptureRecord recA = SeedLegacyAfterProgressCrash(
                        defaultDir, targetRoot, clock, protector, out relA, out defaultJournal, out defaultLedger);

                    // 保存一份合法未完成旧日志副本，然后损坏磁盘上的旧日志
                    byte[] validJournalBytes = File.ReadAllBytes(defaultJournal);
                    File.WriteAllText(defaultJournal, "{corrupt-json", Encoding.UTF8);

                    string targetLedger = Path.Combine(isoTarget, "ownership.ledger.dat");
                    string targetJournal = Path.Combine(isoTarget, "capture-tx.journal.json");
                    string outZip = Path.Combine(dir, "r6-corrupt.zip");

                    // 1. 损坏旧日志 -> fail-closed 阻断、凭证未迁走、预览导出拒绝 A
                    var ver1 = new OwnedFileVerifier(targetLedger, protector);
                    var tx1 = new CaptureTransactionStore(targetJournal, ver1, clock);
                    List<string> w1 = tx1.MigrateLegacyDefaultArtifacts(defaultDir, targetRoot, ver1, protector);
                    Assert.True(w1.Count > 0);
                    Assert.True(File.Exists(defaultLedger), "旧日志损坏时严禁迁走归属凭证！");
                    string blockReason;
                    Assert.True(tx1.IsLegacyMigrationBlocked(out blockReason));
                    string verifyReason;
                    Assert.True(ver1.VerifyFileOwnership(recA.CaptureId, targetRoot, recA.DeviceId, clock.Now.Date, relA, out verifyReason) != CaptureOwnershipKind.Owned);
                    AssertPreviewAndExportReject(targetRoot, recA, ver1, tx1, clock.Now.Date, outZip, "旧日志损坏");

                    // 2. 若旧日志在从未成功读取前被误删，重启仍不得静默解除阻断！
                    File.Delete(defaultJournal);
                    var ver2 = new OwnedFileVerifier(targetLedger, protector);
                    var tx2 = new CaptureTransactionStore(targetJournal, ver2, clock);
                    tx2.MigrateLegacyDefaultArtifacts(defaultDir, targetRoot, ver2, protector);
                    Assert.True(tx2.IsLegacyMigrationBlocked(out blockReason), "不可读旧日志消失后不得静默放行！");
                    Assert.True(File.Exists(defaultLedger), "源日志缺失且未读取前不得迁走凭证！");
                    AssertPreviewAndExportReject(targetRoot, recA, ver2, tx2, clock.Now.Date, outZip, "旧日志消失未修复");

                    // 3. 修复旧日志为合法未完成日志并重启 -> 自动完成迁入、恢复冻结 A、清除迁移阻断
                    File.WriteAllBytes(defaultJournal, validJournalBytes);
                    var ver3 = new OwnedFileVerifier(targetLedger, protector);
                    var tx3 = new CaptureTransactionStore(targetJournal, ver3, clock);
                    tx3.MigrateLegacyDefaultArtifacts(defaultDir, targetRoot, ver3, protector);
                    Assert.False(tx3.IsLegacyMigrationBlocked(out blockReason));
                    Assert.False(File.Exists(defaultJournal));
                    Assert.False(File.Exists(defaultLedger));
                    AssertPreviewAndExportReject(targetRoot, recA, ver3, tx3, clock.Now.Date, outZip, "修复旧日志重启后");
                }
                finally { Cleanup(dir); }
            });

            TestRunner.Run("R6_LegacyMigration_InterruptedMidWay_IdempotentAndFailClosed", () =>
            {
                string[] faultStages = new[] { "after-target-save-before-source-cleanup", "before-ledger-migrate" };
                for (int s = 0; s < faultStages.Length; s++)
                {
                    string stage = faultStages[s];
                    string dir = TempDir();
                    try
                    {
                        string meta = Path.Combine(dir, "meta");
                        string defaultDir = Path.Combine(meta, "roots", "default");
                        string targetRoot = Path.Combine(dir, "target-root");
                        string isoTarget = CaptureDirectoryLock.BuildIsolatedMetadataDir(meta, targetRoot);
                        Directory.CreateDirectory(isoTarget);

                        var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 14, 30, 0) };
                        var protector = new FakeProtector();
                        string relA, defaultJournal, defaultLedger;
                        CaptureRecord recA = SeedLegacyAfterProgressCrash(
                            defaultDir, targetRoot, clock, protector, out relA, out defaultJournal, out defaultLedger);

                        string targetLedger = Path.Combine(isoTarget, "ownership.ledger.dat");
                        string targetJournal = Path.Combine(isoTarget, "capture-tx.journal.json");
                        string outZip = Path.Combine(dir, "r6-mid-" + s + ".zip");

                        // 1. 中途故障中断
                        var ver1 = new OwnedFileVerifier(targetLedger, protector);
                        var tx1 = new CaptureTransactionStore(targetJournal, ver1, clock);
                        List<string> w1 = tx1.MigrateLegacyDefaultArtifacts(defaultDir, targetRoot, ver1, protector, delegate(string st)
                        {
                            if (st == stage)
                                throw new IOException("模拟迁移中断：" + st);
                        });
                        Assert.True(w1.Count > 0, stage + " 中断应产生告警。");
                        Assert.True(File.Exists(defaultLedger), stage + " 中断时归属凭证不得提前迁走！");
                        string blockReason;
                        Assert.True(tx1.IsLegacyMigrationBlocked(out blockReason), stage + " 中断必须持久化阻断标记！");
                        AssertPreviewAndExportReject(targetRoot, recA, ver1, tx1, clock.Now.Date, outZip, "中断阶段 " + stage);

                        // 2. 重启幂等重试 -> 自动完成迁移、恢复冻结 A、清除迁移阻断
                        var ver2 = new OwnedFileVerifier(targetLedger, protector);
                        var tx2 = new CaptureTransactionStore(targetJournal, ver2, clock);
                        tx2.MigrateLegacyDefaultArtifacts(defaultDir, targetRoot, ver2, protector);
                        Assert.False(tx2.IsLegacyMigrationBlocked(out blockReason), stage + " 重试后应清除迁移阻断。");
                        Assert.False(File.Exists(defaultJournal), stage + " 重试后旧日志应清理。");
                        Assert.False(File.Exists(defaultLedger), stage + " 重试后旧账本应清理。");

                        string freezeErr;
                        Assert.True(tx2.GetFrozenItems(out freezeErr).Exists(delegate(CaptureFrozenItem f) { return f.CaptureId == recA.CaptureId; }));
                        AssertPreviewAndExportReject(targetRoot, recA, ver2, tx2, clock.Now.Date, outZip, "中断重试后 " + stage);
                    }
                    finally { Cleanup(dir); }
                }
            });

            TestRunner.Run("R6_PreflightCrossDayMissingRoundId_RejectsWithoutTouchingPlan", () =>
            {
                string dir = TempDir();
                try
                {
                    string meta = Path.Combine(dir, "meta");
                    string root = Path.Combine(dir, "shots");
                    Directory.CreateDirectory(meta);
                    Directory.CreateDirectory(root);
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 20, 23, 55, 0) };
                    var store = new InspectionProgressStore(Path.Combine(meta, "progress.json"));
                    var cfg = new AppConfig { RootPath = root, PlanModeEnabled = true, Devices = new List<string> { "A" } };
                    var session = new InspectionSessionController(clock, new PanelStateMachine(), store, cfg);

                    // 缺磁盘 progress.json，缓存快照为昨日，入参 roundId 为空 -> 跨日预检必须显式拒绝
                    var candidate = new CaptureRecord
                    {
                        CaptureId = "cap-r6",
                        DeviceId = "dev-a",
                        DeviceName = "A",
                        RelativePath = "2026-12-21/A.png",
                        Sha256Hex = new string('a', 64),
                        LengthBytes = 128,
                        Status = CaptureRecordStatus.Active,
                        Ownership = CaptureOwnershipKind.Owned
                    };
                    string err = session.PreflightFullSnapshotSize(candidate, root, false, new DateTime(2026, 12, 21), null);
                    Assert.True(!string.IsNullOrEmpty(err), "跨日且缺 RoundId 时写前预检必须显式拒绝！");
                }
                finally { Cleanup(dir); }
            });

            TestRunner.Run("R6_SameRevisionOwnershipRewrite_DetectedAsConflictAndSetsFlag", () =>
            {
                string dir = TempDir();
                try
                {
                    string meta = Path.Combine(dir, "meta");
                    string root = Path.Combine(dir, "shots");
                    Directory.CreateDirectory(meta);
                    Directory.CreateDirectory(root);
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 15, 0, 0) };
                    var store = new InspectionProgressStore(Path.Combine(meta, "progress.json"));
                    var cfg = new AppConfig { RootPath = root, PlanModeEnabled = true, Devices = new List<string> { "A" } };
                    var session = new InspectionSessionController(clock, new PanelStateMachine(), store, cfg);
                    string iso = CaptureDirectoryLock.BuildIsolatedMetadataDir(meta, root);
                    Directory.CreateDirectory(iso);
                    var verifier = new OwnedFileVerifier(Path.Combine(iso, "ownership.ledger.dat"), new FakeProtector());
                    var tx = new CaptureTransactionStore(Path.Combine(iso, "capture-tx.journal.json"), verifier, clock);
                    var coord = new CaptureCoordinator(tx, clock);
                    session.AttachCoordinator(coord);

                    string relA = "2026-12-21/A.png";
                    string devA = session.Plan.GetOrCreateDeviceId("A");
                    InspectionProgressSnapshot savedA = null;
                    CaptureCommitResult cA = coord.CommitNewCapture(devA, "A", clock.Now.Date, session.Plan.RoundId, root, relA, MakePng(Color.Navy), false,
                        delegate(CaptureRecord rec)
                        {
                            string pErr;
                            return session.TryCommitPreparedCaptureLocked(
                                session.Plan.CreateSnapshot(), rec, coord.ExportRecords(), clock.Now.Date, session.Plan.RoundId, "A",
                                Path.Combine(root, relA), true, false, out savedA, out pErr);
                        });
                    Assert.True(cA.Success, cA.Error);
                    session.Plan.ApplyAuthoritativeSnapshot(savedA);

                    // 外部在同一 Revision 与 LastOperationId 下将 Ownership 改写为 Unknown
                    InspectionProgressSnapshot tampered;
                    string loadErr;
                    Assert.True(store.TryLoad(out tampered, out loadErr), loadErr);
                    Assert.Equal(1, tampered.CaptureRecords.Count);
                    Assert.Equal(CaptureOwnershipKind.Owned, tampered.CaptureRecords[0].Ownership);
                    tampered.CaptureRecords[0].Ownership = CaptureOwnershipKind.Unknown;
                    string saveErr;
                    Assert.True(store.TrySave(tampered, out saveErr), saveErr);

                    // 内存仍持 Owned、相同 Revision/LastOperationId，RetrySaveProgress 必须检测内容冲突拒写并置位 IsProgressConflict！
                    string retryErr;
                    Assert.False(session.RetrySaveProgress(out retryErr), "同修订 Ownership 改写必须被判定为冲突并拒绝覆盖！");
                    Assert.True(session.IsProgressConflict, "内容冲突后 IsProgressConflict 必须为 true！");

                    InspectionProgressSnapshot afterRetry;
                    Assert.True(store.TryLoad(out afterRetry, out loadErr), loadErr);
                    Assert.Equal(CaptureOwnershipKind.Unknown, afterRetry.CaptureRecords[0].Ownership);

                    // 调用 RetryLoadProgress 同步后应清除冲突状态并看到磁盘上的 Unknown
                    string reloadErr;
                    Assert.True(session.RetryLoadProgress(out reloadErr), reloadErr);
                    Assert.False(session.IsProgressConflict, "重载最新进度后应清除冲突标志。");
                    Assert.Equal(CaptureOwnershipKind.Unknown, session.Plan.CaptureRecords[0].Ownership);
                }
                finally { Cleanup(dir); }
            });
        }
    }
}
