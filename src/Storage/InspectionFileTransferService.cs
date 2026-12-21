using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using InspectionWidget.Config;

namespace InspectionWidget.Storage
{
    public enum UsbSyncStatus
    {
        Success = 0,
        UsbRootNotConfigured = 1,
        UsbRootNotFound = 2,
        UsbTodayFolderMissing = 3,
        TargetRootNotConfigured = 4,
        Error = 5
    }

    public sealed class UsbSyncResult
    {
        public UsbSyncStatus Status;
        public int CopiedFileCount;
        public int SkippedFileCount;
        public string SourceDirectory;
        public string TargetDirectory;
        public string SampleSavedFilePath;
        public string Error;
    }

    /// <summary>
    /// U盘巡检目录增量同步服务（从 U盘当日目录同步至本地截图根目录）。
    /// </summary>
    public sealed class InspectionFileTransferService
    {
        private const int MaxCollisionSequence = 10000;
        public const int MaxRecursionDepth = 64;

        internal static bool PathsOverlap(string pathA, string pathB)
        {
            if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB))
                return false;
            return IsSameOrSubPath(pathA, pathB) || IsSameOrSubPath(pathB, pathA);
        }

        public UsbSyncResult SyncFromUsb(
            string usbRootPath,
            string targetRootPath,
            string folderPattern,
            DateTime date)
        {
            if (string.IsNullOrWhiteSpace(usbRootPath))
            {
                return new UsbSyncResult
                {
                    Status = UsbSyncStatus.UsbRootNotConfigured,
                    Error = "尚未设置 U盘目录。"
                };
            }
            if (string.IsNullOrWhiteSpace(targetRootPath))
            {
                return new UsbSyncResult
                {
                    Status = UsbSyncStatus.TargetRootNotConfigured,
                    Error = "尚未设置截图保存根目录。"
                };
            }

            string sourceDir;
            string targetDir;
            string dateFolder;
            try
            {
                if (PathsOverlap(usbRootPath, targetRootPath))
                {
                    return new UsbSyncResult
                    {
                        Status = UsbSyncStatus.Error,
                        Error = "U盘目录不能与截图根目录相同或互相包含。"
                    };
                }
                if (!Directory.Exists(usbRootPath))
                {
                    return new UsbSyncResult
                    {
                        Status = UsbSyncStatus.UsbRootNotFound,
                        Error = "未找到 U盘目录，请检查U盘或右键重设。"
                    };
                }

                dateFolder = FormatDateFolder(folderPattern, date);
                sourceDir = Path.Combine(usbRootPath, dateFolder);
                targetDir = Path.Combine(targetRootPath, dateFolder);
            }
            catch (Exception ex)
            {
                return new UsbSyncResult
                {
                    Status = UsbSyncStatus.Error,
                    Error = "路径无效：" + ex.Message
                };
            }

            if (!Directory.Exists(sourceDir))
            {
                return new UsbSyncResult
                {
                    Status = UsbSyncStatus.UsbTodayFolderMissing,
                    SourceDirectory = sourceDir,
                    TargetDirectory = targetDir,
                    Error = "U盘中暂无今日巡检目录：" + dateFolder
                };
            }

            if (IsReparsePoint(sourceDir))
            {
                return new UsbSyncResult
                {
                    Status = UsbSyncStatus.Error,
                    SourceDirectory = sourceDir,
                    TargetDirectory = targetDir,
                    Error = "U盘今日目录不能为符号链接或目录联接点。"
                };
            }

            if (IsSameOrSubPath(sourceDir, targetDir) || IsSameOrSubPath(targetDir, sourceDir))
            {
                return new UsbSyncResult
                {
                    Status = UsbSyncStatus.Error,
                    SourceDirectory = sourceDir,
                    TargetDirectory = targetDir,
                    Error = "U盘目录与当前截图目录不能重叠。"
                };
            }

            int copiedCount = 0;
            int skippedCount = 0;
            string samplePath = null;
            try
            {
                SyncDirectoryIncremental(sourceDir, targetDir, targetDir, 0,
                    ref copiedCount, ref skippedCount, ref samplePath);
                return new UsbSyncResult
                {
                    Status = UsbSyncStatus.Success,
                    CopiedFileCount = copiedCount,
                    SkippedFileCount = skippedCount,
                    SourceDirectory = sourceDir,
                    TargetDirectory = targetDir,
                    SampleSavedFilePath = samplePath,
                    Error = null
                };
            }
            catch (Exception ex)
            {
                return new UsbSyncResult
                {
                    Status = UsbSyncStatus.Error,
                    CopiedFileCount = copiedCount,
                    SkippedFileCount = skippedCount,
                    SourceDirectory = sourceDir,
                    TargetDirectory = targetDir,
                    SampleSavedFilePath = samplePath,
                    Error = "U盘同步失败：" + ex.Message
                };
            }
        }

        public static string ResolveTodayDirectory(string rootPath, string folderPattern, DateTime date)
        {
            return Path.Combine(rootPath, FormatDateFolder(folderPattern, date));
        }

        public static string FormatDateFolder(string folderPattern, DateTime date)
        {
            string pattern = FolderNamePattern.Validate(folderPattern) == null
                ? folderPattern
                : FolderNamePattern.Default;
            return FolderNamePattern.Format(pattern, date);
        }

        private static void SplitFileNameForSuffix(string fileName, out string baseName, out string ext)
        {
            if (fileName.StartsWith(".", StringComparison.Ordinal) && fileName.IndexOf('.', 1) < 0)
            {
                baseName = fileName;
                ext = string.Empty;
                return;
            }
            baseName = Path.GetFileNameWithoutExtension(fileName);
            ext = Path.GetExtension(fileName);
        }

        private static string FormatNumberedFileName(string fileName, int seq)
        {
            if (seq == 0)
                return fileName;
            string baseName;
            string ext;
            SplitFileNameForSuffix(fileName, out baseName, out ext);
            return baseName + "-" + seq + ext;
        }

        private static string AllocateUniqueDirectoryPath(string targetDir, string dirName)
        {
            for (int seq = 0; seq <= MaxCollisionSequence; seq++)
            {
                string name = seq == 0 ? dirName : dirName + "-" + seq;
                string candidate = Path.Combine(targetDir, name);
                EnsurePathWithinLimit(candidate, true);
                if (!Directory.Exists(candidate) && !File.Exists(candidate))
                    return candidate;
            }
            throw new IOException("目标目录同名文件夹过多，无法分配新名称：" + dirName);
        }

        private static string CopyFileAtomicallyToUniquePath(string srcFile, string targetDir, string fileName)
        {
            Directory.CreateDirectory(targetDir);
            string tmpPath = Path.Combine(targetDir, ".iw-copy-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");
            EnsurePathWithinLimit(tmpPath, false);
            File.Copy(srcFile, tmpPath, false);
            try
            {
                for (int seq = 0; seq <= MaxCollisionSequence; seq++)
                {
                    string nextName = FormatNumberedFileName(fileName, seq);
                    string candidate = Path.Combine(targetDir, nextName);
                    EnsurePathWithinLimit(candidate, false);
                    if (File.Exists(candidate) || Directory.Exists(candidate))
                        continue;
                    try
                    {
                        File.Move(tmpPath, candidate);
                        return candidate;
                    }
                    catch (IOException)
                    {
                        if (File.Exists(candidate) || Directory.Exists(candidate))
                            continue;
                        throw;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        if (Directory.Exists(candidate))
                            continue;
                        throw;
                    }
                }
                throw new IOException("目标目录同名文件过多，无法分配新文件名：" + fileName);
            }
            finally
            {
                TryDeleteQuietly(tmpPath);
            }
        }

        private static void SyncDirectoryIncremental(
            string sourceDir,
            string destDir,
            string destRoot,
            int depth,
            ref int copiedCount,
            ref int skippedCount,
            ref string samplePath)
        {
            if (depth > MaxRecursionDepth)
                throw new IOException("U盘目录嵌套层级过深，已中止同步。");

            string[] files = Directory.GetFiles(sourceDir);
            string[] subDirs = Directory.GetDirectories(sourceDir);

            for (int i = 0; i < files.Length; i++)
            {
                string srcFile = files[i];
                string fileName = Path.GetFileName(srcFile);
                if (string.IsNullOrEmpty(fileName))
                    continue;

                if (Directory.Exists(destDir) && TryFindMatchingSibling(srcFile, destDir, fileName))
                {
                    skippedCount++;
                    continue;
                }

                Directory.CreateDirectory(destDir);
                string saved = CopyFileAtomicallyToUniquePath(srcFile, destDir, fileName);
                if (samplePath == null)
                    samplePath = saved;
                copiedCount++;
            }

            for (int i = 0; i < subDirs.Length; i++)
            {
                string subDir = subDirs[i];
                if (IsReparsePoint(subDir) || IsSameOrSubPath(subDir, destRoot))
                    continue;
                string dirName = Path.GetFileName(TrimTrailingSeparators(subDir));
                if (string.IsNullOrEmpty(dirName) || dirName == "." || dirName == ".."
                    || string.Equals(dirName, CaptureTransactionStore.WithdrawnFolderName, StringComparison.OrdinalIgnoreCase))
                    continue;

                string destSubDir = Path.Combine(destDir, dirName);
                if (File.Exists(destSubDir))
                    destSubDir = AllocateUniqueDirectoryPath(destDir, dirName);

                SyncDirectoryIncremental(
                    subDir,
                    destSubDir,
                    destRoot,
                    depth + 1,
                    ref copiedCount,
                    ref skippedCount,
                    ref samplePath);
            }
        }

        private static bool TryFindMatchingSibling(string srcFile, string destDir, string fileName)
        {
            for (int seq = 0; seq <= MaxCollisionSequence; seq++)
            {
                string candidate = Path.Combine(destDir, FormatNumberedFileName(fileName, seq));
                if (candidate.Length > DeviceNameValidator.MaxFullPathLength)
                    break;
                if (Directory.Exists(candidate))
                    continue;
                if (!File.Exists(candidate))
                {
                    if (seq == 0)
                        return false;
                    break;
                }
                if (FilesHaveSameContent(srcFile, candidate))
                    return true;
            }
            return false;
        }

        private static bool FilesHaveSameContent(string fileA, string fileB)
        {
            try
            {
                var infoA = new FileInfo(fileA);
                var infoB = new FileInfo(fileB);
                if (infoA.Length != infoB.Length)
                    return false;
                if (infoA.Length == 0)
                    return true;
                byte[] hashA = ComputeFileSha256(fileA);
                byte[] hashB = ComputeFileSha256(fileB);
                if (hashA.Length != hashB.Length)
                    return false;
                for (int i = 0; i < hashA.Length; i++)
                {
                    if (hashA[i] != hashB[i])
                        return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static byte[] ComputeFileSha256(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                return sha.ComputeHash(stream);
            }
        }

        private static void EnsurePathWithinLimit(string path, bool isDirectory)
        {
            int limit = isDirectory ? DeviceNameValidator.MaxFullPathLength - 12 : DeviceNameValidator.MaxFullPathLength;
            if (path.Length > limit)
                throw new PathTooLongException("目标路径过长（" + path.Length + " 字符，上限 " + limit + "）：" + path);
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

        private static bool IsReparsePoint(string path)
        {
            try
            {
                FileAttributes attrs = File.GetAttributes(path);
                return (attrs & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                return false;
            }
        }

        private static string TrimTrailingSeparators(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static string NormalizeFullPath(string path)
        {
            string full = Path.GetFullPath(path);
            string trimmed = TrimTrailingSeparators(full);
            return string.IsNullOrEmpty(trimmed) ? full : trimmed;
        }

        /// <summary>判断 candidate 是否等于 ancestor 或位于 ancestor 之下。</summary>
        private static bool IsSameOrSubPath(string ancestor, string candidate)
        {
            try
            {
                StringComparison cmp = PathComparison();
                string anc = NormalizeFullPath(ancestor);
                string cand = NormalizeFullPath(candidate);
                if (string.Equals(anc, cand, cmp))
                    return true;
                string ancWithSep = anc.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? anc
                    : anc + Path.DirectorySeparatorChar;
                return cand.StartsWith(ancWithSep, cmp);
            }
            catch
            {
                return false;
            }
        }

        private static StringComparison PathComparison()
        {
            return Environment.OSVersion.Platform == PlatformID.Win32NT
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
        }
    }
}
