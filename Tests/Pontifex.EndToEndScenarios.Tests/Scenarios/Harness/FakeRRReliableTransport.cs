using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.EndToEndScenarios.Scenarios.Ping;
using Pontifex.Endpoints;
using Pontifex.RR;
using Pontifex.RR.Reliable;
using Pontifex.StopReasons;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.EndToEndScenarios.Scenarios.Harness;

/// <summary>
/// Hand-written RRReliable client used by the deterministic Ping tests. It
/// delivers accepted requests to the attached fake server handler and can hold
/// deliveries, responses, completions, or terminal callbacks for gated tests.
/// </summary>
public sealed class FakeRRReliableClient : IRRReliableClientTransport
{
    private readonly object _gate = new();
    private readonly List<FakeRRRequestSession> _sessions = new();
    private readonly List<FakeRRRequestSession> _pendingDeliveries = new();
    private readonly List<HeldFinish> _heldFinishes = new();
    private readonly List<(int Count, TaskCompletionSource<bool> Signal)> _requestWaiters = new();
    private readonly TaskCompletionSource<bool> _started =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _stopCalled =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IEndPoint _serverEndPoint = new StringEndPoint("fake-rr-reliable-server");
    private Action<StopReason>? _onStopped;
    private Action<StopReason>? _heldOnStopped;
    private StopReason? _pendingStopReason;
    private bool _running;
    private bool _terminal;

    public FakeRRReliableServer? Server { get; set; }

    public bool StartResult { get; set; } = true;

    public SendResult RequestResult { get; set; } = SendResult.Ok;

    public bool RequestThrows { get; set; }

    public bool HoldRequestDelivery { get; set; }

    public bool HoldFinish { get; set; }

    public int? HoldFinishFromRequestNumber { get; set; }

    public bool HoldTerminalCallbacks { get; set; }

    public bool DuplicateResponse { get; set; }

    public int DuplicatePayloadSize { get; set; } = 10;

    public int DuplicateSequence { get; set; }

    public bool SuppressServerResponse { get; set; }

    public bool CorruptRequest { get; set; }

    public bool CorruptResponse { get; set; }

    public int CorruptPayloadSize { get; set; } = 10;

    public int CorruptSequence { get; set; } = 999;

    public RRReliableCompletionType? ForcedCompletionType { get; set; }

    public bool ResponseThrows { get; set; }

    public bool FinishThrows { get; set; }

    public TimeSpan RequestTtl { get; set; } = TimeSpan.FromSeconds(3);

    public int MessageMaxByteSize { get; set; } = 1024 * 1024;

    public int StartCalls { get; private set; }

    public int StopCalls { get; private set; }

    public int RequestCalls { get; private set; }

    public bool RequestReturned { get; private set; }

    public bool? ResponseDeliveredBeforeRequestReturned { get; private set; }

    public Task Started => _started.Task;

    public Task FirstRequest => WaitForRequestCountAsync(1);

    public Task StopCalled => _stopCalled.Task;

    public TaskCompletionSource<bool> HeldFinishRegistered { get; } =
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource<bool> ResponseAttemptCompleted { get; } =
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    public Action<int>? RequestDelivered { get; set; }

    public TransportType Type => TransportType.RRReliable;

    public string Name => "fake-rr-reliable-client";

    public bool IsValid { get; private set; } = true;

    public bool IsStarted => _running;

    public ILogger Log { get; set; } = new Logger(Array.Empty<ILogConsumer>());

    public IMemoryRental Memory { get; set; } = MemoryRental.Shared;

    public IEndPoint ServerEndPoint => _serverEndPoint;

    public IReadOnlyList<FakeRRRequestSession> Sessions
    {
        get
        {
            lock (_gate)
            {
                return _sessions.ToArray();
            }
        }
    }

    public bool Start(Action<StopReason> onStopped)
    {
        StartCalls++;
        if (!IsValid || _running || !StartResult)
        {
            return false;
        }

        _running = true;
        _onStopped = onStopped ?? throw new ArgumentNullException(nameof(onStopped));
        _started.TrySetResult(true);
        return true;
    }

    public SendResult Request(UnionDataList request, IRRReliableRequestHandler handler)
    {
        if (request is null)
        {
            return SendResult.InvalidMessage;
        }

        if (handler is null)
        {
            throw new ArgumentNullException(nameof(handler));
        }

        int requestNumber;
        lock (_gate)
        {
            RequestCalls++;
            requestNumber = RequestCalls;
        }

        NotifyRequestCount(requestNumber);

        if (RequestThrows)
        {
            throw new InvalidOperationException("The fake RRReliable client refused to send.");
        }

        if (!IsValid || !_running || _terminal)
        {
            request.Release();
            return SendResult.NotConnected;
        }

        if (RequestResult != SendResult.Ok)
        {
            if (RequestResult != SendResult.InvalidMessage && request.IsAlive)
            {
                request.Release();
            }

            return RequestResult;
        }

        if (CorruptRequest)
        {
            request.Release();
            request = Memory.CollectablePool.Acquire<UnionDataList>();
        }

        FakeRRRequestSession session;
        lock (_gate)
        {
            session = new FakeRRRequestSession(_sessions.Count, handler);
            _sessions.Add(session);
            if (HoldRequestDelivery)
            {
                session.PendingRequest = request;
                _pendingDeliveries.Add(session);
                RequestReturned = true;
                return SendResult.Ok;
            }
        }

        Deliver(session, request);
        RequestReturned = true;
        RequestDelivered?.Invoke(requestNumber);
        return SendResult.Ok;
    }

    public void ReleaseRequestDelivery()
    {
        FakeRRRequestSession[] pending;
        lock (_gate)
        {
            HoldRequestDelivery = false;
            pending = _pendingDeliveries.ToArray();
            _pendingDeliveries.Clear();
        }

        foreach (var session in pending)
        {
            UnionDataList? request = session.TakePendingRequest();
            if (request is not null)
            {
                Deliver(session, request);
            }
        }
    }

    public void ReleaseFinish()
    {
        HeldFinish[] pending;
        lock (_gate)
        {
            pending = _heldFinishes.ToArray();
            _heldFinishes.Clear();
        }

        foreach (var held in pending)
        {
            DeliverFinishNow(held.Session, held.Type);
        }
    }

    public void ReleaseTerminalCallbacks()
    {
        Action<StopReason>? onStopped;
        StopReason? reason;
        lock (_gate)
        {
            HoldTerminalCallbacks = false;
            onStopped = _heldOnStopped;
            reason = _pendingStopReason;
            _heldOnStopped = null;
            _pendingStopReason = null;
        }

        if (onStopped is not null && reason is not null)
        {
            onStopped(reason);
        }
    }

    /// <summary>
    /// Completes the live request bound to <paramref name="handler"/> with
    /// <see cref="RRReliableCompletionType.Canceled"/>. Tests use this from the
    /// scenario's cancellation seam because the fake transport cannot bind a real
    /// <see cref="RRRequestHandler"/>.
    /// </summary>
    public bool Cancel(IRRRequestHandler handler)
    {
        FakeRRRequestSession? session;
        lock (_gate)
        {
            int heldIndex = _heldFinishes.FindLastIndex(
                candidate => ReferenceEquals(candidate.Session.Handler, handler));
            if (heldIndex >= 0)
            {
                session = _heldFinishes[heldIndex].Session;
                _heldFinishes.RemoveAt(heldIndex);
            }
            else
            {
                session = _sessions.LastOrDefault(
                    candidate => ReferenceEquals(candidate.Handler, handler)
                        && !candidate.Finished);
                if (session is not null)
                {
                    session.Finished = true;
                }
            }
        }

        if (session is null)
        {
            return false;
        }

        DeliverFinishNow(session, RRReliableCompletionType.Canceled);
        return true;
    }

    public bool Stop(StopReason? reason = null)
    {
        StopReason stopReason = reason ?? new UserIntention("test", "fake RRReliable client stop");
        HeldFinish[] held;
        FakeRRRequestSession[] unfinished;
        Action<StopReason>? onStopped;
        lock (_gate)
        {
            StopCalls++;
            _stopCalled.TrySetResult(true);
            if (_terminal)
            {
                return true;
            }

            _terminal = true;
            _running = false;
            held = _heldFinishes.ToArray();
            _heldFinishes.Clear();
            unfinished = _sessions.Where(session => !session.Finished).ToArray();
            foreach (var session in unfinished)
            {
                session.Finished = true;
            }

            onStopped = _onStopped;
            _onStopped = null;
            if (HoldTerminalCallbacks)
            {
                _heldOnStopped = onStopped;
                _pendingStopReason = stopReason;
                onStopped = null;
            }
        }

        foreach (var finish in held)
        {
            DeliverFinishNow(finish.Session, finish.Type);
        }

        foreach (var session in unfinished)
        {
            DeliverFinishNow(session, RRReliableCompletionType.Failed);
        }

        onStopped?.Invoke(stopReason);
        return true;
    }

    public Task WaitForRequestCountAsync(int count)
    {
        lock (_gate)
        {
            if (RequestCalls >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _requestWaiters.Add((count, signal));
            return signal.Task;
        }
    }

    public void GetControls(List<IControl> dst, Predicate<IControl>? predicate = null)
    {
    }

    private void NotifyRequestCount(int count)
    {
        List<TaskCompletionSource<bool>> ready = new();
        lock (_gate)
        {
            for (int i = _requestWaiters.Count - 1; i >= 0; i--)
            {
                if (_requestWaiters[i].Count <= count)
                {
                    ready.Add(_requestWaiters[i].Signal);
                    _requestWaiters.RemoveAt(i);
                }
            }
        }

        foreach (var signal in ready)
        {
            signal.TrySetResult(true);
        }
    }

    private void Deliver(FakeRRRequestSession session, UnionDataList request)
    {
        IRRReliableServerHandler? handler;
        lock (_gate)
        {
            handler = Server?.Handler;
        }

        if (handler is null)
        {
            request.Release();
            CompleteSession(session, RRReliableCompletionType.Failed);
            return;
        }

        var response = new FakeRRResponseHandle(
            onResponse: payload =>
            {
                if (SuppressServerResponse)
                {
                    payload.Release();
                    return SendResult.Ok;
                }

                return DeliverResponse(session, payload);
            },
            onFinish: type => DeliverFinish(session, type))
        {
            ResponseThrows = ResponseThrows,
            FinishThrows = FinishThrows,
        };

        try
        {
            handler.OnRequested(_serverEndPoint, request, response);
        }
        catch (Exception exception)
        {
            Log.wtf(exception);
        }

        ResponseAttemptCompleted.TrySetResult(true);
    }

    private SendResult DeliverResponse(FakeRRRequestSession session, UnionDataList response)
    {
        IRRReliableRequestHandler? handler;
        lock (_gate)
        {
            if (_terminal || session.Finished)
            {
                handler = null;
            }
            else
            {
                handler = session.Handler;
            }
        }

        if (handler is not null && ResponseDeliveredBeforeRequestReturned is null)
        {
            ResponseDeliveredBeforeRequestReturned = !RequestReturned;
        }

        if (handler is null)
        {
            if (response.IsAlive)
            {
                response.Release();
            }

            return SendResult.Error;
        }

        if (CorruptResponse)
        {
            if (response.IsAlive)
            {
                response.Release();
            }

            response = PingPayload.Create(Memory, CorruptPayloadSize, CorruptSequence);
        }

        try
        {
            handler.Response(response);
        }
        catch (Exception exception)
        {
            Log.wtf(exception);
        }

        bool duplicate;
        lock (_gate)
        {
            duplicate = DuplicateResponse && !session.DuplicateDelivered;
            if (duplicate)
            {
                session.DuplicateDelivered = true;
            }
        }

        if (duplicate)
        {
            UnionDataList extra = PingPayload.Create(
                Memory,
                DuplicatePayloadSize,
                DuplicateSequence);
            try
            {
                handler.Response(extra);
            }
            catch (Exception exception)
            {
                Log.wtf(exception);
            }
        }

        return SendResult.Ok;
    }

    private SendResult DeliverFinish(FakeRRRequestSession session, RRReliableCompletionType type)
    {
        RRReliableCompletionType effective = ForcedCompletionType ?? type;
        bool hold;
        lock (_gate)
        {
            if (_terminal || session.Finished)
            {
                return SendResult.Error;
            }

            session.Finished = true;
            hold = HoldFinish
                || (HoldFinishFromRequestNumber is int from
                    && session.Index + 1 >= from);
            if (hold)
            {
                _heldFinishes.Add(new HeldFinish(session, effective));
                HeldFinishRegistered.TrySetResult(true);
                return SendResult.Ok;
            }
        }

        DeliverFinishNow(session, effective);
        return SendResult.Ok;
    }

    private void CompleteSession(FakeRRRequestSession session, RRReliableCompletionType type)
    {
        lock (_gate)
        {
            if (session.Finished)
            {
                return;
            }

            session.Finished = true;
        }

        DeliverFinishNow(session, type);
    }

    private void DeliverFinishNow(FakeRRRequestSession session, RRReliableCompletionType type)
    {
        try
        {
            session.Handler.Finish(type);
        }
        catch (Exception exception)
        {
            Log.wtf(exception);
        }
    }

    private sealed record HeldFinish(FakeRRRequestSession Session, RRReliableCompletionType Type);
}

/// <summary>
/// One request accepted by the fake client.
/// </summary>
public sealed class FakeRRRequestSession
{
    private readonly object _gate = new();
    private UnionDataList? _pendingRequest;

    public FakeRRRequestSession(int index, IRRReliableRequestHandler handler)
    {
        Index = index;
        Handler = handler;
    }

    public int Index { get; }

    public IRRReliableRequestHandler Handler { get; }

    public bool Finished { get; set; }

    public bool DuplicateDelivered { get; set; }

    public UnionDataList? PendingRequest
    {
        set
        {
            lock (_gate)
            {
                _pendingRequest = value;
            }
        }
    }

    public UnionDataList? TakePendingRequest()
    {
        lock (_gate)
        {
            UnionDataList? request = _pendingRequest;
            _pendingRequest = null;
            return request;
        }
    }
}

/// <summary>
/// Hand-written RRReliable server used by the deterministic Ping tests.
/// </summary>
public sealed class FakeRRReliableServer : IRRReliableServerTransport
{
    private readonly TaskCompletionSource<bool> _started =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _stopCalled =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Action<StopReason>? _onStopped;
    private Action<StopReason>? _heldOnStopped;
    private StopReason? _pendingStopReason;
    private bool _running;
    private bool _terminal;

    public IRRReliableServerHandler? Handler { get; private set; }

    public bool InitResult { get; set; } = true;

    public bool StartResult { get; set; } = true;

    public bool HoldStopCallback { get; set; }

    public TimeSpan ResponseTtl { get; set; } = TimeSpan.FromSeconds(3);

    public int MessageMaxByteSize { get; set; } = 1024 * 1024;

    public int InitCalls { get; private set; }

    public int StartCalls { get; private set; }

    public int StopCalls { get; private set; }

    public Task Started => _started.Task;

    public Task StopCalled => _stopCalled.Task;

    public TransportType Type => TransportType.RRReliable;

    public string Name => "fake-rr-reliable-server";

    public bool IsValid { get; private set; } = true;

    public bool IsStarted => _running;

    public ILogger Log { get; set; } = new Logger(Array.Empty<ILogConsumer>());

    public IMemoryRental Memory { get; set; } = MemoryRental.Shared;

    public bool Init(IRRReliableServerHandler handler)
    {
        InitCalls++;
        if (Handler is not null || !InitResult)
        {
            return false;
        }

        Handler = handler ?? throw new ArgumentNullException(nameof(handler));
        return true;
    }

    public bool Start(Action<StopReason> onStopped)
    {
        StartCalls++;
        if (!IsValid || _running || !StartResult)
        {
            return false;
        }

        _running = true;
        _onStopped = onStopped ?? throw new ArgumentNullException(nameof(onStopped));
        _started.TrySetResult(true);
        return true;
    }

    public bool Stop(StopReason? reason = null)
    {
        StopReason stopReason = reason ?? new UserIntention("test", "fake RRReliable server stop");
        Action<StopReason>? onStopped;
        lock (this)
        {
            StopCalls++;
            _stopCalled.TrySetResult(true);
            if (_terminal)
            {
                return true;
            }

            _terminal = true;
            _running = false;
            onStopped = _onStopped;
            _onStopped = null;
            if (HoldStopCallback)
            {
                _heldOnStopped = onStopped;
                _pendingStopReason = stopReason;
                onStopped = null;
            }
        }

        onStopped?.Invoke(stopReason);
        return true;
    }

    public void ReleaseStopCallback()
    {
        Action<StopReason>? onStopped;
        StopReason? reason;
        lock (this)
        {
            HoldStopCallback = false;
            onStopped = _heldOnStopped;
            reason = _pendingStopReason;
            _heldOnStopped = null;
            _pendingStopReason = null;
        }

        if (onStopped is not null && reason is not null)
        {
            onStopped(reason);
        }
    }

    public void GetControls(List<IControl> dst, Predicate<IControl>? predicate = null)
    {
    }
}

/// <summary>
/// Recording response handle. A test can gate, throw, or observe every
/// <see cref="Response"/> and <see cref="Finish"/> call.
/// </summary>
public sealed class FakeRRResponseHandle : IRRReliableResponse
{
    private readonly Func<UnionDataList, SendResult>? _onResponse;
    private readonly Func<RRReliableCompletionType, SendResult>? _onFinish;

    public FakeRRResponseHandle(
        long requestId = 0,
        Func<UnionDataList, SendResult>? onResponse = null,
        Func<RRReliableCompletionType, SendResult>? onFinish = null)
    {
        RequestId = requestId;
        _onResponse = onResponse;
        _onFinish = onFinish;
    }

    public long RequestId { get; }

    public SendResult ResponseResult { get; set; } = SendResult.Ok;

    public SendResult FinishResult { get; set; } = SendResult.Ok;

    public SendResult RejectResult { get; set; } = SendResult.Ok;

    public bool ResponseThrows { get; set; }

    public bool FinishThrows { get; set; }

    public bool HoldResponse { get; set; }

    public bool HoldFinish { get; set; }

    public int ResponseCalls { get; private set; }

    public int FinishCalls { get; private set; }

    public TaskCompletionSource<bool> ResponseEntered { get; } =
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource<bool> ResponseRelease { get; } =
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource<bool> FinishEntered { get; } =
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource<bool> FinishRelease { get; } =
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    public SendResult Response(UnionDataList response)
    {
        if (response is null)
        {
            return SendResult.InvalidMessage;
        }

        ResponseCalls++;
        if (HoldResponse)
        {
            ResponseEntered.TrySetResult(true);
            ResponseRelease.Task.GetAwaiter().GetResult();
        }

        if (ResponseThrows)
        {
            throw new InvalidOperationException("The fake response handle refused to send.");
        }

        if (_onResponse is not null)
        {
            return _onResponse(response);
        }

        if (response.IsAlive)
        {
            response.Release();
        }

        return ResponseResult;
    }

    public SendResult Finish()
    {
        FinishCalls++;
        if (HoldFinish)
        {
            FinishEntered.TrySetResult(true);
            FinishRelease.Task.GetAwaiter().GetResult();
        }

        if (FinishThrows)
        {
            throw new InvalidOperationException("The fake response handle refused to finish.");
        }

        if (_onFinish is not null)
        {
            return _onFinish(RRReliableCompletionType.Normal);
        }

        return FinishResult;
    }

    public SendResult Reject() => RejectResult;
}

/// <summary>
/// Materialization shared by the scenario under test. The test owns the single
/// server and every client it builds.
/// </summary>
public sealed class FakeRRReliableTransportMaterialization : ITransportMaterialization
{
    private readonly object _gate = new();
    private readonly List<FakeRRReliableClient> _clients = new();
    private int _disposed;

    public TaskCompletionSource<bool> ClientBuilt { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FakeRRReliableTransportMaterialization(
        RecordingLogger? logger = null,
        IMemoryRental? memory = null)
    {
        Logger = logger ?? new RecordingLogger();
        Memory = memory ?? MemoryRental.Shared;
    }

    public TransportFormulaPair Formulas { get; } = new("fake-server", "fake-client");

    public RecordingLogger Logger { get; }

    public IMemoryRental Memory { get; }

    public FakeRRReliableServer? Server { get; private set; }

    public FakeRRReliableServer? ServerOverride { get; set; }

    public Func<FakeRRReliableClient>? ClientFactory { get; set; }

    public int BuildServerCalls { get; private set; }

    public int BuildClientCalls { get; private set; }

    public IReadOnlyList<FakeRRReliableClient> Clients
    {
        get
        {
            lock (_gate)
            {
                return _clients.ToArray();
            }
        }
    }

    public ITransport BuildServer()
    {
        ThrowIfDisposed();
        BuildServerCalls++;
        var server = ServerOverride ?? new FakeRRReliableServer
        {
            Memory = Memory,
            Log = Logger,
        };
        Server = server;
        return server;
    }

    public ITransport BuildClient()
    {
        ThrowIfDisposed();
        BuildClientCalls++;
        var client = ClientFactory?.Invoke() ?? new FakeRRReliableClient
        {
            Memory = Memory,
            Log = Logger,
        };
        if (Server is not null)
        {
            client.Server = Server;
        }

        lock (_gate)
        {
            _clients.Add(client);
        }

        ClientBuilt.TrySetResult(true);
        return client;
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(FakeRRReliableTransportMaterialization));
        }
    }
}

/// <summary>
/// Exact-counting rental for the buffer-ownership tests. Only UnionDataList
/// acquisitions and collections are tracked; byte arrays are allocated directly
/// by <see cref="PingPayload"/>.
/// </summary>
