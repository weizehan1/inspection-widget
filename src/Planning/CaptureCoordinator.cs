using System;
using System.Collections.Generic;
using InspectionWidget.Storage;

namespace InspectionWidget.Planning
{
    /// <summary>
    /// 无界面截图纠错与事务协调器（不引用任何 WinForms 控件，完全可无窗体单测）。
    /// 负责：
    /// - 维护会话内最近一次可纠正截图（Ctrl+Z 一键重截 / 8s 回看条）；
    /// - 调度 CaptureTransactionStore 原子提交、原位重截、撤回备份与原位恢复；
    /// - 启动/同步/打包前触发故障恢复并冻结异常项。
    /// </summary>
    public sealed class CaptureCoordinator
    {
        private readonly CaptureTransactionStore _txStore;
        private readonly IClock _clock;
        private readonly List<CaptureRecord> _records = new List<CaptureRecord>();
        private CaptureRecord _lastCorrectable;
        private int _revision;

        public CaptureCoordinator(CaptureTransactionStore txStore, IClock clock)
        {
            _txStore = txStore;
            _clock = clock ?? new SystemClock();
        }

        public CaptureRecord LastCorrectable
        {
            get { return _lastCorrectable == null ? null : _lastCorrectable.Clone(); }
        }

        public int Revision
        {
            get { return _revision; }
        }

        public IReadOnlyList<CaptureRecord> Records
        {
            get { return _records.AsReadOnly(); }
        }

        public void LoadRecords(IEnumerable<CaptureRecord> records, int initialRevision)
        {
            _records.Clear();
            if (records != null)
            {
                foreach (CaptureRecord rec in records)
                {
                    if (rec != null)
                        _records.Add(rec.Clone());
                }
            }
            _revision = Math.Max(0, initialRevision);
        }

        public List<CaptureRecord> ExportRecords()
        {
            var copy = new List<CaptureRecord>(_records.Count);
            for (int i = 0; i < _records.Count; i++)
                copy.Add(_records[i].Clone());
            return copy;
        }

        public List<string> RunRecoveryOnStartup()
        {
            var warnings = new List<string>();
            if (_txStore == null) return warnings;
            List<CaptureTxJournalEntry> frozen = _txStore.RecoverPendingTransactions(out warnings);
            for (int i = 0; i < frozen.Count; i++)
            {
                CaptureTxJournalEntry tx = frozen[i];
                CaptureRecord existing = FindByCaptureId(tx.CaptureId);
                if (existing != null)
                {
                    existing.Status = CaptureRecordStatus.NeedsReview;
                    existing.Ownership = CaptureOwnershipKind.Tampered;
                }
                else
                {
                    _records.Add(new CaptureRecord
                    {
                        CaptureId = tx.CaptureId,
                        DeviceId = tx.DeviceId,
                        OperationId = tx.TxId,
                        RelativePath = tx.RelativePath,
                        Sha256Hex = tx.Sha256Hex,
                        LengthBytes = tx.LengthBytes,
                        CapturedUtc = tx.UpdatedUtc,
                        Revision = ++_revision,
                        Status = CaptureRecordStatus.NeedsReview,
                        Ownership = CaptureOwnershipKind.Tampered
                    });
                }
            }
            return warnings;
        }

        public CaptureCommitResult CommitNewCapture(
            string deviceId,
            string deviceName,
            DateTime date,
            string rootPath,
            string relativePath,
            byte[] pngBytes,
            bool isStaged,
            Func<CaptureRecord, bool> persistProgress)
        {
            string captureId = "cap-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            int nextRev = _revision + 1;
            var record = new CaptureRecord
            {
                CaptureId = captureId,
                DeviceId = deviceId ?? string.Empty,
                DeviceName = deviceName ?? string.Empty,
                OperationId = "op-" + Guid.NewGuid().ToString("N").Substring(0, 8),
                RelativePath = (relativePath ?? string.Empty).Replace('\\', '/'),
                IsStaged = isStaged,
                CapturedUtc = _clock.Now.ToUniversalTime(),
                Revision = nextRev,
                Status = isStaged ? CaptureRecordStatus.Staged : CaptureRecordStatus.Active,
                Ownership = CaptureOwnershipKind.Owned
            };

            CaptureCommitResult res = _txStore.CommitImageBytes(
                captureId, deviceId, date, rootPath, relativePath, pngBytes, false,
                delegate(string rel, string sha, long len)
                {
                    record.RelativePath = rel;
                    record.Sha256Hex = sha;
                    record.LengthBytes = len;
                    if (persistProgress != null && !persistProgress(record))
                        return false;
                    return true;
                });

            if (res.Success)
            {
                record.Sha256Hex = res.Sha256Hex;
                record.LengthBytes = res.LengthBytes;
                record.FileIdentity = res.FileIdentity;
                _revision = nextRev;
                _records.Add(record);
                _lastCorrectable = record;
            }
            else if (res.FrozenForReview)
            {
                record.Status = CaptureRecordStatus.NeedsReview;
                _records.Add(record);
            }
            return res;
        }

        public CorrectionResult RecaptureInPlace(
            CaptureRecord target,
            DateTime date,
            string rootPath,
            byte[] newPngBytes,
            Func<CaptureRecord, bool> persistProgress)
        {
            if (target == null)
                return new CorrectionResult { Success = false, Error = "未指定待重截记录。" };
            if (target.Ownership != CaptureOwnershipKind.Owned)
            {
                return new CorrectionResult
                {
                    Success = false,
                    Error = "该图片非本工具归属校验通过文件，为防误覆盖请使用「另存新图」。"
                };
            }

            string newCaptureId = "cap-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            int nextRev = _revision + 1;
            var updated = target.Clone();
            updated.CaptureId = newCaptureId;
            updated.PreviousCaptureId = target.CaptureId;
            updated.OperationId = "recap-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            updated.CapturedUtc = _clock.Now.ToUniversalTime();
            updated.Revision = nextRev;
            updated.Status = CaptureRecordStatus.Active;
            updated.Ownership = CaptureOwnershipKind.Owned;

            CaptureCommitResult res = _txStore.CommitImageBytes(
                newCaptureId, target.DeviceId, date, rootPath, target.RelativePath, newPngBytes, true,
                delegate(string rel, string sha, long len)
                {
                    updated.Sha256Hex = sha;
                    updated.LengthBytes = len;
                    if (persistProgress != null && !persistProgress(updated))
                        return false;
                    return true;
                });

            if (!res.Success)
            {
                return new CorrectionResult
                {
                    Success = false,
                    FrozenForReview = res.FrozenForReview,
                    Error = res.Error,
                    AffectedPath = res.FullPath
                };
            }

            CaptureRecord oldRef = FindByCaptureId(target.CaptureId);
            if (oldRef != null)
                oldRef.Status = CaptureRecordStatus.Replaced;
            updated.Sha256Hex = res.Sha256Hex;
            updated.LengthBytes = res.LengthBytes;
            updated.FileIdentity = res.FileIdentity;
            _revision = nextRev;
            _records.Add(updated);
            _lastCorrectable = updated;

            return new CorrectionResult
            {
                Success = true,
                Message = "已完成原位重截（已点计数不变）。",
                UpdatedRecord = updated.Clone(),
                AffectedPath = res.FullPath
            };
        }

        public CorrectionResult WithdrawCapture(
            CaptureRecord target,
            string rootPath,
            DateTime date)
        {
            if (target == null)
                return new CorrectionResult { Success = false, Error = "未找到对应截图记录。" };
            string backupRel;
            string error;
            if (!_txStore.TryWithdrawOwnedFile(target, rootPath, date, out backupRel, out error))
                return new CorrectionResult { Success = false, Error = error };

            CaptureRecord refRec = FindByCaptureId(target.CaptureId);
            if (refRec != null)
            {
                refRec.Status = CaptureRecordStatus.Withdrawn;
                refRec.WithdrawnBackupRelativePath = backupRel;
                refRec.Revision = ++_revision;
            }
            if (_lastCorrectable != null && string.Equals(_lastCorrectable.CaptureId, target.CaptureId, StringComparison.Ordinal))
                _lastCorrectable = null;

            return new CorrectionResult
            {
                Success = true,
                Message = "已移入受保护撤回备份区，可原位恢复。",
                WithdrawnBackupPath = backupRel,
                UpdatedRecord = refRec != null ? refRec.Clone() : null
            };
        }

        public CorrectionResult RestoreWithdrawn(
            CaptureRecord target,
            string rootPath,
            DateTime date)
        {
            if (target == null)
                return new CorrectionResult { Success = false, Error = "未找到待恢复记录。" };
            string error;
            if (!_txStore.TryRestoreWithdrawnFile(target, rootPath, date, out error))
                return new CorrectionResult { Success = false, Error = error };

            CaptureRecord refRec = FindByCaptureId(target.CaptureId);
            if (refRec != null)
            {
                refRec.Status = CaptureRecordStatus.Active;
                refRec.WithdrawnBackupRelativePath = null;
                refRec.Revision = ++_revision;
            }
            return new CorrectionResult
            {
                Success = true,
                Message = "已从撤回备份区原位恢复。",
                UpdatedRecord = refRec != null ? refRec.Clone() : null
            };
        }

        public CaptureRecord FindLatestActiveForDevice(string deviceName)
        {
            if (string.IsNullOrWhiteSpace(deviceName))
                return null;
            for (int i = _records.Count - 1; i >= 0; i--)
            {
                CaptureRecord r = _records[i];
                if (string.Equals(r.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase)
                    && (r.Status == CaptureRecordStatus.Active || r.Status == CaptureRecordStatus.Staged))
                {
                    return r.Clone();
                }
            }
            return null;
        }

        public CaptureRecord FindLatestWithdrawnForDevice(string deviceName)
        {
            if (string.IsNullOrWhiteSpace(deviceName))
                return null;
            for (int i = _records.Count - 1; i >= 0; i--)
            {
                CaptureRecord r = _records[i];
                if (string.Equals(r.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase)
                    && r.Status == CaptureRecordStatus.Withdrawn
                    && !string.IsNullOrEmpty(r.WithdrawnBackupRelativePath))
                {
                    return r.Clone();
                }
            }
            return null;
        }

        public List<CaptureRecord> GetVerifiedActiveRecords()
        {
            var result = new List<CaptureRecord>();
            for (int i = 0; i < _records.Count; i++)
            {
                CaptureRecord r = _records[i];
                if ((r.Status == CaptureRecordStatus.Active)
                    && !r.IsStaged
                    && r.Ownership == CaptureOwnershipKind.Owned)
                {
                    result.Add(r.Clone());
                }
            }
            return result;
        }

        public CaptureRecord FindByCaptureId(string captureId)
        {
            if (string.IsNullOrEmpty(captureId)) return null;
            for (int i = _records.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_records[i].CaptureId, captureId, StringComparison.Ordinal))
                    return _records[i];
            }
            return null;
        }
    }
}
