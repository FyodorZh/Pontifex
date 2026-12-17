using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Pontifex.Utils
{
    /// <summary>
    /// Deterministic <see cref="TimeProvider"/> with a caller-driven virtual clock and
    /// synchronous one-shot or periodic timers.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description><b>Purpose</b>: a test or deterministic harness advances time explicitly with
    /// <see cref="Advance"/> instead of waiting on the wall clock. Compose it with
    /// <see cref="ScenarioClock"/> to obtain an <see cref="IScenarioClock"/>.</description></item>
    /// <item><description><b>Units</b>: <see cref="TimestampFrequency"/> is fixed at
    /// <see cref="TimeSpan.TicksPerSecond"/>, so a timestamp delta is exactly a tick delta and
    /// <see cref="GetUtcNow"/> is <c>start + GetTimestamp()</c>. Deadlines therefore convert
    /// without rounding.</description></item>
    /// <item><description><b>Timer contract</b>: <c>dueTime</c> and <c>period</c> follow
    /// <see cref="TimeProvider.CreateTimer"/>: <see cref="Timeout.InfiniteTimeSpan"/> disables the
    /// timer, <see cref="TimeSpan.Zero"/> as a period makes the timer one-shot, and any other negative
    /// value or a value above <see cref="UInt32.MaxValue"/> minus one milliseconds
    /// throws <see cref="ArgumentOutOfRangeException"/>. A periodic timer keeps its period across
    /// <see cref="ITimer.Change"/>.</description></item>
    /// <item><description><b>Ordering</b>: <see cref="Advance"/> moves the clock to each timer's due time
    /// and fires due timers in due-time, then registration, order. A callback may schedule or change
    /// timers; a timer that becomes due within the advanced range fires in the same
    /// call.</description></item>
    /// <item><description><b>Threading</b>: <see cref="CreateTimer"/>, <see cref="Advance"/>, and timer
    /// disposal are serialized; <see cref="GetTimestamp"/> and <see cref="GetUtcNow"/> read without
    /// locking. A callback runs on the advancing thread, outside the clock lock, so it may schedule,
    /// change, or dispose timers. Concurrent <see cref="Advance"/> calls do not interleave, while a
    /// nested <see cref="Advance"/> from a callback is allowed.</description></item>
    /// <item><description><b>Retention</b>: only scheduled timers are tracked. <see cref="PendingTimerCount"/>
    /// counts them, so a harness can assert that a subject disarmed every timer it created.</description></item>
    /// </list>
    /// </remarks>
    public class ManualTimeProvider : TimeProvider
    {
        private const long MaxDelayTicks =
            ((long)uint.MaxValue - 1L) * TimeSpan.TicksPerMillisecond;

        private readonly object _gate = new object();
        private readonly object _advanceGate = new object();
        private readonly SortedDictionary<(long DueTicks, long Sequence), ManualTimer> _timers =
            new SortedDictionary<(long DueTicks, long Sequence), ManualTimer>();
        private readonly DateTimeOffset _start;
        private long _nowTicks;
        private long _sequence;

        /// <summary>
        /// Initializes a clock that starts at <see cref="DateTimeOffset.UnixEpoch"/> with a zero
        /// timestamp.
        /// </summary>
        public ManualTimeProvider()
            : this(DateTimeOffset.UnixEpoch)
        {
        }

        /// <summary>
        /// Initializes a clock that starts at <paramref name="start"/> with a zero timestamp.
        /// </summary>
        /// <param name="start">The UTC value returned by <see cref="GetUtcNow"/> before time
        /// advances.</param>
        public ManualTimeProvider(DateTimeOffset start)
        {
            _start = start;
        }

        /// <inheritdoc/>
        public override long TimestampFrequency
        {
            get { return TimeSpan.TicksPerSecond; }
        }

        /// <summary>
        /// Gets the number of timers that are currently scheduled and not disposed.
        /// </summary>
        /// <remarks>
        /// A timer created with an infinite due time is not counted until
        /// <see cref="ITimer.Change"/> schedules it. A periodic timer stays counted between
        /// firings; a one-shot timer is removed when it fires. A disposed timer is removed
        /// immediately.
        /// </remarks>
        public int PendingTimerCount
        {
            get
            {
                lock (_gate)
                {
                    return _timers.Count;
                }
            }
        }

        /// <inheritdoc/>
        public override long GetTimestamp()
        {
            return Volatile.Read(ref _nowTicks);
        }

        /// <inheritdoc/>
        public override DateTimeOffset GetUtcNow()
        {
            return _start.AddTicks(Volatile.Read(ref _nowTicks));
        }

        /// <summary>
        /// Advances the virtual clock by <paramref name="delta"/> and fires every timer that becomes
        /// due, in due-time then registration order.
        /// </summary>
        /// <remarks>
        /// The clock moves to each fired timer's due time before its callback runs and ends at the
        /// requested target. A callback exception stops the advance and propagates to the caller; the
        /// timer that threw is already consumed. A callback may call <see cref="Advance"/> again; the
        /// nested advance runs to completion before the outer loop resumes.
        /// </remarks>
        /// <param name="delta">A non-negative amount of virtual time.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="delta"/> is
        /// negative.</exception>
        /// <exception cref="OverflowException">The resulting timestamp does not fit the timestamp
        /// range.</exception>
        public void Advance(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(delta),
                    "Time cannot move backwards.");
            }

            lock (_advanceGate)
            {
                long target;
                lock (_gate)
                {
                    target = checked(_nowTicks + delta.Ticks);
                }

                ProcessDue(target);
            }
        }

        /// <inheritdoc/>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="dueTime"/> or
        /// <paramref name="period"/> is negative and not <see cref="Timeout.InfiniteTimeSpan"/>, or
        /// exceeds <see cref="UInt32.MaxValue"/> minus one milliseconds.</exception>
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

            ValidateDelay(dueTime, nameof(dueTime));
            ValidateDelay(period, nameof(period));

            lock (_gate)
            {
                var timer = new ManualTimer(this, callback, state, _sequence++);
                timer.ScheduleLocked(dueTime, period);
                if (timer.IsScheduled)
                {
                    _timers.Add((timer.DueTicks, timer.Sequence), timer);
                }

                return timer;
            }
        }

        private static void ValidateDelay(TimeSpan value, string parameterName)
        {
            if (value == Timeout.InfiniteTimeSpan)
            {
                return;
            }

            if (value < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    parameterName,
                    "The delay cannot be negative.");
            }

            if (value.Ticks > MaxDelayTicks)
            {
                throw new ArgumentOutOfRangeException(
                    parameterName,
                    "The delay cannot exceed UInt32.MaxValue - 1 milliseconds.");
            }
        }

        private void ProcessDue(long target)
        {
            while (true)
            {
                ManualTimer? next;
                lock (_gate)
                {
                    if (_timers.Count == 0)
                    {
                        if (_nowTicks < target)
                        {
                            _nowTicks = target;
                        }

                        return;
                    }

                    KeyValuePair<(long DueTicks, long Sequence), ManualTimer> first;
                    using (var enumerator = _timers.GetEnumerator())
                    {
                        enumerator.MoveNext();
                        first = enumerator.Current;
                    }

                    if (first.Key.DueTicks > target)
                    {
                        if (_nowTicks < target)
                        {
                            _nowTicks = target;
                        }

                        return;
                    }

                    next = first.Value;
                    _timers.Remove(first.Key);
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
            private long _dueTicks;
            private long _periodTicks;
            private long _scheduleVersion;
            private bool _scheduled;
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

            public long DueTicks
            {
                get { return _dueTicks; }
            }

            public bool IsScheduled
            {
                get { return _scheduled && !_disposed; }
            }

            public void ScheduleLocked(TimeSpan dueTime, TimeSpan period)
            {
                _periodTicks = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero
                    ? 0
                    : period.Ticks;
                _scheduleVersion++;

                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    _scheduled = false;
                    return;
                }

                _dueTicks = checked(_owner._nowTicks + dueTime.Ticks);
                _scheduled = true;
            }

            public void Invoke()
            {
                long version;
                lock (_owner._gate)
                {
                    if (_disposed || !_scheduled)
                    {
                        return;
                    }

                    _scheduled = false;
                    version = _scheduleVersion;
                }

                _callback(_state);

                lock (_owner._gate)
                {
                    if (_disposed
                        || _scheduled
                        || _periodTicks == 0
                        || _scheduleVersion != version)
                    {
                        return;
                    }

                    _dueTicks = checked(_dueTicks + _periodTicks);
                    _scheduled = true;
                    _owner._timers.Add((_dueTicks, Sequence), this);
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                ValidateDelay(dueTime, nameof(dueTime));
                ValidateDelay(period, nameof(period));

                lock (_owner._gate)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    _owner._timers.Remove((_dueTicks, Sequence));
                    ScheduleLocked(dueTime, period);
                    if (_scheduled)
                    {
                        _owner._timers.Add((_dueTicks, Sequence), this);
                    }

                    return true;
                }
            }

            public void Dispose()
            {
                lock (_owner._gate)
                {
                    _disposed = true;
                    if (_scheduled)
                    {
                        _owner._timers.Remove((_dueTicks, Sequence));
                    }

                    _scheduled = false;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return default;
            }
        }
    }
}
