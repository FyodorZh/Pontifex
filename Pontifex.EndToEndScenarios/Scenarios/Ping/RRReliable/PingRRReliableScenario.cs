using System;
using System.Threading;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.RR;
using Pontifex.RR.Reliable;
using Pontifex.StopReasons;
using Pontifex.Utils;

namespace Pontifex.EndToEndScenarios.Scenarios.Ping
{
    /// <summary>
    /// RRReliable Ping: one shared request/response echo server and one request/response
    /// client per worker. Every worker performs an exact-size Ping/Pong exchange,
    /// validates the single echoed response, requires a normal completion, and treats
    /// request-terminal and transport-terminal callbacks as part of its lifecycle.
    /// <see cref="PingRRReliableScenario.Delay"/> is an inter-operation delay only;
    /// <see cref="PingRRReliableScenario.Duration"/> controls the run length.
    /// <see cref="MaxRequestsPerSession"/> caps the completed requests of one client
    /// transport before the worker recycles it.
    /// </summary>
    public sealed class PingRRReliableScenario : IScenario
    {
        public PingRRReliableScenario(
            TimeSpan delay,
            int payloadSize,
            int maxRequestsPerSession,
            TimeSpan? duration = null)
        {
            PingParameters.ValidateDelay(delay, nameof(delay));
            PingParameters.ValidatePayloadSize(payloadSize, nameof(payloadSize));
            PingParameters.ValidateDuration(duration, nameof(duration));

            if (maxRequestsPerSession <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxRequestsPerSession),
                    "The completed-request limit must be positive.");
            }

            Delay = delay;
            PayloadSize = payloadSize;
            MaxRequestsPerSession = maxRequestsPerSession;
            Duration = duration;
        }

        public TimeSpan Delay { get; }

        public int PayloadSize { get; }

        public int MaxRequestsPerSession { get; }

        public TimeSpan? Duration { get; }

        public Task<IScenarioServer> StartServerAsync(ITransportMaterialization materialization)
        {
            ITransport built = materialization.BuildServer();
            if (built is not IRRReliableServerTransport server)
            {
                throw new InvalidOperationException(
                    $"The RRReliable Ping server must build {nameof(IRRReliableServerTransport)}.");
            }

            var handler = new EchoServerHandler(materialization.Memory, materialization.Logger);
            if (!server.Init(handler))
            {
                StopPartialServer(server);
                throw new InvalidOperationException("The RRReliable server did not accept its handler.");
            }

            var stopped = new TaskCompletionSource<StopReason>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!server.Start(reason => stopped.TrySetResult(reason)))
            {
                StopPartialServer(server);
                throw new InvalidOperationException("The RRReliable server did not start.");
            }

            return Task.FromResult<IScenarioServer>(new PingServer(server, handler, stopped));
        }

        public async Task RunWorkerAsync(IScenarioServer server, ScenarioWorkerContext context)
        {
            ITransport built = context.Materialization.BuildClient();
            if (built is not IRRReliableClientTransport client)
            {
                throw new InvalidOperationException(
                    $"The RRReliable Ping worker must build {nameof(IRRReliableClientTransport)}.");
            }

            var session = new ClientSession(client);
            StartClient(session);
            try
            {
                await RunClientSessionAsync(session, context).ConfigureAwait(false);
            }
            catch
            {
                await TryStopAndAwaitAsync(session, context).ConfigureAwait(false);
                throw;
            }

            await StopAndAwaitTerminalCallbacksAsync(session, context).ConfigureAwait(false);
        }

        private async Task RunClientSessionAsync(
            ClientSession session,
            ScenarioWorkerContext context)
        {
            await PingWorker.RunAsync(
                    context,
                    Duration,
                    Delay,
                    sequence => ExchangeAsync(session, context, sequence),
                    () => StopAndAwaitTerminalCallbacksAsync(session, context))
                .ConfigureAwait(false);
        }

        private async Task<PingStep> ExchangeAsync(
            ClientSession session,
            ScenarioWorkerContext context,
            int sequence)
        {
            if (session.CompletedInSession >= MaxRequestsPerSession)
            {
                await StopAndAwaitTerminalCallbacksAsync(session, context).ConfigureAwait(false);
                session.Pending = null;
                session.Started = false;
                session.CompletedInSession = 0;
                StartRecycledClient(session, context);
            }

            UnionDataList payload = PingPayload.Create(
                context.Materialization.Memory,
                PayloadSize,
                sequence);
            if (payload.GetDataSize() > session.Client.MessageMaxByteSize)
            {
                payload.Release();
                throw new InvalidOperationException(
                    $"The {PayloadSize}-byte Ping exceeds the transport limit " +
                    $"{session.Client.MessageMaxByteSize}.");
            }

            var handler = new PingRequestHandler(PayloadSize, sequence);
            session.Pending = handler;
            SendResult result;
            try
            {
                result = session.Client.Request(payload, handler);
            }
            catch
            {
                // A throwing call does not consume the payload and creates no
                // request-terminal callback.
                session.Pending = null;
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
                // A rejected call creates no request-terminal callback.
                session.Pending = null;
                throw new InvalidOperationException(
                    $"The RRReliable Ping request returned {result}.");
            }

            RequestWait wait = await WaitForRequestAsync(
                    handler,
                    session.Stopped.Task,
                    context)
                .ConfigureAwait(false);
            if (wait == RequestWait.Canceled)
            {
                return PingStep.Canceled;
            }

            if (wait == RequestWait.Stopped)
            {
                throw new InvalidOperationException(
                    "The RRReliable client stopped before delivering the Pong.");
            }

            RequestOutcome outcome = await handler.Completion.ConfigureAwait(false);
            if (outcome.Failure is not null)
            {
                throw new InvalidOperationException(
                    "The RRReliable Pong failed validation.",
                    outcome.Failure);
            }

            switch (outcome.CompletionType)
            {
                case RRReliableCompletionType.Normal:
                    if (outcome.ResponseCount != 1)
                    {
                        throw new InvalidOperationException(
                            "The RRReliable request completed normally without exactly " +
                            $"one response ({outcome.ResponseCount}).");
                    }

                    break;

                case RRReliableCompletionType.Canceled:
                    throw new InvalidOperationException(
                        "The RRReliable request was canceled.");

                case RRReliableCompletionType.Rejected:
                    throw new InvalidOperationException(
                        "The RRReliable request was rejected.");

                case RRReliableCompletionType.Failed:
                    throw new InvalidOperationException(
                        "The RRReliable request failed.");

                default:
                    throw new InvalidOperationException(
                        $"Unknown RRReliable completion type {outcome.CompletionType}.");
            }

            session.Pending = null;
            session.CompletedInSession++;
            return PingStep.Validated;
        }

        private void StartClient(ClientSession session)
        {
            var stopped = new TaskCompletionSource<StopReason>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Stopped = stopped;
            if (!session.Client.Start(reason => stopped.TrySetResult(reason)))
            {
                StopPartialClient(session.Client);
                throw new InvalidOperationException("The RRReliable client did not start.");
            }
        }

        private void StartRecycledClient(ClientSession session, ScenarioWorkerContext context)
        {
            ITransport recycled = context.Materialization.BuildClient();
            if (recycled is not IRRReliableClientTransport nextClient)
            {
                recycled.Stop(new UserIntention("end-to-end", "partial startup cleanup"));
                throw new InvalidOperationException(
                    "The RRReliable Ping worker must build " +
                    $"{nameof(IRRReliableClientTransport)}.");
            }

            session.Client = nextClient;
            StartClient(session);
        }

        private static async Task<RequestWait> WaitForRequestAsync(
            PingRequestHandler handler,
            Task stopped,
            ScenarioWorkerContext context)
        {
            if (context.CancellationToken.IsCancellationRequested)
            {
                return RequestWait.Canceled;
            }

            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration =
                context.CancellationToken.Register(() => canceled.TrySetResult(true));

            Task completed = await Task.WhenAny(
                handler.Completion,
                stopped,
                canceled.Task).ConfigureAwait(false);

            if (ReferenceEquals(completed, handler.Completion))
            {
                return RequestWait.Completed;
            }

            if (ReferenceEquals(completed, stopped))
            {
                return RequestWait.Stopped;
            }

            return RequestWait.Canceled;
        }

        private async Task StopAndAwaitTerminalCallbacksAsync(
            ClientSession session,
            ScenarioWorkerContext context)
        {
            session.Client.Stop(new UserIntention("end-to-end", "rr-reliable ping complete"));
            await AwaitTerminalCallbacksAsync(
                    session.Stopped,
                    session.Pending,
                    context.Clock,
                    ScenarioCleanup.Deadline(context.Clock))
                .ConfigureAwait(false);
        }

        private async Task TryStopAndAwaitAsync(
            ClientSession session,
            ScenarioWorkerContext context)
        {
            try
            {
                await StopAndAwaitTerminalCallbacksAsync(session, context).ConfigureAwait(false);
            }
            catch
            {
                // Bounded abandonment preserves the original failure.
            }
        }

        private static void StopPartialServer(IRRReliableServerTransport server)
        {
            server.Stop(new UserIntention("end-to-end", "partial startup cleanup"));
        }

        private static void StopPartialClient(IRRReliableClientTransport client)
        {
            client.Stop(new UserIntention("end-to-end", "partial startup cleanup"));
        }

        private static Task AwaitTerminalCallbacksAsync(
            TaskCompletionSource<StopReason> stopped,
            PingRequestHandler? pending,
            TimeProvider clock,
            long deadlineTimestamp)
        {
            Task completion = pending is null
                ? stopped.Task
                : Task.WhenAll(stopped.Task, pending.Completion);
            return clock.WaitBoundedAsync(completion,
                deadlineTimestamp,
                CancellationToken.None);
        }

        private sealed class ClientSession
        {
            public ClientSession(IRRReliableClientTransport client)
            {
                Client = client;
            }

            public IRRReliableClientTransport Client { get; set; }

            public TaskCompletionSource<StopReason> Stopped { get; set; } =
                new TaskCompletionSource<StopReason>(TaskCreationOptions.RunContinuationsAsynchronously);

            public PingRequestHandler? Pending { get; set; }

            public int CompletedInSession { get; set; }

            public bool Started { get; set; }
        }

        private enum RequestWait
        {
            Completed,
            Stopped,
            Canceled,
        }

        private sealed class RequestOutcome
        {
            public RequestOutcome(
                RRReliableCompletionType completionType,
                int responseCount,
                Exception? failure)
            {
                CompletionType = completionType;
                ResponseCount = responseCount;
                Failure = failure;
            }

            public RRReliableCompletionType CompletionType { get; }

            public int ResponseCount { get; }

            public Exception? Failure { get; }
        }

        private sealed class PingRequestHandler : RRRequestHandler, IRRReliableRequestHandler
        {
            private readonly object _gate = new();
            private readonly int _payloadSize;
            private readonly int _sequence;
            private readonly TaskCompletionSource<RequestOutcome> _completion =
                new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _responseCount;
            private int _finishCount;

            public PingRequestHandler(int payloadSize, int sequence)
            {
                _payloadSize = payloadSize;
                _sequence = sequence;
            }

            public Task<RequestOutcome> Completion => _completion.Task;

            public void Response(UnionDataList response)
            {
                Exception? failure = null;
                int responseCount;
                try
                {
                    lock (_gate)
                    {
                        _responseCount++;
                        responseCount = _responseCount;
                        if (responseCount > 1)
                        {
                            failure = new InvalidOperationException(
                                "The RRReliable request delivered more than one response.");
                        }
                        else
                        {
                            try
                            {
                                PingPayload.Validate(response, _payloadSize, _sequence);
                            }
                            catch (Exception exception)
                            {
                                failure = exception;
                            }
                        }
                    }
                }
                finally
                {
                    if (response.IsAlive)
                    {
                        response.Release();
                    }
                }

                if (failure is not null)
                {
                    _completion.TrySetResult(new RequestOutcome(
                        RRReliableCompletionType.Failed,
                        responseCount,
                        failure));
                }
            }

            public void Finish(RRReliableCompletionType type)
            {
                lock (_gate)
                {
                    if (_finishCount++ != 0)
                    {
                        return;
                    }

                    _completion.TrySetResult(new RequestOutcome(type, _responseCount, null));
                }
            }
        }

        private sealed class PingServer : IScenarioServer
        {
            private readonly IRRReliableServerTransport _server;
            private readonly EchoServerHandler _handler;
            private readonly TaskCompletionSource<StopReason> _stopped;
            private int _disposed;

            public PingServer(
                IRRReliableServerTransport server,
                EchoServerHandler handler,
                TaskCompletionSource<StopReason> stopped)
            {
                _server = server;
                _handler = handler;
                _stopped = stopped;
            }

            public async Task DrainActiveCallbacksAsync(
                TimeProvider clock,
                TimeSpan timeout,
                CancellationToken cancellationToken = default)
            {
                long deadline = clock.AddDuration(
                    clock.GetTimestamp(),
                    timeout);
                CallbackLease[] snapshot = _handler.Callbacks.Snapshot();
                await _handler.Callbacks.WaitForSnapshotAsync(snapshot, clock, deadline, cancellationToken)
                    .ConfigureAwait(false);
            }

            public async Task DisposeAsync(
                TimeProvider clock,
                long deadlineTimestamp)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                long entry = clock.GetTimestamp();
                TimeSpan budget = clock.Elapsed(entry, deadlineTimestamp);
                long localDeadline = clock.AddDuration(entry, budget);
                CallbackLease[] snapshot = _handler.Callbacks.StopAdmissionAndSnapshot();

                _server.Stop(new UserIntention(
                    "end-to-end",
                    "rr-reliable ping server stopped"));

                await clock.WaitBoundedAsync(_stopped.Task,
                    localDeadline).ConfigureAwait(false);
                await _handler.Callbacks.WaitForSnapshotAsync(
                    snapshot,
                    clock,
                    localDeadline,
                    CancellationToken.None).ConfigureAwait(false);
            }
        }

        private sealed class EchoServerHandler : IRRReliableServerHandler
        {
            private readonly IMemoryRental _memory;
            private readonly RecordingLogger _logger;

            public EchoServerHandler(IMemoryRental memory, RecordingLogger logger)
            {
                _memory = memory;
                _logger = logger;
                Callbacks = new CallbackTracker();
            }

            public CallbackTracker Callbacks { get; }

            public void OnRequested(
                IEndPoint client,
                UnionDataList request,
                IRRReliableResponse response)
            {
                CallbackLease? lease = Callbacks.TryEnter();
                if (lease is null)
                {
                    // Disposal stopped admission. The accepted-but-not-entered
                    // callback is self-contained and is not awaited.
                    if (request.IsAlive)
                    {
                        request.Release();
                    }

                    return;
                }

                try
                {
                    PingPayload.CloneForEcho(request, _memory, out UnionDataList clone);
                    SendResult result;
                    try
                    {
                        result = response.Response(clone);
                    }
                    catch
                    {
                        // A throwing call keeps ownership with the caller. The echo
                        // abandons silently because a teardown race is permitted.
                        if (clone.IsAlive)
                        {
                            clone.Release();
                        }

                        return;
                    }

                    if (result == SendResult.InvalidMessage && clone.IsAlive)
                    {
                        // InvalidMessage keeps ownership with the caller.
                        clone.Release();
                    }

                    if (result != SendResult.Ok)
                    {
                        // Contract-permitted abandonment after a client stop is normal.
                        _logger.Inner.w("RRReliable echo send returned {0}.", result);
                        return;
                    }

                    SendResult finish = response.Finish();
                    if (finish != SendResult.Ok)
                    {
                        _logger.Inner.w("RRReliable echo finish returned {0}.", finish);
                    }
                }
                finally
                {
                    if (request.IsAlive)
                    {
                        request.Release();
                    }

                    Callbacks.Exit(lease);
                }
            }
        }
    }
}
