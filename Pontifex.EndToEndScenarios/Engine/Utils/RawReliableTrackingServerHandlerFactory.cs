using System;
using System.Threading;
using System.Threading.Tasks;
using Pontifex.Raw.Reliable;
using Pontifex.Utils;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// Tracks every admitted reliable server session and every in-flight factory
    /// call so scenario disposal can wait for terminal handler callbacks.
    /// </summary>
    public sealed class RawReliableTrackingServerHandlerFactory
        : IRawReliableServerHandlerFactory<IRawReliableServerHandler>
    {
        private readonly IRawReliableServerHandlerFactory<IRawReliableServerHandler> _inner;
        private readonly ServerHandlerTracker _tracker = new();

        public RawReliableTrackingServerHandlerFactory(
            IRawReliableServerHandlerFactory<IRawReliableServerHandler> inner)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        }

        public IRawReliableServerHandler? TryCreate(IEndPoint remote)
        {
            _tracker.BeginCreate();
            IRawReliableServerHandler? handler = null;
            try
            {
                handler = _inner.TryCreate(remote);
                return handler is null ? null : new TrackingHandler(handler, _tracker);
            }
            finally
            {
                _tracker.CompleteCreate(handler is not null);
            }
        }

        public Task WaitForAllStoppedAsync(
            TimeProvider clock,
            long deadlineTimestamp,
            CancellationToken cancellationToken = default)
        {
            return _tracker.WaitForAllStoppedAsync(
                clock,
                deadlineTimestamp,
                "Server session handlers did not stop before the deadline.",
                cancellationToken);
        }

        private sealed class TrackingHandler : IRawReliableServerHandler
        {
            private readonly IRawReliableServerHandler _inner;
            private readonly ServerHandlerTracker _tracker;
            private int _stopped;

            public TrackingHandler(IRawReliableServerHandler inner, ServerHandlerTracker tracker)
            {
                _inner = inner;
                _tracker = tracker;
            }

            public void OnConnected(IRawReliableEndpoint endPoint) => _inner.OnConnected(endPoint);

            public void OnReceived(UnionDataList receivedBuffer) => _inner.OnReceived(receivedBuffer);

            public void OnDisconnected(StopReason reason) => _inner.OnDisconnected(reason);

            public void OnStopped(StopReason reason)
            {
                try
                {
                    _inner.OnStopped(reason);
                }
                finally
                {
                    if (Interlocked.Exchange(ref _stopped, 1) == 0)
                    {
                        _tracker.HandlerStopped();
                    }
                }
            }
        }
    }
}
