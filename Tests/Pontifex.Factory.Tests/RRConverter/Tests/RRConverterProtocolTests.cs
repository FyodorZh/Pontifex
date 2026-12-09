using System;
using System.Collections.Generic;
using Actuarius.Collections;
using Actuarius.Memory;
using NUnit.Framework;
using Pontifex.Converters;
using Pontifex.Delivery;
using Pontifex.RR.Reliable;
using Pontifex.Utils;

namespace Pontifex.Factory.Tests.RRConverter;

[TestFixture]
[Category("Factory.RRConverter")]
public sealed class RRConverterProtocolTests
{
    private static readonly DateTime T0 = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly List<UnionDataList> _frames = new();

    [TearDown]
    public void TearDown()
    {
        foreach (UnionDataList frame in _frames)
        {
            frame.Release();
        }

        _frames.Clear();
    }

    private static ICollectablePool Pool => MemoryRental.Shared.CollectablePool;

    private UnionDataList Track(UnionDataList frame)
    {
        _frames.Add(frame);
        return frame;
    }

    private static UnionDataList Acquire()
    {
        return MemoryRental.Shared.CollectablePool.Acquire<UnionDataList>();
    }

    private UnionDataList RawControlPrefix(short version, string name, RRConverterControlKind kind)
    {
        UnionDataList frame = Track(Acquire());
        frame.PutLast(new UnionData(version));
        frame.PutLast(new UnionData(new MultiRefByteArray(System.Text.Encoding.UTF8.GetBytes(name))));
        frame.PutLast(new UnionData((byte)kind));
        return frame;
    }

    [Test]
    public void IsDmPacket_DeliveryManagedPacketAndControlFrame_AreDistinguishedByTheFirstElementType()
    {
        UnionDataList dmPacket = Track(Acquire());
        dmPacket.PutLast(new UnionData(true));
        dmPacket.PutLast(new UnionData((ushort)7));

        UnionDataList control = Track(RRConverterProtocol.BuildPoll(Pool));

        UnionDataList empty = Track(Acquire());

        UnionDataList byteFirst = Track(Acquire());
        byteFirst.PutLast(new UnionData((byte)1));

        Assert.That(RRConverterProtocol.IsDmPacket(dmPacket), Is.True);
        Assert.That(RRConverterProtocol.IsDmPacket(control), Is.False);
        Assert.That(RRConverterProtocol.IsDmPacket(empty), Is.False);
        Assert.That(RRConverterProtocol.IsDmPacket(byteFirst), Is.False);
        Assert.That(RRConverterProtocol.IsDmPacket(null!), Is.False);
    }

    [Test]
    public void HandshakeRequest_RoundTrip_RestoresKindVersionNameMaximumAndTtl()
    {
        UnionDataList frame = Track(RRConverterProtocol.BuildHandshakeRequest(Pool, 123456, 9876));

        Assert.That(RRConverterProtocol.TryParseControl(frame, out RRConverterControlKind kind,
            out short version, out string name), Is.True);
        Assert.That(kind, Is.EqualTo(RRConverterControlKind.HandshakeRequest));
        Assert.That(version, Is.EqualTo(RRConverterProtocol.Version));
        Assert.That(name, Is.EqualTo(RRConverterProtocol.Name));

        Assert.That(RRConverterProtocol.TryParseHandshakeRequest(frame, out int outerMax,
            out int requestTtlMs), Is.True);
        Assert.That(outerMax, Is.EqualTo(123456));
        Assert.That(requestTtlMs, Is.EqualTo(9876));
    }

    [Test]
    public void HandshakeAccepted_RoundTrip_RestoresKindVersionNameAndMaximum()
    {
        UnionDataList frame = Track(RRConverterProtocol.BuildHandshakeAccepted(Pool, 4242));

        Assert.That(RRConverterProtocol.TryParseControl(frame, out RRConverterControlKind kind,
            out short version, out string name), Is.True);
        Assert.That(kind, Is.EqualTo(RRConverterControlKind.HandshakeAccepted));
        Assert.That(version, Is.EqualTo(RRConverterProtocol.Version));
        Assert.That(name, Is.EqualTo(RRConverterProtocol.Name));

        Assert.That(RRConverterProtocol.TryParseHandshakeAccepted(frame, out int outerMax), Is.True);
        Assert.That(outerMax, Is.EqualTo(4242));
    }

    [Test]
    public void HandshakeReject_RoundTrip_RestoresTheText()
    {
        UnionDataList frame = Track(RRConverterProtocol.BuildHandshakeReject(Pool, "version mismatch"));

        Assert.That(RRConverterProtocol.TryParseControl(frame, out RRConverterControlKind kind,
            out _, out _), Is.True);
        Assert.That(kind, Is.EqualTo(RRConverterControlKind.HandshakeReject));

        Assert.That(RRConverterProtocol.TryParseHandshakeReject(frame, out string? text), Is.True);
        Assert.That(text, Is.EqualTo("version mismatch"));
    }

    [Test]
    public void HandshakeReject_WithNullText_RoundTripsAsNull()
    {
        UnionDataList frame = Track(RRConverterProtocol.BuildHandshakeReject(Pool, null));

        Assert.That(frame.Elements[3].Type, Is.EqualTo(UnionDataType.NullArray));
        Assert.That(RRConverterProtocol.TryParseHandshakeReject(frame, out string? text), Is.True);
        Assert.That(text, Is.Null);
    }

    [Test]
    public void Poll_RoundTrip_CarriesNoPayload()
    {
        UnionDataList frame = Track(RRConverterProtocol.BuildPoll(Pool));

        Assert.That(frame.Elements, Has.Count.EqualTo(3));
        Assert.That(RRConverterProtocol.TryParseControl(frame, out RRConverterControlKind kind,
            out short version, out string name), Is.True);
        Assert.That(kind, Is.EqualTo(RRConverterControlKind.Poll));
        Assert.That(version, Is.EqualTo(RRConverterProtocol.Version));
        Assert.That(name, Is.EqualTo(RRConverterProtocol.Name));
        Assert.That(RRConverterProtocol.TryParsePoll(frame), Is.True);
    }

    [Test]
    public void BuildHandshakeRequest_WithNonPositiveMaximum_Throws()
    {
        Assert.That(() => RRConverterProtocol.BuildHandshakeRequest(Pool, 0, 1000),
            Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => RRConverterProtocol.BuildHandshakeRequest(Pool, -1, 1000),
            Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void BuildHandshakeRequest_WithNonPositiveRequestTtl_Throws()
    {
        Assert.That(() => RRConverterProtocol.BuildHandshakeRequest(Pool, 1024, 0),
            Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => RRConverterProtocol.BuildHandshakeRequest(Pool, 1024, -5),
            Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void BuildHandshakeAccepted_WithNonPositiveMaximum_Throws()
    {
        Assert.That(() => RRConverterProtocol.BuildHandshakeAccepted(Pool, 0),
            Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => RRConverterProtocol.BuildHandshakeAccepted(Pool, -1),
            Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void Parsers_WithNonPositiveNumericValues_ParseSuccessfully()
    {
        UnionDataList request = RawControlPrefix(RRConverterProtocol.Version, RRConverterProtocol.Name,
            RRConverterControlKind.HandshakeRequest);
        request.PutLast(new UnionData(0));
        request.PutLast(new UnionData(-1));

        Assert.That(RRConverterProtocol.TryParseHandshakeRequest(request, out int outerMax,
            out int requestTtlMs), Is.True);
        Assert.That(outerMax, Is.EqualTo(0));
        Assert.That(requestTtlMs, Is.EqualTo(-1));

        UnionDataList accepted = RawControlPrefix(RRConverterProtocol.Version, RRConverterProtocol.Name,
            RRConverterControlKind.HandshakeAccepted);
        accepted.PutLast(new UnionData(0));

        Assert.That(RRConverterProtocol.TryParseHandshakeAccepted(accepted, out int acceptedMax), Is.True);
        Assert.That(acceptedMax, Is.EqualTo(0));
    }

    [Test]
    public void TryParseControl_WithFewerThanThreeElements_ReturnsFalse()
    {
        UnionDataList frame = Track(Acquire());
        frame.PutLast(new UnionData(RRConverterProtocol.Version));
        frame.PutLast(new UnionData(new MultiRefByteArray(new byte[] { 1 })));

        Assert.That(RRConverterProtocol.TryParseControl(frame, out _, out _, out _), Is.False);
    }

    [Test]
    public void TryParseControl_WithDeliveryManagedFirstElement_ReturnsFalse()
    {
        UnionDataList frame = Track(Acquire());
        frame.PutLast(new UnionData(true));
        frame.PutLast(new UnionData(new MultiRefByteArray(new byte[] { 1 })));
        frame.PutLast(new UnionData((byte)RRConverterControlKind.Poll));

        Assert.That(RRConverterProtocol.TryParseControl(frame, out _, out _, out _), Is.False);
    }

    [Test]
    public void TryParseControl_WithWrongPrefixElementTypes_ReturnsFalse()
    {
        UnionDataList wrongNameType = Track(Acquire());
        wrongNameType.PutLast(new UnionData(RRConverterProtocol.Version));
        wrongNameType.PutLast(new UnionData(5));
        wrongNameType.PutLast(new UnionData((byte)RRConverterControlKind.Poll));

        Assert.That(RRConverterProtocol.TryParseControl(wrongNameType, out _, out _, out _), Is.False);

        UnionDataList wrongKindType = Track(Acquire());
        wrongKindType.PutLast(new UnionData(RRConverterProtocol.Version));
        wrongKindType.PutLast(new UnionData(new MultiRefByteArray(new byte[] { 1 })));
        wrongKindType.PutLast(new UnionData(3));

        Assert.That(RRConverterProtocol.TryParseControl(wrongKindType, out _, out _, out _), Is.False);
    }

    [Test]
    public void TryParseControl_WithForeignVersionAndName_ParsesSuccessfullyAndTheCallerCompares()
    {
        UnionDataList frame = RawControlPrefix(7, "foreign", RRConverterControlKind.HandshakeRequest);
        frame.PutLast(new UnionData(1024));
        frame.PutLast(new UnionData(2000));

        Assert.That(RRConverterProtocol.TryParseControl(frame, out RRConverterControlKind kind,
            out short version, out string name), Is.True);
        Assert.That(kind, Is.EqualTo(RRConverterControlKind.HandshakeRequest));
        Assert.That(version, Is.EqualTo(7));
        Assert.That(name, Is.EqualTo("foreign"));
        Assert.That(version, Is.Not.EqualTo(RRConverterProtocol.Version));
        Assert.That(name, Is.Not.EqualTo(RRConverterProtocol.Name));

        Assert.That(RRConverterProtocol.TryParseHandshakeRequest(frame, out int outerMax,
            out int requestTtlMs), Is.True);
        Assert.That(outerMax, Is.EqualTo(1024));
        Assert.That(requestTtlMs, Is.EqualTo(2000));
    }

    [Test]
    public void TryParseHandshakeRequest_WithWrongElementCount_ReturnsFalse()
    {
        UnionDataList frame = RawControlPrefix(RRConverterProtocol.Version, RRConverterProtocol.Name,
            RRConverterControlKind.HandshakeRequest);
        frame.PutLast(new UnionData(1024));

        Assert.That(RRConverterProtocol.TryParseHandshakeRequest(frame, out _, out _), Is.False);
        Assert.That(RRConverterProtocol.TryParseControl(frame, out _, out _, out _), Is.True);
    }

    [Test]
    public void TryParseHandshakeRequest_WithWrongElementType_ReturnsFalse()
    {
        UnionDataList frame = RawControlPrefix(RRConverterProtocol.Version, RRConverterProtocol.Name,
            RRConverterControlKind.HandshakeRequest);
        frame.PutLast(new UnionData((byte)1));
        frame.PutLast(new UnionData(2000));

        Assert.That(RRConverterProtocol.TryParseHandshakeRequest(frame, out _, out _), Is.False);
    }

    [Test]
    public void TryParseHandshakeAccepted_WithWrongElementType_ReturnsFalse()
    {
        UnionDataList frame = RawControlPrefix(RRConverterProtocol.Version, RRConverterProtocol.Name,
            RRConverterControlKind.HandshakeAccepted);
        frame.PutLast(new UnionData(new MultiRefByteArray(new byte[] { 1 })));

        Assert.That(RRConverterProtocol.TryParseHandshakeAccepted(frame, out _), Is.False);
    }

    [Test]
    public void TryParseHandshakeAccepted_WithWrongElementCount_ReturnsFalse()
    {
        UnionDataList frame = Track(RRConverterProtocol.BuildHandshakeAccepted(Pool, 1024));
        frame.PutLast(new UnionData(1));

        Assert.That(RRConverterProtocol.TryParseHandshakeAccepted(frame, out _), Is.False);
    }

    [Test]
    public void TryParseHandshakeReject_WithNonTextElement_ReturnsFalse()
    {
        UnionDataList frame = RawControlPrefix(RRConverterProtocol.Version, RRConverterProtocol.Name,
            RRConverterControlKind.HandshakeReject);
        frame.PutLast(new UnionData(1));

        Assert.That(RRConverterProtocol.TryParseHandshakeReject(frame, out _), Is.False);
    }

    [Test]
    public void TryParsePoll_WithExtraElement_ReturnsFalse()
    {
        UnionDataList frame = Track(RRConverterProtocol.BuildPoll(Pool));
        frame.PutLast(new UnionData((byte)0));

        Assert.That(RRConverterProtocol.TryParsePoll(frame), Is.False);
    }

    [Test]
    public void DmMessageMaxByteSize_ReturnsFiveBytesBelowTheInnerMaximum()
    {
        Assert.That(RRConverterProtocol.DmMessageMaxByteSize(64), Is.EqualTo(59));
        Assert.That(RRConverterProtocol.DmMessageMaxByteSize(256), Is.EqualTo(251));
        Assert.That(RRConverterProtocol.DmMessageMaxByteSize(1000), Is.EqualTo(995));
    }

    [Test]
    public void DmMessageMaxByteSize_BelowTheSupportedMinimum_Throws()
    {
        Assert.That(() => RRConverterProtocol.DmMessageMaxByteSize(63),
            Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => RRConverterProtocol.DmMessageMaxByteSize(0),
            Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(RRConverterProtocol.DmMessageMaxByteSize(64), Is.EqualTo(59));
    }

    [TestCase(64)]
    [TestCase(256)]
    [TestCase(4096)]
    public void OuterMessageMaxByteSize_LeavesExactlyTheLargestReliableHeaderAndTheCountVarint(int innerMax)
    {
        DeliveryManager dm = new(RRConverterProtocol.DmMessageMaxByteSize(innerMax),
            MemoryRental.Shared.ByteArraysPool, MemoryRental.Shared.CollectablePool);

        try
        {
            int outer = RRConverterProtocol.OuterMessageMaxByteSize(innerMax);

            Assert.That(outer, Is.GreaterThanOrEqualTo(1));
            Assert.That(outer + RRReliableFrame.MaxOverheadBytes + 1,
                Is.EqualTo(dm.DeliveryMaxByteSize));
            Assert.That(outer + RRReliableFrame.MaxOverheadBytes + 1,
                Is.LessThanOrEqualTo(dm.DeliveryMaxByteSize));
        }
        finally
        {
            dm.Clear();
        }
    }

    [TestCase(64)]
    [TestCase(256)]
    [TestCase(4096)]
    public void DeliveryManager_AtTheDeliveryMaximum_AcceptsAndOneByteAboveIsTooBig(int innerMax)
    {
        DeliveryManager dm = new(RRConverterProtocol.DmMessageMaxByteSize(innerMax),
            MemoryRental.Shared.ByteArraysPool, MemoryRental.Shared.CollectablePool);

        try
        {
            int deliveryMax = dm.DeliveryMaxByteSize;

            Assert.That(dm.ScheduleDelivery(FrameOfSize(deliveryMax), out _),
                Is.EqualTo(SendResult.Ok));
            Assert.That(dm.ScheduleDelivery(FrameOfSize(deliveryMax + 1), out _),
                Is.EqualTo(SendResult.MessageTooBig));
        }
        finally
        {
            dm.Clear();
        }
    }

    [TestCase(64)]
    [TestCase(256)]
    [TestCase(1024)]
    public void ProcessOutgoing_EveryEmittedPacket_FitsTheInnerMaximum(int innerMax)
    {
        int dmMax = RRConverterProtocol.DmMessageMaxByteSize(innerMax);
        int singleChunkLimit = dmMax - 10;

        List<int> singleChunkPackets = EmitPacketSizes(innerMax, singleChunkLimit);
        List<int> multiChunkPackets = EmitPacketSizes(innerMax, singleChunkLimit + 1);

        Assert.That(singleChunkPackets, Has.Count.EqualTo(1),
            "a frame at the single-chunk limit must stay in one packet");
        Assert.That(multiChunkPackets, Has.Count.EqualTo(2),
            "a frame one byte above the single-chunk limit must split; the first chunk is full");

        foreach (int size in singleChunkPackets)
        {
            Assert.That(size, Is.LessThanOrEqualTo(innerMax));
        }

        foreach (int size in multiChunkPackets)
        {
            Assert.That(size, Is.LessThanOrEqualTo(innerMax));
        }
    }

    [TestCase(10000, 10000, 5000)]
    [TestCase(20000, 20000, 5000)]
    [TestCase(8000, 8000, 4000)]
    [TestCase(200, 200, 100)]
    [TestCase(1, 1, 1)]
    [TestCase(2, 1, 1)]
    [TestCase(10000, 2000, 1000)]
    [TestCase(2000, 10000, 1000)]
    public void HoldMilliseconds_ClampsHalfOfTheSmallerTtl(int clientTtlMs, int serverTtlMs,
        int expected)
    {
        Assert.That(RRConverterProtocol.HoldMilliseconds(clientTtlMs, serverTtlMs),
            Is.EqualTo(expected));
    }

    [Test]
    public void HoldMilliseconds_WithNonPositiveTtl_Throws()
    {
        Assert.That(() => RRConverterProtocol.HoldMilliseconds(0, 1000),
            Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => RRConverterProtocol.HoldMilliseconds(1000, 0),
            Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => RRConverterProtocol.HoldMilliseconds(-1, -1),
            Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void HandshakeRetryAndTimeout_ArePositiveAndOrdered()
    {
        Assert.That(RRConverterProtocol.HandshakeRetryMilliseconds, Is.GreaterThan(0));
        Assert.That(RRConverterProtocol.HandshakeTimeoutMilliseconds, Is.GreaterThan(0));
        Assert.That(RRConverterProtocol.HandshakeTimeoutMilliseconds,
            Is.GreaterThan(RRConverterProtocol.HandshakeRetryMilliseconds));
    }

    [Test]
    public void OuterMessageMaxByteSize_BelowTheSupportedInnerMinimum_Throws()
    {
        Assert.That(() => RRConverterProtocol.OuterMessageMaxByteSize(0),
            Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => RRConverterProtocol.OuterMessageMaxByteSize(63),
            Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(RRConverterProtocol.OuterMessageMaxByteSize(64), Is.GreaterThanOrEqualTo(1));
    }

    [Test]
    public void OuterMessageMaxByteSize_WhenTheResultWouldBeBelowOne_Throws()
    {
        // The result-below-one guard is defensive: the smallest supported inner maximum already
        // yields a result far above one, so an input that would produce a smaller result is
        // refused by the inner-minimum check first. The contract is that no input yields a result
        // below one, and every such input throws instead of returning a non-positive maximum.
        foreach (int innerMax in new[] { int.MinValue, -1, 0, 1, 63 })
        {
            Assert.That(() => RRConverterProtocol.OuterMessageMaxByteSize(innerMax),
                Throws.TypeOf<ArgumentOutOfRangeException>(), "inner maximum " + innerMax);
        }

        Assert.That(RRConverterProtocol.OuterMessageMaxByteSize(64), Is.GreaterThan(1));
    }

    private static List<int> EmitPacketSizes(int innerMax, int frameSize)
    {
        DeliveryManager dm = new(RRConverterProtocol.DmMessageMaxByteSize(innerMax),
            MemoryRental.Shared.ByteArraysPool, MemoryRental.Shared.CollectablePool);

        try
        {
            Assert.That(dm.ScheduleDelivery(FrameOfSize(frameSize), out _), Is.EqualTo(SendResult.Ok));

            var sizes = new List<int>();
            dm.ProcessOutgoing(new RetryDeliveryScheduler(TimeSpan.FromSeconds(30)), T0,
                new ConsumerDelegate<UnionDataList>(packet =>
                {
                    sizes.Add(packet.GetDataSize());
                    packet.Release();
                    return true;
                }));
            return sizes;
        }
        finally
        {
            dm.Clear();
        }
    }

    /// <summary>
    /// Builds a frame with an array payload plus trailing booleans whose serialized size is exactly
    /// <paramref name="totalSize"/>.
    /// </summary>
    private static UnionDataList FrameOfSize(int totalSize)
    {
        // Layout: one element-count varint byte, one array element (type byte, length varint,
        // payload), and zero or more two-byte boolean elements.
        for (int bools = 0; bools <= 6; bools++)
        {
            for (int varint = 1; varint <= 5; varint++)
            {
                int payload = totalSize - 2 - varint - (2 * bools);

                if (payload < 0 ||
                    ZigZagVarIntSerializer.GetIntEncodedSize(payload) != varint)
                {
                    continue;
                }

                UnionDataList frame = Acquire();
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
}
