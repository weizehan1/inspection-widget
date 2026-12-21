using System;
using System.Collections.Generic;
using InspectionWidget.Capture;
using InspectionWidget.Config;
using InspectionWidget.Storage;

namespace InspectionWidget.Planning
{
    /// <summary>
    /// 主面板与今日巡检计划的纯状态协调层：把点击设备、选窗取消/失败、
    /// 保存成功、显示过滤（隐藏已点过 / 查看已点过）、恢复未点、跨日重置、
    /// 设置生效（改名/合并/导入替换/取消）以及完成弹窗单次声明收敛为一处，
    /// 供 MainForm 调用并可直接在无窗体环境单测。
    /// </summary>
    public sealed class InspectionSessionController
    {
        private readonly IClock _clock;
        private readonly PanelStateMachine _stateMachine;
        private readonly InspectionProgressStore _progressStore;
        private readonly InspectionFolderNavigator _folderNavigator;
        private readonly InspectionPlan _plan;
        private AppConfig _config;
        private bool _showVisitedOverride;
        private string _progressProtectError;
        private string _progressSaveError;
        private bool _progressHasConflict;
        private string _migrationWarning;
        private string _v1BackupPath;
        private bool _pendingRolloverUiRefresh;
        private CaptureCoordinator _coordinator;
        private readonly object _snapshotCacheLock = new object();
        private InspectionProgressSnapshot _cachedPreflightBaseSnapshot;

        private void UpdatePreflightBaseSnapshot(InspectionProgressSnapshot snap)
        {
            if (snap == null) return;
            InspectionProgressSnapshot clone = CloneSnapshotSameDay(snap);
            lock (_snapshotCacheLock)
            {
                _cachedPreflightBaseSnapshot = clone;
            }
        }

        public InspectionProgressSnapshot GetCachedSnapshotCopy()
        {
            lock (_snapshotCacheLock)
            {
                return _cachedPreflightBaseSnapshot != null
                    ? CloneSnapshotSameDay(_cachedPreflightBaseSnapshot)
                    : null;
            }
        }

        public void SyncPreflightBaseSnapshotFromPlan()
        {
            UpdatePreflightBaseSnapshot(_plan.CreateSnapshot());
        }

        /// <summary>当重置本轮、跨日换轮、重载或替换设备清单时触发，供主窗体立即失效回看条、Ctrl+Z 目标与敏感缩略图缓存。</summary>
        public event Action StateInvalidated;

        public string MigrationWarning
        {
            get { return _migrationWarning; }
        }

        public string V1BackupPath
        {
            get { return _v1BackupPath; }
        }

        public CaptureCoordinator Coordinator
        {
            get { return _coordinator; }
        }

        public void AttachCoordinator(CaptureCoordinator coordinator)
        {
            _coordinator = coordinator;
            if (_coordinator != null)
            {
                _coordinator.ActiveRootPath = _config != null ? _config.RootPath : null;
                if (_progressStore != null && _coordinator.TransactionStore != null)
                {
                    _coordinator.TransactionStore.SharedProgressLockDirectory =
                        System.IO.Path.GetDirectoryName(_progressStore.Path);
                }
                InspectionProgressSnapshot currentSnap = _plan.CreateSnapshot();
                UpdatePreflightBaseSnapshot(currentSnap);
                _coordinator.LoadRecords(currentSnap.CaptureRecords, currentSnap.Revision);
                if (_progressStore != null)
                {
                    _coordinator.StrictExternalStateLoader = delegate(out InspectionProgressSnapshot snap, out string err)
                    {
                        return _progressStore.TryLoad(out snap, out err);
                    };
                    _coordinator.ExternalStateLoader = null;
                }
                _coordinator.PreflightProgressSizeCheck = delegate(CaptureRecord candidate)
                {
                    return PreflightSnapshotSizeWithRecord(candidate);
                };
                _coordinator.PreflightFullSnapshotCheck = delegate(CaptureRecord candidate, string rootPath, bool isRecapture, DateTime date, string roundId)
                {
                    return PreflightFullSnapshotSize(candidate, rootPath, isRecapture, date, roundId);
                };
            }
        }

        public bool TryReloadLatestRecords(out List<CaptureRecord> records, out string error)
        {
            records = null;
            error = null;
            if (_progressStore == null)
            {
                records = _coordinator != null ? _coordinator.ExportRecords() : new List<CaptureRecord>(_plan.CaptureRecords);
                return true;
            }
            InspectionProgressSnapshot snap;
            if (!_progressStore.TryLoad(out snap, out error))
                return false;
            if (snap == null)
            {
                records = new List<CaptureRecord>();
                return true;
            }
            records = snap.CaptureRecords != null ? new List<CaptureRecord>(snap.CaptureRecords) : new List<CaptureRecord>();
            return true;
        }

        public string PreflightSnapshotSizeWithRecord(CaptureRecord candidate)
        {
            if (candidate == null) return null;
            string rootPath = _config != null ? _config.RootPath : null;
            InspectionProgressSnapshot cached = GetCachedSnapshotCopy();
            DateTime date = cached != null && cached.Date != default(DateTime) ? cached.Date : _clock.Now.Date;
            string roundId = !string.IsNullOrWhiteSpace(candidate.RoundId)
                ? candidate.RoundId
                : (cached != null ? cached.RoundId : null);
            return PreflightFullSnapshotSize(candidate, rootPath, !string.IsNullOrEmpty(candidate.PreviousCaptureId), date, roundId);
        }

        /// <summary>
        /// P0-02 精确写前 1 MiB 预检：使用最新权威磁盘快照叠加本次完整最终变更
        /// （含最终相对/绝对路径、勾选列表、归档旧记录、LatestCaptureByDevice、真实操作号与保守上界 FileIdentity）。
        /// </summary>
        public string PreflightFullSnapshotSize(
            CaptureRecord candidate,
            string rootPath,
            bool isRecapture,
            DateTime date,
            string roundId)
        {
            if (candidate == null) return null;
            InspectionProgressSnapshot snap = null;
            if (_progressStore != null)
            {
                InspectionProgressSnapshot diskSnap;
                string loadErr;
                if (!_progressStore.TryLoad(out diskSnap, out loadErr))
                    return loadErr ?? "无法读取巡检进度以执行写前容量预检。";
                if (diskSnap != null)
                {
                    if (diskSnap.Date.Date > date.Date)
                        return "巡检日期已在其他会话切换，请刷新后再操作。";
                    if (diskSnap.Date.Date == date.Date
                        && !string.IsNullOrWhiteSpace(roundId)
                        && !string.IsNullOrWhiteSpace(diskSnap.RoundId)
                        && !string.Equals(diskSnap.RoundId, roundId, StringComparison.Ordinal))
                    {
                        return "巡检轮次已在其他会话重置或切换，请刷新后再操作。";
                    }
                    if (diskSnap.Date.Date == date.Date)
                        snap = diskSnap;
                }
            }
            if (snap == null)
            {
                InspectionProgressSnapshot cached = GetCachedSnapshotCopy();
                snap = cached != null
                    ? CloneSnapshotSameDay(cached)
                    : CloneSnapshotForFreshDay(null, date, roundId);
            }

            if (snap.Date.Date != date.Date)
            {
                if (string.IsNullOrWhiteSpace(roundId))
                    return "缺少巡检轮次标识（RoundId），已拒绝跨日写前预检。";
                snap.Date = date.Date;
                snap.RoundId = roundId;
                snap.VisitedDevices = new List<string>();
                snap.SavedPaths = new List<string>();
                snap.CaptureRecords = new List<CaptureRecord>();
                snap.LatestCaptureByDevice = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                snap.CompletionPrompted = false;
                snap.CompletionPending = false;
            }
            if (snap.CaptureRecords == null) snap.CaptureRecords = new List<CaptureRecord>();
            if (snap.VisitedDevices == null) snap.VisitedDevices = new List<string>();
            if (snap.SavedPaths == null) snap.SavedPaths = new List<string>();
            if (snap.LatestCaptureByDevice == null)
                snap.LatestCaptureByDevice = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (snap.DeviceIds == null)
                snap.DeviceIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // 模拟提交时同设备同轮旧活动记录归档（"Active" -> "Replaced"，字节数增加）
            for (int i = 0; i < snap.CaptureRecords.Count; i++)
            {
                CaptureRecord old = snap.CaptureRecords[i];
                if (old == null) continue;
                bool matchRecap = isRecapture && !string.IsNullOrEmpty(candidate.PreviousCaptureId)
                    && string.Equals(old.CaptureId, candidate.PreviousCaptureId, StringComparison.Ordinal);
                bool matchNewSameDev = !isRecapture && !string.IsNullOrEmpty(candidate.DeviceId)
                    && string.Equals(old.DeviceId, candidate.DeviceId, StringComparison.Ordinal)
                    && (old.Status == CaptureRecordStatus.Active || old.Status == CaptureRecordStatus.Staged)
                    && (string.IsNullOrEmpty(roundId) || string.IsNullOrEmpty(old.RoundId)
                        || string.Equals(old.RoundId, roundId, StringComparison.Ordinal));
                if (matchRecap || matchNewSameDev)
                    old.Status = CaptureRecordStatus.Replaced;
            }

            CaptureRecord probeRec = candidate.Clone();
            if (string.IsNullOrEmpty(probeRec.FileIdentity))
                probeRec.FileIdentity = "ffffffff:ffffffffffffffff";
            snap.CaptureRecords.Add(probeRec);

            if (!string.IsNullOrEmpty(probeRec.DeviceId))
                snap.LatestCaptureByDevice[probeRec.DeviceId] = probeRec.CaptureId;
            if (!string.IsNullOrWhiteSpace(probeRec.DeviceName) && !string.IsNullOrEmpty(probeRec.DeviceId)
                && !snap.DeviceIds.ContainsKey(probeRec.DeviceName))
                snap.DeviceIds[probeRec.DeviceName] = probeRec.DeviceId;

            if (!isRecapture && !probeRec.IsStaged && PlanModeEnabled && !string.IsNullOrWhiteSpace(probeRec.DeviceName))
            {
                bool hasVisited = false;
                for (int i = 0; i < snap.VisitedDevices.Count; i++)
                {
                    if (string.Equals(snap.VisitedDevices[i], probeRec.DeviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        hasVisited = true;
                        break;
                    }
                }
                if (!hasVisited) snap.VisitedDevices.Add(probeRec.DeviceName);
            }
            if (!isRecapture && !string.IsNullOrWhiteSpace(rootPath) && !string.IsNullOrWhiteSpace(probeRec.RelativePath))
            {
                string fullCommitted = System.IO.Path.Combine(rootPath, probeRec.RelativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
                bool hasPath = false;
                for (int i = 0; i < snap.SavedPaths.Count; i++)
                {
                    if (string.Equals(snap.SavedPaths[i], fullCommitted, StringComparison.OrdinalIgnoreCase))
                    {
                        hasPath = true;
                        break;
                    }
                }
                if (!hasPath) snap.SavedPaths.Add(fullCommitted);
            }

            snap.LastOperationId = !string.IsNullOrEmpty(probeRec.OperationId)
                ? probeRec.OperationId
                : (isRecapture ? "recap-00000000" : "op-00000000");
            snap.Revision = Math.Max(snap.Revision + 1, probeRec.Revision);
            if (snap.Devices != null && snap.Devices.Count > 0 && snap.VisitedDevices.Count >= snap.Devices.Count && !snap.CompletionPrompted)
                snap.CompletionPending = true;

            byte[] ignoredBytes;
            string err;
            if (!InspectionProgressStore.TryPreflightSerialize(snap, out ignoredBytes, out err))
                return err;
            return null;
        }

        public bool PersistCoordinatorState(string lastOperationId, out string error)
        {
            error = null;
            if (_coordinator != null)
                _plan.SyncCaptureRecords(_coordinator.ExportRecords(), _coordinator.Revision, lastOperationId);
            SaveProgress(out error);
            return string.IsNullOrEmpty(error);
        }

        /// <summary>在调用方已持目录锁的情况下保存已构造的独立快照（仍统一获取规范进度目录锁以保障多根共享互斥）。</summary>
        public bool SavePreparedSnapshotLocked(InspectionProgressSnapshot snapshot, out string error)
        {
            error = null;
            if (IsProgressProtected)
            {
                error = _progressProtectError;
                return false;
            }
            if (_progressStore == null)
                return true;

            string rootPath = _config != null ? _config.RootPath : null;
            string metaDir = System.IO.Path.GetDirectoryName(_progressStore.Path);
            CaptureDirectoryLock dirLock;
            string lockErr;
            if (!CaptureDirectoryLock.TryAcquireAll(new[] { rootPath, metaDir }, CaptureDirectoryLock.DefaultTimeout, out dirLock, out lockErr))
            {
                _progressSaveError = lockErr;
                error = lockErr;
                return false;
            }
            using (dirLock)
            {
                if (_progressStore.TrySave(snapshot, out error))
                {
                    _progressSaveError = null;
                    _progressHasConflict = false;
                    return true;
                }
                _progressSaveError = error ?? "写入巡检进度失败。";
                _progressHasConflict = false;
                error = _progressSaveError;
                return false;
            }
        }

        /// <summary>
        /// P0-04 / P0-05 后台事务提交进度统一入口（不读取也不修改 UI 线程共享 Plan）：
        /// 统一加锁 → 锁内严格复读权威磁盘快照 → 校验 Date/RoundId 冲突 → 合并写入 → 返回权威快照供 UI 直接应用（零二次加 Revision）。
        /// </summary>
        public bool TryCommitPreparedCaptureLocked(
            InspectionProgressSnapshot uiBaseSnapshot,
            CaptureRecord committedRecord,
            List<CaptureRecord> coordinatorRecords,
            DateTime requestDate,
            string requestRoundId,
            string deviceName,
            string fullPath,
            bool markVisited,
            bool isRecapture,
            out InspectionProgressSnapshot savedSnapshot,
            out string error)
        {
            savedSnapshot = null;
            error = null;
            if (IsProgressProtected)
            {
                error = _progressProtectError;
                return false;
            }
            if (_progressStore == null)
            {
                savedSnapshot = uiBaseSnapshot;
                return true;
            }

            string rootPath = _config != null ? _config.RootPath : null;
            string metaDir = System.IO.Path.GetDirectoryName(_progressStore.Path);
            CaptureDirectoryLock dirLock;
            string lockErr;
            if (!CaptureDirectoryLock.TryAcquireAll(new[] { rootPath, metaDir }, CaptureDirectoryLock.DefaultTimeout, out dirLock, out lockErr))
            {
                _progressSaveError = lockErr;
                error = lockErr;
                return false;
            }

            using (dirLock)
            {
                InspectionProgressSnapshot diskSnap;
                string loadErr;
                if (!_progressStore.TryLoad(out diskSnap, out loadErr))
                {
                    _progressProtectError = loadErr ?? "巡检进度读取失败，已拒绝写入以保护原文件。";
                    error = _progressProtectError;
                    return false;
                }

                InspectionProgressSnapshot baseSnap;
                int prevDiskRev = 0;
                if (diskSnap != null)
                {
                    if (diskSnap.Date.Date > requestDate.Date)
                    {
                        error = "巡检日期已在其他会话切换，请刷新后再操作。";
                        _progressSaveError = error;
                        _progressHasConflict = true;
                        return false;
                    }
                    if (diskSnap.Date.Date == requestDate.Date)
                    {
                        if (!string.IsNullOrWhiteSpace(requestRoundId)
                            && !string.IsNullOrWhiteSpace(diskSnap.RoundId)
                            && !string.Equals(diskSnap.RoundId, requestRoundId, StringComparison.Ordinal))
                        {
                            error = "巡检轮次已在其他会话重置或切换，请刷新后再操作。";
                            _progressSaveError = error;
                            _progressHasConflict = true;
                            return false;
                        }
                        baseSnap = diskSnap;
                        prevDiskRev = Math.Max(0, diskSnap.Revision);
                    }
                    else
                    {
                        // 磁盘仍是昨日有效进度：绝不回流昨日记录，基于当日新轮快照保存
                        baseSnap = CloneSnapshotForFreshDay(uiBaseSnapshot, requestDate, requestRoundId);
                    }
                }
                else
                {
                    baseSnap = uiBaseSnapshot != null
                        ? CloneSnapshotSameDay(uiBaseSnapshot)
                        : CloneSnapshotForFreshDay(null, requestDate, requestRoundId);
                }

                if (baseSnap.VisitedDevices == null) baseSnap.VisitedDevices = new List<string>();
                if (baseSnap.SavedPaths == null) baseSnap.SavedPaths = new List<string>();
                if (baseSnap.DeviceIds == null) baseSnap.DeviceIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                bool wasComplete = IsSnapshotComplete(baseSnap);
                if (!isRecapture && markVisited && !string.IsNullOrWhiteSpace(deviceName))
                {
                    if (!ContainsIgnoreCase(baseSnap.VisitedDevices, deviceName))
                        baseSnap.VisitedDevices.Add(deviceName);
                }
                if (!isRecapture && !string.IsNullOrWhiteSpace(fullPath))
                {
                    if (!ContainsIgnoreCase(baseSnap.SavedPaths, fullPath))
                        baseSnap.SavedPaths.Add(fullPath);
                }
                if (committedRecord != null && !string.IsNullOrWhiteSpace(committedRecord.DeviceName)
                    && !string.IsNullOrWhiteSpace(committedRecord.DeviceId))
                {
                    baseSnap.DeviceIds[committedRecord.DeviceName] = committedRecord.DeviceId;
                }

                // 合并记录（保留磁盘已有其他设备记录，并应用协调器最新状态）
                var merged = new List<CaptureRecord>();
                if (coordinatorRecords != null)
                {
                    for (int i = 0; i < coordinatorRecords.Count; i++)
                    {
                        if (coordinatorRecords[i] != null)
                            merged.Add(coordinatorRecords[i].Clone());
                    }
                }
                else if (baseSnap.CaptureRecords != null)
                {
                    for (int i = 0; i < baseSnap.CaptureRecords.Count; i++)
                    {
                        if (baseSnap.CaptureRecords[i] != null)
                            merged.Add(baseSnap.CaptureRecords[i].Clone());
                    }
                }
                baseSnap.CaptureRecords = merged;
                var latest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < merged.Count; i++)
                {
                    CaptureRecord r = merged[i];
                    if ((r.Status == CaptureRecordStatus.Active || r.Status == CaptureRecordStatus.Staged)
                        && !string.IsNullOrWhiteSpace(r.DeviceId))
                        latest[r.DeviceId] = r.CaptureId;
                }
                baseSnap.LatestCaptureByDevice = latest;

                int targetRev = committedRecord != null ? committedRecord.Revision : baseSnap.Revision;
                baseSnap.Revision = Math.Max(prevDiskRev + 1, targetRev);
                if (committedRecord != null && !string.IsNullOrWhiteSpace(committedRecord.OperationId))
                    baseSnap.LastOperationId = committedRecord.OperationId;
                if (!wasComplete && IsSnapshotComplete(baseSnap) && !baseSnap.CompletionPrompted)
                    baseSnap.CompletionPending = true;

                if (_progressStore.TrySave(baseSnap, out error))
                {
                    _progressSaveError = null;
                    _progressHasConflict = false;
                    UpdatePreflightBaseSnapshot(baseSnap);
                    savedSnapshot = baseSnap;
                    return true;
                }
                _progressSaveError = error ?? "写入巡检进度失败。";
                _progressHasConflict = false;
                error = _progressSaveError;
                return false;
            }
        }

        /// <summary>在调用方已持目录锁的情况下保存 withdraw/restore 后的权威快照并返回。</summary>
        public bool TryCommitWithdrawOrRestoreLocked(
            string deviceName,
            bool markVisited,
            CaptureRecord updatedRecord,
            List<CaptureRecord> coordinatorRecords,
            out InspectionProgressSnapshot savedSnapshot,
            out string error)
        {
            savedSnapshot = null;
            error = null;
            if (IsProgressProtected)
            {
                error = _progressProtectError;
                return false;
            }
            if (_progressStore == null)
            {
                savedSnapshot = _plan.CreateSnapshot();
                return true;
            }

            string rootPath = _config != null ? _config.RootPath : null;
            string metaDir = System.IO.Path.GetDirectoryName(_progressStore.Path);
            CaptureDirectoryLock dirLock;
            string lockErr;
            if (!CaptureDirectoryLock.TryAcquireAll(new[] { rootPath, metaDir }, CaptureDirectoryLock.DefaultTimeout, out dirLock, out lockErr))
            {
                _progressSaveError = lockErr;
                error = lockErr;
                return false;
            }

            using (dirLock)
            {
                InspectionProgressSnapshot diskSnap;
                string loadErr;
                if (!_progressStore.TryLoad(out diskSnap, out loadErr))
                {
                    _progressProtectError = loadErr ?? "巡检进度读取失败，已拒绝写入以保护原文件。";
                    error = _progressProtectError;
                    return false;
                }

                InspectionProgressSnapshot baseSnap = diskSnap != null && diskSnap.Date.Date == _plan.Date.Date
                    ? diskSnap
                    : _plan.CreateSnapshot();
                if (diskSnap != null && diskSnap.Date.Date == _plan.Date.Date
                    && !string.IsNullOrWhiteSpace(_plan.RoundId)
                    && !string.IsNullOrWhiteSpace(diskSnap.RoundId)
                    && !string.Equals(diskSnap.RoundId, _plan.RoundId, StringComparison.Ordinal))
                {
                    error = "巡检轮次已在其他会话重置或切换，请刷新后再操作。";
                    _progressSaveError = error;
                    _progressHasConflict = true;
                    return false;
                }
                int prevDiskRev = diskSnap != null && diskSnap.Date.Date == _plan.Date.Date ? Math.Max(0, diskSnap.Revision) : 0;
                if (baseSnap.VisitedDevices == null) baseSnap.VisitedDevices = new List<string>();
                if (markVisited)
                {
                    if (!string.IsNullOrWhiteSpace(deviceName) && !ContainsIgnoreCase(baseSnap.VisitedDevices, deviceName))
                        baseSnap.VisitedDevices.Add(deviceName);
                }
                else
                {
                    baseSnap.VisitedDevices.RemoveAll(delegate(string v)
                    {
                        return string.Equals(v, deviceName, StringComparison.OrdinalIgnoreCase);
                    });
                    baseSnap.CompletionPending = false;
                }

                var merged = new List<CaptureRecord>();
                if (coordinatorRecords != null)
                {
                    for (int i = 0; i < coordinatorRecords.Count; i++)
                    {
                        if (coordinatorRecords[i] != null)
                            merged.Add(coordinatorRecords[i].Clone());
                    }
                }
                baseSnap.CaptureRecords = merged;
                var latest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < merged.Count; i++)
                {
                    CaptureRecord r = merged[i];
                    if ((r.Status == CaptureRecordStatus.Active || r.Status == CaptureRecordStatus.Staged)
                        && !string.IsNullOrWhiteSpace(r.DeviceId))
                        latest[r.DeviceId] = r.CaptureId;
                }
                baseSnap.LatestCaptureByDevice = latest;
                baseSnap.Revision = Math.Max(prevDiskRev + 1, updatedRecord != null ? updatedRecord.Revision : baseSnap.Revision);
                if (updatedRecord != null && !string.IsNullOrWhiteSpace(updatedRecord.OperationId))
                    baseSnap.LastOperationId = updatedRecord.OperationId;

                if (_progressStore.TrySave(baseSnap, out error))
                {
                    _progressSaveError = null;
                    savedSnapshot = baseSnap;
                    return true;
                }
                _progressSaveError = error ?? "写入巡检进度失败。";
                error = _progressSaveError;
                return false;
            }
        }

        /// <summary>在调用方已持目录锁的情况下保存进度快照（避免重入死锁）。</summary>
        public bool PersistCoordinatorStateLocked(List<CaptureRecord> candidateRecords, int candidateRevision, string lastOperationId, out string error)
        {
            error = null;
            if (IsProgressProtected)
            {
                error = _progressProtectError;
                return false;
            }
            if (_progressStore == null)
                return true;
            InspectionProgressSnapshot snap = _plan.CreateSnapshot();
            snap.CaptureRecords = new List<CaptureRecord>();
            var latest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (candidateRecords != null)
            {
                for (int i = 0; i < candidateRecords.Count; i++)
                {
                    CaptureRecord r = candidateRecords[i];
                    if (r == null) continue;
                    snap.CaptureRecords.Add(r.Clone());
                    if ((r.Status == CaptureRecordStatus.Active || r.Status == CaptureRecordStatus.Staged)
                        && !string.IsNullOrWhiteSpace(r.DeviceId))
                    {
                        latest[r.DeviceId] = r.CaptureId;
                    }
                }
            }
            snap.LatestCaptureByDevice = latest;
            snap.Revision = Math.Max(snap.Revision, candidateRevision);
            if (!string.IsNullOrWhiteSpace(lastOperationId))
                snap.LastOperationId = lastOperationId;

            if (_progressStore.TrySave(snap, out error))
            {
                _progressSaveError = null;
                return true;
            }
            _progressSaveError = error ?? "写入巡检进度失败。";
            error = _progressSaveError;
            return false;
        }

        public InspectionSessionController(
            IClock clock,
            PanelStateMachine stateMachine,
            InspectionProgressStore progressStore,
            AppConfig config)
            : this(clock, stateMachine, progressStore, config, new InspectionFolderNavigator())
        {
        }

        public InspectionSessionController(
            IClock clock,
            PanelStateMachine stateMachine,
            InspectionProgressStore progressStore,
            AppConfig config,
            InspectionFolderNavigator folderNavigator)
        {
            if (clock == null) throw new ArgumentNullException("clock");
            if (stateMachine == null) throw new ArgumentNullException("stateMachine");
            _clock = clock;
            _stateMachine = stateMachine;
            _progressStore = progressStore;
            _folderNavigator = folderNavigator ?? new InspectionFolderNavigator();
            _config = config ?? AppConfig.CreateDefault();
            if (_config != null) _config.EnsureStableIds();
            _plan = new InspectionPlan(clock, _config.Devices);
            if (_config != null) _plan.SyncDeviceIdsFromBindings(_config.DeviceBindings);

            string initialError;
            LoadProgressFromStore(false, out initialError);
            if (_config != null) _plan.SyncDeviceIdsFromBindings(_config.DeviceBindings);
            UpdatePreflightBaseSnapshot(_plan.CreateSnapshot());
        }

        public bool IsProgressProtected
        {
            get { return !string.IsNullOrEmpty(_progressProtectError); }
        }

        public bool IsProgressConflict
        {
            get { return !IsProgressProtected && _progressHasConflict && !string.IsNullOrEmpty(_progressSaveError); }
        }

        public string ProgressError
        {
            get { return _progressProtectError ?? _progressSaveError; }
        }

        public bool HasProgressError
        {
            get { return !string.IsNullOrEmpty(ProgressError); }
        }

        public bool HasPendingRolloverRefresh
        {
            get { return _pendingRolloverUiRefresh; }
        }

        public bool ConsumePendingRolloverRefresh()
        {
            bool was = _pendingRolloverUiRefresh;
            _pendingRolloverUiRefresh = false;
            return was;
        }

        public bool RetryLoadProgress(out string error)
        {
            bool ok = LoadProgressFromStore(true, out error);
            if (ok)
                _pendingRolloverUiRefresh = true;
            return ok;
        }

        public bool RetrySaveProgress(out string error)
        {
            SaveProgress(out error);
            return string.IsNullOrEmpty(error);
        }

        public bool BackupAndResetProgress(out string backupPath, out string error)
        {
            backupPath = null;
            error = null;
            if (_progressStore != null)
            {
                if (!_progressStore.TryBackupCorruptCopy(out backupPath, out error))
                {
                    // 备份失败时绝不解除保护或覆写原损坏文件。
                    _progressProtectError = "进度损坏且备份失败（未覆盖原文件）：" + (error ?? "未知错误");
                    error = _progressProtectError;
                    return false;
                }
            }

            _progressProtectError = null;
            _progressSaveError = null;
            _progressHasConflict = false;
            _showVisitedOverride = false;
            _plan.ResetRound();
            _plan.ReconcileDevices(_config != null ? _config.Devices : null);
            if (_config != null) _plan.SyncDeviceIdsFromBindings(_config.DeviceBindings);
            SyncCoordinatorAndNotifyInvalidated();
            _pendingRolloverUiRefresh = true;
            SaveProgress(out error, true);
            return string.IsNullOrEmpty(error);
        }

        public InspectionPlan Plan
        {
            get { return _plan; }
        }

        public bool ShowVisitedOverride
        {
            get { return _showVisitedOverride; }
        }

        public bool PlanModeEnabled
        {
            get { return _config != null && _config.PlanModeEnabled; }
        }

        public bool HideVisitedDevices
        {
            get { return _config == null || _config.HideVisitedDevices; }
        }

        public DeviceDisplaySnapshot BuildDeviceDisplay()
        {
            bool rolled;
            EnsureCurrentDayResetIfRolled(out rolled);
            return InspectionDeviceDisplayFilter.Build(
                _plan,
                _config != null ? _config.Devices : null,
                PlanModeEnabled,
                HideVisitedDevices,
                _showVisitedOverride);
        }

        public bool ToggleShowVisited()
        {
            _showVisitedOverride = !_showVisitedOverride;
            return _showVisitedOverride;
        }

        public void SetShowVisitedOverride(bool value)
        {
            _showVisitedOverride = value;
        }

        public void SetPlanModeEnabled(bool enabled)
        {
            if (_config != null)
                _config.PlanModeEnabled = enabled;
            bool rolled;
            EnsureCurrentDayResetIfRolled(out rolled);
            _plan.ReconcileDevices(_config != null ? _config.Devices : null);
        }

        public bool TrySelectDevice(
            string device,
            out InspectionPlanToken capturedToken,
            out string progressSaveError)
        {
            capturedToken = default(InspectionPlanToken);
            progressSaveError = null;
            bool rolled;
            EnsureCurrentDayResetIfRolled(out rolled);
            InspectionPlanToken token = _plan.CurrentToken;
            if (!_stateMachine.SelectDevice(device))
                return false;

            if (_stateMachine.State == PanelState.Waiting)
            {
                capturedToken = token;
                if (HasProgressError)
                    progressSaveError = ProgressError;
            }
            return true;
        }

        public bool RecordSaveSucceeded(
            string fullPath,
            InspectionPlanToken token,
            out string progressSaveError)
        {
            return RecordSaveSucceeded(null, fullPath, token, out progressSaveError);
        }

        public bool RecordSaveSucceeded(
            string device,
            string fullPath,
            InspectionPlanToken token,
            out string progressSaveError)
        {
            progressSaveError = null;
            bool rolled;
            EnsureCurrentDayResetIfRolled(out rolled);
            if (string.IsNullOrWhiteSpace(fullPath))
                return false;
            bool changed = false;
            bool ok = ExecuteLockedProgressMutation(delegate(InspectionPlan work, out string err)
            {
                err = null;
                bool marked = !string.IsNullOrWhiteSpace(device)
                    && PlanModeEnabled
                    && work.MarkVisited(device, token);
                bool recordedPath = work.RecordSavedPath(fullPath, token);
                changed = marked || recordedPath;
                return changed;
            }, false, false, false, out progressSaveError);
            if (!ok)
            {
                // 截图文件本身已落盘：若进度文件受保护或落盘失败，绝不覆盖磁盘原件，
                // 仅在内存保留已保存路径/勾选并暴露错误提示供用户恢复。
                bool markedMem = !string.IsNullOrWhiteSpace(device)
                    && PlanModeEnabled
                    && _plan.MarkVisited(device, token);
                bool recordedMem = _plan.RecordSavedPath(fullPath, token);
                if (string.IsNullOrEmpty(progressSaveError) && HasProgressError)
                    progressSaveError = ProgressError;
                return markedMem || recordedMem;
            }
            return changed;
        }

        public bool UnmarkDevice(string device, out string progressSaveError)
        {
            progressSaveError = null;
            if (IsProgressProtected)
            {
                progressSaveError = _progressProtectError;
                return false;
            }
            bool rolled;
            EnsureCurrentDayResetIfRolled(out rolled);
            bool didUnmark = false;
            bool ok = ExecuteLockedProgressMutation(delegate(InspectionPlan work, out string err)
            {
                err = null;
                bool wasVisited = work.IsVisited(device);
                work.Unmark(device);
                if (wasVisited && !work.IsVisited(device))
                {
                    didUnmark = true;
                    return true;
                }
                return false;
            }, false, false, false, out progressSaveError);
            return ok && didUnmark;
        }

        public void ResetRound(out string progressSaveError)
        {
            progressSaveError = null;
            if (IsProgressProtected)
            {
                progressSaveError = _progressProtectError;
                return;
            }
            bool rolled;
            EnsureCurrentDayResetIfRolled(out rolled);
            bool ok = ExecuteLockedProgressMutation(delegate(InspectionPlan work, out string err)
            {
                err = null;
                work.ResetRound();
                return true;
            }, true, false, true, out progressSaveError);
            if (ok)
                _showVisitedOverride = false;
        }

        public void ApplySavedConfig(
            AppConfig savedConfig,
            IReadOnlyList<DeviceRenameRecord> renames,
            bool importReplacedDevices,
            out string progressSaveError)
        {
            progressSaveError = null;
            _config = savedConfig ?? AppConfig.CreateDefault();
            _config.EnsureStableIds();
            if (_coordinator != null)
                _coordinator.ActiveRootPath = _config.RootPath;
            bool rolled;
            EnsureCurrentDayResetIfRolled(out rolled);
            bool ok = ExecuteLockedProgressMutation(delegate(InspectionPlan work, out string err)
            {
                err = null;
                if (importReplacedDevices)
                    work.ReplaceDevices(_config.Devices);
                else
                    work.ReconcileWithRenames(_config.Devices, renames);
                work.SyncDeviceIdsFromBindings(_config.DeviceBindings);
                return true;
            }, importReplacedDevices, false, importReplacedDevices, out progressSaveError);
            if (ok && importReplacedDevices)
                _showVisitedOverride = false;
            if (!HideVisitedDevices)
                _showVisitedOverride = false;
        }

        public void ReloadConfig(AppConfig nextConfig, out string progressSaveError)
        {
            progressSaveError = null;
            _config = nextConfig ?? AppConfig.CreateDefault();
            _config.EnsureStableIds();
            if (_coordinator != null)
                _coordinator.ActiveRootPath = _config.RootPath;
            bool rolled;
            EnsureCurrentDayResetIfRolled(out rolled);
            ExecuteLockedProgressMutation(delegate(InspectionPlan work, out string err)
            {
                err = null;
                work.ReconcileDevices(_config.Devices);
                work.SyncDeviceIdsFromBindings(_config.DeviceBindings);
                return true;
            }, false, false, false, out progressSaveError);
            if (!HideVisitedDevices)
                _showVisitedOverride = false;
        }

        public bool EnsureCurrentDayResetIfRolled(out bool dayRolled)
        {
            DateTime prevDate = _plan.Date;
            _plan.EnsureCurrentDay();
            dayRolled = _plan.Date != prevDate;
            if (dayRolled)
            {
                _showVisitedOverride = false;
                _pendingRolloverUiRefresh = true;
                SyncCoordinatorAndNotifyInvalidated();
            }
            return dayRolled;
        }

        public bool TryClaimCompletionPrompt(
            bool saveInFlight,
            bool settingsDialogOpen,
            bool panelHidden,
            out string progressSaveError)
        {
            return TryClaimCompletionPrompt(
                saveInFlight,
                settingsDialogOpen,
                panelHidden,
                true,
                out progressSaveError);
        }

        public bool TryClaimCompletionPrompt(
            bool saveInFlight,
            bool settingsDialogOpen,
            bool hiddenForCapture,
            bool panelVisible,
            out string progressSaveError)
        {
            progressSaveError = null;
            if (!PlanModeEnabled || saveInFlight || settingsDialogOpen || hiddenForCapture || !panelVisible)
                return false;
            if (_stateMachine.State != PanelState.Idle)
                return false;
            bool rolled;
            EnsureCurrentDayResetIfRolled(out rolled);
            bool claimed = false;
            bool ok = ExecuteLockedProgressMutation(delegate(InspectionPlan work, out string err)
            {
                err = null;
                claimed = work.TryClaimCompletionPrompt(false);
                return claimed;
            }, false, false, false, out progressSaveError);
            if (!ok && claimed)
            {
                // 若“不再重复提醒”未能落盘，仍允许当前会话展示一次完成提示并暴露警告（重启后可再提示）
                _plan.TryClaimCompletionPrompt(false);
                if (string.IsNullOrEmpty(progressSaveError) && HasProgressError)
                    progressSaveError = ProgressError;
                return true;
            }
            return ok && claimed;
        }

        public List<string> ResolveOpenFolders()
        {
            bool rolled;
            EnsureCurrentDayResetIfRolled(out rolled);
            return _folderNavigator.ResolveFolders(
                _config != null ? _config.RootPath : null,
                _config != null ? _config.FolderNamePattern : null,
                _plan.Date,
                _plan.SavedPaths,
                _plan.LegacyExternalPaths);
        }

        private bool LoadProgressFromStore(bool isRetry, out string error)
        {
            error = null;
            if (_progressStore == null)
            {
                _progressProtectError = null;
                _progressSaveError = null;
                _progressHasConflict = false;
                _plan.EnsureCurrentDay();
                return true;
            }

            InspectionProgressSnapshot snapshot;
            string loadError;
            if (!_progressStore.TryLoad(out snapshot, out loadError))
            {
                _progressProtectError = loadError ?? "巡检进度读取失败，已保护原文件。";
                error = _progressProtectError;
                return false;
            }

            if (snapshot == null)
            {
                _progressProtectError = null;
                _progressSaveError = null;
                _progressHasConflict = false;
                if (isRetry)
                {
                    _plan.ResetRound();
                    _plan.ReconcileDevices(_config != null ? _config.Devices : null);
                    _plan.EnsureCurrentDay();
                    SyncCoordinatorAndNotifyInvalidated();
                    UpdatePreflightBaseSnapshot(_plan.CreateSnapshot());
                    return true;
                }
                _plan.EnsureCurrentDay();
                if (_coordinator != null)
                    _coordinator.ClearLastCorrectable();
                UpdatePreflightBaseSnapshot(_plan.CreateSnapshot());
                return true;
            }

            ProgressRestoreStatus status;
            string restoreError;
            if (ProgressMigration.NeedsMigration(snapshot))
            {
                // 先校验 v1 结构合法性，再先耐久备份原件、原子迁移至 v2 并回读核对！
                string preErr;
                ProgressRestoreStatus preStatus;
                // 使用临时副本校验结构与日期
                var probe = new InspectionPlan(new FixedClock(snapshot.Date == default(DateTime) ? DateTime.Now : snapshot.Date), snapshot.Devices);
                if (!probe.RestoreWithStatus(snapshot, out preStatus, out preErr) && preStatus != ProgressRestoreStatus.PreviousDayValid)
                {
                    _progressProtectError = preErr ?? "v1 进度文件结构无效，已进入只读保护模式。";
                    error = _progressProtectError;
                    return false;
                }

                string backupPath;
                string backupErr;
                if (!ProgressMigration.TryBackupV1File(_progressStore.Path, new AtomicConfigWriter(), out backupPath, out backupErr))
                {
                    _progressProtectError = "v1 进度迁移备份失败，已进入只读保护模式（未覆盖原文件）：" + (backupErr ?? "未知错误");
                    error = _progressProtectError;
                    return false;
                }
                _v1BackupPath = backupPath;

                string migWarning;
                InspectionProgressSnapshot migrated = ProgressMigration.MigrateV1ToV2(
                    snapshot,
                    _config != null ? _config.RootPath : null,
                    out migWarning);
                _migrationWarning = migWarning;

                string saveErr;
                if (!_progressStore.TrySave(migrated, out saveErr))
                {
                    _progressProtectError = "v1→v2 迁移写入失败，已进入只读保护模式：" + (saveErr ?? "未知错误");
                    error = _progressProtectError;
                    return false;
                }

                // 回读校验迁移后的 v2 文件
                InspectionProgressSnapshot reloaded;
                string reloadErr;
                if (!_progressStore.TryLoad(out reloaded, out reloadErr)
                    || reloaded == null
                    || reloaded.SchemaVersion != ProgressMigration.V2SchemaVersion
                    || reloaded.Date.Date != migrated.Date.Date
                    || !string.Equals(reloaded.RoundId, migrated.RoundId, StringComparison.Ordinal))
                {
                    _progressProtectError = "v1→v2 迁移后回读校验失败，已进入只读保护模式：" + (reloadErr ?? "版本或标识不一致");
                    error = _progressProtectError;
                    return false;
                }
                snapshot = reloaded;
            }

            if (_plan.RestoreWithStatus(snapshot, out status, out restoreError))
            {
                _progressProtectError = null;
                _progressSaveError = null;
                _progressHasConflict = false;
                _plan.ReconcileDevices(_config != null ? _config.Devices : null);
                _plan.EnsureCurrentDay();
                UpdatePreflightBaseSnapshot(_plan.CreateSnapshot());
                if (_coordinator != null)
                    _coordinator.LoadRecords(_plan.CaptureRecords, _plan.Revision);
                return true;
            }

            if (status == ProgressRestoreStatus.PreviousDayValid)
            {
                // 有效的昨日进度不属于损坏：正常进入今日新轮，不开启写保护。
                _progressProtectError = null;
                _progressSaveError = null;
                _progressHasConflict = false;
                if (isRetry)
                {
                    _plan.ResetRound();
                    _plan.ReconcileDevices(_config != null ? _config.Devices : null);
                    _plan.EnsureCurrentDay();
                    SyncCoordinatorAndNotifyInvalidated();
                    UpdatePreflightBaseSnapshot(_plan.CreateSnapshot());
                    return true;
                }
                _plan.EnsureCurrentDay();
                if (_coordinator != null)
                    _coordinator.ClearLastCorrectable();
                UpdatePreflightBaseSnapshot(_plan.CreateSnapshot());
                return true;
            }

            _progressProtectError = restoreError ?? "巡检进度校验失败，已保护原文件。";
            error = _progressProtectError;
            return false;
        }

        private sealed class FixedClock : IClock
        {
            private readonly DateTime _now;
            public FixedClock(DateTime now) { _now = now; }
            public DateTime Now { get { return _now; } }
        }

        private delegate bool LockedMutationDelegate(InspectionPlan workPlan, out string error);

        private void SyncCoordinatorAndNotifyInvalidated()
        {
            if (_coordinator != null)
            {
                _coordinator.ClearLastCorrectable();
                _coordinator.LoadRecords(_plan.CaptureRecords, _plan.Revision);
            }
            UpdatePreflightBaseSnapshot(_plan.CreateSnapshot());
            Action handler = StateInvalidated;
            if (handler != null)
                handler();
        }

        private static bool ContainsIgnoreCase(List<string> list, string value)
        {
            if (list == null || string.IsNullOrWhiteSpace(value)) return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i], value, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool IsSnapshotComplete(InspectionProgressSnapshot snap)
        {
            if (snap == null || snap.Devices == null || snap.Devices.Count == 0 || snap.VisitedDevices == null)
                return false;
            var set = new HashSet<string>(snap.VisitedDevices, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < snap.Devices.Count; i++)
            {
                if (!set.Contains(snap.Devices[i]))
                    return false;
            }
            return true;
        }

        private static InspectionProgressSnapshot CloneSnapshotSameDay(InspectionProgressSnapshot src)
        {
            if (src == null) return new InspectionProgressSnapshot();
            var probe = new InspectionPlan(new FixedClock(src.Date == default(DateTime) ? DateTime.Now : src.Date), src.Devices);
            probe.ApplyAuthoritativeSnapshot(src);
            return probe.CreateSnapshot();
        }

        private static InspectionProgressSnapshot CloneSnapshotForFreshDay(InspectionProgressSnapshot uiBase, DateTime date, string roundId)
        {
            var snap = new InspectionProgressSnapshot
            {
                SchemaVersion = InspectionPlan.SnapshotSchemaVersion,
                Revision = 1,
                Date = date.Date,
                RoundId = !string.IsNullOrWhiteSpace(roundId) ? roundId : Guid.NewGuid().ToString("N"),
                Devices = uiBase != null && uiBase.Devices != null ? new List<string>(uiBase.Devices) : new List<string>(),
                DeviceIds = uiBase != null && uiBase.DeviceIds != null
                    ? new Dictionary<string, string>(uiBase.DeviceIds, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                VisitedDevices = new List<string>(),
                SavedPaths = new List<string>(),
                CaptureRecords = new List<CaptureRecord>(),
                LatestCaptureByDevice = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                LegacyExternalPaths = new List<string>()
            };
            return snap;
        }

        private static bool AreSnapshotsContentEqual(InspectionProgressSnapshot a, InspectionProgressSnapshot b)
        {
            if (a == null && b == null) return true;
            if (a == null || b == null) return false;
            if (a.Date.Date != b.Date.Date) return false;
            if (!string.Equals(a.RoundId ?? string.Empty, b.RoundId ?? string.Empty, StringComparison.Ordinal)) return false;
            if (!string.Equals(a.LastOperationId ?? string.Empty, b.LastOperationId ?? string.Empty, StringComparison.Ordinal)) return false;
            if (a.CompletionPrompted != b.CompletionPrompted || a.CompletionPending != b.CompletionPending) return false;

            int va = a.VisitedDevices != null ? a.VisitedDevices.Count : 0;
            int vb = b.VisitedDevices != null ? b.VisitedDevices.Count : 0;
            if (va != vb) return false;
            if (va > 0)
            {
                var setA = new HashSet<string>(a.VisitedDevices, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < b.VisitedDevices.Count; i++)
                {
                    if (!setA.Contains(b.VisitedDevices[i]))
                        return false;
                }
            }

            int pa = a.SavedPaths != null ? a.SavedPaths.Count : 0;
            int pb = b.SavedPaths != null ? b.SavedPaths.Count : 0;
            if (pa != pb) return false;
            if (pa > 0)
            {
                var pathSetA = new HashSet<string>(a.SavedPaths, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < b.SavedPaths.Count; i++)
                {
                    if (!pathSetA.Contains(b.SavedPaths[i]))
                        return false;
                }
            }

            int ra = a.CaptureRecords != null ? a.CaptureRecords.Count : 0;
            int rb = b.CaptureRecords != null ? b.CaptureRecords.Count : 0;
            if (ra != rb) return false;
            for (int i = 0; i < ra; i++)
            {
                CaptureRecord ca = a.CaptureRecords[i];
                CaptureRecord cb = b.CaptureRecords[i];
                if (ca == null || cb == null) return false;
                if (!string.Equals(ca.CaptureId, cb.CaptureId, StringComparison.Ordinal)
                    || ca.Status != cb.Status
                    || ca.Ownership != cb.Ownership
                    || ca.Revision != cb.Revision
                    || ca.IsStaged != cb.IsStaged
                    || ca.LengthBytes != cb.LengthBytes
                    || !string.Equals(ca.DeviceId ?? string.Empty, cb.DeviceId ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(ca.DeviceName ?? string.Empty, cb.DeviceName ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(ca.OperationId ?? string.Empty, cb.OperationId ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(ca.RelativePath ?? string.Empty, cb.RelativePath ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(ca.FileIdentity ?? string.Empty, cb.FileIdentity ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(ca.Sha256Hex ?? string.Empty, cb.Sha256Hex ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(ca.PreviousCaptureId ?? string.Empty, cb.PreviousCaptureId ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(ca.WithdrawnBackupRelativePath ?? string.Empty, cb.WithdrawnBackupRelativePath ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(ca.RoundId ?? string.Empty, cb.RoundId ?? string.Empty, StringComparison.Ordinal))
                    return false;
            }
            if (!AreDictionariesEqualIgnoreCase(a.LatestCaptureByDevice, b.LatestCaptureByDevice))
                return false;
            if (!AreDictionariesEqualIgnoreCase(a.DeviceIds, b.DeviceIds))
                return false;
            return true;
        }

        private static bool AreDictionariesEqualIgnoreCase(
            Dictionary<string, string> a,
            Dictionary<string, string> b)
        {
            int ca = a != null ? a.Count : 0;
            int cb = b != null ? b.Count : 0;
            if (ca != cb) return false;
            if (ca == 0) return true;
            foreach (KeyValuePair<string, string> kv in a)
            {
                string other;
                if (!b.TryGetValue(kv.Key, out other))
                    return false;
                if (!string.Equals(kv.Value ?? string.Empty, other ?? string.Empty, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// P0-04 / P0-05 统一加锁 + 锁内复读权威磁盘 + 同修订号内容/操作号冲突合并 + 克隆副本先落盘再原子发布：
        /// - 所有写盘统一先锁规范进度文件目录再与图片根目录按固定字典序加锁；
        /// - 磁盘 Revision 更大、相等但 LastOperationId/内容不同、或日期/轮次变更，均按权威磁盘合并或冲突拒写；
        /// - 落盘失败时原内存 _plan 零脏改！
        /// </summary>
        private bool ExecuteLockedProgressMutation(
            LockedMutationDelegate mutate,
            bool allowRoundChange,
            bool allowOverwriteAfterBackup,
            bool notifyInvalidatedOnSuccess,
            out string error)
        {
            error = null;
            if (IsProgressProtected)
            {
                error = _progressProtectError;
                return false;
            }
            if (_progressStore == null)
            {
                InspectionPlan localWork = _plan.Clone();
                string mErr;
                if (!mutate(localWork, out mErr))
                {
                    error = mErr;
                    return string.IsNullOrEmpty(error);
                }
                InspectionProgressSnapshot localSnap = localWork.CreateSnapshot();
                _plan.ApplyAuthoritativeSnapshot(localSnap);
                if (notifyInvalidatedOnSuccess)
                    SyncCoordinatorAndNotifyInvalidated();
                else if (_coordinator != null)
                    _coordinator.LoadRecords(_plan.CaptureRecords, _plan.Revision);
                return true;
            }

            string rootPath = _config != null ? _config.RootPath : null;
            string metaDir = System.IO.Path.GetDirectoryName(_progressStore.Path);
            string lockScopeRoot = string.IsNullOrWhiteSpace(rootPath) ? metaDir : rootPath;

            CaptureDirectoryLock dirLock;
            string lockErr;
            if (!CaptureDirectoryLock.TryAcquireAll(new[] { lockScopeRoot, metaDir }, CaptureDirectoryLock.DefaultTimeout, out dirLock, out lockErr))
            {
                _progressSaveError = lockErr;
                error = lockErr;
                return false;
            }

            using (dirLock)
            {
                InspectionPlan workPlan = _plan.Clone();
                InspectionProgressSnapshot memSnap = workPlan.CreateSnapshot();
                InspectionProgressSnapshot diskSnap = null;
                bool mergedFromDisk = false;

                if (!allowOverwriteAfterBackup)
                {
                    string loadErr;
                    if (!_progressStore.TryLoad(out diskSnap, out loadErr))
                    {
                        _progressProtectError = loadErr ?? "巡检进度读取失败，已拒绝写入以保护原文件。";
                        error = _progressProtectError;
                        return false;
                    }

                    if (diskSnap != null)
                    {
                        if (diskSnap.Date.Date > workPlan.Date.Date)
                        {
                            error = "巡检日期已在其他会话切换，请刷新后再操作。";
                            _progressSaveError = error;
                            _progressHasConflict = true;
                            return false;
                        }
                        if (diskSnap.Date.Date == workPlan.Date.Date)
                        {
                            bool diffRound = !string.IsNullOrWhiteSpace(workPlan.RoundId)
                                && !string.IsNullOrWhiteSpace(diskSnap.RoundId)
                                && !string.Equals(diskSnap.RoundId, workPlan.RoundId, StringComparison.Ordinal);
                            if (diffRound && !allowRoundChange)
                            {
                                error = "巡检轮次已在其他会话重置或切换，请刷新后再操作。";
                                _progressSaveError = error;
                                _progressHasConflict = true;
                                return false;
                            }
                            bool needMerge = !diffRound && (
                                diskSnap.Revision > memSnap.Revision
                                || (diskSnap.Revision == memSnap.Revision
                                    && (!string.Equals(diskSnap.LastOperationId ?? string.Empty, memSnap.LastOperationId ?? string.Empty, StringComparison.Ordinal)
                                        || !AreSnapshotsContentEqual(diskSnap, memSnap))));
                            if (needMerge)
                            {
                                ProgressRestoreStatus status;
                                string rErr;
                                if (!workPlan.RestoreWithStatus(diskSnap, out status, out rErr))
                                {
                                    _progressProtectError = rErr ?? "最新巡检进度校验失败，已拒绝覆盖。";
                                    error = _progressProtectError;
                                    return false;
                                }
                                workPlan.ReconcileDevices(_config != null ? _config.Devices : null);
                                if (_config != null) workPlan.SyncDeviceIdsFromBindings(_config.DeviceBindings);
                                mergedFromDisk = true;
                            }
                        }
                    }
                }

                string mutErr;
                bool shouldSave = mutate(workPlan, out mutErr);
                if (!string.IsNullOrEmpty(mutErr))
                {
                    error = mutErr;
                    _progressSaveError = error;
                    return false;
                }
                if (!shouldSave)
                {
                    if (mergedFromDisk)
                    {
                        _plan.ApplyAuthoritativeSnapshot(workPlan.CreateSnapshot());
                        if (_coordinator != null)
                            _coordinator.LoadRecords(_plan.CaptureRecords, _plan.Revision);
                    }
                    return true;
                }

                InspectionProgressSnapshot nextSnap = workPlan.CreateSnapshot();
                if (diskSnap != null && diskSnap.Date.Date == nextSnap.Date.Date)
                    nextSnap.Revision = Math.Max(diskSnap.Revision + 1, nextSnap.Revision);
                if (_progressStore.TrySave(nextSnap, out error))
                {
                    _progressSaveError = null;
                    _progressHasConflict = false;
                    _plan.ApplyAuthoritativeSnapshot(nextSnap);
                    UpdatePreflightBaseSnapshot(nextSnap);
                    if (notifyInvalidatedOnSuccess)
                        SyncCoordinatorAndNotifyInvalidated();
                    else if (mergedFromDisk && _coordinator != null)
                        _coordinator.LoadRecords(_plan.CaptureRecords, _plan.Revision);
                    return true;
                }
                _progressSaveError = error ?? "写入巡检进度失败。";
                _progressHasConflict = false;
                error = _progressSaveError;
                return false;
            }
        }

        private void SaveProgress(out string error, bool allowOverwriteAfterBackup = false)
        {
            error = null;
            if (IsProgressProtected)
            {
                error = _progressProtectError;
                return;
            }
            if (_progressStore == null)
                return;

            string rootPath = _config != null ? _config.RootPath : null;
            string metaDir = System.IO.Path.GetDirectoryName(_progressStore.Path);
            string lockScopeRoot = string.IsNullOrWhiteSpace(rootPath) ? metaDir : rootPath;

            CaptureDirectoryLock dirLock;
            string lockErr;
            if (!CaptureDirectoryLock.TryAcquireAll(new[] { lockScopeRoot, metaDir }, CaptureDirectoryLock.DefaultTimeout, out dirLock, out lockErr))
            {
                _progressSaveError = lockErr;
                error = lockErr;
                return;
            }

            using (dirLock)
            {
                InspectionProgressSnapshot snapshot = _plan.CreateSnapshot();
                if (!allowOverwriteAfterBackup)
                {
                    // P0-04：写入前严禁拿旧快照直接覆写磁盘！锁内强制校验 Date/RoundId/Revision/操作号/内容
                    InspectionProgressSnapshot diskSnap;
                    string loadErr;
                    if (!_progressStore.TryLoad(out diskSnap, out loadErr))
                    {
                        _progressProtectError = loadErr ?? "巡检进度已损坏或不可读，已拒绝覆盖原文件。";
                        error = _progressProtectError;
                        return;
                    }
                    if (diskSnap != null)
                    {
                        if (diskSnap.Date.Date > snapshot.Date.Date)
                        {
                            error = "巡检日期已在其他会话切换，已拒绝用旧快照覆盖，请重载最新进度。";
                            _progressSaveError = error;
                            _progressHasConflict = true;
                            return;
                        }
                        if (diskSnap.Date.Date == snapshot.Date.Date)
                        {
                            bool diffRound = !string.IsNullOrWhiteSpace(snapshot.RoundId)
                                && !string.IsNullOrWhiteSpace(diskSnap.RoundId)
                                && !string.Equals(diskSnap.RoundId, snapshot.RoundId, StringComparison.Ordinal);
                            if (diffRound)
                            {
                                error = "巡检轮次已在其他会话重置或切换，已拒绝用旧快照覆盖，请重载最新进度。";
                                _progressSaveError = error;
                                _progressHasConflict = true;
                                return;
                            }
                            bool revBehind = diskSnap.Revision > snapshot.Revision;
                            bool sameRevConflict = diskSnap.Revision == snapshot.Revision
                                && (!string.Equals(diskSnap.LastOperationId ?? string.Empty, snapshot.LastOperationId ?? string.Empty, StringComparison.Ordinal)
                                    || !AreSnapshotsContentEqual(diskSnap, snapshot));
                            if (revBehind || sameRevConflict)
                            {
                                error = "检测到磁盘进度已更新（修订 " + snapshot.Revision + " → " + diskSnap.Revision + "），已拒绝用旧快照覆盖，请重载最新进度。";
                                _progressSaveError = error;
                                _progressHasConflict = true;
                                return;
                            }
                        }
                    }
                }

                if (_progressStore.TrySave(snapshot, out error))
                {
                    _progressSaveError = null;
                    _progressHasConflict = false;
                    UpdatePreflightBaseSnapshot(snapshot);
                }
                else
                {
                    _progressSaveError = error ?? "写入巡检进度失败。";
                    _progressHasConflict = false;
                    error = _progressSaveError;
                }
            }
        }
    }
}
