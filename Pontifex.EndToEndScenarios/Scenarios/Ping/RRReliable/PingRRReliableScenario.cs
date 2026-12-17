using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Actuarius.Memory;
using Pontifex.RR;
using Pontifex.RR.Reliable;
using Pontifex.StopReasons;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.EndToEndScenarios.Scenarios.Ping
{
    /// <summary>
    /// RRReliable Ping: one shared request/response echo server and one
    /// request/response client per worker. Every worker performs an exact-size
    /// Ping/Pong exchange, validates the single echoed response, requires a normal
    /// completion, and treats request-terminal and transport-terminal callbacks as
    /// part of its lifecycle.
    /// <see cref="PingRRReliableScenario.Duration"/> controls the run length.
    /// </summary>
    public sealed class PingRRReliableScenario : IScenario
    {
        public PingRRReliableScenario(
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
        /// Maximum wait for each Ping exchange.
        /// </summary>
        public TimeSpan Timeout { get; }

        public TransportType TransportType => TransportType.RRReliable;

        public Task InitializeServerAsync(
            ITransport server,
            IMemoryRental memory,
            ILogger logger)
        {
            if (server is not IRRReliableServerTransport rrServer)
            {
                throw new InvalidOperationException(
                    $"The RRReliable Ping server must build {nameof(IRRReliableServerTransport)}.");
            }

            var handler = new EchoServerHandler(logger, PayloadSize);
            if (!rrServer.Init(handler))
            {
                throw new InvalidOperationException("The RRReliable server did not accept its handler.");
            }

            return Task.CompletedTask;
        }

        public StopReason CreateServerStopReason()
        {
            return new UserIntention("end-to-end", "rr-reliable ping server stopped");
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
            if (built is not IRRReliableClientTransport client)
            {
                throw new InvalidOperationException(
                    $"The RRReliable Ping worker must build {nameof(IRRReliableClientTransport)}.");
            }

            var session = new ClientSession(client, PayloadSize);
            StartClient(session);
            try
            {
                await PingWorker.RunAsync(
                        clock,
                        cancellationToken,
                        Duration,
                        MaxPingsInProgress,
                        (sequence, exchangeToken) => ExchangeAsync(
                            session,
                            memory,
                            clock,
                            exchangeToken,
                            sequence))
                    .ConfigureAwait(false);
                session.ThrowIfFailed();
                if (!cancellationToken.IsCancellationRequested
                    && session.Stopped.Task.IsCompleted)
                {
                    throw new InvalidOperationException(
                        "The RRReliable client stopped unexpectedly.");
                }
            }
            catch
            {
                await TryStopAndAwaitAsync(session, clock, Timeout).ConfigureAwait(false);
                throw;
            }

            await StopAndAwaitTerminalCallbacksAsync(session, clock, Timeout)
                .ConfigureAwait(false);
            if (!cancellationToken.IsCancellationRequested)
            {
                session.ThrowIfFailed();
            }
        }

        private Task<PingStep> ExchangeAsync(
            ClientSession session,
            IMemoryRental memory,
            IScenarioClock clock,
            CancellationToken cancellationToken,
            int sequence)
        {
            try
            {
                session.ThrowIfFailed();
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

            if (payload.GetDataSize() > session.Client.MessageMaxByteSize)
            {
                payload.Release();
                return PingWorker.FaultedStepTask(new InvalidOperationException(
                    $"The {PayloadSize}-byte Ping exceeds the transport limit " +
                    $"{session.Client.MessageMaxByteSize}."));
            }

            PingRequestHandler handler = session.RentHandler(sequence);
            SendResult result;
            try
            {
                result = session.Client.Request(payload, handler);
            }
            catch (Exception exception)
            {
                // A throwing call does not consume the payload and creates no
                // request-terminal callback.
                session.RemovePending(handler);
                if (payload.IsAlive)
                {
                    payload.Release();
                }

                return PingWorker.FaultedStepTask(exception);
            }

            if (result == SendResult.InvalidMessage && payload.IsAlive)
            {
                // InvalidMessage keeps ownership with the caller.
                payload.Release();
            }

            if (result != SendResult.Ok)
            {
                // A rejected call creates no request-terminal callback.
                session.RemovePending(handler);
                return PingWorker.FaultedStepTask(new InvalidOperationException(
                    $"The RRReliable Ping request returned {result}."));
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return PingWorker.CanceledStepTask;
            }

            if (handler.Completion.IsCompleted)
            {
                RequestOutcome outcome = handler.Completion.Result;
                session.RemovePending(handler);
                if (outcome.Failure is not null)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return PingWorker.CanceledStepTask;
                    }

                    return PingWorker.FaultedStepTask(new InvalidOperationException(
                        "The RRReliable Pong failed validation.",
                        outcome.Failure));
                }

                Exception? outcomeFailure = GetOutcomeFailure(outcome);
                if (outcomeFailure is not null)
                {
                    return PingWorker.FaultedStepTask(outcomeFailure);
                }

                return PingWorker.ValidatedStepTask;
            }

            return ExchangeCoreAsync(session, handler, clock, cancellationToken, sequence);
        }

        private async Task<PingStep> ExchangeCoreAsync(
            ClientSession session,
            PingRequestHandler handler,
            IScenarioClock clock,
            CancellationToken cancellationToken,
            int sequence)
        {
            PingSignal wait = await PingWorker.WaitForSignalAsync(
                    clock,
                    Timeout,
                    handler.Completion,
                    session.Stopped.Task,
                    cancellationToken)
                .ConfigureAwait(false);
            if (wait == PingSignal.Canceled)
            {
                return PingStep.Canceled;
            }

            if (wait == PingSignal.Timeout)
            {
                throw new InvalidOperationException(
                    $"The RRReliable Pong was not received within {Timeout}.");
            }

            if (wait == PingSignal.Stopped)
            {
                throw new InvalidOperationException(
                    "The RRReliable client stopped before delivering the Pong.");
            }

            RequestOutcome outcome = handler.Completion.Result;
            session.RemovePending(handler);
            if (outcome.Failure is not null)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return PingStep.Canceled;
                }

                throw new InvalidOperationException(
                    "The RRReliable Pong failed validation.",
                    outcome.Failure);
            }

            Exception? outcomeFailure = GetOutcomeFailure(outcome);
            if (outcomeFailure is not null)
            {
                throw outcomeFailure;
            }

            return PingStep.Validated;
        }

        private static Exception? GetOutcomeFailure(RequestOutcome outcome)
        {
            switch (outcome.CompletionType)
            {
                case RRReliableCompletionType.Normal:
                    if (outcome.ResponseCount != 1)
                    {
                        return new InvalidOperationException(
                            "The RRReliable request completed normally without exactly " +
                            $"one response ({outcome.ResponseCount}).");
                    }

                    return null;

                case RRReliableCompletionType.Canceled:
                    return new InvalidOperationException(
                        "The RRReliable request was canceled.");

                case RRReliableCompletionType.Rejected:
                    return new InvalidOperationException(
                        "The RRReliable request was rejected.");

                case RRReliableCompletionType.Failed:
                    return new InvalidOperationException(
                        "The RRReliable request failed.");

                default:
                    return new InvalidOperationException(
                        $"Unknown RRReliable completion type {outcome.CompletionType}.");
            }
        }

        private static void StartClient(ClientSession session)
        {
            var stopped = new TaskCompletionSource<StopReason>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Stopped = stopped;
            if (!session.Client.Start(reason => stopped.TrySetResult(reason)))
            {
                StopPartialClient(session.Client);
                throw new InvalidOperationException("The RRReliable client did not start.");
            }
        }

        private static async Task StopAndAwaitTerminalCallbacksAsync(
            ClientSession session,
            IScenarioClock clock,
            TimeSpan timeout)
        {
            session.Client.Stop(new UserIntention("end-to-end", "rr-reliable ping complete"));
            Task[] pending = session.PendingCompletions();
            var tasks = new List<Task>(pending.Length + 1)
            {
                session.Stopped.Task,
            };
            tasks.AddRange(pending);
            Task terminal = Task.WhenAll(tasks);
            if (!await PingWorker.WaitForCompletionAsync(clock, timeout, terminal)
                    .ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    $"The RRReliable client did not complete terminal callbacks within {timeout}.");
            }
        }

        private static async Task TryStopAndAwaitAsync(
            ClientSession session,
            IScenarioClock clock,
            TimeSpan timeout)
        {
            try
            {
                await StopAndAwaitTerminalCallbacksAsync(session, clock, timeout)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup preserves the original failure.
            }
        }

        private static void StopPartialClient(IRRReliableClientTransport client)
        {
            client.Stop(new UserIntention("end-to-end", "partial startup cleanup"));
        }

        private sealed class ClientSession
        {
            private readonly object _gate = new();
            private readonly List<PingRequestHandler> _pending = new();
            private readonly int _payloadSize;
            private Exception? _failure;

            public ClientSession(IRRReliableClientTransport client, int payloadSize)
            {
                Client = client;
                _payloadSize = payloadSize;
            }

            public IRRReliableClientTransport Client { get; }

            public TaskCompletionSource<StopReason> Stopped { get; set; } =
                new TaskCompletionSource<StopReason>(TaskCreationOptions.RunContinuationsAsynchronously);

            public void RecordFailure(Exception failure)
            {
                lock (_gate)
                {
                    if (_failure is null)
                    {
                        _failure = failure;
                    }
                }
            }

            public void ThrowIfFailed()
            {
                Exception? failure;
                lock (_gate)
                {
                    failure = _failure;
                }

                if (failure is not null)
                {
                    throw new InvalidOperationException(
                        "The RRReliable Pong protocol was violated.",
                        failure);
                }
            }

            public PingRequestHandler RentHandler(int sequence)
            {
                lock (_gate)
                {
                    var handler = new PingRequestHandler(this, _payloadSize, sequence);
                    _pending.Add(handler);
                    return handler;
                }
            }

            public void RemovePending(PingRequestHandler handler)
            {
                lock (_gate)
                {
                    _pending.Remove(handler);
                }
            }

            public Task[] PendingCompletions()
            {
                lock (_gate)
                {
                    var tasks = new Task[_pending.Count];
                    for (int i = 0; i < _pending.Count; i++)
                    {
                        tasks[i] = _pending[i].Completion.GetValueTask().AsTask();
                    }

                    return tasks;
                }
            }
        }

        private readonly struct RequestOutcome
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

        private sealed class PingRequestHandler
            : RRRequestHandler, IRRReliableRequestHandler,
              IReusableCompletionSource<RequestOutcome>, IValueTaskSource<RequestOutcome>
        {
            private readonly object _gate = new();
            private readonly ClientSession _session;
            private readonly int _payloadSize;
            private ManualResetValueTaskSourceCore<RequestOutcome> _completion;
            private volatile bool _completed;
            private int _sequence;
            private int _responseCount;
            private int _finishCount;

            public PingRequestHandler(
                ClientSession session,
                int payloadSize,
                int sequence)
            {
                _session = session;
                _payloadSize = payloadSize;
                _sequence = sequence;
                _completion = default;
                _completion.RunContinuationsAsynchronously = true;
            }

            public IReusableCompletionSource<RequestOutcome> Completion => this;

            public bool IsCompleted => _completed;

            public RequestOutcome Result { get; private set; }

            public ValueTask<RequestOutcome> GetValueTask()
            {
                return new ValueTask<RequestOutcome>(this, _completion.Version);
            }

            public RequestOutcome GetResult(short token)
            {
                return _completion.GetResult(token);
            }

            public ValueTaskSourceStatus GetStatus(short token)
            {
                return _completion.GetStatus(token);
            }

            public void OnCompleted(
                Action<object?> continuation,
                object? state,
                short token,
                ValueTaskSourceOnCompletedFlags flags)
            {
                _completion.OnCompleted(continuation, state, token, flags);
            }

            private void SetOutcome(RequestOutcome outcome)
            {
                if (_completed)
                {
                    throw new InvalidOperationException(
                        "The RRReliable request completion was already delivered.");
                }

                Result = outcome;
                _completion.SetResult(outcome);
                _completed = true;
            }

            public void Response(UnionDataList response)
            {
                Exception? failure = null;
                try
                {
                    lock (_gate)
                    {
                        _responseCount++;
                        int responseCount = _responseCount;
                        bool afterFinish = _finishCount > 0;
                        if (afterFinish)
                        {
                            failure = new InvalidOperationException(
                                "The RRReliable request delivered a response after Finish.");
                        }
                        else if (responseCount > 1)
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

                        if (failure is not null && !afterFinish && !_completed)
                        {
                            SetOutcome(new RequestOutcome(
                                RRReliableCompletionType.Failed,
                                responseCount,
                                failure));
                        }
                    }
                }
                finally
                {
                    if (response is not null && response.IsAlive)
                    {
                        response.Release();
                    }
                }

                if (failure is not null)
                {
                    _session.RecordFailure(failure);
                }
            }

            public void Finish(RRReliableCompletionType type)
            {
                Exception? duplicate = null;
                lock (_gate)
                {
                    if (_finishCount++ != 0)
                    {
                        duplicate = new InvalidOperationException(
                            "The RRReliable request delivered more than one Finish.");
                    }
                    else if (!_completed)
                    {
                        SetOutcome(new RequestOutcome(type, _responseCount, null));
                    }
                }

                if (duplicate is not null)
                {
                    _session.RecordFailure(duplicate);
                }
            }
        }

        private sealed class EchoServerHandler : IRRReliableServerHandler
        {
            private readonly ILogger _logger;
            private readonly int _payloadSize;

            public EchoServerHandler(ILogger logger, int payloadSize)
            {
                _logger = logger;
                _payloadSize = payloadSize;
            }

            public void OnRequested(
                IEndPoint client,
                UnionDataList request,
                IRRReliableResponse response)
            {
                bool requestTransferred = false;
                try
                {
                    try
                    {
                        PingPayload.ValidateContent(request, _payloadSize);
                    }
                    catch (Exception exception)
                    {
                        _logger.e(
                            "RRReliable server received an invalid Ping payload: {0}",
                            exception.Message);
                        try
                        {
                            SendResult reject = response.Reject();
                            if (reject != SendResult.Ok)
                            {
                                _logger.w("RRReliable echo reject returned {0}.", reject);
                            }
                        }
                        catch
                        {
                            // Contract-permitted abandonment during teardown.
                        }

                        return;
                    }

                    SendResult result;
                    try
                    {
                        result = response.Response(request);
                        requestTransferred = result != SendResult.InvalidMessage;
                    }
                    catch
                    {
                        // A throwing call keeps ownership with the caller. The echo
                        // abandons silently because a teardown race is permitted.
                        return;
                    }

                    if (result != SendResult.Ok)
                    {
                        // Contract-permitted abandonment after a client stop is normal.
                        _logger.w("RRReliable echo send returned {0}.", result);
                        return;
                    }

                    SendResult finish = response.Finish();
                    if (finish != SendResult.Ok)
                    {
                        _logger.w("RRReliable echo finish returned {0}.", finish);
                    }
                }
                finally
                {
                    if (!requestTransferred && request is not null && request.IsAlive)
                    {
                        request.Release();
                    }
                }
            }
        }
    }
}
