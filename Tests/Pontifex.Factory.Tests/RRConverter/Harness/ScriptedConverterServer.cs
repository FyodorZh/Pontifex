using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Actuarius.Collections;
using Actuarius.Memory;
using Pontifex.Converters;
using Pontifex.RR.Reliable;
using Pontifex.RR.Unreliable;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.Factory.Tests.RRConverter.Harness;

/// <summary>
/// A scripted RR unreliable server peer for the converter client tests. It answers the converter
/// handshake, owns a real <see cref="RRConverterLink"/> for the downlink, acknowledges received
/// delivery-managed packets, and can hold or release a poll explicitly.
/// </summary>
internal sealed class ScriptedConverterServer : IRRUnreliableServerHandler
{
    private readonly object _sync = new object();
    private readonly FakeRRUnreliableNetwork _network;
    private readonly IMemoryRental _memory;
    private readonly RRConverterLink _link;
    private readonly Queue<UnionDataList> _downlink = new();
    private readonly DownlinkConsumer _downlinkConsumer;
    private readonly List<ushort> _requestIds = new();
    private readonly List<int> _requestSizes = new();
    private readonly ManualResetEventSlim _requestReceived = new(false);

    private IRRUnreliableResponse? _heldPoll;
    private DateTime _heldPollAt;
    private int _requestTtlMs = 1000;
    private bool _hasRequestTtl;
    private bool _sendDuplicateAccepted;

    public ScriptedConverterServer(FakeRRUnreliableNetwork network, IMemoryRental memory,
        ILogger logger)
    {
        _network = network;
        _memory = memory;
        _downlinkConsumer = new DownlinkConsumer(this);
        _link = new RRConverterLink(memory, logger,
            RRConverterProtocol.DmMessageMaxByteSize(FakeRRUnreliableNetwork.MessageMaxByteSize),
            OnUserFrame);
    }

    public bool AcceptHandshake { get; set; } = true;

    public short AcceptedVersion { get; set; } = RRConverterProtocol.Version;

    public string AcceptedName { get; set; } = RRConverterProtocol.Name;

    public int? AcceptedOuterMax { get; set; }

    public string? RejectText { get; set; }

    public bool AnswerPollImmediately { get; set; }

    /// <summary>
    /// A raw physical payload sent as the next response message, bypassing the scripted link. The
    /// client owns and releases it.
    /// </summary>
    public UnionDataList? RawResponseNext { get; set; }

    public bool SendDuplicateAcceptedOnNextResponse
    {
        get => _sendDuplicateAccepted;
        set => _sendDuplicateAccepted = value;
    }

    /// <summary>
    /// When positive, a data segment is answered with that many empty poll messages instead of the
    /// real downlink batch. It is used to overflow the client's inbound queue deterministically.
    /// </summary>
    public int DataResponseMessageCount { get; set; }

    public int HandshakeRequestCount { get; private set; }

    public int DataSegmentCount { get; private set; }

    public int PollCount { get; private set; }

    public int HeldPollCount { get; private set; }

    public int KeepaliveCount { get; private set; }

    public int SentResponseMessageCount { get; private set; }

    public ushort LastRequestId { get; private set; }

    public IReadOnlyList<ushort> RequestIds
    {
        get
        {
            lock (_sync)
            {
                return _requestIds.ToArray();
            }
        }
    }

    public IReadOnlyList<int> RequestSizes
    {
        get
        {
            lock (_sync)
            {
                return _requestSizes.ToArray();
            }
        }
    }

    public bool WaitForRequest(int milliseconds)
    {
        return _requestReceived.Wait(milliseconds);
    }

    public void QueueRawDeliveryIdZero()
    {
        UnionDataList packet = _memory.CollectablePool.Acquire<UnionDataList>();
        packet.PutLast(new UnionData(true));
        packet.PutLast(new UnionData((ushort)1));
        packet.PutLast(new UnionData((byte)1));
        packet.PutLast(new UnionData((ushort)0));
        packet.PutLast(new UnionData(new MultiRefByteArray(new byte[8])));
        RawResponseNext = packet;
    }

    public bool OnRequested(IEndPoint client, UnionDataList request, IRRUnreliableResponse response)
    {
        if (RRConverterProtocol.IsDmPacket(request))
        {
            lock (_sync)
            {
                DataSegmentCount++;
                _link.ProcessIncoming(request);
                PumpLinkLocked();

                if (_sendDuplicateAccepted)
                {
                    _sendDuplicateAccepted = false;
                    SendAcceptedLocked(response);
                    return true;
                }

                if (DataResponseMessageCount > 0)
                {
                    SendPollMessagesLocked(response, DataResponseMessageCount);
                    return true;
                }

                SendDownlinkBatchOrKeepaliveLocked(response);
            }

            return true;
        }

        if (!RRConverterProtocol.TryParseControl(request, out RRConverterControlKind kind,
                out _, out _))
        {
            request.Release();
            return false;
        }

        switch (kind)
        {
            case RRConverterControlKind.HandshakeRequest:
            {
                bool parsed = RRConverterProtocol.TryParseHandshakeRequest(request,
                    out int outerMax, out int requestTtlMs);
                request.Release();
                HandleHandshakeRequest(response, parsed, outerMax, requestTtlMs);
                return true;
            }

            case RRConverterControlKind.Poll:
                request.Release();
                HandlePoll(response);
                return true;

            default:
                request.Release();
                return false;
        }
    }

    /// <summary>Advances the hold deadline and answers a held poll when it expires.</summary>
    public void Tick()
    {
        lock (_sync)
        {
            if (_heldPoll is null)
            {
                return;
            }

            if ((_network.Clock.Now - _heldPollAt).TotalMilliseconds < HoldMilliseconds())
            {
                return;
            }

            IRRUnreliableResponse poll = _heldPoll;
            _heldPoll = null;
            SendDownlinkBatchOrKeepaliveLocked(poll);
        }
    }

    /// <summary>Releases the currently held poll without waiting for the hold deadline.</summary>
    public void ReleaseHeldPoll()
    {
        lock (_sync)
        {
            if (_heldPoll is null)
            {
                return;
            }

            IRRUnreliableResponse poll = _heldPoll;
            _heldPoll = null;
            SendDownlinkBatchOrKeepaliveLocked(poll);
        }
    }

    /// <summary>Queues one ordered reliable response for delivery on the next downlink batch.</summary>
    public void SendResponse(ushort requestId, uint ordinal, int payloadSize)
    {
        UnionDataList frame = _memory.CollectablePool.Acquire<UnionDataList>();
        frame.PutLast(new UnionData(new MultiRefByteArray(new byte[payloadSize])));
        RRReliableFrame.EncodeResponse(frame, requestId, ordinal);

        lock (_sync)
        {
            _link.Enqueue(frame);
            PumpLinkLocked();
        }
    }

    /// <summary>Queues one reliable terminal frame for delivery on the next downlink batch.</summary>
    public void SendFinish(ushort requestId, RRReliableCompletionType completion)
    {
        UnionDataList frame = _memory.CollectablePool.Acquire<UnionDataList>();
        RRReliableFrame.EncodeFinish(frame, requestId, completion);

        lock (_sync)
        {
            _link.Enqueue(frame);
            PumpLinkLocked();
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _heldPoll = null;
            RawResponseNext?.Release();
            RawResponseNext = null;
            _link.Clear();

            while (_downlink.Count > 0)
            {
                _downlink.Dequeue().Release();
            }
        }
    }

    private void HandleHandshakeRequest(IRRUnreliableResponse response, bool parsed,
        int offeredOuterMax, int requestTtlMs)
    {
        lock (_sync)
        {
            HandshakeRequestCount++;
        }

        if (RejectText is not null || !AcceptHandshake || !parsed)
        {
            lock (_sync)
            {
                SendSingleMessageLocked(response,
                    RRConverterProtocol.BuildHandshakeReject(_memory.CollectablePool, RejectText));
            }

            return;
        }

        int acceptedMax = AcceptedOuterMax ?? offeredOuterMax;

        lock (_sync)
        {
            _requestTtlMs = requestTtlMs;
            _hasRequestTtl = true;
            SendSingleMessageLocked(response, BuildAccepted(acceptedMax));
        }
    }

    private void HandlePoll(IRRUnreliableResponse response)
    {
        lock (_sync)
        {
            PollCount++;

            if (_heldPoll is not null)
            {
                IRRUnreliableResponse previous = _heldPoll;
                _heldPoll = null;
                SendKeepaliveLocked(previous);
            }

            if (AnswerPollImmediately || _downlink.Count > 0)
            {
                SendDownlinkBatchOrKeepaliveLocked(response);
                return;
            }

            _heldPoll = response;
            _heldPollAt = _network.Clock.Now;
            HeldPollCount++;
        }
    }

    private int HoldMilliseconds()
    {
        if (!_hasRequestTtl)
        {
            return RRConverterProtocol.MaxHoldMilliseconds;
        }

        return RRConverterProtocol.HoldMilliseconds(_requestTtlMs, _requestTtlMs);
    }

    private UnionDataList BuildAccepted(int outerMax)
    {
        UnionDataList frame = _memory.CollectablePool.Acquire<UnionDataList>();
        frame.PutLast(new UnionData(AcceptedVersion));
        frame.PutLast(new UnionData(new MultiRefByteArray(Encoding.UTF8.GetBytes(AcceptedName))));
        frame.PutLast(new UnionData((byte)RRConverterControlKind.HandshakeAccepted));
        frame.PutLast(new UnionData(outerMax));
        return frame;
    }

    private void SendAcceptedLocked(IRRUnreliableResponse response)
    {
        SendSingleMessageLocked(response, BuildAccepted(MessageMax()));
    }

    private int MessageMax()
    {
        return AcceptedOuterMax ?? RRConverterProtocol.OuterMessageMaxByteSize(
            FakeRRUnreliableNetwork.MessageMaxByteSize);
    }

    private void SendDownlinkBatchOrKeepaliveLocked(IRRUnreliableResponse response)
    {
        if (RawResponseNext is not null)
        {
            UnionDataList raw = RawResponseNext;
            RawResponseNext = null;
            SendSingleMessageLocked(response, raw);
            return;
        }

        if (_downlink.Count == 0)
        {
            SendKeepaliveLocked(response);
            return;
        }

        int count = Math.Min(_downlink.Count, RRConverterProtocol.MaxBatchMessageCount);

        try
        {
            SetMessageCount(response, count);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        for (int i = 0; i < count; i++)
        {
            UnionDataList packet = _downlink.Dequeue();
            SendResult result = response.Response(packet);

            if (result != SendResult.Ok)
            {
                // The handle is closed; the remaining packets stay queued for a later segment.
                return;
            }
        }
    }

    private void SendKeepaliveLocked(IRRUnreliableResponse response)
    {
        KeepaliveCount++;
        SendSingleMessageLocked(response, RRConverterProtocol.BuildPoll(_memory.CollectablePool));
    }

    private void SendPollMessagesLocked(IRRUnreliableResponse response, int count)
    {
        try
        {
            SetMessageCount(response, count);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        for (int i = 0; i < count; i++)
        {
            SendResult result = response.Response(
                RRConverterProtocol.BuildPoll(_memory.CollectablePool));

            if (result != SendResult.Ok)
            {
                return;
            }
        }
    }

    private void SendSingleMessageLocked(IRRUnreliableResponse response, UnionDataList frame)
    {
        try
        {
            SetMessageCount(response, 1);
        }
        catch (InvalidOperationException)
        {
            frame.Release();
            return;
        }

        response.Response(frame);
    }

    private void SetMessageCount(IRRUnreliableResponse response, int count)
    {
        _network.RecordSetMessageCount();
        response.SetMessageCount(count);
        SentResponseMessageCount += count;
    }

    private void PumpLinkLocked()
    {
        _link.Pump(_network.Clock.Now, _downlinkConsumer);
    }

    private void OnUserFrame(UnionDataList frame)
    {
        int size = frame.GetDataSize();

        if (RRReliableFrame.TryDecode(frame, out RRReliableFrameHeader header) &&
            header.FrameType == RRReliableFrameType.Request)
        {
            lock (_sync)
            {
                _requestIds.Add(header.RequestId);
                _requestSizes.Add(size);
                LastRequestId = header.RequestId;
            }

            _requestReceived.Set();
        }

        frame.Release();
    }

    private sealed class DownlinkConsumer : IConsumer<UnionDataList>
    {
        private readonly ScriptedConverterServer _owner;

        public DownlinkConsumer(ScriptedConverterServer owner)
        {
            _owner = owner;
        }

        public bool Put(UnionDataList value)
        {
            lock (_owner._sync)
            {
                _owner._downlink.Enqueue(value);
                return true;
            }
        }
    }
}
