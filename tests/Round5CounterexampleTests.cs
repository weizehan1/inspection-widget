using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using InspectionWidget.Capture;
using InspectionWidget.Config;
using InspectionWidget.Credentials;
using InspectionWidget.Planning;
using InspectionWidget.Storage;

namespace InspectionWidget.Tests
{
    /// <summary>
    /// 轮次 5 终极清零反例回归测试套件：
    /// 固化 Astra 轮次 4 独立探针命中的最后 3 项 P0 阻断与未终结事务导出拦截边界。
    /// </summary>
    public static class Round5CounterexampleTests
    {
        private sealed class FakeProtector : ICredentialProtector
        {
            public string Protect(string plainText)
            {
                return "R5:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText ?? string.Empty));
            }

            public string Unprotect(string protectedData)
            {
                if (string.IsNullOrEmpty(protectedData) || !protectedData.StartsWith("R5:", StringComparison.Ordinal))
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
            string dir = Path.Combine(Path.GetTempPath(), "iw-r5-" + Guid.NewGuid().ToString("N").Substring(0, 10));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void Cleanup(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        private static void BuildSession(
            string rootDir,
            string metaDir,
            IClock clock,
            AppConfig cfg,
            out InspectionProgressStore store,
            out InspectionSessionController session,
            out OwnedFileVerifier verifier,
            out CaptureTransactionStore txStore,
            out CaptureCoordinator coord)
        {
            if (!string.IsNullOrWhiteSpace(rootDir))
                Directory.CreateDirectory(rootDir);
            Directory.CreateDirectory(metaDir);
            string isoDir = !string.IsNullOrWhiteSpace(rootDir)
                ? CaptureDirectoryLock.BuildIsolatedMetadataDir(metaDir, rootDir)
                : Path.Combine(metaDir, "roots", "default");
            if (!string.IsNullOrWhiteSpace(rootDir))
                Directory.CreateDirectory(isoDir);
            store = new InspectionProgressStore(Path.Combine(metaDir, "progress.json"));
            session = new InspectionSessionController(clock, new PanelStateMachine(), store, cfg);
            verifier = new OwnedFileVerifier(Path.Combine(isoDir, "ownership.ledger.dat"), new FakeProtector());
            txStore = new CaptureTransactionStore(Path.Combine(isoDir, "capture-tx.journal.json"), verifier, clock);
            coord = new CaptureCoordinator(txStore, clock);
            session.AttachCoordinator(coord);
        }

        public static void RunAll()
        {
            TestRunner.Run("R5_RetrySaveAfterResetConflict_MustNotOverwriteNewRoundB", () =>
            {
                string dir = TempDir();
                try
                {
                    string root = Path.Combine(dir, "shots");
                    string meta = Path.Combine(dir, "meta");
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 10, 0, 0) };
                    var cfg = new AppConfig
                    {
                        RootPath = root,
                        PlanModeEnabled = true,
                        Devices = new List<string> { "A", "B" }
                    };

                    InspectionProgressStore storeA, storeB, storeR;
                    InspectionSessionController sessA, sessB, sessR;
                    OwnedFileVerifier verA, verB, verR;
                    CaptureTransactionStore txA, txB, txR;
                    CaptureCoordinator coordA, coordB, coordR;
                    BuildSession(root, meta, clock, AppConfigCloner.Clone(cfg), out storeA, out sessA, out verA, out txA, out coordA);

                    // 1. 甲双阶段发布 A
                    string round1 = sessA.Plan.RoundId;
                    string devA = sessA.Plan.GetOrCreateDeviceId("A");
                    string relA = "2026-12-21/A.png";
                    InspectionProgressSnapshot baseA = sessA.Plan.CreateSnapshot();
                    InspectionProgressSnapshot savedA = null;
                    CaptureCommitResult cA = coordA.CommitNewCapture(devA, "A", clock.Now.Date, round1, root, relA, MakePng(Color.Red), false,
                        delegate(CaptureRecord rec)
                        {
                            string pErr;
                            return sessA.TryCommitPreparedCaptureLocked(
                                baseA, rec, coordA.ExportRecords(), clock.Now.Date, round1, "A",
                                Path.Combine(root, relA), true, false, out savedA, out pErr);
                        });
                    Assert.True(cA.Success, cA.Error);
                    sessA.Plan.ApplyAuthoritativeSnapshot(savedA);
                    sessA.SyncPreflightBaseSnapshotFromPlan();

                    // 2. 乙重置换轮并保存 B
                    BuildSession(root, meta, clock, AppConfigCloner.Clone(cfg), out storeB, out sessB, out verB, out txB, out coordB);
                    string err;
                    sessB.ResetRound(out err);
                    Assert.Null(err);
                    string round2 = sessB.Plan.RoundId;
                    Assert.False(string.Equals(round1, round2, StringComparison.Ordinal));
                    string devB = sessB.Plan.GetOrCreateDeviceId("B");
                    string relB = "2026-12-21/B.png";
                    InspectionProgressSnapshot baseB = sessB.Plan.CreateSnapshot();
                    InspectionProgressSnapshot savedB = null;
                    CaptureCommitResult cB = coordB.CommitNewCapture(devB, "B", clock.Now.Date, round2, root, relB, MakePng(Color.Blue), false,
                        delegate(CaptureRecord rec)
                        {
                            string pErr;
                            return sessB.TryCommitPreparedCaptureLocked(
                                baseB, rec, coordB.ExportRecords(), clock.Now.Date, round2, "B",
                                Path.Combine(root, relB), true, false, out savedB, out pErr);
                        });
                    Assert.True(cB.Success, cB.Error);
                    sessB.Plan.ApplyAuthoritativeSnapshot(savedB);

                    InspectionProgressSnapshot beforeRetry;
                    Assert.True(storeA.TryLoad(out beforeRetry, out err));
                    int expectedRev = beforeRetry.Revision;
                    Assert.True(expectedRev > sessA.Plan.Revision, "乙重置+保存 B 后磁盘修订必须高于甲旧快照。");

                    // 3. 甲取消 A 触发轮次冲突
                    Assert.False(sessA.UnmarkDevice("A", out err));
                    Assert.True(!string.IsNullOrEmpty(err));

                    // 4. 甲调用 RetrySaveProgress：必须拒绝用旧快照覆写磁盘！
                    string retryErr;
                    bool retryOk = sessA.RetrySaveProgress(out retryErr);
                    Assert.False(retryOk, "轮次冲突后 RetrySaveProgress 必须拒绝覆盖新轮进度！");
                    Assert.True(!string.IsNullOrEmpty(retryErr));

                    // 5. 重启核验：修订不回退、新轮 B 完整保留
                    BuildSession(root, meta, clock, AppConfigCloner.Clone(cfg), out storeR, out sessR, out verR, out txR, out coordR);
                    Assert.Equal(round2, sessR.Plan.RoundId);
                    Assert.Equal(expectedRev, sessR.Plan.Revision);
                    Assert.True(sessR.Plan.IsVisited("B"), "重启后新会话 B 必须完整保留！");
                    Assert.False(sessR.Plan.IsVisited("A"), "重启后不得回流旧轮 A 的勾选！");
                }
                finally { Cleanup(dir); }
            });

            TestRunner.Run("R5_RetrySaveAfterSameRoundLockTimeout_MustNotDropB", () =>
            {
                string dir = TempDir();
                try
                {
                    string root = Path.Combine(dir, "shots");
                    string meta = Path.Combine(dir, "meta");
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 10, 30, 0) };
                    var cfg = new AppConfig
                    {
                        RootPath = root,
                        PlanModeEnabled = true,
                        Devices = new List<string> { "A", "B" }
                    };

                    InspectionProgressStore storeA, storeB, storeR;
                    InspectionSessionController sessA, sessB, sessR;
                    OwnedFileVerifier verA, verB, verR;
                    CaptureTransactionStore txA, txB, txR;
                    CaptureCoordinator coordA, coordB, coordR;
                    BuildSession(root, meta, clock, AppConfigCloner.Clone(cfg), out storeA, out sessA, out verA, out txA, out coordA);

                    string roundId = sessA.Plan.RoundId;
                    string devA = sessA.Plan.GetOrCreateDeviceId("A");
                    string relA = "2026-12-21/A.png";
                    InspectionProgressSnapshot savedA = null;
                    Assert.True(coordA.CommitNewCapture(devA, "A", clock.Now.Date, roundId, root, relA, MakePng(Color.Green), false,
                        delegate(CaptureRecord rec)
                        {
                            string pErr;
                            return sessA.TryCommitPreparedCaptureLocked(
                                sessA.Plan.CreateSnapshot(), rec, coordA.ExportRecords(), clock.Now.Date, roundId, "A",
                                Path.Combine(root, relA), true, false, out savedA, out pErr);
                        }).Success);
                    sessA.Plan.ApplyAuthoritativeSnapshot(savedA);
                    sessA.SyncPreflightBaseSnapshotFromPlan();

                    // 乙在同轮保存 B（修订推进）
                    BuildSession(root, meta, clock, AppConfigCloner.Clone(cfg), out storeB, out sessB, out verB, out txB, out coordB);
                    string devB = sessB.Plan.GetOrCreateDeviceId("B");
                    string relB = "2026-12-21/B.png";
                    InspectionProgressSnapshot savedB = null;
                    Assert.True(coordB.CommitNewCapture(devB, "B", clock.Now.Date, roundId, root, relB, MakePng(Color.Orange), false,
                        delegate(CaptureRecord rec)
                        {
                            string pErr;
                            return sessB.TryCommitPreparedCaptureLocked(
                                sessB.Plan.CreateSnapshot(), rec, coordB.ExportRecords(), clock.Now.Date, roundId, "B",
                                Path.Combine(root, relB), true, false, out savedB, out pErr);
                        }).Success);
                    sessB.Plan.ApplyAuthoritativeSnapshot(savedB);

                    int revWithB = savedB.Revision;
                    Assert.True(revWithB > sessA.Plan.Revision);

                    // 模拟甲锁超时失败后触发 RetrySaveProgress（此时甲仍持旧 rev 且无已落盘新操作）
                    string retryErr;
                    Assert.False(sessA.RetrySaveProgress(out retryErr), "同轮修订落后时 RetrySaveProgress 必须拒绝覆盖！");
                    Assert.True(!string.IsNullOrEmpty(retryErr));

                    // 验证磁盘修订未回退且 A/B 均保留
                    BuildSession(root, meta, clock, AppConfigCloner.Clone(cfg), out storeR, out sessR, out verR, out txR, out coordR);
                    Assert.Equal(revWithB, sessR.Plan.Revision);
                    Assert.True(sessR.Plan.IsVisited("A"));
                    Assert.True(sessR.Plan.IsVisited("B"));
                }
                finally { Cleanup(dir); }
            });

            TestRunner.Run("R5_StaleRoundNewCapture_RejectedBeforeWritingPng", () =>
            {
                string dir = TempDir();
                try
                {
                    string root = Path.Combine(dir, "shots");
                    string meta = Path.Combine(dir, "meta");
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 11, 0, 0) };
                    var cfg = new AppConfig
                    {
                        RootPath = root,
                        PlanModeEnabled = true,
                        Devices = new List<string> { "A", "B" }
                    };

                    InspectionProgressStore storeA, storeB;
                    InspectionSessionController sessA, sessB;
                    OwnedFileVerifier verA, verB;
                    CaptureTransactionStore txA, txB;
                    CaptureCoordinator coordA, coordB;
                    BuildSession(root, meta, clock, AppConfigCloner.Clone(cfg), out storeA, out sessA, out verA, out txA, out coordA);

                    string oldRound = sessA.Plan.RoundId;
                    string devA = sessA.Plan.GetOrCreateDeviceId("A");
                    string relA = "2026-12-21/A.png";
                    InspectionProgressSnapshot savedA = null;
                    Assert.True(coordA.CommitNewCapture(devA, "A", clock.Now.Date, oldRound, root, relA, MakePng(Color.Teal), false,
                        delegate(CaptureRecord rec)
                        {
                            string pErr;
                            return sessA.TryCommitPreparedCaptureLocked(
                                sessA.Plan.CreateSnapshot(), rec, coordA.ExportRecords(), clock.Now.Date, oldRound, "A",
                                Path.Combine(root, relA), true, false, out savedA, out pErr);
                        }).Success);
                    sessA.Plan.ApplyAuthoritativeSnapshot(savedA);

                    // 乙重置为新轮
                    BuildSession(root, meta, clock, AppConfigCloner.Clone(cfg), out storeB, out sessB, out verB, out txB, out coordB);
                    string err;
                    sessB.ResetRound(out err);
                    Assert.Null(err);

                    // 甲沿旧轮新建链路保存 B：必须在写图前即被拒绝，0 张 B.png 落盘，且无冻结项！
                    string devB = sessA.Plan.GetOrCreateDeviceId("B");
                    string relB = "2026-12-21/B.png";
                    string fullB = Path.Combine(root, "2026-12-21", "B.png");
                    CaptureCommitResult cB = coordA.CommitNewCapture(devB, "B", clock.Now.Date, oldRound, root, relB, MakePng(Color.Purple), false,
                        delegate(CaptureRecord rec)
                        {
                            string pErr;
                            InspectionProgressSnapshot ignored;
                            return sessA.TryCommitPreparedCaptureLocked(
                                sessA.Plan.CreateSnapshot(), rec, coordA.ExportRecords(), clock.Now.Date, oldRound, "B",
                                fullB, true, false, out ignored, out pErr);
                        });
                    Assert.False(cB.Success, "旧轮新建 B 必须在写图前被拦截！");
                    Assert.False(cB.FrozenForReview, "写图前被轮次校验拦截不得产生冻结项！");
                    Assert.False(File.Exists(fullB), "磁盘上严禁留下孤儿 B.png！");

                    string freezeErr;
                    Assert.Equal(0, txA.GetFrozenItems(out freezeErr).Count);
                    Assert.Null(freezeErr);
                }
                finally { Cleanup(dir); }
            });

            TestRunner.Run("R5_FirstRunSelectRoot_RebindsServiceAndPreservesOwnershipAfterRestart", () =>
            {
                string dir = TempDir();
                try
                {
                    string meta = Path.Combine(dir, "meta");
                    string chosenRoot = Path.Combine(dir, "first-root");
                    Directory.CreateDirectory(meta);
                    Directory.CreateDirectory(chosenRoot);
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 12, 0, 0) };

                    // 1. 历史 roots/default 下仅存在属于 chosenRoot 的经核验账本条目，首次选根应安全迁移且不滞留
                    string defaultDir = Path.Combine(meta, "roots", "default");
                    Directory.CreateDirectory(defaultDir);
                    var protector = new FakeProtector();
                    var defaultVerifier = new OwnedFileVerifier(Path.Combine(defaultDir, "ownership.ledger.dat"), protector);
                    var defaultTx = new CaptureTransactionStore(Path.Combine(defaultDir, "capture-tx.journal.json"), defaultVerifier, clock);
                    var defaultCoord = new CaptureCoordinator(defaultTx, clock);
                    string relA = "2026-12-21/A.png";
                    byte[] pngA = MakePng(Color.DarkCyan);
                    CaptureCommitResult preCommit = defaultCoord.CommitNewCapture("dev-a", "A", clock.Now.Date, "r-init", chosenRoot, relA, pngA, false, null);
                    Assert.True(preCommit.Success, preCommit.Error);

                    // 2. 重建至真实选定根 chosenRoot 并迁移合法条目
                    string isoChosen = CaptureDirectoryLock.BuildIsolatedMetadataDir(meta, chosenRoot);
                    Directory.CreateDirectory(isoChosen);
                    var targetVerifier = new OwnedFileVerifier(Path.Combine(isoChosen, "ownership.ledger.dat"), protector);
                    var targetTx = new CaptureTransactionStore(Path.Combine(isoChosen, "capture-tx.journal.json"), targetVerifier, clock);
                    int skipped;
                    string migErr;
                    int migrated = targetVerifier.MigrateVerifiedEntriesFrom(defaultVerifier, chosenRoot, out skipped, out migErr);
                    Assert.Null(migErr);
                    Assert.Equal(1, migrated);
                    Assert.Equal(0, skipped);
                    Assert.False(File.Exists(Path.Combine(defaultDir, "ownership.ledger.dat")), "全部迁移后 roots/default 账本不应滞留。");

                    string jErr;
                    targetTx.MigrateScopedItemsFrom(Path.Combine(defaultDir, "capture-tx.journal.json"), chosenRoot, out jErr);
                    Assert.Null(jErr);
                    Assert.False(File.Exists(Path.Combine(defaultDir, "capture-tx.journal.json")), "全部迁移后 roots/default 日志不应滞留。");

                    // 3. 撤回并重启后，预览与恢复均可在真实根目录账本下完成
                    var targetCoord = new CaptureCoordinator(targetTx, clock);
                    var store = new InspectionProgressStore(Path.Combine(meta, "progress.json"));
                    var cfg = new AppConfig { RootPath = chosenRoot, PlanModeEnabled = true, Devices = new List<string> { "A" } };
                    var session = new InspectionSessionController(clock, new PanelStateMachine(), store, cfg);
                    session.AttachCoordinator(targetCoord);

                    CaptureRecord recA = defaultCoord.LastCorrectable;
                    Assert.NotNull(recA);
                    targetCoord.LoadRecords(new[] { recA }, recA.Revision);
                    InspectionProgressSnapshot savedWithdraw = null;
                    CorrectionResult wd = targetCoord.WithdrawCapture(recA, chosenRoot, clock.Now.Date, delegate(CaptureRecord upd)
                    {
                        string pErr;
                        return session.TryCommitWithdrawOrRestoreLocked("A", false, upd, targetCoord.ExportRecords(), out savedWithdraw, out pErr);
                    });
                    Assert.True(wd.Success, wd.Error);
                    session.Plan.ApplyAuthoritativeSnapshot(savedWithdraw);

                    // 模拟重启
                    var restartedVerifier = new OwnedFileVerifier(Path.Combine(isoChosen, "ownership.ledger.dat"), protector);
                    var restartedTx = new CaptureTransactionStore(Path.Combine(isoChosen, "capture-tx.journal.json"), restartedVerifier, clock);
                    var restartedCoord = new CaptureCoordinator(restartedTx, clock);
                    var restartedSession = new InspectionSessionController(clock, new PanelStateMachine(), store, cfg);
                    restartedSession.AttachCoordinator(restartedCoord);

                    CaptureRecord withdrawnA = restartedCoord.FindLatestWithdrawnForDevice("A");
                    Assert.NotNull(withdrawnA);
                    InspectionProgressSnapshot savedRestore = null;
                    CorrectionResult rs = restartedCoord.RestoreWithdrawn(withdrawnA, chosenRoot, clock.Now.Date, delegate(CaptureRecord upd)
                    {
                        string pErr;
                        return restartedSession.TryCommitWithdrawOrRestoreLocked("A", true, upd, restartedCoord.ExportRecords(), out savedRestore, out pErr);
                    });
                    Assert.True(rs.Success, rs.Error);

                    DailyZipPreview preview = DailyZipExporter.PreviewExport(
                        chosenRoot, restartedCoord.ExportRecords(), restartedVerifier, restartedTx, clock.Now.Date, Path.Combine(dir, "out.zip"));
                    Assert.True(preview.CanExport, preview.Error);
                    Assert.Equal(1, preview.Included.Count);
                }
                finally { Cleanup(dir); }
            });

            TestRunner.Run("R5_SwitchRootToUnrecoveredCrashRoot_RunsRecoveryAndBlocksExport", () =>
            {
                string dir = TempDir();
                try
                {
                    string meta = Path.Combine(dir, "meta");
                    string rootX = Path.Combine(dir, "root-x");
                    string rootY = Path.Combine(dir, "root-y");
                    Directory.CreateDirectory(meta);
                    Directory.CreateDirectory(rootX);
                    Directory.CreateDirectory(rootY);
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 13, 0, 0) };
                    var protector = new FakeProtector();
                    var store = new InspectionProgressStore(Path.Combine(meta, "progress.json"));
                    var cfgX = new AppConfig { RootPath = rootX, PlanModeEnabled = true, Devices = new List<string> { "A" } };
                    var sessX = new InspectionSessionController(clock, new PanelStateMachine(), store, cfgX);
                    string isoX = CaptureDirectoryLock.BuildIsolatedMetadataDir(meta, rootX);
                    Directory.CreateDirectory(isoX);
                    var verX = new OwnedFileVerifier(Path.Combine(isoX, "ownership.ledger.dat"), protector);
                    var txX = new CaptureTransactionStore(Path.Combine(isoX, "capture-tx.journal.json"), verX, clock);
                    var coordX = new CaptureCoordinator(txX, clock);
                    sessX.AttachCoordinator(coordX);

                    // 模拟根 X 在 after-progress 阶段崩溃中断（progress.json 已记 A Active，事务日志停在 ProgressCommitted）
                    txX.FaultInjector = delegate(string stage)
                    {
                        if (stage == "after-progress")
                            throw new IOException("模拟 after-progress 崩溃中断");
                    };
                    string relA = "2026-12-21/A.png";
                    string devA = sessX.Plan.GetOrCreateDeviceId("A");
                    InspectionProgressSnapshot savedA = null;
                    CaptureCommitResult cA = coordX.CommitNewCapture(devA, "A", clock.Now.Date, sessX.Plan.RoundId, rootX, relA, MakePng(Color.Crimson), false,
                        delegate(CaptureRecord rec)
                        {
                            string pErr;
                            return sessX.TryCommitPreparedCaptureLocked(
                                sessX.Plan.CreateSnapshot(), rec, coordX.ExportRecords(), clock.Now.Date, sessX.Plan.RoundId, "A",
                                Path.Combine(rootX, relA), true, false, out savedA, out pErr);
                        });
                    Assert.False(cA.Success);

                    // 构造一个未终结（ProgressCommitted、尚未被恢复冻结）的日志快照验证双重保险
                    string jPathX = Path.Combine(isoX, "capture-tx.journal.json");
                    var jRaw = new CaptureTransactionJournal(jPathX, new AtomicConfigWriter(), PlatformFileIdentityInspector.Instance);
                    CaptureTxJournalDoc doc;
                    string jErr;
                    Assert.True(jRaw.TryLoad(out doc, out jErr));
                    doc.FrozenItems.Clear();
                    Assert.True(doc.Entries.Count > 0);
                    doc.Entries[doc.Entries.Count - 1].Phase = CaptureTxPhase.ProgressCommitted;
                    Assert.True(jRaw.TrySave(doc, out jErr));

                    // 未跑恢复前，DailyZipExporter 双重保险也必须拒绝预览与导出未终结事务 A！
                    string outZip = Path.Combine(dir, "export-x.zip");
                    var recordsFromDisk = savedA != null ? savedA.CaptureRecords : new List<CaptureRecord>();
                    Assert.True(recordsFromDisk.Count == 1);
                    DailyZipPreview preRecoveryPreview = DailyZipExporter.PreviewExport(rootX, recordsFromDisk, verX, txX, clock.Now.Date, outZip);
                    Assert.False(preRecoveryPreview.CanExport, "存在未终结事务时预览必须拒放行 A！");
                    Assert.Equal(0, preRecoveryPreview.Included.Count);

                    DailyZipExportResult preRecoveryExport = DailyZipExporter.ExportVerifiedManifest(
                        rootX,
                        new[]
                        {
                            new DailyZipManifestEntry
                            {
                                CaptureId = recordsFromDisk[0].CaptureId,
                                Revision = recordsFromDisk[0].Revision,
                                Sha256Hex = recordsFromDisk[0].Sha256Hex,
                                EntryName = relA,
                                DeviceId = devA,
                                DeviceName = "A",
                                LengthBytes = recordsFromDisk[0].LengthBytes
                            }
                        },
                        delegate { return recordsFromDisk; },
                        verX,
                        txX,
                        clock.Now.Date,
                        outZip,
                        System.Threading.CancellationToken.None);
                    Assert.False(preRecoveryExport.Success, "存在未终结事务时最终导出必须拒放行 A！");

                    // 从根 Y 切换回根 X：执行启动恢复后自动冻结 A，预览与导出均阻断
                    var txYCoord = new CaptureCoordinator(txX, clock);
                    txYCoord.LoadRecords(recordsFromDisk, savedA.Revision);
                    List<string> recWarnings = txYCoord.RunRecoveryOnStartup(rootX);
                    Assert.True(recWarnings.Count > 0);
                    Assert.Equal(CaptureRecordStatus.NeedsReview, txYCoord.FindByCaptureId(recordsFromDisk[0].CaptureId).Status);

                    DailyZipPreview postRecoveryPreview = DailyZipExporter.PreviewExport(
                        rootX, txYCoord.ExportRecords(), verX, txX, clock.Now.Date, outZip);
                    Assert.False(postRecoveryPreview.CanExport, "切换至崩溃根 X 恢复冻结后预览不得纳入 A！");
                    Assert.Equal(0, postRecoveryPreview.Included.Count);
                }
                finally { Cleanup(dir); }
            });
        }
    }
}
