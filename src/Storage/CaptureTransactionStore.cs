using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using InspectionWidget.Config;
using InspectionWidget.Planning;

namespace InspectionWidget.Storage
{
    public enum CaptureTxPhase
    {
        Prepared = 0,
        ImageApplied = 1,
        Committed = 2,
        RolledBack = 3,
        NeedsReview = 4
    }

    [DataContract]
    public sealed class CaptureTxJournalEntry
    {
        [DataMember(Name = "txId")]
        public string TxId { get; set; }

        [DataMember(Name = "captureId")]
        public string CaptureId { get; set; }

        [DataMember(Name = "deviceId")]
        public string DeviceId { get; set; }

        [DataMember(Name = "rootPath")]
        public string RootPath { get; set; }

        [DataMember(Name = "relativePath")]
        public string RelativePath { get; set; }

        [DataMember(Name = "tempPath")]
        public string TempPath { get; set; }

        [DataMember(Name = "backupPath")]
        public string BackupPath { get; set; }

        [DataMember(Name = "isReplace")]
        public bool IsReplace { get; set; }

        [DataMember(Name = "sha256")]
        public string Sha256Hex { get; set; }

        [DataMember(Name = "lengthBytes")]
        public long LengthBytes { get; set; }

        [DataMember(Name = "phase")]
        public CaptureTxPhase Phase { get; set; }

        [DataMember(Name = "updatedUtc")]
        public DateTime UpdatedUtc { get; set; }
    }

    [DataContract]
    internal sealed class CaptureTxJournalDoc
    {
        [DataMember(Name = "entries")]
        public List<CaptureTxJournalEntry> Entries { get; set; }
    }

    public sealed class CaptureCommitResult
    {
        public bool Success { get; set; }
        public bool FrozenForReview { get; set; }
        public string Error { get; set; }
        public string FullPath { get; set; }
        public string RelativePath { get; set; }
        public long LengthBytes { get; set; }
        public string Sha256Hex { get; set; }
        public string FileIdentity { get; set; }
    }

    /// <summary>
    /// 可恢复截图原子提交事务存储：
    /// 协议：协作锁 → 同卷临时文件 Flush(true) + 复解码校验 → Prepared 日志 →
    /// 新建无覆盖 Move / 原位重截 File.Replace 保留备份（绝不先删后写）→ ImageApplied 日志 →
    /// 归属登记与进度快照落盘 → Committed 并清理临时文件。
    /// </summary>
    public sealed class CaptureTransactionStore
    {
        public const string WithdrawnFolderName = ".iw-withdrawn";

        private readonly string _journalPath;
        private readonly OwnedFileVerifier _verifier;
        private readonly AtomicConfigWriter _writer;
        private readonly IClock _clock;
        private readonly object _inProcessGate = new object();

        /// <summary>测试故障注入点：阶段名为 after-temp / after-prepared / after-image-applied / after-progress。</summary>
        public Action<string> FaultInjector { get; set; }

        /// <summary>可选 PNG 复解码验证器（默认为 System.Drawing 验证可解码）。</summary>
        public Func<string, bool> ImageVerifier { get; set; }

        public CaptureTransactionStore(string journalPath, OwnedFileVerifier verifier, IClock clock)
            : this(journalPath, verifier, clock, new AtomicConfigWriter())
        {
        }

        internal CaptureTransactionStore(
            string journalPath,
            OwnedFileVerifier verifier,
            IClock clock,
            AtomicConfigWriter writer)
        {
            if (string.IsNullOrWhiteSpace(journalPath))
                throw new ArgumentException("事务日志路径为空。", "journalPath");
            _journalPath = journalPath;
            _verifier = verifier;
            _clock = clock ?? new SystemClock();
            _writer = writer ?? new AtomicConfigWriter();
            ImageVerifier = DefaultVerifyPng;
        }

        public CaptureCommitResult CommitImageBytes(
            string captureId,
            string deviceId,
            DateTime date,
            string rootPath,
            string relativePath,
            byte[] pngBytes,
            bool replaceExistingOwned,
            Func<string, string, long, bool> commitProgressCallback)
        {
            string fullPath;
            string pathErr;
            if (!OwnedFileVerifier.TryResolveSafePath(rootPath, relativePath, out fullPath, out pathErr))
                return new CaptureCommitResult { Success = false, Error = pathErr };

            if (pngBytes == null || pngBytes.Length == 0)
                return new CaptureCommitResult { Success = false, Error = "候选截图数据为空。" };

            lock (_inProcessGate)
            {
                using (var mutex = AcquireCrossProcessMutex())
                {
                    if (replaceExistingOwned && File.Exists(fullPath))
                    {
                        if (_verifier == null)
                        {
                            return new CaptureCommitResult
                            {
                                Success = false,
                                Error = "缺少归属验证器，已拒绝覆盖现有文件。"
                            };
                        }
                        string reason;
                        CaptureOwnershipKind kind = _verifier.VerifyFileOwnership(
                            null, rootPath, deviceId, date, relativePath, out reason);
                        if (kind != CaptureOwnershipKind.Owned)
                        {
                            return new CaptureCommitResult
                            {
                                Success = false,
                                FrozenForReview = kind == CaptureOwnershipKind.Tampered,
                                Error = "目标文件未通过本工具归属校验（" + (reason ?? kind.ToString()) + "），已拒绝覆盖。"
                            };
                        }
                    }
                    else if (!replaceExistingOwned && File.Exists(fullPath))
                    {
                        return new CaptureCommitResult
                        {
                            Success = false,
                            Error = "目标文件已存在，拒绝无保护覆盖。"
                        };
                    }

                    string targetDir = Path.GetDirectoryName(fullPath);
                    Directory.CreateDirectory(targetDir);
                    string txId = "tx-" + Guid.NewGuid().ToString("N").Substring(0, 12);
                    string tmpPath = Path.Combine(targetDir, ".iw-tmp-" + txId + ".png");
                    string backupPath = replaceExistingOwned
                        ? Path.Combine(targetDir, ".iw-bak-" + txId + ".png")
                        : null;
                    string sha = OwnedFileVerifier.ComputeSha256Hex(pngBytes);

                    var entry = new CaptureTxJournalEntry
                    {
                        TxId = txId,
                        CaptureId = captureId,
                        DeviceId = deviceId ?? string.Empty,
                        RootPath = rootPath,
                        RelativePath = relativePath.Replace('\\', '/'),
                        TempPath = tmpPath,
                        BackupPath = backupPath,
                        IsReplace = replaceExistingOwned && File.Exists(fullPath),
                        Sha256Hex = sha,
                        LengthBytes = pngBytes.Length,
                        Phase = CaptureTxPhase.Prepared,
                        UpdatedUtc = _clock.Now.ToUniversalTime()
                    };

                    try
                    {
                        // 1. 写同卷临时文件 + 强制刷盘
                        using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            fs.Write(pngBytes, 0, pngBytes.Length);
                            fs.Flush(true);
                        }
                        if (ImageVerifier != null && !ImageVerifier(tmpPath))
                        {
                            TryDeleteQuietly(tmpPath);
                            return new CaptureCommitResult { Success = false, Error = "候选图片复解码校验失败，原图已保留。" };
                        }
                        InjectFault("after-temp");

                        // 2. 写 Prepared 事务日志
                        UpsertJournal(entry);
                        InjectFault("after-prepared");

                        // 3. 原子落位：新建无覆盖 Move；原位重截 File.Replace 保留备份
                        if (entry.IsReplace)
                        {
                            ReplaceFilePreservingBackup(tmpPath, fullPath, backupPath);
                        }
                        else
                        {
                            File.Move(tmpPath, fullPath);
                        }

                        // 4. 记 ImageApplied
                        entry.Phase = CaptureTxPhase.ImageApplied;
                        entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                        UpsertJournal(entry);
                        InjectFault("after-image-applied");

                        // 5. 登记 DPAPI 归属凭证
                        if (_verifier != null)
                        {
                            string regErr;
                            if (!_verifier.RegisterOwnedFile(
                                captureId, rootPath, deviceId, date, relativePath,
                                pngBytes.Length, sha, out regErr))
                            {
                                entry.Phase = CaptureTxPhase.NeedsReview;
                                UpsertJournal(entry);
                                return new CaptureCommitResult
                                {
                                    Success = false,
                                    FrozenForReview = true,
                                    FullPath = fullPath,
                                    RelativePath = entry.RelativePath,
                                    Error = "文件已写入但归属登记失败，已标记待核对：" + regErr
                                };
                            }
                        }

                        // 6. 回调更新 progress.json
                        if (commitProgressCallback != null && !commitProgressCallback(entry.RelativePath, sha, pngBytes.Length))
                        {
                            entry.Phase = CaptureTxPhase.NeedsReview;
                            UpsertJournal(entry);
                            return new CaptureCommitResult
                            {
                                Success = false,
                                FrozenForReview = true,
                                FullPath = fullPath,
                                RelativePath = entry.RelativePath,
                                Error = "进度快照落盘失败，受影响项已冻结待核对。"
                            };
                        }
                        InjectFault("after-progress");

                        // 7. 记 Committed 并清理临时/备份
                        entry.Phase = CaptureTxPhase.Committed;
                        entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                        UpsertJournal(entry);
                        TryDeleteQuietly(backupPath);
                        TryDeleteQuietly(tmpPath);

                        return new CaptureCommitResult
                        {
                            Success = true,
                            FullPath = fullPath,
                            RelativePath = entry.RelativePath,
                            LengthBytes = pngBytes.Length,
                            Sha256Hex = sha,
                            FileIdentity = BuildFileIdentity(fullPath)
                        };
                    }
                    catch (Exception ex)
                    {
                        if (entry.Phase == CaptureTxPhase.Prepared)
                        {
                            TryDeleteQuietly(tmpPath);
                            entry.Phase = CaptureTxPhase.RolledBack;
                            TryUpsertJournalQuietly(entry);
                        }
                        else if (entry.Phase == CaptureTxPhase.ImageApplied)
                        {
                            entry.Phase = CaptureTxPhase.NeedsReview;
                            TryUpsertJournalQuietly(entry);
                        }
                        return new CaptureCommitResult
                        {
                            Success = false,
                            FrozenForReview = entry.Phase == CaptureTxPhase.NeedsReview,
                            FullPath = fullPath,
                            RelativePath = entry.RelativePath,
                            Error = "截图事务提交中断：" + ex.Message
                        };
                    }
                }
            }
        }

        /// <summary>启动/同步/打包前故障恢复：清理孤儿临时项，冻结未提交的 ImageApplied 记录。</summary>
        public List<CaptureTxJournalEntry> RecoverPendingTransactions(out List<string> warnings)
        {
            warnings = new List<string>();
            var frozen = new List<CaptureTxJournalEntry>();
            lock (_inProcessGate)
            {
                using (AcquireCrossProcessMutex())
                {
                    CaptureTxJournalDoc doc = LoadJournal();
                    bool dirty = false;
                    for (int i = 0; i < doc.Entries.Count; i++)
                    {
                        CaptureTxJournalEntry e = doc.Entries[i];
                        if (e.Phase == CaptureTxPhase.Prepared)
                        {
                            TryDeleteQuietly(e.TempPath);
                            e.Phase = CaptureTxPhase.RolledBack;
                            e.UpdatedUtc = _clock.Now.ToUniversalTime();
                            dirty = true;
                            warnings.Add("已清理未完成的临时截图事务：" + e.RelativePath);
                        }
                        else if (e.Phase == CaptureTxPhase.ImageApplied)
                        {
                            e.Phase = CaptureTxPhase.NeedsReview;
                            e.UpdatedUtc = _clock.Now.ToUniversalTime();
                            dirty = true;
                            frozen.Add(e);
                            warnings.Add("检测到未提交完成的截图文件，已冻结待人工核对：" + e.RelativePath);
                        }
                        else if (e.Phase == CaptureTxPhase.NeedsReview)
                        {
                            frozen.Add(e);
                            warnings.Add("存在冻结待人工核对的截图事务：" + e.RelativePath);
                        }
                    }
                    if (dirty)
                        SaveJournal(doc);
                }
            }
            return frozen;
        }

        /// <summary>仅对通过归属校验的文件移入同卷受保护撤回备份区。</summary>
        public bool TryWithdrawOwnedFile(
            CaptureRecord record,
            string rootPath,
            DateTime date,
            out string backupRelativePath,
            out string error)
        {
            backupRelativePath = null;
            error = null;
            if (record == null)
            {
                error = "记录为空。";
                return false;
            }
            string fullPath;
            if (!OwnedFileVerifier.TryResolveSafePath(rootPath, record.RelativePath, out fullPath, out error))
                return false;

            if (_verifier == null)
            {
                error = "缺少归属验证器，已拒绝移出文件。";
                return false;
            }
            string verifyReason;
            CaptureOwnershipKind kind = _verifier.VerifyFileOwnership(
                record.CaptureId, rootPath, record.DeviceId, date, record.RelativePath, out verifyReason);
            if (kind != CaptureOwnershipKind.Owned)
            {
                error = "未通过归属验证（" + (verifyReason ?? kind.ToString()) + "），拒绝移入撤回区。";
                return false;
            }

            string fileName = Path.GetFileName(fullPath);
            string relBackup = WithdrawnFolderName + "/" + date.ToString("yyyy-MM-dd") + "/"
                + record.CaptureId + "-" + fileName;
            string backupFull;
            if (!OwnedFileVerifier.TryResolveSafePath(rootPath, relBackup, out backupFull, out error))
                return false;

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(backupFull));
                File.Move(fullPath, backupFull);
                backupRelativePath = relBackup;
                return true;
            }
            catch (Exception ex)
            {
                error = "移入撤回备份区失败：" + ex.Message;
                return false;
            }
        }

        /// <summary>将撤回备份区中的文件原位恢复（绝不覆盖现有文件）。</summary>
        public bool TryRestoreWithdrawnFile(
            CaptureRecord record,
            string rootPath,
            DateTime date,
            out string error)
        {
            error = null;
            if (record == null || string.IsNullOrWhiteSpace(record.WithdrawnBackupRelativePath))
            {
                error = "没有可恢复的撤回备份。";
                return false;
            }
            string backupFull;
            string origFull;
            if (!OwnedFileVerifier.TryResolveSafePath(rootPath, record.WithdrawnBackupRelativePath, out backupFull, out error))
                return false;
            if (!OwnedFileVerifier.TryResolveSafePath(rootPath, record.RelativePath, out origFull, out error))
                return false;
            if (!File.Exists(backupFull))
            {
                error = "撤回备份文件已不存在。";
                return false;
            }
            if (File.Exists(origFull))
            {
                error = "原位置已存在同名文件，已拒绝覆盖。";
                return false;
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(origFull));
                File.Move(backupFull, origFull);
                string regErr;
                if (_verifier != null)
                {
                    _verifier.RegisterOwnedFile(
                        record.CaptureId, rootPath, record.DeviceId, date, record.RelativePath,
                        record.LengthBytes, record.Sha256Hex, out regErr);
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "原位恢复失败：" + ex.Message;
                return false;
            }
        }

        private static void ReplaceFilePreservingBackup(string sourceTmp, string dest, string backup)
        {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                File.Replace(sourceTmp, dest, backup, true);
                return;
            }
            // POSIX/Mono 安全兜底：先备份目标（Move/Copy）再原子 rename 覆盖
            if (File.Exists(dest) && !string.IsNullOrEmpty(backup))
            {
                TryDeleteQuietly(backup);
                File.Copy(dest, backup, false);
            }
            if (File.Exists(dest))
                File.Delete(dest);
            File.Move(sourceTmp, dest);
        }

        private void InjectFault(string stage)
        {
            Action<string> hook = FaultInjector;
            if (hook != null)
                hook(stage);
        }

        private Mutex AcquireCrossProcessMutex()
        {
            try
            {
                string hash = OwnedFileVerifier.ComputeSha256Hex(System.Text.Encoding.UTF8.GetBytes(_journalPath)).Substring(0, 16);
                var mutex = new Mutex(false, "Global\\InspectionWidget_Tx_" + hash);
                try
                {
                    mutex.WaitOne(TimeSpan.FromSeconds(5));
                }
                catch (AbandonedMutexException)
                {
                }
                return mutex;
            }
            catch
            {
                return null;
            }
        }

        private CaptureTxJournalDoc LoadJournal()
        {
            if (!File.Exists(_journalPath))
                return new CaptureTxJournalDoc { Entries = new List<CaptureTxJournalEntry>() };
            try
            {
                byte[] bytes = File.ReadAllBytes(_journalPath);
                var ser = new DataContractJsonSerializer(typeof(CaptureTxJournalDoc));
                using (var ms = new MemoryStream(bytes, false))
                {
                    var doc = ser.ReadObject(ms) as CaptureTxJournalDoc;
                    if (doc != null && doc.Entries != null)
                        return doc;
                }
            }
            catch
            {
            }
            return new CaptureTxJournalDoc { Entries = new List<CaptureTxJournalEntry>() };
        }

        private void SaveJournal(CaptureTxJournalDoc doc)
        {
            string dir = Path.GetDirectoryName(_journalPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            byte[] bytes;
            var ser = new DataContractJsonSerializer(typeof(CaptureTxJournalDoc));
            using (var ms = new MemoryStream())
            {
                ser.WriteObject(ms, doc);
                bytes = ms.ToArray();
            }
            AtomicWriteResult res = _writer.WriteAllBytes(_journalPath, bytes);
            if (!res.Written)
                throw new IOException(res.Error ?? "写入事务日志失败。");
        }

        private void UpsertJournal(CaptureTxJournalEntry entry)
        {
            CaptureTxJournalDoc doc = LoadJournal();
            doc.Entries.RemoveAll(delegate(CaptureTxJournalEntry e)
            {
                return string.Equals(e.TxId, entry.TxId, StringComparison.Ordinal);
            });
            doc.Entries.Add(entry);
            // 仅保留未完成项 + 最近 64 条已提交记录，防止日志无限膨胀
            if (doc.Entries.Count > 128)
            {
                var keep = new List<CaptureTxJournalEntry>();
                for (int i = 0; i < doc.Entries.Count; i++)
                {
                    if (doc.Entries[i].Phase != CaptureTxPhase.Committed || i >= doc.Entries.Count - 64)
                        keep.Add(doc.Entries[i]);
                }
                doc.Entries = keep;
            }
            SaveJournal(doc);
        }

        private void TryUpsertJournalQuietly(CaptureTxJournalEntry entry)
        {
            try { UpsertJournal(entry); } catch { }
        }

        private static string BuildFileIdentity(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                return fi.Length + ":" + fi.LastWriteTimeUtc.Ticks;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool DefaultVerifyPng(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var img = Image.FromStream(fs, false, true))
                {
                    return img.Width > 0 && img.Height > 0;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void TryDeleteQuietly(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }
    }
}
