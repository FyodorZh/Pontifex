namespace Pontifex.EndToEndScenarios;

/// <summary>
/// Deterministic manual clock used by every EndToEnd self-test. Timestamps and
/// UTC time advance together; one-shot timers run synchronously in due-time then
/// registration order. A callback may register more timers; those run only after
/// the current callback returns, in the same advance.
/// </summary>
public sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = new();
    private long _nowTicks;
    private long _sequence;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return DateTimeOffset.UnixEpoch.AddTicks(_nowTicks);
        }
    }

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _nowTicks;
        }
    }

    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delta), "Time cannot move backwards.");
        }

        long target;
        lock (_gate)
        {
            target = checked(_nowTicks + delta.Ticks);
        }

        ProcessDue(target);
    }

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        if (callback is null)
        {
            throw new ArgumentNullException(nameof(callback));
        }

        lock (_gate)
        {
            var timer = new ManualTimer(this, callback, state, _sequence++);
            timer.ScheduleLocked(dueTime, period);
            _timers.Add(timer);
            return timer;
        }
    }

    private void ProcessDue(long target)
    {
        while (true)
        {
            ManualTimer? next = null;
            lock (_gate)
            {
                foreach (var timer in _timers)
                {
                    if (!timer.IsScheduled || timer.DueTicks > target)
                    {
                        continue;
                    }

                    if (next is null
                        || timer.DueTicks < next.DueTicks
                        || (timer.DueTicks == next.DueTicks && timer.Sequence < next.Sequence))
                    {
                        next = timer;
                    }
                }

                if (next is null)
                {
                    if (_nowTicks < target)
                    {
                        _nowTicks = target;
                    }

                    return;
                }

                _timers.Remove(next);
                if (next.DueTicks > _nowTicks)
                {
                    _nowTicks = next.DueTicks;
                }
            }

            next.Invoke();
        }
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private bool _scheduled;
        private TimeSpan _period;
        private bool _disposed;

        public ManualTimer(
            ManualTimeProvider owner,
            TimerCallback callback,
            object? state,
            long sequence)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
            Sequence = sequence;
        }

        public long Sequence { get; }
        public long DueTicks { get; private set; }
        public bool IsScheduled => _scheduled && !_disposed;

        public void ScheduleLocked(TimeSpan dueTime, TimeSpan period)
        {
            _period = period;
            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                _scheduled = false;
                return;
            }

            long dueTicks = dueTime < TimeSpan.Zero ? 0 : dueTime.Ticks;
            DueTicks = checked(_owner._nowTicks + dueTicks);
            _scheduled = true;
        }

        public void Invoke()
        {
            lock (_owner._gate)
            {
                if (_disposed || !_scheduled)
                {
                    return;
                }

                _scheduled = false;
            }

            _callback(_state);

            lock (_owner._gate)
            {
                if (_disposed || _period == Timeout.InfiniteTimeSpan)
                {
                    return;
                }

                long periodTicks = _period < TimeSpan.Zero ? 0 : _period.Ticks;
                DueTicks = checked(DueTicks + periodTicks);
                _scheduled = true;
                if (!_owner._timers.Contains(this))
                {
                    _owner._timers.Add(this);
                }
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_owner._gate)
            {
                if (_disposed)
                {
                    return false;
                }

                ScheduleLocked(dueTime, period);
                if (_scheduled && !_owner._timers.Contains(this))
                {
                    _owner._timers.Add(this);
                }

                return true;
            }
        }

        public void Dispose()
        {
            lock (_owner._gate)
            {
                _disposed = true;
                _scheduled = false;
                _owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
