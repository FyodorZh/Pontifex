using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.EndToEndScenarios.Scenarios.Ping;
using Pontifex.Endpoints;
using Pontifex.Raw.Reliable;
using Pontifex.StopReasons;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.EndToEndScenarios.Scenarios.Harness;

/// <summary>
/// Hand-written reliable in-memory transport pair used by the deterministic
/// RawReliable Ping tests. Delivery is explicit: the test connects the client to
/// a fresh server session, and every send transfers ownership to the peer.
/// </summary>
public sealed class FakeRawReliableClient : IRawReliableClient
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource<bool> _stopCalled =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Action<StopReason>? _onStopped;
    private bool _started;
    private bool _terminal;
    private StopReason? _pendingStopReason;

    public IRawReliableClientHandler? Handler { get; private set; }

    public FakeRawReliableEndpoint? Endpoint { get; private set; }

    public bool InitResult { get; set; } = true;

    public bool StartResult { get; set; } = true;

    public int MessageMaxByteSize { get; set; } = 1024 * 1024;

    public bool HoldTerminalCallbacks { get; set; }

    public Action<FakeRawReliableEndpoint>? ConfigureEndpoint { get; set; }

    public int InitCalls { get; private set; }

    public int StartCalls { get; private set; }

    public int StopCalls { get; private set; }

    public TaskCompletionSource<bool> Started { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task StopCalled => _stopCalled.Task;

    public TransportType Type => TransportType.RawReliable;

    public string Name => "fake-raw-reliable-client";

    public bool IsValid { get; private set; } = true;

    public bool IsStarted => _started;

    public ILogger Log { get; } = new Logger([]);

    public IMemoryRental Memory { get; set; } = MemoryRental.Shared;

    public bool Init(IRawReliableClientHandler handler)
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
        if (!IsValid || _started || !StartResult)
        {
            return false;
        }

        _started = true;
        _onStopped = onStopped ?? throw new ArgumentNullException(nameof(onStopped));
        Started.TrySetResult(true);
        return true;
    }

    public FakeRawReliableEndpoint Connect(FakeRawReliableServerSession session)
    {
        if (!_started || Handler is null)
        {
            throw new InvalidOperationException("The fake client is not started.");
        }

        if (session is null)
        {
            throw new ArgumentNullException(nameof(session));
        }

        var endpoint = new FakeRawReliableEndpoint(
            new StringEndPoint("remote-client"),
            MessageMaxByteSize,
            reason => Stop(reason));
        endpoint.Deliver = session.Receive;
        if (session.Endpoint.Deliver is null)
        {
            session.Endpoint.Deliver = Handler.OnReceived;
        }

        Endpoint = endpoint;
        ConfigureEndpoint?.Invoke(endpoint);
        Handler.OnConnected(endpoint);
        return endpoint;
    }

    public void DeliverToClient(UnionDataList payload)
    {
        Handler!.OnReceived(payload);
    }

    public bool DisconnectFromRemote(StopReason reason)
    {
        return Stop(reason);
    }

    public bool Stop(StopReason? reason = null)
    {
        StopReason stopReason = reason ?? new UserIntention("test", "fake client stop");
        lock (_gate)
        {
            StopCalls++;
            _stopCalled.TrySetResult(true);
            if (_terminal)
            {
                return true;
            }

            _terminal = true;
            bool wasStarted = _started;
            _started = false;
            if (Endpoint is not null)
            {
                Endpoint.Connected = false;
            }

            if (!wasStarted)
            {
                return true;
            }

            if (HoldTerminalCallbacks)
            {
                _pendingStopReason = stopReason;
                return true;
            }
        }

        CompleteStop(stopReason);
        return true;
    }

    public void ReleaseTerminalCallbacks()
    {
        StopReason? pending;
        lock (_gate)
        {
            pending = _pendingStopReason;
            _pendingStopReason = null;
            HoldTerminalCallbacks = false;
            if (pending is null)
            {
                return;
            }
        }

        CompleteStop(pending);
    }

    public void GetControls(List<IControl> dst, Predicate<IControl>? predicate = null)
    {
    }

    private void CompleteStop(StopReason reason)
    {
        Action<StopReason>? onStopped;
        lock (_gate)
        {
            Handler?.OnStopped(reason);
            onStopped = _onStopped;
            _onStopped = null;
        }

        onStopped?.Invoke(reason);
    }
}

public sealed class FakeRawReliableServer : IRawReliableServer
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource<bool> _stopCalled =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Action<StopReason>? _onStopped;
    private bool _started;
    private bool _terminal;
    private bool _holdSessionStops;

    public IRawReliableServerHandlerFactory<IRawReliableServerHandler>? Factory { get; private set; }

    public List<FakeRawReliableServerSession> Sessions { get; } = new();

    public bool InitResult { get; set; } = true;

    public bool StartResult { get; set; } = true;

    public bool HoldSessionStops
    {
        get => _holdSessionStops;
        set => _holdSessionStops = value;
    }

    public int MessageMaxByteSize { get; set; } = 1024 * 1024;

    public int InitCalls { get; private set; }

    public int StartCalls { get; private set; }

    public int StopCalls { get; private set; }

    public TaskCompletionSource<bool> Started { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task StopCalled => _stopCalled.Task;

    public TransportType Type => TransportType.RawReliable;

    public string Name => "fake-raw-reliable-server";

    public bool IsValid { get; private set; } = true;

    public bool IsStarted => _started;

    public ILogger Log { get; } = new Logger([]);

    public IMemoryRental Memory { get; set; } = MemoryRental.Shared;

    public bool Init(IRawReliableServerHandlerFactory<IRawReliableServerHandler> factory)
    {
        InitCalls++;
        if (Factory is not null || !InitResult)
        {
            return false;
        }

        Factory = factory ?? throw new ArgumentNullException(nameof(factory));
        return true;
    }

    public bool Start(Action<StopReason> onStopped)
    {
        StartCalls++;
        if (!IsValid || _started || !StartResult)
        {
            return false;
        }

        _started = true;
        _onStopped = onStopped ?? throw new ArgumentNullException(nameof(onStopped));
        Started.TrySetResult(true);
        return true;
    }

    public FakeRawReliableServerSession ConnectSession()
    {
        if (!_started || Factory is null)
        {
            throw new InvalidOperationException("The fake server is not started.");
        }

        IRawReliableServerHandler? handler = Factory.TryCreate(new StringEndPoint("remote-server"));
        if (handler is null)
        {
            throw new InvalidOperationException("The fake server factory declined the session.");
        }

        var session = new FakeRawReliableServerSession(handler, MessageMaxByteSize);
        lock (_gate)
        {
            Sessions.Add(session);
        }

        handler.OnConnected(session.Endpoint);
        return session;
    }

    public bool Stop(StopReason? reason = null)
    {
        StopReason stopReason = reason ?? new UserIntention("test", "fake server stop");
        List<FakeRawReliableServerSession> sessions;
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
            _started = false;
            sessions = new List<FakeRawReliableServerSession>(Sessions);
            onStopped = _onStopped;
            _onStopped = null;
        }

        if (!_holdSessionStops)
        {
            foreach (var session in sessions)
            {
                session.Stop(stopReason);
            }
        }

        onStopped?.Invoke(stopReason);
        return true;
    }

    public void CompleteSessionStops()
    {
        List<FakeRawReliableServerSession> sessions;
        lock (_gate)
        {
            _holdSessionStops = false;
            sessions = new List<FakeRawReliableServerSession>(Sessions);
        }

        foreach (var session in sessions)
        {
            session.Stop(new UserIntention("test", "session stop released"));
        }
    }

    public void GetControls(List<IControl> dst, Predicate<IControl>? predicate = null)
    {
    }
}

public sealed class FakeRawReliableServerSession
{
    private readonly TaskCompletionSource<bool> _received =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _terminal;

    public FakeRawReliableServerSession(IRawReliableServerHandler handler, int messageMaxByteSize)
    {
        Handler = handler;
        Endpoint = new FakeRawReliableEndpoint(
            new StringEndPoint("remote-server-session"),
            messageMaxByteSize,
            _ => Stop(new UserIntention("test", "session disconnect")));
    }

    public IRawReliableServerHandler Handler { get; }

    public FakeRawReliableEndpoint Endpoint { get; }

    public Task Received => _received.Task;

    public void Receive(UnionDataList payload)
    {
        Handler.OnReceived(payload);
        _received.TrySetResult(true);
    }

    public void Stop(StopReason reason)
    {
        if (Interlocked.Exchange(ref _terminal, 1) != 0)
        {
            return;
        }

        Endpoint.Connected = false;
        Handler.OnDisconnected(reason);
        Handler.OnStopped(reason);
    }
}

public sealed class FakeRawReliableEndpoint : IRawReliableEndpoint
{
    private readonly object _gate = new();
    private readonly Action<StopReason> _onDisconnectRequested;
    private readonly List<(int Count, TaskCompletionSource<bool> Signal)> _sendWaiters = new();
    private int _sendCount;

    public FakeRawReliableEndpoint(
        IEndPoint remoteEndPoint,
        int messageMaxByteSize,
        Action<StopReason> onDisconnectRequested)
    {
        RemoteEndPoint = remoteEndPoint;
        MessageMaxByteSize = messageMaxByteSize;
        _onDisconnectRequested = onDisconnectRequested;
    }

    public Action<UnionDataList>? Deliver { get; set; }

    public SendResult SendResult { get; set; } = SendResult.Ok;

    public bool SendThrows { get; set; }

    public bool Connected { get; set; } = true;

    public int SendCount
    {
        get
        {
            lock (_gate)
            {
                return _sendCount;
            }
        }
    }

    public IEndPoint? RemoteEndPoint { get; }

    public int MessageMaxByteSize { get; }

    public bool IsConnected => Connected;

    public SendResult Send(UnionDataList bufferToSend)
    {
        if (bufferToSend is null)
        {
            return SendResult.InvalidMessage;
        }

        if (SendThrows)
        {
            throw new InvalidOperationException("The fake endpoint refused to send.");
        }

        if (!Connected)
        {
            if (bufferToSend.IsAlive)
            {
                bufferToSend.Release();
            }

            return SendResult.NotConnected;
        }

        if (SendResult != SendResult.Ok)
        {
            if (SendResult != SendResult.InvalidMessage && bufferToSend.IsAlive)
            {
                bufferToSend.Release();
            }

            return SendResult;
        }

        Action<UnionDataList>? deliver = Deliver;
        if (deliver is null)
        {
            if (bufferToSend.IsAlive)
            {
                bufferToSend.Release();
            }
        }
        else
        {
            deliver(bufferToSend);
        }

        int count;
        List<TaskCompletionSource<bool>> ready = new();
        lock (_gate)
        {
            _sendCount++;
            count = _sendCount;
            for (int i = _sendWaiters.Count - 1; i >= 0; i--)
            {
                if (_sendWaiters[i].Count <= count)
                {
                    ready.Add(_sendWaiters[i].Signal);
                    _sendWaiters.RemoveAt(i);
                }
            }
        }

        foreach (var signal in ready)
        {
            signal.TrySetResult(true);
        }

        return SendResult.Ok;
    }

    public Task WaitForSendCountAsync(int count)
    {
        lock (_gate)
        {
            if (_sendCount >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _sendWaiters.Add((count, signal));
            return signal.Task;
        }
    }

    public bool Disconnect(StopReason reason)
    {
        if (!Connected)
        {
            return false;
        }

        Connected = false;
        _onDisconnectRequested(reason);
        return true;
    }

    public void GetControls(List<IControl> dst, Predicate<IControl>? predicate = null)
    {
    }
}

/// <summary>
/// Materialization shared by the scenario under test. The test owns the single
/// server and every client it builds.
/// </summary>
public sealed class FakeRawReliableTransportMaterialization : ITransportMaterialization
{
    private readonly object _gate = new();
    private readonly List<FakeRawReliableClient> _clients = new();
    private int _disposed;

    public TaskCompletionSource<bool> ClientBuilt { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FakeRawReliableTransportMaterialization(
        RecordingLogger? logger = null,
        IMemoryRental? memory = null)
    {
        Logger = logger ?? new RecordingLogger();
        Memory = memory ?? MemoryRental.Shared;
    }

    public TransportFormulaPair Formulas { get; } = new("fake-server", "fake-client");

    public RecordingLogger Logger { get; }

    public IMemoryRental Memory { get; }

    public FakeRawReliableServer? Server { get; private set; }

    public FakeRawReliableServer? ServerOverride { get; set; }

    public Func<FakeRawReliableClient>? ClientFactory { get; set; }

    public int BuildServerCalls { get; private set; }

    public int BuildClientCalls { get; private set; }

    public IReadOnlyList<FakeRawReliableClient> Clients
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
        var server = ServerOverride ?? new FakeRawReliableServer { Memory = Memory };
        Server = server;
        return server;
    }

    public ITransport BuildClient()
    {
        ThrowIfDisposed();
        BuildClientCalls++;
        var client = ClientFactory?.Invoke() ?? new FakeRawReliableClient { Memory = Memory };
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
            throw new ObjectDisposedException(nameof(FakeRawReliableTransportMaterialization));
        }
    }
}

/// <summary>
/// Exact-counting rental for the buffer-ownership tests. Only UnionDataList
/// acquisitions and collections are tracked; byte arrays are allocated directly
/// by <see cref="PingPayload"/>.
/// </summary>
