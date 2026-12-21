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

        [DllImport("libc", EntryPoint = "realpath", SetLastError = true)]
        private static extern IntPtr PosixRealPath(byte[] pathUtf8, IntPtr resolvedPath);

        [DllImport("libc", EntryPoint = "free")]
        private static extern void PosixFree(IntPtr ptr);

        private static bool TryPosixRealPath(string path, out string finalPath, out string error)
        {
            finalPath = null;
            error = null;
            if (string.IsNullOrWhiteSpace(path))
            {
                error = "路径为空。";
                return false;
            }
            byte[] utf8 = Encoding.UTF8.GetBytes(path + "\0");
            IntPtr ptr = IntPtr.Zero;
            try
            {
                ptr = PosixRealPath(utf8, IntPtr.Zero);
                if (ptr == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    error = "无法解析 POSIX 规范路径（errno=" + err + "），已安全拒绝。";
                    return false;
                }
                int len = 0;
                while (Marshal.ReadByte(ptr, len) != 0)
                    len++;
                var buf = new byte[len];
                if (len > 0)
                    Marshal.Copy(ptr, buf, 0, len);
                finalPath = Encoding.UTF8.GetString(buf);
                if (string.IsNullOrWhiteSpace(finalPath))
                {
                    error = "解析的 POSIX 规范路径为空，已安全拒绝。";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "解析 POSIX 规范路径异常：" + ex.Message;
                return false;
            }
            finally
            {
                if (ptr != IntPtr.Zero)
                {
                    try { PosixFree(ptr); } catch { }
                }
            }
        }

        private const uint ERROR_FILE_NOT_FOUND = 2;
        private const uint ERROR_PATH_NOT_FOUND = 3;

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
                    if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                    {
                        // 直接以 OPEN_REPARSE_POINT 打开句柄，避免 File.Exists 混淆“不存在”与“无权限”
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
                                if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND)
                                {
                                    // 仅确认文件或目录确实不存在时继续检查父目录
                                }
                                else
                                {
                                    error = "无法验证路径属性（Win32 错误 " + err + "），已拒绝操作。";
                                    return false;
                                }
                            }
                            else
                            {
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
                    else
                    {
                        try
                        {
                            FileAttributes attrs = File.GetAttributes(current);
                            if ((attrs & FileAttributes.ReparsePoint) != 0)
                            {
                                error = "检测到符号链接或目录联接点，已拒绝操作。";
                                return false;
                            }
                        }
                        catch (FileNotFoundException)
                        {
                        }
                        catch (DirectoryNotFoundException)
                        {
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
                    string realPath;
                    string rpErr;
                    if (!TryPosixRealPath(canonical, out realPath, out rpErr))
                    {
                        error = rpErr;
                        return false;
                    }
                    canonical = realPath;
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
                string realPath;
                string rpErr;
                if (!TryPosixRealPath(Path.GetFullPath(path), out realPath, out rpErr))
                {
                    error = rpErr;
                    return false;
                }
                var fi = new FileInfo(realPath);
                identity = new FileHandleIdentity
                {
                    FinalPath = realPath,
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
            if (info.nNumberOfLinks == 0)
            {
                error = "文件链接数无效（0），已安全拒绝。";
                return false;
            }
            if (info.nNumberOfLinks > 1)
            {
                error = "检测到硬链接（链接数 " + info.nNumberOfLinks + " > 1），已安全拒绝。";
                return false;
            }

            var sb = new StringBuilder(512);
            uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, FILE_NAME_NORMALIZED);
            if (len >= sb.Capacity)
            {
                sb = new StringBuilder((int)len + 4);
                len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, FILE_NAME_NORMALIZED);
            }
            if (len == 0 || len >= sb.Capacity)
            {
                int err = Marshal.GetLastWin32Error();
                error = "无法解析文件最终规范路径（Win32 错误 " + err + "），已安全拒绝。";
                return false;
            }
            string finalPath = StripExtendedLengthPrefix(sb.ToString());
            if (string.IsNullOrWhiteSpace(finalPath))
            {
                error = "解析的文件最终规范路径为空，已安全拒绝。";
                return false;
            }

            ulong fileIndex = (((ulong)info.nFileIndexHigh) << 32) | info.nFileIndexLow;
            if (info.dwVolumeSerialNumber == 0 && fileIndex == 0)
            {
                error = "无法获取有效卷序列号或文件索引 ID，已安全拒绝。";
                return false;
            }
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

        public static bool TryResolveDirectoryFinalPath(string dirPath, out string finalPath, out string error)
        {
            finalPath = null;
            error = null;
            if (string.IsNullOrWhiteSpace(dirPath))
            {
                error = "目录路径为空。";
                return false;
            }
            try
            {
                string full = StripExtendedLengthPrefix(Path.GetFullPath(dirPath));
                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                {
                    using (SafeFileHandle h = CreateFileW(
                        full,
                        0,
                        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                        IntPtr.Zero,
                        OPEN_EXISTING,
                        FILE_FLAG_BACKUP_SEMANTICS,
                        IntPtr.Zero))
                    {
                        if (h.IsInvalid)
                        {
                            int err = Marshal.GetLastWin32Error();
                            if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND)
                            {
                                finalPath = full;
                                return true;
                            }
                            error = "无法打开目录句柄（Win32 错误 " + err + "）。";
                            return false;
                        }
                        var sb = new StringBuilder(512);
                        uint len = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, FILE_NAME_NORMALIZED);
                        if (len >= sb.Capacity)
                        {
                            sb = new StringBuilder((int)len + 4);
                            len = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, FILE_NAME_NORMALIZED);
                        }
                        if (len == 0 || len >= sb.Capacity)
                        {
                            int err = Marshal.GetLastWin32Error();
                            error = "无法解析目录最终路径（Win32 错误 " + err + "）。";
                            return false;
                        }
                        finalPath = StripExtendedLengthPrefix(sb.ToString());
                        return true;
                    }
                }
                if (!Directory.Exists(full) && !File.Exists(full))
                {
                    // 目录尚不存在时，向上寻找最近已存在祖先并用 realpath 解析（阻断父级符号链接别名）
                    string existing = full;
                    var tailParts = new System.Collections.Generic.List<string>();
                    while (!string.IsNullOrEmpty(existing) && !Directory.Exists(existing) && !File.Exists(existing))
                    {
                        string name = Path.GetFileName(existing);
                        string parent = Path.GetDirectoryName(existing);
                        if (string.IsNullOrEmpty(parent) || string.Equals(parent, existing, StringComparison.Ordinal))
                            break;
                        if (!string.IsNullOrEmpty(name))
                            tailParts.Add(name);
                        existing = parent;
                    }
                    if (!Directory.Exists(existing) && !File.Exists(existing))
                    {
                        error = "无法定位已存在的父目录以解析规范路径：" + full;
                        return false;
                    }
                    string resolvedBase;
                    if (!TryPosixRealPath(existing, out resolvedBase, out error))
                        return false;
                    string combined = resolvedBase;
                    for (int i = tailParts.Count - 1; i >= 0; i--)
                        combined = Path.Combine(combined, tailParts[i]);
                    finalPath = StripExtendedLengthPrefix(Path.GetFullPath(combined));
                    return true;
                }
                return TryPosixRealPath(full, out finalPath, out error);
            }
            catch (Exception ex)
            {
                error = "解析目录最终路径失败：" + ex.Message;
                return false;
            }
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
            string rootRaw = StripExtendedLengthPrefix(Path.GetFullPath(rootNormalized))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string candRaw = StripExtendedLengthPrefix(Path.GetFullPath(candidatePath));
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
            {
                string rootFinal, rootErr;
                if (TryResolveDirectoryFinalPath(rootRaw, out rootFinal, out rootErr) && !string.IsNullOrEmpty(rootFinal))
                    rootRaw = rootFinal.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string candFinal, candErr;
                if (TryResolveDirectoryFinalPath(candRaw, out candFinal, out candErr) && !string.IsNullOrEmpty(candFinal))
                    candRaw = candFinal;
            }
            string prefix = rootRaw + Path.DirectorySeparatorChar;
            return candRaw.StartsWith(prefix, cmp);
        }
    }
}
