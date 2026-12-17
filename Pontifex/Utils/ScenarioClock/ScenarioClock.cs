using System;
using System.Threading;
using System.Threading.Tasks;

namespace Pontifex.Utils
{
    /// <summary>
    /// <see cref="IScenarioClock"/> over an injected <see cref="TimeProvider"/>.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description><b>Time source</b>: timestamps and timers come from the injected
    /// <see cref="TimeProvider"/>; the provider itself is never exposed. Inject a manual provider to
    /// drive the clock deterministically, or use <see cref="System"/> for the wall clock.</description></item>
    /// <item><description><b>Conversion</b>: a duration is converted to the provider's
    /// <see cref="TimeProvider.TimestampFrequency"/> with ceiling, so a deadline never expires early and
    /// a remaining time never under-reports. A coarse frequency rounds every wait up by less than one
    /// timestamp unit.</description></item>
    /// <item><description><b>Timers</b>: every bounded wait arms one one-shot timer and disposes it when
    /// the wait ends, so a completed operation leaves neither an armed timer nor a live cancellation
    /// registration behind.</description></item>
    /// <item><description><b>Abandoned operations</b>: an operation that loses the race keeps running.
    /// Its failure is observed so it cannot surface as an unobserved task exception.</description></item>
    /// <item><description><b>Fast paths</b>: a zero delay, a pre-canceled token, an already-completed
    /// task, and an already-completed bounded body allocate no timer and no wait state.</description></item>
    /// <item><description><b>Threading</b>: an instance holds only the provider reference and no mutable
    /// state, so it may be shared by concurrent workers.</description></item>
    /// </list>
    /// </remarks>
    public sealed class ScenarioClock : IScenarioClock
    {
        private const long TicksPerSecond = TimeSpan.TicksPerSecond;

        private static readonly Task<bool> TrueTask = Task.FromResult(true);
        private static readonly Task<bool> FalseTask = Task.FromResult(false);
        private static readonly ScenarioClock SystemInstance = new ScenarioClock(TimeProvider.System);

        private readonly TimeProvider _timeProvider;
        private readonly long _frequency;

        /// <summary>
        /// Initializes a clock over <paramref name="timeProvider"/>.
        /// </summary>
        /// <param name="timeProvider">The provider that supplies timestamps and timers.</param>
        /// <exception cref="ArgumentNullException"><paramref name="timeProvider"/> is
        /// <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">The provider reports a non-positive timestamp
        /// frequency.</exception>
        public ScenarioClock(TimeProvider timeProvider)
        {
            if (timeProvider is null)
            {
                throw new ArgumentNullException(nameof(timeProvider));
            }

            long frequency = timeProvider.TimestampFrequency;
            if (frequency <= 0)
            {
                throw new ArgumentException(
                    "The time provider must report a positive timestamp frequency.",
                    nameof(timeProvider));
            }

            _timeProvider = timeProvider;
            _frequency = frequency;
        }

        /// <summary>
        /// Gets a clock over <see cref="TimeProvider.System"/>.
        /// </summary>
        public static IScenarioClock System
        {
            get { return SystemInstance; }
        }

        /// <inheritdoc/>
        public Deadline Now
        {
            get { return new Deadline(_timeProvider.GetTimestamp()); }
        }

        /// <inheritdoc/>
        public Deadline After(Deadline from, TimeSpan duration)
        {
            if (duration < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(duration),
                    "A duration cannot be negative.");
            }

            long ticks = duration.Ticks;
            long wholeSeconds = ticks / TicksPerSecond;
            long remainderTicks = ticks % TicksPerSecond;
            if (wholeSeconds != 0 && wholeSeconds > long.MaxValue / _frequency)
            {
                throw new OverflowException("The deadline exceeds the timestamp range.");
            }

            long wholeUnits = wholeSeconds * _frequency;
            long partialUnits = CeilingUnitsFromTicks(remainderTicks, _frequency);
            if (wholeUnits > long.MaxValue - partialUnits)
            {
                throw new OverflowException("The deadline exceeds the timestamp range.");
            }

            long units = wholeUnits + partialUnits;
            if (from.Timestamp > long.MaxValue - units)
            {
                throw new OverflowException("The deadline exceeds the timestamp range.");
            }

            return new Deadline(from.Timestamp + units);
        }

        /// <inheritdoc/>
        public TimeSpan Remaining(Deadline deadline)
        {
            long now = _timeProvider.GetTimestamp();
            if (deadline.Timestamp <= now)
            {
                return TimeSpan.Zero;
            }

            if (now < 0 && deadline.Timestamp > long.MaxValue + now)
            {
                return TimeSpan.MaxValue;
            }

            return ToTimeSpan(deadline.Timestamp - now);
        }

        /// <inheritdoc/>
        public TimeSpan Elapsed(Deadline from, Deadline to)
        {
            if (to.Timestamp <= from.Timestamp)
            {
                return TimeSpan.Zero;
            }

            if (from.Timestamp < 0 && to.Timestamp > long.MaxValue + from.Timestamp)
            {
                return TimeSpan.MaxValue;
            }

            return ToTimeSpan(to.Timestamp - from.Timestamp);
        }

        /// <inheritdoc/>
        public Task<bool> TryDelayAsync(TimeSpan delay, CancellationToken cancellationToken = default)
        {
            if (delay == Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(delay),
                    "An infinite delay is not a bounded delay.");
            }

            if (delay <= TimeSpan.Zero)
            {
                return cancellationToken.IsCancellationRequested ? FalseTask : TrueTask;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return FalseTask;
            }

            return DelayCoreAsync(delay, cancellationToken);
        }

        /// <inheritdoc/>
        public Task WaitAsync(
            Task task,
            Deadline deadline,
            CancellationToken cancellationToken = default)
        {
            if (task is null)
            {
                throw new ArgumentNullException(nameof(task));
            }

            if (task.IsCompleted)
            {
                return task;
            }

            return WaitCoreAsync(task, Remaining(deadline), cancellationToken);
        }

        /// <inheritdoc/>
        public async Task<T> RunBoundedAsync<T>(
            Func<Deadline, Task<T>> body,
            Deadline deadline,
            CancellationToken cancellationToken = default)
        {
            if (body is null)
            {
                throw new ArgumentNullException(nameof(body));
            }

            Task<T> operation = body(deadline)
                ?? throw new InvalidOperationException("The bounded body returned no task.");
            if (operation.IsCompleted)
            {
                return await operation.ConfigureAwait(false);
            }

            TimeSpan remaining = Remaining(deadline);
            if (remaining <= TimeSpan.Zero)
            {
                Observe(operation);
                throw new TimeoutException(
                    "The operation did not complete before its absolute deadline.");
            }

            if (cancellationToken.IsCancellationRequested)
            {
                Observe(operation);
                throw new OperationCanceledException(cancellationToken);
            }

            switch (await WaitRaceAsync(operation, remaining, cancellationToken).ConfigureAwait(false))
            {
                case WaitOutcome.Completed:
                    return await operation.ConfigureAwait(false);

                case WaitOutcome.Canceled:
                    throw new OperationCanceledException(cancellationToken);

                default:
                    throw new TimeoutException(
                        "The operation did not complete before its absolute deadline.");
            }
        }

        private async Task<bool> DelayCoreAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            var result = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(
                    static state => ((TaskCompletionSource<bool>)state!).TrySetResult(false),
                    result)
                : default;
            if (result.Task.IsCompleted)
            {
                return false;
            }

            using ITimer timer = _timeProvider.CreateTimer(
                static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true),
                result,
                delay,
                Timeout.InfiniteTimeSpan);

            return await result.Task.ConfigureAwait(false);
        }

        private async Task WaitCoreAsync(
            Task task,
            TimeSpan remaining,
            CancellationToken cancellationToken)
        {
            if (remaining <= TimeSpan.Zero)
            {
                Observe(task);
                throw new TimeoutException(
                    "The operation did not complete before its absolute deadline.");
            }

            if (cancellationToken.IsCancellationRequested)
            {
                Observe(task);
                throw new OperationCanceledException(cancellationToken);
            }

            switch (await WaitRaceAsync(task, remaining, cancellationToken).ConfigureAwait(false))
            {
                case WaitOutcome.Completed:
                    await task.ConfigureAwait(false);
                    return;

                case WaitOutcome.Canceled:
                    throw new OperationCanceledException(cancellationToken);

                default:
                    throw new TimeoutException(
                        "The operation did not complete before its absolute deadline.");
            }
        }

        private async Task<WaitOutcome> WaitRaceAsync(
            Task task,
            TimeSpan remaining,
            CancellationToken cancellationToken)
        {
            var state = new WaitState();
            try
            {
                // The continuation stays attached to an abandoned operation and reads its
                // exception when it eventually finishes, so a late fault cannot surface as
                // an unobserved task exception.
                _ = task.ContinueWith(
                    static (completed, captured) =>
                    {
                        _ = completed.Exception;
                        ((WaitState)captured!).SetOutcome(WaitOutcome.Completed);
                    },
                    state,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                using CancellationTokenRegistration registration =
                    cancellationToken.CanBeCanceled && !state.IsCompleted
                        ? cancellationToken.Register(
                            static captured => ((WaitState)captured!).SetOutcome(WaitOutcome.Canceled),
                            state)
                        : default;
                if (state.IsCompleted)
                {
                    return await state.Completion.ConfigureAwait(false);
                }

                using ITimer timer = _timeProvider.CreateTimer(
                    static captured => ((WaitState)captured!).SetOutcome(WaitOutcome.Expired),
                    state,
                    remaining,
                    Timeout.InfiniteTimeSpan);
                return await state.Completion.ConfigureAwait(false);
            }
            finally
            {
                state.Release();
            }
        }

        private static long CeilingUnitsFromTicks(long ticks, long frequency)
        {
            if (ticks == 0)
            {
                return 0;
            }

            checked
            {
                long frequencyQuotient = frequency / TicksPerSecond;
                long frequencyRemainder = frequency % TicksPerSecond;
                long scaledQuotient = ticks * frequencyQuotient;
                long remainderProduct = ticks * frequencyRemainder;
                long scaledRemainder = remainderProduct / TicksPerSecond;
                if (remainderProduct % TicksPerSecond != 0)
                {
                    scaledRemainder++;
                }

                return scaledQuotient + scaledRemainder;
            }
        }

        private static long CeilingTicksFromUnits(long units, long frequency)
        {
            if (units == 0)
            {
                return 0;
            }

            if (units <= long.MaxValue / TicksPerSecond)
            {
                long product = units * TicksPerSecond;
                long quotient = product / frequency;
                return product % frequency == 0 ? quotient : quotient + 1;
            }

            return (long)Math.Ceiling((decimal)units * TicksPerSecond / frequency);
        }

        private TimeSpan ToTimeSpan(long timestampDelta)
        {
            long whole = timestampDelta / _frequency;
            long remainder = timestampDelta % _frequency;
            if (whole > long.MaxValue / TicksPerSecond)
            {
                return TimeSpan.MaxValue;
            }

            long wholeTicks = whole * TicksPerSecond;
            long partialTicks = CeilingTicksFromUnits(remainder, _frequency);
            if (wholeTicks > long.MaxValue - partialTicks)
            {
                return TimeSpan.MaxValue;
            }

            long ticks = wholeTicks + partialTicks;
            if (ticks >= TimeSpan.MaxValue.Ticks)
            {
                return TimeSpan.MaxValue;
            }

            return TimeSpan.FromTicks(ticks);
        }

        private static void Observe(Task task)
        {
            if (!task.IsCompleted)
            {
                _ = task.ContinueWith(
                    static completed => _ = completed.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted
                        | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else
            {
                _ = task.Exception;
            }
        }

        private sealed class WaitState
        {
            private TaskCompletionSource<WaitOutcome>? _completion =
                new TaskCompletionSource<WaitOutcome>(
                    TaskCreationOptions.RunContinuationsAsynchronously);

            public Task<WaitOutcome> Completion
            {
                get { return _completion!.Task; }
            }

            public bool IsCompleted
            {
                get { return _completion!.Task.IsCompleted; }
            }

            public void SetOutcome(WaitOutcome outcome)
            {
                TaskCompletionSource<WaitOutcome>? completion = Volatile.Read(ref _completion);
                completion?.TrySetResult(outcome);
            }

            public void Release()
            {
                Volatile.Write(ref _completion, null);
            }
        }

        private enum WaitOutcome
        {
            Completed,
            Expired,
            Canceled,
        }
    }
}
