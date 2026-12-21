using System;
using System.Collections.Generic;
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
    /// 受保护归属凭证校验器：
    /// 将本工具创建的截图归属记录独立存放于专用用户目录，并以当前用户 DPAPI（可注入测试替身）加密保护。
    /// 绑定 (根目录, 设备 ID, 日期, 相对路径, 长度, SHA-256)，防止手动修改 progress.json 伪造覆盖/删除权限。
    /// </summary>
    public sealed class OwnedFileVerifier
    {
        private readonly string _ledgerPath;
        private readonly ICredentialProtector _protector;
        private readonly AtomicConfigWriter _writer;
        private readonly object _gate = new object();
        private OwnershipLedgerDocument _cached;

        public OwnedFileVerifier(string ledgerPath, ICredentialProtector protector)
            : this(ledgerPath, protector, new AtomicConfigWriter())
        {
        }

        internal OwnedFileVerifier(string ledgerPath, ICredentialProtector protector, AtomicConfigWriter writer)
        {
            if (string.IsNullOrWhiteSpace(ledgerPath))
                throw new ArgumentException("归属索引路径不能为空。", "ledgerPath");
            _ledgerPath = ledgerPath;
            _protector = protector;
            _writer = writer ?? new AtomicConfigWriter();
        }

        public string LedgerPath
        {
            get { return _ledgerPath; }
        }

        /// <summary>严格校验相对路径安全性（拒绝穿越、盘符根、ADS、空段）。</summary>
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
            // 拒绝控制字符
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

        /// <summary>将相对路径安全解析至根目录内，并拒绝符号链接/目录联接点。</summary>
        public static bool TryResolveSafePath(string rootPath, string relativePath, out string fullPath, out string error)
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
                if (HasReparsePointInPath(rootNorm, combined))
                {
                    error = "检测到符号链接或目录联接点，已拒绝操作。";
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
            error = null;
            if (!IsSafeRelativePath(relativePath))
            {
                error = "相对路径不安全，未登记归属。";
                return false;
            }
            lock (_gate)
            {
                OwnershipLedgerDocument doc;
                if (!TryLoadLocked(out doc, out error))
                    return false;
                string rootNorm = NormalizeRoot(rootPath);
                string relNorm = NormalizeRel(relativePath);
                string dateKey = date.ToString("yyyy-MM-dd");

                // 移除同 captureId 或同路径旧记录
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
                    RecordedUtc = DateTime.UtcNow
                });
                return TrySaveLocked(doc, out error);
            }
        }

        /// <summary>核验目标文件确实由本工具创建且内容/长度未被外部篡改。</summary>
        public CaptureOwnershipKind VerifyFileOwnership(
            string captureId,
            string rootPath,
            string deviceId,
            DateTime date,
            string relativePath,
            out string reason)
        {
            reason = null;
            string fullPath;
            string pathError;
            if (!TryResolveSafePath(rootPath, relativePath, out fullPath, out pathError))
            {
                reason = pathError;
                return CaptureOwnershipKind.Tampered;
            }
            if (!File.Exists(fullPath))
            {
                reason = "磁盘文件已不存在。";
                return CaptureOwnershipKind.Unknown;
            }

            lock (_gate)
            {
                OwnershipLedgerDocument doc;
                string loadError;
                if (!TryLoadLocked(out doc, out loadError))
                {
                    reason = loadError;
                    return CaptureOwnershipKind.Unknown;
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
                if (!string.IsNullOrEmpty(captureId)
                    && !string.Equals(match.CaptureId, captureId, StringComparison.Ordinal))
                {
                    reason = "归属编号不匹配。";
                    return CaptureOwnershipKind.Tampered;
                }
                if (!string.IsNullOrEmpty(deviceId)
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
                    var fi = new FileInfo(fullPath);
                    if (fi.Length != match.LengthBytes)
                    {
                        reason = "文件大小与登记不一致（可能已被外部修改）。";
                        return CaptureOwnershipKind.Tampered;
                    }
                    string actualHash = ComputeSha256Hex(fullPath);
                    if (!string.Equals(actualHash, match.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                    {
                        reason = "文件 SHA-256 与登记不一致（可能已被外部修改）。";
                        return CaptureOwnershipKind.Tampered;
                    }
                    return CaptureOwnershipKind.Owned;
                }
                catch (Exception ex)
                {
                    reason = "读取待校验文件失败：" + ex.Message;
                    return CaptureOwnershipKind.Tampered;
                }
            }
        }

        public static string ComputeSha256Hex(string filePath)
        {
            using (SHA256 sha = SHA256.Create())
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                return ToHex(sha.ComputeHash(fs));
            }
        }

        public static string ComputeSha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return ToHex(sha.ComputeHash(data ?? new byte[0]));
            }
        }

        private static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
                sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
        }

        private bool TryLoadLocked(out OwnershipLedgerDocument doc, out string error)
        {
            error = null;
            if (_cached != null)
            {
                doc = _cached;
                return true;
            }
            if (!File.Exists(_ledgerPath))
            {
                _cached = new OwnershipLedgerDocument { Version = 1, Entries = new List<OwnershipLedgerEntry>() };
                doc = _cached;
                return true;
            }
            try
            {
                string raw = File.ReadAllText(_ledgerPath, Encoding.UTF8);
                string json = raw;
                if (_protector != null)
                {
                    json = _protector.Unprotect(raw);
                    if (json == null)
                    {
                        doc = null;
                        error = "归属索引解密失败，已冻结高风险覆盖/移出操作。";
                        return false;
                    }
                }
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                var ser = new DataContractJsonSerializer(typeof(OwnershipLedgerDocument));
                using (var ms = new MemoryStream(bytes, false))
                {
                    var loaded = ser.ReadObject(ms) as OwnershipLedgerDocument;
                    if (loaded == null)
                    {
                        doc = null;
                        error = "归属索引内容为空。";
                        return false;
                    }
                    if (loaded.Entries == null)
                        loaded.Entries = new List<OwnershipLedgerEntry>();
                    _cached = loaded;
                    doc = loaded;
                    return true;
                }
            }
            catch (Exception ex)
            {
                doc = null;
                error = "读取归属索引失败：" + ex.Message;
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
                byte[] jsonBytes;
                var ser = new DataContractJsonSerializer(typeof(OwnershipLedgerDocument));
                using (var ms = new MemoryStream())
                {
                    ser.WriteObject(ms, doc);
                    jsonBytes = ms.ToArray();
                }
                string payload = Encoding.UTF8.GetString(jsonBytes);
                if (_protector != null)
                    payload = _protector.Protect(payload);
                byte[] diskBytes = Encoding.UTF8.GetBytes(payload);
                AtomicWriteResult res = _writer.WriteAllBytes(_ledgerPath, diskBytes);
                if (!res.Written)
                {
                    error = res.Error ?? "写入归属索引失败。";
                    return false;
                }
                _cached = doc;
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
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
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

        private static bool HasReparsePointInPath(string rootNorm, string fullPath)
        {
            string current = fullPath;
            StringComparison cmp = PathComparison();
            while (!string.IsNullOrEmpty(current) && current.Length >= rootNorm.Length)
            {
                try
                {
                    if (File.Exists(current) || Directory.Exists(current))
                    {
                        FileAttributes attrs = File.GetAttributes(current);
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                            return true;
                    }
                }
                catch
                {
                    return false;
                }
                if (string.Equals(current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), rootNorm, cmp))
                    break;
                string parent = Path.GetDirectoryName(current);
                if (parent == current) break;
                current = parent;
            }
            return false;
        }
    }
}
