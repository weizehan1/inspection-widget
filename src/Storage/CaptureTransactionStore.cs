using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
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

        /// <summary>可选：共享 progress.json 所在目录；设置后所有事务锁一并锁定该目录（固定字典序），确保多根共用 progress.json 互斥。</summary>
        public string SharedProgressLockDirectory { get; set; }

        /// <summary>测试故障注入点：阶段名为 after-temp / after-prepared / after-replace / after-image-applied / after-ownership / after-progress / after-move。</summary>
        public Action<string> FaultInjector { get; set; }

        /// <summary>旧账本迁移故障注入点：after-journal-read / before-target-save / after-target-save-before-source-cleanup / before-recovery / before-ledger-migrate / before-clear-block。</summary>
        public Action<string> MigrationFaultInjector { get; set; }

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
            return CommitImageBytes(
                captureId,
                expectedTargetCaptureId,
                expectedRevision,
                deviceId,
                date,
                rootPath,
                relativePath,
                pngBytes,
                replaceExistingOwned,
                validateStateUnderLock,
                null,
                commitProgressCallback == null
                    ? (Func<string, string, long, string, bool>)null
                    : delegate(string rel, string sha, long len, string idToken)
                    {
                        return commitProgressCallback(rel, sha, len);
                    });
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
            Func<string, long, string, string> preflightProgressCheck,
            Func<string, string, long, string, bool> commitProgressWithIdentityCallback)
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
            CaptureTxJournalDoc checkDoc;
            string enterErr;
            bool enterFrozen;
            if (!TryEnterLockedTransaction(rootPath, out dirLock, out checkDoc, out enterErr, out enterFrozen))
                return new CaptureCommitResult { Success = false, FrozenForReview = enterFrozen, Error = enterErr };

            using (dirLock)
            {
                // 锁内校验调用方请求（防过期请求重放 / 双活动记录）
                if (validateStateUnderLock != null)
                {
                    string stateErr = validateStateUnderLock();
                    if (!string.IsNullOrEmpty(stateErr))
                        return new CaptureCommitResult { Success = false, Error = stateErr };
                }

                // 若存在未完成的旧账本迁移阻断，阻止覆盖写入
                if (checkDoc.LegacyMigrationBlocked)
                {
                    return new CaptureCommitResult
                    {
                        Success = false,
                        FrozenForReview = true,
                        FullPath = fullPath,
                        RelativePath = relativePath.Replace('\\', '/'),
                        Error = FormatLegacyMigrationBlockError(checkDoc)
                    };
                }

                // 若同目标存在未处理的 NeedsReview 冻结事务或持久化冻结记录，阻止覆盖写入
                if (CaptureTransactionJournal.IsFrozenFor(checkDoc, rootPath, relativePath, expectedTargetCaptureId)
                    || CaptureTransactionJournal.IsFrozenFor(checkDoc, rootPath, relativePath, captureId))
                {
                    return new CaptureCommitResult
                    {
                        Success = false,
                        FrozenForReview = true,
                        FullPath = fullPath,
                        RelativePath = relativePath.Replace('\\', '/'),
                        Error = "该文件存在未解决的冻结事务，请先人工核对并显式解冻后再操作。"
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
                        true, true, out oldBytes, out oldId, out reason);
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

                // 落位前预检进度 JSON 序列化大小（≤ 1 MiB），绝不等图落位后才报超限
                if (preflightProgressCheck != null)
                {
                    string preflightErr = preflightProgressCheck(relNorm, pngBytes.LongLength, sha);
                    if (!string.IsNullOrEmpty(preflightErr))
                        return new CaptureCommitResult { Success = false, Error = preflightErr };
                }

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
                        entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                        string rbErr;
                        if (!_journal.TryUpsert(entry, out rbErr))
                            return new CaptureCommitResult { Success = false, FrozenForReview = true, Error = rbErr };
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
                            entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                            string rbErr;
                            if (!_journal.TryUpsert(entry, out rbErr))
                                return new CaptureCommitResult { Success = false, FrozenForReview = true, Error = rbErr };
                            return new CaptureCommitResult { Success = false, Error = "落位前二次复核失败：" + preReason };
                        }
                    }

                    // 4. 原子落位：新建无覆盖 Move；原位重截 File.Replace 保留备份
                    if (entry.IsReplace)
                        ReplaceFilePreservingBackup(tmpPath, fullPath, backupPath);
                    else
                        File.Move(tmpPath, fullPath);

                    InjectFault("after-replace");

                    // P0-06：严格读取落位后真实物理身份，失败一律 fail-closed 冻结！
                    FileHandleIdentity newId;
                    string newIdErr;
                    if (!_inspector.TryInspectPath(fullPath, out newId, out newIdErr) || newId == null)
                    {
                        entry.Phase = CaptureTxPhase.NeedsReview;
                        entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                        TryFreezeEntry(entry, "文件已落位但读取物理文件身份失败：" + (newIdErr ?? "返回空身份"));
                        return new CaptureCommitResult
                        {
                            Success = false,
                            FrozenForReview = true,
                            FullPath = fullPath,
                            RelativePath = relNorm,
                            Error = "文件已落位但无法读取物理文件身份（已冻结待核对）：" + (newIdErr ?? "未知错误")
                        };
                    }
                    string newIdToken = newId.ToIdentityToken();
                    if (string.IsNullOrEmpty(newIdToken))
                    {
                        entry.Phase = CaptureTxPhase.NeedsReview;
                        entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                        TryFreezeEntry(entry, "文件物理身份标识为空");
                        return new CaptureCommitResult
                        {
                            Success = false,
                            FrozenForReview = true,
                            FullPath = fullPath,
                            RelativePath = relNorm,
                            Error = "文件物理身份标识为空，已冻结待核对。"
                        };
                    }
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
                            entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                            TryFreezeEntry(entry, "归属登记失败：" + regErr);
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
                    if (!_journal.TryUpsert(entry, out upsertErr))
                    {
                        TryFreezeEntry(entry, "写入 OwnershipRegistered 日志失败：" + upsertErr);
                        return new CaptureCommitResult
                        {
                            Success = false,
                            FrozenForReview = true,
                            FullPath = fullPath,
                            RelativePath = relNorm,
                            Error = "写入 OwnershipRegistered 日志失败，已冻结待核对：" + upsertErr
                        };
                    }
                    InjectFault("after-ownership");

                    // 7. 回调更新 progress.json（同一目录锁内，携带真实 FileIdentity）
                    if (commitProgressWithIdentityCallback != null
                        && !commitProgressWithIdentityCallback(relNorm, sha, pngBytes.Length, newIdToken))
                    {
                        entry.Phase = CaptureTxPhase.NeedsReview;
                        entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                        TryFreezeEntry(entry, "进度快照落盘失败");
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
                    if (!_journal.TryUpsert(entry, out upsertErr))
                    {
                        TryFreezeEntry(entry, "写入 ProgressCommitted 日志失败：" + upsertErr);
                        return new CaptureCommitResult
                        {
                            Success = false,
                            FrozenForReview = true,
                            FullPath = fullPath,
                            RelativePath = relNorm,
                            Error = "写入 ProgressCommitted 日志失败，已冻结待核对：" + upsertErr
                        };
                    }
                    InjectFault("after-progress");

                    // 8. 记 Committed 并清理临时/备份
                    entry.Phase = CaptureTxPhase.Committed;
                    entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                    if (!_journal.TryUpsert(entry, out upsertErr))
                    {
                        TryFreezeEntry(entry, "写入 Committed 终态失败：" + upsertErr);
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
                        string diskSha;
                        bool existsNow = File.Exists(fullPath);
                        if (existsNow && TryComputeShaQuietly(fullPath, out diskSha)
                            && string.Equals(diskSha, sha, StringComparison.OrdinalIgnoreCase))
                        {
                            entry.Phase = CaptureTxPhase.NeedsReview;
                            entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                            TryFreezeEntry(entry, "提交中断且新图已落盘：" + ex.Message);
                        }
                        else
                        {
                            TryDeleteQuietly(tmpPath);
                            entry.Phase = CaptureTxPhase.RolledBack;
                            entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                            string rbErr;
                            if (!_journal.TryUpsert(entry, out rbErr))
                            {
                                entry.Phase = CaptureTxPhase.NeedsReview;
                                TryFreezeEntry(entry, "回滚日志写入失败：" + rbErr);
                            }
                        }
                    }
                    else if (entry.Phase != CaptureTxPhase.Committed)
                    {
                        entry.Phase = CaptureTxPhase.NeedsReview;
                        entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                        TryFreezeEntry(entry, "提交中断：" + ex.Message);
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
            string metaDir = Path.GetDirectoryName(_journal.JournalPath);
            if (!CaptureDirectoryLock.TryAcquireAll(new[] { rootPath, metaDir, SharedProgressLockDirectory }, LockTimeout, out dirLock, out lockErr))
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

        /// <summary>查询当前目标根是否存在持久化的旧账本迁移阻断标记（fail-closed）。</summary>
        public bool IsLegacyMigrationBlocked(out string reason)
        {
            reason = null;
            CaptureTxJournalDoc doc;
            string loadErr;
            if (!_journal.TryLoad(out doc, out loadErr))
            {
                reason = string.IsNullOrEmpty(loadErr) ? "事务日志不可读或已冻结" : loadErr;
                return true;
            }
            if (doc.LegacyMigrationBlocked)
            {
                reason = FormatLegacyMigrationBlockError(doc);
                return true;
            }
            return false;
        }

        /// <summary>查询当前是否存在针对指定路径或 CaptureId 的持久化冻结记录（供打包/界面校验）。</summary>
        public bool IsFrozenFor(string rootPath, string relativePath, string captureId, out string error)
        {
            error = null;
            CaptureTxJournalDoc doc;
            if (!_journal.TryLoad(out doc, out error))
                return true;
            if (doc.LegacyMigrationBlocked)
            {
                error = FormatLegacyMigrationBlockError(doc);
                return true;
            }
            return CaptureTransactionJournal.IsFrozenFor(doc, rootPath, relativePath, captureId);
        }

        /// <summary>双重保险：同时校验旧账本迁移阻断、持久化冻结清单与任何未终结事务（Prepared/ImageApplied/OwnershipRegistered/ProgressCommitted/NeedsReview）。</summary>
        public bool HasPendingOrFrozenFor(string rootPath, string relativePath, string captureId, out string reason)
        {
            reason = null;
            CaptureTxJournalDoc doc;
            string loadErr;
            if (!_journal.TryLoad(out doc, out loadErr))
            {
                reason = string.IsNullOrEmpty(loadErr) ? "事务日志不可读或已冻结" : loadErr;
                return true;
            }
            if (doc.LegacyMigrationBlocked)
            {
                reason = FormatLegacyMigrationBlockError(doc);
                return true;
            }
            if (CaptureTransactionJournal.IsFrozenFor(doc, rootPath, relativePath, captureId))
            {
                reason = "冻结待人工核对";
                return true;
            }
            string phaseName;
            if (CaptureTransactionJournal.HasUnfinishedTransactionFor(doc, rootPath, relativePath, captureId, out phaseName))
            {
                reason = "存在未终结事务（阶段 " + phaseName + "）";
                return true;
            }
            return false;
        }

        /// <summary>
        /// 严格顺序的旧账本（roots/default）迁移与恢复入口（P0）：
        /// 1) 锁内先完整读取并校验 roots/default 事务日志，并把匹配目标根的条目原子迁入目标日志（迁移期间持久化 legacyMigrationBlocked）；
        /// 2) 立即在目标根执行崩溃恢复（RecoverLocked），固化冻结项；
        /// 3) 仅在旧日志读取/迁移/清理及目标根恢复全部成功后，才迁移经核验的归属凭证；
        /// 4) 任意环节失败/独占占用/损坏/中断均严禁迁移凭证，并在目标根持久保留 legacyMigrationBlocked 阻断导出；
        /// 5) 故障解除后再次调用可幂等完成迁移、恢复冻结、迁移凭证并清除阻断标记。
        /// </summary>
        public List<string> MigrateLegacyDefaultArtifacts(
            string defaultDir,
            string targetRootPath,
            OwnedFileVerifier targetVerifier,
            InspectionWidget.Credentials.ICredentialProtector protector)
        {
            return MigrateLegacyDefaultArtifacts(defaultDir, targetRootPath, targetVerifier, protector, MigrationFaultInjector);
        }

        public List<string> MigrateLegacyDefaultArtifacts(
            string defaultDir,
            string targetRootPath,
            OwnedFileVerifier targetVerifier,
            InspectionWidget.Credentials.ICredentialProtector protector,
            Action<string> migrationFaultInjector)
        {
            var warnings = new List<string>();
            if (string.IsNullOrWhiteSpace(targetRootPath))
                return warnings;

            string targetMetaDir = Path.GetDirectoryName(_journal.JournalPath);
            bool hasDefaultDir = !string.IsNullOrWhiteSpace(defaultDir) && Directory.Exists(defaultDir);
            if (hasDefaultDir && string.Equals(
                CaptureDirectoryLock.NormalizeScopeKey(defaultDir),
                CaptureDirectoryLock.NormalizeScopeKey(targetMetaDir),
                StringComparison.Ordinal))
            {
                return warnings;
            }

            // 无历史默认目录时，仅当目标日志存在未决迁移阻断时才进入收尾/阻断校验
            if (!hasDefaultDir)
            {
                string checkErr;
                CaptureTxJournalDoc checkDoc;
                if (!_journal.TryLoad(out checkDoc, out checkErr))
                {
                    warnings.Add(checkErr ?? "事务日志不可读或已冻结。");
                    return warnings;
                }
                if (!checkDoc.LegacyMigrationBlocked)
                    return warnings;
            }

            var lockPaths = hasDefaultDir
                ? new[] { defaultDir, targetRootPath, targetMetaDir, SharedProgressLockDirectory }
                : new[] { targetRootPath, targetMetaDir, SharedProgressLockDirectory };

            CaptureDirectoryLock dirLock;
            string lockErr;
            if (!CaptureDirectoryLock.TryAcquireAll(lockPaths, LockTimeout, out dirLock, out lockErr))
            {
                _journal.Freeze("无法获取旧账本迁移锁（已冻结防误导出）：" + lockErr);
                warnings.Add("历史默认账本迁移提示：" + lockErr);
                return warnings;
            }

            using (dirLock)
            {
                CaptureTxJournalDoc dstDoc = null;
                string dstLoadErr;
                if (!_journal.TryLoad(out dstDoc, out dstLoadErr))
                {
                    warnings.Add("历史默认账本迁移提示：" + (dstLoadErr ?? "目标事务日志损坏或已冻结。"));
                    return warnings;
                }

                string defaultJournal = hasDefaultDir ? Path.Combine(defaultDir, "capture-tx.journal.json") : null;
                string defaultLedger = hasDefaultDir ? Path.Combine(defaultDir, "ownership.ledger.dat") : null;
                bool hasDefaultJournal = !string.IsNullOrEmpty(defaultJournal) && File.Exists(defaultJournal);
                bool hasDefaultLedger = !string.IsNullOrEmpty(defaultLedger) && File.Exists(defaultLedger);
                bool journalSavedToTarget = !hasDefaultJournal;
                bool hadWork = dstDoc.LegacyMigrationBlocked || hasDefaultJournal || hasDefaultLedger;
                if (!hadWork)
                    return warnings;

                try
                {
                    // 步骤 1：必须先在锁内完整读取并校验旧事务日志，成功前严禁触碰归属凭证！
                    if (hasDefaultJournal)
                    {
                        var sourceJournal = new CaptureTransactionJournal(defaultJournal, new AtomicConfigWriter(), _inspector);
                        CaptureTxJournalDoc srcDoc;
                        string srcErr;
                        if (!sourceJournal.TryLoad(out srcDoc, out srcErr))
                        {
                            string blockMsg = "旧账本事务日志读取或校验失败：" + (srcErr ?? "未知错误");
                            TryPersistLegacyMigrationBlockLocked(dstDoc, true, blockMsg);
                            warnings.Add("历史默认事务日志迁移提示：" + blockMsg);
                            return warnings;
                        }
                        if (migrationFaultInjector != null)
                            migrationFaultInjector("after-journal-read");

                        string normRoot = CaptureDirectoryLock.NormalizeScopeKey(targetRootPath);
                        var moveEntries = new List<CaptureTxJournalEntry>();
                        var moveFrozen = new List<CaptureFrozenItem>();
                        var moveWithdrawn = new List<CaptureWithdrawnItem>();
                        CollectScopedItems(srcDoc, normRoot, moveEntries, moveFrozen, moveWithdrawn);

                        int totalMove = moveEntries.Count + moveFrozen.Count + moveWithdrawn.Count;
                        if (totalMove > 0)
                        {
                            MergeScopedItemsInto(dstDoc, moveEntries, moveFrozen, moveWithdrawn);
                            dstDoc.LegacyMigrationBlocked = true;
                            dstDoc.LegacyMigrationSourceUnreadable = false;
                            dstDoc.LegacyMigrationBlockedReason = "旧账本迁移进行中，等待恢复与归属凭证迁移完成。";
                            if (migrationFaultInjector != null)
                                migrationFaultInjector("before-target-save");

                            string saveErr;
                            if (!_journal.TrySave(dstDoc, out saveErr))
                            {
                                string blockMsg = "写入目标事务日志失败：" + (saveErr ?? "未知错误");
                                TryPersistLegacyMigrationBlockLocked(dstDoc, true, blockMsg);
                                warnings.Add("历史默认事务日志迁移提示：" + blockMsg);
                                return warnings;
                            }
                            journalSavedToTarget = true;

                            if (migrationFaultInjector != null)
                                migrationFaultInjector("after-target-save-before-source-cleanup");

                            string cleanErr;
                            if (!RemoveScopedItemsFromSource(sourceJournal, defaultJournal, srcDoc, normRoot, out cleanErr))
                            {
                                string blockMsg = "清理已迁移的旧事务日志失败：" + (cleanErr ?? "未知错误");
                                TryPersistLegacyMigrationBlockLocked(dstDoc, false, blockMsg);
                                warnings.Add("历史默认事务日志迁移提示：" + blockMsg);
                                return warnings;
                            }
                        }
                        else
                        {
                            // 旧日志可读且不含当前根条目；若此前曾因旧日志不可读而阻断，现在确认安全
                            journalSavedToTarget = true;
                            dstDoc.LegacyMigrationSourceUnreadable = false;
                            int remaining = CountAllItems(srcDoc);
                            if (remaining == 0)
                                TryDeleteQuietly(defaultJournal);
                        }
                    }

                    // 若此前旧事务日志不可读，且现在源日志已消失（从未成功读取迁入），保持 fail-closed 阻断！
                    if (dstDoc.LegacyMigrationSourceUnreadable)
                    {
                        string blockMsg = string.IsNullOrEmpty(dstDoc.LegacyMigrationBlockedReason)
                            ? "此前旧账本事务日志不可读且尚未完成迁入，保持阻断导出。"
                            : dstDoc.LegacyMigrationBlockedReason;
                        TryPersistLegacyMigrationBlockLocked(dstDoc, true, blockMsg);
                        warnings.Add("历史默认事务日志迁移提示：" + blockMsg);
                        return warnings;
                    }

                    // 步骤 2：在目标根完成事务恢复（固化冻结项），失败则严禁迁入凭证！
                    if (migrationFaultInjector != null)
                        migrationFaultInjector("before-recovery");

                    List<string> recWarnings;
                    bool corrupted;
                    _recovery.RecoverLocked(out recWarnings, out corrupted);
                    if (recWarnings != null && recWarnings.Count > 0)
                        warnings.AddRange(recWarnings);
                    if (corrupted)
                    {
                        string blockMsg = "目标事务日志恢复失败或已损坏，已阻止迁移归属凭证。";
                        TryPersistLegacyMigrationBlockLocked(null, false, blockMsg);
                        warnings.Add(blockMsg);
                        return warnings;
                    }

                    // 步骤 3：仅在旧日志迁移与目标根恢复全部成功后，才允许迁入经核验的归属凭证！
                    if (hasDefaultLedger)
                    {
                        if (targetVerifier == null)
                        {
                            string blockMsg = "缺少目标归属验证器，无法完成旧账本凭证迁移。";
                            TryPersistLegacyMigrationBlockLocked(null, false, blockMsg);
                            warnings.Add(blockMsg);
                            return warnings;
                        }
                        if (migrationFaultInjector != null)
                            migrationFaultInjector("before-ledger-migrate");

                        var sourceVerifier = new OwnedFileVerifier(defaultLedger, protector);
                        int skipped;
                        string migErr;
                        targetVerifier.MigrateVerifiedEntriesFrom(sourceVerifier, targetRootPath, out skipped, out migErr);
                        if (!string.IsNullOrEmpty(migErr))
                        {
                            string blockMsg = "历史默认账本迁移失败：" + migErr;
                            TryPersistLegacyMigrationBlockLocked(null, false, blockMsg);
                            warnings.Add(blockMsg);
                            return warnings;
                        }
                    }

                    // 步骤 4：全部成功后才清除持久化迁移阻断标记（保留全部 FrozenItems 与 NeedsReview 项）
                    CaptureTxJournalDoc finalDoc;
                    string finalLoadErr;
                    if (!_journal.TryLoad(out finalDoc, out finalLoadErr))
                    {
                        warnings.Add("历史默认账本迁移提示：" + (finalLoadErr ?? "无法重载目标事务日志以清除阻断标记。"));
                        return warnings;
                    }
                    if (finalDoc.LegacyMigrationBlocked || finalDoc.LegacyMigrationSourceUnreadable)
                    {
                        if (migrationFaultInjector != null)
                            migrationFaultInjector("before-clear-block");
                        finalDoc.LegacyMigrationBlocked = false;
                        finalDoc.LegacyMigrationSourceUnreadable = false;
                        finalDoc.LegacyMigrationBlockedReason = null;
                        string clearErr;
                        if (!_journal.TrySave(finalDoc, out clearErr))
                        {
                            _journal.Freeze("清除旧账本迁移阻断标记失败：" + (clearErr ?? "未知错误"));
                            warnings.Add("清除旧账本迁移阻断标记失败：" + (clearErr ?? "未知错误"));
                        }
                    }
                }
                catch (Exception ex)
                {
                    string msg = "旧账本迁移中断：" + ex.Message;
                    TryPersistLegacyMigrationBlockLocked(dstDoc, !journalSavedToTarget, msg);
                    warnings.Add(msg);
                }
            }
            return warnings;
        }

        /// <summary>从历史 roots/default 孤立事务日志安全迁移严格归属当前根目录的记录（不触碰其他根）。</summary>
        public int MigrateScopedItemsFrom(string sourceJournalPath, string targetRootPath, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(sourceJournalPath) || !File.Exists(sourceJournalPath) || string.IsNullOrWhiteSpace(targetRootPath))
                return 0;
            if (string.Equals(
                CaptureDirectoryLock.NormalizeScopeKey(sourceJournalPath),
                CaptureDirectoryLock.NormalizeScopeKey(_journal.JournalPath),
                StringComparison.Ordinal))
                return 0;

            var sourceJournal = new CaptureTransactionJournal(sourceJournalPath, new AtomicConfigWriter(), _inspector);
            CaptureTxJournalDoc srcDoc;
            if (!sourceJournal.TryLoad(out srcDoc, out error))
            {
                TryPersistLegacyMigrationBlock(targetRootPath, true, "旧账本事务日志读取或校验失败：" + (error ?? "未知错误"));
                return 0;
            }

            string normRoot = CaptureDirectoryLock.NormalizeScopeKey(targetRootPath);
            var moveEntries = new List<CaptureTxJournalEntry>();
            var moveFrozen = new List<CaptureFrozenItem>();
            var moveWithdrawn = new List<CaptureWithdrawnItem>();
            CollectScopedItems(srcDoc, normRoot, moveEntries, moveFrozen, moveWithdrawn);

            int total = moveEntries.Count + moveFrozen.Count + moveWithdrawn.Count;
            if (total == 0)
                return 0;

            CaptureDirectoryLock dirLock;
            CaptureTxJournalDoc dstDoc;
            bool frozen;
            if (!TryEnterLockedTransaction(targetRootPath, out dirLock, out dstDoc, out error, out frozen))
            {
                _journal.Freeze("旧账本迁移加锁失败（已冻结防误导出）：" + error);
                return 0;
            }

            using (dirLock)
            {
                MergeScopedItemsInto(dstDoc, moveEntries, moveFrozen, moveWithdrawn);
                if (!_journal.TrySave(dstDoc, out error))
                {
                    TryPersistLegacyMigrationBlockLocked(dstDoc, true, "保存迁移后的目标事务日志失败：" + (error ?? "未知错误"));
                    return 0;
                }
            }

            string cleanErr;
            if (!RemoveScopedItemsFromSource(sourceJournal, sourceJournalPath, srcDoc, normRoot, out cleanErr))
                error = cleanErr;
            return total;
        }

        private static void CollectScopedItems(
            CaptureTxJournalDoc srcDoc,
            string normRoot,
            List<CaptureTxJournalEntry> moveEntries,
            List<CaptureFrozenItem> moveFrozen,
            List<CaptureWithdrawnItem> moveWithdrawn)
        {
            if (srcDoc.Entries != null)
            {
                for (int i = 0; i < srcDoc.Entries.Count; i++)
                {
                    CaptureTxJournalEntry e = srcDoc.Entries[i];
                    if (e != null && string.Equals(CaptureDirectoryLock.NormalizeScopeKey(e.RootPath), normRoot, StringComparison.Ordinal))
                        moveEntries.Add(e);
                }
            }
            if (srcDoc.FrozenItems != null)
            {
                for (int i = 0; i < srcDoc.FrozenItems.Count; i++)
                {
                    CaptureFrozenItem f = srcDoc.FrozenItems[i];
                    if (f != null && string.Equals(CaptureDirectoryLock.NormalizeScopeKey(f.RootPath), normRoot, StringComparison.Ordinal))
                        moveFrozen.Add(f);
                }
            }
            if (srcDoc.WithdrawnItems != null)
            {
                for (int i = 0; i < srcDoc.WithdrawnItems.Count; i++)
                {
                    CaptureWithdrawnItem w = srcDoc.WithdrawnItems[i];
                    if (w != null && string.Equals(CaptureDirectoryLock.NormalizeScopeKey(w.RootPath), normRoot, StringComparison.Ordinal))
                        moveWithdrawn.Add(w);
                }
            }
        }

        private static void MergeScopedItemsInto(
            CaptureTxJournalDoc dstDoc,
            List<CaptureTxJournalEntry> moveEntries,
            List<CaptureFrozenItem> moveFrozen,
            List<CaptureWithdrawnItem> moveWithdrawn)
        {
            if (dstDoc.Entries == null) dstDoc.Entries = new List<CaptureTxJournalEntry>();
            if (dstDoc.FrozenItems == null) dstDoc.FrozenItems = new List<CaptureFrozenItem>();
            if (dstDoc.WithdrawnItems == null) dstDoc.WithdrawnItems = new List<CaptureWithdrawnItem>();

            for (int i = 0; i < moveEntries.Count; i++)
            {
                CaptureTxJournalEntry e = moveEntries[i];
                if (!dstDoc.Entries.Exists(delegate(CaptureTxJournalEntry x) { return x != null && string.Equals(x.TxId, e.TxId, StringComparison.Ordinal); }))
                    dstDoc.Entries.Add(e);
            }
            for (int i = 0; i < moveFrozen.Count; i++)
            {
                CaptureFrozenItem f = moveFrozen[i];
                if (!dstDoc.FrozenItems.Exists(delegate(CaptureFrozenItem x)
                    {
                        return x != null
                            && string.Equals(CaptureDirectoryLock.NormalizeScopeKey(x.RootPath), CaptureDirectoryLock.NormalizeScopeKey(f.RootPath), StringComparison.Ordinal)
                            && string.Equals(x.RelativePath, f.RelativePath, StringComparison.OrdinalIgnoreCase);
                    }))
                    dstDoc.FrozenItems.Add(f);
            }
            for (int i = 0; i < moveWithdrawn.Count; i++)
            {
                CaptureWithdrawnItem w = moveWithdrawn[i];
                if (!dstDoc.WithdrawnItems.Exists(delegate(CaptureWithdrawnItem x)
                    {
                        return x != null && string.Equals(x.CaptureId, w.CaptureId, StringComparison.Ordinal);
                    }))
                    dstDoc.WithdrawnItems.Add(w);
            }
        }

        private static int CountAllItems(CaptureTxJournalDoc doc)
        {
            if (doc == null) return 0;
            return (doc.Entries != null ? doc.Entries.Count : 0)
                + (doc.FrozenItems != null ? doc.FrozenItems.Count : 0)
                + (doc.WithdrawnItems != null ? doc.WithdrawnItems.Count : 0);
        }

        private static bool RemoveScopedItemsFromSource(
            CaptureTransactionJournal sourceJournal,
            string sourceJournalPath,
            CaptureTxJournalDoc srcDoc,
            string normRoot,
            out string error)
        {
            error = null;
            if (srcDoc.Entries != null)
                srcDoc.Entries.RemoveAll(delegate(CaptureTxJournalEntry e) { return e != null && string.Equals(CaptureDirectoryLock.NormalizeScopeKey(e.RootPath), normRoot, StringComparison.Ordinal); });
            if (srcDoc.FrozenItems != null)
                srcDoc.FrozenItems.RemoveAll(delegate(CaptureFrozenItem f) { return f != null && string.Equals(CaptureDirectoryLock.NormalizeScopeKey(f.RootPath), normRoot, StringComparison.Ordinal); });
            if (srcDoc.WithdrawnItems != null)
                srcDoc.WithdrawnItems.RemoveAll(delegate(CaptureWithdrawnItem w) { return w != null && string.Equals(CaptureDirectoryLock.NormalizeScopeKey(w.RootPath), normRoot, StringComparison.Ordinal); });

            if (CountAllItems(srcDoc) == 0)
            {
                try
                {
                    if (!string.IsNullOrEmpty(sourceJournalPath) && File.Exists(sourceJournalPath))
                        File.Delete(sourceJournalPath);
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }
            return sourceJournal.TrySave(srcDoc, out error);
        }

        private static string FormatLegacyMigrationBlockError(CaptureTxJournalDoc doc)
        {
            string reason = doc != null ? doc.LegacyMigrationBlockedReason : null;
            return string.IsNullOrEmpty(reason)
                ? "旧账本迁移未完成（blocked），已阻止导出或修改。"
                : ("旧账本迁移未完成（blocked）：" + reason);
        }

        private void TryPersistLegacyMigrationBlock(string targetRootPath, bool sourceUnreadable, string reason)
        {
            CaptureDirectoryLock dirLock;
            string lockErr;
            string metaDir = Path.GetDirectoryName(_journal.JournalPath);
            if (!CaptureDirectoryLock.TryAcquireAll(new[] { targetRootPath, metaDir, SharedProgressLockDirectory }, LockTimeout, out dirLock, out lockErr))
            {
                _journal.Freeze("旧账本迁移失败且无法加锁写入阻断标记：" + reason + "；" + lockErr);
                return;
            }
            using (dirLock)
            {
                TryPersistLegacyMigrationBlockLocked(null, sourceUnreadable, reason);
            }
        }

        private void TryPersistLegacyMigrationBlockLocked(
            CaptureTxJournalDoc dstDoc,
            bool sourceUnreadable,
            string reason)
        {
            if (dstDoc == null)
            {
                string loadErr;
                if (!_journal.TryLoad(out dstDoc, out loadErr))
                {
                    _journal.Freeze("旧账本迁移失败且目标事务日志不可读：" + reason + "；" + loadErr);
                    return;
                }
            }
            if (dstDoc.Entries == null) dstDoc.Entries = new List<CaptureTxJournalEntry>();
            if (dstDoc.FrozenItems == null) dstDoc.FrozenItems = new List<CaptureFrozenItem>();
            if (dstDoc.WithdrawnItems == null) dstDoc.WithdrawnItems = new List<CaptureWithdrawnItem>();
            dstDoc.LegacyMigrationBlocked = true;
            if (sourceUnreadable)
                dstDoc.LegacyMigrationSourceUnreadable = true;
            dstDoc.LegacyMigrationBlockedReason = string.IsNullOrWhiteSpace(reason)
                ? "旧账本迁移未完成（blocked），已阻止导出。"
                : reason;
            string saveErr;
            if (!_journal.TrySave(dstDoc, out saveErr))
                _journal.Freeze("写入旧账本迁移阻断标记失败：" + (saveErr ?? "未知错误"));
        }

        /// <summary>读取当前持久化冻结清单。</summary>
        public List<CaptureFrozenItem> GetFrozenItems(out string error)
        {
            error = null;
            CaptureTxJournalDoc doc;
            if (!_journal.TryLoad(out doc, out error))
                return new List<CaptureFrozenItem>();
            return doc.FrozenItems != null ? new List<CaptureFrozenItem>(doc.FrozenItems) : new List<CaptureFrozenItem>();
        }

        /// <summary>仅限人工核对后的显式解冻入口：绝不由保存其他设备或启动重载自动触发。</summary>
        public bool TryUnfreezeItem(string rootPath, string relativePath, string captureId, out string error)
        {
            error = null;
            CaptureDirectoryLock dirLock;
            CaptureTxJournalDoc doc;
            bool frozen;
            if (!TryEnterLockedTransaction(rootPath, out dirLock, out doc, out error, out frozen))
                return false;

            using (dirLock)
            {
                string normRoot = CaptureDirectoryLock.NormalizeScopeKey(rootPath);
                string normRel = (relativePath ?? string.Empty).Replace('\\', '/').TrimStart('/');
                StringComparison cmp = Environment.OSVersion.Platform == PlatformID.Win32NT
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

                int removed = 0;
                if (doc.FrozenItems != null)
                {
                    removed += doc.FrozenItems.RemoveAll(delegate(CaptureFrozenItem f)
                    {
                        if (!string.Equals(CaptureDirectoryLock.NormalizeScopeKey(f.RootPath), normRoot, StringComparison.Ordinal))
                            return false;
                        bool matchRel = !string.IsNullOrEmpty(normRel)
                            && string.Equals((f.RelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/'), normRel, cmp);
                        bool matchId = !string.IsNullOrEmpty(captureId)
                            && (string.Equals(f.CaptureId, captureId, StringComparison.Ordinal)
                                || string.Equals(f.PreviousCaptureId, captureId, StringComparison.Ordinal));
                        return matchRel || matchId;
                    });
                }
                if (doc.Entries != null)
                {
                    for (int i = 0; i < doc.Entries.Count; i++)
                    {
                        CaptureTxJournalEntry e = doc.Entries[i];
                        if (e.Phase != CaptureTxPhase.NeedsReview) continue;
                        if (!string.Equals(CaptureDirectoryLock.NormalizeScopeKey(e.RootPath), normRoot, StringComparison.Ordinal))
                            continue;
                        bool matchRel = !string.IsNullOrEmpty(normRel)
                            && string.Equals((e.RelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/'), normRel, cmp);
                        bool matchId = !string.IsNullOrEmpty(captureId)
                            && (string.Equals(e.CaptureId, captureId, StringComparison.Ordinal)
                                || string.Equals(e.PreviousCaptureId, captureId, StringComparison.Ordinal));
                        if (matchRel || matchId)
                        {
                            e.Phase = CaptureTxPhase.RolledBack;
                            e.UpdatedUtc = _clock.Now.ToUniversalTime();
                            removed++;
                        }
                    }
                }
                if (removed == 0)
                {
                    error = "未找到匹配的冻结记录。";
                    return false;
                }
                return _journal.TrySave(doc, out error);
            }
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
            CaptureTxJournalDoc doc;
            bool frozen;
            if (!TryEnterLockedTransaction(rootPath, out dirLock, out doc, out error, out frozen))
                return false;

            using (dirLock)
            {
                if (doc.LegacyMigrationBlocked)
                {
                    error = FormatLegacyMigrationBlockError(doc);
                    return false;
                }
                if (CaptureTransactionJournal.IsFrozenFor(doc, rootPath, record.RelativePath, record.CaptureId))
                {
                    error = "该文件存在未解决的冻结事务，已拒绝撤回，请先人工核对。";
                    return false;
                }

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
                    true, true, out origBytes, out origId, out verifyReason);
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
                    string withdrawnRootDir = Path.Combine(Path.GetFullPath(rootPath), WithdrawnFolderName);
                    string backupDir = Path.GetDirectoryName(backupFull);
                    Directory.CreateDirectory(withdrawnRootDir);
                    string aclErr;
                    if (!TryApplyCurrentUserOnlyAcl(withdrawnRootDir, out aclErr))
                    {
                        entry.Phase = CaptureTxPhase.RolledBack;
                        entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                        string rbErr;
                        if (!_journal.TryUpsert(entry, out rbErr))
                        {
                            TryFreezeEntry(entry, "撤回 ACL 失败且回滚日志写入失败：" + rbErr);
                            error = "无法为撤回备份区设置访问控制，且回滚日志失败：" + rbErr;
                            return false;
                        }
                        error = "无法为撤回备份区设置当前用户专属访问控制：" + aclErr;
                        return false;
                    }
                    Directory.CreateDirectory(backupDir);
                    File.Move(fullPath, backupFull);
                    InjectFault("after-move");

                    // 核验撤回备份 SHA-256 与原图一致
                    string bakSha;
                    if (!TryComputeShaQuietly(backupFull, out bakSha)
                        || !string.Equals(bakSha, origSha, StringComparison.OrdinalIgnoreCase))
                    {
                        entry.Phase = CaptureTxPhase.NeedsReview;
                        entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                        TryFreezeEntry(entry, "撤回备份摘要校验失败");
                        error = "撤回备份摘要校验失败，已冻结待人工核对。";
                        return false;
                    }

                    entry.Phase = CaptureTxPhase.ImageApplied;
                    entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                    string appliedErr;
                    if (!_journal.TryUpsert(entry, out appliedErr))
                    {
                        TryFreezeEntry(entry, "撤回 ImageApplied 日志写入失败：" + appliedErr);
                        error = "撤回日志写入失败，已冻结：" + appliedErr;
                        return false;
                    }

                    if (commitProgressCallback != null && !commitProgressCallback(relBackup))
                    {
                        // 回滚移回原位
                        try
                        {
                            if (!File.Exists(fullPath) && File.Exists(backupFull))
                                File.Move(backupFull, fullPath);
                            entry.Phase = CaptureTxPhase.RolledBack;
                            entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                            string rbErr;
                            if (!_journal.TryUpsert(entry, out rbErr))
                                TryFreezeEntry(entry, "撤回回滚日志失败：" + rbErr);
                        }
                        catch (Exception rbEx)
                        {
                            entry.Phase = CaptureTxPhase.NeedsReview;
                            entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                            TryFreezeEntry(entry, "撤回回滚失败：" + rbEx.Message);
                        }
                        error = "撤回进度落盘失败，未完成撤回。";
                        return false;
                    }

                    entry.Phase = CaptureTxPhase.Committed;
                    entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                    string commitErr;
                    if (!_journal.TryUpsert(entry, out commitErr))
                    {
                        TryFreezeEntry(entry, "撤回提交日志失败：" + commitErr);
                        error = "撤回事务日志提交失败：" + commitErr;
                        return false;
                    }

                    backupRelativePath = relBackup;
                    return true;
                }
                catch (Exception ex)
                {
                    entry.Phase = CaptureTxPhase.NeedsReview;
                    entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                    TryFreezeEntry(entry, "移入撤回备份区异常：" + ex.Message);
                    error = "移入撤回备份区失败：" + ex.Message;
                    return false;
                }
            }
        }

        /// <summary>事务化原位恢复：严格校验受保护撤回索引 + 指定子目录 + 原卷 + SHA-256 + 落位后身份与摘要复核。</summary>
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

            string origFull;
            if (!OwnedFileVerifier.TryResolveSafePath(rootPath, record.RelativePath, _inspector, out origFull, out error))
                return false;
            string expectedFileName = Path.GetFileName(origFull);
            string expectedSubPrefix = WithdrawnFolderName + "/";
            string relBakNorm = record.WithdrawnBackupRelativePath.Replace('\\', '/').TrimStart('/');
            if (!relBakNorm.StartsWith(expectedSubPrefix, StringComparison.OrdinalIgnoreCase)
                || !relBakNorm.EndsWith("/" + record.CaptureId + "-" + expectedFileName, StringComparison.Ordinal))
            {
                error = "撤回备份路径不符合受保护撤回子目录与命名规范，已拒绝恢复。";
                return false;
            }

            string backupFull;
            if (!OwnedFileVerifier.TryResolveSafePath(rootPath, relBakNorm, _inspector, out backupFull, out error))
                return false;

            CaptureDirectoryLock dirLock;
            CaptureTxJournalDoc doc;
            bool frozen;
            if (!TryEnterLockedTransaction(rootPath, out dirLock, out doc, out error, out frozen))
                return false;

            using (dirLock)
            {
                if (doc.LegacyMigrationBlocked)
                {
                    error = FormatLegacyMigrationBlockError(doc);
                    return false;
                }
                if (CaptureTransactionJournal.IsFrozenFor(doc, rootPath, record.RelativePath, record.CaptureId))
                {
                    error = "该文件存在未解决的冻结事务，已拒绝恢复，请先人工核对。";
                    return false;
                }

                // 严格校验受保护撤回索引存在对应的已提交撤回记录
                if (!HasCommittedWithdrawEntry(doc, rootPath, record.CaptureId, record.RelativePath, relBakNorm, record.Sha256Hex))
                {
                    error = "未在受保护撤回事务索引中找到匹配的撤回凭证，已拒绝恢复。";
                    return false;
                }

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

                // 严格核验备份句柄、原卷、PNG 解码与 SHA-256
                string bakSha;
                long bakLen;
                FileHandleIdentity bakId;
                try
                {
                    if (!_inspector.TryInspectPath(backupFull, out bakId, out error) || bakId == null)
                        return false;
                    if (!PlatformFileIdentityInspector.IsPathWithinRoot(rootPath, bakId.FinalPath))
                    {
                        error = "撤回备份解析路径越界，已拒绝恢复。";
                        return false;
                    }
                    // 确认备份仍在原卷（与根目录所在卷一致）
                    string rootFinal;
                    string rootFinalErr;
                    if (PlatformFileIdentityInspector.TryResolveDirectoryFinalPath(rootPath, out rootFinal, out rootFinalErr)
                        && !PlatformFileIdentityInspector.IsPathWithinRoot(rootFinal, bakId.FinalPath))
                    {
                        error = "撤回备份不在原根目录同一卷/路径内，已拒绝恢复。";
                        return false;
                    }

                    using (var fs = new FileStream(backupFull, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        FileHandleIdentity streamId;
                        if (!_inspector.TryInspectOpenStream(fs, backupFull, out streamId, out error) || streamId == null)
                            return false;
                        if (Environment.OSVersion.Platform == PlatformID.Win32NT
                            && bakId.VolumeSerialNumber != streamId.VolumeSerialNumber)
                        {
                            error = "撤回备份卷序列号校验不一致，已拒绝恢复。";
                            return false;
                        }
                        byte[] bytes = new byte[fs.Length];
                        int offset = 0;
                        while (offset < bytes.Length)
                        {
                            int r = fs.Read(bytes, offset, bytes.Length - offset);
                            if (r <= 0) break;
                            offset += r;
                        }
                        if (offset != bytes.Length || !OwnedFileVerifier.IsValidPngBytes(bytes))
                        {
                            error = "撤回备份不是有效的 PNG 图片，已拒绝恢复。";
                            return false;
                        }
                        bakLen = bytes.LongLength;
                        bakSha = OwnedFileVerifier.ComputeSha256Hex(bytes);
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
                    WithdrawnBackupRelativePath = relBakNorm,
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

                    // P0-06：恢复落位后强制复核文件物理身份与 SHA-256！
                    FileHandleIdentity restoredId;
                    string idErr;
                    if (!_inspector.TryInspectPath(origFull, out restoredId, out idErr) || restoredId == null)
                    {
                        entry.Phase = CaptureTxPhase.NeedsReview;
                        entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                        TryFreezeEntry(entry, "恢复落位后无法读取物理身份：" + (idErr ?? "空身份"));
                        error = "恢复落位后无法核验物理文件身份，已冻结待核对：" + (idErr ?? "未知错误");
                        return false;
                    }
                    string restoredSha;
                    if (!TryComputeShaQuietly(origFull, out restoredSha)
                        || !string.Equals(restoredSha, bakSha, StringComparison.OrdinalIgnoreCase))
                    {
                        entry.Phase = CaptureTxPhase.NeedsReview;
                        entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                        TryFreezeEntry(entry, "恢复落位后 SHA-256 复核失败");
                        error = "恢复落位后 SHA-256 复核失败，已冻结待核对。";
                        return false;
                    }

                    string restoredToken = restoredId.ToIdentityToken();
                    entry.Phase = CaptureTxPhase.ImageApplied;
                    entry.NewFileIdentity = restoredToken;
                    entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                    string appliedErr;
                    if (!_journal.TryUpsert(entry, out appliedErr))
                    {
                        TryFreezeEntry(entry, "恢复 ImageApplied 日志写入失败：" + appliedErr);
                        error = "恢复日志写入失败，已冻结：" + appliedErr;
                        return false;
                    }

                    string regErr;
                    if (!_verifier.RegisterOwnedFile(
                        record.CaptureId, rootPath, record.DeviceId, date, record.RelativePath,
                        bakLen, bakSha, restoredToken, out regErr))
                    {
                        entry.Phase = CaptureTxPhase.NeedsReview;
                        entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                        TryFreezeEntry(entry, "恢复归属重新登记失败：" + regErr);
                        error = "文件已移回但归属重新登记失败，已冻结待核对：" + regErr;
                        return false;
                    }

                    if (commitProgressCallback != null && !commitProgressCallback(entry.RelativePath, bakSha, bakLen))
                    {
                        entry.Phase = CaptureTxPhase.NeedsReview;
                        entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                        TryFreezeEntry(entry, "恢复进度落盘失败");
                        error = "原位恢复进度落盘失败，已冻结待核对。";
                        return false;
                    }

                    entry.Phase = CaptureTxPhase.Committed;
                    entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                    string commitErr;
                    if (!_journal.TryUpsert(entry, out commitErr))
                    {
                        TryFreezeEntry(entry, "原位恢复提交日志失败：" + commitErr);
                        error = "原位恢复事务提交失败：" + commitErr;
                        return false;
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    entry.Phase = CaptureTxPhase.NeedsReview;
                    entry.UpdatedUtc = _clock.Now.ToUniversalTime();
                    TryFreezeEntry(entry, "原位恢复异常：" + ex.Message);
                    error = "原位恢复失败：" + ex.Message;
                    return false;
                }
            }
        }

        /// <summary>P2-01 单一权威前置入口：固定锁序加锁、废弃锁先恢复、加载并校验日志完整性。</summary>
        private bool TryEnterLockedTransaction(
            string rootPath,
            out CaptureDirectoryLock dirLock,
            out CaptureTxJournalDoc doc,
            out string error,
            out bool frozen)
        {
            dirLock = null;
            doc = null;
            error = null;
            frozen = false;

            string metaDir = Path.GetDirectoryName(_journal.JournalPath);
            if (!CaptureDirectoryLock.TryAcquireAll(new[] { rootPath, metaDir, SharedProgressLockDirectory }, LockTimeout, out dirLock, out error))
                return false;

            if (dirLock.WasAbandoned)
            {
                List<string> recWarnings;
                bool corrupted;
                _recovery.RecoverLocked(out recWarnings, out corrupted);
                if (corrupted)
                {
                    frozen = true;
                    error = _journal.FrozenReason;
                    dirLock.Dispose();
                    dirLock = null;
                    return false;
                }
            }

            if (!_journal.TryLoad(out doc, out error))
            {
                frozen = true;
                dirLock.Dispose();
                dirLock = null;
                return false;
            }
            return true;
        }

        private static bool HasCommittedWithdrawEntry(
            CaptureTxJournalDoc doc,
            string rootPath,
            string captureId,
            string relPath,
            string relBackupPath,
            string expectedSha)
        {
            if (doc == null) return false;
            // 优先查独立持久化撤回恢复索引（不受 128 条终态日志滑动窗口裁剪影响）
            if (CaptureTransactionJournal.HasWithdrawnItem(doc, rootPath, captureId, relPath, relBackupPath, expectedSha))
                return true;
            if (doc.Entries == null) return false;
            string normRoot = CaptureDirectoryLock.NormalizeScopeKey(rootPath);
            string normRel = (relPath ?? string.Empty).Replace('\\', '/').TrimStart('/');
            string normBak = (relBackupPath ?? string.Empty).Replace('\\', '/').TrimStart('/');
            StringComparison cmp = Environment.OSVersion.Platform == PlatformID.Win32NT
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            for (int i = doc.Entries.Count - 1; i >= 0; i--)
            {
                CaptureTxJournalEntry e = doc.Entries[i];
                if (e.OperationType == CaptureTxOperationType.Withdraw
                    && e.Phase == CaptureTxPhase.Committed
                    && string.Equals(CaptureDirectoryLock.NormalizeScopeKey(e.RootPath), normRoot, StringComparison.Ordinal)
                    && string.Equals(e.CaptureId, captureId, StringComparison.Ordinal)
                    && string.Equals((e.RelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/'), normRel, cmp)
                    && string.Equals((e.WithdrawnBackupRelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/'), normBak, cmp)
                    && (string.IsNullOrEmpty(expectedSha)
                        || string.Equals(e.Sha256Hex, expectedSha, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool TryApplyCurrentUserOnlyAcl(string dirPath, out string error)
        {
            error = null;
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                return true;
            try
            {
                var identity = WindowsIdentity.GetCurrent();
                if (identity == null || identity.User == null)
                {
                    error = "无法获取当前 Windows 用户 SID。";
                    return false;
                }
                var security = new DirectorySecurity();
                security.SetAccessRuleProtection(true, false);
                security.AddAccessRule(new FileSystemAccessRule(
                    identity.User,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
                Directory.SetAccessControl(dirPath, security);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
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
            // POSIX 安全替换：先移走旧文件至备份，再落位新文件，失败立即回滚旧文件（绝不先删后移！）
            if (File.Exists(dest))
            {
                if (!string.IsNullOrEmpty(backup))
                {
                    TryDeleteQuietly(backup);
                    File.Move(dest, backup);
                }
                else
                {
                    File.Delete(dest);
                }
            }
            try
            {
                File.Move(sourceTmp, dest);
            }
            catch
            {
                if (!string.IsNullOrEmpty(backup) && !File.Exists(dest) && File.Exists(backup))
                {
                    try { File.Move(backup, dest); } catch { }
                }
                throw;
            }
        }

        private void InjectFault(string stage)
        {
            Action<string> hook = FaultInjector;
            if (hook != null)
                hook(stage);
        }

        private void TryFreezeEntry(CaptureTxJournalEntry entry, string reason)
        {
            string err;
            try
            {
                if (!_journal.TryUpsert(entry, true, reason, out err))
                    _journal.Freeze("写入冻结记录失败：" + err);
            }
            catch (Exception ex)
            {
                _journal.Freeze("写入冻结记录异常：" + ex.Message);
            }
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
