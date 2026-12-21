using System;
using System.Collections.Generic;
using System.IO;
using InspectionWidget.Planning;

namespace InspectionWidget.Storage
{
    /// <summary>
    /// 崩溃恢复判定引擎（P0-05 / P2-01）：
    /// - 依据目标、备份、临时文件的真实句柄身份与 SHA-256 精确判定阶段；
    /// - 即使日志仍停在 Prepared，只要目标文件已落盘为新图 SHA-256，绝不误报 RolledBack，而是冻结为 NeedsReview；
    /// - 任何无法证明完全一致的状态一律冻结（NeedsReview）并阻止后续静默覆盖；
    /// - 幂等：连续执行两次恢复结果完全一致。
    /// </summary>
    public sealed class CaptureTransactionRecovery
    {
        private readonly CaptureTransactionJournal _journal;
        private readonly OwnedFileVerifier _verifier;
        private readonly IFileIdentityInspector _inspector;
        private readonly IClock _clock;

        public CaptureTransactionRecovery(
            CaptureTransactionJournal journal,
            OwnedFileVerifier verifier,
            IFileIdentityInspector inspector,
            IClock clock)
        {
            _journal = journal;
            _verifier = verifier;
            _inspector = inspector ?? PlatformFileIdentityInspector.Instance;
            _clock = clock ?? new SystemClock();
        }

        public List<CaptureTxJournalEntry> RecoverLocked(out List<string> warnings, out bool journalCorrupted)
        {
            warnings = new List<string>();
            journalCorrupted = false;
            var frozen = new List<CaptureTxJournalEntry>();

            CaptureTxJournalDoc doc;
            string loadErr;
            if (!_journal.TryLoad(out doc, out loadErr))
            {
                journalCorrupted = true;
                warnings.Add(loadErr ?? "事务日志损坏，已安全冻结所有写入操作。");
                return frozen;
            }

            bool dirty = false;
            if (doc.FrozenItems == null)
                doc.FrozenItems = new List<CaptureFrozenItem>();

            for (int i = 0; i < doc.Entries.Count; i++)
            {
                CaptureTxJournalEntry e = doc.Entries[i];
                if (e.Phase == CaptureTxPhase.Committed || e.Phase == CaptureTxPhase.RolledBack)
                    continue;

                if (e.Phase == CaptureTxPhase.NeedsReview)
                {
                    int beforeCount = doc.FrozenItems.Count;
                    CaptureTransactionJournal.EnsureFrozenItem(doc, e, "存在冻结待核对的截图事务：" + e.RelativePath, e.UpdatedUtc == default(DateTime) ? _clock.Now.ToUniversalTime() : e.UpdatedUtc);
                    if (doc.FrozenItems.Count != beforeCount) dirty = true;
                    frozen.Add(e);
                    warnings.Add("存在冻结待核对的截图事务：" + e.RelativePath);
                    continue;
                }

                string targetFull = ResolveQuietly(e.RootPath, e.RelativePath);
                string withdrawnFull = string.IsNullOrEmpty(e.WithdrawnBackupRelativePath)
                    ? null
                    : ResolveQuietly(e.RootPath, e.WithdrawnBackupRelativePath);

                CaptureTxPhase nextPhase;
                string note;
                if (e.OperationType == CaptureTxOperationType.Withdraw)
                {
                    nextPhase = DecideWithdrawRecovery(e, targetFull, withdrawnFull, out note);
                }
                else if (e.OperationType == CaptureTxOperationType.Restore)
                {
                    nextPhase = DecideRestoreRecovery(e, targetFull, withdrawnFull, out note);
                }
                else
                {
                    nextPhase = DecideCaptureRecovery(e, targetFull, out note);
                }

                if (nextPhase != e.Phase)
                {
                    e.Phase = nextPhase;
                    e.UpdatedUtc = _clock.Now.ToUniversalTime();
                    dirty = true;
                }
                if (nextPhase == CaptureTxPhase.NeedsReview)
                {
                    CaptureTransactionJournal.EnsureFrozenItem(doc, e, note, _clock.Now.ToUniversalTime());
                    dirty = true;
                    frozen.Add(e);
                }
                if (!string.IsNullOrEmpty(note))
                    warnings.Add(note);
            }

            if (dirty)
            {
                string saveErr;
                if (!_journal.TrySave(doc, out saveErr))
                {
                    journalCorrupted = true;
                    _journal.Freeze("恢复结果写回事务日志失败：" + saveErr);
                    warnings.Add("恢复结果写回事务日志失败：" + saveErr);
                }
            }
            return frozen;
        }

        private CaptureTxPhase DecideCaptureRecovery(CaptureTxJournalEntry e, string targetFull, out string note)
        {
            note = null;
            if (string.IsNullOrEmpty(targetFull))
            {
                note = "事务路径无效或存在安全风险，已冻结待核对：" + e.RelativePath;
                return CaptureTxPhase.NeedsReview;
            }

            string targetSha;
            string targetErr;
            bool targetExists = TryReadSha256Strict(targetFull, out targetSha, out targetErr);
            if (!string.IsNullOrEmpty(targetErr))
            {
                note = "恢复时无法核验目标文件（" + targetErr + "），已冻结待核对：" + e.RelativePath;
                return CaptureTxPhase.NeedsReview;
            }

            bool targetMatchesNew = targetExists
                && !string.IsNullOrEmpty(e.Sha256Hex)
                && string.Equals(targetSha, e.Sha256Hex, StringComparison.OrdinalIgnoreCase);

            // 核心防误报：即使日志仍停在 Prepared，只要磁盘目标已是新图 SHA-256，说明落位已发生！
            if (targetMatchesNew)
            {
                // 如果存在完整归属登记且匹配，仍然无法在此处证明 progress.json 已落盘，一律冻结待核对
                note = "检测到新图已落盘但事务未完成提交（阶段 " + e.Phase + "），已冻结待核对：" + e.RelativePath;
                return CaptureTxPhase.NeedsReview;
            }

            if (e.IsReplace)
            {
                string bakSha = null;
                string bakErr = null;
                string bakCheckWarn;
                bool bakPathValid = string.IsNullOrEmpty(e.BackupPath)
                    || IsManagedArtifactPath(e, targetFull, e.BackupPath, false, out bakCheckWarn);
                if (!bakPathValid)
                {
                    note = "事务日志备份路径异常，已冻结待核对：" + e.RelativePath;
                    return CaptureTxPhase.NeedsReview;
                }
                bool bakExists = !string.IsNullOrEmpty(e.BackupPath)
                    && TryReadSha256Strict(e.BackupPath, out bakSha, out bakErr);
                if (!string.IsNullOrEmpty(bakErr))
                {
                    note = "恢复时无法核验备份文件（" + bakErr + "），已冻结：" + e.RelativePath;
                    return CaptureTxPhase.NeedsReview;
                }
                bool targetMatchesOld = targetExists
                    && !string.IsNullOrEmpty(e.ExpectedTargetSha256)
                    && string.Equals(targetSha, e.ExpectedTargetSha256, StringComparison.OrdinalIgnoreCase);

                if (targetMatchesOld)
                {
                    // 原图完全完好，仅清理经过严格受管目录与命名校验的临时/备份文件
                    string cleanWarn;
                    if (!TryDeleteManagedArtifact(e, targetFull, e.TempPath, true, out cleanWarn)
                        || !TryDeleteManagedArtifact(e, targetFull, e.BackupPath, false, out cleanWarn))
                    {
                        note = cleanWarn ?? ("拒绝清理非受管路径，已冻结待核对：" + e.RelativePath);
                        return CaptureTxPhase.NeedsReview;
                    }
                    note = "已确认原图完好并清理中断的重截临时文件：" + e.RelativePath;
                    return CaptureTxPhase.RolledBack;
                }

                // 原图丢失或被修改，但备份完整匹配原图 -> 冻结待人工核对，绝不覆盖或误报已回滚
                if (bakExists && !string.IsNullOrEmpty(e.ExpectedTargetSha256)
                    && string.Equals(bakSha, e.ExpectedTargetSha256, StringComparison.OrdinalIgnoreCase))
                {
                    note = "检测到重截中断且目标与原图不符（备份完好），已冻结待核对：" + e.RelativePath;
                    return CaptureTxPhase.NeedsReview;
                }

                note = "无法证明重截事务一致性，已冻结待核对：" + e.RelativePath;
                return CaptureTxPhase.NeedsReview;
            }

            // 新建截图事务：目标不存在且无碰撞时才能安全判定已回滚并清理受管临时文件
            if (!targetExists)
            {
                string cleanWarn;
                if (!TryDeleteManagedArtifact(e, targetFull, e.TempPath, true, out cleanWarn))
                {
                    note = cleanWarn ?? ("拒绝清理非受管临时路径，已冻结待核对：" + e.RelativePath);
                    return CaptureTxPhase.NeedsReview;
                }
                note = "已清理未落位的新建截图临时文件：" + e.RelativePath;
                return CaptureTxPhase.RolledBack;
            }

            note = "新建截图目标已存在但内容与预期不符，已冻结待核对：" + e.RelativePath;
            return CaptureTxPhase.NeedsReview;
        }

        private CaptureTxPhase DecideWithdrawRecovery(
            CaptureTxJournalEntry e,
            string targetFull,
            string withdrawnFull,
            out string note)
        {
            note = null;
            if (string.IsNullOrEmpty(targetFull) || string.IsNullOrEmpty(withdrawnFull))
            {
                note = "撤回事务路径无效，已冻结：" + e.RelativePath;
                return CaptureTxPhase.NeedsReview;
            }

            string targetSha, targetErr;
            bool targetExists = TryReadSha256Strict(targetFull, out targetSha, out targetErr);
            string bakSha, bakErr;
            bool bakExists = TryReadSha256Strict(withdrawnFull, out bakSha, out bakErr);

            if (!string.IsNullOrEmpty(targetErr) || !string.IsNullOrEmpty(bakErr))
            {
                note = "恢复撤回事务时文件校验失败，已冻结：" + e.RelativePath;
                return CaptureTxPhase.NeedsReview;
            }

            if (targetExists && !bakExists
                && !string.IsNullOrEmpty(e.ExpectedTargetSha256)
                && string.Equals(targetSha, e.ExpectedTargetSha256, StringComparison.OrdinalIgnoreCase))
            {
                note = "撤回事务尚未移动文件，原图完好已回滚：" + e.RelativePath;
                return CaptureTxPhase.RolledBack;
            }

            note = "撤回事务处于中间状态（目标=" + targetExists + "，备份=" + bakExists + "），已冻结待核对：" + e.RelativePath;
            return CaptureTxPhase.NeedsReview;
        }

        private CaptureTxPhase DecideRestoreRecovery(
            CaptureTxJournalEntry e,
            string targetFull,
            string withdrawnFull,
            out string note)
        {
            note = null;
            if (string.IsNullOrEmpty(targetFull) || string.IsNullOrEmpty(withdrawnFull))
            {
                note = "恢复事务路径无效，已冻结：" + e.RelativePath;
                return CaptureTxPhase.NeedsReview;
            }

            string targetSha, targetErr;
            bool targetExists = TryReadSha256Strict(targetFull, out targetSha, out targetErr);
            string bakSha, bakErr;
            bool bakExists = TryReadSha256Strict(withdrawnFull, out bakSha, out bakErr);

            if (!string.IsNullOrEmpty(targetErr) || !string.IsNullOrEmpty(bakErr))
            {
                note = "检查原位恢复事务时出错，已冻结：" + e.RelativePath;
                return CaptureTxPhase.NeedsReview;
            }

            if (!targetExists && bakExists
                && !string.IsNullOrEmpty(e.ExpectedTargetSha256)
                && string.Equals(bakSha, e.ExpectedTargetSha256, StringComparison.OrdinalIgnoreCase))
            {
                note = "原位恢复尚未移动文件，撤回备份完好已回滚：" + e.RelativePath;
                return CaptureTxPhase.RolledBack;
            }

            note = "原位恢复事务处于中间状态（目标=" + targetExists + "，备份=" + bakExists + "），已冻结待核对：" + e.RelativePath;
            return CaptureTxPhase.NeedsReview;
        }

        private bool TryReadSha256Strict(string fullPath, out string shaHex, out string error)
        {
            shaHex = null;
            error = null;
            if (!File.Exists(fullPath))
                return false;
            FileHandleIdentity id;
            if (!_inspector.TryInspectPath(fullPath, out id, out error))
                return true;
            try
            {
                using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    FileHandleIdentity streamId;
                    if (!_inspector.TryInspectOpenStream(fs, fullPath, out streamId, out error))
                        return true;
                    shaHex = OwnedFileVerifier.ComputeSha256Hex(fs);
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return true;
            }
        }

        private string ResolveQuietly(string rootPath, string relPath)
        {
            string full;
            string err;
            if (OwnedFileVerifier.TryResolveSafePath(rootPath, relPath, _inspector, out full, out err))
                return full;
            return null;
        }

        /// <summary>严格校验日志中自报的临时/备份路径确属该事务受管目录与受管命名（绝不盲信日志任意路径）。</summary>
        private bool IsManagedArtifactPath(
            CaptureTxJournalEntry e,
            string targetFull,
            string candidatePath,
            bool isTemp,
            out string warning)
        {
            warning = null;
            if (string.IsNullOrWhiteSpace(candidatePath))
                return true;
            try
            {
                string expectedDir = Path.GetFullPath(Path.GetDirectoryName(targetFull) ?? string.Empty)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string candFull = Path.GetFullPath(candidatePath);
                string candDir = Path.GetFullPath(Path.GetDirectoryName(candFull) ?? string.Empty)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                StringComparison cmp = Environment.OSVersion.Platform == PlatformID.Win32NT
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (!string.Equals(expectedDir, candDir, cmp))
                {
                    warning = "事务日志记录的" + (isTemp ? "临时" : "备份") + "文件路径越出受管目标目录，已拒绝操作并冻结。";
                    return false;
                }
                string expectedName = (isTemp ? ".iw-tmp-" : ".iw-bak-") + e.TxId + ".png";
                string actualName = Path.GetFileName(candFull);
                if (!string.Equals(actualName, expectedName, cmp))
                {
                    warning = "事务日志记录的" + (isTemp ? "临时" : "备份") + "文件名不符合受管命名规范，已拒绝操作并冻结。";
                    return false;
                }
                string reparseErr;
                if (!_inspector.TryCheckPathNoReparse(expectedDir, candFull, out reparseErr))
                {
                    warning = "拒绝操作可疑路径（" + reparseErr + "），已冻结。";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                warning = "校验受管" + (isTemp ? "临时" : "备份") + "文件路径失败：" + ex.Message;
                return false;
            }
        }

        private bool TryDeleteManagedArtifact(
            CaptureTxJournalEntry e,
            string targetFull,
            string candidatePath,
            bool isTemp,
            out string warning)
        {
            if (string.IsNullOrWhiteSpace(candidatePath))
            {
                warning = null;
                return true;
            }
            if (!IsManagedArtifactPath(e, targetFull, candidatePath, isTemp, out warning))
                return false;
            try
            {
                string candFull = Path.GetFullPath(candidatePath);
                if (File.Exists(candFull))
                    File.Delete(candFull);
                return true;
            }
            catch (Exception ex)
            {
                warning = "清理受管" + (isTemp ? "临时" : "备份") + "文件失败：" + ex.Message;
                return false;
            }
        }
    }
}
