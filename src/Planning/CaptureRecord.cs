using System;
using System.Runtime.Serialization;

namespace InspectionWidget.Planning
{
    /// <summary>截图文件归属验证等级。</summary>
    public enum CaptureOwnershipKind
    {
        /// <summary>v1 迁移导入或未登记归属凭证的历史图片，禁止盲目覆盖/移动。</summary>
        Unknown = 0,
        /// <summary>本工具创建且通过受保护归属索引校验（绑定根目录/设备/日期/SHA-256）。</summary>
        Owned = 1,
        /// <summary>存在归属登记但校验失败（疑似外部改动或篡改）。</summary>
        Tampered = 2,
        /// <summary>外部导入或非本工具路径。</summary>
        External = 3
    }

    /// <summary>截图记录状态。</summary>
    public enum CaptureRecordStatus
    {
        Active = 0,
        Replaced = 1,
        Withdrawn = 2,
        NeedsReview = 3,
        Staged = 4
    }

    /// <summary>单次截图的可审计元数据记录（v2 progress.json 持久化契约）。</summary>
    [DataContract]
    public sealed class CaptureRecord
    {
        [DataMember(Name = "captureId", Order = 0)]
        public string CaptureId { get; set; }

        [DataMember(Name = "deviceId", Order = 1)]
        public string DeviceId { get; set; }

        [DataMember(Name = "deviceName", Order = 2)]
        public string DeviceName { get; set; }

        [DataMember(Name = "operationId", Order = 3)]
        public string OperationId { get; set; }

        /// <summary>相对今日/根目录的受限安全路径（禁止 ..、盘符根或 ADS）。</summary>
        [DataMember(Name = "relativePath", Order = 4)]
        public string RelativePath { get; set; }

        [DataMember(Name = "isStaged", Order = 5)]
        public bool IsStaged { get; set; }

        /// <summary>卷/文件轻量标识（用于检测被外部替换）。</summary>
        [DataMember(Name = "fileIdentity", Order = 6)]
        public string FileIdentity { get; set; }

        [DataMember(Name = "lengthBytes", Order = 7)]
        public long LengthBytes { get; set; }

        [DataMember(Name = "sha256", Order = 8)]
        public string Sha256Hex { get; set; }

        [DataMember(Name = "capturedUtc", Order = 9)]
        public DateTime CapturedUtc { get; set; }

        [DataMember(Name = "revision", Order = 10)]
        public int Revision { get; set; }

        [DataMember(Name = "status", Order = 11)]
        public CaptureRecordStatus Status { get; set; }

        [DataMember(Name = "ownership", Order = 12)]
        public CaptureOwnershipKind Ownership { get; set; }

        [DataMember(Name = "previousCaptureId", Order = 13, EmitDefaultValue = false)]
        public string PreviousCaptureId { get; set; }

        [DataMember(Name = "withdrawnBackupRelativePath", Order = 14, EmitDefaultValue = false)]
        public string WithdrawnBackupRelativePath { get; set; }

        /// <summary>所属轮次标识：拆分按日历史与当前轮次勾选（P0-02）。</summary>
        [DataMember(Name = "roundId", Order = 15, EmitDefaultValue = false)]
        public string RoundId { get; set; }

        public CaptureRecord Clone()
        {
            return new CaptureRecord
            {
                CaptureId = CaptureId,
                DeviceId = DeviceId,
                DeviceName = DeviceName,
                OperationId = OperationId,
                RelativePath = RelativePath,
                IsStaged = IsStaged,
                FileIdentity = FileIdentity,
                LengthBytes = LengthBytes,
                Sha256Hex = Sha256Hex,
                CapturedUtc = CapturedUtc,
                Revision = Revision,
                Status = Status,
                Ownership = Ownership,
                PreviousCaptureId = PreviousCaptureId,
                WithdrawnBackupRelativePath = WithdrawnBackupRelativePath,
                RoundId = RoundId
            };
        }
    }
}
