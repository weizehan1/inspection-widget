using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using InspectionWidget.Planning;

namespace InspectionWidget.Storage
{
    public sealed class ZipEntrySummary
    {
        public string EntryName { get; set; }
        public uint SizeBytes { get; set; }
        public uint Crc32 { get; set; }
    }

    public sealed class DailyZipPreviewItem
    {
        public string EntryName { get; set; }
        public string DeviceName { get; set; }
        public long LengthBytes { get; set; }
        public string Reason { get; set; }
    }

    public sealed class DailyZipPreview
    {
        public string OutputZipPath { get; set; }
        public bool CanExport { get; set; }
        public string Error { get; set; }
        public readonly List<DailyZipPreviewItem> Included = new List<DailyZipPreviewItem>();
        public readonly List<DailyZipPreviewItem> Excluded = new List<DailyZipPreviewItem>();
    }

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
    /// 零第三方依赖、流式合规「打包今日截图 ZIP」导出器（P0-07）：
    /// - 打包前预览纳入/排除清单与原因；
    /// - 禁止输出路径落入截图源根目录之内；
    /// - 导出时在统一目录锁内单次打开句柄并将已核验字节读入受保护快照，同一份字节同时计算 CRC32 与写入临时 ZIP；
    /// - 写入同卷临时 ZIP（Flush(true)）后用独立 ZIP 读取器逐条复核条目数、文件名、大小与 CRC32；
    /// - 原子替换发布（Windows 使用 File.Replace 保留旧包直至成功，严禁先删后移）。
    /// </summary>
    public static class DailyZipExporter
    {
        private static readonly uint[] CrcTable = BuildCrcTable();

        private sealed class ZipCentralEntry
        {
            public string EntryName;
            public byte[] NameBytes;
            public uint Crc32;
            public uint Size;
            public uint LocalHeaderOffset;
        }

        private sealed class VerifiedSnapshotItem
        {
            public string EntryName;
            public byte[] Bytes;
            public uint Crc32;
        }

        public static bool ValidateOutputPath(string rootPath, string outputZipPath, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                error = "尚未设置截图根目录。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(outputZipPath))
            {
                error = "未指定输出 ZIP 路径。";
                return false;
            }
            try
            {
                string rootFull = PlatformFileIdentityInspector.StripExtendedLengthPrefix(Path.GetFullPath(rootPath))
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string outFull = PlatformFileIdentityInspector.StripExtendedLengthPrefix(Path.GetFullPath(outputZipPath));
                StringComparison cmp = Environment.OSVersion.Platform == PlatformID.Win32NT
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (string.Equals(outFull, rootFull, cmp)
                    || outFull.StartsWith(rootFull + Path.DirectorySeparatorChar, cmp))
                {
                    error = "输出 ZIP 路径不能位于截图源目录之内，请保存到其他目录。";
                    return false;
                }
                if (!outFull.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    error = "输出文件名必须以 .zip 结尾。";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "输出路径无效：" + ex.Message;
                return false;
            }
        }

        public static DailyZipPreview PreviewExport(
            string rootPath,
            IEnumerable<CaptureRecord> records,
            OwnedFileVerifier verifier,
            DateTime date,
            string outputZipPath)
        {
            var preview = new DailyZipPreview { OutputZipPath = outputZipPath };
            string pathErr;
            if (!string.IsNullOrWhiteSpace(outputZipPath) && !ValidateOutputPath(rootPath, outputZipPath, out pathErr))
            {
                preview.Error = pathErr;
                preview.CanExport = false;
                return preview;
            }

            if (string.IsNullOrWhiteSpace(rootPath))
            {
                preview.Error = "尚未设置截图根目录。";
                preview.CanExport = false;
                return preview;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (records != null)
            {
                foreach (CaptureRecord rec in records)
                {
                    if (rec == null) continue;
                    string label = rec.RelativePath ?? rec.DeviceName ?? "(未知)";
                    string exclusionReason = ClassifyExclusion(rec, rootPath, verifier, date);
                    if (exclusionReason != null)
                    {
                        preview.Excluded.Add(new DailyZipPreviewItem
                        {
                            EntryName = label,
                            DeviceName = rec.DeviceName,
                            LengthBytes = rec.LengthBytes,
                            Reason = exclusionReason
                        });
                        continue;
                    }
                    string norm = rec.RelativePath.Replace('\\', '/');
                    if (!seen.Add(norm))
                    {
                        preview.Excluded.Add(new DailyZipPreviewItem
                        {
                            EntryName = norm,
                            DeviceName = rec.DeviceName,
                            LengthBytes = rec.LengthBytes,
                            Reason = "重复条目"
                        });
                        continue;
                    }
                    preview.Included.Add(new DailyZipPreviewItem
                    {
                        EntryName = norm,
                        DeviceName = rec.DeviceName,
                        LengthBytes = rec.LengthBytes,
                        Reason = "已通过核验"
                    });
                }
            }

            if (preview.Included.Count == 0)
            {
                preview.CanExport = false;
                preview.Error = "今日暂无通过核验的截图可打包（已排除撤回区、暂存、已替换与外来文件）。";
                return preview;
            }

            preview.CanExport = string.IsNullOrEmpty(preview.Error);
            return preview;
        }

        public static DailyZipExportResult ExportVerifiedManifest(
            string rootPath,
            IEnumerable<CaptureRecord> records,
            OwnedFileVerifier verifier,
            DateTime date,
            string outputZipPath)
        {
            var result = new DailyZipExportResult { OutputZipPath = outputZipPath };
            string pathErr;
            if (!ValidateOutputPath(rootPath, outputZipPath, out pathErr))
            {
                result.Error = pathErr;
                return result;
            }
            if (verifier == null)
            {
                result.Error = "缺少受保护归属验证器，已拒绝导出。";
                return result;
            }

            CaptureDirectoryLock dirLock;
            string lockErr;
            if (!CaptureDirectoryLock.TryAcquire(rootPath, CaptureDirectoryLock.DefaultTimeout, out dirLock, out lockErr))
            {
                result.Error = lockErr;
                return result;
            }

            using (dirLock)
            {
                // 单次读取受保护快照：每张图只打开句柄一次，同一份字节算 SHA-256、CRC32 并写 ZIP
                var snapshot = new List<VerifiedSnapshotItem>();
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

                        byte[] verifiedBytes;
                        FileHandleIdentity identity;
                        string reason;
                        CaptureOwnershipKind kind = verifier.VerifyAndReadOwnedFile(
                            rec.CaptureId, rootPath, rec.DeviceId, date, rec.RelativePath,
                            true, true, out verifiedBytes, out identity, out reason);
                        if (kind != CaptureOwnershipKind.Owned || verifiedBytes == null)
                        {
                            result.SkippedCount++;
                            continue;
                        }

                        string entryName = rec.RelativePath.Replace('\\', '/');
                        if (!seenNames.Add(entryName))
                        {
                            result.SkippedCount++;
                            continue;
                        }

                        snapshot.Add(new VerifiedSnapshotItem
                        {
                            EntryName = entryName,
                            Bytes = verifiedBytes,
                            Crc32 = ComputeCrc32(verifiedBytes)
                        });
                    }
                }

                if (snapshot.Count == 0)
                {
                    result.Error = "今日暂无通过核验的截图可打包（已排除撤回区、暂存与外来文件）。";
                    return result;
                }

                string fullOut = Path.GetFullPath(outputZipPath);
                string outDir = Path.GetDirectoryName(fullOut);
                if (!string.IsNullOrEmpty(outDir))
                    Directory.CreateDirectory(outDir);
                string tmpDir = string.IsNullOrEmpty(outDir) ? "." : outDir;
                string tmpZip = Path.Combine(tmpDir, ".iw-zip-" + Guid.NewGuid().ToString("N").Substring(0, 10) + ".tmp");
                string bakZip = Path.Combine(tmpDir, ".iw-zip-bak-" + Guid.NewGuid().ToString("N").Substring(0, 10) + ".tmp");

                try
                {
                    var expectedEntries = new List<ZipEntrySummary>(snapshot.Count);
                    using (var fs = new FileStream(tmpZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var bw = new BinaryWriter(fs, Encoding.UTF8))
                    {
                        var central = new List<ZipCentralEntry>(snapshot.Count);
                        for (int i = 0; i < snapshot.Count; i++)
                        {
                            VerifiedSnapshotItem item = snapshot[i];
                            byte[] nameBytes = Encoding.UTF8.GetBytes(item.EntryName);
                            uint size = checked((uint)item.Bytes.LongLength);
                            uint localOffset = checked((uint)fs.Position);

                            // Local file header (PK\x03\x04)
                            bw.Write((uint)0x04034b50);
                            bw.Write((ushort)20);
                            bw.Write((ushort)0x0800);  // UTF-8 filename flag
                            bw.Write((ushort)0);       // STORE
                            bw.Write((ushort)0);
                            bw.Write((ushort)0x5421);
                            bw.Write(item.Crc32);
                            bw.Write(size);
                            bw.Write(size);
                            bw.Write((ushort)nameBytes.Length);
                            bw.Write((ushort)0);
                            bw.Write(nameBytes);
                            fs.Write(item.Bytes, 0, item.Bytes.Length);

                            central.Add(new ZipCentralEntry
                            {
                                EntryName = item.EntryName,
                                NameBytes = nameBytes,
                                Crc32 = item.Crc32,
                                Size = size,
                                LocalHeaderOffset = localOffset
                            });
                            expectedEntries.Add(new ZipEntrySummary
                            {
                                EntryName = item.EntryName,
                                SizeBytes = size,
                                Crc32 = item.Crc32
                            });
                        }

                        uint cdStart = checked((uint)fs.Position);
                        for (int i = 0; i < central.Count; i++)
                        {
                            ZipCentralEntry c = central[i];
                            // Central directory file header (PK\x01\x02)
                            bw.Write((uint)0x02014b50);
                            bw.Write((ushort)20);
                            bw.Write((ushort)20);
                            bw.Write((ushort)0x0800);
                            bw.Write((ushort)0);
                            bw.Write((ushort)0);
                            bw.Write((ushort)0x5421);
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

                    // 独立读取器校验临时 ZIP 的全部条目与 CRC32，通过后才原子替换发布
                    List<ZipEntrySummary> actualEntries;
                    string verifyErr;
                    if (!VerifyZipArchive(tmpZip, out actualEntries, out verifyErr))
                    {
                        TryDeleteQuietly(tmpZip);
                        result.Error = "ZIP 自检失败，未覆盖目标文件：" + verifyErr;
                        return result;
                    }
                    if (actualEntries.Count != expectedEntries.Count)
                    {
                        TryDeleteQuietly(tmpZip);
                        result.Error = "ZIP 自检条目数不匹配，未发布。";
                        return result;
                    }
                    for (int i = 0; i < expectedEntries.Count; i++)
                    {
                        if (!string.Equals(actualEntries[i].EntryName, expectedEntries[i].EntryName, StringComparison.Ordinal)
                            || actualEntries[i].SizeBytes != expectedEntries[i].SizeBytes
                            || actualEntries[i].Crc32 != expectedEntries[i].Crc32)
                        {
                            TryDeleteQuietly(tmpZip);
                            result.Error = "ZIP 自检条目「" + expectedEntries[i].EntryName + "」摘要不匹配，未发布。";
                            return result;
                        }
                    }

                    // 原子发布：绝不先删旧包！
                    PublishAtomically(tmpZip, fullOut, bakZip);

                    result.Success = true;
                    result.OutputZipPath = fullOut;
                    result.IncludedFileCount = snapshot.Count;
                    result.ZipSizeBytes = new FileInfo(fullOut).Length;
                    return result;
                }
                catch (Exception ex)
                {
                    TryDeleteQuietly(tmpZip);
                    result.Error = "打包失败：" + ex.Message;
                    return result;
                }
            }
        }

        /// <summary>独立 PKZIP STORE 读取校验器：核对 EOCD、中央目录、本地文件头并重新计算载荷 CRC32。</summary>
        public static bool VerifyZipArchive(string zipPath, out List<ZipEntrySummary> entries, out string error)
        {
            entries = new List<ZipEntrySummary>();
            error = null;
            if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
            {
                error = "ZIP 文件不存在。";
                return false;
            }

            try
            {
                using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var br = new BinaryReader(fs, Encoding.UTF8))
                {
                    if (fs.Length < 22)
                    {
                        error = "ZIP 文件过短，缺少 EOCD 记录。";
                        return false;
                    }

                    // 搜索 EOCD 签名 PK\x05\x06（无注释时位于末尾 22 字节）
                    fs.Position = fs.Length - 22;
                    uint eocdSig = br.ReadUInt32();
                    if (eocdSig != 0x06054b50u)
                    {
                        error = "未找到有效的 ZIP EOCD 签名。";
                        return false;
                    }
                    br.ReadUInt16(); // disk number
                    br.ReadUInt16(); // cd disk
                    ushort totalDisk = br.ReadUInt16();
                    ushort totalEntries = br.ReadUInt16();
                    uint cdSize = br.ReadUInt32();
                    uint cdOffset = br.ReadUInt32();
                    ushort commentLen = br.ReadUInt16();
                    if (totalDisk != totalEntries || commentLen != 0 || (long)cdOffset + cdSize > fs.Length)
                    {
                        error = "ZIP 中央目录边界非法。";
                        return false;
                    }

                    fs.Position = cdOffset;
                    for (int i = 0; i < totalEntries; i++)
                    {
                        uint sig = br.ReadUInt32();
                        if (sig != 0x02014b50u)
                        {
                            error = "中央目录条目 #" + i + " 签名无效。";
                            return false;
                        }
                        br.ReadUInt16(); // ver made by
                        br.ReadUInt16(); // ver needed
                        br.ReadUInt16(); // flags
                        ushort method = br.ReadUInt16();
                        if (method != 0)
                        {
                            error = "不支持非 STORE 压缩方式：" + method;
                            return false;
                        }
                        br.ReadUInt16(); // mod time
                        br.ReadUInt16(); // mod date
                        uint crc = br.ReadUInt32();
                        uint compSize = br.ReadUInt32();
                        uint uncompSize = br.ReadUInt32();
                        ushort nameLen = br.ReadUInt16();
                        ushort extraLen = br.ReadUInt16();
                        ushort entryCommentLen = br.ReadUInt16();
                        br.ReadUInt16(); // disk start
                        br.ReadUInt16(); // int attr
                        br.ReadUInt32(); // ext attr
                        uint localOffset = br.ReadUInt32();
                        byte[] nameBytes = br.ReadBytes(nameLen);
                        string name = Encoding.UTF8.GetString(nameBytes);
                        if (extraLen > 0) br.ReadBytes(extraLen);
                        if (entryCommentLen > 0) br.ReadBytes(entryCommentLen);

                        if (compSize != uncompSize)
                        {
                            error = "条目「" + name + "」压缩/解压尺寸不一致。";
                            return false;
                        }

                        long resumeCdPos = fs.Position;
                        if (localOffset + 30 > fs.Length)
                        {
                            error = "条目「" + name + "」本地头偏移越界。";
                            return false;
                        }
                        fs.Position = localOffset;
                        if (br.ReadUInt32() != 0x04034b50u)
                        {
                            error = "条目「" + name + "」本地文件头签名无效。";
                            return false;
                        }
                        br.ReadUInt16(); // ver
                        br.ReadUInt16(); // flags
                        br.ReadUInt16(); // method
                        br.ReadUInt16(); // time
                        br.ReadUInt16(); // date
                        uint localCrc = br.ReadUInt32();
                        uint localComp = br.ReadUInt32();
                        uint localUncomp = br.ReadUInt32();
                        ushort localNameLen = br.ReadUInt16();
                        ushort localExtraLen = br.ReadUInt16();
                        byte[] localNameBytes = br.ReadBytes(localNameLen);
                        if (localExtraLen > 0) br.ReadBytes(localExtraLen);
                        if (localCrc != crc || localComp != compSize || localUncomp != uncompSize
                            || !string.Equals(Encoding.UTF8.GetString(localNameBytes), name, StringComparison.Ordinal))
                        {
                            error = "条目「" + name + "」本地头与中央目录不一致。";
                            return false;
                        }
                        byte[] payload = br.ReadBytes(checked((int)localComp));
                        if ((uint)payload.Length != localComp)
                        {
                            error = "条目「" + name + "」载荷截断。";
                            return false;
                        }
                        uint actualCrc = ComputeCrc32(payload);
                        if (actualCrc != crc)
                        {
                            error = "条目「" + name + "」CRC32 校验失败。";
                            return false;
                        }

                        entries.Add(new ZipEntrySummary
                        {
                            EntryName = name,
                            SizeBytes = uncompSize,
                            Crc32 = crc
                        });
                        fs.Position = resumeCdPos;
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = "读取 ZIP 校验失败：" + ex.Message;
                return false;
            }
        }

        private static string ClassifyExclusion(CaptureRecord rec, string rootPath, OwnedFileVerifier verifier, DateTime date)
        {
            if (rec.Status == CaptureRecordStatus.Replaced) return "已被重截替换的历史版本";
            if (rec.Status == CaptureRecordStatus.Withdrawn) return "已撤回（备份区内）";
            if (rec.Status == CaptureRecordStatus.NeedsReview) return "待人工核对的冻结项";
            if (rec.IsStaged || rec.Status == CaptureRecordStatus.Staged) return "暂存目录文件";
            if (rec.Ownership != CaptureOwnershipKind.Owned) return "归属未确认或外来文件";
            if (!IsAllowedExportRelativePath(rec.RelativePath)) return "不在允许导出范围（非受管 PNG 或敏感文件）";
            string fullPath;
            string pathErr;
            if (!OwnedFileVerifier.TryResolveSafePath(rootPath, rec.RelativePath, out fullPath, out pathErr))
                return "路径不安全：" + pathErr;
            if (!File.Exists(fullPath))
                return "磁盘文件已不存在";
            if (verifier != null)
            {
                string reason;
                if (verifier.VerifyFileOwnership(rec.CaptureId, rootPath, rec.DeviceId, date, rec.RelativePath, out reason)
                    != CaptureOwnershipKind.Owned)
                {
                    return "归属核验未通过：" + reason;
                }
            }
            return null;
        }

        private static void PublishAtomically(string tmpZip, string targetZip, string backupZip)
        {
            if (!File.Exists(targetZip))
            {
                File.Move(tmpZip, targetZip);
                return;
            }
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                File.Replace(tmpZip, targetZip, backupZip, true);
                TryDeleteQuietly(backupZip);
                return;
            }
            // POSIX 安全发布：先将旧包移到同目录备份，再落位新包；若新包落位失败立即回滚旧包（绝不先删旧包！）
            TryDeleteQuietly(backupZip);
            File.Move(targetZip, backupZip);
            try
            {
                File.Move(tmpZip, targetZip);
                TryDeleteQuietly(backupZip);
            }
            catch
            {
                try
                {
                    if (!File.Exists(targetZip) && File.Exists(backupZip))
                        File.Move(backupZip, targetZip);
                }
                catch { }
                throw;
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

        public static uint ComputeCrc32(byte[] bytes)
        {
            uint crc = 0xffffffffu;
            if (bytes != null)
            {
                for (int i = 0; i < bytes.Length; i++)
                    crc = (crc >> 8) ^ CrcTable[(crc ^ bytes[i]) & 0xffu];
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

        private static void TryDeleteQuietly(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }
    }
}
