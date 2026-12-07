using System;
using System.Threading;
using System.Threading.Tasks;

namespace Chaptarr.Core.Test.Common
{
    // An explicitly fired, one-shot timer. A watchdog limits broken tests, not passing behavior.
    internal sealed class TestDeadline : TimeProvider
    {
        public static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(30);
        private readonly TaskCompletionSource<OneShot> _armed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new OneShot(() => callback(state), dueTime);
            if (period != Timeout.InfiniteTimeSpan || !_armed.TrySetResult(timer))
                throw new InvalidOperationException("Expected one deadline timer per operation.");
            return timer;
        }

        public async Task Expire(TimeSpan expected)
        {
            var timer = await _armed.Task.WaitAsync(Watchdog);
            if (timer.DueTime != expected)
                throw new InvalidOperationException($"Expected a deadline of {expected}, got {timer.DueTime}.");
            timer.Fire();
        }

        private sealed class OneShot(Action callback, TimeSpan dueTime) : ITimer
        {
            private Action _callback = callback;
            public TimeSpan DueTime { get; } = dueTime;
            public void Fire() => (Interlocked.Exchange(ref _callback, null)
                ?? throw new InvalidOperationException("The deadline was already fired or disposed."))();
            public bool Change(TimeSpan delay, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Interlocked.Exchange(ref _callback, null);
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
