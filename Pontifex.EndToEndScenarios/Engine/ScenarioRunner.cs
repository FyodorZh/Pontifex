using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// Executes one shared server and a set of concurrent workers. Deadlines are
    /// absolute timestamps from the injected clock; run length belongs to the
    /// scenario, and workers are cancelled only by the caller or by a sibling fault.
    /// </summary>
    public sealed class ScenarioRunner
    {
        private static readonly TimeSpan PhaseBudget = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan EmergencyMargin = TimeSpan.FromSeconds(1);

        private readonly TimeProvider _clock;

        public ScenarioRunner(TimeProvider? clock = null)
        {
            _clock = clock ?? TimeProvider.System;
        }

        public async Task<TransportFormulaPair> RunAsync(
            ITransportSource transportSource,
            IScenario scenario,
            int concurrency,
            CancellationToken cancellationToken = default)
        {
            if (transportSource is null)
            {
                throw new ArgumentNullException(nameof(transportSource));
            }

            if (scenario is null)
            {
                throw new ArgumentNullException(nameof(scenario));
            }

            if (concurrency < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(concurrency),
                    "Concurrency must be at least one.");
            }

            bool callerCanceled = cancellationToken.IsCancellationRequested;
            if (callerCanceled)
            {
                throw new OperationCanceledException(
                    "The scenario run was canceled by the caller.",
                    cancellationToken);
            }

            using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            ITransportMaterialization? instance = null;
            IScenarioServer? server = null;
            Exception? failure = null;

            try
            {
                long materializationGuard = _clock.AddDuration(
                    _clock.GetTimestamp(),
                    PhaseBudget + EmergencyMargin);
                instance = await _clock.InvokeBoundedAsync(
                    () => transportSource.Build(),
                    materializationGuard,
                    cancellationToken).ConfigureAwait(false);

                long startupDeadline = _clock.AddDuration(_clock.GetTimestamp(), PhaseBudget);
                long startupGuard = _clock.AddDuration(startupDeadline, EmergencyMargin);
                server = await _clock.InvokeBoundedAsync(
                    () => scenario.StartServerAsync(instance),
                    startupGuard,
                    cancellationToken).ConfigureAwait(false);

                await RunWorkersAsync(
                    scenario,
                    concurrency,
                    instance,
                    server,
                    runCancellation,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            Exception? serverCleanupFailure = server is null
                ? null
                : await TryCleanupAsync(() => DisposeServerAsync(server)).ConfigureAwait(false);
            Exception? materializationCleanupFailure = instance is null
                ? null
                : await TryCleanupAsync(() => DisposeMaterializationAsync(instance)).ConfigureAwait(false);

            var loggerFailures = new List<Exception>();
            instance?.Logger.AddErrorsTo(loggerFailures, "logger");

            callerCanceled |= cancellationToken.IsCancellationRequested;
            if (failure is OperationCanceledException && callerCanceled)
            {
                failure = null;
            }

            var secondary = new List<Exception>();
            Exception? primary = failure;
            if (primary is null)
            {
                primary = serverCleanupFailure;
            }
            else if (serverCleanupFailure is not null)
            {
                secondary.Add(serverCleanupFailure);
            }

            if (primary is null)
            {
                primary = materializationCleanupFailure;
            }
            else if (materializationCleanupFailure is not null)
            {
                secondary.Add(materializationCleanupFailure);
            }

            if (primary is null && loggerFailures.Count > 0)
            {
                primary = loggerFailures[0];
                loggerFailures.RemoveAt(0);
            }

            secondary.AddRange(loggerFailures);

            if (primary is null)
            {
                if (callerCanceled)
                {
                    throw new OperationCanceledException(
                        "The scenario run was canceled by the caller.",
                        cancellationToken);
                }

                if (instance is null)
                {
                    throw new ScenarioRunException(
                        new InvalidOperationException(
                            "The scenario run completed without materialized state."));
                }

                return instance.Formulas;
            }

            throw new ScenarioRunException(primary, CollapseSecondary(secondary), instance?.Formulas);
        }

        private static Exception? CollapseSecondary(List<Exception> secondary)
        {
            if (secondary.Count == 0)
            {
                return null;
            }

            return secondary.Count == 1 ? secondary[0] : new AggregateException(secondary);
        }

        private async Task<Exception?> TryCleanupAsync(Func<Task> dispose)
        {
            try
            {
                await dispose().ConfigureAwait(false);
                return null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }

        private async Task DisposeServerAsync(IScenarioServer server)
        {
            long cleanupDeadline = _clock.AddDuration(_clock.GetTimestamp(), PhaseBudget);
            long cleanupGuard = _clock.AddDuration(cleanupDeadline, EmergencyMargin);
            await _clock.InvokeBoundedAsync(
                () => server.DisposeAsync(_clock, cleanupDeadline),
                cleanupGuard,
                CancellationToken.None).ConfigureAwait(false);
        }

        private async Task DisposeMaterializationAsync(ITransportMaterialization instance)
        {
            long cleanupGuard = _clock.AddDuration(
                _clock.GetTimestamp(),
                PhaseBudget + EmergencyMargin);
            await _clock.InvokeBoundedAsync(
                () => instance.DisposeAsync().AsTask(),
                cleanupGuard,
                CancellationToken.None).ConfigureAwait(false);
        }

        private async Task RunWorkersAsync(
            IScenario scenario,
            int concurrency,
            ITransportMaterialization instance,
            IScenarioServer server,
            CancellationTokenSource runCancellation,
            CancellationToken callerToken)
        {
            if (callerToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(
                    "The run was canceled before workers were released.",
                    callerToken);
            }

            var workers = new Task[concurrency];
            for (int i = 0; i < concurrency; i++)
            {
                var context = new ScenarioWorkerContext(instance, _clock, runCancellation.Token, i);
                workers[i] = Task.Run(() => RunWorkerAsync(scenario, server, context, runCancellation));
            }

            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch
            {
                runCancellation.Cancel();
                await AwaitAllQuietlyAsync(workers).ConfigureAwait(false);
                foreach (Task worker in workers)
                {
                    if (worker.IsFaulted)
                    {
                        worker.GetAwaiter().GetResult();
                    }
                }

                throw;
            }
        }

        private static async Task RunWorkerAsync(
            IScenario scenario,
            IScenarioServer server,
            ScenarioWorkerContext context,
            CancellationTokenSource runCancellation)
        {
            try
            {
                await scenario.RunWorkerAsync(server, context).ConfigureAwait(false);
            }
            catch
            {
                // A failed worker stops its siblings immediately.
                runCancellation.Cancel();
                throw;
            }
        }

        private static async Task AwaitAllQuietlyAsync(Task[] workers)
        {
            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch
            {
                // A sibling may fault or cancel after the primary failure.
            }
        }
    }
}
