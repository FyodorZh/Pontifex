using System;
using System.Threading;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// Executes one shared server and a set of concurrent workers. Run length
    /// belongs to the scenario, and workers are cancelled only by the caller or
    /// by a sibling fault.
    /// </summary>
    public sealed class ScenarioRunner
    {
        private readonly IScenarioClock _clock;

        public ScenarioRunner(IScenarioClock? clock = null)
        {
            _clock = clock ?? ScenarioClock.System;
        }

        public async Task RunAsync(
            ITransportSource transportSource,
            IScenario scenario,
            int concurrency,
            IMemoryRental? memory = null,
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

            cancellationToken.ThrowIfCancellationRequested();

            IMemoryRental runMemory = memory ?? MemoryRental.Shared;
            var errorConsumer = new ErrorRecordingConsumer();
            var logger = new Logger(new ILogConsumer[] { errorConsumer });
            logger.LogFor = Severity.WARN;

            using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            ScenarioServer? server = null;
            Exception? runFailure = null;
            Exception? cleanupFailure = null;

            try
            {
                server = await ScenarioServer.StartAsync(scenario, transportSource, runMemory, logger)
                    .ConfigureAwait(false);

                runFailure = await RunWorkersAsync(
                    scenario,
                    transportSource,
                    runMemory,
                    logger,
                    concurrency,
                    runCancellation,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                runFailure = exception;
            }
            finally
            {
                if (server is not null)
                {
                    try
                    {
                        await server.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        cleanupFailure = exception;
                    }
                }
            }

            bool callerCanceled = cancellationToken.IsCancellationRequested;
            if (runFailure is OperationCanceledException && callerCanceled)
            {
                runFailure = null;
            }

            if (runFailure is null && errorConsumer.HasError)
            {
                runFailure = new InvalidOperationException(
                    $"logger: {errorConsumer.FirstError}");
            }

            if (runFailure is null && cleanupFailure is not null)
            {
                runFailure = cleanupFailure;
                cleanupFailure = null;
            }

            if (runFailure is null)
            {
                if (callerCanceled)
                {
                    throw new OperationCanceledException(
                        "The scenario run was canceled by the caller.",
                        cancellationToken);
                }

                return;
            }

            throw new ScenarioRunException(runFailure, cleanupFailure);
        }

        private async Task<Exception?> RunWorkersAsync(
            IScenario scenario,
            ITransportSource source,
            IMemoryRental memory,
            ILogger logger,
            int concurrency,
            CancellationTokenSource runCancellation,
            CancellationToken callerToken)
        {
            callerToken.ThrowIfCancellationRequested();

            var workers = new Task[concurrency];
            for (int i = 0; i < concurrency; i++)
            {
                int workerId = i;
                workers[i] = Task.Run(async () =>
                {
                    try
                    {
                        await scenario.RunWorkerAsync(
                                source,
                                _clock,
                                memory,
                                logger,
                                runCancellation.Token,
                                workerId)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        // A failed worker stops its siblings immediately.
                        runCancellation.Cancel();
                        throw;
                    }
                });
            }

            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch
            {
                // Faults are selected below in worker-id order; cancellations fall
                // through to the caller's cancellation reclassification.
            }

            foreach (Task worker in workers)
            {
                if (worker.IsFaulted)
                {
                    return worker.Exception!.InnerExceptions[0];
                }
            }

            return null;
        }
    }
}
