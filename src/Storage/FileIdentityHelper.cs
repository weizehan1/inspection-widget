using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace InspectionWidget.Storage
{
    /// <summary>基于已打开文件句柄获取的物理文件身份信息。</summary>
    public sealed class FileHandleIdentity
    {
        public string FinalPath { get; set; }
        public uint VolumeSerialNumber { get; set; }
        public ulong FileIndex { get; set; }
        public uint NumberOfLinks { get; set; }
        public bool IsReparsePoint { get; set; }
        public long LengthBytes { get; set; }

        public string ToIdentityToken()
        {
            return VolumeSerialNumber.ToString("x8") + ":" + FileIndex.ToString("x16");
        }
    }

    /// <summary>文件身份检查接缝（Windows 生产实现使用真实句柄 Win32 API；测试可注入替身）。</summary>
    public interface IFileIdentityInspector
    {
        bool TryCheckPathNoReparse(string rootNormalized, string fullPath, out string error);
        bool TryInspectOpenStream(FileStream stream, string expectedPath, out FileHandleIdentity identity, out string error);
        bool TryInspectPath(string path, out FileHandleIdentity identity, out string error);
    }

    /// <summary>
    /// 平台文件身份检查器：
    /// - Windows：通过 CreateFileW(OPEN_REPARSE_POINT) / GetFileInformationByHandle /
    ///   GetFinalPathNameByHandleW 严格验证卷序列号、文件索引 ID、硬链接数（>1 拒绝）、
    ///   重解析点与规范最终路径；属性读取失败一律 fail-closed。
    /// - POSIX/Mono：fail-closed 属性校验（拒绝 ReparsePoint）与规范路径检查。
    /// </summary>
    public sealed class PlatformFileIdentityInspector : IFileIdentityInspector
    {
        public static readonly PlatformFileIdentityInspector Instance = new PlatformFileIdentityInspector();

        private const uint GENERIC_READ = 0x80000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint FILE_SHARE_DELETE = 0x00000004;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
        private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
        private const uint FILE_NAME_NORMALIZED = 0x0;

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION
        {
            public uint dwFileAttributes;
            public FILETIME ftCreationTime;
            public FILETIME ftLastAccessTime;
            public FILETIME ftLastWriteTime;
            public uint dwVolumeSerialNumber;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint nNumberOfLinks;
            public uint nFileIndexHigh;
            public uint nFileIndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(
            SafeFileHandle hFile,
            out BY_HANDLE_FILE_INFORMATION lpFileInformation);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(
            SafeFileHandle hFile,
            StringBuilder lpszFilePath,
            uint cchFilePath,
            uint dwFlags);

        public bool TryCheckPathNoReparse(string rootNormalized, string fullPath, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(rootNormalized) || string.IsNullOrWhiteSpace(fullPath))
            {
                error = "路径为空，拒绝操作。";
                return false;
            }

            string current = fullPath;
            StringComparison cmp = Environment.OSVersion.Platform == PlatformID.Win32NT
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            string rootTrimmed = rootNormalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            while (!string.IsNullOrEmpty(current) && current.Length >= rootTrimmed.Length)
            {
                try
                {
                    bool exists = File.Exists(current) || Directory.Exists(current);
                    if (exists)
                    {
                        FileAttributes attrs = File.GetAttributes(current);
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                        {
                            error = "检测到符号链接或目录联接点，已拒绝操作。";
                            return false;
                        }
                        if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                        {
                            // 二次以 OPEN_REPARSE_POINT 句柄确认，防止属性欺骗
                            using (SafeFileHandle h = CreateFileW(
                                current,
                                0,
                                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                IntPtr.Zero,
                                OPEN_EXISTING,
                                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                                IntPtr.Zero))
                            {
                                if (h.IsInvalid)
                                {
                                    int err = Marshal.GetLastWin32Error();
                                    error = "无法验证路径属性（Win32 错误 " + err + "），已拒绝操作。";
                                    return false;
                                }
                                BY_HANDLE_FILE_INFORMATION info;
                                if (!GetFileInformationByHandle(h, out info))
                                {
                                    int err = Marshal.GetLastWin32Error();
                                    error = "无法读取路径句柄信息（Win32 错误 " + err + "），已拒绝操作。";
                                    return false;
                                }
                                if ((info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                                {
                                    error = "检测到重解析点/符号链接/联接点，已拒绝操作。";
                                    return false;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    // fail-closed：无法读取属性绝不当作无重解析点放行
                    error = "无法确认路径属性（" + ex.Message + "），已安全拒绝。";
                    return false;
                }

                string trimmedCur = current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(trimmedCur, rootTrimmed, cmp))
                    break;
                string parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, cmp))
                    break;
                current = parent;
            }
            return true;
        }

        public bool TryInspectOpenStream(FileStream stream, string expectedPath, out FileHandleIdentity identity, out string error)
        {
            identity = null;
            error = null;
            if (stream == null)
            {
                error = "文件流为空。";
                return false;
            }

            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                return TryInspectWindowsHandle(stream.SafeFileHandle, expectedPath, out identity, out error);
            }

            // POSIX/Mono 安全兜底
            try
            {
                string canonical = Path.GetFullPath(expectedPath);
                if (File.Exists(canonical))
                {
                    FileAttributes attrs = File.GetAttributes(canonical);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        error = "检测到符号链接，已拒绝操作。";
                        return false;
                    }
                }
                identity = new FileHandleIdentity
                {
                    FinalPath = canonical,
                    VolumeSerialNumber = 0,
                    FileIndex = 0,
                    NumberOfLinks = 1,
                    IsReparsePoint = false,
                    LengthBytes = stream.Length
                };
                return true;
            }
            catch (Exception ex)
            {
                error = "读取文件身份失败：" + ex.Message;
                return false;
            }
        }

        public bool TryInspectPath(string path, out FileHandleIdentity identity, out string error)
        {
            identity = null;
            error = null;
            if (string.IsNullOrWhiteSpace(path))
            {
                error = "路径为空。";
                return false;
            }

            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                try
                {
                    using (SafeFileHandle h = CreateFileW(
                        path,
                        GENERIC_READ,
                        FILE_SHARE_READ,
                        IntPtr.Zero,
                        OPEN_EXISTING,
                        FILE_FLAG_OPEN_REPARSE_POINT,
                        IntPtr.Zero))
                    {
                        if (h.IsInvalid)
                        {
                            int err = Marshal.GetLastWin32Error();
                            error = "无法打开目标文件句柄（Win32 错误 " + err + "），已安全拒绝。";
                            return false;
                        }
                        return TryInspectWindowsHandle(h, path, out identity, out error);
                    }
                }
                catch (Exception ex)
                {
                    error = "检查目标文件句柄失败：" + ex.Message;
                    return false;
                }
            }

            try
            {
                FileAttributes attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    error = "检测到符号链接，已拒绝操作。";
                    return false;
                }
                var fi = new FileInfo(path);
                identity = new FileHandleIdentity
                {
                    FinalPath = Path.GetFullPath(path),
                    VolumeSerialNumber = 0,
                    FileIndex = 0,
                    NumberOfLinks = 1,
                    IsReparsePoint = false,
                    LengthBytes = fi.Length
                };
                return true;
            }
            catch (Exception ex)
            {
                error = "读取目标文件属性失败：" + ex.Message;
                return false;
            }
        }

        private static bool TryInspectWindowsHandle(
            SafeFileHandle handle,
            string fallbackPath,
            out FileHandleIdentity identity,
            out string error)
        {
            identity = null;
            error = null;
            if (handle == null || handle.IsInvalid)
            {
                error = "文件句柄无效。";
                return false;
            }
            BY_HANDLE_FILE_INFORMATION info;
            if (!GetFileInformationByHandle(handle, out info))
            {
                int err = Marshal.GetLastWin32Error();
                error = "无法读取文件句柄信息（Win32 错误 " + err + "），已安全拒绝。";
                return false;
            }
            bool isReparse = (info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
            if (isReparse)
            {
                error = "检测到重解析点/符号链接，已拒绝操作。";
                return false;
            }
            if (info.nNumberOfLinks > 1)
            {
                error = "检测到硬链接（链接数 " + info.nNumberOfLinks + " > 1），已安全拒绝。";
                return false;
            }

            string finalPath = fallbackPath;
            var sb = new StringBuilder(512);
            uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, FILE_NAME_NORMALIZED);
            if (len >= sb.Capacity)
            {
                sb = new StringBuilder((int)len + 4);
                len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, FILE_NAME_NORMALIZED);
            }
            if (len > 0 && len < sb.Capacity)
            {
                finalPath = StripExtendedLengthPrefix(sb.ToString());
            }

            ulong fileIndex = (((ulong)info.nFileIndexHigh) << 32) | info.nFileIndexLow;
            long length = (long)((((ulong)info.nFileSizeHigh) << 32) | info.nFileSizeLow);

            identity = new FileHandleIdentity
            {
                FinalPath = finalPath,
                VolumeSerialNumber = info.dwVolumeSerialNumber,
                FileIndex = fileIndex,
                NumberOfLinks = info.nNumberOfLinks,
                IsReparsePoint = false,
                LengthBytes = length
            };
            return true;
        }

        public static string StripExtendedLengthPrefix(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                return @"\\" + path.Substring(8);
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
                return path.Substring(4);
            return path;
        }

        public static bool IsPathWithinRoot(string rootNormalized, string candidatePath)
        {
            if (string.IsNullOrWhiteSpace(rootNormalized) || string.IsNullOrWhiteSpace(candidatePath))
                return false;
            StringComparison cmp = Environment.OSVersion.Platform == PlatformID.Win32NT
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            string root = StripExtendedLengthPrefix(Path.GetFullPath(rootNormalized))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string cand = StripExtendedLengthPrefix(Path.GetFullPath(candidatePath));
            string prefix = root + Path.DirectorySeparatorChar;
            return cand.StartsWith(prefix, cmp);
        }
    }
}
