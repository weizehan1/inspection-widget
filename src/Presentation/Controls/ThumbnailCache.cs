using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading;

namespace InspectionWidget.Presentation.Controls
{
    /// <summary>
    /// 线程安全 LRU 缩略图缓存（最多 8 张 / 16 MiB）：
    /// 后台按限尺寸解码并立即释放文件流（绝不锁定磁盘 PNG 文件，支持随时原位重截或移出）。
    /// </summary>
    public sealed class ThumbnailCache : IDisposable
    {
        public const int MaxEntries = 8;
        public const long MaxTotalBytes = 16L * 1024L * 1024L;

        private sealed class CacheEntry
        {
            public string Key;
            public Bitmap Bitmap;
            public long EstimatedBytes;
            public LinkedListNode<CacheEntry> Node;
        }

        private readonly object _gate = new object();
        private readonly Dictionary<string, CacheEntry> _map = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<CacheEntry> _lru = new LinkedList<CacheEntry>();
        private long _totalBytes;
        private int _clearGeneration;
        private bool _disposed;

        public int Count
        {
            get { lock (_gate) { return _map.Count; } }
        }

        public long EstimatedBytes
        {
            get { lock (_gate) { return _totalBytes; } }
        }

        public static string BuildCacheKey(string captureId, int revision)
        {
            if (string.IsNullOrEmpty(captureId))
                return string.Empty;
            return captureId + "@r" + revision;
        }

        public bool TryGetClone(string key, out Bitmap clone)
        {
            clone = null;
            if (string.IsNullOrEmpty(key)) return false;
            lock (_gate)
            {
                if (_disposed) return false;
                CacheEntry entry;
                if (!_map.TryGetValue(key, out entry))
                    return false;
                _lru.Remove(entry.Node);
                _lru.AddFirst(entry.Node);
                clone = new Bitmap(entry.Bitmap);
                return true;
            }
        }

        public void Put(string key, Bitmap independentBitmap)
        {
            if (string.IsNullOrEmpty(key) || independentBitmap == null)
                return;
            long bytes = EstimateBitmapBytes(independentBitmap);
            lock (_gate)
            {
                if (_disposed)
                {
                    independentBitmap.Dispose();
                    return;
                }
                CacheEntry existing;
                if (_map.TryGetValue(key, out existing))
                {
                    _lru.Remove(existing.Node);
                    _totalBytes -= existing.EstimatedBytes;
                    existing.Bitmap.Dispose();
                    existing.Bitmap = independentBitmap;
                    existing.EstimatedBytes = bytes;
                    _lru.AddFirst(existing.Node);
                    _totalBytes += bytes;
                }
                else
                {
                    var entry = new CacheEntry
                    {
                        Key = key,
                        Bitmap = independentBitmap,
                        EstimatedBytes = bytes
                    };
                    entry.Node = _lru.AddFirst(entry);
                    _map[key] = entry;
                    _totalBytes += bytes;
                }
                EvictIfNeededLocked();
            }
        }

        public void RemoveByPrefix(string pathPrefix)
        {
            if (string.IsNullOrEmpty(pathPrefix)) return;
            lock (_gate)
            {
                var toRemove = new List<CacheEntry>();
                foreach (var kv in _map)
                {
                    if (kv.Key.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase))
                        toRemove.Add(kv.Value);
                }
                for (int i = 0; i < toRemove.Count; i++)
                {
                    CacheEntry e = toRemove[i];
                    _map.Remove(e.Key);
                    _lru.Remove(e.Node);
                    _totalBytes -= e.EstimatedBytes;
                    e.Bitmap.Dispose();
                }
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                Interlocked.Increment(ref _clearGeneration);
                foreach (var kv in _map)
                    kv.Value.Bitmap.Dispose();
                _map.Clear();
                _lru.Clear();
                _totalBytes = 0;
            }
        }

        /// <summary>同步从磁盘解码为独立缩略图位图并立刻关闭文件流（不锁文件）。</summary>
        public static Bitmap DecodeThumbnailUnbuffered(string filePath, int maxWidth, int maxHeight)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return null;
            byte[] raw = File.ReadAllBytes(filePath);
            using (var ms = new MemoryStream(raw, false))
            using (var src = Image.FromStream(ms, false, true))
            {
                int w = src.Width;
                int h = src.Height;
                if (w <= 0 || h <= 0) return null;
                double scale = Math.Min(1.0, Math.Min(maxWidth / (double)w, maxHeight / (double)h));
                int tw = Math.Max(1, (int)Math.Round(w * scale));
                int th = Math.Max(1, (int)Math.Round(h * scale));
                var thumb = new Bitmap(tw, th, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                using (var g = Graphics.FromImage(thumb))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.DrawImage(src, 0, 0, tw, th);
                }
                return thumb;
            }
        }

        /// <summary>后台线程异步加载并回调独立副本。</summary>
        public void RequestAsync(string filePath, string cacheKey, int maxWidth, int maxHeight, Action<string, Bitmap> onReady)
        {
            if (string.IsNullOrWhiteSpace(filePath) || onReady == null)
                return;
            int requestGen;
            lock (_gate)
            {
                if (_disposed) return;
                requestGen = _clearGeneration;
            }
            Bitmap cached;
            if (TryGetClone(cacheKey, out cached))
            {
                bool stale;
                lock (_gate) { stale = _disposed || requestGen != _clearGeneration; }
                if (stale) { cached.Dispose(); return; }
                onReady(cacheKey, cached);
                return;
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                lock (_gate)
                {
                    if (_disposed || requestGen != _clearGeneration)
                        return;
                }
                Bitmap thumb = null;
                try
                {
                    thumb = DecodeThumbnailUnbuffered(filePath, maxWidth, maxHeight);
                }
                catch
                {
                    thumb = null;
                }
                if (thumb == null) return;
                // P2-02：拦截清空缓存/切换隐私模式前发起的在途解码，绝不回填缓存或回调 UI
                lock (_gate)
                {
                    if (_disposed || requestGen != _clearGeneration)
                    {
                        thumb.Dispose();
                        return;
                    }
                    long bytes = EstimateBitmapBytes(thumb);
                    CacheEntry existing;
                    if (_map.TryGetValue(cacheKey, out existing))
                    {
                        _lru.Remove(existing.Node);
                        _totalBytes -= existing.EstimatedBytes;
                        existing.Bitmap.Dispose();
                        existing.Bitmap = thumb;
                        existing.EstimatedBytes = bytes;
                        _lru.AddFirst(existing.Node);
                        _totalBytes += bytes;
                    }
                    else
                    {
                        var entry = new CacheEntry
                        {
                            Key = cacheKey,
                            Bitmap = thumb,
                            EstimatedBytes = bytes
                        };
                        entry.Node = _lru.AddFirst(entry);
                        _map[cacheKey] = entry;
                        _totalBytes += bytes;
                    }
                    EvictIfNeededLocked();
                }
                Bitmap copy;
                lock (_gate)
                {
                    if (_disposed || requestGen != _clearGeneration)
                        return;
                }
                if (TryGetClone(cacheKey, out copy))
                {
                    try { onReady(cacheKey, copy); }
                    catch { copy.Dispose(); }
                }
            });
        }

        private void EvictIfNeededLocked()
        {
            while ((_map.Count > MaxEntries || _totalBytes > MaxTotalBytes) && _lru.Last != null)
            {
                CacheEntry tail = _lru.Last.Value;
                _lru.RemoveLast();
                _map.Remove(tail.Key);
                _totalBytes -= tail.EstimatedBytes;
                tail.Bitmap.Dispose();
            }
        }

        private static long EstimateBitmapBytes(Bitmap bmp)
        {
            return Math.Max(1L, (long)bmp.Width * bmp.Height * 4L);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                Clear();
            }
        }
    }
}
