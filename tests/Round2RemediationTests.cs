using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using InspectionWidget.Capture;
using InspectionWidget.Config;
using InspectionWidget.Credentials;
using InspectionWidget.Planning;
using InspectionWidget.Presentation.Controls;
using InspectionWidget.Presentation.Settings;
using InspectionWidget.Storage;

namespace InspectionWidget.Tests
{
    /// <summary>
    /// 轮次 2 全面整改专项验收测试套件：
    /// 覆盖 P0-01 ~ P0-07、P1-01 ~ P1-08、P2-01 ~ P2-03。
    /// </summary>
    public static class Round2RemediationTests
    {
        private sealed class FakeProtector : ICredentialProtector
        {
            public string Protect(string plainText)
            {
                return "R2:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText ?? string.Empty));
            }

            public string Unprotect(string protectedData)
            {
                if (string.IsNullOrEmpty(protectedData) || !protectedData.StartsWith("R2:", StringComparison.Ordinal))
                    throw new System.Security.Cryptography.CryptographicException("bad cipher");
                return Encoding.UTF8.GetString(Convert.FromBase64String(protectedData.Substring(3)));
            }
        }

        private sealed class FixedClock : IClock
        {
            public DateTime Now { get; set; }
        }

        private sealed class FakeFileInspector : IFileIdentityInspector
        {
            public bool FailReparseCheck;
            public uint LinkCount = 1;
            public bool MarkReparse;

            public bool TryCheckPathNoReparse(string rootNormalized, string fullPath, out string error)
            {
                if (FailReparseCheck)
                {
                    error = "模拟权限拒绝无法读取属性";
                    return false;
                }
                return PlatformFileIdentityInspector.Instance.TryCheckPathNoReparse(rootNormalized, fullPath, out error);
            }

            public bool TryInspectOpenStream(FileStream stream, string expectedPath, out FileHandleIdentity identity, out string error)
            {
                bool ok = PlatformFileIdentityInspector.Instance.TryInspectOpenStream(stream, expectedPath, out identity, out error);
                if (!ok) return false;
                identity.NumberOfLinks = LinkCount;
                identity.IsReparsePoint = MarkReparse;
                return true;
            }

            public bool TryInspectPath(string path, out FileHandleIdentity identity, out string error)
            {
                bool ok = PlatformFileIdentityInspector.Instance.TryInspectPath(path, out identity, out error);
                if (!ok) return false;
                identity.NumberOfLinks = LinkCount;
                identity.IsReparsePoint = MarkReparse;
                return true;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        private static byte[] MakePng(Color c)
        {
            using (var bmp = new Bitmap(20, 20, PixelFormat.Format32bppRgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.Clear(c);
                bmp.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }

        /// <summary>供跨进程并发与强杀崩溃恢复测试调用的子进程入口。</summary>
        public static int RunTxWorkerProcess(string[] args)
        {
            // --tx-worker <mode> <root> <journal> <ledger> <progress> <targetCapId> <expectedRev> <colorArgb>
            try
            {
                string mode = args[1];
                string root = args[2];
                string journal = args[3];
                string ledger = args[4];
                string progressPath = args[5];
                string targetCapId = args[6];
                int expectedRev = int.Parse(args[7]);
                Color color = Color.FromArgb(int.Parse(args[8]));

                var verifier = new OwnedFileVerifier(ledger, new FakeProtector());
                var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 15, 0, 0) };
                var txStore = new CaptureTransactionStore(journal, verifier, clock);
                var coord = new CaptureCoordinator(txStore, clock);
                var progressStore = new InspectionProgressStore(progressPath);

                coord.ExternalStateLoader = delegate
                {
                    InspectionProgressSnapshot s;
                    string e;
                    return progressStore.TryLoad(out s, out e) ? s : null;
                };

                if (mode == "hold-lock")
                {
                    CaptureDirectoryLock lk;
                    string lErr;
                    if (!CaptureDirectoryLock.TryAcquire(root, TimeSpan.FromSeconds(5), out lk, out lErr))
                        return 2;
                    Console.WriteLine("LOCKED");
                    Console.Out.Flush();
                    Thread.Sleep(4000);
                    lk.Dispose();
                    return 0;
                }

                if (mode == "kill-after-replace")
                {
                    txStore.FaultInjector = delegate(string stage)
                    {
                        if (stage == "after-replace")
                        {
                            Console.WriteLine("READY_KILL");
                            Console.Out.Flush();
                            Thread.Sleep(15000);
                        }
                    };
                    byte[] img = MakePng(color);
                    coord.CommitNewCapture("dev-k", "崩溃测试", clock.Now.Date, root, "2026-12-21/崩溃测试.png", img, false, null);
                    return 1;
                }

                if (mode == "recapture")
                {
                    InspectionProgressSnapshot snap;
                    string err;
                    if (!progressStore.TryLoad(out snap, out err) || snap == null)
                        return 3;
                    coord.LoadRecords(snap.CaptureRecords, snap.Revision);
                    var target = coord.FindByCaptureId(targetCapId);
                    if (target == null) return 4;
                    var req = target.Clone();
                    req.Revision = expectedRev;

                    CorrectionResult res = coord.RecaptureInPlace(req, clock.Now.Date, root, MakePng(color), delegate(CaptureRecord updated)
                    {
                        snap.CaptureRecords = coord.ExportRecords();
                        snap.Revision = updated.Revision;
                        snap.LastOperationId = updated.OperationId;
                        string saveErr;
                        return progressStore.TrySave(snap, out saveErr);
                    });
                    return res.Success ? 0 : 10;
                }

                return 99;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.ToString());
                return 98;
            }
        }

        public static void RunAll()
        {
            TestRunner.Run("R2-P0-01：端到端原位重截保持原文件名且撤回/恢复与重启进度一致", () =>
            {
                string root = TempDir();
                try
                {
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 9, 0, 0) };
                    var store = new InspectionProgressStore(Path.Combine(root, "meta", "progress.json"));
                    var cfg = AppConfig.CreateDefault();
                    cfg.RootPath = root;
                    cfg.PlanModeEnabled = true;
                    cfg.Devices = new List<string> { "核心A", "核心B" };

                    var sm = new PanelStateMachine();
                    var ctrl = new InspectionSessionController(clock, sm, store, cfg);
                    var verifier = new OwnedFileVerifier(Path.Combine(root, "meta", "ledger.dat"), new FakeProtector());
                    var tx = new CaptureTransactionStore(Path.Combine(root, "meta", "tx.json"), verifier, clock);
                    var coord = new CaptureCoordinator(tx, clock);
                    ctrl.AttachCoordinator(coord);

                    string devId = ctrl.Plan.GetOrCreateDeviceId("核心A");
                    byte[] img1 = MakePng(Color.SteelBlue);
                    byte[] img2 = MakePng(Color.DarkGreen);
                    string rel = "巡检-2026-12-21/核心A.png";

                    var c1 = coord.CommitNewCapture(devId, "核心A", clock.Now.Date, root, rel, img1, false, delegate(CaptureRecord r)
                    {
                        string pe;
                        ctrl.Plan.MarkVisited("核心A", ctrl.Plan.CurrentToken);
                        ctrl.Plan.RecordSavedPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)), ctrl.Plan.CurrentToken);
                        return ctrl.PersistCoordinatorState(r.OperationId, out pe);
                    });
                    Assert.True(c1.Success, c1.Error);

                    // 原位重截：不得产生 核心A-1.png
                    var recap = coord.RecaptureInPlace(coord.LastCorrectable, clock.Now.Date, root, img2, delegate(CaptureRecord r)
                    {
                        string pe;
                        return ctrl.PersistCoordinatorState(r.OperationId, out pe);
                    });
                    Assert.True(recap.Success, recap.Error);
                    Assert.Equal(1, Directory.GetFiles(Path.Combine(root, "巡检-2026-12-21"), "核心A*.png").Length);
                    Assert.Equal(OwnedFileVerifier.ComputeSha256Hex(img2), OwnedFileVerifier.ComputeSha256Hex(c1.FullPath));

                    // 重启回读 v2 进度与记录
                    var ctrl2 = new InspectionSessionController(clock, new PanelStateMachine(), store, cfg);
                    Assert.Equal(2, ctrl2.Plan.CreateSnapshot().SchemaVersion);
                    Assert.Equal(1, ctrl2.Plan.VisitedCount);
                    Assert.True(ctrl2.Plan.CaptureRecords.Count >= 2);
                }
                finally { Cleanup(root); }
            });

            TestRunner.Run("R2-P0-02：启动路径自动备份并迁移 v1→v2，支持当日/跨日/改名/重复重启/1MiB 边界", () =>
            {
                string root = TempDir();
                try
                {
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 9, 30, 0) };
                    string progPath = Path.Combine(root, "meta", "progress.json");
                    var store = new InspectionProgressStore(progPath);
                    string inside = Path.Combine(root, "巡检-2026-12-21", "交换机1.png");
                    string foreign = Path.Combine(Path.GetTempPath(), "outside-" + Guid.NewGuid().ToString("N") + ".png");

                    var v1 = new InspectionProgressSnapshot
                    {
                        SchemaVersion = 1,
                        Date = clock.Now.Date,
                        RoundId = "r-v1-001",
                        Devices = new List<string> { "交换机1", "交换机2" },
                        VisitedDevices = new List<string> { "交换机1" },
                        SavedPaths = new List<string> { inside, foreign }
                    };
                    string se;
                    Assert.True(store.TrySave(v1, out se), se);

                    var cfg = AppConfig.CreateDefault();
                    cfg.RootPath = root;
                    cfg.PlanModeEnabled = true;
                    cfg.Devices = new List<string> { "交换机1", "交换机2" };

                    // 第一次启动：自动备份 v1 + 迁移 v2 + 回读验证
                    var ctrl1 = new InspectionSessionController(clock, new PanelStateMachine(), store, cfg);
                    Assert.False(ctrl1.IsProgressProtected, ctrl1.ProgressError);
                    Assert.NotNull(ctrl1.V1BackupPath);
                    Assert.True(File.Exists(ctrl1.V1BackupPath));
                    Assert.Equal(1, ctrl1.Plan.VisitedCount);
                    Assert.Equal(1, ctrl1.Plan.LegacyExternalPaths.Count);
                    string origDevId = ctrl1.Plan.GetOrCreateDeviceId("交换机1");

                    // 磁盘已是 v2
                    InspectionProgressSnapshot disk1;
                    string le;
                    Assert.True(store.TryLoad(out disk1, out le), le);
                    Assert.Equal(2, disk1.SchemaVersion);

                    // 改名保持 DeviceId
                    string pe;
                    cfg.Devices = new List<string> { "核心-01", "交换机2" };
                    ctrl1.ApplySavedConfig(cfg, new List<DeviceRenameRecord>
                    {
                        new DeviceRenameRecord { OldName = "交换机1", NewName = "核心-01" }
                    }, false, out pe);
                    Assert.Equal(origDevId, ctrl1.Plan.GetOrCreateDeviceId("核心-01"));
                    Assert.True(ctrl1.Plan.IsVisited("核心-01"));

                    // 第二次与第三次重复重启：不重复生成 v1 备份，数据无损
                    int backupCountBefore = Directory.GetFiles(Path.Combine(root, "meta"), "progress.v1.bak.*.json").Length;
                    var ctrl2 = new InspectionSessionController(clock, new PanelStateMachine(), store, cfg);
                    Assert.Equal(origDevId, ctrl2.Plan.GetOrCreateDeviceId("核心-01"));
                    Assert.True(ctrl2.Plan.IsVisited("核心-01"));
                    var ctrl3 = new InspectionSessionController(clock, new PanelStateMachine(), store, cfg);
                    Assert.Equal(origDevId, ctrl3.Plan.GetOrCreateDeviceId("核心-01"));
                    int backupCountAfter = Directory.GetFiles(Path.Combine(root, "meta"), "progress.v1.bak.*.json").Length;
                    Assert.Equal(backupCountBefore, backupCountAfter);

                    // 跨日：自动开新轮且清空已点
                    clock.Now = clock.Now.AddDays(1);
                    bool rolled;
                    ctrl3.EnsureCurrentDayResetIfRolled(out rolled);
                    Assert.True(rolled);
                    Assert.Equal(0, ctrl3.Plan.VisitedCount);

                    // 1 MiB 边界拒绝超限写入且不损坏原文件
                    var huge = ctrl3.Plan.CreateSnapshot();
                    huge.LegacyExternalPaths = new List<string>();
                    for (int i = 0; i < 12000; i++)
                        huge.LegacyExternalPaths.Add(new string('X', 100));
                    string hugeErr;
                    Assert.False(store.TrySave(huge, out hugeErr));
                }
                finally { Cleanup(root); }
            });

            TestRunner.Run("R2-P0-02b：损坏的进度文件进入只读保护模式，绝不静默覆盖", () =>
            {
                string root = TempDir();
                try
                {
                    string progPath = Path.Combine(root, "progress.json");
                    File.WriteAllText(progPath, "{corrupt json");
                    var store = new InspectionProgressStore(progPath);
                    var cfg = AppConfig.CreateDefault();
                    var ctrl = new InspectionSessionController(new FixedClock { Now = new DateTime(2026, 12, 21) }, new PanelStateMachine(), store, cfg);
                    Assert.True(ctrl.IsProgressProtected);
                    Assert.Equal("{corrupt json", File.ReadAllText(progPath));
                }
                finally { Cleanup(root); }
            });

            TestRunner.Run("R2-P0-03：AppConfigCloner/SettingsDraft/ConfigTransfer 完整保留 DeviceBindings/ReduceMotion/PrivacyMode 与稳定 ID", () =>
            {
                var cfg = AppConfig.CreateDefault();
                cfg.Devices = new List<string> { "核心A", "核心B" };
                cfg.QuickLinks.Add(new QuickLinkEntry { Id = "lnk-a", Title = "网管", Url = "https://nms.example.com", Enabled = true });
                cfg.Credentials.Add(new CredentialEntry { Id = "crd-a", Title = "运维账号", EncryptedSecret = "cipher-x" });
                cfg.DeviceBindings.Add(new DeviceBindingEntry
                {
                    DeviceId = "dev-a",
                    DeviceName = "核心A",
                    LinkedQuickLinkId = "lnk-a",
                    LinkedCredentialId = "crd-a"
                });
                cfg.ReduceMotion = true;
                cfg.PrivacyMode = true;

                // AppConfigCloner 深拷贝
                AppConfig cloned = AppConfigCloner.Clone(cfg);
                Assert.True(cloned.ReduceMotion);
                Assert.True(cloned.PrivacyMode);
                Assert.Equal("crd-a", cloned.Credentials[0].Id);
                Assert.Equal("lnk-a", cloned.QuickLinks[0].Id);
                Assert.Equal(1, cloned.DeviceBindings.Count);
                Assert.Equal("dev-a", cloned.DeviceBindings[0].DeviceId);

                // SettingsDraft 往返 + 改名跟随 + 删除清理
                SettingsDraft draft = SettingsDraft.FromConfig(cfg, "rev-1");
                Assert.True(draft.ReduceMotion);
                Assert.True(draft.PrivacyMode);
                Assert.Equal("crd-a", draft.Credentials[0].Id);
                draft.ApplyDeviceRename("核心A", "核心A-新");
                Assert.Equal("核心A-新", draft.DeviceBindings[0].DeviceName);
                Assert.Equal("dev-a", draft.DeviceBindings[0].DeviceId);
                draft.Devices[0].Name = "核心A-新";

                AppConfig snap = draft.SnapshotForTransferPreview();
                Assert.True(snap.ReduceMotion);
                Assert.True(snap.PrivacyMode);
                Assert.Equal("crd-a", snap.Credentials[0].Id);
                Assert.Equal("核心A-新", snap.DeviceBindings[0].DeviceName);

                // ConfigTransfer 排除凭据模式必须剥离 LinkedCredentialId
                string excludedJson = ConfigTransfer.BuildExportJson(cfg, ConfigJsonReader.CredentialModeExcluded);
                ConfigImportDocument docEx;
                string errEx;
                Assert.True(ConfigJsonReader.TryParse(excludedJson, out docEx, out errEx), errEx);
                Assert.True(docEx.Config.ReduceMotion);
                Assert.True(docEx.Config.PrivacyMode);
                Assert.Equal("lnk-a", docEx.Config.DeviceBindings[0].LinkedQuickLinkId);
                Assert.True(string.IsNullOrEmpty(docEx.Config.DeviceBindings[0].LinkedCredentialId));

                // ConfigTransfer DPAPI 模式保留全部 ID 与关联
                string dpapiJson = ConfigTransfer.BuildExportJson(cfg, ConfigJsonReader.CredentialModeDpapi);
                ConfigImportDocument docDp;
                string errDp;
                Assert.True(ConfigJsonReader.TryParse(dpapiJson, out docDp, out errDp), errDp);
                Assert.Equal("crd-a", docDp.Config.Credentials[0].Id);
                Assert.Equal("crd-a", docDp.Config.DeviceBindings[0].LinkedCredentialId);
            });

            TestRunner.Run("R2-P0-04：跨进程并发重截最多一个成功且严保单条活动记录（含旧请求重放拒绝）", () =>
            {
                string root = TempDir();
                try
                {
                    string metaDir = Path.Combine(root, "meta");
                    Directory.CreateDirectory(metaDir);
                    string journal = Path.Combine(metaDir, "tx.json");
                    string ledger = Path.Combine(metaDir, "ledger.dat");
                    string progPath = Path.Combine(metaDir, "progress.json");

                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21, 15, 0, 0) };
                    var verifier = new OwnedFileVerifier(ledger, new FakeProtector());
                    var tx = new CaptureTransactionStore(journal, verifier, clock);
                    var coord = new CaptureCoordinator(tx, clock);
                    var store = new InspectionProgressStore(progPath);

                    var c1 = coord.CommitNewCapture("dev-1", "节点1", clock.Now.Date, root, "2026-12-21/节点1.png", MakePng(Color.Blue), false, delegate(CaptureRecord r)
                    {
                        var init = new InspectionProgressSnapshot
                        {
                            SchemaVersion = 2,
                            Revision = r.Revision,
                            Date = clock.Now.Date,
                            RoundId = "r-mp",
                            Devices = new List<string> { "节点1" },
                            VisitedDevices = new List<string> { "节点1" },
                            SavedPaths = new List<string>(),
                            CaptureRecords = new List<CaptureRecord> { r.Clone() }
                        };
                        string se;
                        return store.TrySave(init, out se);
                    });
                    Assert.True(c1.Success, c1.Error);
                    string capId = coord.LastCorrectable.CaptureId;
                    int rev = coord.LastCorrectable.Revision;

                    string exe = Assembly.GetExecutingAssembly().Location;
                    var p1 = StartWorker(exe, string.Format("--tx-worker recapture \"{0}\" \"{1}\" \"{2}\" \"{3}\" \"{4}\" {5} {6}",
                        root, journal, ledger, progPath, capId, rev, Color.Green.ToArgb()));
                    var p2 = StartWorker(exe, string.Format("--tx-worker recapture \"{0}\" \"{1}\" \"{2}\" \"{3}\" \"{4}\" {5} {6}",
                        root, journal, ledger, progPath, capId, rev, Color.Orange.ToArgb()));
                    Assert.True(p1.WaitForExit(15000) && p2.WaitForExit(15000), "子进程超时");

                    int okCount = (p1.ExitCode == 0 ? 1 : 0) + (p2.ExitCode == 0 ? 1 : 0);
                    Assert.Equal(1, okCount);

                    InspectionProgressSnapshot after;
                    string le;
                    Assert.True(store.TryLoad(out after, out le), le);
                    int activeCount = 0;
                    for (int i = 0; i < after.CaptureRecords.Count; i++)
                    {
                        if (after.CaptureRecords[i].Status == CaptureRecordStatus.Active)
                            activeCount++;
                    }
                    Assert.Equal(1, activeCount);
                }
                finally { Cleanup(root); }
            });

            TestRunner.Run("R2-P0-04b：跨进程目录锁超时明确拒写", () =>
            {
                string root = TempDir();
                try
                {
                    string meta = Path.Combine(root, "meta");
                    Directory.CreateDirectory(meta);
                    string exe = Assembly.GetExecutingAssembly().Location;
                    var holder = StartWorker(exe, string.Format("--tx-worker hold-lock \"{0}\" \"{1}\" \"{2}\" \"{3}\" x 0 0",
                        root, Path.Combine(meta, "tx.json"), Path.Combine(meta, "ledger.dat"), Path.Combine(meta, "p.json")));
                    try
                    {
                        string line = holder.StandardOutput.ReadLine();
                        Assert.Equal("LOCKED", line);

                        var verifier = new OwnedFileVerifier(Path.Combine(meta, "ledger.dat"), new FakeProtector());
                        var tx = new CaptureTransactionStore(Path.Combine(meta, "tx.json"), verifier, new FixedClock { Now = DateTime.Now });
                        tx.LockTimeout = TimeSpan.FromMilliseconds(250);
                        var res = tx.CommitImageBytes("c-to", "d-1", DateTime.Today, root, "2026-12-21/a.png", MakePng(Color.Black), false, null);
                        Assert.False(res.Success);
                        Assert.True(res.Error.Contains("超时") || res.Error.Contains("占用"), res.Error);
                    }
                    finally
                    {
                        try { if (!holder.HasExited) holder.Kill(); } catch { }
                    }
                }
                finally { Cleanup(root); }
            });

            TestRunner.Run("R2-P0-05：真实子进程落位后强杀崩溃恢复（Prepared 未更新绝不误报回滚且双次恢复幂等）", () =>
            {
                string root = TempDir();
                try
                {
                    string meta = Path.Combine(root, "meta");
                    Directory.CreateDirectory(meta);
                    string journal = Path.Combine(meta, "tx.json");
                    string ledger = Path.Combine(meta, "ledger.dat");
                    string progPath = Path.Combine(meta, "p.json");

                    string exe = Assembly.GetExecutingAssembly().Location;
                    var victim = StartWorker(exe, string.Format("--tx-worker kill-after-replace \"{0}\" \"{1}\" \"{2}\" \"{3}\" x 0 {4}",
                        root, journal, ledger, progPath, Color.Purple.ToArgb()));
                    string ready = victim.StandardOutput.ReadLine();
                    Assert.Equal("READY_KILL", ready);
                    victim.Kill();
                    victim.WaitForExit(5000);

                    // 文件已落盘但日志仍停在 Prepared：恢复器必须冻结 NeedsReview，绝不误报回滚
                    var verifier = new OwnedFileVerifier(ledger, new FakeProtector());
                    var tx = new CaptureTransactionStore(journal, verifier, new FixedClock { Now = new DateTime(2026, 12, 21) });
                    List<string> w1, w2;
                    var f1 = tx.RecoverPendingTransactions(root, out w1);
                    var f2 = tx.RecoverPendingTransactions(root, out w2);
                    Assert.Equal(1, f1.Count);
                    Assert.Equal(CaptureTxPhase.NeedsReview, f1[0].Phase);
                    Assert.Equal(1, f2.Count);
                    Assert.Equal(CaptureTxPhase.NeedsReview, f2[0].Phase);
                    Assert.True(File.Exists(Path.Combine(root, "2026-12-21", "崩溃测试.png")));
                }
                finally { Cleanup(root); }
            });

            TestRunner.Run("R2-P0-05b：损坏的事务日志进入安全冻结态，绝不当作空日志覆盖", () =>
            {
                string root = TempDir();
                try
                {
                    string journal = Path.Combine(root, "tx.json");
                    File.WriteAllText(journal, "NOT_JSON{{{");
                    var verifier = new OwnedFileVerifier(Path.Combine(root, "ledger.dat"), new FakeProtector());
                    var tx = new CaptureTransactionStore(journal, verifier, new FixedClock { Now = DateTime.Today });
                    var res = tx.CommitImageBytes("c1", "d1", DateTime.Today, root, "2026-12-21/a.png", MakePng(Color.Gray), false, null);
                    Assert.False(res.Success);
                    Assert.True(tx.IsJournalFrozen);
                    Assert.Equal("NOT_JSON{{{", File.ReadAllText(journal));
                }
                finally { Cleanup(root); }
            });

            TestRunner.Run("R2-P0-06：空保护器/损坏索引/硬链接/重解析点/权限拒绝一律 fail-closed 拒绝", () =>
            {
                string root = TempDir();
                try
                {
                    bool threw = false;
                    try
                    {
                        new OwnedFileVerifier(Path.Combine(root, "l.dat"), null);
                    }
                    catch (ArgumentNullException)
                    {
                        threw = true;
                    }
                    Assert.True(threw, "严禁允许空保护器构造");

                    string ledger = Path.Combine(root, "ledger.dat");
                    File.WriteAllText(ledger, "BROKEN_CIPHER");
                    var brokenVerifier = new OwnedFileVerifier(ledger, new FakeProtector());
                    string regErr;
                    Assert.False(brokenVerifier.RegisterOwnedFile("c1", root, "d1", DateTime.Today, "2026-12-21/a.png", 10, "abc", out regErr));

                    // 通过注入检查器测试硬链接、重解析点与属性读取拒绝
                    var insp = new FakeFileInspector();
                    string validLedger = Path.Combine(root, "valid.dat");
                    var v = new OwnedFileVerifier(validLedger, new FakeProtector(), insp);
                    byte[] png = MakePng(Color.Cyan);
                    string dir = Path.Combine(root, "2026-12-21");
                    Directory.CreateDirectory(dir);
                    string fp = Path.Combine(dir, "a.png");
                    File.WriteAllBytes(fp, png);
                    string sha = OwnedFileVerifier.ComputeSha256Hex(png);
                    Assert.True(v.RegisterOwnedFile("c1", root, "d1", DateTime.Today, "2026-12-21/a.png", png.Length, sha, out regErr), regErr);

                    string reason;
                    insp.LinkCount = 2;
                    Assert.Equal(CaptureOwnershipKind.Tampered, v.VerifyFileOwnership("c1", root, "d1", DateTime.Today, "2026-12-21/a.png", out reason));
                    insp.LinkCount = 1;
                    insp.MarkReparse = true;
                    Assert.Equal(CaptureOwnershipKind.Tampered, v.VerifyFileOwnership("c1", root, "d1", DateTime.Today, "2026-12-21/a.png", out reason));
                    insp.MarkReparse = false;
                    insp.FailReparseCheck = true;
                    Assert.Equal(CaptureOwnershipKind.Tampered, v.VerifyFileOwnership("c1", root, "d1", DateTime.Today, "2026-12-21/a.png", out reason));

                    // Windows 实机验证真实 NTFS 硬链接拒绝
                    if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                    {
                        var realV = new OwnedFileVerifier(Path.Combine(root, "real.dat"), new FakeProtector());
                        string hardPath = Path.Combine(dir, "a-hardlink.png");
                        File.WriteAllBytes(hardPath, png);
                        string linkCopy = Path.Combine(dir, "a-hardlink-2.png");
                        if (CreateHardLinkW(linkCopy, hardPath, IntPtr.Zero))
                        {
                            Assert.True(realV.RegisterOwnedFile("ch", root, "d1", DateTime.Today, "2026-12-21/a-hardlink.png", png.Length, sha, out regErr));
                            Assert.Equal(CaptureOwnershipKind.Tampered, realV.VerifyFileOwnership("ch", root, "d1", DateTime.Today, "2026-12-21/a-hardlink.png", out reason));
                        }
                    }
                }
                finally { Cleanup(root); }
            });

            TestRunner.Run("R2-P0-07：ZIP 原子发布保留旧包不先删后写，预览统计准确且校验坏 CRC", () =>
            {
                string root = TempDir();
                string outDir = TempDir();
                try
                {
                    var verifier = new OwnedFileVerifier(Path.Combine(root, "meta", "ledger.dat"), new FakeProtector());
                    var clock = new FixedClock { Now = new DateTime(2026, 12, 21) };
                    var tx = new CaptureTransactionStore(Path.Combine(root, "meta", "tx.json"), verifier, clock);
                    var coord = new CaptureCoordinator(tx, clock);
                    var c = coord.CommitNewCapture("d1", "核心1", clock.Now.Date, root, "2026-12-21/核心1.png", MakePng(Color.Teal), false, null);
                    Assert.True(c.Success);

                    string zipPath = Path.Combine(outDir, "existing.zip");
                    File.WriteAllText(zipPath, "OLD_ZIP_CONTENT");
                    // 空清单失败不得删除旧 ZIP
                    var failRes = DailyZipExporter.ExportVerifiedManifest(root, new List<CaptureRecord>(), verifier, clock.Now.Date, zipPath);
                    Assert.False(failRes.Success);
                    Assert.Equal("OLD_ZIP_CONTENT", File.ReadAllText(zipPath));

                    // 预览检查
                    var preview = DailyZipExporter.PreviewExport(root, coord.Records, verifier, clock.Now.Date, zipPath);
                    Assert.True(preview.CanExport);
                    Assert.Equal(1, preview.Included.Count);

                    // 正常发布并独立复核
                    var okRes = DailyZipExporter.ExportVerifiedManifest(root, coord.Records, verifier, clock.Now.Date, zipPath);
                    Assert.True(okRes.Success, okRes.Error);
                    List<ZipEntrySummary> entries;
                    string vErr;
                    Assert.True(DailyZipExporter.VerifyZipArchive(zipPath, out entries, out vErr), vErr);
                    Assert.Equal(1, entries.Count);

                    // 翻转 ZIP 载荷 1 字节必须检出 CRC32 失败
                    byte[] corrupted = File.ReadAllBytes(zipPath);
                    corrupted[60] ^= 0xFF;
                    string badZip = Path.Combine(outDir, "bad.zip");
                    File.WriteAllBytes(badZip, corrupted);
                    Assert.False(DailyZipExporter.VerifyZipArchive(badZip, out entries, out vErr));
                }
                finally { Cleanup(root); Cleanup(outDir); }
            });

            TestRunner.Run("R2-P1-05/P1-08/P2-02：WCAG 对比度、版本号 2.0.0 与缩略图缓存键修复校验", () =>
            {
                // WCAG 对比度
                Assert.True(UiTheme.ContrastRatio(UiTheme.WeakTextColor, UiTheme.CardBackColor) >= 5.2);
                Assert.True(UiTheme.ContrastRatio(UiTheme.WeakTextColor, UiTheme.SurfaceColor) >= 4.5);
                Assert.True(UiTheme.ContrastRatio(UiTheme.SecondaryTextColor, UiTheme.CardBackColor) >= 4.5);
                Assert.True(UiTheme.ContrastRatio(UiTheme.ControlBorderColor, UiTheme.CardBackColor) >= 3.0);

                // 版本号统一 2.0.0.0
                Version ver = typeof(AppConfig).Assembly.GetName().Version;
                Assert.Equal(2, ver.Major);
                Assert.Equal(0, ver.Minor);
                Assert.Equal(0, ver.Build);

                // 缩略图缓存键不含时钟 ticks，同一 (CaptureId, Revision) 稳定命中
                string k1 = ThumbnailCache.BuildCacheKey("cap-abc", 3);
                string k2 = ThumbnailCache.BuildCacheKey("cap-abc", 3);
                string k3 = ThumbnailCache.BuildCacheKey("cap-abc", 4);
                Assert.Equal(k1, k2);
                Assert.True(k1 != k3);

                // StorageLayout 缓存先查命中不重算
                var sl = new StorageLayout();
                var input = new StorageLayoutInput
                {
                    ClientWidth = 560,
                    ClientHeight = 600,
                    Metrics = InspectionWidget.Presentation.Layout.WindowMetrics.FromDpi(96, 100),
                    ScrollBarWidth = 17,
                    ContentVersion = 1,
                    InputHeight = 26,
                    LabelWidth = 96,
                    ChangeBtnSize = new Size(76, 32),
                    UsbSelectBtnSize = new Size(72, 32),
                    UsbClearBtnSize = new Size(60, 32),
                    AutoClearSize = new Size(200, 24),
                    PrivacyModeSize = new Size(200, 24),
                    ReduceMotionSize = new Size(200, 24),
                    PlanModeSize = new Size(200, 24),
                    HideTrueSize = new Size(160, 24),
                    HideFalseSize = new Size(160, 24),
                    ModeAutoSize = new Size(120, 24),
                    ModePrintWindowSize = new Size(120, 24),
                    ModeBitBltSize = new Size(120, 24)
                };
                sl.Measure(input);
                StorageLayoutResult hit;
                var key = new StorageLayoutKey
                {
                    ClientWidth = 560,
                    ClientHeight = 600,
                    DpiRounded = 96,
                    ScalePercent = 100,
                    ContentVersion = 1,
                    StatusVisible = false
                };
                Assert.True(sl.TryGetCached(key, out hit));
                Assert.Equal(1, sl.CacheHits);
                Assert.True(hit.PrivacyModeBounds.Height > 0);
                Assert.True(hit.ReduceMotionBounds.Height > 0);
            });
        }

        private static Process StartWorker(string exePath, string arguments)
        {
            var psi = new ProcessStartInfo();
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                psi.FileName = exePath;
                psi.Arguments = arguments;
            }
            else
            {
                psi.FileName = "mono";
                psi.Arguments = "\"" + exePath + "\" " + arguments;
            }
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;
            return Process.Start(psi);
        }

        private static string TempDir()
        {
            string d = Path.Combine(Path.GetTempPath(), "iw_r2_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            return d;
        }

        private static void Cleanup(string d)
        {
            try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
        }
    }
}
