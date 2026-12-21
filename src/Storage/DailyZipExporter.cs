using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using InspectionWidget.Planning;

namespace InspectionWidget.Storage
{
    public sealed class ZipEntrySummary
    {
        public string EntryName { get; set; }
        public uint SizeBytes { get; set; }
        public uint Crc32 { get; set; }
    }

    public sealed class DailyZipManifestEntry
    {
        public string CaptureId { get; set; }
        public int Revision { get; set; }
        public string Sha256Hex { get; set; }
        public string EntryName { get; set; }
        public string DeviceId { get; set; }
        public string DeviceName { get; set; }
        public long LengthBytes { get; set; }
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
        /// <summary>预览确认时固化的精确清单快照：导出前必须逐项强一致核对，任一项变动即中止！</summary>
        public readonly List<DailyZipManifestEntry> Manifest = new List<DailyZipManifestEntry>();
    }

    public sealed class DailyZipExportResult
    {
        public bool Success { get; set; }
        public bool Cancelled { get; set; }
        public bool ManifestStale { get; set; }
        public string OutputZipPath { get; set; }
        public int IncludedFileCount { get; set; }
        public int SkippedCount { get; set; }
        public long ZipSizeBytes { get; set; }
        public string Error { get; set; }
    }

    /// <summary>
    /// 零第三方依赖、强一致流式「打包今日截图 ZIP」导出器（P0-07）：
    /// - 预览确认固化 (CaptureId, Revision, Sha256) 清单；
    /// - 导出在统一目录锁内重载最新状态逐项强一致核对，任一项发生重截/撤回/修订变化或不可用立即中止（严禁静默缩水！）；
    /// - ValidateOutputPath 解析输出父目录最终规范路径，禁止落入源目录及同义别名目录之内；
    /// - 全程流式 64 KiB 分块读取/校验/哈希/写入，限制内存占用，支持取消；
    /// - 全部 IO、路径验证、建目录与原子发布均纳入统一 try/catch，绝不抛出未捕获异常；
    /// - 独立流式读取校验器复核条目数、文件名、大小与 CRC32 后再原子发布（保旧包不丢）。
    /// </summary>
    public static class DailyZipExporter
    {
        private const int StreamBufferSize = 65536;
        private static readonly uint[] CrcTable = BuildCrcTable();

        /// <summary>测试故障注入点：在原子替换发布旧包之前触发异常，验证旧包完好无损。</summary>
        internal static Action<string> PublishFaultInjector { get; set; }

        private sealed class ZipCentralEntry
        {
            public string EntryName;
            public byte[] NameBytes;
            public uint Crc32;
            public uint Size;
            public uint LocalHeaderOffset;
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
                string rootFinal;
                string rootFinalErr;
                if (!PlatformFileIdentityInspector.TryResolveDirectoryFinalPath(rootFull, out rootFinal, out rootFinalErr)
                    || string.IsNullOrEmpty(rootFinal))
                {
                    error = "无法解析截图根目录最终规范路径：" + (rootFinalErr ?? "返回空路径");
                    return false;
                }
                rootFull = rootFinal.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                string outFull = PlatformFileIdentityInspector.StripExtendedLengthPrefix(Path.GetFullPath(outputZipPath));
                if (!outFull.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    error = "输出文件名必须以 .zip 结尾。";
                    return false;
                }

                // 解析输出父目录的最终规范路径，阻断符号链接/联接点/同义别名写回源目录内
                string outParent = Path.GetDirectoryName(outFull);
                if (!string.IsNullOrWhiteSpace(outParent))
                {
                    string checkDir = outParent;
                    while (!string.IsNullOrEmpty(checkDir) && !Directory.Exists(checkDir))
                    {
                        string next = Path.GetDirectoryName(checkDir);
                        if (string.IsNullOrEmpty(next) || string.Equals(next, checkDir, StringComparison.Ordinal))
                            break;
                        checkDir = next;
                    }
                    if (!string.IsNullOrEmpty(checkDir) && Directory.Exists(checkDir))
                    {
                        string parentFinal;
                        string parentErr;
                        if (!PlatformFileIdentityInspector.TryResolveDirectoryFinalPath(checkDir, out parentFinal, out parentErr))
                        {
                            error = "无法验证输出目录最终规范路径：" + parentErr;
                            return false;
                        }
                        string normParentFinal = parentFinal.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        StringComparison cmpP = Environment.OSVersion.Platform == PlatformID.Win32NT
                            ? StringComparison.OrdinalIgnoreCase
                            : StringComparison.Ordinal;
                        if (string.Equals(normParentFinal, rootFull, cmpP)
                            || normParentFinal.StartsWith(rootFull + Path.DirectorySeparatorChar, cmpP))
                        {
                            error = "输出 ZIP 目录（含符号链接/别名目标）位于截图源目录之内，请保存到其他目录。";
                            return false;
                        }
                    }
                }

                StringComparison cmp = Environment.OSVersion.Platform == PlatformID.Win32NT
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (string.Equals(outFull, rootFull, cmp)
                    || outFull.StartsWith(rootFull + Path.DirectorySeparatorChar, cmp))
                {
                    error = "输出 ZIP 路径不能位于截图源目录之内，请保存到其他目录。";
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
            return PreviewExport(rootPath, records, verifier, null, date, outputZipPath);
        }

        public static DailyZipPreview PreviewExport(
            string rootPath,
            IEnumerable<CaptureRecord> records,
            OwnedFileVerifier verifier,
            CaptureTransactionStore txStore,
            DateTime date,
            string outputZipPath)
        {
            var preview = new DailyZipPreview { OutputZipPath = outputZipPath };
            try
            {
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

                if (txStore != null)
                {
                    string migBlockErr;
                    if (txStore.IsLegacyMigrationBlocked(out migBlockErr))
                    {
                        preview.Error = migBlockErr;
                        preview.CanExport = false;
                        return preview;
                    }
                }

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (records != null)
                {
                    foreach (CaptureRecord rec in records)
                    {
                        if (rec == null) continue;
                        string label = rec.RelativePath ?? rec.DeviceName ?? "(未知)";
                        string exclusionReason = ClassifyExclusion(rec, rootPath, verifier, txStore, date);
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
                        preview.Manifest.Add(new DailyZipManifestEntry
                        {
                            CaptureId = rec.CaptureId,
                            Revision = rec.Revision,
                            Sha256Hex = rec.Sha256Hex,
                            EntryName = norm,
                            DeviceId = rec.DeviceId,
                            DeviceName = rec.DeviceName,
                            LengthBytes = rec.LengthBytes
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
            catch (Exception ex)
            {
                preview.CanExport = false;
                preview.Error = "生成打包预览失败：" + ex.Message;
                return preview;
            }
        }

        /// <summary>兼容旧签名：直接按当前记录集合固化清单并执行强一致导出。</summary>
        public static DailyZipExportResult ExportVerifiedManifest(
            string rootPath,
            IEnumerable<CaptureRecord> records,
            OwnedFileVerifier verifier,
            DateTime date,
            string outputZipPath)
        {
            var manifest = new List<DailyZipManifestEntry>();
            var liveList = new List<CaptureRecord>();
            int preSkipped = 0;
            if (records != null)
            {
                foreach (CaptureRecord rec in records)
                {
                    if (rec == null) continue;
                    liveList.Add(rec.Clone());
                    if (rec.Status == CaptureRecordStatus.Active
                        && !rec.IsStaged
                        && rec.Ownership == CaptureOwnershipKind.Owned
                        && IsAllowedExportRelativePath(rec.RelativePath))
                    {
                        manifest.Add(new DailyZipManifestEntry
                        {
                            CaptureId = rec.CaptureId,
                            Revision = rec.Revision,
                            Sha256Hex = rec.Sha256Hex,
                            EntryName = rec.RelativePath.Replace('\\', '/'),
                            DeviceId = rec.DeviceId,
                            DeviceName = rec.DeviceName,
                            LengthBytes = rec.LengthBytes
                        });
                    }
                    else
                    {
                        preSkipped++;
                    }
                }
            }
            DailyZipExportResult res = ExportVerifiedManifest(
                rootPath,
                manifest,
                delegate { return liveList; },
                verifier,
                null,
                date,
                outputZipPath,
                CancellationToken.None);
            res.SkippedCount += preSkipped;
            return res;
        }

        /// <summary>强一致流式 ZIP 导出：按预览固化的 (CaptureId, Revision, Sha256) 清单逐项核对，任何差异即中止。</summary>
        public static DailyZipExportResult ExportVerifiedManifest(
            string rootPath,
            IReadOnlyList<DailyZipManifestEntry> expectedManifest,
            Func<List<CaptureRecord>> reloadLatestRecords,
            OwnedFileVerifier verifier,
            CaptureTransactionStore txStore,
            DateTime date,
            string outputZipPath,
            CancellationToken cancellationToken)
        {
            var result = new DailyZipExportResult { OutputZipPath = outputZipPath };
            string tmpZip = null;
            string bakZip = null;
            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    result.Cancelled = true;
                    result.Error = "已取消打包。";
                    return result;
                }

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
                if (expectedManifest == null || expectedManifest.Count == 0)
                {
                    result.Error = "预览清单为空，暂无通过核验的截图可打包。";
                    return result;
                }

                CaptureDirectoryLock dirLock;
                string lockErr;
                string metaDir = txStore != null ? Path.GetDirectoryName(txStore.JournalPath) : null;
                string progressDir = txStore != null ? txStore.SharedProgressLockDirectory : null;
                bool lockOk = CaptureDirectoryLock.TryAcquireAll(
                    new[] { rootPath, metaDir, progressDir },
                    CaptureDirectoryLock.DefaultTimeout,
                    out dirLock,
                    out lockErr);
                if (!lockOk)
                {
                    result.Error = lockErr;
                    return result;
                }

                using (dirLock)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        result.Cancelled = true;
                        result.Error = "已取消打包。";
                        return result;
                    }

                    if (txStore != null)
                    {
                        string migBlockErr;
                        if (txStore.IsLegacyMigrationBlocked(out migBlockErr))
                        {
                            result.ManifestStale = true;
                            result.Error = migBlockErr;
                            return result;
                        }
                    }

                    // 锁内重载最新状态，逐项核对预览清单（绝不允许静默少打！）
                    List<CaptureRecord> latestRecords = reloadLatestRecords != null ? reloadLatestRecords() : null;
                    if (latestRecords == null)
                    {
                        result.ManifestStale = true;
                        result.Error = "无法读取最新巡检记录，已中止导出，请重试预览。";
                        return result;
                    }

                    var liveById = new Dictionary<string, CaptureRecord>(StringComparer.Ordinal);
                    for (int i = 0; i < latestRecords.Count; i++)
                    {
                        CaptureRecord r = latestRecords[i];
                        if (r != null && !string.IsNullOrEmpty(r.CaptureId))
                            liveById[r.CaptureId] = r;
                    }

                    var verifiedRecords = new List<CaptureRecord>(expectedManifest.Count);
                    var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    for (int i = 0; i < expectedManifest.Count; i++)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            result.Cancelled = true;
                            result.Error = "已取消打包。";
                            return result;
                        }
                        DailyZipManifestEntry item = expectedManifest[i];
                        if (item == null || string.IsNullOrWhiteSpace(item.CaptureId))
                        {
                            result.ManifestStale = true;
                            result.Error = "预览清单条目无效，请重新预览后再导出。";
                            return result;
                        }

                        CaptureRecord live;
                        if (!liveById.TryGetValue(item.CaptureId, out live))
                        {
                            result.ManifestStale = true;
                            result.Error = "截图「" + item.EntryName + "」已被重截、撤回或移除，请重新预览后再打包。";
                            return result;
                        }
                        if (live.Status != CaptureRecordStatus.Active || live.IsStaged || live.Ownership != CaptureOwnershipKind.Owned)
                        {
                            result.ManifestStale = true;
                            result.Error = "截图「" + item.EntryName + "」状态已变更（" + live.Status + "），请重新预览后再打包。";
                            return result;
                        }
                        if (live.Revision != item.Revision)
                        {
                            result.ManifestStale = true;
                            result.Error = "截图「" + item.EntryName + "」修订号已变更（" + item.Revision + " → " + live.Revision + "），请重新预览后再打包。";
                            return result;
                        }
                        if (!string.IsNullOrEmpty(item.Sha256Hex)
                            && !string.Equals(live.Sha256Hex, item.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                        {
                            result.ManifestStale = true;
                            result.Error = "截图「" + item.EntryName + "」内容摘要已变更，请重新预览后再打包。";
                            return result;
                        }
                        if (txStore != null)
                        {
                            string pendingReason;
                            if (txStore.HasPendingOrFrozenFor(rootPath, live.RelativePath, live.CaptureId, out pendingReason))
                            {
                                result.ManifestStale = true;
                                result.Error = "截图「" + item.EntryName + "」存在未完成的事务或冻结项"
                                    + (string.IsNullOrEmpty(pendingReason) ? string.Empty : "（" + pendingReason + "）")
                                    + "，已中止导出。";
                                return result;
                            }
                        }
                        if (!IsAllowedExportRelativePath(live.RelativePath))
                        {
                            result.ManifestStale = true;
                            result.Error = "截图「" + item.EntryName + "」路径不在允许导出范围内，已中止导出。";
                            return result;
                        }
                        string entryName = live.RelativePath.Replace('\\', '/');
                        if (!seenNames.Add(entryName))
                        {
                            result.ManifestStale = true;
                            result.Error = "预览清单存在重复条目「" + entryName + "」，已中止导出。";
                            return result;
                        }

                        // 核验归属与有效 PNG（不把全部图片同时缓存在内存）
                        string verifyReason;
                        byte[] ignoredBytes;
                        FileHandleIdentity identity;
                        CaptureOwnershipKind kind = verifier.VerifyAndReadOwnedFile(
                            live.CaptureId, rootPath, live.DeviceId, date, live.RelativePath,
                            false, true, out ignoredBytes, out identity, out verifyReason);
                        if (kind != CaptureOwnershipKind.Owned)
                        {
                            result.ManifestStale = true;
                            result.Error = "截图「" + entryName + "」导出前复核失败（" + (verifyReason ?? kind.ToString()) + "），已中止打包（请重新预览）。";
                            return result;
                        }
                        verifiedRecords.Add(live);
                    }

                    string fullOut = Path.GetFullPath(outputZipPath);
                    string outDir = Path.GetDirectoryName(fullOut);
                    if (!string.IsNullOrEmpty(outDir))
                        Directory.CreateDirectory(outDir);
                    string tmpDir = string.IsNullOrEmpty(outDir) ? "." : outDir;
                    tmpZip = Path.Combine(tmpDir, ".iw-zip-" + Guid.NewGuid().ToString("N").Substring(0, 10) + ".tmp");
                    bakZip = Path.Combine(tmpDir, ".iw-zip-bak-" + Guid.NewGuid().ToString("N").Substring(0, 10) + ".tmp");

                    var expectedEntries = new List<ZipEntrySummary>(verifiedRecords.Count);
                    var buffer = new byte[StreamBufferSize];

                    // 流式写入临时 ZIP（每张图按 64 KiB 分块读取并同步算 CRC32 与 SHA-256）
                    using (var outFs = new FileStream(tmpZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var bw = new BinaryWriter(outFs, Encoding.UTF8))
                    {
                        var central = new List<ZipCentralEntry>(verifiedRecords.Count);
                        for (int i = 0; i < verifiedRecords.Count; i++)
                        {
                            if (cancellationToken.IsCancellationRequested)
                            {
                                result.Cancelled = true;
                                result.Error = "已取消打包。";
                                TryDeleteQuietly(tmpZip);
                                return result;
                            }

                            CaptureRecord rec = verifiedRecords[i];
                            string entryName = rec.RelativePath.Replace('\\', '/');
                            byte[] nameBytes = Encoding.UTF8.GetBytes(entryName);
                            string srcFull;
                            string srcPathErr;
                            if (!OwnedFileVerifier.TryResolveSafePath(rootPath, rec.RelativePath, verifier.Inspector, out srcFull, out srcPathErr))
                            {
                                result.ManifestStale = true;
                                result.Error = "导出时路径校验失败：「" + entryName + "」" + srcPathErr;
                                TryDeleteQuietly(tmpZip);
                                return result;
                            }

                            uint localOffset = checked((uint)outFs.Position);
                            // 先占位写入本地文件头（写完载荷后再回填真实 CRC32/Size）
                            bw.Write((uint)0x04034b50);
                            bw.Write((ushort)20);
                            bw.Write((ushort)0x0800);  // UTF-8 filename flag
                            bw.Write((ushort)0);       // STORE
                            bw.Write((ushort)0);
                            bw.Write((ushort)0x5421);
                            long crcPos = outFs.Position;
                            bw.Write((uint)0);         // crc32 placeholder
                            bw.Write((uint)0);         // comp size placeholder
                            bw.Write((uint)0);         // uncomp size placeholder
                            bw.Write((ushort)nameBytes.Length);
                            bw.Write((ushort)0);
                            bw.Write(nameBytes);

                            uint crc = 0xffffffffu;
                            long written = 0;
                            string streamSha;
                            using (var shaAlg = System.Security.Cryptography.SHA256.Create())
                            using (var srcFs = new FileStream(srcFull, FileMode.Open, FileAccess.Read, FileShare.Read))
                            {
                                FileHandleIdentity streamId;
                                string idErr;
                                if (!verifier.Inspector.TryInspectOpenStream(srcFs, srcFull, out streamId, out idErr))
                                {
                                    result.ManifestStale = true;
                                    result.Error = "流式读取「" + entryName + "」身份校验失败：" + idErr;
                                    TryDeleteQuietly(tmpZip);
                                    return result;
                                }
                                int read;
                                while ((read = srcFs.Read(buffer, 0, buffer.Length)) > 0)
                                {
                                    if (cancellationToken.IsCancellationRequested)
                                    {
                                        result.Cancelled = true;
                                        result.Error = "已取消打包。";
                                        TryDeleteQuietly(tmpZip);
                                        return result;
                                    }
                                    outFs.Write(buffer, 0, read);
                                    shaAlg.TransformBlock(buffer, 0, read, buffer, 0);
                                    crc = UpdateCrc32(crc, buffer, 0, read);
                                    written += read;
                                }
                                shaAlg.TransformFinalBlock(new byte[0], 0, 0);
                                streamSha = BytesToHex(shaAlg.Hash);
                            }
                            crc ^= 0xffffffffu;
                            uint size = checked((uint)written);

                            // 二次确认流式读取的 EXACT 字节与预期清单完全一致（消除检查与写入间隙竞态）
                            if (!string.IsNullOrEmpty(rec.Sha256Hex)
                                && !string.Equals(streamSha, rec.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                            {
                                result.ManifestStale = true;
                                result.Error = "截图「" + entryName + "」在打包读取期间发生变化，已中止导出，请重新预览。";
                                TryDeleteQuietly(tmpZip);
                                return result;
                            }

                            long afterPayload = outFs.Position;
                            outFs.Position = crcPos;
                            bw.Write(crc);
                            bw.Write(size);
                            bw.Write(size);
                            outFs.Position = afterPayload;

                            central.Add(new ZipCentralEntry
                            {
                                EntryName = entryName,
                                NameBytes = nameBytes,
                                Crc32 = crc,
                                Size = size,
                                LocalHeaderOffset = localOffset
                            });
                            expectedEntries.Add(new ZipEntrySummary
                            {
                                EntryName = entryName,
                                SizeBytes = size,
                                Crc32 = crc
                            });
                        }

                        uint cdStart = checked((uint)outFs.Position);
                        for (int i = 0; i < central.Count; i++)
                        {
                            ZipCentralEntry c = central[i];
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
                        uint cdSize = checked((uint)outFs.Position - cdStart);

                        bw.Write((uint)0x06054b50);
                        bw.Write((ushort)0);
                        bw.Write((ushort)0);
                        bw.Write((ushort)central.Count);
                        bw.Write((ushort)central.Count);
                        bw.Write(cdSize);
                        bw.Write(cdStart);
                        bw.Write((ushort)0);
                        bw.Flush();
                        outFs.Flush(true);
                    }

                    // 独立流式读取器复核全部条目与 CRC32，通过后才原子替换发布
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
                    result.IncludedFileCount = verifiedRecords.Count;
                    result.ZipSizeBytes = new FileInfo(fullOut).Length;
                    return result;
                }
            }
            catch (OperationCanceledException)
            {
                TryDeleteQuietly(tmpZip);
                result.Cancelled = true;
                result.Error = "已取消打包。";
                return result;
            }
            catch (Exception ex)
            {
                TryDeleteQuietly(tmpZip);
                result.Error = "打包失败：" + ex.Message;
                return result;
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
                        // 流式核对载荷 CRC32（64 KiB 缓冲，限制内存）
                        uint actualCrc = 0xffffffffu;
                        uint remaining = localComp;
                        var buf = new byte[StreamBufferSize];
                        while (remaining > 0)
                        {
                            int toRead = (int)Math.Min((uint)buf.Length, remaining);
                            int read = fs.Read(buf, 0, toRead);
                            if (read <= 0)
                            {
                                error = "条目「" + name + "」载荷截断。";
                                return false;
                            }
                            actualCrc = UpdateCrc32(actualCrc, buf, 0, read);
                            remaining -= (uint)read;
                        }
                        actualCrc ^= 0xffffffffu;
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

        private static string ClassifyExclusion(CaptureRecord rec, string rootPath, OwnedFileVerifier verifier, CaptureTransactionStore txStore, DateTime date)
        {
            if (rec.Status == CaptureRecordStatus.Replaced) return "已被重截替换的历史版本";
            if (rec.Status == CaptureRecordStatus.Withdrawn) return "已撤回（备份区内）";
            if (rec.Status == CaptureRecordStatus.NeedsReview) return "待人工核对的冻结项";
            if (txStore != null)
            {
                string pendingReason;
                if (txStore.HasPendingOrFrozenFor(rootPath, rec.RelativePath, rec.CaptureId, out pendingReason))
                    return string.IsNullOrEmpty(pendingReason) ? "存在未终结事务或冻结项" : ("不可导出：" + pendingReason);
            }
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
            Action<string> hook = PublishFaultInjector;
            if (hook != null)
                hook("before-publish");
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
                if (hook != null)
                    hook("after-backup-before-move");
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
            if (bytes == null || bytes.Length == 0)
                return 0u;
            return UpdateCrc32(0xffffffffu, bytes, 0, bytes.Length) ^ 0xffffffffu;
        }

        private static uint UpdateCrc32(uint crc, byte[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i++)
                crc = (crc >> 8) ^ CrcTable[(crc ^ buffer[offset + i]) & 0xffu];
            return crc;
        }

        private static string BytesToHex(byte[] bytes)
        {
            if (bytes == null) return string.Empty;
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
                sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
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
