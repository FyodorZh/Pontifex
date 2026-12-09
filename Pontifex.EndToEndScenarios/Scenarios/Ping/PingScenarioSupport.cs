using System;
using System.Threading;
using System.Threading.Tasks;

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

        /// <summary>The exchange already shut the session down; the loop must return.</summary>
        Finished,
    }

    /// <summary>
    /// Signal observed while waiting for a transport callback.
    /// </summary>
    internal enum PingSignal
    {
        Signal,
        Stopped,
        Canceled,
    }

    /// <summary>
    /// Shared Ping parameter rules. Messages are normative and tests match them.
    /// </summary>
    internal static class PingParameters
    {
        public const int MinimumPayloadSize = 10;

        public static void ValidateDelay(TimeSpan delay, string parameterName)
        {
            if (delay < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    parameterName,
                    "The inter-operation delay cannot be negative.");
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
    }

    /// <summary>
    /// Shared Ping worker loop. A null duration performs one operation; a positive
    /// duration keeps exchanging until the scenario-owned deadline. Either way the
    /// worker stops its own transport best-effort; there is no graceful termination
    /// path.
    /// </summary>
    internal static class PingWorker
    {
        public static async Task RunAsync(
            ScenarioWorkerContext context,
            TimeSpan? duration,
            TimeSpan delay,
            Func<int, Task<PingStep>> exchangeAsync,
            Func<Task> shutdownAsync)
        {
            if (context.Materialization is null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            if (exchangeAsync is null)
            {
                throw new ArgumentNullException(nameof(exchangeAsync));
            }

            if (shutdownAsync is null)
            {
                throw new ArgumentNullException(nameof(shutdownAsync));
            }

            long? deadline = duration is null
                ? null
                : context.Clock.AddDuration(
                    context.Clock.GetTimestamp(),
                    duration.Value);

            int sequence = 0;
            while (!context.CancellationToken.IsCancellationRequested
                   && IsWithinDeadline(context.Clock, deadline))
            {
                PingStep step = await exchangeAsync(sequence).ConfigureAwait(false);
                if (step == PingStep.Finished)
                {
                    return;
                }

                if (step == PingStep.Canceled)
                {
                    break;
                }

                sequence++;
                if (deadline is null)
                {
                    break;
                }

                TimeSpan remaining = context.Clock.Remaining(deadline.Value);
                TimeSpan wait = delay < remaining ? delay : remaining;
                if (!await context.Clock.DelayAsync(wait, context.CancellationToken)
                        .ConfigureAwait(false))
                {
                    break;
                }
            }

            await shutdownAsync().ConfigureAwait(false);
        }

        private static bool IsWithinDeadline(TimeProvider clock, long? deadline)
        {
            return deadline is null || clock.GetTimestamp() < deadline.Value;
        }

        /// <summary>
        /// Waits for a transport signal, a terminal stop, or cancellation. The
        /// cancellation branch is the only scenario termination path.
        /// </summary>
        public static async Task<PingSignal> WaitForSignalAsync(
            Task signal,
            Task stopped,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return PingSignal.Canceled;
            }

            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration =
                cancellationToken.Register(() => canceled.TrySetResult(true));

            Task completed = await Task.WhenAny(signal, stopped, canceled.Task)
                .ConfigureAwait(false);
            if (ReferenceEquals(completed, signal))
            {
                return PingSignal.Signal;
            }

            if (ReferenceEquals(completed, stopped))
            {
                return PingSignal.Stopped;
            }

            return PingSignal.Canceled;
        }
    }
}
