using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Forms;

namespace InspectionWidget.Presentation.Visual
{
    /// <summary>
    /// 单窗口 16ms 统一动画引擎（Stopwatch 缓出插值 + 空闲自动停表 + 减少动效直达终态）。
    /// 不创建多定时器，不逐帧改布局，严控 GDI/USER 句柄零泄漏。
    /// </summary>
    public sealed class AnimationScheduler : IDisposable
    {
        public const int FrameIntervalMs = 16;
        public const int PressMs = 60;
        public const int HoverMs = 100;
        public const int NavSlideMs = 120;
        public const int ProgressMs = 180;
        public const int StripInMs = 140;
        public const int StripOutMs = 100;

        private sealed class Track
        {
            public string Key;
            public double From;
            public double To;
            public long StartTicks;
            public int DurationMs;
            public Action<double> OnUpdate;
            public Action OnComplete;
        }

        private readonly Dictionary<string, Track> _tracks = new Dictionary<string, Track>(StringComparer.Ordinal);
        private readonly List<Track> _scratch = new List<Track>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private Timer _timer;
        private bool _disposed;

        public bool ReduceMotion { get; set; }

        public int ActiveCount
        {
            get { return _tracks.Count; }
        }

        public bool IsRunning
        {
            get { return _timer != null && _timer.Enabled; }
        }

        public static double EaseOutCubic(double t)
        {
            if (t <= 0.0) return 0.0;
            if (t >= 1.0) return 1.0;
            double inv = 1.0 - t;
            return 1.0 - inv * inv * inv;
        }

        public static double Interpolate(double from, double to, double progress)
        {
            return from + (to - from) * EaseOutCubic(progress);
        }

        public void Animate(
            string key,
            double from,
            double to,
            int durationMs,
            Action<double> onUpdate,
            Action onComplete = null)
        {
            if (_disposed || string.IsNullOrEmpty(key) || onUpdate == null)
                return;

            if (ReduceMotion || durationMs <= 0 || Math.Abs(to - from) < 0.0001)
            {
                _tracks.Remove(key);
                onUpdate(to);
                if (onComplete != null) onComplete();
                StopIfIdle();
                return;
            }

            _tracks[key] = new Track
            {
                Key = key,
                From = from,
                To = to,
                StartTicks = _clock.ElapsedTicks,
                DurationMs = durationMs,
                OnUpdate = onUpdate,
                OnComplete = onComplete
            };
            EnsureTimer();
        }

        public void Cancel(string key)
        {
            if (!string.IsNullOrEmpty(key))
            {
                _tracks.Remove(key);
                StopIfIdle();
            }
        }

        public void TickNow()
        {
            if (_disposed || _tracks.Count == 0)
            {
                StopIfIdle();
                return;
            }
            long now = _clock.ElapsedTicks;
            double freq = Stopwatch.Frequency;
            _scratch.Clear();
            foreach (var kv in _tracks)
                _scratch.Add(kv.Value);

            for (int i = 0; i < _scratch.Count; i++)
            {
                Track tr = _scratch[i];
                double elapsedMs = (now - tr.StartTicks) * 1000.0 / freq;
                double rawT = tr.DurationMs > 0 ? elapsedMs / tr.DurationMs : 1.0;
                if (rawT >= 1.0)
                {
                    _tracks.Remove(tr.Key);
                    tr.OnUpdate(tr.To);
                    if (tr.OnComplete != null) tr.OnComplete();
                }
                else
                {
                    tr.OnUpdate(Interpolate(tr.From, tr.To, rawT));
                }
            }
            StopIfIdle();
        }

        private void EnsureTimer()
        {
            if (_timer == null)
            {
                _timer = new Timer { Interval = FrameIntervalMs };
                _timer.Tick += delegate { TickNow(); };
            }
            if (!_timer.Enabled)
                _timer.Start();
        }

        private void StopIfIdle()
        {
            if (_tracks.Count == 0 && _timer != null && _timer.Enabled)
                _timer.Stop();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _tracks.Clear();
            if (_timer != null)
            {
                _timer.Stop();
                _timer.Dispose();
                _timer = null;
            }
        }
    }
}
