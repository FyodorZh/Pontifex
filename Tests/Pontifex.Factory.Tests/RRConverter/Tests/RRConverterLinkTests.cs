using Actuarius.Memory;
using Pontifex.Converters;
using Pontifex.Factory.Tests.RRConverter.Harness;
using Pontifex.Utils;

namespace Pontifex.Factory.Tests.RRConverter;

[TestFixture]
[Category("Factory.RRConverter")]
public sealed class RRConverterLinkTests
{
    [Test]
    public void Pump_WhenOneFrameIsEnqueued_DeliversItAndReleasesTheChunkAfterAck()
    {
        using var harness = new LinkPairHarness(new MemoryRental());

        Assert.That(harness.A.Enqueue(FrameOfSize(harness.Pool, 100)), Is.EqualTo(SendResult.Ok));
        Assert.That(harness.A.QueuedFrameCountForTests, Is.EqualTo(1));

        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Ok));
        Assert.That(harness.A.QueuedFrameCountForTests, Is.EqualTo(0));
        Assert.That(harness.AToB.Count, Is.EqualTo(1));
        Assert.That(harness.A.OutstandingChunksForTests, Is.EqualTo(1));

        harness.DeliverAllAToB();

        Assert.That(harness.DeliveredToB, Is.EqualTo(new[] { 100 }));

        Assert.That(harness.PumpB(), Is.EqualTo(RRConverterLinkStatus.Ok));
        Assert.That(harness.BToA.Count, Is.EqualTo(1));

        harness.DeliverAllBToA();

        Assert.That(harness.A.OutstandingChunksForTests, Is.EqualTo(0),
            "an acknowledgement must release the outstanding chunk estimate");
    }

    [Test]
    public void Pump_WhenTheOldestDeliveryIsTooFarBehind_DefersFurtherFramesUntilItIsReleased()
    {
        using var harness = new LinkPairHarness(new MemoryRental(), maxOutstandingIdSpan: 4);

        for (int i = 0; i < 6; i++)
        {
            Assert.That(harness.A.Enqueue(FrameOfSize(harness.Pool, 100)),
                Is.EqualTo(SendResult.Ok));
        }

        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Ok));

        Assert.That(harness.AToB.Count, Is.EqualTo(4),
            "ids 1..4 fit the span; id 5 would be four ids behind the oldest");
        Assert.That(harness.A.QueuedFrameCountForTests, Is.EqualTo(2),
            "frames that would exceed the span stay queued");

        // Acknowledging the oldest delivery shrinks the span and releases one queued frame.
        harness.DeliverPacketWithDeliveryIdAToB(1);
        Assert.That(harness.PumpB(), Is.EqualTo(RRConverterLinkStatus.Ok));
        harness.DeliverAllBToA();

        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Ok));

        Assert.That(harness.A.QueuedFrameCountForTests, Is.EqualTo(1),
            "exactly one frame is scheduled once the oldest id is released");
        Assert.That(harness.A.IsFailedForTests, Is.False);
    }

    [Test]
    public void Pump_WhenTwoFramesAreEnqueued_DeliversBothInOrder()
    {
        using var harness = new LinkPairHarness(new MemoryRental());

        Assert.That(harness.A.Enqueue(FrameOfSize(harness.Pool, 100)), Is.EqualTo(SendResult.Ok));
        Assert.That(harness.A.Enqueue(FrameOfSize(harness.Pool, 200)), Is.EqualTo(SendResult.Ok));

        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Ok));
        Assert.That(harness.AToB.Count, Is.EqualTo(2));

        harness.DeliverAllAToB();

        Assert.That(harness.DeliveredToB, Is.EqualTo(new[] { 100, 200 }));
        Assert.That(harness.B.IsFailedForTests, Is.False);
    }

    [Test]
    public void Deliver_WhenTheFirstFrameIsLost_HoldsTheSecondUntilTheFirstIsRetransmitted()
    {
        using var harness = new LinkPairHarness(new MemoryRental());

        Assert.That(harness.A.Enqueue(FrameOfSize(harness.Pool, 100)), Is.EqualTo(SendResult.Ok));
        Assert.That(harness.A.Enqueue(FrameOfSize(harness.Pool, 200)), Is.EqualTo(SendResult.Ok));
        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Ok));

        Assert.That(harness.AToB.Count, Is.EqualTo(2));

        harness.DropPacketWithDeliveryIdAToB(1);

        harness.DeliverAllAToB();

        Assert.That(harness.DeliveredToB, Is.Empty,
            "the sorter must hold id 2 until id 1 arrives");
        Assert.That(harness.B.IsFailedForTests, Is.False,
            "a missing id is held normally and is not a sort failure");

        harness.Advance(150);
        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Ok));
        harness.DeliverAllAToB();

        Assert.That(harness.DeliveredToB, Is.EqualTo(new[] { 100, 200 }));
        Assert.That(harness.B.IsFailedForTests, Is.False);
    }

    [Test]
    public void Pump_AfterADroppedAck_RetransmitsTheUncorruptedPacket()
    {
        using var harness = new LinkPairHarness(new MemoryRental());

        Assert.That(harness.A.Enqueue(FrameOfSize(harness.Pool, 100)), Is.EqualTo(SendResult.Ok));
        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Ok));

        UnionDataList first = harness.AToB.TakeNext();
        first.PopFirst();
        UnionDataList snapshot = first.Clone(harness.Pool);

        // The peer consumes the clone and mutates it in place. The delivery manager's retained
        // packet must stay untouched; otherwise the retransmission below is corrupt.
        harness.DeliverToB(first);

        harness.Advance(150);
        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Ok));
        Assert.That(harness.AToB.Count, Is.EqualTo(1));

        UnionDataList retransmission = harness.TakeNextAToB();

        Assert.That(retransmission.EqualByContent(snapshot), Is.True,
            "the retransmission must contain exactly the original delivery-managed packet");

        retransmission.Release();
        snapshot.Release();
    }

    [Test]
    public void ProcessIncoming_WhenTheSamePacketIsDeliveredTwice_DeliversItOnce()
    {
        using var harness = new LinkPairHarness(new MemoryRental());

        Assert.That(harness.A.Enqueue(FrameOfSize(harness.Pool, 100)), Is.EqualTo(SendResult.Ok));
        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Ok));

        harness.DuplicateNextAToB();

        Assert.That(harness.AToB.Count, Is.EqualTo(2));

        harness.DeliverAllAToB();

        Assert.That(harness.DeliveredToB, Is.EqualTo(new[] { 100 }));
        Assert.That(harness.B.IsFailedForTests, Is.False);
    }

    [Test]
    public void Deliver_WhenPacketsArriveOutOfOrder_HoldsUntilTheGapIsFilled()
    {
        using var harness = new LinkPairHarness(new MemoryRental());

        Assert.That(harness.A.Enqueue(FrameOfSize(harness.Pool, 100)), Is.EqualTo(SendResult.Ok));
        Assert.That(harness.A.Enqueue(FrameOfSize(harness.Pool, 200)), Is.EqualTo(SendResult.Ok));
        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Ok));

        harness.DeliverPacketWithDeliveryIdAToB(2);

        Assert.That(harness.DeliveredToB, Is.Empty,
            "the later id must be held until the gap is filled");

        harness.DeliverAllAToB();

        Assert.That(harness.DeliveredToB, Is.EqualTo(new[] { 100, 200 }));
        Assert.That(harness.B.IsFailedForTests, Is.False);
    }

    [Test]
    public void Pump_WhenAFrameExceedsTheSingleChunkLimit_FragmentsAndReassembles()
    {
        using var harness = new LinkPairHarness(new MemoryRental());

        Assert.That(harness.A.Enqueue(FrameOfSize(harness.Pool, 300)), Is.EqualTo(SendResult.Ok));
        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Ok));

        Assert.That(harness.AToB.Count, Is.EqualTo(2));
        Assert.That(harness.A.OutstandingChunksForTests, Is.EqualTo(2));

        harness.DeliverAllAToB();

        Assert.That(harness.DeliveredToB, Is.EqualTo(new[] { 300 }));
        Assert.That(harness.B.IsFailedForTests, Is.False);
    }

    [Test]
    public void Pump_WhenTheSendQueueHoldsABurstAboveTheChunkCap_DefersTheRest()
    {
        using var harness = new LinkPairHarness(new MemoryRental());

        for (int i = 0; i < 600; i++)
        {
            Assert.That(harness.A.Enqueue(FrameOfSize(harness.Pool, 100)), Is.EqualTo(SendResult.Ok));
        }

        Assert.That(harness.A.QueuedFrameCountForTests, Is.EqualTo(600));

        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Ok));

        Assert.That(harness.A.OutstandingChunksForTests,
            Is.EqualTo(RRConverterProtocol.MaxOutstandingChunks));
        Assert.That(harness.A.QueuedFrameCountForTests,
            Is.EqualTo(600 - RRConverterProtocol.MaxOutstandingChunks));
        Assert.That(harness.A.DeliveryFailureCountForTests, Is.Zero);
        Assert.That(harness.A.IsFailedForTests, Is.False);

        Assert.That((int)RRConverterProtocol.MaxOutstandingChunks,
            Is.LessThan(RRConverterProtocol.DmDeduplicatorCapacity),
            "the outstanding-chunk cap must stay below the deduplication window");
    }

    [Test]
    public void Pump_WhenARetryBudgetIsExhausted_ReportsADeliveryFailureButStaysOk()
    {
        using var harness = new LinkPairHarness(new MemoryRental());

        Assert.That(harness.A.Enqueue(FrameOfSize(harness.Pool, 100)), Is.EqualTo(SendResult.Ok));
        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Ok));

        harness.DropNextAToB();

        Assert.That(harness.A.OutstandingChunksForTests, Is.EqualTo(1));

        harness.Advance(RRConverterProtocol.DeliveryRetryTimeoutMilliseconds + 1000);
        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Ok));

        Assert.That(harness.A.DeliveryFailureCountForTests, Is.EqualTo(1));
        Assert.That(harness.A.OutstandingChunksForTests, Is.EqualTo(0));
        Assert.That(harness.A.IsFailedForTests, Is.False,
            "a per-delivery failure is not a permanent link failure");
    }

    [Test]
    public void ProcessIncoming_WhenAnIdOlderThanTheStartIdArrives_FailsTheLink()
    {
        using var harness = new LinkPairHarness(new MemoryRental());

        UnionDataList oldPacket = RawSingleChunkPacket(harness.Pool, deliveryId: 0,
            wireChunkId: 1, payloadSize: 16);

        harness.DeliverToB(oldPacket);

        Assert.That(harness.B.IsFailedForTests, Is.True);
        Assert.That(harness.PumpB(), Is.EqualTo(RRConverterLinkStatus.Failed));
        Assert.That(harness.DeliveredToB, Is.Empty);
    }

    [Test]
    public void Pump_WhenAFrameExceedsTheDeliveryMaximum_FailsTheLinkAndRejectsFurtherFrames()
    {
        var memory = new TrackingMemoryRental();
        using var harness = new LinkPairHarness(memory);

        int tooBig = harness.A.DeliveryMaxByteSize + 1;

        Assert.That(harness.A.Enqueue(FrameOfSize(memory.CollectablePool, tooBig)),
            Is.EqualTo(SendResult.Ok));

        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Failed));
        Assert.That(harness.A.IsFailedForTests, Is.True);
        Assert.That(memory.Live, Is.EqualTo(0),
            "the delivery manager releases the rejected frame on every schedule result");
        Assert.That(memory.Errors, Is.Zero);

        UnionDataList rejected = FrameOfSize(memory.CollectablePool, 100);

        Assert.That(harness.A.Enqueue(rejected), Is.EqualTo(SendResult.Error),
            "a failed link must not take ownership of a new frame");
        Assert.That(memory.Live, Is.EqualTo(1));

        rejected.Release();
        Assert.That(memory.Live, Is.EqualTo(0));
        Assert.That(memory.Errors, Is.Zero);
    }

    [Test]
    public void Enqueue_WhenTheSendQueueIsFull_ReturnsBufferOverflowAndLeavesOwnershipWithTheCaller()
    {
        var memory = new TrackingMemoryRental();
        using var harness = new LinkPairHarness(memory);

        for (int i = 0; i < RRConverterProtocol.SendQueueCapacity; i++)
        {
            Assert.That(harness.A.Enqueue(FrameOfSize(memory.CollectablePool, 50)),
                Is.EqualTo(SendResult.Ok));
        }

        Assert.That(harness.A.QueuedFrameCountForTests,
            Is.EqualTo(RRConverterProtocol.SendQueueCapacity));
        Assert.That(memory.Live, Is.EqualTo(RRConverterProtocol.SendQueueCapacity));

        UnionDataList extra = FrameOfSize(memory.CollectablePool, 50);

        Assert.That(harness.A.Enqueue(extra), Is.EqualTo(SendResult.BufferOverflow));
        Assert.That(memory.Live, Is.EqualTo(RRConverterProtocol.SendQueueCapacity + 1));

        extra.Release();

        Assert.That(memory.Live, Is.EqualTo(RRConverterProtocol.SendQueueCapacity),
            "the caller-owned frame is released exactly once");
        Assert.That(memory.Errors, Is.Zero);

        harness.A.Clear();

        Assert.That(memory.Live, Is.EqualTo(0),
            "clearing the link releases every queued frame exactly once");
        Assert.That(memory.Errors, Is.Zero);
    }

    [Test]
    public void Clear_WhenFramesAreQueued_ReleasesThemAndPreventsDelivery()
    {
        var memory = new TrackingMemoryRental();
        using var harness = new LinkPairHarness(memory);

        Assert.That(harness.A.Enqueue(FrameOfSize(memory.CollectablePool, 100)),
            Is.EqualTo(SendResult.Ok));
        Assert.That(harness.A.Enqueue(FrameOfSize(memory.CollectablePool, 200)),
            Is.EqualTo(SendResult.Ok));
        Assert.That(memory.Live, Is.EqualTo(2));

        harness.A.Clear();

        Assert.That(memory.Live, Is.EqualTo(0));
        Assert.That(memory.Errors, Is.Zero);
        Assert.That(harness.A.QueuedFrameCountForTests, Is.EqualTo(0));
        Assert.That(harness.A.Pump(harness.Now, harness.AToB),
            Is.EqualTo(RRConverterLinkStatus.Failed));
        Assert.That(harness.AToB.Count, Is.EqualTo(0));
        Assert.That(harness.DeliveredToB, Is.Empty);

        UnionDataList afterClear = FrameOfSize(memory.CollectablePool, 100);

        Assert.That(harness.A.Enqueue(afterClear), Is.EqualTo(SendResult.Error));
        Assert.That(memory.Live, Is.EqualTo(1));

        afterClear.Release();
        Assert.That(memory.Live, Is.EqualTo(0));
        Assert.That(memory.Errors, Is.Zero);
    }

    [Test]
    public void ProcessIncoming_WhenAPacketIsMalformed_DropsItAndKeepsDelivering()
    {
        using var harness = new LinkPairHarness(new MemoryRental());

        Assert.That(harness.A.Enqueue(FrameOfSize(harness.Pool, 100)), Is.EqualTo(SendResult.Ok));
        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Ok));

        UnionDataList malformed = harness.Pool.Acquire<UnionDataList>();
        malformed.PutLast(new UnionData(true));
        malformed.PutLast(new UnionData((byte)0));

        harness.DeliverToB(malformed);

        Assert.That(harness.B.IsFailedForTests, Is.False);

        harness.DeliverAllAToB();

        Assert.That(harness.DeliveredToB, Is.EqualTo(new[] { 100 }));
        Assert.That(harness.B.IsFailedForTests, Is.False);
    }

    [Test]
    public void Pump_WhenAFrameEqualsTheOuterMaximum_DeliversIt()
    {
        const int innerMax = 256;
        int dmMax = RRConverterProtocol.DmMessageMaxByteSize(innerMax);
        int outerMax = RRConverterProtocol.OuterMessageMaxByteSize(innerMax);

        using var harness = new LinkPairHarness(new MemoryRental(), dmMax);

        Assert.That(outerMax, Is.LessThanOrEqualTo(harness.A.DeliveryMaxByteSize));

        Assert.That(harness.A.Enqueue(FrameOfSize(harness.Pool, outerMax)),
            Is.EqualTo(SendResult.Ok));

        Assert.That(harness.PumpA(), Is.EqualTo(RRConverterLinkStatus.Ok));
        Assert.That(harness.A.OutstandingChunksForTests,
            Is.LessThanOrEqualTo(RRConverterProtocol.MaxOutstandingChunks));

        harness.DeliverAllAToB();

        Assert.That(harness.DeliveredToB, Is.EqualTo(new[] { outerMax }));
        Assert.That(harness.B.IsFailedForTests, Is.False);
    }

    /// <summary>
    /// Builds a user frame with an array payload plus trailing booleans whose serialized size is
    /// exactly <paramref name="totalSize"/>.
    /// </summary>
    private static UnionDataList FrameOfSize(ICollectablePool pool, int totalSize)
    {
        for (int bools = 0; bools <= 6; bools++)
        {
            for (int varint = 1; varint <= 5; varint++)
            {
                int payload = totalSize - 2 - varint - (2 * bools);

                if (payload < 0 || ZigZagVarIntSerializer.GetIntEncodedSize(payload) != varint)
                {
                    continue;
                }

                UnionDataList frame = pool.Acquire<UnionDataList>();
                frame.PutLast(new UnionData(new MultiRefByteArray(new byte[payload])));

                for (int i = 0; i < bools; i++)
                {
                    frame.PutLast(new UnionData(true));
                }

                Assert.That(frame.GetDataSize(), Is.EqualTo(totalSize));
                return frame;
            }
        }

        Assert.Fail("Cannot build a frame of exactly " + totalSize + " bytes.");
        return null!;
    }

    private static UnionDataList RawSingleChunkPacket(ICollectablePool pool, ushort deliveryId,
        ushort wireChunkId, int payloadSize)
    {
        UnionDataList packet = pool.Acquire<UnionDataList>();
        packet.PutLast(new UnionData(true));
        packet.PutLast(new UnionData(wireChunkId));
        packet.PutLast(new UnionData((byte)1));
        packet.PutLast(new UnionData(deliveryId));
        packet.PutLast(new UnionData(new MultiRefByteArray(new byte[payloadSize])));
        return packet;
    }
}
