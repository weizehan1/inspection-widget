using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using InspectionWidget.Planning;

namespace InspectionWidget.Storage
{
    public sealed class DailyZipExportResult
    {
        public bool Success { get; set; }
        public string OutputZipPath { get; set; }
        public int IncludedFileCount { get; set; }
        public int SkippedCount { get; set; }
        public long ZipSizeBytes { get; set; }
        public string Error { get; set; }
    }

    /// <summary>
    /// 零第三方依赖、流式合规「打包今日截图 ZIP」导出器（标准 PKZIP STORE + UTF-8 文件名 + CRC32）。
    /// 仅打包冻结清单内已核验当前版本（Active、非暂存、Owned）截图；
    /// 自动排除 .iw-withdrawn 撤回区、临时文件、config.json、凭据、日志与外来文件。
    /// </summary>
    public static class DailyZipExporter
    {
        private static readonly uint[] CrcTable = BuildCrcTable();

        private sealed class ZipCentralEntry
        {
            public byte[] NameBytes;
            public uint Crc32;
            public uint Size;
            public uint LocalHeaderOffset;
        }

        public static DailyZipExportResult ExportVerifiedManifest(
            string rootPath,
            IEnumerable<CaptureRecord> records,
            OwnedFileVerifier verifier,
            DateTime date,
            string outputZipPath)
        {
            var result = new DailyZipExportResult { OutputZipPath = outputZipPath };
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                result.Error = "尚未设置截图根目录。";
                return result;
            }
            if (string.IsNullOrWhiteSpace(outputZipPath))
            {
                result.Error = "未指定输出 ZIP 路径。";
                return result;
            }

            // 冻结清单：只接纳 Active、非暂存、受保护归属为 Owned 且路径安全的当前版本文件
            var manifest = new List<KeyValuePair<string, string>>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (records != null)
            {
                foreach (CaptureRecord rec in records)
                {
                    if (rec == null) continue;
                    if (rec.Status != CaptureRecordStatus.Active || rec.IsStaged || rec.Ownership != CaptureOwnershipKind.Owned)
                    {
                        result.SkippedCount++;
                        continue;
                    }
                    if (!IsAllowedExportRelativePath(rec.RelativePath))
                    {
                        result.SkippedCount++;
                        continue;
                    }
                    string fullPath;
                    string pathErr;
                    if (!OwnedFileVerifier.TryResolveSafePath(rootPath, rec.RelativePath, out fullPath, out pathErr)
                        || !File.Exists(fullPath))
                    {
                        result.SkippedCount++;
                        continue;
                    }
                    if (verifier != null)
                    {
                        string reason;
                        if (verifier.VerifyFileOwnership(rec.CaptureId, rootPath, rec.DeviceId, date, rec.RelativePath, out reason)
                            != CaptureOwnershipKind.Owned)
                        {
                            result.SkippedCount++;
                            continue;
                        }
                    }
                    string entryName = rec.RelativePath.Replace('\\', '/');
                    if (seenNames.Add(entryName))
                        manifest.Add(new KeyValuePair<string, string>(entryName, fullPath));
                }
            }

            if (manifest.Count == 0)
            {
                result.Error = "今日暂无通过核验的截图可打包（已排除撤回区、暂存与外来文件）。";
                return result;
            }

            string outDir = Path.GetDirectoryName(outputZipPath);
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);
            string tmpZip = Path.Combine(
                string.IsNullOrEmpty(outDir) ? "." : outDir,
                ".iw-zip-" + Guid.NewGuid().ToString("N").Substring(0, 10) + ".tmp");

            try
            {
                using (var fs = new FileStream(tmpZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var bw = new BinaryWriter(fs, Encoding.UTF8))
                {
                    var central = new List<ZipCentralEntry>(manifest.Count);
                    var buffer = new byte[65536];

                    for (int i = 0; i < manifest.Count; i++)
                    {
                        string entryName = manifest[i].Key;
                        string fullPath = manifest[i].Value;
                        byte[] nameBytes = Encoding.UTF8.GetBytes(entryName);

                        uint crc = ComputeFileCrc32(fullPath, buffer);
                        var fi = new FileInfo(fullPath);
                        uint size = checked((uint)fi.Length);
                        uint localOffset = checked((uint)fs.Position);

                        // Local file header (PK\x03\x04)
                        bw.Write((uint)0x04034b50);
                        bw.Write((ushort)20);      // version needed
                        bw.Write((ushort)0x0800);  // UTF-8 filename flag
                        bw.Write((ushort)0);       // method: STORE
                        bw.Write((ushort)0);       // mod time
                        bw.Write((ushort)0x5421);  // mod date
                        bw.Write(crc);
                        bw.Write(size);
                        bw.Write(size);
                        bw.Write((ushort)nameBytes.Length);
                        bw.Write((ushort)0);       // extra length
                        bw.Write(nameBytes);

                        using (var src = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                        {
                            int read;
                            while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                                fs.Write(buffer, 0, read);
                        }

                        central.Add(new ZipCentralEntry
                        {
                            NameBytes = nameBytes,
                            Crc32 = crc,
                            Size = size,
                            LocalHeaderOffset = localOffset
                        });
                    }

                    uint cdStart = checked((uint)fs.Position);
                    for (int i = 0; i < central.Count; i++)
                    {
                        ZipCentralEntry c = central[i];
                        // Central directory file header (PK\x01\x02)
                        bw.Write((uint)0x02014b50);
                        bw.Write((ushort)20);      // version made by
                        bw.Write((ushort)20);      // version needed
                        bw.Write((ushort)0x0800);  // UTF-8 flag
                        bw.Write((ushort)0);       // STORE
                        bw.Write((ushort)0);       // mod time
                        bw.Write((ushort)0x5421);  // mod date
                        bw.Write(c.Crc32);
                        bw.Write(c.Size);
                        bw.Write(c.Size);
                        bw.Write((ushort)c.NameBytes.Length);
                        bw.Write((ushort)0);
                        bw.Write((ushort)0);
                        bw.Write((ushort)0);
                        bw.Write((ushort)0);
                        bw.Write((uint)0);
                        bw.Write(c.LocalHeaderOffset);
                        bw.Write(c.NameBytes);
                    }
                    uint cdSize = checked((uint)fs.Position - cdStart);

                    // End of central directory (PK\x05\x06)
                    bw.Write((uint)0x06054b50);
                    bw.Write((ushort)0);
                    bw.Write((ushort)0);
                    bw.Write((ushort)central.Count);
                    bw.Write((ushort)central.Count);
                    bw.Write(cdSize);
                    bw.Write(cdStart);
                    bw.Write((ushort)0);
                    bw.Flush();
                    fs.Flush(true);
                }

                if (File.Exists(outputZipPath))
                    File.Delete(outputZipPath);
                File.Move(tmpZip, outputZipPath);

                result.Success = true;
                result.IncludedFileCount = manifest.Count;
                result.ZipSizeBytes = new FileInfo(outputZipPath).Length;
                return result;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
                result.Error = "打包失败：" + ex.Message;
                return result;
            }
        }

        private static bool IsAllowedExportRelativePath(string relPath)
        {
            if (!OwnedFileVerifier.IsSafeRelativePath(relPath))
                return false;
            string norm = relPath.Replace('\\', '/').ToLowerInvariant();
            if (norm.Contains(CaptureTransactionStore.WithdrawnFolderName.ToLowerInvariant() + "/"))
                return false;
            string fileName = Path.GetFileName(norm);
            if (string.IsNullOrEmpty(fileName)) return false;
            if (fileName.StartsWith(".iw-", StringComparison.Ordinal)) return false;
            if (fileName == "config.json" || fileName == "progress.json" || fileName.EndsWith(".log", StringComparison.Ordinal))
                return false;
            return fileName.EndsWith(".png", StringComparison.Ordinal);
        }

        private static uint ComputeFileCrc32(string path, byte[] buffer)
        {
            uint crc = 0xffffffffu;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                int read;
                while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    for (int i = 0; i < read; i++)
                        crc = (crc >> 8) ^ CrcTable[(crc ^ buffer[i]) & 0xffu];
                }
            }
            return crc ^ 0xffffffffu;
        }

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int j = 0; j < 8; j++)
                    c = (c & 1) != 0 ? (0xedb88320u ^ (c >> 1)) : (c >> 1);
                table[i] = c;
            }
            return table;
        }
    }
}
