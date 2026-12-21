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
    public sealed class CaptureTxJournalDoc
    {
        [DataMember(Name = "version")]
        public int Version { get; set; }

        [DataMember(Name = "entries")]
        public List<CaptureTxJournalEntry> Entries { get; set; }
    }

    /// <summary>
    /// 事务日志持久化层（P0-05 / P2-01）：
    /// - 严格校验日志路径不含 ADS / 控制字符 / 重解析点；
    /// - 日志损坏或无法解析时直接进入安全冻结（fail-closed），绝不当作空日志覆盖！
    /// - 原子写入并刷盘，保留未完成项与最近 64 条终态记录。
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
                    Entries = new List<CaptureTxJournalEntry>()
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
                    for (int i = 0; i < loaded.Entries.Count; i++)
                    {
                        CaptureTxJournalEntry e = loaded.Entries[i];
                        if (e == null || string.IsNullOrWhiteSpace(e.TxId))
                        {
                            Freeze("事务日志第 " + (i + 1) + " 条记录损坏，已安全冻结。");
                            error = FrozenReason;
                            return false;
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

                // 仅保留未完成/待核对项 + 最近 64 条终态记录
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

        public bool TryUpsert(CaptureTxJournalEntry entry, out string error)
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
            return TrySave(doc, out error);
        }

        public void Freeze(string reason)
        {
            IsFrozen = true;
            FrozenReason = string.IsNullOrWhiteSpace(reason) ? "事务日志异常，已安全冻结。" : reason;
        }
    }
}
