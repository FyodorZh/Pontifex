using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Pontifex.Utils;

namespace Pontifex.EndToEndScenarios.Scenarios.Ping
{
    /// <summary>
    /// Outcome of one Ping exchange step.
    /// </summary>
    internal enum PingStep
    {
        /// <summary>The exchange completed and produced a validated Pong.</summary>
        Validated,

        /// <summary>Cancellation was observed before the exchange completed.</summary>
        Canceled,
    }

    /// <summary>
    /// Signal observed while waiting for a transport callback.
    /// </summary>
    internal enum PingSignal
    {
        Signal,
        Stopped,
        Canceled,
        Timeout,
    }

    /// <summary>
    /// Shared Ping parameter rules. Messages are normative and tests match them.
    /// </summary>
    internal static class PingParameters
    {
        public const int MinimumPayloadSize = 10;

        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

        public static void ValidateTimeout(TimeSpan timeout, string parameterName)
        {
            if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromHours(24))
            {
                throw new ArgumentOutOfRangeException(
                    parameterName,
                    "The timeout must be positive and at most 24 hours.");
            }
        }

        public static void ValidateDuration(TimeSpan? duration, string parameterName)
        {
            if (duration is not null
                && (duration.Value < TimeSpan.FromSeconds(1)
                    || duration.Value > TimeSpan.FromHours(24)))
            {
                throw new ArgumentOutOfRangeException(
                    parameterName,
                    "The duration must be null or between 1 second and 24 hours inclusive.");
            }
        }

        public static void ValidatePayloadSize(int payloadSize, string parameterName)
        {
            if (payloadSize < MinimumPayloadSize)
            {
                throw new ArgumentOutOfRangeException(
                    parameterName,
                    "The payload size must be at least 10 bytes.");
            }
        }

        public static void ValidateMaxPingsInProgress(int maxPingsInProgress, string parameterName)
        {
            if (maxPingsInProgress < 0)
            {
                throw new ArgumentOutOfRangeException(
                    parameterName,
                    "The maximum number of Pings in progress cannot be negative.");
            }
        }
    }

    /// <summary>
    /// Shared Ping worker loop. The in-flight window is <c>maxPingsInProgress + 1</c>:
    /// a null duration sends the whole window once and waits for the Pongs, while a
    /// positive duration starts a replacement Ping for every confirmed Pong until the
    /// scenario-owned deadline. There is no inter-operation delay.
    /// </summary>
    internal static class PingWorker
    {
        public static readonly Task<PingStep> ValidatedStepTask = Task.FromResult(PingStep.Validated);
        public static readonly Task<PingStep> CanceledStepTask = Task.FromResult(PingStep.Canceled);

        private static readonly Task<PingSignal> SignalResult = Task.FromResult(PingSignal.Signal);
        private static readonly Task<PingSignal> StoppedResult = Task.FromResult(PingSignal.Stopped);
        private static readonly Task<PingSignal> CanceledResult = Task.FromResult(PingSignal.Canceled);
        private static readonly Task<PingSignal> TimeoutResult = Task.FromResult(PingSignal.Timeout);

        public static Task<PingStep> FaultedStepTask(Exception exception)
        {
            return Task.FromException<PingStep>(exception);
        }

        public static async Task RunAsync(
            IScenarioClock clock,
            CancellationToken cancellationToken,
            TimeSpan? duration,
            int maxPingsInProgress,
            Func<int, CancellationToken, Task<PingStep>> exchangeAsync)
        {
            if (clock is null)
            {
                throw new ArgumentNullException(nameof(clock));
            }

            if (exchangeAsync is null)
            {
                throw new ArgumentNullException(nameof(exchangeAsync));
            }

            if (maxPingsInProgress < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxPingsInProgress));
            }

            int window = maxPingsInProgress + 1;
            using var activityCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var active = new List<Task<PingStep>>(window);
            int sequence = 0;

            if (activityCancellation.IsCancellationRequested)
            {
                return;
            }

            if (duration is null)
            {
                for (int i = 0; i < window; i++)
                {
                    active.Add(exchangeAsync(sequence++, activityCancellation.Token));
                }

                while (active.Count > 0)
                {
                    Task<PingStep>? completed = TakeCompleted(active);
                    bool completedSynchronously = completed is not null;
                    completed ??= await Task.WhenAny(active).ConfigureAwait(false);
                    active.Remove(completed);
                    PingStep step;
                    try
                    {
                        step = await completed.ConfigureAwait(false);
                    }
                    catch
                    {
                        await CancelAndDrainAsync(activityCancellation, active).ConfigureAwait(false);
                        throw;
                    }

                    if (step == PingStep.Canceled)
                    {
                        await CancelAndDrainAsync(activityCancellation, active).ConfigureAwait(false);
                        return;
                    }

                    if (completedSynchronously)
                    {
                        await Task.Yield();
                    }
                }

                return;
            }

            Deadline deadline = clock.After(clock.Now, duration.Value);

            void TryStart()
            {
                if (activityCancellation.IsCancellationRequested
                    || clock.Remaining(deadline) <= TimeSpan.Zero)
                {
                    return;
                }

                active.Add(exchangeAsync(sequence++, activityCancellation.Token));
            }

            for (int i = 0; i < window; i++)
            {
                TryStart();
            }

            while (active.Count > 0)
            {
                Task<PingStep>? completed = TakeCompleted(active);
                bool completedSynchronously = completed is not null;
                completed ??= await Task.WhenAny(active).ConfigureAwait(false);
                active.Remove(completed);
                PingStep step;
                try
                {
                    step = await completed.ConfigureAwait(false);
                }
                catch
                {
                    await CancelAndDrainAsync(activityCancellation, active).ConfigureAwait(false);
                    throw;
                }

                if (step == PingStep.Canceled)
                {
                    await CancelAndDrainAsync(activityCancellation, active).ConfigureAwait(false);
                    return;
                }

                TryStart();

                // A transport can complete exchanges synchronously; yielding only on
                // that path keeps cancellation and the manual clock observable from
                // other threads without penalizing asynchronous transports.
                if (completedSynchronously)
                {
                    await Task.Yield();
                }
            }
        }

        private static Task<PingStep>? TakeCompleted(List<Task<PingStep>> active)
        {
            for (int i = 0; i < active.Count; i++)
            {
                if (active[i].IsCompleted)
                {
                    return active[i];
                }
            }

            return null;
        }

        private static async Task CancelAndDrainAsync(
            CancellationTokenSource cancellation,
            List<Task<PingStep>> active)
        {
            cancellation.Cancel();
            foreach (Task<PingStep> task in active)
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch
                {
                    // The first failure remains primary.
                }
            }

            active.Clear();
        }

        /// <summary>
        /// Waits for a transport signal, a terminal stop, cancellation, or the
        /// operation timeout. The already-completed cases return cached tasks.
        /// </summary>
        public static Task<PingSignal> WaitForSignalAsync(
            IScenarioClock clock,
            TimeSpan timeout,
            Task signal,
            Task stopped,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return CanceledResult;
            }

            if (signal.IsCompleted)
            {
                return SignalResult;
            }

            if (stopped.IsCompleted)
            {
                return StoppedResult;
            }

            return WaitForSignalCoreAsync(clock, timeout, signal, stopped, cancellationToken);
        }

        public static Task<PingSignal> WaitForSignalAsync<T>(
            IScenarioClock clock,
            TimeSpan timeout,
            IReusableCompletionSource<T> signal,
            Task stopped,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return CanceledResult;
            }

            if (signal.IsCompleted)
            {
                return SignalResult;
            }

            if (stopped.IsCompleted)
            {
                return StoppedResult;
            }

            Task signalTask = signal.GetValueTask().AsTask();
            return WaitForSignalCoreAsync(clock, timeout, signalTask, stopped, cancellationToken);
        }

        private static async Task<PingSignal> WaitForSignalCoreAsync(
            IScenarioClock clock,
            TimeSpan timeout,
            Task signal,
            Task stopped,
            CancellationToken cancellationToken)
        {
            Task<Task> either = Task.WhenAny(signal, stopped);
            Deadline deadline = clock.After(clock.Now, timeout);
            try
            {
                await clock.WaitAsync(either, deadline, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return PingSignal.Timeout;
            }
            catch (OperationCanceledException)
            {
                return PingSignal.Canceled;
            }

            Task completed = await either.ConfigureAwait(false);
            return ReferenceEquals(completed, signal)
                ? PingSignal.Signal
                : PingSignal.Stopped;
        }

        /// <summary>
        /// Waits for a cleanup task up to the scenario timeout. Returns false
        /// instead of throwing when the timeout wins.
        /// </summary>
        public static async Task<bool> WaitForCompletionAsync(
            IScenarioClock clock,
            TimeSpan timeout,
            Task task)
        {
            if (task.IsCompleted)
            {
                return true;
            }

            Deadline deadline = clock.After(clock.Now, timeout);
            try
            {
                await clock.WaitAsync(task, deadline).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }
    }

    internal interface IReusableCompletionSource<T>
    {
        bool IsCompleted { get; }

        T Result { get; }

        ValueTask<T> GetValueTask();
    }

    internal sealed class ReusableCompletionSource<T> : IValueTaskSource<T>, IReusableCompletionSource<T>
    {
        private ManualResetValueTaskSourceCore<T> _core;
        private volatile bool _completed;

        public ReusableCompletionSource()
        {
            _core.RunContinuationsAsynchronously = true;
        }

        public bool IsCompleted => _completed;

        public T Result { get; private set; } = default!;

        public void Reset()
        {
            _core.Reset();
            Result = default!;
            _completed = false;
        }

        public void SetResult(T result)
        {
            Result = result;
            _core.SetResult(result);
            _completed = true;
        }

        public ValueTask<T> GetValueTask()
        {
            return new ValueTask<T>(this, _core.Version);
        }

        public T GetResult(short token)
        {
            return _core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            return _core.GetStatus(token);
        }

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
        }
    }
}
