using System;
using System.Collections.Generic;
using Actuarius.Collections;
using Actuarius.Memory;
using Pontifex.Converters;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.Factory.Tests.RRConverter.Harness;

/// <summary>
/// A recording <see cref="IConsumer{UnionDataList}"/> that models a carrier's in-place framing.
/// Every packet handed to <see cref="Put"/> gets a leading byte prefix; the prefix is stripped
/// again when the harness delivers the packet to the peer. The consumer owns and releases every
/// packet it still holds when <see cref="Clear"/> runs.
/// </summary>
internal sealed class RecordingPacketConsumer : IConsumer<UnionDataList>
{
    private readonly Queue<UnionDataList> _packets = new();

    /// <summary>The carrier framing byte prepended to every emitted packet.</summary>
    public const byte CarrierPrefix = 0x7E;

    public int Count => _packets.Count;

    public int TotalPuts { get; private set; }

    public bool Put(UnionDataList value)
    {
        value.PutFirst(new UnionData((byte)CarrierPrefix));
        _packets.Enqueue(value);
        TotalPuts += 1;
        return true;
    }

    public UnionDataList TakeNext()
    {
        return _packets.Dequeue();
    }

    /// <summary>Puts an already framed packet back at the tail without adding another prefix.</summary>
    public void PutBack(UnionDataList value)
    {
        _packets.Enqueue(value);
    }

    /// <summary>
    /// Takes the first packet that satisfies the predicate and keeps the rest, in order. Returns
    /// <see langword="null"/> when no packet matches.
    /// </summary>
    public UnionDataList? TakeNextMatching(Func<UnionDataList, bool> predicate)
    {
        UnionDataList? found = null;
        int count = _packets.Count;

        for (int i = 0; i < count; i++)
        {
            UnionDataList packet = _packets.Dequeue();

            if (found is null && predicate(packet))
            {
                found = packet;
            }
            else
            {
                _packets.Enqueue(packet);
            }
        }

        return found;
    }

    public void DropNext()
    {
        _packets.Dequeue().Release();
    }

    public void Clear()
    {
        while (_packets.Count > 0)
        {
            _packets.Dequeue().Release();
        }
    }
}

/// <summary>
/// A pair of <see cref="RRConverterLink"/> instances with one manual clock, two recording
/// carriers, and explicit delivery, drop, duplicate, and reorder operations. The clock starts at a
/// fixed instant so no test depends on the wall clock.
/// </summary>
internal sealed class LinkPairHarness : IDisposable
{
    private static readonly DateTime Start = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly IMemoryRental _memory;
    private readonly List<int> _deliveredToA = new();
    private readonly List<int> _deliveredToB = new();
    private DateTime _now = Start;
    private bool _disposed;

    public LinkPairHarness(IMemoryRental memory, int dmMessageMaxByteSize = 256,
        int maxOutstandingIdSpan = RRConverterProtocol.MaxOutstandingIdSpan)
    {
        _memory = memory;

        A = new RRConverterLink(memory, VoidLogger.Instance, dmMessageMaxByteSize, OnUserFrameA,
            maxOutstandingIdSpan);
        B = new RRConverterLink(memory, VoidLogger.Instance, dmMessageMaxByteSize, OnUserFrameB,
            maxOutstandingIdSpan);
    }

    public RRConverterLink A { get; }

    public RRConverterLink B { get; }

    public RecordingPacketConsumer AToB { get; } = new();

    public RecordingPacketConsumer BToA { get; } = new();

    /// <summary>Gets the sizes of the frames the link A delivered, in delivery order.</summary>
    public IReadOnlyList<int> DeliveredToA => _deliveredToA;

    /// <summary>Gets the sizes of the frames the link B delivered, in delivery order.</summary>
    public IReadOnlyList<int> DeliveredToB => _deliveredToB;

    public DateTime Now => _now;

    public ICollectablePool Pool => _memory.CollectablePool;

    public void Advance(int milliseconds)
    {
        _now = _now.AddMilliseconds(milliseconds);
    }

    public RRConverterLinkStatus PumpA()
    {
        return A.Pump(_now, AToB);
    }

    public RRConverterLinkStatus PumpB()
    {
        return B.Pump(_now, BToA);
    }

    public void PumpBoth()
    {
        PumpA();
        PumpB();
    }

    public void DeliverAToB()
    {
        Deliver(AToB, B);
    }

    public void DeliverBToA()
    {
        Deliver(BToA, A);
    }

    public void DeliverAllAToB()
    {
        while (AToB.Count > 0)
        {
            DeliverAToB();
        }
    }

    public void DeliverAllBToA()
    {
        while (BToA.Count > 0)
        {
            DeliverBToA();
        }
    }

    public void DropNextAToB()
    {
        AToB.DropNext();
    }

    public void DropNextBToA()
    {
        BToA.DropNext();
    }

    /// <summary>
    /// Enqueues a second copy of the next A-to-B packet so a test can deliver it twice.
    /// </summary>
    public void DuplicateNextAToB()
    {
        UnionDataList packet = AToB.TakeNext();
        AToB.PutBack(packet);
        AToB.PutBack(packet.Clone(_memory.CollectablePool));
    }

    /// <summary>
    /// Drops the pending A-to-B packet that carries the given delivery id.
    /// </summary>
    public void DropPacketWithDeliveryIdAToB(ushort deliveryId)
    {
        UnionDataList? packet = AToB.TakeNextMatching(
            candidate => TryGetDeliveryId(candidate, out ushort id) && id == deliveryId);

        if (packet is null)
        {
            throw new InvalidOperationException(
                "No pending packet carries delivery id " + deliveryId + ".");
        }

        packet.Release();
    }

    /// <summary>
    /// Delivers the pending A-to-B packet with the given delivery id before the earlier packets,
    /// leaving them queued.
    /// </summary>
    public void DeliverPacketWithDeliveryIdAToB(ushort deliveryId)
    {
        UnionDataList? packet = AToB.TakeNextMatching(
            candidate => TryGetDeliveryId(candidate, out ushort id) && id == deliveryId);

        if (packet is null)
        {
            throw new InvalidOperationException(
                "No pending packet carries delivery id " + deliveryId + ".");
        }

        DeliverToB(packet);
    }

    public UnionDataList TakeNextAToB()
    {
        return StripCarrierPrefix(AToB.TakeNext());
    }

    public UnionDataList TakeNextBToA()
    {
        return StripCarrierPrefix(BToA.TakeNext());
    }

    public void DeliverToB(UnionDataList packet)
    {
        B.ProcessIncoming(StripCarrierPrefix(packet));
    }

    public void DeliverToA(UnionDataList packet)
    {
        A.ProcessIncoming(StripCarrierPrefix(packet));
    }

    public void Clear()
    {
        A.Clear();
        B.Clear();
        AToB.Clear();
        BToA.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Clear();
    }

    private static void Deliver(RecordingPacketConsumer source, RRConverterLink target)
    {
        UnionDataList packet = source.TakeNext();
        StripCarrierPrefix(packet);
        target.ProcessIncoming(packet);
    }

    private static UnionDataList StripCarrierPrefix(UnionDataList packet)
    {
        if (packet.PeekFirstType() == UnionDataType.Byte)
        {
            packet.PopFirst();
        }

        return packet;
    }

    private static bool TryGetDeliveryId(UnionDataList packet, out ushort deliveryId)
    {
        deliveryId = 0;

        IReadOnlyArray<UnionData> elements = packet.Elements;
        int offset = elements.Count > 0 && elements[0].Type == UnionDataType.Byte ? 1 : 0;

        if (elements.Count < offset + 4 || elements[offset].Type != UnionDataType.Bool)
        {
            return false;
        }

        if (elements[offset + 2].Type != UnionDataType.Byte)
        {
            return false;
        }

        byte partsNumber = elements[offset + 2].Alias.ByteValue;
        int idIndex = partsNumber == 1 ? offset + 3 : offset + 4;

        if (elements.Count <= idIndex || elements[idIndex].Type != UnionDataType.UShort)
        {
            return false;
        }

        deliveryId = elements[idIndex].Alias.UShortValue;
        return true;
    }

    private void OnUserFrameA(UnionDataList frame)
    {
        _deliveredToA.Add(frame.GetDataSize());
        frame.Release();
    }

    private void OnUserFrameB(UnionDataList frame)
    {
        _deliveredToB.Add(frame.GetDataSize());
        frame.Release();
    }
}
