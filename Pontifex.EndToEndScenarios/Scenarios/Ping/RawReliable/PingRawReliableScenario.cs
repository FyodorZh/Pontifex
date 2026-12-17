using System;
using System.Threading;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.Raw.Reliable;
using Pontifex.StopReasons;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.EndToEndScenarios.Scenarios.Ping
{
    /// <summary>
    /// RawReliable Ping: one shared echo server and one reliable client per worker.
    /// Every worker performs an exact-size Ping/Pong exchange, validates the echoed
    /// content, and treats terminal handler callbacks as part of its lifecycle.
    /// <see cref="PingRawReliableScenario.Duration"/> controls the run length.
    /// </summary>
    public sealed class PingRawReliableScenario : IScenario
    {
        public PingRawReliableScenario(
            int payloadSize,
            TimeSpan? duration = null,
            int maxPingsInProgress = 1,
            TimeSpan? timeout = null)
        {
            PingParameters.ValidatePayloadSize(payloadSize, nameof(payloadSize));
            PingParameters.ValidateDuration(duration, nameof(duration));
            PingParameters.ValidateMaxPingsInProgress(maxPingsInProgress, nameof(maxPingsInProgress));
            TimeSpan resolvedTimeout = timeout ?? PingParameters.DefaultTimeout;
            PingParameters.ValidateTimeout(resolvedTimeout, nameof(timeout));

            PayloadSize = payloadSize;
            Duration = duration;
            MaxPingsInProgress = maxPingsInProgress;
            Timeout = resolvedTimeout;
        }

        public int PayloadSize { get; }

        public TimeSpan? Duration { get; }

        /// <summary>
        /// Maximum number of unconfirmed Pings allowed in addition to the first one:
        /// the in-flight window is this value plus one. Zero keeps the sequential
        /// behavior (one Ping in flight); the default one allows two in flight. A null
        /// duration always sends the whole window once.
        /// </summary>
        public int MaxPingsInProgress { get; }

        /// <summary>
        /// Maximum wait for connection establishment and for each Ping exchange.
        /// </summary>
        public TimeSpan Timeout { get; }

        public TransportType TransportType => TransportType.RawReliable;

        public Task InitializeServerAsync(
            ITransport server,
            IMemoryRental memory,
            ILogger logger)
        {
            if (server is not IRawReliableServer rawServer)
            {
                throw new InvalidOperationException(
                    $"The RawReliable Ping server must build {nameof(IRawReliableServer)}.");
            }

            var factory = new EchoServerHandlerFactory(logger, PayloadSize);
            if (!rawServer.Init(factory))
            {
                throw new InvalidOperationException("The RawReliable server did not accept its factory.");
            }

            return Task.CompletedTask;
        }

        public StopReason CreateServerStopReason()
        {
            return new UserIntention("end-to-end", "raw-reliable ping server stopped");
        }

        public async Task RunWorkerAsync(
            ITransportSource source,
            IScenarioClock clock,
            IMemoryRental memory,
            ILogger logger,
            CancellationToken cancellationToken,
            int workerId)
        {
            if (source is null)
            {
                throw new ArgumentNullException(nameof(source));
            }

            ITransport built = source.BuildClient(memory, logger);
            if (built is not IRawReliableClient client)
            {
                throw new InvalidOperationException(
                    $"The RawReliable Ping worker must build {nameof(IRawReliableClient)}.");
            }

            var handler = new PingClientHandler(PayloadSize);
            var stopped = new TaskCompletionSource<StopReason>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!client.Init(handler))
            {
                StopPartialClient(client);
                throw new InvalidOperationException("The RawReliable client did not accept its handler.");
            }

            if (!client.Start(reason => stopped.TrySetResult(reason)))
            {
                StopPartialClient(client);
                throw new InvalidOperationException("The RawReliable client did not start.");
            }

            IRawReliableEndpoint endpoint;
            try
            {
                endpoint = await WaitForConnectionAsync(handler, clock, cancellationToken)
                    .ConfigureAwait(false);

                await PingWorker.RunAsync(
                        clock,
                        cancellationToken,
                        Duration,
                        MaxPingsInProgress,
                        (sequence, exchangeToken) => ExchangeAsync(
                            endpoint,
                            handler,
                            memory,
                            clock,
                            exchangeToken,
                            sequence))
                    .ConfigureAwait(false);
                handler.ThrowIfFailed();
                if (!cancellationToken.IsCancellationRequested
                    && (handler.Stopped.Task.IsCompleted || stopped.Task.IsCompleted))
                {
                    throw new InvalidOperationException(
                        "The RawReliable client stopped unexpectedly.");
                }
            }
            catch
            {
                await StopOnFailureAsync(client, handler, stopped, clock, Timeout)
                    .ConfigureAwait(false);
                throw;
            }

            await DisconnectAndAwaitStopAsync(
                    client,
                    handler,
                    stopped,
                    endpoint,
                    clock,
                    Timeout)
                .ConfigureAwait(false);
            if (!cancellationToken.IsCancellationRequested)
            {
                handler.ThrowIfFailed();
            }
        }

        private Task<PingStep> ExchangeAsync(
            IRawReliableEndpoint endpoint,
            PingClientHandler handler,
            IMemoryRental memory,
            IScenarioClock clock,
            CancellationToken cancellationToken,
            int sequence)
        {
            try
            {
                handler.ThrowIfFailed();
            }
            catch (Exception exception)
            {
                return PingWorker.FaultedStepTask(exception);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return PingWorker.CanceledStepTask;
            }

            UnionDataList payload;
            try
            {
                payload = PingPayload.Create(
                    memory,
                    PayloadSize,
                    sequence);
            }
            catch (Exception exception)
            {
                return PingWorker.FaultedStepTask(exception);
            }

            if (payload.GetDataSize() > endpoint.MessageMaxByteSize)
            {
                payload.Release();
                return PingWorker.FaultedStepTask(new InvalidOperationException(
                    $"The {PayloadSize}-byte Ping exceeds the endpoint limit " +
                    $"{endpoint.MessageMaxByteSize}."));
            }

            PingRawExchangeSlot slot = handler.PrepareExchange(sequence);
            SendResult result;
            try
            {
                result = endpoint.Send(payload);
            }
            catch (Exception exception)
            {
                handler.CancelExchange(sequence);
                // A throwing call keeps ownership with the caller.
                if (payload.IsAlive)
                {
                    payload.Release();
                }

                handler.ReleaseExchange(slot, false);
                return PingWorker.FaultedStepTask(exception);
            }

            if (result == SendResult.InvalidMessage && payload.IsAlive)
            {
                // InvalidMessage keeps ownership with the caller.
                payload.Release();
            }

            if (result != SendResult.Ok)
            {
                handler.CancelExchange(sequence);
                handler.ReleaseExchange(slot, false);
                return PingWorker.FaultedStepTask(new InvalidOperationException(
                    $"The RawReliable Ping send returned {result}."));
            }

            if (cancellationToken.IsCancellationRequested)
            {
                handler.CancelExchange(sequence);
                handler.ReleaseExchange(slot, false);
                return PingWorker.CanceledStepTask;
            }

            if (slot.Completion.IsCompleted)
            {
                Exception? failure = slot.Completion.Result;
                handler.ReleaseExchange(slot, true);
                if (failure is not null)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return PingWorker.CanceledStepTask;
                    }

                    return PingWorker.FaultedStepTask(new InvalidOperationException(
                        "The RawReliable Pong failed validation.",
                        failure));
                }

                return PingWorker.ValidatedStepTask;
            }

            return ExchangeCoreAsync(handler, clock, slot, cancellationToken, sequence);
        }

        private async Task<PingStep> ExchangeCoreAsync(
            PingClientHandler handler,
            IScenarioClock clock,
            PingRawExchangeSlot slot,
            CancellationToken cancellationToken,
            int sequence)
        {
            PingSignal wait = await PingWorker.WaitForSignalAsync(
                    clock,
                    Timeout,
                    slot.Completion,
                    handler.Stopped.Task,
                    cancellationToken)
                .ConfigureAwait(false);
            if (wait == PingSignal.Canceled)
            {
                handler.CancelExchange(sequence);
                handler.ReleaseExchange(slot, false);
                return PingStep.Canceled;
            }

            if (wait == PingSignal.Timeout)
            {
                handler.CancelExchange(sequence);
                handler.ReleaseExchange(slot, false);
                throw new InvalidOperationException(
                    $"The RawReliable Pong was not received within {Timeout}.");
            }

            if (wait == PingSignal.Stopped)
            {
                handler.CancelExchange(sequence);
                handler.ReleaseExchange(slot, false);
                throw new InvalidOperationException(
                    "The RawReliable client stopped before delivering the Pong.");
            }

            Exception? failure = slot.Completion.Result;
            handler.ReleaseExchange(slot, true);
            if (failure is not null)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return PingStep.Canceled;
                }

                throw new InvalidOperationException(
                    "The RawReliable Pong failed validation.",
                    failure);
            }

            return PingStep.Validated;
        }

        private async Task<IRawReliableEndpoint> WaitForConnectionAsync(
            PingClientHandler handler,
            IScenarioClock clock,
            CancellationToken cancellationToken)
        {
            PingSignal wait = await PingWorker.WaitForSignalAsync(
                    clock,
                    Timeout,
                    handler.Connected.Task,
                    handler.Stopped.Task,
                    cancellationToken)
                .ConfigureAwait(false);

            if (wait == PingSignal.Signal)
            {
                return handler.Endpoint
                    ?? throw new InvalidOperationException("The client connected without an endpoint.");
            }

            if (wait == PingSignal.Stopped)
            {
                throw new InvalidOperationException(
                    "The RawReliable client stopped before connecting.");
            }

            if (wait == PingSignal.Timeout)
            {
                throw new InvalidOperationException(
                    $"The RawReliable client did not connect within {Timeout}.");
            }

            throw new OperationCanceledException(cancellationToken);
        }

        private static async Task DisconnectAndAwaitStopAsync(
            IRawReliableClient client,
            PingClientHandler handler,
            TaskCompletionSource<StopReason> stopped,
            IRawReliableEndpoint endpoint,
            IScenarioClock clock,
            TimeSpan timeout)
        {
            var reason = new UserIntention("end-to-end", "raw-reliable ping complete");
            if (!endpoint.Disconnect(reason))
            {
                client.Stop(reason);
            }

            Task terminal = Task.WhenAll(handler.Stopped.Task, stopped.Task);
            if (!await PingWorker.WaitForCompletionAsync(clock, timeout, terminal)
                    .ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    $"The RawReliable client did not complete terminal callbacks within {timeout}.");
            }
        }

        private static async Task StopOnFailureAsync(
            IRawReliableClient client,
            PingClientHandler handler,
            TaskCompletionSource<StopReason> stopped,
            IScenarioClock clock,
            TimeSpan timeout)
        {
            try
            {
                client.Stop(new UserIntention("end-to-end", "raw-reliable ping cleanup"));
                Task terminal = Task.WhenAll(handler.Stopped.Task, stopped.Task);
                await PingWorker.WaitForCompletionAsync(clock, timeout, terminal)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup preserves the original failure.
            }
        }

        private static void StopPartialClient(IRawReliableClient client)
        {
            client.Stop(new UserIntention("end-to-end", "partial startup cleanup"));
        }

        private sealed class EchoServerHandlerFactory
            : IRawReliableServerHandlerFactory<IRawReliableServerHandler>
        {
            private readonly ILogger _logger;
            private readonly int _payloadSize;

            public EchoServerHandlerFactory(
                ILogger logger,
                int payloadSize)
            {
                _logger = logger;
                _payloadSize = payloadSize;
            }

            public IRawReliableServerHandler? TryCreate(IEndPoint remote)
            {
                return new EchoServerHandler(_logger, _payloadSize);
            }
        }

        private sealed class EchoServerHandler : IRawReliableServerHandler
        {
            private readonly object _sequenceGate = new();
            private readonly PingEchoResponder<IRawReliableEndpoint> _echo;
            private readonly ILogger _logger;
            private readonly int _payloadSize;
            private IRawReliableEndpoint? _endpoint;
            private int _expectedSequence;

            public EchoServerHandler(ILogger logger, int payloadSize)
            {
                _logger = logger;
                _payloadSize = payloadSize;
                _echo = new PingEchoResponder<IRawReliableEndpoint>(
                    "RawReliable",
                    logger,
                    endpoint => endpoint.IsConnected);
            }

            public void OnConnected(IRawReliableEndpoint endPoint)
            {
                _endpoint = endPoint;
            }

            public void OnReceived(UnionDataList receivedBuffer)
            {
                Exception? validationFailure = null;
                lock (_sequenceGate)
                {
                    try
                    {
                        PingPayload.Validate(receivedBuffer, _payloadSize, _expectedSequence);
                        _expectedSequence++;
                    }
                    catch (Exception exception)
                    {
                        validationFailure = exception;
                    }
                }

                if (validationFailure is not null)
                {
                    _logger.e(
                        "RawReliable server received an invalid Ping payload: {0}",
                        validationFailure.Message);
                    if (receivedBuffer.IsAlive)
                    {
                        receivedBuffer.Release();
                    }

                    try
                    {
                        IRawReliableEndpoint? endpoint = _endpoint;
                        if (endpoint is not null
                            && !endpoint.Disconnect(
                                new UserIntention("end-to-end", "raw-reliable invalid ping payload")))
                        {
                            _logger.w(
                                "RawReliable server could not disconnect the invalid Ping session.");
                        }
                    }
                    catch (Exception exception)
                    {
                        _logger.w(
                            "RawReliable server invalid Ping disconnect failed: {0}",
                            exception.Message);
                    }

                    return;
                }

                _echo.Echo(_endpoint, receivedBuffer);
            }

            public void OnDisconnected(StopReason reason)
            {
            }

            public void OnStopped(StopReason reason)
            {
            }
        }

        private sealed class PingClientHandler : IRawReliableClientHandler
        {
            private readonly PingClientExchangeState _exchange;

            public PingClientHandler(int payloadSize)
            {
                _exchange = new PingClientExchangeState(payloadSize);
            }

            public TaskCompletionSource<bool> Connected { get; } =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> Stopped { get; } =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public IRawReliableEndpoint? Endpoint { get; private set; }

            public PingRawExchangeSlot PrepareExchange(int sequence)
            {
                return _exchange.PrepareExchange(sequence);
            }

            public void ReleaseExchange(PingRawExchangeSlot slot, bool reusable)
            {
                _exchange.ReleaseExchange(slot, reusable);
            }

            public void CancelExchange(int sequence)
            {
                _exchange.CancelExchange(sequence);
            }

            public void ThrowIfFailed()
            {
                Exception? failure = _exchange.Failure;
                if (failure is not null)
                {
                    throw new InvalidOperationException(
                        "The RawReliable Pong protocol was violated.",
                        failure);
                }
            }

            public void OnConnected(IRawReliableEndpoint endPoint)
            {
                Endpoint = endPoint;
                Connected.TrySetResult(true);
            }

            public void OnReceived(UnionDataList receivedBuffer)
            {
                _exchange.Receive(receivedBuffer);
            }

            public void OnDisconnected(StopReason reason)
            {
            }

            public void OnStopped(StopReason reason)
            {
                Stopped.TrySetResult(true);
            }
        }
    }
}
