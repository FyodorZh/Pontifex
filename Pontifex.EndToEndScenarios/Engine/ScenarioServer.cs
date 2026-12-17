using System;
using System.Threading;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.StopReasons;
using Scriba;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// Runner-owned shared server runtime. The runner constructs it, starts the
    /// transport once, and owns stop and stopped tracking.
    /// </summary>
    public sealed class ScenarioServer
    {
        private readonly ITransport _transport;
        private readonly StopReason _stopReason;
        private readonly TaskCompletionSource<StopReason> _stopped =
            new TaskCompletionSource<StopReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposed;

        private ScenarioServer(ITransport transport, StopReason stopReason)
        {
            _transport = transport;
            _stopReason = stopReason;
        }

        public ITransport Transport => _transport;

        public Task Stopped => _stopped.Task;

        /// <summary>
        /// Builds and initializes the scenario server through the transport source,
        /// starts it, and stops the partial transport if any startup step fails.
        /// </summary>
        public static async Task<ScenarioServer> StartAsync(
            IScenario scenario,
            ITransportSource source,
            IMemoryRental memory,
            ILogger logger)
        {
            if (scenario is null)
            {
                throw new ArgumentNullException(nameof(scenario));
            }

            if (source is null)
            {
                throw new ArgumentNullException(nameof(source));
            }

            if (memory is null)
            {
                throw new ArgumentNullException(nameof(memory));
            }

            if (logger is null)
            {
                throw new ArgumentNullException(nameof(logger));
            }

            ITransport transport = source.BuildServer(memory, logger)
                ?? throw new InvalidOperationException(
                    "The transport source produced no server transport.");
            bool started = false;
            try
            {
                await scenario.InitializeServerAsync(transport, memory, logger)
                    .ConfigureAwait(false);
                StopReason stopReason = scenario.CreateServerStopReason()
                    ?? throw new InvalidOperationException(
                        "The scenario produced no server stop reason.");
                var server = new ScenarioServer(transport, stopReason);
                if (!transport.Start(server.OnStopped))
                {
                    throw new InvalidOperationException(
                        $"The {scenario.TransportType} server did not start.");
                }

                started = true;
                return server;
            }
            catch
            {
                if (!started)
                {
                    StopPartialTransport(transport);
                }

                throw;
            }
        }

        public async Task DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _transport.Stop(_stopReason);
            await _stopped.Task.ConfigureAwait(false);
        }

        private void OnStopped(StopReason reason)
        {
            _stopped.TrySetResult(reason);
        }

        private static void StopPartialTransport(ITransport transport)
        {
            try
            {
                transport.Stop(new UserIntention("end-to-end", "partial startup cleanup"));
            }
            catch
            {
                // The startup failure stays primary.
            }
        }
    }
}
