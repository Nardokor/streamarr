using System;
using System.Threading;

namespace Streamarr.Core.Download.YtDlp
{
    /// <summary>
    /// Calls onStall once if Touch() hasn't been called for the given time. Downloads have no
    /// sensible total time limit (live streams run for hours), but a silent one is stuck.
    /// </summary>
    public sealed class StallWatchdog : IDisposable
    {
        private readonly long _limitMs;
        private readonly Action _onStall;
        private readonly Timer _timer;

        private long _lastActivity = Environment.TickCount64;
        private int _fired;

        public StallWatchdog(TimeSpan limit, TimeSpan pollInterval, Action onStall)
        {
            _limitMs = (long)limit.TotalMilliseconds;
            _onStall = onStall;
            _timer = new Timer(_ => Check(), null, pollInterval, pollInterval);
        }

        public bool Stalled => Volatile.Read(ref _fired) == 1;

        public void Touch() => Interlocked.Exchange(ref _lastActivity, Environment.TickCount64);

        public void Dispose() => _timer.Dispose();

        private void Check()
        {
            if (Environment.TickCount64 - Interlocked.Read(ref _lastActivity) >= _limitMs &&
                Interlocked.Exchange(ref _fired, 1) == 0)
            {
                _onStall();
            }
        }
    }
}
