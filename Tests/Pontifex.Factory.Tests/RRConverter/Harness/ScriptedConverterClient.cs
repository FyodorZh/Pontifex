using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Actuarius.Collections;
using Actuarius.Memory;
using Operarius;
using Pontifex.Converters;
using Pontifex.RR;
using Pontifex.RR.Reliable;
using Pontifex.RR.Unreliable;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.Factory.Tests.RRConverter.Harness;

/// <summary>
/// A scripted converter client peer for the server wrapper tests. It sends direct handshake, poll,
/// and delivery-managed data segments through a real RR unreliable client, owns a real
/// <see cref="RRConverterLink"/> for both directions, and records every control reply and outer
/// reliable frame. The link is only touched from the thread that calls <see cref="PumpAndSend"/>.
/// </summary>
internal sealed class ScriptedConverterClient : IDisposable
{
    private readonly object _sync = new object();
    private readonly FakeRRUnreliableNetwork _network;
    private readonly FakeRRUnreliableClient _inner;
    private readonly IMemoryRental _memory;
    private readonly RRConverterLink _link;
    private readonly DownlinkConsumer _downlinkConsumer;
    private readonly Queue<UnionDataList> _downlink = new Queue<UnionDataList>();
    private readonly object _inboundLock = new object();
    private readonly Queue<UnionDataList> _inbound = new Queue<UnionDataList>();
    private readonly List<SegmentHandler> _segments = new List<SegmentHandler>();
    private readonly List<int> _responseOrder = new List<int>();
    private readonly List<ControlResponse> _controls = new List<ControlResponse>();
    private readonly List<ReceivedUserFrame> _userFrames = new List<ReceivedUserFrame>();

    private int _nextSegmentIndex;
    private int _totalResponseMessages;
    private volatile bool _disposed;

    public ScriptedConverterClient(FakeRRUnreliableNetwork network, string clientId,
        TimeSpan requestTtl, ILogger logger, IMemoryRental memory)
    {
        _network = network;
        _memory = memory;
        _downlinkConsumer = new DownlinkConsumer(this);
        _inner = new FakeRRUnreliableClient(network, clientId, requestTtl, logger, memory,
            network.Clock);
        _link = new RRConverterLink(memory, logger,
            RRConverterProtocol.DmMessageMaxByteSize(FakeRRUnreliableNetwork.MessageMaxByteSize),
            OnUserFrame);
    }

    public IReadOnlyList<ControlResponse> ControlResponses
    {
        get
        {
            lock (_sync)
            {
                return _controls.ToArray();
            }
        }
    }

    public IReadOnlyList<int> ResponseOrder
    {
        get
        {
            lock (_sync)
            {
                return _responseOrder.ToArray();
            }
        }
    }

    public IReadOnlyList<ReceivedUserFrame> UserFrames
    {
        get
        {
            lock (_sync)
            {
                return _userFrames.ToArray();
            }
        }
    }

    public int TotalResponseMessages => Volatile.Read(ref _totalResponseMessages);

    public IReadOnlyList<SegmentHandler> Segments
    {
        get
        {
            lock (_sync)
            {
                return _segments.ToArray();
            }
        }
    }

    public void Start()
    {
        _inner.Start(_ => { });
    }

    public bool WaitForControlResponses(int count, int milliseconds)
    {
        lock (_sync)
        {
            while (_controls.Count < count)
            {
                if (!Monitor.Wait(_sync, milliseconds))
                {
                    return false;
                }
            }

            return true;
        }
    }

    public bool WaitForUserFrames(int count, int milliseconds)
    {
        lock (_sync)
        {
            while (_userFrames.Count < count)
            {
                if (!Monitor.Wait(_sync, milliseconds))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>Sends a direct handshake request with the supplied envelope values.</summary>
    public SegmentHandler SendHandshake(short version, string name, int outerMax, int requestTtlMs)
    {
        UnionDataList frame = _memory.CollectablePool.Acquire<UnionDataList>();
        frame.PutLast(new UnionData(version));
        frame.PutLast(new UnionData(new MultiRefByteArray(Encoding.UTF8.GetBytes(name))));
        frame.PutLast(new UnionData((byte)RRConverterControlKind.HandshakeRequest));
        frame.PutLast(new UnionData(outerMax));
        frame.PutLast(new UnionData(requestTtlMs));
        return SendRaw(frame, SegmentKind.Handshake);
    }

    /// <summary>Sends a direct handshake request with the default envelope.</summary>
    public SegmentHandler SendHandshake(int outerMax, int requestTtlMs)
    {
        return SendHandshake(RRConverterProtocol.Version, RRConverterProtocol.Name, outerMax,
            requestTtlMs);
    }

    /// <summary>Sends one empty poll segment.</summary>
    public SegmentHandler SendPoll()
    {
        return SendRaw(RRConverterProtocol.BuildPoll(_memory.CollectablePool), SegmentKind.Poll);
    }

    /// <summary>Queues one outer reliable request and sends every packet the link emits.</summary>
    public void SendOuterRequest(ushort requestId, int payloadSize)
    {
        UnionDataList frame = _memory.CollectablePool.Acquire<UnionDataList>();
        frame.PutLast(new UnionData(new MultiRefByteArray(new byte[payloadSize])));
        RRReliableFrame.EncodeRequest(frame, requestId);

        SendResult result = _link.Enqueue(frame);

        if (result != SendResult.Ok)
        {
            frame.Release();
        }

        PumpAndSend();
    }

    /// <summary>
    /// Builds one delivery-managed packet for an outer reliable request without sending it. The
    /// caller owns the returned packet and may clone it to simulate a burst of segments.
    /// </summary>
    public UnionDataList BuildDataPacket(ushort requestId, int payloadSize)
    {
        UnionDataList frame = _memory.CollectablePool.Acquire<UnionDataList>();
        frame.PutLast(new UnionData(new MultiRefByteArray(new byte[payloadSize])));
        RRReliableFrame.EncodeRequest(frame, requestId);
        _link.Enqueue(frame);

        var capture = new CaptureConsumer();
        _link.Pump(_network.Clock.Now, capture);
        return capture.Packet!;
    }

    /// <summary>Sends one already-built physical payload as a request segment.</summary>
    public SegmentHandler SendRawFrame(UnionDataList frame)
    {
        return SendRaw(frame);
    }

    /// <summary>
    /// Drains the inbound delivery-managed packets into the client link, pumps the link, and sends
    /// every emitted packet as a new data segment.
    /// </summary>
    public void PumpAndSend()
    {
        while (true)
        {
            UnionDataList? packet;

            lock (_inboundLock)
            {
                if (_inbound.Count == 0)
                {
                    break;
                }

                packet = _inbound.Dequeue();
            }

            _link.ProcessIncoming(packet);
        }

        _link.Pump(_network.Clock.Now, _downlinkConsumer);

        while (_downlink.Count > 0)
        {
            SendRaw(_downlink.Dequeue());
        }
    }

    public void Dispose()
    {
        _disposed = true;

        try
        {
            _inner.Stop();
        }
        catch (Exception)
        {
            // The test already observed the stop result.
        }

        lock (_inboundLock)
        {
            while (_inbound.Count > 0)
            {
                _inbound.Dequeue().Release();
            }
        }

        while (_downlink.Count > 0)
        {
            _downlink.Dequeue().Release();
        }

        _link.Clear();
    }

    private SegmentHandler SendRaw(UnionDataList frame, SegmentKind kind = SegmentKind.Data)
    {
        var handler = new SegmentHandler(this, _nextSegmentIndex++, kind);

        lock (_sync)
        {
            _segments.Add(handler);
        }

        SendResult result = _inner.Request(frame, handler);

        if (result == SendResult.InvalidMessage)
        {
            // The inner transport leaves the payload with the caller on InvalidMessage.
            frame.Release();
        }

        return handler;
    }

    private void OnSegmentResponse(SegmentHandler segment, UnionDataList response, int messageId,
        int messageCount)
    {
        lock (_sync)
        {
            segment.RecordResponse(messageId, messageCount);

            if (segment.Kind == SegmentKind.Data)
            {
                _responseOrder.Add(segment.Index);
            }

            _totalResponseMessages++;
            Monitor.PulseAll(_sync);
        }

        if (RRConverterProtocol.IsDmPacket(response))
        {
            lock (_inboundLock)
            {
                if (_disposed)
                {
                    response.Release();
                    return;
                }

                _inbound.Enqueue(response);
            }

            return;
        }

        if (!RRConverterProtocol.TryParseControl(response, out RRConverterControlKind kind,
                out short version, out string name))
        {
            response.Release();
            return;
        }

        int outerMax = 0;
        string? text = null;

        switch (kind)
        {
            case RRConverterControlKind.HandshakeAccepted:
                RRConverterProtocol.TryParseHandshakeAccepted(response, out outerMax);
                break;

            case RRConverterControlKind.HandshakeReject:
                RRConverterProtocol.TryParseHandshakeReject(response, out text);
                break;
        }

        lock (_sync)
        {
            _controls.Add(new ControlResponse(segment.Index, kind, version, name, outerMax, text));
            Monitor.PulseAll(_sync);
        }

        response.Release();
    }

    private void OnUserFrame(UnionDataList frame)
    {
        int size = frame.GetDataSize();
        RRReliableFrame.TryDecode(frame, out RRReliableFrameHeader header);

        lock (_sync)
        {
            _userFrames.Add(new ReceivedUserFrame(size, header));
            Monitor.PulseAll(_sync);
        }

        frame.Release();
    }

    private sealed class CaptureConsumer : IConsumer<UnionDataList>
    {
        public UnionDataList? Packet { get; private set; }

        public bool Put(UnionDataList value)
        {
            if (Packet is null)
            {
                Packet = value;
                return true;
            }

            value.Release();
            return false;
        }
    }

    private sealed class DownlinkConsumer : IConsumer<UnionDataList>
    {
        private readonly ScriptedConverterClient _owner;

        public DownlinkConsumer(ScriptedConverterClient owner)
        {
            _owner = owner;
        }

        public bool Put(UnionDataList value)
        {
            if (_owner._disposed)
            {
                value.Release();
                return false;
            }

            _owner._downlink.Enqueue(value);
            return true;
        }
    }

    /// <summary>The role of a sent segment.</summary>
    internal enum SegmentKind
    {
        Data = 0,
        Handshake = 1,
        Poll = 2
    }

    /// <summary>One request segment and its recorded replies.</summary>
    internal sealed class SegmentHandler : RRRequestHandler, IRRUnreliableRequestHandler
    {
        private readonly ScriptedConverterClient _owner;

        public SegmentHandler(ScriptedConverterClient owner, int index, SegmentKind kind)
        {
            _owner = owner;
            Index = index;
            Kind = kind;
        }

        public int Index { get; }

        public SegmentKind Kind { get; }

        public int ReceivedMessageCount { get; private set; }

        public int LastMessageCount { get; private set; }

        public bool IsComplete { get; private set; }

        public void RecordResponse(int messageId, int messageCount)
        {
            ReceivedMessageCount++;
            LastMessageCount = messageCount;

            if (messageId == messageCount - 1)
            {
                IsComplete = true;
            }
        }

        public void Response(UnionDataList response, int messageId, int messageCount)
        {
            _owner.OnSegmentResponse(this, response, messageId, messageCount);
        }
    }

    /// <summary>One parsed control reply.</summary>
    internal readonly struct ControlResponse
    {
        public ControlResponse(int segmentIndex, RRConverterControlKind kind, short version,
            string name, int outerMax, string? text)
        {
            SegmentIndex = segmentIndex;
            Kind = kind;
            Version = version;
            Name = name;
            OuterMax = outerMax;
            Text = text;
        }

        public int SegmentIndex { get; }

        public RRConverterControlKind Kind { get; }

        public short Version { get; }

        public string Name { get; }

        public int OuterMax { get; }

        public string? Text { get; }
    }

    /// <summary>One outer reliable frame delivered by the client link.</summary>
    internal readonly struct ReceivedUserFrame
    {
        public ReceivedUserFrame(int size, RRReliableFrameHeader header)
        {
            Size = size;
            Header = header;
        }

        public int Size { get; }

        public RRReliableFrameHeader Header { get; }
    }
}
