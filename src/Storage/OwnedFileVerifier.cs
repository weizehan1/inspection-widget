using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using InspectionWidget.Config;
using InspectionWidget.Credentials;
using InspectionWidget.Planning;

namespace InspectionWidget.Storage
{
    [DataContract]
    internal sealed class OwnershipLedgerEntry
    {
        [DataMember(Name = "captureId")]
        public string CaptureId { get; set; }

        [DataMember(Name = "rootNormalized")]
        public string RootNormalized { get; set; }

        [DataMember(Name = "deviceId")]
        public string DeviceId { get; set; }

        [DataMember(Name = "dateKey")]
        public string DateKey { get; set; }

        [DataMember(Name = "relativePath")]
        public string RelativePath { get; set; }

        [DataMember(Name = "lengthBytes")]
        public long LengthBytes { get; set; }

        [DataMember(Name = "sha256")]
        public string Sha256Hex { get; set; }

        [DataMember(Name = "fileIdentity", EmitDefaultValue = false)]
        public string FileIdentity { get; set; }

        [DataMember(Name = "recordedUtc")]
        public DateTime RecordedUtc { get; set; }
    }

    [DataContract]
    internal sealed class OwnershipLedgerDocument
    {
        [DataMember(Name = "version")]
        public int Version { get; set; }

        [DataMember(Name = "entries")]
        public List<OwnershipLedgerEntry> Entries { get; set; }
    }

    /// <summary>
    /// 受保护归属凭证校验器（P0-06）：
    /// - 生产环境强制启用真实 DPAPI 保护器，严禁为空或静默降级；
    /// - 解密失败、索引损坏或属性读取异常一律 fail-closed 拒绝覆盖/移动/导出；
    /// - 每次锁内读取实时校验磁盘最新索引，绝不使用陈旧跨进程缓存；
    /// - 基于已打开文件句柄确认最终规范路径、卷序列号、文件索引 ID、硬链接数（>1 拒绝）、
    ///   重解析点、有效 PNG 解码与 SHA-256。
    /// </summary>
    public sealed class OwnedFileVerifier
    {
        private readonly string _ledgerPath;
        private readonly ICredentialProtector _protector;
        private readonly AtomicConfigWriter _writer;
        private readonly IFileIdentityInspector _inspector;
        private readonly object _gate = new object();

        public static OwnedFileVerifier CreateProduction(string ledgerPath)
        {
            return new OwnedFileVerifier(ledgerPath, new DpapiProtector(), new AtomicConfigWriter(), PlatformFileIdentityInspector.Instance);
        }

        public OwnedFileVerifier(string ledgerPath, ICredentialProtector protector)
            : this(ledgerPath, protector, new AtomicConfigWriter(), PlatformFileIdentityInspector.Instance)
        {
        }

        public OwnedFileVerifier(string ledgerPath, ICredentialProtector protector, IFileIdentityInspector inspector)
            : this(ledgerPath, protector, new AtomicConfigWriter(), inspector)
        {
        }

        internal OwnedFileVerifier(string ledgerPath, ICredentialProtector protector, AtomicConfigWriter writer)
            : this(ledgerPath, protector, writer, PlatformFileIdentityInspector.Instance)
        {
        }

        internal OwnedFileVerifier(
            string ledgerPath,
            ICredentialProtector protector,
            AtomicConfigWriter writer,
            IFileIdentityInspector inspector)
        {
            if (string.IsNullOrWhiteSpace(ledgerPath))
                throw new ArgumentException("归属索引路径不能为空。", "ledgerPath");
            if (protector == null)
                throw new ArgumentNullException("protector", "归属验证器必须启用保护器（生产使用 DPAPI），严禁为空降级。");
            _ledgerPath = Path.GetFullPath(ledgerPath);
            _protector = protector;
            _writer = writer ?? new AtomicConfigWriter();
            _inspector = inspector ?? PlatformFileIdentityInspector.Instance;
        }

        public string LedgerPath
        {
            get { return _ledgerPath; }
        }

        public IFileIdentityInspector Inspector
        {
            get { return _inspector; }
        }

        /// <summary>严格校验相对路径安全性（拒绝穿越、盘符根、ADS、空段、控制字符）。</summary>
        public static bool IsSafeRelativePath(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                return false;
            if (Path.IsPathRooted(relativePath))
                return false;
            if (relativePath.StartsWith("/", StringComparison.Ordinal)
                || relativePath.StartsWith("\\", StringComparison.Ordinal))
                return false;
            // 拒绝 NTFS 备用数据流 (ADS) 与盘符前缀
            if (relativePath.IndexOf(':') >= 0)
                return false;
            for (int i = 0; i < relativePath.Length; i++)
            {
                if (char.IsControl(relativePath[i]))
                    return false;
            }
            string[] segments = relativePath.Replace('\\', '/').Split('/');
            for (int i = 0; i < segments.Length; i++)
            {
                string seg = segments[i];
                if (string.IsNullOrWhiteSpace(seg) || seg == "." || seg == "..")
                    return false;
            }
            return true;
        }

        public static bool TryResolveSafePath(string rootPath, string relativePath, out string fullPath, out string error)
        {
            return TryResolveSafePath(rootPath, relativePath, PlatformFileIdentityInspector.Instance, out fullPath, out error);
        }

        /// <summary>将相对路径安全解析至根目录内，并严格拒绝符号链接/目录联接点（属性异常 fail-closed）。</summary>
        public static bool TryResolveSafePath(
            string rootPath,
            string relativePath,
            IFileIdentityInspector inspector,
            out string fullPath,
            out string error)
        {
            fullPath = null;
            error = null;
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                error = "根目录为空。";
                return false;
            }
            if (!IsSafeRelativePath(relativePath))
            {
                error = "拒绝不安全的相对路径（可能含路径穿越或备用数据流）。";
                return false;
            }
            try
            {
                string rootNorm = NormalizeRoot(rootPath);
                string combined = Path.GetFullPath(Path.Combine(rootNorm, relativePath.Replace('/', Path.DirectorySeparatorChar)));
                StringComparison cmp = PathComparison();
                string prefix = rootNorm.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? rootNorm
                    : rootNorm + Path.DirectorySeparatorChar;
                if (!combined.StartsWith(prefix, cmp))
                {
                    error = "目标路径超出允许根目录边界。";
                    return false;
                }
                IFileIdentityInspector insp = inspector ?? PlatformFileIdentityInspector.Instance;
                string reparseErr;
                if (!insp.TryCheckPathNoReparse(rootNorm, combined, out reparseErr))
                {
                    error = reparseErr ?? "检测到重解析点或无法确认路径属性，已拒绝操作。";
                    return false;
                }
                fullPath = combined;
                return true;
            }
            catch (Exception ex)
            {
                error = "路径解析失败：" + ex.Message;
                return false;
            }
        }

        public bool RegisterOwnedFile(
            string captureId,
            string rootPath,
            string deviceId,
            DateTime date,
            string relativePath,
            long lengthBytes,
            string sha256Hex,
            out string error)
        {
            return RegisterOwnedFile(captureId, rootPath, deviceId, date, relativePath, lengthBytes, sha256Hex, null, out error);
        }

        public bool RegisterOwnedFile(
            string captureId,
            string rootPath,
            string deviceId,
            DateTime date,
            string relativePath,
            long lengthBytes,
            string sha256Hex,
            string fileIdentity,
            out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(captureId))
            {
                error = "归属编号 CaptureId 为空，拒绝登记。";
                return false;
            }
            if (!IsSafeRelativePath(relativePath))
            {
                error = "相对路径不安全，未登记归属。";
                return false;
            }
            lock (_gate)
            {
                OwnershipLedgerDocument doc;
                if (!TryLoadFreshLocked(out doc, out error))
                    return false;
                string rootNorm = NormalizeRoot(rootPath);
                string relNorm = NormalizeRel(relativePath);
                string dateKey = date.ToString("yyyy-MM-dd");

                doc.Entries.RemoveAll(delegate(OwnershipLedgerEntry e)
                {
                    return string.Equals(e.CaptureId, captureId, StringComparison.Ordinal)
                        || (string.Equals(e.RootNormalized, rootNorm, PathComparison())
                            && string.Equals(e.RelativePath, relNorm, PathComparison()));
                });
                doc.Entries.Add(new OwnershipLedgerEntry
                {
                    CaptureId = captureId,
                    RootNormalized = rootNorm,
                    DeviceId = deviceId ?? string.Empty,
                    DateKey = dateKey,
                    RelativePath = relNorm,
                    LengthBytes = lengthBytes,
                    Sha256Hex = (sha256Hex ?? string.Empty).ToLowerInvariant(),
                    FileIdentity = fileIdentity,
                    RecordedUtc = DateTime.UtcNow
                });
                return TrySaveLocked(doc, out error);
            }
        }

        /// <summary>查询某相对路径当前登记的归属元数据（实时读取磁盘索引）。</summary>
        public bool TryLookupEntry(string rootPath, string relativePath, out string captureId, out string sha256Hex, out string fileIdentity, out string error)
        {
            captureId = null;
            sha256Hex = null;
            fileIdentity = null;
            error = null;
            lock (_gate)
            {
                OwnershipLedgerDocument doc;
                if (!TryLoadFreshLocked(out doc, out error))
                    return false;
                string rootNorm = NormalizeRoot(rootPath);
                string relNorm = NormalizeRel(relativePath);
                for (int i = 0; i < doc.Entries.Count; i++)
                {
                    OwnershipLedgerEntry e = doc.Entries[i];
                    if (string.Equals(e.RootNormalized, rootNorm, PathComparison())
                        && string.Equals(e.RelativePath, relNorm, PathComparison()))
                    {
                        captureId = e.CaptureId;
                        sha256Hex = e.Sha256Hex;
                        fileIdentity = e.FileIdentity;
                        return true;
                    }
                }
                return false;
            }
        }

        /// <summary>
        /// 核验目标文件归属（严格要求匹配 CaptureId、句柄身份、硬链接数==1、非重解析点、SHA-256）。
        /// </summary>
        public CaptureOwnershipKind VerifyFileOwnership(
            string captureId,
            string rootPath,
            string deviceId,
            DateTime date,
            string relativePath,
            out string reason)
        {
            byte[] ignored;
            FileHandleIdentity ignoredId;
            return VerifyAndReadOwnedFile(captureId, rootPath, deviceId, date, relativePath, false, false, out ignored, out ignoredId, out reason);
        }

        /// <summary>
        /// 单次打开句柄并核验归属、句柄身份（硬链接/重解析点/最终路径/卷/索引）、SHA-256 及可选 PNG 解码，
        /// 直接返回同一份已校验字节，彻底消除 TOCTOU 竞态（供 ZIP 导出与撤回/重截共用）。
        /// </summary>
        public CaptureOwnershipKind VerifyAndReadOwnedFile(
            string captureId,
            string rootPath,
            string deviceId,
            DateTime date,
            string relativePath,
            bool readAllBytes,
            bool verifyPngDecode,
            out byte[] verifiedBytes,
            out FileHandleIdentity handleIdentity,
            out string reason)
        {
            verifiedBytes = null;
            handleIdentity = null;
            reason = null;

            string fullPath;
            string pathError;
            if (!TryResolveSafePath(rootPath, relativePath, _inspector, out fullPath, out pathError))
            {
                reason = pathError;
                return CaptureOwnershipKind.Tampered;
            }
            if (!File.Exists(fullPath))
            {
                reason = "磁盘文件已不存在。";
                return CaptureOwnershipKind.Unknown;
            }

            if (string.IsNullOrWhiteSpace(captureId))
            {
                reason = "缺少归属编号 CaptureId，已拒绝无标识验证。";
                return CaptureOwnershipKind.Tampered;
            }

            lock (_gate)
            {
                OwnershipLedgerDocument doc;
                string loadError;
                if (!TryLoadFreshLocked(out doc, out loadError))
                {
                    reason = loadError;
                    return CaptureOwnershipKind.Tampered;
                }

                string rootNorm = NormalizeRoot(rootPath);
                string relNorm = NormalizeRel(relativePath);
                string dateKey = date.ToString("yyyy-MM-dd");

                OwnershipLedgerEntry match = null;
                for (int i = 0; i < doc.Entries.Count; i++)
                {
                    OwnershipLedgerEntry e = doc.Entries[i];
                    if (string.Equals(e.RootNormalized, rootNorm, PathComparison())
                        && string.Equals(e.RelativePath, relNorm, PathComparison()))
                    {
                        match = e;
                        break;
                    }
                }
                if (match == null)
                {
                    reason = "未在受保护归属索引中找到登记。";
                    return CaptureOwnershipKind.Unknown;
                }
                if (!string.Equals(match.CaptureId, captureId, StringComparison.Ordinal))
                {
                    reason = "归属编号 CaptureId 不匹配。";
                    return CaptureOwnershipKind.Tampered;
                }
                if (!string.IsNullOrEmpty(deviceId)
                    && !string.IsNullOrEmpty(match.DeviceId)
                    && !string.Equals(match.DeviceId, deviceId, StringComparison.Ordinal))
                {
                    reason = "归属设备不匹配。";
                    return CaptureOwnershipKind.Tampered;
                }
                if (!string.Equals(match.DateKey, dateKey, StringComparison.Ordinal))
                {
                    reason = "归属日期不匹配。";
                    return CaptureOwnershipKind.Tampered;
                }

                try
                {
                    using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        string idErr;
                        FileHandleIdentity id;
                        if (!_inspector.TryInspectOpenStream(fs, fullPath, out id, out idErr))
                        {
                            reason = idErr ?? "文件句柄身份校验失败。";
                            return CaptureOwnershipKind.Tampered;
                        }
                        if (id.IsReparsePoint)
                        {
                            reason = "目标为重解析点/符号链接，已拒绝。";
                            return CaptureOwnershipKind.Tampered;
                        }
                        if (id.NumberOfLinks > 1)
                        {
                            reason = "检测到硬链接（链接数 " + id.NumberOfLinks + " > 1），已拒绝。";
                            return CaptureOwnershipKind.Tampered;
                        }
                        if (!PlatformFileIdentityInspector.IsPathWithinRoot(rootNorm, id.FinalPath))
                        {
                            reason = "句柄解析的最终规范路径超出允许根目录。";
                            return CaptureOwnershipKind.Tampered;
                        }
                        if (Environment.OSVersion.Platform == PlatformID.Win32NT
                            && !string.IsNullOrEmpty(match.FileIdentity))
                        {
                            string actualToken = id.ToIdentityToken();
                            if (!string.Equals(actualToken, match.FileIdentity, StringComparison.OrdinalIgnoreCase))
                            {
                                reason = "文件物理身份（卷/索引 ID）与登记不符，可能已被外部替换。";
                                return CaptureOwnershipKind.Tampered;
                            }
                        }

                        if (id.LengthBytes != match.LengthBytes)
                        {
                            reason = "文件大小与登记不一致（可能已被外部修改）。";
                            return CaptureOwnershipKind.Tampered;
                        }

                        byte[] bytes = null;
                        string actualHash;
                        if (readAllBytes || verifyPngDecode)
                        {
                            bytes = ReadAllFromStream(fs);
                            if (bytes.LongLength != match.LengthBytes)
                            {
                                reason = "读取字节数与登记长度不一致。";
                                return CaptureOwnershipKind.Tampered;
                            }
                            actualHash = ComputeSha256Hex(bytes);
                        }
                        else
                        {
                            actualHash = ComputeSha256Hex(fs);
                        }

                        if (!string.Equals(actualHash, match.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                        {
                            reason = "文件 SHA-256 与登记不一致（可能已被外部修改）。";
                            return CaptureOwnershipKind.Tampered;
                        }

                        if (verifyPngDecode && !IsValidPngBytes(bytes))
                        {
                            reason = "文件不是有效的可解码 PNG 图片。";
                            return CaptureOwnershipKind.Tampered;
                        }

                        handleIdentity = id;
                        if (readAllBytes)
                            verifiedBytes = bytes;
                        return CaptureOwnershipKind.Owned;
                    }
                }
                catch (Exception ex)
                {
                    reason = "读取待校验文件失败：" + ex.Message;
                    return CaptureOwnershipKind.Tampered;
                }
            }
        }

        public static bool IsValidPngBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 8)
                return false;
            // PNG 签名头
            if (bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47
                || bytes[4] != 0x0D || bytes[5] != 0x0A || bytes[6] != 0x1A || bytes[7] != 0x0A)
                return false;
            try
            {
                using (var ms = new MemoryStream(bytes, false))
                using (var img = Image.FromStream(ms, false, true))
                {
                    return img.Width > 0 && img.Height > 0;
                }
            }
            catch
            {
                return false;
            }
        }

        public static string ComputeSha256Hex(Stream stream)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return ToHex(sha.ComputeHash(stream));
            }
        }

        public static string ComputeSha256Hex(string filePath)
        {
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                return ComputeSha256Hex(fs);
            }
        }

        public static string ComputeSha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return ToHex(sha.ComputeHash(data ?? new byte[0]));
            }
        }

        private static byte[] ReadAllFromStream(Stream stream)
        {
            using (var ms = new MemoryStream())
            {
                var buffer = new byte[65536];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    ms.Write(buffer, 0, read);
                return ms.ToArray();
            }
        }

        private static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
                sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
        }

        /// <summary>
        /// 从历史 roots/default 孤立归属账本安全迁移严格归属 targetRootPath 且通过物理核验的条目，
        /// 其余条目保留原处；若源账本已清空则删除源账本文件。
        /// </summary>
        public int MigrateVerifiedEntriesFrom(
            OwnedFileVerifier sourceVerifier,
            string targetRootPath,
            out int skippedCount,
            out string error)
        {
            skippedCount = 0;
            error = null;
            if (sourceVerifier == null || string.IsNullOrWhiteSpace(targetRootPath))
                return 0;
            if (string.Equals(
                CaptureDirectoryLock.NormalizeScopeKey(sourceVerifier.LedgerPath),
                CaptureDirectoryLock.NormalizeScopeKey(_ledgerPath),
                StringComparison.Ordinal))
                return 0;

            var candidates = new List<OwnershipLedgerEntry>();
            string normTarget = NormalizeRoot(targetRootPath);
            lock (sourceVerifier._gate)
            {
                if (!File.Exists(sourceVerifier._ledgerPath))
                    return 0;
                OwnershipLedgerDocument srcDoc;
                if (!sourceVerifier.TryLoadFreshLocked(out srcDoc, out error))
                    return 0;
                if (srcDoc.Entries == null || srcDoc.Entries.Count == 0)
                    return 0;
                for (int i = 0; i < srcDoc.Entries.Count; i++)
                {
                    OwnershipLedgerEntry e = srcDoc.Entries[i];
                    if (e != null && string.Equals(e.RootNormalized, normTarget, PathComparison()))
                        candidates.Add(e);
                    else
                        skippedCount++;
                }
            }

            if (candidates.Count == 0)
                return 0;

            var migratedIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < candidates.Count; i++)
            {
                OwnershipLedgerEntry e = candidates[i];
                DateTime entryDate;
                if (!DateTime.TryParseExact(
                    e.DateKey, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out entryDate))
                {
                    skippedCount++;
                    continue;
                }
                string verifyReason;
                CaptureOwnershipKind kind = sourceVerifier.VerifyFileOwnership(
                    e.CaptureId, targetRootPath, e.DeviceId, entryDate, e.RelativePath, out verifyReason);
                if (kind != CaptureOwnershipKind.Owned)
                {
                    skippedCount++;
                    continue;
                }
                string regErr;
                if (RegisterOwnedFile(
                    e.CaptureId, targetRootPath, e.DeviceId, entryDate, e.RelativePath,
                    e.LengthBytes, e.Sha256Hex, e.FileIdentity, out regErr))
                {
                    migratedIds.Add(e.CaptureId);
                }
                else
                {
                    error = regErr;
                    skippedCount++;
                }
            }

            if (migratedIds.Count > 0)
            {
                lock (sourceVerifier._gate)
                {
                    OwnershipLedgerDocument srcDoc;
                    string loadErr;
                    if (sourceVerifier.TryLoadFreshLocked(out srcDoc, out loadErr) && srcDoc.Entries != null)
                    {
                        srcDoc.Entries.RemoveAll(delegate(OwnershipLedgerEntry e)
                        {
                            return e != null && migratedIds.Contains(e.CaptureId);
                        });
                        if (srcDoc.Entries.Count == 0)
                        {
                            try { File.Delete(sourceVerifier._ledgerPath); } catch { }
                        }
                        else
                        {
                            string saveErr;
                            sourceVerifier.TrySaveLocked(srcDoc, out saveErr);
                        }
                    }
                }
            }
            return migratedIds.Count;
        }

        private bool TryLoadFreshLocked(out OwnershipLedgerDocument doc, out string error)
        {
            doc = null;
            error = null;
            if (!File.Exists(_ledgerPath))
            {
                doc = new OwnershipLedgerDocument { Version = 2, Entries = new List<OwnershipLedgerEntry>() };
                return true;
            }
            try
            {
                string raw = File.ReadAllText(_ledgerPath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(raw))
                {
                    error = "归属索引文件为空，已安全冻结覆盖/移出/导出操作。";
                    return false;
                }
                string json = _protector.Unprotect(raw);
                if (json == null)
                {
                    error = "归属索引解密失败，已冻结高风险覆盖/移出操作。";
                    return false;
                }
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                var ser = new DataContractJsonSerializer(typeof(OwnershipLedgerDocument));
                using (var ms = new MemoryStream(bytes, false))
                {
                    var loaded = ser.ReadObject(ms) as OwnershipLedgerDocument;
                    if (loaded == null || loaded.Entries == null)
                    {
                        error = "归属索引内容损坏，已安全冻结。";
                        return false;
                    }
                    doc = loaded;
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = "读取或解密归属索引失败（已安全冻结）：" + ex.Message;
                return false;
            }
        }

        private bool TrySaveLocked(OwnershipLedgerDocument doc, out string error)
        {
            error = null;
            try
            {
                string dir = Path.GetDirectoryName(_ledgerPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                doc.Version = 2;
                byte[] jsonBytes;
                var ser = new DataContractJsonSerializer(typeof(OwnershipLedgerDocument));
                using (var ms = new MemoryStream())
                {
                    ser.WriteObject(ms, doc);
                    jsonBytes = ms.ToArray();
                }
                string payload = _protector.Protect(Encoding.UTF8.GetString(jsonBytes));
                if (string.IsNullOrEmpty(payload))
                {
                    error = "归属索引加密结果为空，拒绝写入明文。";
                    return false;
                }
                byte[] diskBytes = Encoding.UTF8.GetBytes(payload);
                AtomicWriteResult res = _writer.WriteAllBytes(_ledgerPath, diskBytes);
                if (!res.Written)
                {
                    error = res.Error ?? "写入归属索引失败。";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "保存归属索引失败：" + ex.Message;
                return false;
            }
        }

        private static string NormalizeRoot(string path)
        {
            return PlatformFileIdentityInspector.StripExtendedLengthPrefix(Path.GetFullPath(path))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static string NormalizeRel(string rel)
        {
            return rel.Replace('\\', '/').TrimStart('/');
        }

        private static StringComparison PathComparison()
        {
            return Environment.OSVersion.Platform == PlatformID.Win32NT
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
        }
    }
}
