using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace InspectionWidget.Storage
{
    /// <summary>
    /// 统一规范根目录级跨进程协作锁（P0-04 / P2-01）：
    /// - 锁顺序固定：进程内门 → 跨进程 OS 文件锁（FileShare.None）→ Windows 命名 Mutex；
    /// - WaitOne/获取超时明确返回失败（绝不继续写入）；
    /// - 捕获 AbandonedMutexException 时标记 WasAbandoned=true，调用方必须先执行故障恢复再接管；
    /// - 跨 Windows、macOS、Linux 全平台真跨进程互斥（不依赖 Mono Unix 命名 Mutex）；
    /// - 持有线程 Dispose 时必按逆序释放所有锁，杜绝泄漏与误解锁。
    /// </summary>
    public sealed class CaptureDirectoryLock : IDisposable
    {
        private static readonly object RegistryGate = new object();
        private static readonly Dictionary<string, object> InProcessGates = new Dictionary<string, object>(StringComparer.Ordinal);
        [ThreadStatic]
        private static Dictionary<string, int> _threadHeldCounts;

        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

        private readonly object _inProcessGate;
        private readonly bool _inProcessAcquired;
        private readonly bool _isReentrant;
        private FileStream _lockFile;
        private Mutex _mutex;
        private bool _mutexAcquired;
        private CaptureDirectoryLock _nestedLock;
        private bool _disposed;

        public bool WasAbandoned { get; private set; }
        public string CanonicalKey { get; private set; }

        private CaptureDirectoryLock(
            string canonicalKey,
            object inProcessGate,
            bool inProcessAcquired,
            FileStream lockFile,
            Mutex mutex,
            bool mutexAcquired,
            bool wasAbandoned,
            bool isReentrant = false)
        {
            CanonicalKey = canonicalKey;
            _inProcessGate = inProcessGate;
            _inProcessAcquired = inProcessAcquired;
            _lockFile = lockFile;
            _mutex = mutex;
            _mutexAcquired = mutexAcquired;
            WasAbandoned = wasAbandoned;
            _isReentrant = isReentrant;
        }

        /// <summary>为指定截图根目录生成隔离的元数据子目录（避免不同根目录共用无隔离日志/索引）。</summary>
        public static string BuildIsolatedMetadataDir(string baseAppDataDir, string rootPath)
        {
            string scope = NormalizeScopeKey(rootPath);
            string hash = BuildScopeHash(scope);
            return Path.Combine(baseAppDataDir ?? ".", "roots", hash);
        }

        /// <summary>固定锁序获取「规范根目录锁 + 共享元数据锁」（防死锁按字典序排序）。</summary>
        public static bool TryAcquirePair(
            string rootPath,
            string metadataDir,
            TimeSpan timeout,
            out CaptureDirectoryLock handle,
            out string error)
        {
            return TryAcquireAll(new[] { rootPath, metadataDir }, timeout, out handle, out error);
        }

        /// <summary>固定字典序获取任意数量规范锁（自动去重，彻底杜绝多根共享 progress.json 锁不一致或死锁）。</summary>
        public static bool TryAcquireAll(
            IEnumerable<string> paths,
            TimeSpan timeout,
            out CaptureDirectoryLock handle,
            out string error)
        {
            handle = null;
            error = null;
            var distinct = new SortedDictionary<string, string>(StringComparer.Ordinal);
            if (paths != null)
            {
                foreach (string p in paths)
                {
                    if (string.IsNullOrWhiteSpace(p))
                        continue;
                    string key = NormalizeScopeKey(p);
                    if (!distinct.ContainsKey(key))
                        distinct[key] = p;
                }
            }
            if (distinct.Count == 0)
                return TryAcquire("default", timeout, out handle, out error);

            var acquired = new List<CaptureDirectoryLock>(distinct.Count);
            foreach (var kv in distinct)
            {
                CaptureDirectoryLock next;
                if (!TryAcquire(kv.Value, timeout, out next, out error))
                {
                    for (int i = acquired.Count - 1; i >= 0; i--)
                        acquired[i].Dispose();
                    return false;
                }
                acquired.Add(next);
            }

            CaptureDirectoryLock head = acquired[0];
            CaptureDirectoryLock tail = head;
            bool abandoned = head.WasAbandoned;
            for (int i = 1; i < acquired.Count; i++)
            {
                abandoned = abandoned || acquired[i].WasAbandoned;
                tail._nestedLock = acquired[i];
                tail = acquired[i];
            }
            head.WasAbandoned = abandoned;
            handle = head;
            return true;
        }

        public static string NormalizeScopeKey(string rootOrJournalDir)
        {
            if (string.IsNullOrWhiteSpace(rootOrJournalDir))
                return "default";
            string full;
            try
            {
                full = FileIdentityHelper.StripExtendedLengthPrefix(Path.GetFullPath(rootOrJournalDir));
            }
            catch
            {
                full = rootOrJournalDir.Trim();
            }
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                full = full.ToLowerInvariant();
            return full;
        }

        public static string BuildScopeHash(string canonicalScope)
        {
            byte[] data = Encoding.UTF8.GetBytes(canonicalScope ?? string.Empty);
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data);
                var sb = new StringBuilder(24);
                for (int i = 0; i < 12; i++)
                    sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public static string BuildMutexName(string canonicalScope)
        {
            string prefix = Environment.OSVersion.Platform == PlatformID.Win32NT
                ? "Local\\InspectionWidget_Cap_"
                : "InspectionWidget_Cap_";
            return prefix + BuildScopeHash(canonicalScope);
        }

        private static string BuildLockFilePath(string canonicalScope)
        {
            string lockDir = Path.Combine(Path.GetTempPath(), "iw-dir-locks");
            Directory.CreateDirectory(lockDir);
            return Path.Combine(lockDir, BuildScopeHash(canonicalScope) + ".lock");
        }

        public static bool TryAcquire(string rootPath, TimeSpan timeout, out CaptureDirectoryLock handle, out string error)
        {
            handle = null;
            error = null;
            string canonicalKey = NormalizeScopeKey(rootPath);

            // 同线程重入支持：避免回调内嵌套获取同一规范键时 POSIX FileShare.None 自锁超时，
            // 跨线程与跨进程仍严格互斥。
            if (_threadHeldCounts == null)
                _threadHeldCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            int heldCount;
            if (_threadHeldCounts.TryGetValue(canonicalKey, out heldCount) && heldCount > 0)
            {
                _threadHeldCounts[canonicalKey] = heldCount + 1;
                handle = new CaptureDirectoryLock(canonicalKey, null, false, null, null, false, false, true);
                return true;
            }

            object gate;
            lock (RegistryGate)
            {
                if (!InProcessGates.TryGetValue(canonicalKey, out gate))
                {
                    gate = new object();
                    InProcessGates[canonicalKey] = gate;
                }
            }

            if (timeout < TimeSpan.Zero)
                timeout = DefaultTimeout;

            bool inProcessAcquired = false;
            FileStream lockFile = null;
            Mutex mutex = null;
            bool mutexAcquired = false;
            bool wasAbandoned = false;
            DateTime deadlineUtc = DateTime.UtcNow + timeout;

            try
            {
                Monitor.TryEnter(gate, timeout, ref inProcessAcquired);
                if (!inProcessAcquired)
                {
                    error = "当前目录正在被另一操作占用，请稍后重试。";
                    return false;
                }

                // 跨平台 OS 文件锁（FileShare.None + byte-range Lock）：Windows/macOS/Linux 均提供真跨进程互斥
                string lockPath = BuildLockFilePath(canonicalKey);
                while (true)
                {
                    FileStream candidate = null;
                    try
                    {
                        candidate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                        if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                        {
                            // POSIX/Mono 下显式加字节范围锁以保证真跨进程互斥
                            candidate.Lock(0, 1);
                        }
                        lockFile = candidate;
                        candidate = null;
                        break;
                    }
                    catch (IOException)
                    {
                        if (candidate != null)
                        {
                            try { candidate.Dispose(); } catch { }
                        }
                        if (DateTime.UtcNow >= deadlineUtc)
                        {
                            error = "跨进程目录锁等待超时，已拒绝写入以防并发损坏。";
                            return false;
                        }
                        Thread.Sleep(25);
                    }
                }

                // Windows 上额外持命名 Mutex 以感知 AbandonedMutexException
                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                {
                    TimeSpan remaining = deadlineUtc - DateTime.UtcNow;
                    if (remaining < TimeSpan.Zero)
                        remaining = TimeSpan.Zero;

                    string mutexName = BuildMutexName(canonicalKey);
                    mutex = new Mutex(false, mutexName);
                    try
                    {
                        mutexAcquired = mutex.WaitOne(remaining);
                    }
                    catch (AbandonedMutexException)
                    {
                        mutexAcquired = true;
                        wasAbandoned = true;
                    }

                    if (!mutexAcquired)
                    {
                        error = "跨进程目录锁等待超时，已拒绝写入以防并发损坏。";
                        return false;
                    }
                }

                _threadHeldCounts[canonicalKey] = 1;
                handle = new CaptureDirectoryLock(canonicalKey, gate, true, lockFile, mutex, mutexAcquired, wasAbandoned, false);
                lockFile = null;
                mutex = null;
                inProcessAcquired = false;
                return true;
            }
            catch (Exception ex)
            {
                error = "获取目录互斥锁失败，已拒绝写入：" + ex.Message;
                return false;
            }
            finally
            {
                if (mutex != null)
                {
                    if (mutexAcquired)
                    {
                        try { mutex.ReleaseMutex(); } catch { }
                    }
                    try { mutex.Dispose(); } catch { }
                }
                if (lockFile != null)
                {
                    try { lockFile.Dispose(); } catch { }
                }
                if (inProcessAcquired)
                {
                    try { Monitor.Exit(gate); } catch { }
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_nestedLock != null)
            {
                try { _nestedLock.Dispose(); } catch { }
                _nestedLock = null;
            }
            if (_isReentrant)
            {
                if (_threadHeldCounts != null)
                {
                    int held;
                    if (_threadHeldCounts.TryGetValue(CanonicalKey, out held) && held > 1)
                        _threadHeldCounts[CanonicalKey] = held - 1;
                    else
                        _threadHeldCounts.Remove(CanonicalKey);
                }
                return;
            }
            if (_threadHeldCounts != null)
                _threadHeldCounts.Remove(CanonicalKey);
            try
            {
                if (_mutex != null)
                {
                    if (_mutexAcquired)
                    {
                        try { _mutex.ReleaseMutex(); } catch { }
                        _mutexAcquired = false;
                    }
                    try { _mutex.Dispose(); } catch { }
                    _mutex = null;
                }
            }
            finally
            {
                try
                {
                    if (_lockFile != null)
                    {
                        if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                        {
                            try { _lockFile.Unlock(0, 1); } catch { }
                        }
                        _lockFile.Dispose();
                        _lockFile = null;
                    }
                }
                finally
                {
                    if (_inProcessAcquired && _inProcessGate != null)
                    {
                        try { Monitor.Exit(_inProcessGate); } catch { }
                    }
                }
            }
        }
    }

    internal static class FileIdentityHelper
    {
        public static string StripExtendedLengthPrefix(string path)
        {
            return PlatformFileIdentityInspector.StripExtendedLengthPrefix(path);
        }
    }
}
