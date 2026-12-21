using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using InspectionWidget.Config;
using InspectionWidget.Planning;

namespace InspectionWidget.Storage
{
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
    /// 可恢复截图原子提交事务门面（P0-04 / P0-05 / P2-01）：
    /// 拆分职责至：
    /// - CaptureDirectoryLock（规范根目录跨进程 Mutex、超时拒写、废弃锁先恢复）；
    /// - CaptureTransactionJournal（日志路径校验、损坏冻结、原子写盘）；
    /// - CaptureTransactionRecovery（基于句柄身份与 SHA-256 的精确恢复判定）。
    /// 支持新建、原位重截、受保护撤回、原位恢复四类事务，全部在同一锁与协议下运行。
    /// </summary>
    public sealed class CaptureTransactionStore
    {
        public const string WithdrawnFolderName = ".iw-withdrawn";

        private readonly CaptureTransactionJournal _journal;
        private readonly OwnedFileVerifier _verifier;
        private readonly CaptureTransactionRecovery _recovery;
        private readonly IFileIdentityInspector _inspector;
        private readonly IClock _clock;

        public TimeSpan LockTimeout { get; set; }

        /// <summary>测试故障注入点：阶段名为 after-temp / after-prepared / after-replace / after-image-applied / after-ownership / after-progress / after-move。</summary>
        public Action<string> FaultInjector { get; set; }

        /// <summary>可选 PNG 复解码验证器（默认为验证 PNG 签名与 System.Drawing 解码）。</summary>
        public Func<byte[], bool> ImageBytesVerifier { get; set; }

        /// <summary>兼容旧测试的路径复解码验证器。</summary>
        public Func<string, bool> ImageVerifier { get; set; }

        public bool IsJournalFrozen
        {
            get { return _journal.IsFrozen; }
        }

        public string JournalError
        {
            get { return _journal.FrozenReason; }
        }

        public string JournalPath
        {
            get { return _journal.JournalPath; }
        }

        public OwnedFileVerifier Verifier
        {
            get { return _verifier; }
        }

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
            _verifier = verifier;
            _clock = clock ?? new SystemClock();
            _inspector = verifier != null ? verifier.Inspector : PlatformFileIdentityInspector.Instance;
            _journal = new CaptureTransactionJournal(journalPath, writer ?? new AtomicConfigWriter(), _inspector);
            _recovery = new CaptureTransactionRecovery(_journal, _verifier, _inspector, _clock);
            LockTimeout = CaptureDirectoryLock.DefaultTimeout;
            ImageBytesVerifier = OwnedFileVerifier.IsValidPngBytes;
            ImageVerifier = DefaultVerifyPngFile;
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
            return CommitImageBytes(
                captureId,
                null,
                0,
                deviceId,
                date,
                rootPath,
                relativePath,
                pngBytes,
                replaceExistingOwned,
                null,
                commitProgressCallback);
        }

        public CaptureCommitResult CommitImageBytes(
            string captureId,
            string expectedTargetCaptureId,
            int expectedRevision,
            string deviceId,
            DateTime date,
            string rootPath,
            string relativePath,
            byte[] pngBytes,
            bool replaceExistingOwned,
            Func<string> validateStateUnderLock,
            Func<string, string, long, bool> commitProgressCallback)
        {
            string fullPath;
            string pathErr;
            if (!OwnedFileVerifier.TryResolveSafePath(rootPath, relativePath, _inspector, out fullPath, out pathErr))
                return new CaptureCommitResult { Success = false, Error = pathErr };

            if (pngBytes == null || pngBytes.Length == 0)
                return new CaptureCommitResult { Success = false, Error = "候选截图数据为空。" };

            if (ImageBytesVerifier != null && !ImageBytesVerifier(pngBytes))
                return new CaptureCommitResult { Success = false, Error = "候选图片数据无效或解码失败，原图已保留。" };

            CaptureDirectoryLock dirLock;
            string lockErr;
            if (!CaptureDirectoryLock.TryAcquire(rootPath, LockTimeout, out dirLock, out lockErr))
                return new CaptureCommitResult { Success = false, Error = lockErr };

            using (dirLock)
            {
                if (dirLock.WasAbandoned)
                {
                    List<string> recWarnings;
                    bool corrupted;
                    _recovery.RecoverLocked(out recWarnings, out corrupted);
                    if (corrupted)
                        return new CaptureCommitResult { Success = false, FrozenForReview = true, Error = _journal.FrozenReason };
                }

                // 确认日志未处于损坏冻结态
                CaptureTxJournalDoc checkDoc;
                string journalErr;
                if (!_journal.TryLoad(out checkDoc, out journalErr))
                    return new CaptureCommitResult { Success = false, FrozenForReview = true, Error = journalErr };

                // 锁内校验调用方请求（防过期请求重放 / 双活动记录）
                if (validateStateUnderLock != null)
                {
                    string stateErr = validateStateUnderLock();
                    if (!string.IsNullOrEmpty(stateErr))
                        return new CaptureCommitResult { Success = false, Error = stateErr };
                }

                // 若同目标存在未处理的 NeedsReview 冻结事务，阻止覆盖写入
                if (HasFrozenTransactionForPath(checkDoc, rootPath, relativePath))
                {
                    return new CaptureCommitResult
                    {
                        Success = false,
                        FrozenForReview = true,
                        FullPath = fullPath,
                        RelativePath = relativePath.Replace('\\', '/'),
                        Error = "该文件存在未解决的冻结事务，请先核对后再覆盖。"
                    };
                }

                string expectedOldSha = null;
                string expectedOldIdentity = null;
                bool targetExists = File.Exists(fullPath);

                if (replaceExistingOwned && targetExists)
                {
                    if (_verifier == null)
                        return new CaptureCommitResult { Success = false, Error = "缺少归属验证器，已拒绝覆盖现有文件。" };

                    byte[] oldBytes;
                    FileHandleIdentity oldId;
                    string reason;
                    CaptureOwnershipKind kind = _verifier.VerifyAndReadOwnedFile(
                        expectedTargetCaptureId, rootPath, deviceId, date, relativePath,
                        true, false, out oldBytes, out oldId, out reason);
                    if (kind != CaptureOwnershipKind.Owned)
                    {
                        return new CaptureCommitResult
                        {
                            Success = false,
                            FrozenForReview = kind == CaptureOwnershipKind.Tampered,
                            Error = "目标文件未通过本工具归属校验（" + (reason ?? kind.ToString()) + "），已拒绝覆盖。"
                        };
                    }
                    expectedOldSha = OwnedFileVerifier.ComputeSha256Hex(oldBytes);
                    expectedOldIdentity = oldId != null ? oldId.ToIdentityToken() : null;
                }
                else if (replaceExistingOwned && !targetExists)
                {
                    return new CaptureCommitResult { Success = false, Error = "待重截目标文件已不存在，请使用「另存新图」。" };
                }
                else if (!replaceExistingOwned && targetExists)
                {
                    return new CaptureCommitResult { Success = false, Error = "目标文件已存在，拒绝无保护覆盖。" };
                }

                string targetDir = Path.GetDirectoryName(fullPath);
                Directory.CreateDirectory(targetDir);
                string txId = "tx-" + Guid.NewGuid().ToString("N").Substring(0, 12);
                string tmpPath = Path.Combine(targetDir, ".iw-tmp-" + txId + ".png");
                string backupPath = replaceExistingOwned
                    ? Path.Combine(targetDir, ".iw-bak-" + txId + ".png")
                    : null;
                string sha = OwnedFileVerifier.ComputeSha256Hex(pngBytes);
                string relNorm = relativePath.Replace('\\', '/');

                var entry = new CaptureTxJournalEntry
                {
                    TxId = txId,
                    OperationType = replaceExistingOwned ? CaptureTxOperationType.Recapture : CaptureTxOperationType.NewCapture,
                    CaptureId = captureId,
                    PreviousCaptureId = expectedTargetCaptureId,
                    ExpectedRevision = expectedRevision,
                    DeviceId = deviceId ?? string.Empty,
                    DateKey = date.ToString("yyyy-MM-dd"),
                    RootPath = rootPath,
                    RelativePath = relNorm,
                    TempPath = tmpPath,
                    BackupPath = backupPath,
                    IsReplace = replaceExistingOwned && targetExists,
                    ExpectedTargetSha256 = expectedOldSha,
                    ExpectedTargetFileIdentity = expectedOldIdentity,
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

                    // 2. 落盘 Prepared 事务日志
                    string upsertErr;
                    if (!_journal.TryUpsert(entry, out upsertErr))
                    {
                        TryDeleteQuietly(tmpPath);
                        return new CaptureCommitResult { Success = false, FrozenForReview = _journal.IsFrozen, Error = upsertErr };
                    }
                    InjectFault("after-prepared");

                    // 3. 落位前二次复核目标目录安全与文件未变
                    string recheckPath;
                    string recheckErr;
                    if (!OwnedFileVerifier.TryResolveSafePath(rootPath, relativePath, _inspector, out recheckPath, out recheckErr))
                    {
                        TryDeleteQuietly(tmpPath);
                        entry.Phase = CaptureTxPhase.RolledBack;
                        TryUpsertQuietly(entry);
                        return new CaptureCommitResult { Success = false, Error = recheckErr };
                    }
                    if (entry.IsReplace && _verifier != null)
                    {
                        string preReason;
                        if (_verifier.VerifyFileOwnership(expectedTargetCaptureId, rootPath, deviceId, date, relativePath, out preReason)
                            != CaptureOwnershipKind.Owned)
                        {
                            TryDeleteQuietly(tmpPath);
                            entry.Phase = CaptureTxPhase.RolledBack;
                            TryUpsertQuietly(entry);
                            return new CaptureCommitResult { Success = false, Error = "落位前二次复核失败：" + preReason };
                        }
                    }

                    // 4. 原子落位：新建无覆盖 Move；原位重截 File.Replace 保留备份
                    if (entry.IsReplace)
                        ReplaceFilePreservingBackup(tmpPath, fullPath, backupPath);
                    else
                        File.Move(tmpPath, fullPath);

                    InjectFault("after-replace");

                    // 读取落位后真实物理身份
                    FileHandleIdentity newId = null;
                    string newIdErr;
                    _inspector.TryInspectPath(fullPath, out newId, out newIdErr);
                    string newIdToken = newId != null ? newId.ToIdentityToken() : null;
                    entry.NewFileIdentity = newIdToken;

                    // 5. 记 ImageApplied
                    entry.Phase = CaptureTxPhase.ImageApplied;
                    entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                    if (!_journal.TryUpsert(entry, out upsertErr))
                    {
                        return new CaptureCommitResult
                        {
                            Success = false,
                            FrozenForReview = true,
                            FullPath = fullPath,
                            RelativePath = relNorm,
                            Error = "文件已落位但写入 ImageApplied 日志失败，已冻结待核对：" + upsertErr
                        };
                    }
                    InjectFault("after-image-applied");

                    // 6. 登记受保护归属凭证
                    if (_verifier != null)
                    {
                        string regErr;
                        if (!_verifier.RegisterOwnedFile(
                            captureId, rootPath, deviceId, date, relativePath,
                            pngBytes.Length, sha, newIdToken, out regErr))
                        {
                            entry.Phase = CaptureTxPhase.NeedsReview;
                            TryUpsertQuietly(entry);
                            return new CaptureCommitResult
                            {
                                Success = false,
                                FrozenForReview = true,
                                FullPath = fullPath,
                                RelativePath = relNorm,
                                Error = "文件已写入但归属登记失败，已冻结待核对：" + regErr
                            };
                        }
                    }
                    entry.Phase = CaptureTxPhase.OwnershipRegistered;
                    entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                    TryUpsertQuietly(entry);
                    InjectFault("after-ownership");

                    // 7. 回调更新 progress.json（同一目录锁内）
                    if (commitProgressCallback != null && !commitProgressCallback(relNorm, sha, pngBytes.Length))
                    {
                        entry.Phase = CaptureTxPhase.NeedsReview;
                        TryUpsertQuietly(entry);
                        return new CaptureCommitResult
                        {
                            Success = false,
                            FrozenForReview = true,
                            FullPath = fullPath,
                            RelativePath = relNorm,
                            Error = "进度快照落盘失败，受影响项已冻结待核对。"
                        };
                    }
                    entry.Phase = CaptureTxPhase.ProgressCommitted;
                    entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                    TryUpsertQuietly(entry);
                    InjectFault("after-progress");

                    // 8. 记 Committed 并清理临时/备份
                    entry.Phase = CaptureTxPhase.Committed;
                    entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                    if (!_journal.TryUpsert(entry, out upsertErr))
                    {
                        return new CaptureCommitResult
                        {
                            Success = false,
                            FrozenForReview = true,
                            FullPath = fullPath,
                            RelativePath = relNorm,
                            Error = "写入 Committed 终态失败，已冻结待核对：" + upsertErr
                        };
                    }
                    TryDeleteQuietly(backupPath);
                    TryDeleteQuietly(tmpPath);

                    return new CaptureCommitResult
                    {
                        Success = true,
                        FullPath = fullPath,
                        RelativePath = relNorm,
                        LengthBytes = pngBytes.Length,
                        Sha256Hex = sha,
                        FileIdentity = newIdToken
                    };
                }
                catch (Exception ex)
                {
                    if (entry.Phase == CaptureTxPhase.Prepared)
                    {
                        // 必须按磁盘真实状态判定是否已落位，严禁盲删后误报回滚
                        string diskSha;
                        bool existsNow = File.Exists(fullPath);
                        if (existsNow && TryComputeShaQuietly(fullPath, out diskSha)
                            && string.Equals(diskSha, sha, StringComparison.OrdinalIgnoreCase))
                        {
                            entry.Phase = CaptureTxPhase.NeedsReview;
                        }
                        else
                        {
                            TryDeleteQuietly(tmpPath);
                            entry.Phase = CaptureTxPhase.RolledBack;
                        }
                        TryUpsertQuietly(entry);
                    }
                    else if (entry.Phase != CaptureTxPhase.Committed)
                    {
                        entry.Phase = CaptureTxPhase.NeedsReview;
                        TryUpsertQuietly(entry);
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

        /// <summary>启动/同步/打包前故障恢复：使用句柄身份和 SHA-256 精确判定并冻结异常项。</summary>
        public List<CaptureTxJournalEntry> RecoverPendingTransactions(string rootPath, out List<string> warnings)
        {
            warnings = new List<string>();
            CaptureDirectoryLock dirLock;
            string lockErr;
            if (!CaptureDirectoryLock.TryAcquire(rootPath, LockTimeout, out dirLock, out lockErr))
            {
                warnings.Add(lockErr);
                return new List<CaptureTxJournalEntry>();
            }
            using (dirLock)
            {
                bool corrupted;
                return _recovery.RecoverLocked(out warnings, out corrupted);
            }
        }

        /// <summary>兼容旧签名：以日志所在目录为锁作用域执行恢复。</summary>
        public List<CaptureTxJournalEntry> RecoverPendingTransactions(out List<string> warnings)
        {
            return RecoverPendingTransactions(Path.GetDirectoryName(_journal.JournalPath), out warnings);
        }

        /// <summary>事务化撤回：同锁 + 日志 + 归属校验 + 移入同卷受保护撤回备份区 + 备份摘要核验 + 进度回调。</summary>
        public bool TryWithdrawOwnedFile(
            CaptureRecord record,
            string rootPath,
            DateTime date,
            out string backupRelativePath,
            out string error)
        {
            return TryWithdrawOwnedFile(record, rootPath, date, null, null, out backupRelativePath, out error);
        }

        public bool TryWithdrawOwnedFile(
            CaptureRecord record,
            string rootPath,
            DateTime date,
            Func<string> validateStateUnderLock,
            Func<string, bool> commitProgressCallback,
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
            if (_verifier == null)
            {
                error = "缺少归属验证器，已拒绝移出文件。";
                return false;
            }

            string fullPath;
            if (!OwnedFileVerifier.TryResolveSafePath(rootPath, record.RelativePath, _inspector, out fullPath, out error))
                return false;

            string fileName = Path.GetFileName(fullPath);
            string relBackup = WithdrawnFolderName + "/" + date.ToString("yyyy-MM-dd") + "/"
                + record.CaptureId + "-" + fileName;
            string backupFull;
            if (!OwnedFileVerifier.TryResolveSafePath(rootPath, relBackup, _inspector, out backupFull, out error))
                return false;

            CaptureDirectoryLock dirLock;
            string lockErr;
            if (!CaptureDirectoryLock.TryAcquire(rootPath, LockTimeout, out dirLock, out lockErr))
            {
                error = lockErr;
                return false;
            }
            using (dirLock)
            {
                if (dirLock.WasAbandoned)
                {
                    List<string> recWarnings;
                    bool corrupted;
                    _recovery.RecoverLocked(out recWarnings, out corrupted);
                    if (corrupted)
                    {
                        error = _journal.FrozenReason;
                        return false;
                    }
                }

                CaptureTxJournalDoc doc;
                if (!_journal.TryLoad(out doc, out error))
                    return false;

                if (validateStateUnderLock != null)
                {
                    string stateErr = validateStateUnderLock();
                    if (!string.IsNullOrEmpty(stateErr))
                    {
                        error = stateErr;
                        return false;
                    }
                }

                byte[] origBytes;
                FileHandleIdentity origId;
                string verifyReason;
                CaptureOwnershipKind kind = _verifier.VerifyAndReadOwnedFile(
                    record.CaptureId, rootPath, record.DeviceId, date, record.RelativePath,
                    true, false, out origBytes, out origId, out verifyReason);
                if (kind != CaptureOwnershipKind.Owned)
                {
                    error = "未通过归属验证（" + (verifyReason ?? kind.ToString()) + "），拒绝移入撤回区。";
                    return false;
                }
                string origSha = OwnedFileVerifier.ComputeSha256Hex(origBytes);
                if (File.Exists(backupFull))
                {
                    error = "撤回备份目标已存在同名文件，已拒绝覆盖。";
                    return false;
                }

                var entry = new CaptureTxJournalEntry
                {
                    TxId = "wd-" + Guid.NewGuid().ToString("N").Substring(0, 12),
                    OperationType = CaptureTxOperationType.Withdraw,
                    CaptureId = record.CaptureId,
                    ExpectedRevision = record.Revision,
                    DeviceId = record.DeviceId ?? string.Empty,
                    DateKey = date.ToString("yyyy-MM-dd"),
                    RootPath = rootPath,
                    RelativePath = record.RelativePath.Replace('\\', '/'),
                    WithdrawnBackupRelativePath = relBackup,
                    ExpectedTargetSha256 = origSha,
                    Sha256Hex = origSha,
                    LengthBytes = origBytes.LongLength,
                    Phase = CaptureTxPhase.Prepared,
                    UpdatedUtc = _clock.Now.ToUniversalTime()
                };

                if (!_journal.TryUpsert(entry, out error))
                    return false;

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(backupFull));
                    File.Move(fullPath, backupFull);
                    InjectFault("after-move");

                    // 核验撤回备份 SHA-256 与原图一致
                    string bakSha;
                    if (!TryComputeShaQuietly(backupFull, out bakSha)
                        || !string.Equals(bakSha, origSha, StringComparison.OrdinalIgnoreCase))
                    {
                        entry.Phase = CaptureTxPhase.NeedsReview;
                        TryUpsertQuietly(entry);
                        error = "撤回备份摘要校验失败，已冻结待人工核对。";
                        return false;
                    }

                    entry.Phase = CaptureTxPhase.ImageApplied;
                    entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                    TryUpsertQuietly(entry);

                    if (commitProgressCallback != null && !commitProgressCallback(relBackup))
                    {
                        // 回滚移回原位
                        try
                        {
                            if (!File.Exists(fullPath) && File.Exists(backupFull))
                                File.Move(backupFull, fullPath);
                            entry.Phase = CaptureTxPhase.RolledBack;
                        }
                        catch
                        {
                            entry.Phase = CaptureTxPhase.NeedsReview;
                        }
                        TryUpsertQuietly(entry);
                        error = "撤回进度落盘失败，未完成撤回。";
                        return false;
                    }

                    entry.Phase = CaptureTxPhase.Committed;
                    entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                    string commitErr;
                    if (!_journal.TryUpsert(entry, out commitErr))
                    {
                        error = "撤回事务日志提交失败：" + commitErr;
                        return false;
                    }

                    backupRelativePath = relBackup;
                    return true;
                }
                catch (Exception ex)
                {
                    entry.Phase = CaptureTxPhase.NeedsReview;
                    TryUpsertQuietly(entry);
                    error = "移入撤回备份区失败：" + ex.Message;
                    return false;
                }
            }
        }

        /// <summary>事务化原位恢复：校验备份 SHA-256 + 句柄身份 + 不覆盖目标 + 重登记归属 + 进度回调。</summary>
        public bool TryRestoreWithdrawnFile(
            CaptureRecord record,
            string rootPath,
            DateTime date,
            out string error)
        {
            return TryRestoreWithdrawnFile(record, rootPath, date, null, null, out error);
        }

        public bool TryRestoreWithdrawnFile(
            CaptureRecord record,
            string rootPath,
            DateTime date,
            Func<string> validateStateUnderLock,
            Func<string, string, long, bool> commitProgressCallback,
            out string error)
        {
            error = null;
            if (record == null || string.IsNullOrWhiteSpace(record.WithdrawnBackupRelativePath))
            {
                error = "没有可恢复的撤回备份。";
                return false;
            }
            if (_verifier == null)
            {
                error = "缺少归属验证器，已拒绝恢复。";
                return false;
            }

            string backupFull;
            string origFull;
            if (!OwnedFileVerifier.TryResolveSafePath(rootPath, record.WithdrawnBackupRelativePath, _inspector, out backupFull, out error))
                return false;
            if (!OwnedFileVerifier.TryResolveSafePath(rootPath, record.RelativePath, _inspector, out origFull, out error))
                return false;

            CaptureDirectoryLock dirLock;
            string lockErr;
            if (!CaptureDirectoryLock.TryAcquire(rootPath, LockTimeout, out dirLock, out lockErr))
            {
                error = lockErr;
                return false;
            }
            using (dirLock)
            {
                if (dirLock.WasAbandoned)
                {
                    List<string> recWarnings;
                    bool corrupted;
                    _recovery.RecoverLocked(out recWarnings, out corrupted);
                    if (corrupted)
                    {
                        error = _journal.FrozenReason;
                        return false;
                    }
                }

                CaptureTxJournalDoc doc;
                if (!_journal.TryLoad(out doc, out error))
                    return false;

                if (validateStateUnderLock != null)
                {
                    string stateErr = validateStateUnderLock();
                    if (!string.IsNullOrEmpty(stateErr))
                    {
                        error = stateErr;
                        return false;
                    }
                }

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

                // 严格核验备份句柄与 SHA-256
                string bakSha;
                long bakLen;
                try
                {
                    FileHandleIdentity bakId;
                    if (!_inspector.TryInspectPath(backupFull, out bakId, out error))
                        return false;
                    if (!PlatformFileIdentityInspector.IsPathWithinRoot(rootPath, bakId.FinalPath))
                    {
                        error = "撤回备份解析路径越界，已拒绝恢复。";
                        return false;
                    }
                    using (var fs = new FileStream(backupFull, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        FileHandleIdentity streamId;
                        if (!_inspector.TryInspectOpenStream(fs, backupFull, out streamId, out error))
                            return false;
                        bakLen = fs.Length;
                        bakSha = OwnedFileVerifier.ComputeSha256Hex(fs);
                    }
                }
                catch (Exception ex)
                {
                    error = "读取撤回备份失败：" + ex.Message;
                    return false;
                }

                if (string.IsNullOrWhiteSpace(record.Sha256Hex)
                    || !string.Equals(bakSha, record.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                {
                    error = "撤回备份 SHA-256 校验失败（疑似被改动），已拒绝恢复。";
                    return false;
                }

                var entry = new CaptureTxJournalEntry
                {
                    TxId = "rs-" + Guid.NewGuid().ToString("N").Substring(0, 12),
                    OperationType = CaptureTxOperationType.Restore,
                    CaptureId = record.CaptureId,
                    ExpectedRevision = record.Revision,
                    DeviceId = record.DeviceId ?? string.Empty,
                    DateKey = date.ToString("yyyy-MM-dd"),
                    RootPath = rootPath,
                    RelativePath = record.RelativePath.Replace('\\', '/'),
                    WithdrawnBackupRelativePath = record.WithdrawnBackupRelativePath,
                    ExpectedTargetSha256 = bakSha,
                    Sha256Hex = bakSha,
                    LengthBytes = bakLen,
                    Phase = CaptureTxPhase.Prepared,
                    UpdatedUtc = _clock.Now.ToUniversalTime()
                };

                if (!_journal.TryUpsert(entry, out error))
                    return false;

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(origFull));
                    File.Move(backupFull, origFull);

                    FileHandleIdentity restoredId = null;
                    string idErr;
                    _inspector.TryInspectPath(origFull, out restoredId, out idErr);
                    string restoredToken = restoredId != null ? restoredId.ToIdentityToken() : null;

                    entry.Phase = CaptureTxPhase.ImageApplied;
                    entry.NewFileIdentity = restoredToken;
                    TryUpsertQuietly(entry);

                    string regErr;
                    if (!_verifier.RegisterOwnedFile(
                        record.CaptureId, rootPath, record.DeviceId, date, record.RelativePath,
                        bakLen, bakSha, restoredToken, out regErr))
                    {
                        entry.Phase = CaptureTxPhase.NeedsReview;
                        TryUpsertQuietly(entry);
                        error = "文件已移回但归属重新登记失败，已冻结待核对：" + regErr;
                        return false;
                    }

                    if (commitProgressCallback != null && !commitProgressCallback(entry.RelativePath, bakSha, bakLen))
                    {
                        entry.Phase = CaptureTxPhase.NeedsReview;
                        TryUpsertQuietly(entry);
                        error = "原位恢复进度落盘失败，已冻结待核对。";
                        return false;
                    }

                    entry.Phase = CaptureTxPhase.Committed;
                    entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                    string commitErr;
                    if (!_journal.TryUpsert(entry, out commitErr))
                    {
                        error = "原位恢复事务提交失败：" + commitErr;
                        return false;
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    entry.Phase = CaptureTxPhase.NeedsReview;
                    TryUpsertQuietly(entry);
                    error = "原位恢复失败：" + ex.Message;
                    return false;
                }
            }
        }

        private static bool HasFrozenTransactionForPath(CaptureTxJournalDoc doc, string rootPath, string relPath)
        {
            if (doc == null || doc.Entries == null) return false;
            string normRoot = CaptureDirectoryLock.NormalizeScopeKey(rootPath);
            string normRel = (relPath ?? string.Empty).Replace('\\', '/').TrimStart('/');
            StringComparison cmp = Environment.OSVersion.Platform == PlatformID.Win32NT
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            for (int i = 0; i < doc.Entries.Count; i++)
            {
                CaptureTxJournalEntry e = doc.Entries[i];
                if (e.Phase == CaptureTxPhase.NeedsReview
                    && string.Equals(CaptureDirectoryLock.NormalizeScopeKey(e.RootPath), normRoot, StringComparison.Ordinal)
                    && string.Equals((e.RelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/'), normRel, cmp))
                {
                    return true;
                }
            }
            return false;
        }

        private static void ReplaceFilePreservingBackup(string sourceTmp, string dest, string backup)
        {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                File.Replace(sourceTmp, dest, backup, true);
                return;
            }
            if (File.Exists(dest) && !string.IsNullOrEmpty(backup))
            {
                TryDeleteQuietly(backup);
                File.Copy(dest, backup, false);
            }
            // POSIX rename(2) 原子覆盖，Mono File.Move 目标存在时先备份再替换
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

        private void TryUpsertQuietly(CaptureTxJournalEntry entry)
        {
            string ignored;
            try { _journal.TryUpsert(entry, out ignored); } catch { }
        }

        private bool TryComputeShaQuietly(string path, out string shaHex)
        {
            shaHex = null;
            try
            {
                FileHandleIdentity id;
                string err;
                if (!_inspector.TryInspectPath(path, out id, out err))
                    return false;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    shaHex = OwnedFileVerifier.ComputeSha256Hex(fs);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool DefaultVerifyPngFile(string path)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                return OwnedFileVerifier.IsValidPngBytes(bytes);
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
