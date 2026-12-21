using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using InspectionWidget.Config;

namespace InspectionWidget.Storage
{
    public enum CaptureTxOperationType
    {
        NewCapture = 0,
        Recapture = 1,
        Withdraw = 2,
        Restore = 3
    }

    public enum CaptureTxPhase
    {
        Prepared = 0,
        ImageApplied = 1,
        OwnershipRegistered = 2,
        ProgressCommitted = 3,
        Committed = 4,
        RolledBack = 5,
        NeedsReview = 6
    }

    [DataContract]
    public sealed class CaptureTxJournalEntry
    {
        [DataMember(Name = "txId")]
        public string TxId { get; set; }

        [DataMember(Name = "operationType")]
        public CaptureTxOperationType OperationType { get; set; }

        [DataMember(Name = "captureId")]
        public string CaptureId { get; set; }

        [DataMember(Name = "previousCaptureId", EmitDefaultValue = false)]
        public string PreviousCaptureId { get; set; }

        [DataMember(Name = "expectedRevision")]
        public int ExpectedRevision { get; set; }

        [DataMember(Name = "deviceId")]
        public string DeviceId { get; set; }

        [DataMember(Name = "dateKey")]
        public string DateKey { get; set; }

        [DataMember(Name = "rootPath")]
        public string RootPath { get; set; }

        [DataMember(Name = "relativePath")]
        public string RelativePath { get; set; }

        [DataMember(Name = "tempPath", EmitDefaultValue = false)]
        public string TempPath { get; set; }

        [DataMember(Name = "backupPath", EmitDefaultValue = false)]
        public string BackupPath { get; set; }

        [DataMember(Name = "withdrawnBackupRelativePath", EmitDefaultValue = false)]
        public string WithdrawnBackupRelativePath { get; set; }

        [DataMember(Name = "isReplace")]
        public bool IsReplace { get; set; }

        [DataMember(Name = "expectedTargetSha256", EmitDefaultValue = false)]
        public string ExpectedTargetSha256 { get; set; }

        [DataMember(Name = "expectedTargetFileIdentity", EmitDefaultValue = false)]
        public string ExpectedTargetFileIdentity { get; set; }

        [DataMember(Name = "sha256")]
        public string Sha256Hex { get; set; }

        [DataMember(Name = "newFileIdentity", EmitDefaultValue = false)]
        public string NewFileIdentity { get; set; }

        [DataMember(Name = "lengthBytes")]
        public long LengthBytes { get; set; }

        [DataMember(Name = "phase")]
        public CaptureTxPhase Phase { get; set; }

        [DataMember(Name = "updatedUtc")]
        public DateTime UpdatedUtc { get; set; }
    }

    [DataContract]
    public sealed class CaptureFrozenItem
    {
        [DataMember(Name = "txId")]
        public string TxId { get; set; }

        [DataMember(Name = "captureId", EmitDefaultValue = false)]
        public string CaptureId { get; set; }

        [DataMember(Name = "previousCaptureId", EmitDefaultValue = false)]
        public string PreviousCaptureId { get; set; }

        [DataMember(Name = "deviceId", EmitDefaultValue = false)]
        public string DeviceId { get; set; }

        [DataMember(Name = "dateKey", EmitDefaultValue = false)]
        public string DateKey { get; set; }

        [DataMember(Name = "rootPath")]
        public string RootPath { get; set; }

        [DataMember(Name = "relativePath")]
        public string RelativePath { get; set; }

        [DataMember(Name = "reason", EmitDefaultValue = false)]
        public string Reason { get; set; }

        [DataMember(Name = "frozenUtc")]
        public DateTime FrozenUtc { get; set; }
    }

    /// <summary>独立持久化的撤回备份恢复凭证（不随 128 条终态日志窗口裁剪丢失）。</summary>
    [DataContract]
    public sealed class CaptureWithdrawnItem
    {
        [DataMember(Name = "captureId")]
        public string CaptureId { get; set; }

        [DataMember(Name = "deviceId", EmitDefaultValue = false)]
        public string DeviceId { get; set; }

        [DataMember(Name = "dateKey", EmitDefaultValue = false)]
        public string DateKey { get; set; }

        [DataMember(Name = "rootPath")]
        public string RootPath { get; set; }

        [DataMember(Name = "relativePath")]
        public string RelativePath { get; set; }

        [DataMember(Name = "withdrawnBackupRelativePath")]
        public string WithdrawnBackupRelativePath { get; set; }

        [DataMember(Name = "sha256")]
        public string Sha256Hex { get; set; }

        [DataMember(Name = "lengthBytes")]
        public long LengthBytes { get; set; }

        [DataMember(Name = "committedUtc")]
        public DateTime CommittedUtc { get; set; }
    }

    [DataContract]
    public sealed class CaptureTxJournalDoc
    {
        [DataMember(Name = "version")]
        public int Version { get; set; }

        [DataMember(Name = "entries")]
        public List<CaptureTxJournalEntry> Entries { get; set; }

        /// <summary>持久化冻结项清单：保存其他设备 B、重载或日志裁剪均绝不得清除 A 的冻结态。</summary>
        [DataMember(Name = "frozenItems", EmitDefaultValue = false)]
        public List<CaptureFrozenItem> FrozenItems { get; set; }

        /// <summary>独立持久化撤回恢复索引：不随 128 条日志滑动窗口裁剪丢失，仅在原位恢复成功后移除。</summary>
        [DataMember(Name = "withdrawnItems", EmitDefaultValue = false)]
        public List<CaptureWithdrawnItem> WithdrawnItems { get; set; }

        /// <summary>旧账本（roots/default）迁移未完成阻断标记：为 true 时持久拒绝导出、覆盖、撤回与恢复。</summary>
        [DataMember(Name = "legacyMigrationBlocked", EmitDefaultValue = false)]
        public bool LegacyMigrationBlocked { get; set; }

        /// <summary>旧账本事务日志此前不可读/损坏标记：未成功完整读取并迁移前不得因源日志消失而自动解除阻断。</summary>
        [DataMember(Name = "legacyMigrationSourceUnreadable", EmitDefaultValue = false)]
        public bool LegacyMigrationSourceUnreadable { get; set; }

        /// <summary>旧账本迁移阻断原因（仅供界面提示与诊断）。</summary>
        [DataMember(Name = "legacyMigrationBlockedReason", EmitDefaultValue = false)]
        public string LegacyMigrationBlockedReason { get; set; }
    }

    /// <summary>
    /// 事务日志持久化层（P0-05 / P2-01）：
    /// - 严格校验日志路径不含 ADS / 控制字符 / 重解析点；
    /// - 日志损坏、版本非法或字段损坏时直接进入安全冻结（fail-closed），绝不当作空日志覆盖；
    /// - 持久化 FrozenItems 清单，裁剪与无关写入绝不抹除冻结项；
    /// - 原子写入并刷盘，保留未完成项、冻结项与最近 64 条终态记录。
    /// </summary>
    public sealed class CaptureTransactionJournal
    {
        public const int CurrentJournalVersion = 2;
        public const long MaxJournalBytes = 4L * 1024L * 1024L;

        private readonly string _journalPath;
        private readonly AtomicConfigWriter _writer;
        private readonly IFileIdentityInspector _inspector;

        public bool IsFrozen { get; private set; }
        public string FrozenReason { get; private set; }

        public string JournalPath
        {
            get { return _journalPath; }
        }

        public CaptureTransactionJournal(string journalPath, AtomicConfigWriter writer, IFileIdentityInspector inspector)
        {
            if (string.IsNullOrWhiteSpace(journalPath))
                throw new ArgumentException("事务日志路径为空。", "journalPath");
            if (journalPath.IndexOf(':', Environment.OSVersion.Platform == PlatformID.Win32NT ? 2 : 0) >= 0)
                throw new ArgumentException("事务日志路径包含非法冒号或备用数据流。", "journalPath");
            for (int i = 0; i < journalPath.Length; i++)
            {
                if (char.IsControl(journalPath[i]))
                    throw new ArgumentException("事务日志路径包含控制字符。", "journalPath");
            }
            _journalPath = Path.GetFullPath(journalPath);
            _writer = writer ?? new AtomicConfigWriter();
            _inspector = inspector ?? PlatformFileIdentityInspector.Instance;
        }

        public bool TryLoad(out CaptureTxJournalDoc doc, out string error)
        {
            doc = null;
            error = null;

            string dir = Path.GetDirectoryName(_journalPath);
            if (!string.IsNullOrEmpty(dir))
            {
                string reparseErr;
                if (Directory.Exists(dir) && !_inspector.TryCheckPathNoReparse(dir, _journalPath, out reparseErr))
                {
                    Freeze("事务日志路径安全校验失败：" + reparseErr);
                    error = FrozenReason;
                    return false;
                }
            }

            if (!File.Exists(_journalPath))
            {
                if (IsFrozen)
                {
                    error = FrozenReason;
                    return false;
                }
                doc = new CaptureTxJournalDoc
                {
                    Version = CurrentJournalVersion,
                    Entries = new List<CaptureTxJournalEntry>(),
                    FrozenItems = new List<CaptureFrozenItem>(),
                    WithdrawnItems = new List<CaptureWithdrawnItem>()
                };
                return true;
            }

            try
            {
                var fi = new FileInfo(_journalPath);
                if (fi.Length == 0)
                {
                    Freeze("事务日志文件为空（疑似写入中断或损坏），已安全冻结。");
                    error = FrozenReason;
                    return false;
                }
                if (fi.Length > MaxJournalBytes)
                {
                    Freeze("事务日志超过大小上限（4 MiB），已安全冻结。");
                    error = FrozenReason;
                    return false;
                }

                byte[] bytes = File.ReadAllBytes(_journalPath);
                var ser = new DataContractJsonSerializer(typeof(CaptureTxJournalDoc));
                using (var ms = new MemoryStream(bytes, false))
                {
                    var loaded = ser.ReadObject(ms) as CaptureTxJournalDoc;
                    if (loaded == null || loaded.Entries == null)
                    {
                        Freeze("事务日志内容结构无效，已安全冻结，拒绝覆盖。");
                        error = FrozenReason;
                        return false;
                    }
                    if (loaded.Version < 1 || loaded.Version > CurrentJournalVersion)
                    {
                        Freeze("事务日志版本不受支持（" + loaded.Version + "），已安全冻结。");
                        error = FrozenReason;
                        return false;
                    }
                    for (int i = 0; i < loaded.Entries.Count; i++)
                    {
                        CaptureTxJournalEntry e = loaded.Entries[i];
                        if (e == null
                            || string.IsNullOrWhiteSpace(e.TxId)
                            || string.IsNullOrWhiteSpace(e.RootPath)
                            || string.IsNullOrWhiteSpace(e.RelativePath)
                            || e.LengthBytes < 0
                            || e.ExpectedRevision < 0
                            || !Enum.IsDefined(typeof(CaptureTxOperationType), e.OperationType)
                            || !Enum.IsDefined(typeof(CaptureTxPhase), e.Phase))
                        {
                            Freeze("事务日志第 " + (i + 1) + " 条记录结构损坏，已安全冻结。");
                            error = FrozenReason;
                            return false;
                        }
                    }
                    if (loaded.FrozenItems == null)
                    {
                        loaded.FrozenItems = new List<CaptureFrozenItem>();
                    }
                    else
                    {
                        for (int i = 0; i < loaded.FrozenItems.Count; i++)
                        {
                            CaptureFrozenItem f = loaded.FrozenItems[i];
                            if (f == null || string.IsNullOrWhiteSpace(f.RootPath) || string.IsNullOrWhiteSpace(f.RelativePath))
                            {
                                Freeze("事务日志冻结索引第 " + (i + 1) + " 项损坏，已安全冻结。");
                                error = FrozenReason;
                                return false;
                            }
                        }
                    }
                    if (loaded.WithdrawnItems == null)
                    {
                        loaded.WithdrawnItems = new List<CaptureWithdrawnItem>();
                    }
                    else
                    {
                        for (int i = 0; i < loaded.WithdrawnItems.Count; i++)
                        {
                            CaptureWithdrawnItem w = loaded.WithdrawnItems[i];
                            if (w == null
                                || string.IsNullOrWhiteSpace(w.CaptureId)
                                || string.IsNullOrWhiteSpace(w.RootPath)
                                || string.IsNullOrWhiteSpace(w.RelativePath)
                                || string.IsNullOrWhiteSpace(w.WithdrawnBackupRelativePath))
                            {
                                Freeze("事务日志撤回恢复索引第 " + (i + 1) + " 项损坏，已安全冻结。");
                                error = FrozenReason;
                                return false;
                            }
                        }
                    }
                    IsFrozen = false;
                    FrozenReason = null;
                    doc = loaded;
                    return true;
                }
            }
            catch (Exception ex)
            {
                Freeze("事务日志损坏或无法读取（" + ex.Message + "），已安全冻结，拒绝当作空日志覆盖。");
                error = FrozenReason;
                return false;
            }
        }

        public static void EnsureFrozenItem(CaptureTxJournalDoc doc, CaptureTxJournalEntry entry, string reason, DateTime utcNow)
        {
            if (doc == null || entry == null) return;
            if (doc.FrozenItems == null)
                doc.FrozenItems = new List<CaptureFrozenItem>();
            string normRoot = CaptureDirectoryLock.NormalizeScopeKey(entry.RootPath);
            string normRel = (entry.RelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/');
            StringComparison cmp = Environment.OSVersion.Platform == PlatformID.Win32NT
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            for (int i = 0; i < doc.FrozenItems.Count; i++)
            {
                CaptureFrozenItem f = doc.FrozenItems[i];
                if (string.Equals(CaptureDirectoryLock.NormalizeScopeKey(f.RootPath), normRoot, StringComparison.Ordinal)
                    && string.Equals((f.RelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/'), normRel, cmp))
                {
                    if (!string.IsNullOrEmpty(entry.CaptureId)) f.CaptureId = entry.CaptureId;
                    if (!string.IsNullOrEmpty(entry.PreviousCaptureId)) f.PreviousCaptureId = entry.PreviousCaptureId;
                    if (!string.IsNullOrEmpty(reason)) f.Reason = reason;
                    f.TxId = entry.TxId;
                    f.FrozenUtc = utcNow;
                    return;
                }
            }
            doc.FrozenItems.Add(new CaptureFrozenItem
            {
                TxId = entry.TxId,
                CaptureId = entry.CaptureId,
                PreviousCaptureId = entry.PreviousCaptureId,
                DeviceId = entry.DeviceId,
                DateKey = entry.DateKey,
                RootPath = entry.RootPath,
                RelativePath = normRel,
                Reason = reason ?? "事务未完成提交，已冻结待人工核对。",
                FrozenUtc = utcNow
            });
        }

        public static bool IsFrozenFor(CaptureTxJournalDoc doc, string rootPath, string relPath, string captureId)
        {
            if (doc == null) return false;
            string normRoot = CaptureDirectoryLock.NormalizeScopeKey(rootPath);
            string normRel = (relPath ?? string.Empty).Replace('\\', '/').TrimStart('/');
            StringComparison cmp = Environment.OSVersion.Platform == PlatformID.Win32NT
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            if (doc.FrozenItems != null)
            {
                for (int i = 0; i < doc.FrozenItems.Count; i++)
                {
                    CaptureFrozenItem f = doc.FrozenItems[i];
                    if (string.Equals(CaptureDirectoryLock.NormalizeScopeKey(f.RootPath), normRoot, StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrEmpty(normRel)
                            && string.Equals((f.RelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/'), normRel, cmp))
                            return true;
                        if (!string.IsNullOrEmpty(captureId)
                            && (string.Equals(f.CaptureId, captureId, StringComparison.Ordinal)
                                || string.Equals(f.PreviousCaptureId, captureId, StringComparison.Ordinal)))
                            return true;
                    }
                }
            }

            if (doc.Entries != null)
            {
                for (int i = 0; i < doc.Entries.Count; i++)
                {
                    CaptureTxJournalEntry e = doc.Entries[i];
                    if (e.Phase != CaptureTxPhase.NeedsReview) continue;
                    if (string.Equals(CaptureDirectoryLock.NormalizeScopeKey(e.RootPath), normRoot, StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrEmpty(normRel)
                            && string.Equals((e.RelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/'), normRel, cmp))
                            return true;
                        if (!string.IsNullOrEmpty(captureId)
                            && (string.Equals(e.CaptureId, captureId, StringComparison.Ordinal)
                                || string.Equals(e.PreviousCaptureId, captureId, StringComparison.Ordinal)))
                            return true;
                    }
                }
            }
            return false;
        }

        /// <summary>检查当前根目录是否存在尚未终结（非 Committed/RolledBack）的事务条目。</summary>
        public static bool HasUnfinishedTransactionFor(
            CaptureTxJournalDoc doc,
            string rootPath,
            string relPath,
            string captureId,
            out string phaseName)
        {
            phaseName = null;
            if (doc == null || doc.Entries == null || doc.Entries.Count == 0)
                return false;
            string normRoot = CaptureDirectoryLock.NormalizeScopeKey(rootPath);
            string normRel = (relPath ?? string.Empty).Replace('\\', '/').TrimStart('/');
            StringComparison cmp = Environment.OSVersion.Platform == PlatformID.Win32NT
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            for (int i = 0; i < doc.Entries.Count; i++)
            {
                CaptureTxJournalEntry e = doc.Entries[i];
                if (e == null) continue;
                if (e.Phase == CaptureTxPhase.Committed || e.Phase == CaptureTxPhase.RolledBack)
                    continue;
                if (!string.Equals(CaptureDirectoryLock.NormalizeScopeKey(e.RootPath), normRoot, StringComparison.Ordinal))
                    continue;
                bool matchRel = !string.IsNullOrEmpty(normRel)
                    && string.Equals((e.RelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/'), normRel, cmp);
                bool matchId = !string.IsNullOrEmpty(captureId)
                    && (string.Equals(e.CaptureId, captureId, StringComparison.Ordinal)
                        || string.Equals(e.PreviousCaptureId, captureId, StringComparison.Ordinal));
                if (matchRel || matchId)
                {
                    phaseName = e.Phase.ToString();
                    return true;
                }
            }
            return false;
        }

        public bool TrySave(CaptureTxJournalDoc doc, out string error)
        {
            error = null;
            if (doc == null || doc.Entries == null)
            {
                error = "事务日志文档为空。";
                return false;
            }
            if (IsFrozen)
            {
                error = FrozenReason ?? "事务日志处于冻结状态，拒绝写入。";
                return false;
            }

            try
            {
                string dir = Path.GetDirectoryName(_journalPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                doc.Version = CurrentJournalVersion;
                if (doc.FrozenItems == null)
                    doc.FrozenItems = new List<CaptureFrozenItem>();
                if (doc.WithdrawnItems == null)
                    doc.WithdrawnItems = new List<CaptureWithdrawnItem>();

                // 仅保留所有非终态/NeedsReview 记录 + 最近 64 条终态记录；FrozenItems 与 WithdrawnItems 永不裁剪！
                if (doc.Entries.Count > 128)
                {
                    var keep = new List<CaptureTxJournalEntry>();
                    for (int i = 0; i < doc.Entries.Count; i++)
                    {
                        CaptureTxPhase p = doc.Entries[i].Phase;
                        bool terminal = p == CaptureTxPhase.Committed || p == CaptureTxPhase.RolledBack;
                        if (!terminal || i >= doc.Entries.Count - 64)
                            keep.Add(doc.Entries[i]);
                    }
                    doc.Entries = keep;
                }

                byte[] bytes;
                var ser = new DataContractJsonSerializer(typeof(CaptureTxJournalDoc));
                using (var ms = new MemoryStream())
                {
                    ser.WriteObject(ms, doc);
                    bytes = ms.ToArray();
                }

                AtomicWriteResult res = _writer.WriteAllBytes(_journalPath, bytes);
                if (!res.Written)
                {
                    error = res.Error ?? "写入事务日志失败。";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "保存事务日志失败：" + ex.Message;
                return false;
            }
        }

        public static void EnsureWithdrawnItem(CaptureTxJournalDoc doc, CaptureTxJournalEntry entry)
        {
            if (doc == null || entry == null || string.IsNullOrWhiteSpace(entry.CaptureId))
                return;
            if (doc.WithdrawnItems == null)
                doc.WithdrawnItems = new List<CaptureWithdrawnItem>();
            string normRoot = CaptureDirectoryLock.NormalizeScopeKey(entry.RootPath);
            doc.WithdrawnItems.RemoveAll(delegate(CaptureWithdrawnItem w)
            {
                return w != null
                    && string.Equals(CaptureDirectoryLock.NormalizeScopeKey(w.RootPath), normRoot, StringComparison.Ordinal)
                    && string.Equals(w.CaptureId, entry.CaptureId, StringComparison.Ordinal);
            });
            doc.WithdrawnItems.Add(new CaptureWithdrawnItem
            {
                CaptureId = entry.CaptureId,
                DeviceId = entry.DeviceId ?? string.Empty,
                DateKey = entry.DateKey,
                RootPath = entry.RootPath,
                RelativePath = (entry.RelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/'),
                WithdrawnBackupRelativePath = (entry.WithdrawnBackupRelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/'),
                Sha256Hex = entry.Sha256Hex,
                LengthBytes = entry.LengthBytes,
                CommittedUtc = entry.UpdatedUtc == default(DateTime) ? DateTime.UtcNow : entry.UpdatedUtc
            });
        }

        public static void RemoveWithdrawnItem(CaptureTxJournalDoc doc, string rootPath, string captureId)
        {
            if (doc == null || doc.WithdrawnItems == null || string.IsNullOrWhiteSpace(captureId))
                return;
            string normRoot = CaptureDirectoryLock.NormalizeScopeKey(rootPath);
            doc.WithdrawnItems.RemoveAll(delegate(CaptureWithdrawnItem w)
            {
                return w != null
                    && string.Equals(CaptureDirectoryLock.NormalizeScopeKey(w.RootPath), normRoot, StringComparison.Ordinal)
                    && string.Equals(w.CaptureId, captureId, StringComparison.Ordinal);
            });
        }

        public static bool HasWithdrawnItem(
            CaptureTxJournalDoc doc,
            string rootPath,
            string captureId,
            string relPath,
            string relBackupPath,
            string expectedSha)
        {
            if (doc == null || doc.WithdrawnItems == null) return false;
            string normRoot = CaptureDirectoryLock.NormalizeScopeKey(rootPath);
            string normRel = (relPath ?? string.Empty).Replace('\\', '/').TrimStart('/');
            string normBak = (relBackupPath ?? string.Empty).Replace('\\', '/').TrimStart('/');
            StringComparison cmp = Environment.OSVersion.Platform == PlatformID.Win32NT
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            for (int i = doc.WithdrawnItems.Count - 1; i >= 0; i--)
            {
                CaptureWithdrawnItem w = doc.WithdrawnItems[i];
                if (w != null
                    && string.Equals(CaptureDirectoryLock.NormalizeScopeKey(w.RootPath), normRoot, StringComparison.Ordinal)
                    && string.Equals(w.CaptureId, captureId, StringComparison.Ordinal)
                    && string.Equals((w.RelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/'), normRel, cmp)
                    && string.Equals((w.WithdrawnBackupRelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/'), normBak, cmp)
                    && (string.IsNullOrEmpty(expectedSha)
                        || string.Equals(w.Sha256Hex, expectedSha, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            return false;
        }

        public bool TryUpsert(CaptureTxJournalEntry entry, out string error)
        {
            return TryUpsert(entry, false, null, out error);
        }

        public bool TryUpsert(CaptureTxJournalEntry entry, bool addFrozenItem, string frozenReason, out string error)
        {
            error = null;
            CaptureTxJournalDoc doc;
            if (!TryLoad(out doc, out error))
                return false;
            doc.Entries.RemoveAll(delegate(CaptureTxJournalEntry e)
            {
                return string.Equals(e.TxId, entry.TxId, StringComparison.Ordinal);
            });
            doc.Entries.Add(entry);
            if (addFrozenItem || entry.Phase == CaptureTxPhase.NeedsReview)
                EnsureFrozenItem(doc, entry, frozenReason, entry.UpdatedUtc == default(DateTime) ? DateTime.UtcNow : entry.UpdatedUtc);
            if (entry.OperationType == CaptureTxOperationType.Withdraw && entry.Phase == CaptureTxPhase.Committed)
                EnsureWithdrawnItem(doc, entry);
            if (entry.OperationType == CaptureTxOperationType.Restore && entry.Phase == CaptureTxPhase.Committed)
                RemoveWithdrawnItem(doc, entry.RootPath, entry.CaptureId);
            return TrySave(doc, out error);
        }

        public void Freeze(string reason)
        {
            IsFrozen = true;
            FrozenReason = string.IsNullOrWhiteSpace(reason) ? "事务日志异常，已安全冻结。" : reason;
        }
    }
}
