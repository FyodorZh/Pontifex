using System;
using System.Threading;
using System.Threading.Tasks;
using Pontifex.StopReasons;

namespace Pontifex.EndToEndScenarios.Scenarios.Ping
{
    /// <summary>
    /// Disposal wrapper shared by the raw Ping servers. The transport factory tracks
    /// every created handler, so draining active callbacks is already part of the
    /// handler-tracking wait and no separate drain phase is needed.
    /// </summary>
    internal sealed class PingRawScenarioServer : IScenarioServer
    {
        private readonly ITransport _server;
        private readonly TaskCompletionSource<StopReason> _stopped;
        private readonly Func<TimeProvider, long, Task> _waitForHandlers;
        private readonly StopReason _stopReason;
        private int _disposed;

        public PingRawScenarioServer(
            ITransport server,
            TaskCompletionSource<StopReason> stopped,
            Func<TimeProvider, long, Task> waitForHandlers,
            StopReason stopReason)
        {
            _server = server;
            _stopped = stopped;
            _waitForHandlers = waitForHandlers;
            _stopReason = stopReason;
        }

        public Task DrainActiveCallbacksAsync(
            TimeProvider clock,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            // Terminal handlers are tracked by the factory; DisposeAsync waits for
            // every fresh handler to stop.
            return Task.CompletedTask;
        }

        public async Task DisposeAsync(
            TimeProvider clock,
            long deadlineTimestamp)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _server.Stop(_stopReason);

            await clock.WaitBoundedAsync(_stopped.Task,
                deadlineTimestamp).ConfigureAwait(false);
            await _waitForHandlers(clock, deadlineTimestamp)
                .ConfigureAwait(false);
        }
    }
}
