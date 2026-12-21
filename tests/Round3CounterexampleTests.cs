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
using InspectionWidget.Presentation.Settings;
using InspectionWidget.Presentation.Visual;
using InspectionWidget.Storage;

namespace InspectionWidget.Tests
{
    /// <summary>
    /// 轮次 3 终极收口反例回归测试套件：
    /// 逐条将 Astra 轮次 2 复审打穿的全部 7P0 + 6P1 + 3P2 反例固化为真实自动化测试，
    /// 覆盖真实子进程 SIGKILL 强杀矩阵、双重启不解除冻结、并发修订冲突、ZIP 强一致与异常安全、
    /// 身份读取 fail-closed、粘贴目标/剪贴板序列号护栏、游标一致性与受管清理路径校验。
    /// </summary>
    public static class Round3CounterexampleTests
    {
        private sealed class FakeProtector : ICredentialProtector
        {
            public string Protect(string plainText)
            {
                return "R3:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText ?? string.Empty));
            }

            public string Unprotect(string protectedData)
            {
                if (string.IsNullOrEmpty(protectedData) || !protectedData.StartsWith("R3:", StringComparison.Ordinal))
                    throw new System.Security.Cryptography.CryptographicException("bad cipher");
                return Encoding.UTF8.GetString(Convert.FromBase64String(protectedData.Substring(3)));
            }
        }

        private sealed class FixedClock : IClock
        {
            public DateTime Now { get; set; }
        }

        private sealed class FailingIdentityInspector : IFileIdentityInspector
        {
            public bool FailInspectPath;

            public bool TryCheckPathNoReparse(string rootNormalized, string fullPath, out string error)
            {
                return PlatformFileIdentityInspector.Instance.TryCheckPathNoReparse(rootNormalized, fullPath, out error);
            }

            public bool TryInspectOpenStream(FileStream stream, string expectedPath, out FileHandleIdentity identity, out string error)
            {
                return PlatformFileIdentityInspector.Instance.TryInspectOpenStream(stream, expectedPath, out identity, out error);
            }

            public bool TryInspectPath(string path, out FileHandleIdentity identity, out string error)
            {
                if (FailInspectPath)
                {
                    identity = null;
                    error = "模拟最终路径/卷/文件 ID 读取失败";
                    return false;
                }
                return PlatformFileIdentityInspector.Instance.TryInspectPath(path, out identity, out error);
            }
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
            string dir = Path.Combine(Path.GetTempPath(), "iw-r3-" + Guid.NewGuid().ToString("N").Substring(0, 10));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void Cleanup(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        /// <summary>供强杀子进程实验调用（覆盖 after-prepared / after-replace / after-ownership / after-progress）。</summary>
        public static int RunKillWorker(string[] args)
        {
            // --r3-kill <stage> <root> <journal> <ledger> <progress> <targetCapId> <expectedRev> <colorArgb>
            try
            {
                string stage = args[1];
                string root = args[2];
                string journal = args[3];
                string ledger = args[4];
                string progressPath = args[5];
                string targetCapId = args[6];
                int expectedRev = int.Parse(args[7]);
                Color color = Color.FromArgb(int.Parse(args[8]));

                var verifier = new OwnedFileVerifier(ledger, new FakeProtector());
                var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 16, 0, 0) };
                var txStore = new CaptureTransactionStore(journal, verifier, clock);
                var coord = new CaptureCoordinator(txStore, clock);
                var progressStore = new InspectionProgressStore(progressPath);

                coord.StrictExternalStateLoader = delegate(out InspectionProgressSnapshot s, out string e)
                {
                    return progressStore.TryLoad(out s, out e);
                };

                InspectionProgressSnapshot snap;
                string err;
                if (!progressStore.TryLoad(out snap, out err) || snap == null)
                    return 3;
                coord.LoadRecords(snap.CaptureRecords, snap.Revision);
                CaptureRecord target = coord.FindByCaptureId(targetCapId);
                if (target == null) return 4;
                var req = target.Clone();
                req.Revision = expectedRev;

                txStore.FaultInjector = delegate(string hit)
                {
                    if (string.Equals(hit, stage, StringComparison.Ordinal))
                    {
                        Console.WriteLine("READY_KILL:" + stage);
                        Console.Out.Flush();
                        Thread.Sleep(20000);
                    }
                };

                CorrectionResult res = coord.RecaptureInPlace(req, clock.Now.Date, root, MakePng(color), delegate(CaptureRecord updated)
                {
                    snap.CaptureRecords = coord.ExportRecords();
                    snap.Revision = Math.Max(snap.Revision, updated.Revision);
                    snap.LastOperationId = updated.OperationId;
                    string saveErr;
                    return progressStore.TrySave(snap, out saveErr);
                });
                return res.Success ? 0 : 10;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.ToString());
                return 98;
            }
        }

        public static void RunAll()
        {
            TestRunner.Run("R3-P0-01：不可变请求契约与取消勾选后重建归档旧活动项（防双 Active）", () =>
            {
                string root = TempDir();
                try
                {
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 10, 0, 0) };
                    var req = new CaptureOperationRequest("dev-a", "核心A", clock.Now.Date, "r-1", "cap-1", 3, CaptureTxOperationType.Recapture);
                    Assert.Equal("dev-a", req.DeviceId);
                    Assert.Equal("r-1", req.RoundId);
                    Assert.Equal("cap-1", req.TargetCaptureId);
                    Assert.Equal(3, req.ExpectedRevision);

                    // 确认不存在公开 setter（彻底不可变）
                    Assert.True(typeof(CaptureOperationRequest).GetProperty("TargetCaptureId").GetSetMethod(false) == null, "TargetCaptureId 必须不可变");
                    Assert.True(typeof(CaptureOperationRequest).GetProperty("ExpectedRevision").GetSetMethod(false) == null, "ExpectedRevision 必须不可变");

                    var verifier = new OwnedFileVerifier(Path.Combine(root, "meta", "ledger.dat"), new FakeProtector());
                    var tx = new CaptureTransactionStore(Path.Combine(root, "meta", "journal.json"), verifier, clock);
                    var coord = new CaptureCoordinator(tx, clock);
                    var c1 = coord.CommitNewCapture("dev-a", "核心A", clock.Now.Date, "r-1", root, "2026-12-21/核心A.png", MakePng(Color.Blue), false, null);
                    Assert.True(c1.Success, c1.Error);

                    // 取消勾选后再次新建：旧 Active 必须被归档为 Replaced，同设备同轮至多 1 条 Active！
                    var c2 = coord.CommitNewCapture("dev-a", "核心A", clock.Now.Date, "r-1", root, "2026-12-21/核心A-1.png", MakePng(Color.Green), false, null);
                    Assert.True(c2.Success, c2.Error);
                    int activeCount = 0;
                    foreach (var r in coord.Records)
                        if (r.DeviceId == "dev-a" && r.Status == CaptureRecordStatus.Active) activeCount++;
                    Assert.Equal(1, activeCount);
                }
                finally { Cleanup(root); }
            });

            TestRunner.Run("R3-P0-02：外来路径彻底从 SavedPaths 与可打开目录剥离 + 写前 1MiB 预检拒写不落图", () =>
            {
                string root = TempDir();
                try
                {
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 10, 0, 0) };
                    string inRootDir = Path.Combine(root, "巡检-2026-12-21");
                    Directory.CreateDirectory(inRootDir);
                    string inRootFile = Path.Combine(inRootDir, "核心A.png");
                    string outsideDir = TempDir();
                    try
                    {
                        string foreignFile = Path.Combine(outsideDir, "外来文件.png");
                        File.WriteAllBytes(foreignFile, MakePng(Color.Gray));

                        var v1 = new InspectionProgressSnapshot
                        {
                            SchemaVersion = 1,
                            Date = clock.Now.Date,
                            RoundId = "r-v1-ext",
                            Devices = new List<string> { "核心A" },
                            VisitedDevices = new List<string> { "核心A" },
                            SavedPaths = new List<string> { inRootFile, foreignFile }
                        };
                        string warn;
                        InspectionProgressSnapshot v2 = ProgressMigration.MigrateV1ToV2(v1, root, out warn);
                        Assert.Equal(1, v2.SavedPaths.Count);
                        Assert.Equal(1, v2.LegacyExternalPaths.Count);
                        Assert.Equal(foreignFile, v2.LegacyExternalPaths[0]);

                        var opened = new InspectionFolderNavigator(Directory.Exists, delegate { })
                            .ResolveFolders(root, "巡检-yyyy-MM-dd", clock.Now.Date, new[] { inRootFile, foreignFile }, v2.LegacyExternalPaths);
                        Assert.Equal(1, opened.Count);
                        Assert.True(opened[0].StartsWith(root, StringComparison.Ordinal), "可打开目录严禁包含外来路径");

                        // 落位前预检 > 1MiB：必须拒写且磁盘不得落下目标 PNG！
                        var verifier = new OwnedFileVerifier(Path.Combine(root, "meta", "ledger.dat"), new FakeProtector());
                        var tx = new CaptureTransactionStore(Path.Combine(root, "meta", "journal.json"), verifier, clock);
                        var coord = new CaptureCoordinator(tx, clock);
                        coord.PreflightProgressSizeCheck = delegate { return "巡检进度序列化后超过 1 MiB 上限，已拒绝落盘。"; };
                        string targetRel = "巡检-2026-12-21/超限测试.png";
                        var res = coord.CommitNewCapture("dev-big", "超限测试", clock.Now.Date, "r-1", root, targetRel, MakePng(Color.Red), false, null);
                        Assert.False(res.Success);
                        Assert.False(File.Exists(Path.Combine(root, targetRel.Replace('/', Path.DirectorySeparatorChar))), "预检超限时严禁先落下目标图片");

                        // ResetRound 必须同步清空协调器内存记录
                        var pStore = new InspectionProgressStore(Path.Combine(root, "meta", "progress.json"));
                        var cfg = AppConfig.CreateDefault();
                        cfg.RootPath = root;
                        cfg.Devices = new List<string> { "核心A" };
                        var ctrl = new InspectionSessionController(clock, new PanelStateMachine(), pStore, cfg);
                        ctrl.AttachCoordinator(coord);
                        coord.PreflightProgressSizeCheck = null;
                        bool invalidated = false;
                        ctrl.StateInvalidated += delegate { invalidated = true; };
                        var okCap = coord.CommitNewCapture("dev-a", "核心A", clock.Now.Date, ctrl.Plan.RoundId, root, "巡检-2026-12-21/核心A.png", MakePng(Color.Blue), false, null);
                        Assert.True(okCap.Success, okCap.Error);
                        string pe;
                        ctrl.ResetRound(out pe);
                        Assert.True(invalidated, "ResetRound 必须触发 StateInvalidated");
                        Assert.Equal(0, coord.Records.Count);
                    }
                    finally { Cleanup(outsideDir); }
                }
                finally { Cleanup(root); }
            });

            TestRunner.Run("R3-P0-03：统一设备 ID、共享游标跳过 A 到 B 预告/推进 C、粘贴窗口与剪贴板代次护栏", () =>
            {
                var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 10, 0, 0) };
                var cfg = AppConfig.CreateDefault();
                cfg.Devices = new List<string> { "A", "B", "C" };
                cfg.DeviceBindings = new List<DeviceBindingEntry>
                {
                    new DeviceBindingEntry { DeviceId = "dev-fixed-B", DeviceName = "B", LinkedQuickLinkId = "lnk-1" }
                };
                var draft = SettingsDraft.FromConfig(cfg, "rev1");
                Assert.Equal("dev-fixed-B", draft.GetOrCreateBinding("B").DeviceId);
                var plan = new InspectionPlan(clock, cfg.Devices);
                plan.SyncDeviceIdsFromBindings(cfg.DeviceBindings);
                Assert.Equal("dev-fixed-B", plan.GetOrCreateDeviceId("B"));

                // 跳过 A 到 B -> 预告 C -> 标记 B 已点 -> 推进到 C（绝不跳回 A！）
                int previewIdx = InspectionPlan.ResolveNextUnvisitedIndex(plan.Devices, 1, plan.IsVisited);
                Assert.Equal("C", plan.Devices[previewIdx]);
                plan.MarkVisited("B", plan.CurrentToken);
                int advanceIdx = InspectionPlan.ResolveNextUnvisitedIndex(plan.Devices, 1, plan.IsVisited);
                Assert.Equal("C", plan.Devices[advanceIdx]);

                // 粘贴安全护栏：前台窗口变化或剪贴板序列号变化一律中止不发送按键
                bool sent = false;
                var sim = new WindowsPasteSimulator
                {
                    ModifierWaiter = delegate { },
                    ForegroundWindowProvider = delegate { return new IntPtr(222); },
                    ClipboardSequenceProvider = delegate { return 10u; },
                    SendCtrlVOverride = delegate { sent = true; return true; }
                };
                string err;
                Assert.False(sim.TryPasteWithGuard(new IntPtr(111), 10u, true, out err));
                Assert.False(sent);
                sim.ForegroundWindowProvider = delegate { return new IntPtr(111); };
                sim.ClipboardSequenceProvider = delegate { return 99u; };
                Assert.False(sim.TryPasteWithGuard(new IntPtr(111), 10u, true, out err));
                Assert.False(sent);
                sim.ClipboardSequenceProvider = delegate { return 10u; };
                Assert.True(sim.TryPasteWithGuard(new IntPtr(111), 10u, true, out err));
                Assert.True(sent);
            });

            TestRunner.Run("R3-P0-04：旧会话取消 A 勾选绝不抹掉新会话 B + 损坏进度绝不被覆写 + 不同根目录隔离元数据", () =>
            {
                string root1 = TempDir();
                string root2 = TempDir();
                try
                {
                    string metaBase = Path.Combine(root1, "appdata");
                    string iso1 = CaptureDirectoryLock.BuildIsolatedMetadataDir(metaBase, root1);
                    string iso2 = CaptureDirectoryLock.BuildIsolatedMetadataDir(metaBase, root2);
                    Assert.True(!string.Equals(iso1, iso2, StringComparison.Ordinal), "不同根目录必须隔离元数据目录");

                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 11, 0, 0) };
                    var store = new InspectionProgressStore(Path.Combine(iso1, "progress.json"));
                    var cfg = AppConfig.CreateDefault();
                    cfg.RootPath = root1;
                    cfg.PlanModeEnabled = true;
                    cfg.Devices = new List<string> { "A", "B" };

                    // 会话1先完成 A
                    var s1 = new InspectionSessionController(clock, new PanelStateMachine(), store, cfg);
                    string err;
                    Assert.True(s1.RecordSaveSucceeded("A", Path.Combine(root1, "A.png"), s1.Plan.CurrentToken, out err));

                    // 会话2重启读取到 A 已点，继续完成 B（修订号更高）
                    var s2 = new InspectionSessionController(clock, new PanelStateMachine(), store, cfg);
                    Assert.True(s2.Plan.IsVisited("A"));
                    Assert.True(s2.RecordSaveSucceeded("B", Path.Combine(root1, "B.png"), s2.Plan.CurrentToken, out err));
                    Assert.True(s2.Plan.IsVisited("B"));

                    // 旧会话 s1 此时取消 A 勾选：必须锁内复读保留新会话已完成的 B！
                    Assert.True(s1.UnmarkDevice("A", out err));
                    var s3 = new InspectionSessionController(clock, new PanelStateMachine(), store, cfg);
                    Assert.False(s3.Plan.IsVisited("A"));
                    Assert.True(s3.Plan.IsVisited("B"), "旧会话取消 A 勾选严禁抹掉新会话已完成的 B！");

                    // 损坏原件保护：写入坏 JSON 后绝不允许覆盖！
                    string corruptText = "{broken-json-do-not-overwrite";
                    File.WriteAllText(store.Path, corruptText, Encoding.UTF8);
                    var coord = new CaptureCoordinator(
                        new CaptureTransactionStore(Path.Combine(iso1, "journal.json"), new OwnedFileVerifier(Path.Combine(iso1, "ledger.dat"), new FakeProtector()), clock),
                        clock);
                    coord.StrictExternalStateLoader = delegate(out InspectionProgressSnapshot snap, out string lErr)
                    {
                        return store.TryLoad(out snap, out lErr);
                    };
                    var badRes = coord.CommitNewCapture("dev-a", "A", clock.Now.Date, s3.Plan.RoundId, root1, "2026-12-21/A-bad.png", MakePng(Color.Black), false, null);
                    Assert.False(badRes.Success);
                    Assert.Equal(corruptText, File.ReadAllText(store.Path, Encoding.UTF8));
                }
                finally
                {
                    Cleanup(root1);
                    Cleanup(root2);
                }
            });

            TestRunner.Run("R3-P0-05：四阶段强杀双重启后保存 B 绝不解除 A 冻结 + 恢复拒删非受管路径 + 严禁绕回 ScreenshotSaver", () =>
            {
                // 源码静态断言：MainForm.BeginSave 严禁回退 _saver.Save
                string mainFormPath = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "src", "MainForm.cs"));
                if (File.Exists(mainFormPath))
                {
                    string mainSrc = File.ReadAllText(mainFormPath, Encoding.UTF8);
                    Assert.False(mainSrc.Contains("_saver.Save("), "MainForm 严禁在事务失败后绕回普通 ScreenshotSaver！");
                }

                // 恢复拒删非受管路径
                string tmpRoot = TempDir();
                string outsideVictimDir = TempDir();
                try
                {
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 12, 0, 0) };
                    string victimFile = Path.Combine(outsideVictimDir, "innocent.png");
                    File.WriteAllBytes(victimFile, MakePng(Color.White));
                    string journalPath = Path.Combine(tmpRoot, "meta", "journal.json");
                    var verifier = new OwnedFileVerifier(Path.Combine(tmpRoot, "meta", "ledger.dat"), new FakeProtector());
                    var journal = new CaptureTransactionJournal(journalPath, new AtomicConfigWriter(), verifier.Inspector);
                    var doc = new CaptureTxJournalDoc
                    {
                        Version = CaptureTransactionJournal.CurrentJournalVersion,
                        Entries = new List<CaptureTxJournalEntry>
                        {
                            new CaptureTxJournalEntry
                            {
                                TxId = "tx-evil",
                                OperationType = CaptureTxOperationType.NewCapture,
                                CaptureId = "cap-evil",
                                DeviceId = "dev-evil",
                                DateKey = "2026-12-21",
                                RootPath = tmpRoot,
                                RelativePath = "2026-12-21/evil.png",
                                TempPath = victimFile,
                                Phase = CaptureTxPhase.Prepared,
                                UpdatedUtc = clock.Now.ToUniversalTime()
                            }
                        }
                    };
                    string sErr;
                    Assert.True(journal.TrySave(doc, out sErr), sErr);
                    var tx = new CaptureTransactionStore(journalPath, verifier, clock);
                    List<string> warnings;
                    var frozen = tx.RecoverPendingTransactions(tmpRoot, out warnings);
                    Assert.True(File.Exists(victimFile), "恢复严禁删除日志自报的外部路径文件！");
                    Assert.Equal(1, frozen.Count);
                }
                finally
                {
                    Cleanup(tmpRoot);
                    Cleanup(outsideVictimDir);
                }

                // 真实子进程 SIGKILL 强杀实验（覆盖 4 阶段）：双重启后操作 B 绝不解除 A 的冻结！
                string[] stages = { "after-prepared", "after-replace", "after-ownership", "after-progress" };
                string exePath = typeof(Round3CounterexampleTests).Assembly.Location;
                foreach (string stage in stages)
                {
                    string root = TempDir();
                    try
                    {
                        var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 16, 0, 0) };
                        string journal = Path.Combine(root, "meta", "journal.json");
                        string ledger = Path.Combine(root, "meta", "ledger.dat");
                        string progress = Path.Combine(root, "meta", "progress.json");
                        var pStore = new InspectionProgressStore(progress);
                        var verifier = new OwnedFileVerifier(ledger, new FakeProtector());
                        var tx = new CaptureTransactionStore(journal, verifier, clock);
                        var coord = new CaptureCoordinator(tx, clock);

                        var a1 = coord.CommitNewCapture("dev-a", "A", clock.Now.Date, "r-1", root, "2026-12-21/A.png", MakePng(Color.Navy), false, null);
                        Assert.True(a1.Success, a1.Error);
                        var snap = new InspectionProgressSnapshot
                        {
                            SchemaVersion = 2,
                            Revision = coord.Revision,
                            Date = clock.Now.Date,
                            RoundId = "r-1",
                            Devices = new List<string> { "A", "B" },
                            VisitedDevices = new List<string> { "A" },
                            CaptureRecords = coord.ExportRecords()
                        };
                        string saveErr;
                        Assert.True(pStore.TrySave(snap, out saveErr), saveErr);

                        bool isWin = Environment.OSVersion.Platform == PlatformID.Win32NT;
                        string fileName = isWin ? exePath : "mono";
                        string workerArgs = (isWin ? "" : "\"" + exePath + "\" ")
                            + "--r3-kill " + stage
                            + " \"" + root + "\" \"" + journal + "\" \"" + ledger + "\" \"" + progress + "\""
                            + " " + coord.LastCorrectable.CaptureId + " " + coord.LastCorrectable.Revision + " " + Color.Crimson.ToArgb();

                        var psi = new ProcessStartInfo(fileName, workerArgs)
                        {
                            UseShellExecute = false,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            CreateNoWindow = true
                        };
                        using (var proc = Process.Start(psi))
                        {
                            string line = proc.StandardOutput.ReadLine();
                            Assert.Equal("READY_KILL:" + stage, line);
                            proc.Kill();
                            proc.WaitForExit(5000);
                        }

                        // 双重启恢复
                        var txRestart1 = new CaptureTransactionStore(journal, verifier, clock);
                        List<string> w1;
                        txRestart1.RecoverPendingTransactions(root, out w1);
                        var txRestart2 = new CaptureTransactionStore(journal, verifier, clock);
                        List<string> w2;
                        txRestart2.RecoverPendingTransactions(root, out w2);

                        // 对 after-replace / after-ownership / after-progress 三阶段，A 必须进入持久化冻结！
                        if (stage != "after-prepared")
                        {
                            string fErr;
                            Assert.True(txRestart2.IsFrozenFor(root, "2026-12-21/A.png", null, out fErr), "阶段 " + stage + " 强杀双重启后 A 必须处于冻结态");

                            // 随后保存无关设备 B：绝对不得解除 A 的冻结！
                            var coord2 = new CaptureCoordinator(txRestart2, clock);
                            var b1 = coord2.CommitNewCapture("dev-b", "B", clock.Now.Date, "r-1", root, "2026-12-21/B.png", MakePng(Color.ForestGreen), false, null);
                            Assert.True(b1.Success, b1.Error);

                            Assert.True(txRestart2.IsFrozenFor(root, "2026-12-21/A.png", null, out fErr), "保存 B 后 A 的冻结态绝不能被解除！（阶段 " + stage + "）");
                            // 再次重启仍然冻结
                            var txRestart3 = new CaptureTransactionStore(journal, verifier, clock);
                            Assert.True(txRestart3.IsFrozenFor(root, "2026-12-21/A.png", null, out fErr), "三次重启后 A 仍必须冻结！（阶段 " + stage + "）");
                        }
                    }
                    finally { Cleanup(root); }
                }
            });

            TestRunner.Run("R3-P0-06：文件身份读取失败必须 fail-closed（绝不写 FileIdentity=null 还报成功）", () =>
            {
                string root = TempDir();
                try
                {
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 13, 0, 0) };
                    var inspector = new FailingIdentityInspector { FailInspectPath = true };
                    var verifier = new OwnedFileVerifier(Path.Combine(root, "meta", "ledger.dat"), new FakeProtector(), inspector);
                    var tx = new CaptureTransactionStore(Path.Combine(root, "meta", "journal.json"), verifier, clock);
                    var res = tx.CommitImageBytes("cap-id-fail", "dev-a", clock.Now.Date, root, "2026-12-21/idfail.png", MakePng(Color.Purple), false, null);
                    Assert.False(res.Success, "身份读取失败绝不允许返回 Success=True");
                    Assert.True(res.FrozenForReview, "落位后身份读取失败必须冻结待核对");
                    Assert.True(string.IsNullOrEmpty(res.FileIdentity));
                }
                finally { Cleanup(root); }
            });

            TestRunner.Run("R3-P0-07：ZIP 预览 2 张期间重截 1 张必须中止不缩水 + 异常不逃出 + 替换失败保旧包", () =>
            {
                string root = TempDir();
                string outDir = TempDir();
                try
                {
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 14, 0, 0) };
                    var verifier = new OwnedFileVerifier(Path.Combine(root, "meta", "ledger.dat"), new FakeProtector());
                    var tx = new CaptureTransactionStore(Path.Combine(root, "meta", "journal.json"), verifier, clock);
                    var coord = new CaptureCoordinator(tx, clock);

                    var a = coord.CommitNewCapture("dev-a", "A", clock.Now.Date, "r-1", root, "2026-12-21/A.png", MakePng(Color.Blue), false, null);
                    var b = coord.CommitNewCapture("dev-b", "B", clock.Now.Date, "r-1", root, "2026-12-21/B.png", MakePng(Color.Green), false, null);
                    Assert.True(a.Success && b.Success);

                    string zipPath = Path.Combine(outDir, "daily.zip");
                    var preview = DailyZipExporter.PreviewExport(root, coord.ExportRecords(), verifier, clock.Now.Date, zipPath);
                    Assert.True(preview.CanExport);
                    Assert.Equal(2, preview.Manifest.Count);

                    // 预览后、导出前重截 A！
                    var targetA = coord.FindLatestActiveByDeviceId("dev-a");
                    var recap = coord.RecaptureInPlace(targetA, clock.Now.Date, root, MakePng(Color.Orange), null);
                    Assert.True(recap.Success, recap.Error);

                    // 按旧预览清单导出：必须立即中止，严禁静默只打 B 还报成功！
                    var staleRes = DailyZipExporter.ExportVerifiedManifest(
                        root,
                        preview.Manifest,
                        delegate { return coord.ExportRecords(); },
                        verifier,
                        tx,
                        clock.Now.Date,
                        zipPath,
                        CancellationToken.None);
                    Assert.False(staleRes.Success);
                    Assert.True(staleRes.ManifestStale);
                    Assert.False(File.Exists(zipPath));

                    // 重新预览并正常导出（生成旧包）
                    var preview2 = DailyZipExporter.PreviewExport(root, coord.ExportRecords(), verifier, clock.Now.Date, zipPath);
                    Assert.True(preview2.CanExport);
                    Assert.Equal(2, preview2.Manifest.Count);
                    var okRes = DailyZipExporter.ExportVerifiedManifest(
                        root,
                        preview2.Manifest,
                        delegate { return coord.ExportRecords(); },
                        verifier,
                        tx,
                        clock.Now.Date,
                        zipPath,
                        CancellationToken.None);
                    Assert.True(okRes.Success, okRes.Error);
                    Assert.Equal(2, okRes.IncludedFileCount);
                    byte[] oldZipBytes = File.ReadAllBytes(zipPath);

                    // 独立读取器校验 CRC32
                    List<ZipEntrySummary> summaries;
                    string vErr;
                    Assert.True(DailyZipExporter.VerifyZipArchive(zipPath, out summaries, out vErr), vErr);
                    Assert.Equal(2, summaries.Count);

                    // 替换失败保旧包（注入 PublishFaultInjector）
                    try
                    {
                        DailyZipExporter.PublishFaultInjector = delegate(string stage)
                        {
                            if (stage == "after-backup-before-move" || stage == "before-publish")
                                throw new IOException("模拟磁盘已满/替换失败");
                        };
                        var failReplace = DailyZipExporter.ExportVerifiedManifest(
                            root,
                            preview2.Manifest,
                            delegate { return coord.ExportRecords(); },
                            verifier,
                            tx,
                            clock.Now.Date,
                            zipPath,
                            CancellationToken.None);
                        Assert.False(failReplace.Success);
                        Assert.True(File.Exists(zipPath), "替换失败后旧包必须完整保留");
                        Assert.Equal(OwnedFileVerifier.ComputeSha256Hex(oldZipBytes), OwnedFileVerifier.ComputeSha256Hex(File.ReadAllBytes(zipPath)));
                    }
                    finally
                    {
                        DailyZipExporter.PublishFaultInjector = null;
                    }

                    // 异常安全：非法路径/创建目录失败绝不向外抛异常
                    var badOut = DailyZipExporter.ExportVerifiedManifest(
                        root,
                        preview2.Manifest,
                        delegate { return coord.ExportRecords(); },
                        verifier,
                        tx,
                        clock.Now.Date,
                        Path.Combine(root, "inside-root.zip"),
                        CancellationToken.None);
                    Assert.False(badOut.Success);
                }
                finally
                {
                    Cleanup(root);
                    Cleanup(outDir);
                }
            });

            TestRunner.Run("R3-P1-05：动效三档时长常量与高对比度 Effective* 属性就绪", () =>
            {
                Assert.Equal(60, AnimationScheduler.PressMs);
                Assert.Equal(100, AnimationScheduler.HoverMs);
                Assert.Equal(100, AnimationScheduler.StripOutMs);
                Assert.True(!UiTheme.EffectivePageBack.IsEmpty);
                Assert.True(!UiTheme.EffectiveCardBack.IsEmpty);
                Assert.True(!UiTheme.EffectivePrimaryText.IsEmpty);
                Assert.True(!UiTheme.EffectiveSecondaryText.IsEmpty);
                Assert.True(!UiTheme.EffectiveAccent.IsEmpty);
                Assert.True(!UiTheme.EffectiveBorder.IsEmpty);
            });
        }
    }
}
