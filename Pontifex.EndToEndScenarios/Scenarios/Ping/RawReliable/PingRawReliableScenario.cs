using System;
using System.Threading;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.Raw.Reliable;
using Pontifex.StopReasons;
using Pontifex.Utils;

namespace Pontifex.EndToEndScenarios.Scenarios.Ping
{
    /// <summary>
    /// RawReliable Ping: one shared echo server and one reliable client per worker.
    /// Every worker performs an exact-size Ping/Pong exchange, validates the echoed
    /// content, and treats terminal handler callbacks as part of its lifecycle.
    /// <see cref="PingRawReliableScenario.Delay"/> is an inter-operation delay only;
    /// <see cref="PingRawReliableScenario.Duration"/> controls the run length.
    /// </summary>
    public sealed class PingRawReliableScenario : IScenario
    {
        public PingRawReliableScenario(TimeSpan delay, int payloadSize, TimeSpan? duration = null)
        {
            PingParameters.ValidateDelay(delay, nameof(delay));
            PingParameters.ValidatePayloadSize(payloadSize, nameof(payloadSize));
            PingParameters.ValidateDuration(duration, nameof(duration));

            Delay = delay;
            PayloadSize = payloadSize;
            Duration = duration;
        }

        public TimeSpan Delay { get; }

        public int PayloadSize { get; }

        public TimeSpan? Duration { get; }

        public Task<IScenarioServer> StartServerAsync(ITransportMaterialization materialization)
        {
            ITransport built = materialization.BuildServer();
            if (built is not IRawReliableServer server)
            {
                throw new InvalidOperationException(
                    $"The RawReliable Ping server must build {nameof(IRawReliableServer)}.");
            }

            var tracking = new RawReliableTrackingServerHandlerFactory(
                new EchoServerHandlerFactory(materialization.Memory, materialization.Logger));
            if (!server.Init(tracking))
            {
                StopPartialServer(server);
                throw new InvalidOperationException("The RawReliable server did not accept its factory.");
            }

            var stopped = new TaskCompletionSource<StopReason>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!server.Start(reason => stopped.TrySetResult(reason)))
            {
                StopPartialServer(server);
                throw new InvalidOperationException("The RawReliable server did not start.");
            }

            return Task.FromResult<IScenarioServer>(new PingRawScenarioServer(
                server,
                stopped,
                (clock, deadline) => tracking.WaitForAllStoppedAsync(clock, deadline),
                new UserIntention("end-to-end", "raw-reliable ping server stopped")));
        }

        public async Task RunWorkerAsync(IScenarioServer server, ScenarioWorkerContext context)
        {
            ITransport built = context.Materialization.BuildClient();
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

            try
            {
                await RunClientSessionAsync(client, handler, stopped, context).ConfigureAwait(false);
            }
            catch
            {
                await TryStopClientAsync(client, handler, stopped, context).ConfigureAwait(false);
                throw;
            }

            await StopClientAsync(client, handler, stopped, context).ConfigureAwait(false);
        }

        private async Task RunClientSessionAsync(
            IRawReliableClient client,
            PingClientHandler handler,
            TaskCompletionSource<StopReason> stopped,
            ScenarioWorkerContext context)
        {
            IRawReliableEndpoint endpoint = await WaitForConnectionAsync(handler, context)
                .ConfigureAwait(false);

            await PingWorker.RunAsync(
                    context,
                    Duration,
                    Delay,
                    sequence => ExchangeAsync(endpoint, handler, context, sequence),
                    () => DisconnectAndAwaitStopAsync(client, handler, stopped, endpoint, context))
                .ConfigureAwait(false);
        }

        private async Task<PingStep> ExchangeAsync(
            IRawReliableEndpoint endpoint,
            PingClientHandler handler,
            ScenarioWorkerContext context,
            int sequence)
        {
            UnionDataList payload = PingPayload.Create(
                context.Materialization.Memory,
                PayloadSize,
                sequence);
            if (payload.GetDataSize() > endpoint.MessageMaxByteSize)
            {
                payload.Release();
                throw new InvalidOperationException(
                    $"The {PayloadSize}-byte Ping exceeds the endpoint limit " +
                    $"{endpoint.MessageMaxByteSize}.");
            }

            handler.PrepareExchange(sequence);
            SendResult result;
            try
            {
                result = endpoint.Send(payload);
            }
            catch
            {
                // A throwing call keeps ownership with the caller.
                if (payload.IsAlive)
                {
                    payload.Release();
                }

                throw;
            }

            if (result == SendResult.InvalidMessage && payload.IsAlive)
            {
                // InvalidMessage keeps ownership with the caller.
                payload.Release();
            }

            if (result != SendResult.Ok)
            {
                throw new InvalidOperationException(
                    $"The RawReliable Ping send returned {result}.");
            }

            PingSignal wait = await PingWorker.WaitForSignalAsync(
                    handler.Exchange,
                    handler.Stopped.Task,
                    context.CancellationToken)
                .ConfigureAwait(false);
            if (wait == PingSignal.Canceled)
            {
                return PingStep.Canceled;
            }

            if (wait == PingSignal.Stopped)
            {
                throw new InvalidOperationException(
                    "The RawReliable client stopped before delivering the Pong.");
            }

            Exception? failure = await handler.Exchange.ConfigureAwait(false);
            if (failure is not null)
            {
                throw new InvalidOperationException(
                    "The RawReliable Pong failed validation.",
                    failure);
            }

            return PingStep.Validated;
        }

        private static async Task<IRawReliableEndpoint> WaitForConnectionAsync(
            PingClientHandler handler,
            ScenarioWorkerContext context)
        {
            PingSignal wait = await PingWorker.WaitForSignalAsync(
                    handler.Connected.Task,
                    handler.Stopped.Task,
                    context.CancellationToken)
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

            throw new OperationCanceledException(context.CancellationToken);
        }

        private async Task DisconnectAndAwaitStopAsync(
            IRawReliableClient client,
            PingClientHandler handler,
            TaskCompletionSource<StopReason> stopped,
            IRawReliableEndpoint endpoint,
            ScenarioWorkerContext context)
        {
            var reason = new UserIntention("end-to-end", "raw-reliable ping complete");
            if (!endpoint.Disconnect(reason))
            {
                client.Stop(reason);
            }

            await AwaitTerminalCallbacksAsync(
                    handler,
                    stopped,
                    context.Clock,
                    ScenarioCleanup.Deadline(context.Clock))
                .ConfigureAwait(false);
        }

        private async Task StopClientAsync(
            IRawReliableClient client,
            PingClientHandler handler,
            TaskCompletionSource<StopReason> stopped,
            ScenarioWorkerContext context)
        {
            client.Stop(new UserIntention("end-to-end", "raw-reliable ping cleanup"));
            await AwaitTerminalCallbacksAsync(
                    handler,
                    stopped,
                    context.Clock,
                    ScenarioCleanup.Deadline(context.Clock))
                .ConfigureAwait(false);
        }

        private async Task TryStopClientAsync(
            IRawReliableClient client,
            PingClientHandler handler,
            TaskCompletionSource<StopReason> stopped,
            ScenarioWorkerContext context)
        {
            try
            {
                await StopClientAsync(client, handler, stopped, context).ConfigureAwait(false);
            }
            catch
            {
                // Bounded abandonment preserves the original failure.
            }
        }

        private static void StopPartialServer(IRawReliableServer server)
        {
            server.Stop(new UserIntention("end-to-end", "partial startup cleanup"));
        }

        private static void StopPartialClient(IRawReliableClient client)
        {
            client.Stop(new UserIntention("end-to-end", "partial startup cleanup"));
        }

        private static Task AwaitTerminalCallbacksAsync(
            PingClientHandler handler,
            TaskCompletionSource<StopReason> stopped,
            TimeProvider clock,
            long deadlineTimestamp)
        {
            return clock.WaitBoundedAsync(Task.WhenAll(handler.Stopped.Task, stopped.Task),
                deadlineTimestamp,
                CancellationToken.None);
        }

        private sealed class EchoServerHandlerFactory
            : IRawReliableServerHandlerFactory<IRawReliableServerHandler>
        {
            private readonly IMemoryRental _memory;
            private readonly RecordingLogger _logger;

            public EchoServerHandlerFactory(IMemoryRental memory, RecordingLogger logger)
            {
                _memory = memory;
                _logger = logger;
            }

            public IRawReliableServerHandler? TryCreate(IEndPoint remote)
            {
                return new EchoServerHandler(_memory, _logger);
            }
        }

        private sealed class EchoServerHandler : IRawReliableServerHandler
        {
            private readonly PingEchoResponder<IRawReliableEndpoint> _echo;
            private IRawReliableEndpoint? _endpoint;

            public EchoServerHandler(IMemoryRental memory, RecordingLogger logger)
            {
                _echo = new PingEchoResponder<IRawReliableEndpoint>(
                    "RawReliable",
                    memory,
                    logger,
                    endpoint => endpoint.IsConnected);
            }

            public void OnConnected(IRawReliableEndpoint endPoint)
            {
                _endpoint = endPoint;
            }

            public void OnReceived(UnionDataList receivedBuffer)
            {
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

            public Task<Exception?> Exchange => _exchange.Exchange;

            public void PrepareExchange(int sequence)
            {
                _exchange.PrepareExchange(sequence);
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
