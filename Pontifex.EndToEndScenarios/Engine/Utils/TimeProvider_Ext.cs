using System;
using System.Threading;
using System.Threading.Tasks;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// Clock extension methods shared by the engine and its consumers. All deadlines
    /// are absolute timestamps from the receiving clock.
    /// </summary>
    public static class TimeProvider_Ext
    {
        public static long AddDuration(this TimeProvider clock, long timestamp, TimeSpan duration)
        {
            if (clock is null)
            {
                throw new ArgumentNullException(nameof(clock));
            }

            if (duration < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(duration), "A duration cannot be negative.");
            }

            decimal units = (decimal)duration.Ticks * clock.TimestampFrequency / TimeSpan.TicksPerSecond;
            decimal rounded = Math.Ceiling(units);
            if (rounded > long.MaxValue - timestamp)
            {
                throw new OverflowException("The deadline exceeds the timestamp range.");
            }

            return timestamp + (long)rounded;
        }

        public static TimeSpan Remaining(this TimeProvider clock, long deadlineTimestamp)
        {
            if (clock is null)
            {
                throw new ArgumentNullException(nameof(clock));
            }

            long now = clock.GetTimestamp();
            if (deadlineTimestamp <= now)
            {
                return TimeSpan.Zero;
            }

            return ToTimeSpan(clock, deadlineTimestamp - now);
        }

        public static TimeSpan Elapsed(this TimeProvider clock, long fromTimestamp, long toTimestamp)
        {
            if (clock is null)
            {
                throw new ArgumentNullException(nameof(clock));
            }

            if (toTimestamp <= fromTimestamp)
            {
                return TimeSpan.Zero;
            }

            return ToTimeSpan(clock, toTimestamp - fromTimestamp);
        }

        private static TimeSpan ToTimeSpan(TimeProvider clock, long timestampDelta)
        {
            decimal ticks = (decimal)timestampDelta * TimeSpan.TicksPerSecond
                / clock.TimestampFrequency;
            decimal rounded = Math.Ceiling(ticks);
            if (rounded >= TimeSpan.MaxValue.Ticks)
            {
                return TimeSpan.MaxValue;
            }

            return TimeSpan.FromTicks((long)rounded);
        }

        public static async Task<T> InvokeBoundedAsync<T>(
            this TimeProvider clock,
            Func<Task<T>> operation,
            long deadlineTimestamp,
            CancellationToken cancellationToken = default)
        {
            if (clock is null)
            {
                throw new ArgumentNullException(nameof(clock));
            }

            if (operation is null)
            {
                throw new ArgumentNullException(nameof(operation));
            }

            var expired = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            ITimer? timer = null;
            TimeSpan remaining = clock.Remaining(deadlineTimestamp);
            timer = clock.CreateTimer(
                _ =>
                {
                    timer?.Dispose();
                    expired.TrySetResult(true);
                },
                null,
                remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero,
                Timeout.InfiniteTimeSpan);
            try
            {
                Task canceled = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                Task<T> task = operation();
                Task completed = await Task.WhenAny(task, expired.Task, canceled).ConfigureAwait(false);
                if (ReferenceEquals(completed, task))
                {
                    return await task.ConfigureAwait(false);
                }

                Observe(task);
                if (ReferenceEquals(completed, canceled))
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                throw new TimeoutException(
                    "The operation did not complete before its absolute deadline.");
            }
            finally
            {
                timer.Dispose();
            }
        }

        public static async Task InvokeBoundedAsync(
            this TimeProvider clock,
            Func<Task> operation,
            long deadlineTimestamp,
            CancellationToken cancellationToken = default)
        {
            if (clock is null)
            {
                throw new ArgumentNullException(nameof(clock));
            }

            if (operation is null)
            {
                throw new ArgumentNullException(nameof(operation));
            }

            var expired = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            ITimer? timer = null;
            TimeSpan remaining = clock.Remaining(deadlineTimestamp);
            timer = clock.CreateTimer(
                _ =>
                {
                    timer?.Dispose();
                    expired.TrySetResult(true);
                },
                null,
                remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero,
                Timeout.InfiniteTimeSpan);
            try
            {
                Task canceled = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                Task task = operation();
                Task completed = await Task.WhenAny(task, expired.Task, canceled).ConfigureAwait(false);
                if (ReferenceEquals(completed, task))
                {
                    await task.ConfigureAwait(false);
                    return;
                }

                Observe(task);
                if (ReferenceEquals(completed, canceled))
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                throw new TimeoutException(
                    "The operation did not complete before its absolute deadline.");
            }
            finally
            {
                timer.Dispose();
            }
        }

        /// <summary>
        /// Awaits <paramref name="task"/> or throws
        /// <see cref="TimeoutException"/> / <see cref="OperationCanceledException"/>
        /// when the bounded wait loses.
        /// </summary>
        internal static async Task WaitForCompletionAsync(
            this TimeProvider clock,
            Task task,
            TimeSpan remaining,
            CancellationToken cancellationToken)
        {
            switch (await WaitCoreAsync(task, remaining, clock, cancellationToken)
                       .ConfigureAwait(false))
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

        private static async Task<WaitOutcome> WaitCoreAsync(
            Task task,
            TimeSpan remaining,
            TimeProvider clock,
            CancellationToken cancellationToken)
        {
            if (task.IsCompleted)
            {
                return WaitOutcome.Completed;
            }

            var expired = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using ITimer timer = clock.CreateTimer(
                _ => expired.TrySetResult(true),
                null,
                remaining,
                Timeout.InfiniteTimeSpan);
            Task canceled = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            Task completed = await Task.WhenAny(task, expired.Task, canceled).ConfigureAwait(false);
            if (ReferenceEquals(completed, task))
            {
                return WaitOutcome.Completed;
            }

            if (ReferenceEquals(completed, canceled))
            {
                Observe(task);
                return WaitOutcome.Canceled;
            }

            Observe(task);
            return WaitOutcome.Expired;
        }

        public static async Task WaitBoundedAsync(
            this TimeProvider clock,
            Task task,
            long deadlineTimestamp,
            CancellationToken cancellationToken = default)
        {
            if (clock is null)
            {
                throw new ArgumentNullException(nameof(clock));
            }

            if (task is null)
            {
                throw new ArgumentNullException(nameof(task));
            }

            await clock.WaitForCompletionAsync(
                task,
                clock.Remaining(deadlineTimestamp),
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Awaits the timer for <paramref name="delay"/> on this clock. Returns
        /// <c>false</c> only when <paramref name="cancellationToken"/> wins.
        /// </summary>
        public static Task<bool> DelayAsync(
            this TimeProvider clock,
            TimeSpan delay,
            CancellationToken cancellationToken)
        {
            if (clock is null)
            {
                throw new ArgumentNullException(nameof(clock));
            }

            if (delay <= TimeSpan.Zero)
            {
                return Task.FromResult(!cancellationToken.IsCancellationRequested);
            }

            return DelayCoreAsync(clock, delay, cancellationToken);
        }

        private static async Task<bool> DelayCoreAsync(
            TimeProvider clock,
            TimeSpan delay,
            CancellationToken cancellationToken)
        {
            var elapsed = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var canceled = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration =
                cancellationToken.Register(() => canceled.TrySetResult(true));
            using ITimer timer = clock.CreateTimer(
                _ => elapsed.TrySetResult(true),
                null,
                delay,
                Timeout.InfiniteTimeSpan);

            Task completed = await Task.WhenAny(elapsed.Task, canceled.Task)
                .ConfigureAwait(false);
            return ReferenceEquals(completed, elapsed.Task);
        }

        private static void Observe(Task task)
        {
            if (task is null)
            {
                throw new ArgumentNullException(nameof(task));
            }

            if (!task.IsCompleted)
            {
                _ = task.ContinueWith(
                    static completed => _ = completed.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else
            {
                _ = task.Exception;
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
