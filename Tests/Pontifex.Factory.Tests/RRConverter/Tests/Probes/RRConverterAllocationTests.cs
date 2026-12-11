using System;
using System.Collections.Generic;
using Actuarius.Collections;
using Actuarius.Memory;
using Pontifex.Converters;
using Pontifex.Factory.Tests.RRConverter.Harness;
using Pontifex.RR.Reliable;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.Factory.Tests.RRConverter;

/// <summary>
/// Allocation probes for the converter-owned path. The probes drive <see cref="RRConverterLink"/>
/// and the client and server wrappers' manual pumps directly on the test thread, so the reused
/// reliable core's callback and dispatch threads are never part of a measurement. The fake
/// network's thread recording is disabled so harness allocations do not enter the ceiling.
/// </summary>
/// <remarks>
/// <para>
/// The measured paths necessarily enter the delivery manager, the sorter, the inner unreliable
/// transport, and the per-emission clone, so they are gated by an absolute per-segment ceiling.
/// The idle pumps do no delivery-manager work and are gated at exactly zero.
/// </para>
/// <para>
/// The committed ceiling started at 4096 bytes per segment. The first measured Release run
/// reported 584 bytes for the client delivery-report segment, 953 for the server delivery-report
/// segment, 592 for the client keepalive segment, 831 for the server keepalive segment, 1531 for
/// the client small-data segment, 622 for the server small-data segment, and 1712 for the
/// two-link steady-state segment. The largest measured value is 1712 bytes for the steady-state
/// segment, so the committed ceiling became <c>min(4096, ceil(1712 * 1.25)) = 2140</c> bytes per
/// segment. The 25 percent headroom covers run-to-run pool and list capacity variance; starting
/// from 4096 kept the first run honest before a measured bound existed.
/// </para>
/// <para>
/// Under <c>DEBUG</c> the probes only assert that a measurement is non-negative and attach it to
/// the assertion message, so the solution-wide Debug run stays deterministic. Under <c>Release</c>
/// the probes assert the zero idle gate and the absolute ceiling; the strict run is
/// <c>-c Release</c> with the allocation facet filter.
/// </para>
/// </remarks>
[TestFixture]
[Category("Factory.RRConverter")]
[Category("Factory.RRConverter.Allocation")]
public sealed class RRConverterAllocationTests
{
    private const int ClientRequestTtlMilliseconds = 1000;
    private const int ServerResponseTtlMilliseconds = 5000;
    private const int SmallPayloadSize = 32;
    private const int WarmUpIterations = 1000;
    private const int MeasuredIterations = 100;
    private const int IdlePumpIterations = 100;
    private const int SteadyWarmUpSegments = 1000;
    private const int SteadySegments = 10000;
    private const int BurstFrameCount = 600;
    private const int LargeFrameSize = 4096;

    /// <summary>
    /// The absolute per-segment allocation ceiling committed by the allocation probes. It started
    /// at 4096 bytes and was replaced with <c>min(4096, ceil(measured * 1.25))</c> of the largest
    /// measured gated segment (1712 bytes), which is 2140 bytes.
    /// </summary>
    private const long SegmentByteCeiling = 2140;

    private static readonly DateTime FixedNow =
        new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    public void IdleClientPump_WithHeldPollAndEmptyQueues_AllocatesNothing()
    {
        using var probe = new ClientProbe();
        probe.AcceptHandshake();

        Assert.That(probe.Client.OutstandingPollCountForTests, Is.EqualTo(1),
            "the idle client keeps exactly one poll outstanding");
        Assert.That(probe.Client.InFlightSegmentCountForTests, Is.Zero);
        Assert.That(probe.Scripted.HeldPollCount, Is.EqualTo(1),
            "the scripted server holds the single poll");
        Assert.That(probe.Scripted.DataSegmentCount, Is.Zero,
            "the idle client has no data segment in flight");

        long measured = MeasureRepeated(IdlePumpIterations, probe.Client.PumpForTests);

        Assert.That(probe.Scripted.DataSegmentCount, Is.Zero,
            "the idle client must not emit data segments");
        Assert.That(probe.Network.ClientPollCount, Is.EqualTo(1),
            "the idle client must not replace its held poll");
        Assert.That(probe.Client.InFlightSegmentCountForTests, Is.Zero);
        Assert.That(probe.Client.OutstandingPollCountForTests, Is.EqualTo(1));

        Report("idle client pump", measured, IdlePumpIterations);
        AssertIdleAllocation(measured);
    }

    [Test]
    public void IdleServerPump_WithHeldPollSessionAndEmptyQueues_AllocatesNothing()
    {
        using var probe = new ServerProbe();
        probe.AcceptHandshake();
        probe.Client.SendPoll();
        probe.Server.PumpForTests();

        Assert.That(probe.Server.SessionCountForTests, Is.EqualTo(1),
            "the idle server gate requires one live session with a held poll");

        int responsesBefore = probe.Client.TotalResponseMessages;

        long measured = MeasureRepeated(IdlePumpIterations, probe.Server.PumpForTests);

        Assert.That(probe.Client.TotalResponseMessages, Is.EqualTo(responsesBefore),
            "nothing is sent while the hold deadline is not due");

        Report("idle server pump", measured, IdlePumpIterations);
        AssertIdleAllocation(measured);
    }

    [Test]
    public void DeliveryReportInboundSegment_ClientPump_StaysUnderCeiling()
    {
        using var probe = new ClientProbe();
        probe.AcceptHandshake();

        Action prepare = () =>
        {
            probe.Scripted.RawResponseNext = BuildDeliveryReport(probe.ScriptedPool, 1, 0);
            probe.Scripted.ReleaseHeldPoll();
        };

        PrepareAndWarmUp(prepare, probe.Client.PumpForTests);

        long measured = MeasurePerSegment(MeasuredIterations, prepare,
            probe.Client.PumpForTests);

        Report("client delivery-report segment", measured, MeasuredIterations);
        AssertSegmentAllocation(measured, "client delivery-report segment");
    }

    [Test]
    public void DeliveryReportInboundSegment_ServerPump_StaysUnderCeiling()
    {
        using var probe = new ServerProbe();
        probe.AcceptHandshake();

        Action prepare = () =>
            probe.Client.SendRawFrame(BuildDeliveryReport(probe.ClientPool, 1, 0));

        PrepareAndWarmUp(prepare, probe.Server.PumpForTests);

        long measured = MeasurePerSegment(MeasuredIterations, prepare,
            probe.Server.PumpForTests);

        Report("server delivery-report segment", measured, MeasuredIterations);
        AssertSegmentAllocation(measured, "server delivery-report segment");
    }

    [Test]
    public void KeepaliveInboundSegment_ClientPump_StaysUnderCeiling()
    {
        using var probe = new ClientProbe();
        probe.AcceptHandshake();

        Action prepare = probe.Scripted.ReleaseHeldPoll;

        PrepareAndWarmUp(prepare, probe.Client.PumpForTests);

        long measured = MeasurePerSegment(MeasuredIterations, prepare,
            probe.Client.PumpForTests);

        Report("client keepalive segment", measured, MeasuredIterations);
        AssertSegmentAllocation(measured, "client keepalive segment");
    }

    [Test]
    public void KeepaliveInboundSegment_ServerPump_StaysUnderCeiling()
    {
        using var probe = new ServerProbe();
        probe.AcceptHandshake();

        Action prepare = () =>
        {
            probe.Client.SendPoll();
            probe.Server.PumpForTests();
            probe.Network.Advance(probe.HoldMilliseconds);
        };

        PrepareAndWarmUp(prepare, probe.Server.PumpForTests);

        long measured = MeasurePerSegment(MeasuredIterations, prepare,
            probe.Server.PumpForTests);

        Report("server keepalive segment", measured, MeasuredIterations);
        AssertSegmentAllocation(measured, "server keepalive segment");
    }

    [Test]
    public void SmallDataSegment_ClientPump_StaysUnderCeiling()
    {
        using var probe = new ClientProbe();
        probe.AcceptHandshake();

        Action prepare = () =>
        {
            probe.Client.PumpForTests();
            UnionDataList frame = probe.FrameOfSize(SmallPayloadSize);
            Assert.That(probe.Client.Request(frame, new RecordingRRReliableRequestHandler()),
                Is.EqualTo(SendResult.Ok));
        };

        PrepareAndWarmUp(prepare, probe.Client.PumpForTests);

        long measured = MeasurePerSegment(MeasuredIterations, prepare,
            probe.Client.PumpForTests);

        Report("client small-data segment", measured, MeasuredIterations);
        AssertSegmentAllocation(measured, "client small-data segment");
    }

    [Test]
    public void SmallDataSegment_ServerPump_StaysUnderCeiling()
    {
        using var probe = new ServerProbe();
        probe.Handler.HoldResponses = true;
        probe.AcceptHandshake();

        int requestId = 0;

        Action prepare = () =>
        {
            requestId++;
            probe.Client.PumpAndSend();
            probe.Server.PumpForTests();
            probe.Client.SendOuterRequest((ushort)requestId, SmallPayloadSize);
        };

        PrepareAndWarmUp(prepare, probe.Server.PumpForTests);

        long measured = MeasurePerSegment(MeasuredIterations, prepare,
            probe.Server.PumpForTests);

        Report("server small-data segment", measured, MeasuredIterations);
        AssertSegmentAllocation(measured, "server small-data segment");
    }

    [Test]
    public void SteadyStateSmallPayload_TwoLinkPair_StaysUnderCeiling()
    {
        var memory = new MemoryRental();
        using var pair = new LinkPairProbe(memory);

        for (int i = 0; i < SteadyWarmUpSegments; i++)
        {
            pair.RunSegment(SmallPayloadSize);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();

        for (int i = 0; i < SteadySegments; i++)
        {
            pair.RunSegment(SmallPayloadSize);
        }

        long total = GC.GetAllocatedBytesForCurrentThread() - before;
        long measured = total / SteadySegments;

        TestContext.Progress.WriteLine(
            $"steady-state segment: {total} bytes for {SteadySegments} segments " +
            $"({measured} bytes per segment)");

        Assert.That(pair.DeliveredCount, Is.EqualTo(SteadyWarmUpSegments + SteadySegments),
            "every steady-state segment must be delivered");
        Assert.That(pair.Source.OutstandingChunksForTests, Is.Zero,
            "the delivery reports must bound the in-flight window");
        Assert.That(pair.Source.IsFailedForTests, Is.False);
        Assert.That(pair.Target.IsFailedForTests, Is.False);
        AssertSegmentAllocation(measured, "steady-state segment");
    }

    [Test]
    public void BurstAboveMaxOutstandingChunks_DefersSchedulingWithoutOverflow()
    {
        var memory = new MemoryRental();
        var sourceSink = new CountingSink();
        var targetSink = new CountingSink();
        var source = new RRConverterLink(memory, VoidLogger.Instance,
            RRConverterProtocol.DmMessageMaxByteSize(FakeRRUnreliableNetwork.MessageMaxByteSize),
            sourceSink.Consume);
        var target = new RRConverterLink(memory, VoidLogger.Instance,
            RRConverterProtocol.DmMessageMaxByteSize(FakeRRUnreliableNetwork.MessageMaxByteSize),
            targetSink.Consume);
        var emitted = new PacketQueue();

        try
        {
            for (int i = 0; i < BurstFrameCount; i++)
            {
                Assert.That(source.Enqueue(FrameOfSize(memory, SmallPayloadSize)),
                    Is.EqualTo(SendResult.Ok));
            }

            Assert.That(source.Pump(FixedNow, emitted), Is.EqualTo(RRConverterLinkStatus.Ok));

            Assert.That(source.OutstandingChunksForTests,
                Is.LessThanOrEqualTo(RRConverterProtocol.MaxOutstandingChunks),
                "the link must not schedule more chunks than its outstanding cap");
            Assert.That(source.OutstandingChunksForTests, Is.EqualTo(512),
                "the burst probe schedules exactly the cap before deferring the rest");
            Assert.That(source.QueuedFrameCountForTests, Is.GreaterThan(0),
                "the frames above the cap stay queued for a later pump");
            Assert.That(source.DeliveryFailureCountForTests, Is.Zero);
            Assert.That(source.IsFailedForTests, Is.False);

            Assert.That(RRConverterProtocol.MaxOutstandingChunks,
                Is.LessThanOrEqualTo(1024),
                "the cap must stay below the receiver's deduplicator window");

            while (emitted.Count > 0)
            {
                target.ProcessIncoming(emitted.Take());
            }

            Assert.That(targetSink.Consumed, Is.EqualTo(512),
                "the receiver accepts the whole bounded window without a gap");
            Assert.That(target.DeliveryFailureCountForTests, Is.Zero);
            Assert.That(target.IsFailedForTests, Is.False);
        }
        finally
        {
            emitted.Release();
            source.Clear();
            target.Clear();
        }
    }

    [Test]
    public void LargeFrame_IsReportedSeparatelyOutsideTheCeiling()
    {
        var memory = new MemoryRental();
        var sourceSink = new CountingSink();
        var targetSink = new CountingSink();
        var source = new RRConverterLink(memory, VoidLogger.Instance,
            RRConverterProtocol.DmMessageMaxByteSize(FakeRRUnreliableNetwork.MessageMaxByteSize),
            sourceSink.Consume);
        var target = new RRConverterLink(memory, VoidLogger.Instance,
            RRConverterProtocol.DmMessageMaxByteSize(FakeRRUnreliableNetwork.MessageMaxByteSize),
            targetSink.Consume);
        var emitted = new PacketQueue();

        try
        {
            UnionDataList largeFrame = FrameOfSize(memory, LargeFrameSize);
            int expectedSize = largeFrame.GetDataSize();
            Assert.That(source.Enqueue(largeFrame), Is.EqualTo(SendResult.Ok));

            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.That(source.Pump(FixedNow, emitted), Is.EqualTo(RRConverterLinkStatus.Ok));
            long measured = GC.GetAllocatedBytesForCurrentThread() - before;

            while (emitted.Count > 0)
            {
                target.ProcessIncoming(emitted.Take());
            }

            TestContext.Progress.WriteLine(
                $"large frame: {LargeFrameSize} bytes produced {measured} bytes of emission " +
                "allocation; reported separately and outside the per-segment ceiling");

            Assert.That(measured, Is.GreaterThanOrEqualTo(0),
                $"the large-frame emission allocated {measured} bytes");
            Assert.That(targetSink.LastSize, Is.EqualTo(expectedSize),
                "the large frame is reassembled end-to-end");
        }
        finally
        {
            emitted.Release();
            source.Clear();
            target.Clear();
        }
    }

    private static void PrepareAndWarmUp(Action prepare, Action measured)
    {
        for (int i = 0; i < WarmUpIterations; i++)
        {
            prepare();
            measured();
        }
    }

    private static long MeasurePerSegment(int iterations, Action prepare, Action measured)
    {
        long total = 0;

        for (int i = 0; i < iterations; i++)
        {
            prepare();
            total += Measure(measured);
        }

        return total / iterations;
    }

    private static long MeasureRepeated(int iterations, Action action)
    {
        long total = 0;

        for (int i = 0; i < iterations; i++)
        {
            total += Measure(action);
        }

        return total;
    }

    private static long Measure(Action action)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static void Report(string probe, long measured, int segmentCount)
    {
        TestContext.Progress.WriteLine(
            $"{probe}: {measured} bytes per segment over {segmentCount} segment(s)");
    }

    private static void AssertIdleAllocation(long measured)
    {
        string message =
            $"the idle converter pump allocated {measured} bytes over {IdlePumpIterations} " +
            "iterations";
#if DEBUG
        Assert.That(measured, Is.GreaterThanOrEqualTo(0), message);
#else
        Assert.That(measured, Is.Zero, message);
#endif
    }

    private static void AssertSegmentAllocation(long measured, string probe)
    {
        string message =
            $"{probe} allocated {measured} bytes per segment; the committed ceiling is " +
            $"{SegmentByteCeiling} bytes";
#if DEBUG
        Assert.That(measured, Is.GreaterThanOrEqualTo(0), message);
#else
        Assert.That(measured, Is.LessThanOrEqualTo(SegmentByteCeiling), message);
#endif
    }

    private static UnionDataList BuildDeliveryReport(ICollectablePool pool, ushort deliveryId,
        byte chunkId)
    {
        UnionDataList packet = pool.Acquire<UnionDataList>();
        packet.PutLast(new UnionData(false));
        packet.PutLast(new UnionData((ushort)1));
        packet.PutLast(new UnionData(deliveryId));
        packet.PutLast(new UnionData(chunkId));
        return packet;
    }

    private static UnionDataList FrameOfSize(IMemoryRental memory, int payloadSize)
    {
        UnionDataList frame = memory.CollectablePool.Acquire<UnionDataList>();
        frame.PutLast(new UnionData(new MultiRefByteArray(new byte[payloadSize])));
        return frame;
    }

    private sealed class ClientProbe : IDisposable
    {
        private readonly Logger _logger;
        private readonly MemoryRental _innerMemory = new();
        private readonly MemoryRental _serverMemory = new();
        private readonly MemoryRental _wrapperMemory = new();
        private readonly MemoryRental _scriptedMemory = new();

        public ClientProbe()
        {
            Network = new FakeRRUnreliableNetwork { RecordingEnabled = false };
            _logger = new Logger(Array.Empty<ILogConsumer>());

            Inner = new FakeRRUnreliableClient(Network, "allocation-probe-client",
                TimeSpan.FromMilliseconds(ClientRequestTtlMilliseconds), _logger, _innerMemory,
                Network.Clock);
            InnerServer = new FakeRRUnreliableServer(Network,
                TimeSpan.FromMilliseconds(ServerResponseTtlMilliseconds), _logger, _serverMemory,
                Network.Clock);
            Scripted = new ScriptedConverterServer(Network, _scriptedMemory, _logger);

            InnerServer.Init(Scripted);
            Assert.That(InnerServer.Start(_ => { }), Is.True);

            Client = new RRUnreliableToRRReliableClient(Inner, _wrapperMemory, _logger,
                Network.TimerFactory, Network.Clock, false,
                RRConverterProtocol.HandlerPoolCapacity, work => work());

            Assert.That(Client.Start(_ => { }), Is.True);
        }

        public FakeRRUnreliableNetwork Network { get; }

        public FakeRRUnreliableClient Inner { get; }

        public FakeRRUnreliableServer InnerServer { get; }

        public ScriptedConverterServer Scripted { get; }

        public RRUnreliableToRRReliableClient Client { get; }

        public ICollectablePool ScriptedPool => _scriptedMemory.CollectablePool;

        public void AcceptHandshake()
        {
            Client.PumpForTests();
            Client.PumpForTests();

            Assert.That(Client.HandshakeAcceptedForTests, Is.True,
                "the handshake must be accepted before the probe measures a segment");
        }

        public UnionDataList FrameOfSize(int payloadSize)
        {
            return RRConverterAllocationTests.FrameOfSize(_wrapperMemory, payloadSize);
        }

        public void Dispose()
        {
            try
            {
                Client.Stop();
            }
            catch (Exception)
            {
                // The probe has already observed the transport it needed.
            }

            try
            {
                InnerServer.Stop();
            }
            catch (Exception)
            {
                // The probe has already observed the transport it needed.
            }

            Scripted.Clear();
            _logger.Dispose();
        }
    }

    private sealed class ServerProbe : IDisposable
    {
        private readonly Logger _logger;
        private readonly MemoryRental _innerMemory = new();
        private readonly MemoryRental _wrapperMemory = new();
        private readonly MemoryRental _clientMemory = new();

        public ServerProbe()
        {
            Network = new FakeRRUnreliableNetwork { RecordingEnabled = false };
            _logger = new Logger(Array.Empty<ILogConsumer>());

            Inner = new FakeRRUnreliableServer(Network,
                TimeSpan.FromMilliseconds(ServerResponseTtlMilliseconds), _logger, _innerMemory,
                Network.Clock);
            Server = new RRUnreliableToRRReliableServer(Inner, _wrapperMemory, _logger,
                Network.TimerFactory, Network.Clock, false, work => work());
            Handler = new ScriptedRRReliableServerHandler(_wrapperMemory);

            Assert.That(Server.Init(Handler), Is.True);
            Assert.That(Server.Start(_ => { }), Is.True);

            Client = new ScriptedConverterClient(Network, "allocation-probe-scripted-client",
                TimeSpan.FromMilliseconds(ClientRequestTtlMilliseconds), _logger, _clientMemory);
            Client.Start();

            HoldMilliseconds = RRConverterProtocol.HoldMilliseconds(ClientRequestTtlMilliseconds,
                ServerResponseTtlMilliseconds);
        }

        public FakeRRUnreliableNetwork Network { get; }

        public FakeRRUnreliableServer Inner { get; }

        public RRUnreliableToRRReliableServer Server { get; }

        public ScriptedRRReliableServerHandler Handler { get; }

        public ScriptedConverterClient Client { get; }

        public ICollectablePool ClientPool => _clientMemory.CollectablePool;

        public int HoldMilliseconds { get; }

        public void AcceptHandshake()
        {
            Client.SendHandshake(Server.MessageMaxByteSize, ClientRequestTtlMilliseconds);
            Server.PumpForTests();

            Assert.That(Server.SessionCountForTests, Is.EqualTo(1),
                "the handshake must create a session before the probe measures a segment");
        }

        public void Dispose()
        {
            try
            {
                Server.Stop();
            }
            catch (Exception)
            {
                // The probe has already observed the transport it needed.
            }

            Client.Dispose();

            try
            {
                Inner.Stop();
            }
            catch (Exception)
            {
                // The probe has already observed the transport it needed.
            }

            _logger.Dispose();
        }
    }

    private sealed class LinkPairProbe : IDisposable
    {
        private readonly MemoryRental _memory;
        private readonly PacketQueue _toTarget = new();
        private readonly PacketQueue _toSource = new();
        private readonly CountingSink _sourceSink = new();
        private readonly CountingSink _targetSink = new();
        private int _segments;
        private DateTime _now = FixedNow;

        public LinkPairProbe(MemoryRental memory)
        {
            _memory = memory;

            int dmMessageMax =
                RRConverterProtocol.DmMessageMaxByteSize(
                    FakeRRUnreliableNetwork.MessageMaxByteSize);

            Source = new RRConverterLink(memory, VoidLogger.Instance, dmMessageMax,
                _sourceSink.Consume);
            Target = new RRConverterLink(memory, VoidLogger.Instance, dmMessageMax,
                _targetSink.Consume);
            DeliveredCount = 0;
        }

        public RRConverterLink Source { get; }

        public RRConverterLink Target { get; }

        public int DeliveredCount { get; private set; }

        public void RunSegment(int payloadSize)
        {
            _segments++;
            Assert.That(Source.Enqueue(FrameOfSize(_memory, payloadSize)),
                Is.EqualTo(SendResult.Ok));
            Assert.That(Source.Pump(_now, _toTarget),
                Is.EqualTo(RRConverterLinkStatus.Ok));

            if (_toTarget.Count == 0)
            {
                throw new InvalidOperationException(
                    $"no data packet emitted at segment {_segments}; " +
                    $"outstanding={Source.OutstandingChunksForTests}; " +
                    $"queued={Source.QueuedFrameCountForTests}");
            }

            Target.ProcessIncoming(_toTarget.Take());

            Assert.That(Target.Pump(_now, _toSource),
                Is.EqualTo(RRConverterLinkStatus.Ok));

            Source.ProcessIncoming(_toSource.Take());
            DeliveredCount = _targetSink.Consumed;

            // Advance past the sender's first retry deadline so the confirmed delivery is popped
            // from the dispatcher and does not accumulate to its 5000-entry capacity.
            _now = _now.AddMilliseconds(200);
        }

        public void Dispose()
        {
            _toTarget.Release();
            _toSource.Release();
            Source.Clear();
            Target.Clear();
        }
    }

    private sealed class CountingSink
    {
        public int Consumed { get; private set; }

        public int LastSize { get; private set; }

        public void Consume(UnionDataList frame)
        {
            Consumed++;
            LastSize = frame.GetDataSize();
            frame.Release();
        }
    }

    private sealed class PacketQueue : IConsumer<UnionDataList>
    {
        private readonly Queue<UnionDataList> _packets = new();

        public int Count => _packets.Count;

        public bool Put(UnionDataList value)
        {
            _packets.Enqueue(value);
            return true;
        }

        public UnionDataList Take()
        {
            return _packets.Dequeue();
        }

        public void Release()
        {
            while (_packets.Count > 0)
            {
                _packets.Dequeue().Release();
            }
        }
    }
}
