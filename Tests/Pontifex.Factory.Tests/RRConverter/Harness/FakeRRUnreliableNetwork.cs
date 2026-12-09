using System;
using System.Collections.Generic;
using System.Threading;
using Actuarius.Collections;
using Actuarius.Memory;
using Operarius;
using Pontifex.Converters;
using Pontifex.Endpoints;
using Pontifex.RR.Unreliable;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.Factory.Tests.RRConverter.Harness;

/// <summary>
/// A caller-driven clock shared by the fake network's inner transports, the converter pump, and its
/// timer factory.
/// </summary>
internal sealed class ManualDateTimeProvider : IDateTimeProvider
{
    private long _ticks;

    public ManualDateTimeProvider(DateTime now)
    {
        _ticks = now.Ticks;
    }

    public DateTime Now
    {
        get
        {
            long value = System.Threading.Interlocked.Read(ref _ticks);
            return new DateTime(value, DateTimeKind.Utc);
        }
    }

    public void Advance(int milliseconds)
    {
        System.Threading.Interlocked.Add(ref _ticks, TimeSpan.FromMilliseconds(milliseconds).Ticks);
    }
}

/// <summary>
/// A synchronous in-process network of real RR unreliable transport cores. Every send is delivered
/// on the caller's thread. Drop, reject, duplicate, and reorder policies are configurable per
/// direction, and every outbound inner call records its thread id unless recording is switched off.
/// </summary>
internal sealed class FakeRRUnreliableNetwork
{
    public const int MessageMaxByteSize = 256;

    private readonly object _lock = new object();
    private readonly Dictionary<string, FakeRRUnreliableClient> _clients = new();
    private readonly Queue<(IEndPoint Source, UnionDataList Frame)> _heldClientToServer = new();
    private readonly Queue<(IEndPoint Destination, UnionDataList Frame)> _heldServerToClient = new();
    private readonly List<int> _requestThreadIds = new();
    private readonly List<int> _responseThreadIds = new();
    private readonly List<int> _setMessageCountThreadIds = new();

    private FakeRRUnreliableServer? _server;
    private int _duplicateClientToServer;
    private int _duplicateServerToClient;
    private int _rejectClientToServer;
    private int _rejectServerToClient;
    private int _rejectServerToClientAtSend;
    private int _serverToClientSendCount;
    private bool _holdNextClientToServer;
    private bool _holdNextServerToClient;

    private int _clientDataSegmentCount;
    private int _clientHandshakeRequestCount;
    private int _clientPollCount;
    private int _serverDataSegmentCount;
    private int _serverPollCount;

    public FakeRRUnreliableNetwork()
    {
        ServerEndPoint = new StringEndPoint("rr-converter-fake-server");
        TimerFactory = new ManualTimerFactory();
        Clock = new ManualDateTimeProvider(TimerFactory.Now);
    }

    public IEndPoint ServerEndPoint { get; }

    public ManualDateTimeProvider Clock { get; }

    public ManualTimerFactory TimerFactory { get; }

    public bool RecordingEnabled { get; set; } = true;

    public bool FailNextClientStart { get; set; }

    public bool FailNextServerStart { get; set; }

    public bool DropHandshakeRequests { get; set; }

    public bool DropPollRequests { get; set; }

    public bool DropClientDataSegments { get; set; }

    public bool DropServerToClientPackets { get; set; }

    public int ClientDataSegmentCount => Volatile.Read(ref _clientDataSegmentCount);

    public int ClientHandshakeRequestCount => Volatile.Read(ref _clientHandshakeRequestCount);

    public int ClientPollCount => Volatile.Read(ref _clientPollCount);

    public int ServerDataSegmentCount => Volatile.Read(ref _serverDataSegmentCount);

    public int ServerPollCount => Volatile.Read(ref _serverPollCount);

    /// <summary>
    /// Gets the number of server-to-client sends attempted so far, including rejected ones.
    /// </summary>
    public int ServerToClientSendCount => Volatile.Read(ref _serverToClientSendCount);

    public IReadOnlyList<int> RequestThreadIds
    {
        get
        {
            lock (_lock)
            {
                return _requestThreadIds.ToArray();
            }
        }
    }

    public IReadOnlyList<int> ResponseThreadIds
    {
        get
        {
            lock (_lock)
            {
                return _responseThreadIds.ToArray();
            }
        }
    }

    public IReadOnlyList<int> SetMessageCountThreadIds
    {
        get
        {
            lock (_lock)
            {
                return _setMessageCountThreadIds.ToArray();
            }
        }
    }

    public void Advance(int milliseconds)
    {
        Clock.Advance(milliseconds);
        TimerFactory.Advance(TimeSpan.FromMilliseconds(milliseconds));
    }

    public void DuplicateNextClientToServer()
    {
        Interlocked.Increment(ref _duplicateClientToServer);
    }

    public void DuplicateNextServerToClient()
    {
        Interlocked.Increment(ref _duplicateServerToClient);
    }

    public void RejectNextClientToServer()
    {
        Interlocked.Increment(ref _rejectClientToServer);
    }

    public void RejectNextServerToClient()
    {
        Interlocked.Increment(ref _rejectServerToClient);
    }

    /// <summary>
    /// Rejects the server-to-client send whose absolute one-based number is
    /// <paramref name="sendNumber"/>. The frame is released and <see cref="SendResult.Error"/> is
    /// returned, which lets a test fail the second send of a downlink batch.
    /// </summary>
    public void RejectServerToClientAtSend(int sendNumber)
    {
        Interlocked.Exchange(ref _rejectServerToClientAtSend, sendNumber);
    }

    public void HoldNextClientToServer()
    {
        _holdNextClientToServer = true;
    }

    public void HoldNextServerToClient()
    {
        _holdNextServerToClient = true;
    }

    public void ReleaseHeldClientToServer()
    {
        while (_heldClientToServer.Count > 0)
        {
            (IEndPoint source, UnionDataList frame) = _heldClientToServer.Dequeue();
            DeliverToServer(source, frame);
        }
    }

    public void ReleaseHeldServerToClient()
    {
        while (_heldServerToClient.Count > 0)
        {
            (IEndPoint destination, UnionDataList frame) = _heldServerToClient.Dequeue();
            DeliverToClient(destination, frame);
        }
    }

    internal void RegisterServer(FakeRRUnreliableServer server)
    {
        lock (_lock)
        {
            _server = server;
        }
    }

    internal void UnregisterServer(FakeRRUnreliableServer server)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_server, server))
            {
                _server = null;
            }
        }
    }

    internal void RegisterClient(FakeRRUnreliableClient client)
    {
        lock (_lock)
        {
            _clients[client.ClientEndPoint.ToString()!] = client;
        }
    }

    internal void UnregisterClient(FakeRRUnreliableClient client)
    {
        lock (_lock)
        {
            _clients.Remove(client.ClientEndPoint.ToString()!);
        }
    }

    internal void RecordRequest()
    {
        if (!RecordingEnabled)
        {
            return;
        }

        lock (_lock)
        {
            _requestThreadIds.Add(Environment.CurrentManagedThreadId);
        }
    }

    internal void RecordResponse()
    {
        if (!RecordingEnabled)
        {
            return;
        }

        lock (_lock)
        {
            _responseThreadIds.Add(Environment.CurrentManagedThreadId);
        }
    }

    internal void RecordSetMessageCount()
    {
        if (!RecordingEnabled)
        {
            return;
        }

        lock (_lock)
        {
            _setMessageCountThreadIds.Add(Environment.CurrentManagedThreadId);
        }
    }

    internal SendResult SendClientToServer(FakeRRUnreliableClient sender, UnionDataList frame)
    {
        RecordRequest();
        ClassifyClientSegment(frame);

        bool drop;

        lock (_lock)
        {
            if (DropHandshakeRequests && IsControl(frame, RRConverterControlKind.HandshakeRequest))
            {
                drop = true;
            }
            else if (DropPollRequests && IsControl(frame, RRConverterControlKind.Poll))
            {
                drop = true;
            }
            else if (DropClientDataSegments && IsClientDeliveryManaged(frame))
            {
                drop = true;
            }
            else if (Interlocked.CompareExchange(ref _rejectClientToServer, 0, 0) > 0)
            {
                Interlocked.Decrement(ref _rejectClientToServer);
                frame.Release();
                return SendResult.Error;
            }
            else
            {
                drop = false;
            }
        }

        if (drop)
        {
            frame.Release();
            return SendResult.Ok;
        }

        bool duplicate;

        lock (_lock)
        {
            duplicate = _duplicateClientToServer > 0;

            if (duplicate)
            {
                _duplicateClientToServer--;
            }
        }

        if (duplicate)
        {
            UnionDataList clone = frame.Clone(sender.Memory.CollectablePool);
            DeliverToServer(sender.ClientEndPoint, frame);
            DeliverToServer(sender.ClientEndPoint, clone);
            return SendResult.Ok;
        }

        bool hold;

        lock (_lock)
        {
            hold = _holdNextClientToServer;
            _holdNextClientToServer = false;
        }

        if (hold)
        {
            _heldClientToServer.Enqueue((sender.ClientEndPoint, frame));
            return SendResult.Ok;
        }

        DeliverToServer(sender.ClientEndPoint, frame);
        return SendResult.Ok;
    }

    internal SendResult SendServerToClient(IEndPoint destination, UnionDataList frame)
    {
        RecordResponse();
        ClassifyServerSegment(frame);

        int sendNumber = Interlocked.Increment(ref _serverToClientSendCount);
        bool drop;
        int reject;

        lock (_lock)
        {
            drop = DropServerToClientPackets;
            reject = _rejectServerToClient > 0 ? 1 : 0;

            if (reject != 0)
            {
                _rejectServerToClient--;
            }

            if (_rejectServerToClientAtSend == sendNumber)
            {
                _rejectServerToClientAtSend = 0;
                reject = 1;
            }
        }

        if (drop || reject != 0)
        {
            frame.Release();
            return drop ? SendResult.Ok : SendResult.Error;
        }

        bool duplicate;

        lock (_lock)
        {
            duplicate = _duplicateServerToClient > 0;

            if (duplicate)
            {
                _duplicateServerToClient--;
            }
        }

        if (duplicate)
        {
            UnionDataList clone = frame.Clone(MemoryPoolFor(frame));
            DeliverToClient(destination, frame);
            DeliverToClient(destination, clone);
            return SendResult.Ok;
        }

        bool hold;

        lock (_lock)
        {
            hold = _holdNextServerToClient;
            _holdNextServerToClient = false;
        }

        if (hold)
        {
            _heldServerToClient.Enqueue((destination, frame));
            return SendResult.Ok;
        }

        DeliverToClient(destination, frame);
        return SendResult.Ok;
    }

    private ICollectablePool MemoryPoolFor(UnionDataList frame)
    {
        FakeRRUnreliableServer? server;

        lock (_lock)
        {
            server = _server;
        }

        return server?.Memory.CollectablePool ?? MemoryRental.Shared.CollectablePool;
    }

    private void DeliverToServer(IEndPoint source, UnionDataList frame)
    {
        FakeRRUnreliableServer? server;

        lock (_lock)
        {
            server = _server;
        }

        if (server is null)
        {
            frame.Release();
            return;
        }

        server.ReceiveFromClient(source, frame);
    }

    private void DeliverToClient(IEndPoint destination, UnionDataList frame)
    {
        FakeRRUnreliableClient? client;

        lock (_lock)
        {
            _clients.TryGetValue(destination.ToString()!, out client);
        }

        if (client is null)
        {
            frame.Release();
            return;
        }

        client.ReceiveFromServer(frame);
    }

    private void ClassifyClientSegment(UnionDataList frame)
    {
        if (IsClientDeliveryManaged(frame))
        {
            Interlocked.Increment(ref _clientDataSegmentCount);
            return;
        }

        if (!TryGetClientControlKind(frame, out RRConverterControlKind kind))
        {
            return;
        }

        if (kind == RRConverterControlKind.HandshakeRequest)
        {
            Interlocked.Increment(ref _clientHandshakeRequestCount);
        }
        else if (kind == RRConverterControlKind.Poll)
        {
            Interlocked.Increment(ref _clientPollCount);
        }
    }

    private void ClassifyServerSegment(UnionDataList frame)
    {
        IReadOnlyArray<UnionData> elements = frame.Elements;

        if (elements.Count > 3 && elements[3].Type == UnionDataType.Bool)
        {
            Interlocked.Increment(ref _serverDataSegmentCount);
            return;
        }

        if (elements.Count >= 6 && elements[3].Type == UnionDataType.Short &&
            elements[4].Type == UnionDataType.Array &&
            elements[5].Type == UnionDataType.Byte)
        {
            RRConverterControlKind kind = (RRConverterControlKind)elements[5].Alias.ByteValue;

            if (kind == RRConverterControlKind.Poll)
            {
                Interlocked.Increment(ref _serverPollCount);
            }
        }
    }

    private static bool IsControl(UnionDataList frame, RRConverterControlKind expected)
    {
        return TryGetClientControlKind(frame, out RRConverterControlKind kind) && kind == expected;
    }

    private static bool IsClientDeliveryManaged(UnionDataList frame)
    {
        IReadOnlyArray<UnionData> elements = frame.Elements;
        return elements.Count > 1 && elements[1].Type == UnionDataType.Bool;
    }

    private static bool TryGetClientControlKind(UnionDataList frame,
        out RRConverterControlKind kind)
    {
        kind = default;
        IReadOnlyArray<UnionData> elements = frame.Elements;

        if (elements.Count < 4 || elements[1].Type != UnionDataType.Short ||
            elements[2].Type != UnionDataType.Array ||
            elements[3].Type != UnionDataType.Byte)
        {
            return false;
        }

        kind = (RRConverterControlKind)elements[3].Alias.ByteValue;
        return true;
    }

}

/// <summary>
/// A fake RR unreliable client over <see cref="FakeRRUnreliableNetwork"/>.
/// </summary>
internal sealed class FakeRRUnreliableClient : RRUnreliableClientTransport
{
    private readonly FakeRRUnreliableNetwork _network;
    private readonly IEndPoint _clientEndPoint;

    public FakeRRUnreliableClient(FakeRRUnreliableNetwork network, string clientId,
        TimeSpan requestTtl, ILogger logger, IMemoryRental memory, IDateTimeProvider? timeProvider)
        : base("fake-rr-unreliable-client", network.ServerEndPoint, requestTtl, logger, memory,
            timeProvider)
    {
        _network = network;
        _clientEndPoint = new StringEndPoint(clientId);
    }

    public IEndPoint ClientEndPoint => _clientEndPoint;

    public override int MessageMaxByteSize => FakeRRUnreliableNetwork.MessageMaxByteSize;

    protected override bool StartCarrier()
    {
        if (_network.FailNextClientStart)
        {
            _network.FailNextClientStart = false;
            return false;
        }

        _network.RegisterClient(this);
        return true;
    }

    protected override void StopCarrier(StopReason reason)
    {
        _network.UnregisterClient(this);
    }

    protected override SendResult SendFrame(UnionDataList frame)
    {
        return _network.SendClientToServer(this, frame);
    }

    internal void ReceiveFromServer(UnionDataList frame)
    {
        OnFrameReceived(ServerEndPoint, frame);
    }
}

/// <summary>
/// A fake RR unreliable server over <see cref="FakeRRUnreliableNetwork"/>.
/// </summary>
internal sealed class FakeRRUnreliableServer : RRUnreliableServerTransport
{
    private readonly FakeRRUnreliableNetwork _network;

    public FakeRRUnreliableServer(FakeRRUnreliableNetwork network, TimeSpan responseTtl,
        ILogger logger, IMemoryRental memory, IDateTimeProvider? timeProvider)
        : base("fake-rr-unreliable-server", responseTtl, logger, memory, timeProvider)
    {
        _network = network;
    }

    public override int MessageMaxByteSize => FakeRRUnreliableNetwork.MessageMaxByteSize;

    protected override bool StartCarrier()
    {
        if (_network.FailNextServerStart)
        {
            _network.FailNextServerStart = false;
            return false;
        }

        _network.RegisterServer(this);
        return true;
    }

    protected override void StopCarrier(StopReason reason)
    {
        _network.UnregisterServer(this);
    }

    protected override SendResult SendFrame(IEndPoint destination, UnionDataList frame)
    {
        return _network.SendServerToClient(destination, frame);
    }

    internal void ReceiveFromClient(IEndPoint source, UnionDataList frame)
    {
        OnFrameReceived(source, frame);
    }
}
