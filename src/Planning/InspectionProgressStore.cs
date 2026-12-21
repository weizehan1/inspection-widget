using System;
using System.IO;
using System.Runtime.Serialization.Json;
using InspectionWidget.Config;

namespace InspectionWidget.Planning
{
    /// <summary>
    /// 每日进度的独立文件存储（不写入 config、不写交换文件）：
    /// DataContract JSON、UTF-8（无 BOM）、同目录临时文件 + 刷盘 + 原子替换，
    /// 失败时清理临时文件并如实返回错误，绝不覆盖坏原件后伪报成功。
    /// <para>契约：首次文件不存在时 <see cref="TryLoad"/> 返回 true、
    /// <c>snapshot == null</c>、<c>error == null</c>；读取到无法解析或空文件时返回
    /// false 并给出可读错误，不抛异常。</para>
    /// </summary>
    public sealed class InspectionProgressStore
    {
        /// <summary>进度文件大小上限：正常状态只有设备名/路径，超过即视为异常文件。</summary>
        public const long MaxFileBytes = 1L * 1024L * 1024L;

        private readonly string _path;
        private readonly AtomicConfigWriter _writer;
        private byte[] _lastLoadedBytes;

        public InspectionProgressStore(string path)
            : this(path, new AtomicConfigWriter())
        {
        }

        /// <summary>测试注入点：使用给定原子写入器（公开构造保持生产语义）。</summary>
        internal InspectionProgressStore(string path, AtomicConfigWriter writer)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("进度文件路径为空。", "path");
            _path = path;
            _writer = writer ?? new AtomicConfigWriter();
        }

        /// <summary>进度文件完整路径（供日志/诊断显示）。</summary>
        public string Path
        {
            get { return _path; }
        }

        public bool TryLoad(out InspectionProgressSnapshot snapshot, out string error)
        {
            snapshot = null;
            error = null;
            _lastLoadedBytes = null;
            try
            {
                if (!File.Exists(_path)) return true;
                var info = new FileInfo(_path);
                if (info.Length == 0)
                {
                    _lastLoadedBytes = new byte[0];
                    error = "巡检进度文件为空，未恢复。";
                    return false;
                }
                if (info.Length > MaxFileBytes)
                {
                    error = "巡检进度文件超过 1 MiB 上限，未读取。";
                    return false;
                }

                byte[] rawBytes = File.ReadAllBytes(_path);
                _lastLoadedBytes = rawBytes;
                var serializer = new DataContractJsonSerializer(typeof(InspectionProgressSnapshot));
                using (var stream = new MemoryStream(rawBytes, false))
                {
                    var loaded = serializer.ReadObject(stream) as InspectionProgressSnapshot;
                    if (loaded == null)
                    {
                        error = "巡检进度文件内容为空，未恢复。";
                        return false;
                    }
                    snapshot = loaded;
                    return true;
                }
            }
            catch (Exception ex)
            {
                snapshot = null;
                error = "读取巡检进度失败：" + ex.Message;
                return false;
            }
        }

        public bool TryBackupCorruptCopy(out string backupPath, out string error)
        {
            backupPath = null;
            error = null;
            try
            {
                if (!File.Exists(_path))
                    return true;

                string dir = System.IO.Path.GetDirectoryName(_path);
                if (string.IsNullOrEmpty(dir))
                    dir = ".";
                string name = "progress.corrupt."
                    + DateTime.Now.ToString("yyyyMMdd-HHmmss")
                    + "." + Guid.NewGuid().ToString("N").Substring(0, 8)
                    + ".json";
                string candidate = System.IO.Path.Combine(dir, name);

                byte[] bytes = _lastLoadedBytes;
                if (bytes != null)
                {
                    AtomicWriteResult writeResult = _writer.WriteAllBytes(candidate, bytes);
                    if (!writeResult.Written)
                    {
                        error = writeResult.Error ?? "写入损坏进度备份失败。";
                        return false;
                    }
                    backupPath = candidate;
                    return true;
                }

                // 超限或未加载进内存时，走流式拷贝至同目录临时文件再原子移动，避免 OOM / 2GiB 数组上限。
                Directory.CreateDirectory(dir);
                string tmp = System.IO.Path.Combine(dir, "." + name + ".tmp");
                try
                {
                    var buffer = new byte[65536];
                    using (var src = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var dst = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        int read;
                        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                            dst.Write(buffer, 0, read);
                        dst.Flush(true);
                    }
                    File.Move(tmp, candidate);
                    backupPath = candidate;
                    return true;
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tmp))
                            File.Delete(tmp);
                    }
                    catch
                    {
                    }
                }
            }
            catch (Exception ex)
            {
                backupPath = null;
                error = "备份损坏进度文件失败：" + ex.Message;
                return false;
            }
        }

        /// <summary>落位前预检进度快照序列化大小是否 ≤ 1 MiB（P0-02）。</summary>
        public static bool TryPreflightSerialize(InspectionProgressSnapshot snapshot, out byte[] bytes, out string error)
        {
            bytes = null;
            error = null;
            if (snapshot == null)
            {
                error = "巡检进度快照为空，未保存。";
                return false;
            }
            try
            {
                var serializer = new DataContractJsonSerializer(typeof(InspectionProgressSnapshot));
                using (var stream = new MemoryStream())
                {
                    serializer.WriteObject(stream, snapshot);
                    bytes = stream.ToArray();
                }
            }
            catch (Exception ex)
            {
                error = "序列化巡检进度失败：" + ex.Message;
                return false;
            }
            if (bytes.Length > MaxFileBytes)
            {
                bytes = null;
                error = "巡检进度序列化后超过 1 MiB 上限，已拒绝落盘。";
                return false;
            }
            return true;
        }

        public bool TrySave(InspectionProgressSnapshot snapshot, out string error)
        {
            byte[] bytes;
            if (!TryPreflightSerialize(snapshot, out bytes, out error))
                return false;

            AtomicWriteResult result = _writer.WriteAllBytes(_path, bytes);
            if (!result.Written)
            {
                error = result.Error ?? "写入巡检进度失败。";
                return false;
            }
            return true;
        }
    }
}
