using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Threading;
using InspectionWidget.Capture;
using InspectionWidget.Config;
using InspectionWidget.Credentials;
using InspectionWidget.Planning;
using InspectionWidget.Presentation.Controls;
using InspectionWidget.Storage;

namespace InspectionWidget.Tests
{
    /// <summary>
    /// 轮次 4 终极收口反例回归测试套件：
    /// 将 Astra 轮次 3 独立探针命中的全部精准反例固化为自动化回归测试。
    /// </summary>
    public static class Round4CounterexampleTests
    {
        private sealed class FakeProtector : ICredentialProtector
        {
            public string Protect(string plainText)
            {
                return "R4:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText ?? string.Empty));
            }

            public string Unprotect(string protectedData)
            {
                if (string.IsNullOrEmpty(protectedData) || !protectedData.StartsWith("R4:", StringComparison.Ordinal))
                    throw new System.Security.Cryptography.CryptographicException("bad cipher");
                return Encoding.UTF8.GetString(Convert.FromBase64String(protectedData.Substring(3)));
            }
        }

        private sealed class FixedClock : IClock
        {
            public DateTime Now { get; set; }
        }

        private sealed class FailingFileOps : AtomicConfigWriter.IFileOperations
        {
            public bool Exists(string path) { return File.Exists(path); }
            public void Replace(string source, string destination) { throw new IOException("模拟替换失败"); }
            public void Move(string source, string destination) { throw new IOException("模拟移动失败"); }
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
            string dir = Path.Combine(Path.GetTempPath(), "iw-r4-" + Guid.NewGuid().ToString("N").Substring(0, 10));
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
            Directory.CreateDirectory(rootDir);
            Directory.CreateDirectory(metaDir);
            store = new InspectionProgressStore(Path.Combine(metaDir, "progress.json"));
            session = new InspectionSessionController(clock, new PanelStateMachine(), store, cfg);
            verifier = new OwnedFileVerifier(Path.Combine(metaDir, "ownership.ledger.dat"), new FakeProtector());
            txStore = new CaptureTransactionStore(Path.Combine(metaDir, "capture-tx.journal.json"), verifier, clock);
            coord = new CaptureCoordinator(txStore, clock);
            session.AttachCoordinator(coord);
        }

        public static void RunAll()
        {
            TestRunner.Run("R4-01 P0-04：双阶段发布不二次加 Revision 且甲取消 A 不抹掉乙完成的 B（含旧会话应用设置/重截/重置后新建）", () =>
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

                    InspectionProgressStore storeA, storeB, storeRestart;
                    InspectionSessionController sessA, sessB, sessRestart;
                    OwnedFileVerifier verA, verB, verR;
                    CaptureTransactionStore txA, txB, txR;
                    CaptureCoordinator coordA, coordB, coordR;
                    BuildSession(root, meta, clock, AppConfigCloner.Clone(cfg), out storeA, out sessA, out verA, out txA, out coordA);

                    string roundId = sessA.Plan.RoundId;
                    string devA = sessA.Plan.GetOrCreateDeviceId("A");
                    string relA = "2026-12-21/A.png";
                    InspectionProgressSnapshot uiBaseA = sessA.Plan.CreateSnapshot();
                    InspectionProgressSnapshot savedSnapA = null;
                    CaptureCommitResult cA = coordA.CommitNewCapture(devA, "A", clock.Now.Date, roundId, root, relA, MakePng(Color.Red), false,
                        delegate(CaptureRecord rec)
                        {
                            string pErr;
                            return sessA.TryCommitPreparedCaptureLocked(
                                uiBaseA, rec, coordA.ExportRecords(), clock.Now.Date, roundId, "A",
                                Path.Combine(root, relA), true, false, out savedSnapA, out pErr);
                        });
                    Assert.True(cA.Success, cA.Error);
                    Assert.NotNull(savedSnapA);
                    // 模拟 UI 线程应用权威快照（绝对不二次自增 Revision）
                    sessA.Plan.ApplyAuthoritativeSnapshot(savedSnapA);
                    InspectionProgressSnapshot diskAfterA;
                    string err;
                    Assert.True(storeA.TryLoad(out diskAfterA, out err));
                    Assert.Equal(diskAfterA.Revision, sessA.Plan.Revision);

                    // 会话乙启动并完成 B
                    BuildSession(root, meta, clock, AppConfigCloner.Clone(cfg), out storeB, out sessB, out verB, out txB, out coordB);
                    string devB = sessB.Plan.GetOrCreateDeviceId("B");
                    string relB = "2026-12-21/B.png";
                    InspectionProgressSnapshot uiBaseB = sessB.Plan.CreateSnapshot();
                    InspectionProgressSnapshot savedSnapB = null;
                    CaptureCommitResult cB = coordB.CommitNewCapture(devB, "B", clock.Now.Date, roundId, root, relB, MakePng(Color.Blue), false,
                        delegate(CaptureRecord rec)
                        {
                            string pErr;
                            return sessB.TryCommitPreparedCaptureLocked(
                                uiBaseB, rec, coordB.ExportRecords(), clock.Now.Date, roundId, "B",
                                Path.Combine(root, relB), true, false, out savedSnapB, out pErr);
                        });
                    Assert.True(cB.Success, cB.Error);
                    sessB.Plan.ApplyAuthoritativeSnapshot(savedSnapB);

                    // 旧会话甲取消 A 勾选（即便手工制造同修订号也必须按 LastOperationId/内容合并保留 B）
                    Assert.True(sessA.UnmarkDevice("A", out err), err);
                    Assert.False(sessA.Plan.IsVisited("A"));
                    Assert.True(sessA.Plan.IsVisited("B"), "甲取消 A 绝不得抹掉乙完成的 B！");

                    // 旧会话甲应用设置（增加 C）也必须保留 B 的已完成状态
                    var cfgAdded = AppConfigCloner.Clone(cfg);
                    cfgAdded.Devices.Add("C");
                    sessA.ApplySavedConfig(cfgAdded, null, false, out err);
                    Assert.Null(err);
                    Assert.True(sessA.Plan.IsVisited("B"), "应用设置绝不得抹掉 B！");

                    // 乙重置换轮后，旧会话甲尝试用旧 RoundId 新建 C 必须拒写
                    sessB.ResetRound(out err);
                    Assert.Null(err);
                    string oldRoundId = roundId;
                    string devC = sessA.Plan.GetOrCreateDeviceId("C");
                    InspectionProgressSnapshot dummySnap;
                    string commitErr = null;
                    bool oldWriteOk = sessA.TryCommitPreparedCaptureLocked(
                        uiBaseA,
                        new CaptureRecord { CaptureId = "cap-old", DeviceId = devC, DeviceName = "C", RoundId = oldRoundId, OperationId = "op-old", Revision = 99 },
                        coordA.ExportRecords(),
                        clock.Now.Date,
                        oldRoundId,
                        "C",
                        Path.Combine(root, "2026-12-21/C.png"),
                        true,
                        false,
                        out dummySnap,
                        out commitErr);
                    Assert.False(oldWriteOk, "重置后旧会话旧 RoundId 必须被拒写！");

                    // 重启后仍是乙重置后的新轮
                    BuildSession(root, meta, clock, cfgAdded, out storeRestart, out sessRestart, out verR, out txR, out coordR);
                    Assert.Equal(sessB.Plan.RoundId, sessRestart.Plan.RoundId);
                    Assert.Equal(0, sessRestart.Plan.VisitedCount);

                    // 验证 UnmarkDevice 写盘失败时原内存 Plan 零脏改（原子发布 P0-05）
                    string relA2 = "2026-12-21/A-new.png";
                    string curRound = sessRestart.Plan.RoundId;
                    string devA2 = sessRestart.Plan.GetOrCreateDeviceId("A");
                    InspectionProgressSnapshot snapA2 = null;
                    Assert.True(coordR.CommitNewCapture(devA2, "A", clock.Now.Date, curRound, root, relA2, MakePng(Color.Green), false,
                        delegate(CaptureRecord rec)
                        {
                            string pErr;
                            return sessRestart.TryCommitPreparedCaptureLocked(
                                sessRestart.Plan.CreateSnapshot(), rec, coordR.ExportRecords(), clock.Now.Date, curRound, "A",
                                Path.Combine(root, relA2), true, false, out snapA2, out pErr);
                        }).Success);
                    sessRestart.Plan.ApplyAuthoritativeSnapshot(snapA2);
                    var failingWriter = new AtomicConfigWriter(new FailingFileOps());
                    var failStore = new InspectionProgressStore(Path.Combine(meta, "progress.json"), failingWriter);
                    var failSess = new InspectionSessionController(clock, new PanelStateMachine(), failStore, cfgAdded);
                    Assert.True(failSess.Plan.IsVisited("A"));
                    string failErr;
                    Assert.False(failSess.UnmarkDevice("A", out failErr));
                    Assert.True(failSess.Plan.IsVisited("A"), "写盘失败时 UnmarkDevice 绝不得脏改内存 Plan！");
                }
                finally { Cleanup(dir); }
            });

            TestRunner.Run("R4-02 P0-03：首次添加凭据绑定不破坏旧图归属（重截与打包全通）", () =>
            {
                string dir = TempDir();
                try
                {
                    string root = Path.Combine(dir, "shots");
                    string meta = Path.Combine(dir, "meta");
                    string outZip = Path.Combine(dir, "export.zip");
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 11, 0, 0) };
                    var cfg = new AppConfig
                    {
                        RootPath = root,
                        PlanModeEnabled = true,
                        Devices = new List<string> { "A" },
                        Credentials = new List<CredentialEntry> { new CredentialEntry { Id = "crd-1", Title = "管理口" } }
                    };

                    InspectionProgressStore s1, s2;
                    InspectionSessionController sess1, sess2;
                    OwnedFileVerifier v1, v2;
                    CaptureTransactionStore tx1, tx2;
                    CaptureCoordinator c1, c2;
                    BuildSession(root, meta, clock, AppConfigCloner.Clone(cfg), out s1, out sess1, out v1, out tx1, out c1);

                    string origDevId = sess1.Plan.GetOrCreateDeviceId("A");
                    string relA = "2026-12-21/A.png";
                    InspectionProgressSnapshot saved1 = null;
                    Assert.True(c1.CommitNewCapture(origDevId, "A", clock.Now.Date, sess1.Plan.RoundId, root, relA, MakePng(Color.Teal), false,
                        delegate(CaptureRecord rec)
                        {
                            string pErr;
                            return sess1.TryCommitPreparedCaptureLocked(
                                sess1.Plan.CreateSnapshot(), rec, c1.ExportRecords(), clock.Now.Date, sess1.Plan.RoundId, "A",
                                Path.Combine(root, relA), true, false, out saved1, out pErr);
                        }).Success);
                    sess1.Plan.ApplyAuthoritativeSnapshot(saved1);

                    // 首次在 SettingsDraft 为 A 添加凭据绑定（同时验证 SeedKnownDeviceIds 复用原 ID）
                    var draft = SettingsDraft.FromConfig(cfg, "rev-1");
                    draft.SeedKnownDeviceIds(sess1.Plan.ExportDeviceIds());
                    draft.SetBinding("A", null, "crd-1");
                    AppConfig savedCfg = draft.SnapshotForTransferPreview();
                    Assert.Equal(origDevId, savedCfg.DeviceBindings[0].DeviceId);

                    // 再额外验证即使外部塞入了一个错误新 ID，SyncDeviceIdsFromBindings 也不破坏既有记录归属
                    savedCfg.DeviceBindings[0].DeviceId = "dev-WRONGNEWID";
                    string err;
                    sess1.ApplySavedConfig(savedCfg, null, false, out err);
                    Assert.Null(err);
                    Assert.Equal(origDevId, sess1.Plan.GetOrCreateDeviceId("A"));
                    Assert.Equal(origDevId, savedCfg.DeviceBindings[0].DeviceId);

                    // 重启后预览包含 A、原位重截 A 与打包 ZIP 均成功
                    BuildSession(root, meta, clock, savedCfg, out s2, out sess2, out v2, out tx2, out c2);
                    DailyZipPreview preview = DailyZipExporter.PreviewExport(root, c2.ExportRecords(), v2, tx2, clock.Now.Date, outZip);
                    Assert.True(preview.CanExport, preview.Error);
                    Assert.Equal(1, preview.Included.Count);

                    CaptureRecord targetA = c2.FindLatestActiveForDevice("A");
                    Assert.NotNull(targetA);
                    InspectionProgressSnapshot savedRecap = null;
                    CorrectionResult recap = c2.RecaptureInPlace(targetA, clock.Now.Date, root, MakePng(Color.Orange),
                        delegate(CaptureRecord upd)
                        {
                            string pErr;
                            return sess2.TryCommitPreparedCaptureLocked(
                                sess2.Plan.CreateSnapshot(), upd, c2.ExportRecords(), clock.Now.Date, sess2.Plan.RoundId, "A",
                                null, false, true, out savedRecap, out pErr);
                        });
                    Assert.True(recap.Success, recap.Error);
                    sess2.Plan.ApplyAuthoritativeSnapshot(savedRecap);

                    DailyZipPreview p2 = DailyZipExporter.PreviewExport(root, c2.ExportRecords(), v2, tx2, clock.Now.Date, outZip);
                    Assert.True(p2.CanExport, p2.Error);
                    DailyZipExportResult zipRes = DailyZipExporter.ExportVerifiedManifest(
                        root, p2.Manifest, delegate { return c2.ExportRecords(); }, v2, tx2, clock.Now.Date, outZip, CancellationToken.None);
                    Assert.True(zipRes.Success, zipRes.Error);
                }
                finally { Cleanup(dir); }
            });

            TestRunner.Run("R4-03 P0-03：粘贴保护句柄为 0 或剪贴板代次为 0 一律 fail-closed 中止", () =>
            {
                int sent = 0;
                var sim = new WindowsPasteSimulator
                {
                    ModifierWaiter = delegate { },
                    ForegroundWindowProvider = delegate { return new IntPtr(1234); },
                    ClipboardSequenceProvider = delegate { return 55u; },
                    SendCtrlVOverride = delegate { sent++; return true; }
                };

                string err;
                Assert.False(sim.TryPasteWithGuard(IntPtr.Zero, 55u, true, out err));
                Assert.Equal(0, sent);
                Assert.False(sim.TryPasteWithGuard(new IntPtr(1234), 0u, true, out err));
                Assert.Equal(0, sent);
                Assert.True(sim.TryPasteWithGuard(new IntPtr(1234), 55u, true, out err), err);
                Assert.Equal(1, sent);
            });

            TestRunner.Run("R4-04 P0-02：1 MiB 剩 545 字节写前拦截零落盘 + 跨日隔离 + 缺文件重试清协调器", () =>
            {
                string dir = TempDir();
                try
                {
                    string root = Path.Combine(dir, "shots");
                    string meta = Path.Combine(dir, "meta");
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 9, 0, 0) };
                    var cfg = new AppConfig
                    {
                        RootPath = root,
                        PlanModeEnabled = true,
                        Devices = new List<string> { "A", "B" }
                    };

                    InspectionProgressStore store;
                    InspectionSessionController sess;
                    OwnedFileVerifier ver;
                    CaptureTransactionStore tx;
                    CaptureCoordinator coord;
                    BuildSession(root, meta, clock, AppConfigCloner.Clone(cfg), out store, out sess, out ver, out tx, out coord);

                    // 精准填充进度文件至距 1 MiB 仅剩 545 字节
                    InspectionProgressSnapshot snap = sess.Plan.CreateSnapshot();
                    snap.SavedPaths = new List<string>();
                    byte[] raw;
                    string err;
                    Assert.True(InspectionProgressStore.TryPreflightSerialize(snap, out raw, out err));
                    int target = (int)InspectionProgressStore.MaxFileBytes - 545;
                    int remain = target - raw.Length;
                    // 每次加入一条确定长度的伪路径，最后用精确长度填充
                    int fillerLen = remain - 4; // quotes + [] overhead approx
                    snap.SavedPaths.Add(new string('x', Math.Max(1, fillerLen)));
                    Assert.True(InspectionProgressStore.TryPreflightSerialize(snap, out raw, out err));
                    int adjust = target - raw.Length;
                    if (adjust != 0)
                    {
                        snap.SavedPaths[0] = new string('x', Math.Max(1, snap.SavedPaths[0].Length + adjust));
                        Assert.True(InspectionProgressStore.TryPreflightSerialize(snap, out raw, out err));
                    }
                    Assert.True(InspectionProgressStore.MaxFileBytes - raw.Length <= 560 && raw.Length < InspectionProgressStore.MaxFileBytes,
                        "构造临界快照失败，当前剩余字节=" + (InspectionProgressStore.MaxFileBytes - raw.Length));
                    Assert.True(store.TrySave(snap, out err), err);

                    // 在仅剩约 545 字节时新建 A：写前预检必须拦下，目录内绝无新增 PNG！
                    string devA = sess.Plan.GetOrCreateDeviceId("A");
                    string relA = "2026-12-21/A.png";
                    string fullA = Path.Combine(root, relA);
                    CaptureCommitResult blocked = coord.CommitNewCapture(devA, "A", clock.Now.Date, sess.Plan.RoundId, root, relA, MakePng(Color.Red), false,
                        delegate { throw new InvalidOperationException("超限请求不应进入提交回调"); });
                    Assert.False(blocked.Success, "仅剩 545 字节时完整最终快照应超过 1 MiB 被预检拦截！");
                    Assert.False(File.Exists(fullA), "预检拦截时磁盘绝不得出现新增 PNG！");

                    // 跨日隔离：D1 保存 A，拨到 D2 保存 B，重启 D2 昨日 A 不回流
                    string dir2 = TempDir();
                    try
                    {
                        string root2 = Path.Combine(dir2, "shots");
                        string meta2 = Path.Combine(dir2, "meta");
                        var clk2 = new FixedClock { Now = new DateTime(2026, 12, 21, 23, 50, 0) };
                        var cfg2 = new AppConfig { RootPath = root2, PlanModeEnabled = true, Devices = new List<string> { "A", "B" } };
                        InspectionProgressStore st2, stR;
                        InspectionSessionController ss2, ssR;
                        OwnedFileVerifier vf2, vfR;
                        CaptureTransactionStore t2, tR;
                        CaptureCoordinator cd2, cdR;
                        BuildSession(root2, meta2, clk2, AppConfigCloner.Clone(cfg2), out st2, out ss2, out vf2, out t2, out cd2);
                        string idA = ss2.Plan.GetOrCreateDeviceId("A");
                        InspectionProgressSnapshot svA = null;
                        Assert.True(cd2.CommitNewCapture(idA, "A", clk2.Now.Date, ss2.Plan.RoundId, root2, "2026-12-21/A.png", MakePng(Color.Blue), false,
                            delegate(CaptureRecord rec)
                            {
                                string pe;
                                return ss2.TryCommitPreparedCaptureLocked(ss2.Plan.CreateSnapshot(), rec, cd2.ExportRecords(),
                                    clk2.Now.Date, ss2.Plan.RoundId, "A", Path.Combine(root2, "2026-12-21/A.png"), true, false, out svA, out pe);
                            }).Success);
                        ss2.Plan.ApplyAuthoritativeSnapshot(svA);

                        // 跨日到 2026-12-22
                        clk2.Now = new DateTime(2026, 12, 22, 0, 5, 0);
                        bool rolled;
                        ss2.EnsureCurrentDayResetIfRolled(out rolled);
                        Assert.True(rolled);
                        string idB = ss2.Plan.GetOrCreateDeviceId("B");
                        InspectionProgressSnapshot svB = null;
                        Assert.True(cd2.CommitNewCapture(idB, "B", clk2.Now.Date, ss2.Plan.RoundId, root2, "2026-12-22/B.png", MakePng(Color.Green), false,
                            delegate(CaptureRecord rec)
                            {
                                string pe;
                                return ss2.TryCommitPreparedCaptureLocked(ss2.Plan.CreateSnapshot(), rec, cd2.ExportRecords(),
                                    clk2.Now.Date, ss2.Plan.RoundId, "B", Path.Combine(root2, "2026-12-22/B.png"), true, false, out svB, out pe);
                            }).Success);
                        ss2.Plan.ApplyAuthoritativeSnapshot(svB);

                        BuildSession(root2, meta2, clk2, AppConfigCloner.Clone(cfg2), out stR, out ssR, out vfR, out tR, out cdR);
                        Assert.Equal(1, cdR.Records.Count);
                        Assert.Equal("B", cdR.Records[0].DeviceName);

                        // 缺文件 RetryLoadProgress：同步清空协调器并发失效通知
                        bool invalidated = false;
                        ssR.StateInvalidated += delegate { invalidated = true; };
                        File.Delete(stR.Path);
                        Assert.True(ssR.RetryLoadProgress(out err), err);
                        Assert.True(invalidated, "缺文件 RetryLoadProgress 必须触发 StateInvalidated！");
                        Assert.Equal(0, cdR.Records.Count);
                    }
                    finally { Cleanup(dir2); }
                }
                finally { Cleanup(dir); }
            });

            TestRunner.Run("R4-05 P0-05：after-progress 冻结后保存 B 预览仅含 B + 130 次提交后仍可恢复旧撤回 A", () =>
            {
                string dir = TempDir();
                try
                {
                    string root = Path.Combine(dir, "shots");
                    string meta = Path.Combine(dir, "meta");
                    string outZip = Path.Combine(dir, "out.zip");
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 14, 0, 0) };
                    var cfg = new AppConfig { RootPath = root, PlanModeEnabled = true, Devices = new List<string> { "A", "B" } };

                    InspectionProgressStore store, store2;
                    InspectionSessionController sess, sess2;
                    OwnedFileVerifier ver, ver2;
                    CaptureTransactionStore tx, tx2;
                    CaptureCoordinator coord, coord2;
                    BuildSession(root, meta, clock, AppConfigCloner.Clone(cfg), out store, out sess, out ver, out tx, out coord);

                    // 模拟 after-progress 中断：A 写入进度文件后被中断，留下持久化冻结项
                    string devA = sess.Plan.GetOrCreateDeviceId("A");
                    string relA = "2026-12-21/A.png";
                    tx.FaultInjector = delegate(string stage)
                    {
                        if (stage == "after-progress")
                            throw new IOException("模拟 after-progress 进程中断");
                    };
                    InspectionProgressSnapshot savedA = null;
                    CaptureCommitResult cA = coord.CommitNewCapture(devA, "A", clock.Now.Date, sess.Plan.RoundId, root, relA, MakePng(Color.Red), false,
                        delegate(CaptureRecord rec)
                        {
                            string pe;
                            return sess.TryCommitPreparedCaptureLocked(sess.Plan.CreateSnapshot(), rec, coord.ExportRecords(),
                                clock.Now.Date, sess.Plan.RoundId, "A", Path.Combine(root, relA), true, false, out savedA, out pe);
                        });
                    Assert.False(cA.Success);
                    Assert.True(cA.FrozenForReview);
                    tx.FaultInjector = null;

                    // 重启恢复后再保存 B
                    BuildSession(root, meta, clock, AppConfigCloner.Clone(cfg), out store2, out sess2, out ver2, out tx2, out coord2);
                    coord2.RunRecoveryOnStartup(root);
                    string devB = sess2.Plan.GetOrCreateDeviceId("B");
                    string relB = "2026-12-21/B.png";
                    InspectionProgressSnapshot savedB = null;
                    Assert.True(coord2.CommitNewCapture(devB, "B", clock.Now.Date, sess2.Plan.RoundId, root, relB, MakePng(Color.Green), false,
                        delegate(CaptureRecord rec)
                        {
                            string pe;
                            return sess2.TryCommitPreparedCaptureLocked(sess2.Plan.CreateSnapshot(), rec, coord2.ExportRecords(),
                                clock.Now.Date, sess2.Plan.RoundId, "B", Path.Combine(root, relB), true, false, out savedB, out pe);
                        }).Success);
                    sess2.Plan.ApplyAuthoritativeSnapshot(savedB);

                    // 预览仅含 B，绝不含冻结 A！
                    DailyZipPreview preview = DailyZipExporter.PreviewExport(root, coord2.ExportRecords(), ver2, tx2, clock.Now.Date, outZip);
                    Assert.True(preview.CanExport, preview.Error);
                    Assert.Equal(1, preview.Included.Count);
                    Assert.Equal(relB, preview.Included[0].EntryName);

                    // 独立场景：撤回 A 后连续提交 130 次 B，重启后仍可成功原位恢复 A
                    string dirW = TempDir();
                    try
                    {
                        string rw = Path.Combine(dirW, "shots");
                        string mw = Path.Combine(dirW, "meta");
                        var cw = new FixedClock { Now = new DateTime(2026, 12, 21, 15, 0, 0) };
                        var cfgw = new AppConfig { RootPath = rw, PlanModeEnabled = true, Devices = new List<string> { "A", "B" } };
                        InspectionProgressStore sw1, sw2;
                        InspectionSessionController ssw1, ssw2;
                        OwnedFileVerifier vw1, vw2;
                        CaptureTransactionStore txw1, txw2;
                        CaptureCoordinator cdw1, cdw2;
                        BuildSession(rw, mw, cw, AppConfigCloner.Clone(cfgw), out sw1, out ssw1, out vw1, out txw1, out cdw1);

                        string idA = ssw1.Plan.GetOrCreateDeviceId("A");
                        string rA = "2026-12-21/A.png";
                        InspectionProgressSnapshot snapA = null;
                        Assert.True(cdw1.CommitNewCapture(idA, "A", cw.Now.Date, ssw1.Plan.RoundId, rw, rA, MakePng(Color.Purple), false,
                            delegate(CaptureRecord rec)
                            {
                                string pe;
                                return ssw1.TryCommitPreparedCaptureLocked(ssw1.Plan.CreateSnapshot(), rec, cdw1.ExportRecords(),
                                    cw.Now.Date, ssw1.Plan.RoundId, "A", Path.Combine(rw, rA), true, false, out snapA, out pe);
                            }).Success);
                        ssw1.Plan.ApplyAuthoritativeSnapshot(snapA);

                        CaptureRecord recA = cdw1.FindLatestActiveForDevice("A");
                        InspectionProgressSnapshot snapWd = null;
                        CorrectionResult wd = cdw1.WithdrawCapture(recA, rw, cw.Now.Date,
                            delegate(CaptureRecord upd)
                            {
                                string pe;
                                return ssw1.TryCommitWithdrawOrRestoreLocked("A", false, upd, cdw1.ExportRecords(), out snapWd, out pe);
                            });
                        Assert.True(wd.Success, wd.Error);
                        ssw1.Plan.ApplyAuthoritativeSnapshot(snapWd);

                        // 连续 130 次提交 B（触发 128 条日志滑动窗口裁剪）
                        string idB = ssw1.Plan.GetOrCreateDeviceId("B");
                        for (int i = 0; i < 130; i++)
                        {
                            string rBi = "2026-12-21/B-" + i + ".png";
                            Assert.True(txw1.CommitImageBytes("cap-b-" + i, idB, cw.Now.Date, rw, rBi, MakePng(Color.Gray), false, null).Success);
                        }

                        // 重启后仍可成功恢复 A！
                        BuildSession(rw, mw, cw, AppConfigCloner.Clone(cfgw), out sw2, out ssw2, out vw2, out txw2, out cdw2);
                        CaptureRecord withdrawnA = cdw2.FindLatestWithdrawnForDevice("A");
                        Assert.NotNull(withdrawnA);
                        InspectionProgressSnapshot snapRest = null;
                        CorrectionResult rs = cdw2.RestoreWithdrawn(withdrawnA, rw, cw.Now.Date,
                            delegate(CaptureRecord upd)
                            {
                                string pe;
                                return ssw2.TryCommitWithdrawOrRestoreLocked("A", true, upd, cdw2.ExportRecords(), out snapRest, out pe);
                            });
                        Assert.True(rs.Success, "130 次提交裁剪后旧撤回 A 仍必须可恢复！实际错误=" + rs.Error);
                    }
                    finally { Cleanup(dirW); }
                }
                finally { Cleanup(dir); }
            });

            TestRunner.Run("R4-06 P0-07 & P2-02：POSIX 软链接别名越界拦截 + 隐私清空缓存拦截在途回填", () =>
            {
                string dir = TempDir();
                try
                {
                    // POSIX 软链接别名测试
                    if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                    {
                        string root = Path.Combine(dir, "real-root");
                        Directory.CreateDirectory(root);
                        string linkPath = Path.Combine(dir, "alias-to-root");
                        var psi = new ProcessStartInfo("ln", "-s \"" + root + "\" \"" + linkPath + "\"")
                        {
                            UseShellExecute = false,
                            RedirectStandardError = true
                        };
                        using (Process p = Process.Start(psi))
                        {
                            p.WaitForExit(5000);
                            Assert.Equal(0, p.ExitCode);
                        }
                        string aliasZip = Path.Combine(linkPath, "escape.zip");
                        string err;
                        Assert.False(DailyZipExporter.ValidateOutputPath(root, aliasZip, out err), "软链接别名写回源目录必须被拦截！");
                    }

                    // 隐私模式切换清空缓存并拦截在途解码回填
                    string imgPath = Path.Combine(dir, "sample.png");
                    File.WriteAllBytes(imgPath, MakePng(Color.Navy));
                    using (var cache = new ThumbnailCache())
                    {
                        int callbackCount = 0;
                        cache.RequestAsync(imgPath, "cap-priv@r1", 32, 32, delegate(string k, Bitmap bmp)
                        {
                            Interlocked.Increment(ref callbackCount);
                            if (bmp != null) bmp.Dispose();
                        });
                        // 立即清空（模拟切换到隐私模式）
                        cache.Clear();
                        Thread.Sleep(250);
                        Assert.Equal(0, cache.Count);
                        Assert.Equal(0, callbackCount);
                    }
                }
                finally { Cleanup(dir); }
            });
        }
    }
}
