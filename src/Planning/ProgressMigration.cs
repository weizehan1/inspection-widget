using System;
using System.Collections.Generic;
using System.IO;
using InspectionWidget.Config;

namespace InspectionWidget.Planning
{
    /// <summary>
    /// v1 → v2 进度快照只读校验、先备份再迁移逻辑。
    /// 保留原日期、轮次、完成状态、已点集合与路径；旧图归属一律标为 Unknown，
    /// 绝不赋予自动覆盖或移动权限，外来路径单独归类隔离。
    /// </summary>
    public static class ProgressMigration
    {
        public const int V1SchemaVersion = 1;
        public const int V2SchemaVersion = 2;

        public static bool NeedsMigration(InspectionProgressSnapshot snapshot)
        {
            return snapshot != null && snapshot.SchemaVersion == V1SchemaVersion;
        }

        /// <summary>先将 v1 原件原子备份至同目录，成功后再允许写入 v2。</summary>
        public static bool TryBackupV1File(
            string progressPath,
            AtomicConfigWriter writer,
            out string backupPath,
            out string error)
        {
            backupPath = null;
            error = null;
            if (string.IsNullOrWhiteSpace(progressPath) || !File.Exists(progressPath))
                return true;
            try
            {
                string dir = Path.GetDirectoryName(progressPath);
                if (string.IsNullOrEmpty(dir)) dir = ".";
                string name = "progress.v1.bak."
                    + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")
                    + "." + Guid.NewGuid().ToString("N").Substring(0, 8)
                    + ".json";
                string candidate = Path.Combine(dir, name);
                byte[] raw = File.ReadAllBytes(progressPath);
                AtomicConfigWriter w = writer ?? new AtomicConfigWriter();
                AtomicWriteResult res = w.WriteAllBytes(candidate, raw);
                if (!res.Written)
                {
                    error = res.Error ?? "备份 v1 进度文件失败。";
                    return false;
                }
                backupPath = candidate;
                return true;
            }
            catch (Exception ex)
            {
                error = "备份 v1 进度文件失败：" + ex.Message;
                return false;
            }
        }

        /// <summary>纯内存 v1 → v2 无损迁移（不碰磁盘）。</summary>
        public static InspectionProgressSnapshot MigrateV1ToV2(
            InspectionProgressSnapshot v1,
            string allowedRootPath,
            out string warning)
        {
            warning = null;
            if (v1 == null)
                throw new ArgumentNullException("v1");
            if (v1.SchemaVersion != V1SchemaVersion)
                return v1;

            var deviceIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var devices = v1.Devices != null ? new List<string>(v1.Devices) : new List<string>();
            for (int i = 0; i < devices.Count; i++)
            {
                string name = devices[i];
                if (!string.IsNullOrWhiteSpace(name) && !deviceIds.ContainsKey(name.Trim()))
                    deviceIds[name.Trim()] = NewDeviceId();
            }

            var records = new List<CaptureRecord>();
            var inRootSavedPaths = new List<string>();
            var externalPaths = new List<string>();
            var savedPaths = v1.SavedPaths != null ? new List<string>(v1.SavedPaths) : new List<string>();
            int unknownCount = 0;
            int externalCount = 0;

            for (int i = 0; i < savedPaths.Count; i++)
            {
                string path = savedPaths[i];
                if (string.IsNullOrWhiteSpace(path))
                    continue;
                string relPath;
                if (!string.IsNullOrWhiteSpace(allowedRootPath)
                    && TryMakeSafeRelative(allowedRootPath, path, out relPath))
                {
                    inRootSavedPaths.Add(path);
                    records.Add(new CaptureRecord
                    {
                        CaptureId = "legacy-" + Guid.NewGuid().ToString("N").Substring(0, 12),
                        DeviceId = null,
                        DeviceName = null,
                        OperationId = "v1-migrate",
                        RelativePath = relPath,
                        RoundId = v1.RoundId,
                        IsStaged = false,
                        CapturedUtc = DateTime.SpecifyKind(v1.Date.Date, DateTimeKind.Utc),
                        Revision = 1,
                        Status = CaptureRecordStatus.Active,
                        Ownership = CaptureOwnershipKind.Unknown
                    });
                    unknownCount++;
                }
                else
                {
                    externalPaths.Add(path);
                    externalCount++;
                }
            }

            if (unknownCount > 0 || externalCount > 0)
            {
                warning = "已从 v1 迁移：保留 " + unknownCount + " 条历史路径（归属未知，不可自动覆盖）"
                    + (externalCount > 0 ? "，隔离 " + externalCount + " 条外来路径（已从正常保存路径剥离）。" : "。");
            }

            return new InspectionProgressSnapshot
            {
                SchemaVersion = V2SchemaVersion,
                Revision = 1,
                LastOperationId = "v1-migrate",
                Date = v1.Date,
                RoundId = v1.RoundId,
                Devices = devices,
                DeviceIds = deviceIds,
                VisitedDevices = v1.VisitedDevices != null ? new List<string>(v1.VisitedDevices) : new List<string>(),
                CompletionPrompted = v1.CompletionPrompted,
                CompletionPending = v1.CompletionPending,
                // P0-02：外来路径彻底从 SavedPaths 剥离，仅保留在 LegacyExternalPaths 隔离清单
                SavedPaths = inRootSavedPaths,
                CaptureRecords = records,
                LatestCaptureByDevice = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                LegacyExternalPaths = externalPaths
            };
        }

        public static string NewDeviceId()
        {
            return "dev-" + Guid.NewGuid().ToString("N").Substring(0, 12);
        }

        private static bool TryMakeSafeRelative(string rootPath, string candidatePath, out string relativePath)
        {
            relativePath = null;
            try
            {
                string rootFull = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string candFull = Path.GetFullPath(candidatePath);
                StringComparison cmp = Environment.OSVersion.Platform == PlatformID.Win32NT
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                string prefix = rootFull + Path.DirectorySeparatorChar;
                if (!candFull.StartsWith(prefix, cmp))
                    return false;
                string rel = candFull.Substring(prefix.Length);
                if (string.IsNullOrWhiteSpace(rel) || rel.Contains(".."))
                    return false;
                relativePath = rel.Replace('\\', '/');
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
