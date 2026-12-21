using System;
using System.Collections.Generic;
using InspectionWidget.Storage;

namespace InspectionWidget.Planning
{
    /// <summary>不可变截图操作请求契约（P0-01 / P0-04）。</summary>
    public sealed class CaptureOperationRequest
    {
        public string DeviceId { get; private set; }
        public string DeviceName { get; private set; }
        public DateTime Date { get; private set; }
        public string RoundId { get; private set; }
        public string TargetCaptureId { get; private set; }
        public int ExpectedRevision { get; private set; }
        public CaptureTxOperationType OperationType { get; private set; }

        public CaptureOperationRequest(
            string deviceId,
            string deviceName,
            DateTime date,
            string roundId,
            string targetCaptureId,
            int expectedRevision,
            CaptureTxOperationType operationType)
        {
            DeviceId = deviceId ?? string.Empty;
            DeviceName = deviceName ?? string.Empty;
            Date = date;
            RoundId = roundId ?? string.Empty;
            TargetCaptureId = targetCaptureId;
            ExpectedRevision = expectedRevision;
            OperationType = operationType;
        }
    }

    public delegate bool ExternalStateLoadDelegate(out InspectionProgressSnapshot snapshot, out string error);

    /// <summary>
    /// 无界面截图纠错与事务协调器（P0-01 / P0-02 / P0-04 / P0-05）：
    /// - 锁内重读最新活动索引（严格区分“首次不存在”与“文件损坏/读取失败”，损坏一律拒写）；
    /// - 严格校验 TargetCaptureId、RoundId、状态与 ExpectedRevision；
    /// - 新建前自动归档同设备同轮旧活动记录，确保至多一条 Active；
    /// - 落位前预检 progress.json ≤ 1 MiB，写入进度前即填全 FileIdentity；
    /// - 原位重截保持原文件名不增编号；撤回与恢复走统一事务日志与备份摘要校验；
    /// - 仅在文件、归属凭证与进度全部提交后返回成功。
    /// </summary>
    public sealed class CaptureCoordinator
    {
        private readonly CaptureTransactionStore _txStore;
        private readonly IClock _clock;
        private readonly List<CaptureRecord> _records = new List<CaptureRecord>();
        private CaptureRecord _lastCorrectable;
        private int _revision;

        /// <summary>可选：锁内从共享 progress.json 刷新最新记录列表，实现跨进程一致性。</summary>
        public Func<InspectionProgressSnapshot> ExternalStateLoader { get; set; }

        /// <summary>推荐：锁内严格加载（区分首次不存在与读取/损坏失败）。</summary>
        public ExternalStateLoadDelegate StrictExternalStateLoader { get; set; }

        /// <summary>可选：图片落位前预检进度 JSON 序列化大小是否 ≤ 1 MiB。</summary>
        public Func<CaptureRecord, string> PreflightProgressSizeCheck { get; set; }

        /// <summary>推荐：图片落位前使用完整最终进度快照结构预检 JSON 序列化大小（含最终路径、勾选、最新映射与操作号）。</summary>
        public Func<CaptureRecord, string, bool, DateTime, string, string> PreflightFullSnapshotCheck { get; set; }

        /// <summary>当前关联的截图根目录（用于在重载记录时精确叠加持久化冻结清单）。</summary>
        public string ActiveRootPath { get; set; }

        public CaptureCoordinator(CaptureTransactionStore txStore, IClock clock)
        {
            _txStore = txStore;
            _clock = clock ?? new SystemClock();
        }

        public CaptureTransactionStore TransactionStore
        {
            get { return _txStore; }
        }

        public CaptureRecord LastCorrectable
        {
            get { return _lastCorrectable == null ? null : _lastCorrectable.Clone(); }
        }

        public void ClearLastCorrectable()
        {
            _lastCorrectable = null;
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
            int maxRev = Math.Max(0, initialRevision);
            if (records != null)
            {
                foreach (CaptureRecord rec in records)
                {
                    if (rec != null)
                    {
                        _records.Add(rec.Clone());
                        if (rec.Revision > maxRev)
                            maxRev = rec.Revision;
                    }
                }
            }
            _revision = maxRev;
            OverlayPersistentFrozenItems();
        }

        private void OverlayPersistentFrozenItems()
        {
            if (_txStore == null || _records.Count == 0)
                return;
            string freezeErr;
            List<CaptureFrozenItem> frozen = _txStore.GetFrozenItems(out freezeErr);
            if (frozen == null || frozen.Count == 0)
                return;

            string activeNormRoot = !string.IsNullOrWhiteSpace(ActiveRootPath)
                ? CaptureDirectoryLock.NormalizeScopeKey(ActiveRootPath)
                : null;
            StringComparison cmp = Environment.OSVersion.Platform == PlatformID.Win32NT
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            for (int i = 0; i < _records.Count; i++)
            {
                CaptureRecord rec = _records[i];
                if (rec == null) continue;
                string recRel = (rec.RelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/');
                for (int j = 0; j < frozen.Count; j++)
                {
                    CaptureFrozenItem f = frozen[j];
                    if (f == null) continue;
                    if (!string.IsNullOrEmpty(activeNormRoot)
                        && !string.IsNullOrWhiteSpace(f.RootPath)
                        && !string.Equals(CaptureDirectoryLock.NormalizeScopeKey(f.RootPath), activeNormRoot, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    string fRel = (f.RelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/');
                    bool matchRel = !string.IsNullOrEmpty(recRel)
                        && !string.IsNullOrEmpty(fRel)
                        && string.Equals(recRel, fRel, cmp);
                    bool matchId = !string.IsNullOrEmpty(rec.CaptureId)
                        && (string.Equals(f.CaptureId, rec.CaptureId, StringComparison.Ordinal)
                            || string.Equals(f.PreviousCaptureId, rec.CaptureId, StringComparison.Ordinal));
                    if (matchRel || matchId)
                    {
                        rec.Status = CaptureRecordStatus.NeedsReview;
                        rec.Ownership = CaptureOwnershipKind.Tampered;
                        break;
                    }
                }
            }
        }

        public List<CaptureRecord> ExportRecords()
        {
            var copy = new List<CaptureRecord>(_records.Count);
            for (int i = 0; i < _records.Count; i++)
                copy.Add(_records[i].Clone());
            return copy;
        }

        public Dictionary<string, string> ExportLatestCaptureByDevice()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _records.Count; i++)
            {
                CaptureRecord r = _records[i];
                if ((r.Status == CaptureRecordStatus.Active || r.Status == CaptureRecordStatus.Staged)
                    && !string.IsNullOrWhiteSpace(r.DeviceId))
                {
                    map[r.DeviceId] = r.CaptureId;
                }
            }
            return map;
        }

        public List<string> RunRecoveryOnStartup(string rootPath = null)
        {
            var warnings = new List<string>();
            if (!string.IsNullOrWhiteSpace(rootPath))
                ActiveRootPath = rootPath;
            if (_txStore == null) return warnings;
            List<CaptureTxJournalEntry> frozen = string.IsNullOrWhiteSpace(rootPath)
                ? _txStore.RecoverPendingTransactions(out warnings)
                : _txStore.RecoverPendingTransactions(rootPath, out warnings);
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
            return CommitNewCapture(deviceId, deviceName, date, null, rootPath, relativePath, pngBytes, isStaged, persistProgress);
        }

        public CaptureCommitResult CommitNewCapture(
            string deviceId,
            string deviceName,
            DateTime date,
            string roundId,
            string rootPath,
            string relativePath,
            byte[] pngBytes,
            bool isStaged,
            Func<CaptureRecord, bool> persistProgress)
        {
            string captureId = "cap-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            string opId = "op-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            if (!string.IsNullOrWhiteSpace(rootPath))
                ActiveRootPath = rootPath;
            CaptureRecord record = null;
            int nextRev = _revision + 1;
            var archivedIds = new List<KeyValuePair<CaptureRecord, CaptureRecordStatus>>();

            CaptureCommitResult res = _txStore.CommitImageBytes(
                captureId,
                null,
                0,
                deviceId,
                date,
                rootPath,
                relativePath,
                pngBytes,
                false,
                delegate
                {
                    string reloadErr;
                    if (!TryReloadExternalState(date, roundId, out reloadErr))
                        return reloadErr;
                    nextRev = _revision + 1;
                    return null;
                },
                delegate(string rel, long len, string sha)
                {
                    if (PreflightFullSnapshotCheck == null && PreflightProgressSizeCheck == null) return null;
                    var probe = new CaptureRecord
                    {
                        CaptureId = captureId,
                        DeviceId = deviceId ?? string.Empty,
                        DeviceName = deviceName ?? string.Empty,
                        RoundId = roundId ?? string.Empty,
                        OperationId = opId,
                        RelativePath = rel,
                        IsStaged = isStaged,
                        FileIdentity = "ffffffff:ffffffffffffffff",
                        Sha256Hex = sha,
                        LengthBytes = len,
                        CapturedUtc = _clock.Now.ToUniversalTime(),
                        Revision = nextRev,
                        Status = isStaged ? CaptureRecordStatus.Staged : CaptureRecordStatus.Active,
                        Ownership = CaptureOwnershipKind.Owned
                    };
                    if (PreflightFullSnapshotCheck != null)
                        return PreflightFullSnapshotCheck(probe, rootPath, false, date, roundId);
                    return PreflightProgressSizeCheck(probe);
                },
                delegate(string rel, string sha, long len, string fileIdentity)
                {
                    record = new CaptureRecord
                    {
                        CaptureId = captureId,
                        DeviceId = deviceId ?? string.Empty,
                        DeviceName = deviceName ?? string.Empty,
                        RoundId = roundId ?? string.Empty,
                        OperationId = opId,
                        RelativePath = rel,
                        IsStaged = isStaged,
                        FileIdentity = fileIdentity,
                        Sha256Hex = sha,
                        LengthBytes = len,
                        CapturedUtc = _clock.Now.ToUniversalTime(),
                        Revision = nextRev,
                        Status = isStaged ? CaptureRecordStatus.Staged : CaptureRecordStatus.Active,
                        Ownership = CaptureOwnershipKind.Owned
                    };
                    // P0-01：取消勾选后重新新建须明确归档旧活动项，确保同设备同轮至多一条 Active
                    archivedIds.Clear();
                    if (!string.IsNullOrEmpty(deviceId))
                    {
                        for (int i = 0; i < _records.Count; i++)
                        {
                            CaptureRecord old = _records[i];
                            if (string.Equals(old.DeviceId, deviceId, StringComparison.Ordinal)
                                && (old.Status == CaptureRecordStatus.Active || old.Status == CaptureRecordStatus.Staged)
                                && (string.IsNullOrEmpty(roundId) || string.IsNullOrEmpty(old.RoundId)
                                    || string.Equals(old.RoundId, roundId, StringComparison.Ordinal)))
                            {
                                archivedIds.Add(new KeyValuePair<CaptureRecord, CaptureRecordStatus>(old, old.Status));
                                old.Status = CaptureRecordStatus.Replaced;
                            }
                        }
                    }
                    _records.Add(record);
                    int prevRev = _revision;
                    _revision = nextRev;
                    bool ok = persistProgress == null || persistProgress(record);
                    if (!ok)
                    {
                        _records.Remove(record);
                        for (int i = 0; i < archivedIds.Count; i++)
                            archivedIds[i].Key.Status = archivedIds[i].Value;
                        _revision = prevRev;
                        return false;
                    }
                    return true;
                });

            if (res.Success && record != null)
            {
                record.Sha256Hex = res.Sha256Hex;
                record.LengthBytes = res.LengthBytes;
                record.FileIdentity = res.FileIdentity;
                if (FindByCaptureId(record.CaptureId) == null)
                    _records.Add(record);
                _revision = Math.Max(_revision, nextRev);
                _lastCorrectable = record;
            }
            else if (res.FrozenForReview && record != null)
            {
                record.Status = CaptureRecordStatus.NeedsReview;
                if (FindByCaptureId(record.CaptureId) == null)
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
            string opId = "recap-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            if (!string.IsNullOrWhiteSpace(rootPath))
                ActiveRootPath = rootPath;
            int expectedRev = target.Revision;
            int nextRev = expectedRev + 1;
            CaptureRecord updated = null;

            CaptureCommitResult res = _txStore.CommitImageBytes(
                newCaptureId,
                target.CaptureId,
                expectedRev,
                target.DeviceId,
                date,
                rootPath,
                target.RelativePath,
                newPngBytes,
                true,
                delegate
                {
                    // 锁内重新读取最新索引，严格校验 Date、RoundId、TargetCaptureId、状态与修订
                    string reloadErr;
                    if (!TryReloadExternalState(date, target.RoundId, out reloadErr))
                        return reloadErr;
                    CaptureRecord live = FindByCaptureId(target.CaptureId);
                    if (live == null)
                        return "目标记录已不存在或已被其他操作移除。";
                    if (live.Status == CaptureRecordStatus.NeedsReview)
                        return "该记录处于冻结待核对状态，禁止覆盖重截。";
                    if (live.Status != CaptureRecordStatus.Active && live.Status != CaptureRecordStatus.Staged)
                        return "请求已过期（目标状态已变为 " + live.Status + "），请刷新后重试。";
                    if (expectedRev > 0 && live.Revision != expectedRev)
                        return "请求已过期（修订已从 " + expectedRev + " 变为 " + live.Revision + "），已拒绝覆盖。";
                    if (!string.IsNullOrEmpty(target.DeviceId) && !string.Equals(live.DeviceId, target.DeviceId, StringComparison.Ordinal))
                        return "请求设备与目标记录不匹配，已拒绝串台覆盖。";
                    if (!string.IsNullOrEmpty(target.RoundId) && !string.IsNullOrEmpty(live.RoundId)
                        && !string.Equals(live.RoundId, target.RoundId, StringComparison.Ordinal))
                        return "请求轮次与目标记录不匹配，已拒绝跨轮覆盖。";
                    // 检查同设备不存在另一个更新的活动记录冲突
                    CaptureRecord latestActive = FindLatestActiveByDeviceId(live.DeviceId);
                    if (latestActive != null && !string.IsNullOrEmpty(live.DeviceId)
                        && !string.Equals(latestActive.CaptureId, live.CaptureId, StringComparison.Ordinal))
                    {
                        return "请求已过期（设备已有更新的活动截图记录），已拒绝生成双活动记录。";
                    }

                    nextRev = Math.Max(_revision, live.Revision) + 1;
                    updated = live.Clone();
                    updated.CaptureId = newCaptureId;
                    updated.PreviousCaptureId = live.CaptureId;
                    updated.OperationId = opId;
                    updated.CapturedUtc = _clock.Now.ToUniversalTime();
                    updated.Revision = nextRev;
                    updated.Status = CaptureRecordStatus.Active;
                    updated.Ownership = CaptureOwnershipKind.Owned;
                    return null;
                },
                delegate(string rel, long len, string sha)
                {
                    if ((PreflightFullSnapshotCheck == null && PreflightProgressSizeCheck == null) || updated == null) return null;
                    var probe = updated.Clone();
                    probe.RelativePath = rel;
                    probe.LengthBytes = len;
                    probe.Sha256Hex = sha;
                    probe.FileIdentity = "ffffffff:ffffffffffffffff";
                    if (PreflightFullSnapshotCheck != null)
                        return PreflightFullSnapshotCheck(probe, rootPath, true, date, updated.RoundId);
                    return PreflightProgressSizeCheck(probe);
                },
                delegate(string rel, string sha, long len, string fileIdentity)
                {
                    updated.Sha256Hex = sha;
                    updated.LengthBytes = len;
                    updated.FileIdentity = fileIdentity;
                    CaptureRecord oldPending = FindByCaptureId(target.CaptureId);
                    CaptureRecordStatus oldStatus = oldPending != null ? oldPending.Status : CaptureRecordStatus.Active;
                    int prevRev = _revision;
                    if (oldPending != null)
                        oldPending.Status = CaptureRecordStatus.Replaced;
                    _records.Add(updated);
                    _revision = nextRev;
                    bool ok = persistProgress == null || persistProgress(updated);
                    if (!ok)
                    {
                        _records.Remove(updated);
                        if (oldPending != null)
                            oldPending.Status = oldStatus;
                        _revision = prevRev;
                        return false;
                    }
                    return true;
                });

            if (!res.Success || updated == null)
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
            if (FindByCaptureId(updated.CaptureId) == null)
                _records.Add(updated);
            _revision = Math.Max(_revision, nextRev);
            _lastCorrectable = updated;

            return new CorrectionResult
            {
                Success = true,
                Message = "已完成原位重截（原文件名内容更新，已点计数不变）。",
                UpdatedRecord = updated.Clone(),
                AffectedPath = res.FullPath
            };
        }

        public CorrectionResult WithdrawCapture(
            CaptureRecord target,
            string rootPath,
            DateTime date,
            Func<CaptureRecord, bool> persistProgress = null)
        {
            if (target == null)
                return new CorrectionResult { Success = false, Error = "未找到对应截图记录。" };

            int expectedRev = target.Revision;
            CaptureRecord updatedSnapshot = null;
            string backupRel;
            string error;

            bool ok = _txStore.TryWithdrawOwnedFile(
                target,
                rootPath,
                date,
                delegate
                {
                    string reloadErr;
                    if (!TryReloadExternalState(out reloadErr))
                        return reloadErr;
                    CaptureRecord live = FindByCaptureId(target.CaptureId);
                    if (live == null)
                        return "待撤回记录已不存在。";
                    if (live.Status != CaptureRecordStatus.Active && live.Status != CaptureRecordStatus.Staged)
                        return "请求已过期（目标状态已变为 " + live.Status + "）。";
                    if (expectedRev > 0 && live.Revision != expectedRev)
                        return "请求已过期（修订号已变化），已拒绝重复撤回。";
                    return null;
                },
                delegate(string relBak)
                {
                    CaptureRecord live = FindByCaptureId(target.CaptureId);
                    if (live == null) return false;
                    CaptureRecordStatus oldStatus = live.Status;
                    string oldBak = live.WithdrawnBackupRelativePath;
                    int oldRev = live.Revision;
                    int prevGlobalRev = _revision;
                    updatedSnapshot = live.Clone();
                    updatedSnapshot.Status = CaptureRecordStatus.Withdrawn;
                    updatedSnapshot.WithdrawnBackupRelativePath = relBak;
                    updatedSnapshot.Revision = Math.Max(_revision, live.Revision) + 1;
                    live.Status = CaptureRecordStatus.Withdrawn;
                    live.WithdrawnBackupRelativePath = relBak;
                    live.Revision = updatedSnapshot.Revision;
                    _revision = updatedSnapshot.Revision;
                    bool okPers = persistProgress == null || persistProgress(updatedSnapshot);
                    if (!okPers)
                    {
                        live.Status = oldStatus;
                        live.WithdrawnBackupRelativePath = oldBak;
                        live.Revision = oldRev;
                        _revision = prevGlobalRev;
                        return false;
                    }
                    return true;
                },
                out backupRel,
                out error);

            if (!ok)
                return new CorrectionResult { Success = false, Error = error };

            CaptureRecord refRec = FindByCaptureId(target.CaptureId);
            if (refRec != null && updatedSnapshot != null)
            {
                refRec.Status = CaptureRecordStatus.Withdrawn;
                refRec.WithdrawnBackupRelativePath = backupRel;
                refRec.Revision = updatedSnapshot.Revision;
                _revision = Math.Max(_revision, updatedSnapshot.Revision);
            }
            if (_lastCorrectable != null && string.Equals(_lastCorrectable.CaptureId, target.CaptureId, StringComparison.Ordinal))
                _lastCorrectable = null;

            return new CorrectionResult
            {
                Success = true,
                Message = "已移入同卷受保护撤回备份区，可原位恢复。",
                WithdrawnBackupPath = backupRel,
                UpdatedRecord = refRec != null ? refRec.Clone() : null
            };
        }

        public CorrectionResult RestoreWithdrawn(
            CaptureRecord target,
            string rootPath,
            DateTime date,
            Func<CaptureRecord, bool> persistProgress = null)
        {
            if (target == null)
                return new CorrectionResult { Success = false, Error = "未找到待恢复记录。" };

            int expectedRev = target.Revision;
            CaptureRecord updatedSnapshot = null;
            string error;

            bool ok = _txStore.TryRestoreWithdrawnFile(
                target,
                rootPath,
                date,
                delegate
                {
                    string reloadErr;
                    if (!TryReloadExternalState(out reloadErr))
                        return reloadErr;
                    CaptureRecord live = FindByCaptureId(target.CaptureId);
                    if (live == null)
                        return "待恢复记录已不存在。";
                    if (live.Status != CaptureRecordStatus.Withdrawn)
                        return "请求已过期（目标状态已变为 " + live.Status + "）。";
                    if (expectedRev > 0 && live.Revision != expectedRev)
                        return "请求已过期（修订号已变化），已拒绝重复恢复。";
                    CaptureRecord activeNow = FindLatestActiveByDeviceId(live.DeviceId);
                    if (activeNow != null && !string.IsNullOrEmpty(live.DeviceId))
                        return "该设备已存在活动截图，请先撤回后再恢复旧备份。";
                    return null;
                },
                delegate(string rel, string sha, long len)
                {
                    CaptureRecord live = FindByCaptureId(target.CaptureId);
                    if (live == null) return false;
                    CaptureRecordStatus oldStatus = live.Status;
                    string oldBak = live.WithdrawnBackupRelativePath;
                    int oldRev = live.Revision;
                    int prevGlobalRev = _revision;
                    updatedSnapshot = live.Clone();
                    updatedSnapshot.Status = CaptureRecordStatus.Active;
                    updatedSnapshot.WithdrawnBackupRelativePath = null;
                    updatedSnapshot.Sha256Hex = sha;
                    updatedSnapshot.LengthBytes = len;
                    updatedSnapshot.Revision = Math.Max(_revision, live.Revision) + 1;
                    live.Status = CaptureRecordStatus.Active;
                    live.WithdrawnBackupRelativePath = null;
                    live.Revision = updatedSnapshot.Revision;
                    _revision = updatedSnapshot.Revision;
                    bool okPers = persistProgress == null || persistProgress(updatedSnapshot);
                    if (!okPers)
                    {
                        live.Status = oldStatus;
                        live.WithdrawnBackupRelativePath = oldBak;
                        live.Revision = oldRev;
                        _revision = prevGlobalRev;
                        return false;
                    }
                    return true;
                },
                out error);

            if (!ok)
                return new CorrectionResult { Success = false, Error = error };

            CaptureRecord refRec = FindByCaptureId(target.CaptureId);
            if (refRec != null && updatedSnapshot != null)
            {
                refRec.Status = CaptureRecordStatus.Active;
                refRec.WithdrawnBackupRelativePath = null;
                refRec.Revision = updatedSnapshot.Revision;
                _revision = Math.Max(_revision, updatedSnapshot.Revision);
                _lastCorrectable = refRec;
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

        public CaptureRecord FindLatestActiveByDeviceId(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId))
                return null;
            for (int i = _records.Count - 1; i >= 0; i--)
            {
                CaptureRecord r = _records[i];
                if (string.Equals(r.DeviceId, deviceId, StringComparison.Ordinal)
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
                if (r.Status == CaptureRecordStatus.Active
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

        public void RenameDeviceRecords(string oldName, string newName)
        {
            if (string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName))
                return;
            for (int i = 0; i < _records.Count; i++)
            {
                if (string.Equals(_records[i].DeviceName, oldName.Trim(), StringComparison.OrdinalIgnoreCase))
                    _records[i].DeviceName = newName.Trim();
            }
        }

        private bool TryReloadExternalState(out string error)
        {
            return TryReloadExternalState(default(DateTime), null, out error);
        }

        private bool TryReloadExternalState(DateTime expectedDate, string expectedRoundId, out string error)
        {
            error = null;
            DateTime today = _clock.Now.Date;
            DateTime compareDate = expectedDate != default(DateTime) ? expectedDate.Date : today;
            ExternalStateLoadDelegate strict = StrictExternalStateLoader;
            if (strict != null)
            {
                InspectionProgressSnapshot snap;
                string loadErr;
                if (!strict(out snap, out loadErr))
                {
                    error = "读取最新巡检进度失败（已拒写保护原文件）：" + (loadErr ?? "未知错误");
                    return false;
                }
                if (snap != null)
                {
                    if (snap.Date != default(DateTime) && snap.Date.Date < compareDate)
                    {
                        // P0-02：跨日后绝不把昨日记录重载回今日协调器！
                        _records.Clear();
                        _lastCorrectable = null;
                        return true;
                    }
                    if (snap.Date != default(DateTime) && snap.Date.Date > compareDate)
                    {
                        error = "巡检日期已在其他会话切换（" + snap.Date.ToString("yyyy-MM-dd") + "），已拒绝写入图片。";
                        return false;
                    }
                    if (snap.Date != default(DateTime) && snap.Date.Date > today)
                    {
                        error = "巡检进度日期（" + snap.Date.ToString("yyyy-MM-dd") + "）晚于当前系统日期，已拒绝覆盖。";
                        return false;
                    }
                    if (!string.IsNullOrWhiteSpace(expectedRoundId)
                        && !string.IsNullOrWhiteSpace(snap.RoundId)
                        && !string.Equals(snap.RoundId, expectedRoundId, StringComparison.Ordinal))
                    {
                        error = "巡检轮次已在其他会话重置或切换，已拒绝写入图片，请刷新后再操作。";
                        return false;
                    }
                    LoadRecords(snap.CaptureRecords, snap.Revision);
                }
                return true;
            }
            Func<InspectionProgressSnapshot> loader = ExternalStateLoader;
            if (loader != null)
            {
                InspectionProgressSnapshot snap = loader();
                if (snap != null)
                {
                    if (snap.Date != default(DateTime) && snap.Date.Date < compareDate)
                    {
                        _records.Clear();
                        _lastCorrectable = null;
                        return true;
                    }
                    if (snap.Date != default(DateTime) && snap.Date.Date > compareDate)
                    {
                        error = "巡检日期已在其他会话切换，已拒绝写入图片。";
                        return false;
                    }
                    if (snap.Date != default(DateTime) && snap.Date.Date > today)
                    {
                        error = "巡检进度日期晚于当前系统日期，已拒绝覆盖。";
                        return false;
                    }
                    if (!string.IsNullOrWhiteSpace(expectedRoundId)
                        && !string.IsNullOrWhiteSpace(snap.RoundId)
                        && !string.Equals(snap.RoundId, expectedRoundId, StringComparison.Ordinal))
                    {
                        error = "巡检轮次已在其他会话重置或切换，已拒绝写入图片，请刷新后再操作。";
                        return false;
                    }
                    LoadRecords(snap.CaptureRecords, snap.Revision);
                }
            }
            return true;
        }
    }
}
