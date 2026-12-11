using System;
using System.Collections.Generic;
using System.Threading;
using Actuarius.Memory;
using Pontifex.Converters;
using Pontifex.Factory.Tests.RRConverter.Harness;
using Pontifex.RR.Reliable;
using Pontifex.StopReasons;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.Factory.Tests.RRConverter;

[TestFixture]
[Category("Factory.RRConverter")]
public sealed class RRUnreliableToRRReliableClientTests
{
    private const int DefaultRequestTtlMilliseconds = 1000;

    [Test]
    public void Handshake_WhenAccepted_NoOuterRequestIsReleasedBeforeAcceptance()
    {
        using var scenario = new Scenario();
        scenario.Start();

        RecordingRRReliableRequestHandler handler = scenario.NewHandler();
        scenario.SendRequest(handler, 11);

        Assert.That(scenario.Scripted.RequestIds, Is.Empty,
            "no outer frame may reach the peer before the handshake is accepted");
        Assert.That(handler.ResponseSizes, Is.Empty);

        scenario.Client.PumpForTests();
        Assert.That(scenario.Scripted.RequestIds, Is.Empty,
            "sending the handshake request does not release the queued outer frame");

        scenario.Client.PumpForTests();
        Assert.That(scenario.Client.HandshakeAcceptedForTests, Is.True);
        Assert.That(scenario.Scripted.WaitForRequest(1000), Is.True);
        Assert.That(scenario.Scripted.RequestIds, Is.EqualTo(new[] { handler.RequestId!.Value }));
    }

    [Test]
    public void Handshake_WhenRequestIsLost_RetriesAtExactlyOneRetryInterval()
    {
        using var scenario = new Scenario();
        scenario.Network.DropHandshakeRequests = true;
        scenario.Start();

        scenario.Client.PumpForTests();
        Assert.That(scenario.Network.ClientHandshakeRequestCount, Is.EqualTo(1));

        scenario.Network.Advance(RRConverterProtocol.HandshakeRetryMilliseconds - 1);
        scenario.Client.PumpForTests();
        Assert.That(scenario.Network.ClientHandshakeRequestCount, Is.EqualTo(1),
            "no retry may happen before the retry interval");

        scenario.Network.Advance(1);
        scenario.Client.PumpForTests();
        Assert.That(scenario.Network.ClientHandshakeRequestCount, Is.EqualTo(2),
            "the lost request is retried at exactly one retry interval");
    }

    [Test]
    public void Handshake_WhenRepeatedlyLost_ReachesAcceptanceBeforeTimeout()
    {
        using var scenario = new Scenario();
        scenario.Network.DropHandshakeRequests = true;
        scenario.Start();

        scenario.Client.PumpForTests();

        for (int i = 0; i < 2; i++)
        {
            scenario.Network.Advance(RRConverterProtocol.HandshakeRetryMilliseconds);
            scenario.Client.PumpForTests();
        }

        Assert.That(scenario.Network.ClientHandshakeRequestCount, Is.GreaterThanOrEqualTo(3));
        Assert.That(scenario.Client.IsValid, Is.True);

        scenario.Network.DropHandshakeRequests = false;
        scenario.Network.Advance(RRConverterProtocol.HandshakeRetryMilliseconds);
        scenario.Client.PumpForTests();
        scenario.Client.PumpForTests();

        Assert.That(scenario.Client.HandshakeAcceptedForTests, Is.True);
        Assert.That(scenario.Client.IsValid, Is.True);
        Assert.That(scenario.StopCount, Is.Zero);
    }

    [Test]
    public void Handshake_WhenTimeoutExpires_FailsWithChainFailTimeOut()
    {
        using var scenario = new Scenario();
        scenario.Network.DropHandshakeRequests = true;
        scenario.Start();

        scenario.Client.PumpForTests();

        scenario.Network.Advance(DefaultRequestTtlMilliseconds - 1);
        scenario.Client.PumpForTests();
        Assert.That(scenario.StopCount, Is.Zero,
            "the handshake must not time out before its deadline");

        scenario.Network.Advance(1);
        scenario.Client.PumpForTests();

        Assert.That(scenario.Client.IsValid, Is.False);
        Assert.That(scenario.StopCount, Is.EqualTo(1));
        Assert.That(scenario.Stopped[0], Is.InstanceOf<ChainFail>());
        Assert.That(((ChainFail)scenario.Stopped[0]).Reason, Is.InstanceOf<TimeOut>());
    }

    [Test]
    public void Handshake_WhenVersionMismatch_FailsWithProtocolMismatch()
    {
        using var scenario = new Scenario();
        scenario.Scripted.AcceptedVersion = (short)(RRConverterProtocol.Version + 1);
        scenario.Start();

        scenario.Client.PumpForTests();
        scenario.Client.PumpForTests();

        Assert.That(scenario.Client.IsValid, Is.False);
        Assert.That(scenario.Stopped[0], Is.InstanceOf<ChainFail>());
        Assert.That(((ChainFail)scenario.Stopped[0]).Reason, Is.InstanceOf<ProtocolMismatch>());
    }

    [Test]
    public void Handshake_WhenNameMismatch_FailsWithProtocolMismatch()
    {
        using var scenario = new Scenario();
        scenario.Scripted.AcceptedName = "foreign-converter";
        scenario.Start();

        scenario.Client.PumpForTests();
        scenario.Client.PumpForTests();

        Assert.That(scenario.Client.IsValid, Is.False);
        Assert.That(scenario.Stopped[0], Is.InstanceOf<ChainFail>());
        Assert.That(((ChainFail)scenario.Stopped[0]).Reason, Is.InstanceOf<ProtocolMismatch>());
    }

    [Test]
    public void Handshake_WhenMaximumMismatch_FailsWithHandshakeRejected()
    {
        using var scenario = new Scenario();
        scenario.Scripted.AcceptedOuterMax = scenario.Client.MessageMaxByteSize - 1;
        scenario.Start();

        scenario.Client.PumpForTests();
        scenario.Client.PumpForTests();

        Assert.That(scenario.Client.IsValid, Is.False);
        Assert.That(scenario.Stopped[0], Is.InstanceOf<ChainFail>());
        Assert.That(((ChainFail)scenario.Stopped[0]).Reason, Is.InstanceOf<HandshakeRejected>());
        Assert.That(((HandshakeRejected)((ChainFail)scenario.Stopped[0]).Reason).Text,
            Is.EqualTo("capacity mismatch"));
    }

    [Test]
    public void Handshake_WhenDuplicateAcceptedArrives_IsIgnored()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.PumpAccepted();

        scenario.Scripted.SendDuplicateAcceptedOnNextResponse = true;

        RecordingRRReliableRequestHandler handler = scenario.NewHandler();
        scenario.SendRequest(handler, 8);
        scenario.Client.PumpForTests();
        scenario.Client.PumpForTests();

        Assert.That(scenario.Client.IsValid, Is.True);
        Assert.That(scenario.Client.HandshakeAcceptedForTests, Is.True);
        Assert.That(scenario.StopCount, Is.Zero);
    }

    [Test]
    public void Request_WhenQueuedBeforeAcceptance_DrainsInFifoOrder()
    {
        using var scenario = new Scenario();
        scenario.Start();

        RecordingRRReliableRequestHandler first = scenario.NewHandler();
        RecordingRRReliableRequestHandler second = scenario.NewHandler();
        scenario.SendRequest(first, 10);
        scenario.SendRequest(second, 20);

        scenario.PumpAccepted();
        scenario.Client.PumpForTests();

        Assert.That(scenario.Scripted.WaitForRequest(1000), Is.True);
        Assert.That(scenario.Scripted.RequestIds,
            Is.EqualTo(new[] { first.RequestId!.Value, second.RequestId!.Value }));
    }

    [Test]
    public void Request_WhenOlderThanInnerRequestTtl_IsReleasedAndNeverSent()
    {
        using var scenario = new Scenario();
        scenario.Network.DropHandshakeRequests = true;
        scenario.Start();

        RecordingRRReliableRequestHandler handler = scenario.NewHandler();
        scenario.SendRequest(handler, 10);

        Assert.That(scenario.WrapperMemory.Live, Is.EqualTo(1));

        scenario.Network.Advance(DefaultRequestTtlMilliseconds);
        scenario.Client.PumpForTests();

        Assert.That(scenario.Scripted.RequestIds, Is.Empty,
            "an expired pre-handshake frame is abandoned, never delivered late");
        Assert.That(scenario.WrapperMemory.Live, Is.Zero,
            "the abandoned frame and every converter queue are released");
        Assert.That(scenario.WrapperMemory.Errors, Is.Zero);
        Assert.That(scenario.Client.IsValid, Is.False);
    }

    [Test]
    public void Request_WhenSent_ProducesOneOuterRequestFrame()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.PumpAccepted();

        RecordingRRReliableRequestHandler handler = scenario.NewHandler();
        scenario.SendRequest(handler, 16);
        scenario.Client.PumpForTests();

        Assert.That(scenario.Scripted.WaitForRequest(1000), Is.True);
        Assert.That(scenario.Scripted.RequestIds, Has.Count.EqualTo(1));

        scenario.Client.PumpForTests();
        scenario.Client.PumpForTests();

        Assert.That(scenario.Scripted.RequestIds, Has.Count.EqualTo(1),
            "the request frame must not be duplicated before its retry deadline");
    }

    [Test]
    public void Downlink_WhenTwoResponsesArrive_DeliversThemInOrder()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.PumpAccepted();

        RecordingRRReliableRequestHandler handler = scenario.NewHandler();
        scenario.SendRequest(handler, 16);
        scenario.Client.PumpForTests();

        Assert.That(scenario.Scripted.WaitForRequest(1000), Is.True);
        ushort requestId = scenario.Scripted.LastRequestId;

        scenario.Scripted.SendResponse(requestId, 1, 10);
        scenario.Scripted.SendResponse(requestId, 2, 20);
        scenario.Scripted.ReleaseHeldPoll();

        scenario.Client.PumpForTests();
        scenario.Client.PumpForTests();

        Assert.That(handler.WaitForResponses(2, 2000), Is.True);
        Assert.That(handler.ResponseSizes, Is.EqualTo(new[] { 13, 23 }));
    }

    [Test]
    public void Poll_WhenLost_IsReplacedAfterTheWatchdogDeadline()
    {
        using var scenario = new Scenario();
        scenario.Network.DropPollRequests = true;
        scenario.Start();
        scenario.PumpAccepted();

        Assert.That(scenario.Client.OutstandingPollCountForTests, Is.EqualTo(1));
        Assert.That(scenario.Network.ClientPollCount, Is.EqualTo(1));

        scenario.Network.Advance(DefaultRequestTtlMilliseconds);
        scenario.Client.PumpForTests();

        Assert.That(scenario.Network.ClientPollCount, Is.EqualTo(2),
            "the watchdog cancels the old handler and sends a replacement poll");
        Assert.That(scenario.Client.OutstandingPollCountForTests, Is.EqualTo(1));

        scenario.Network.DropPollRequests = false;
        scenario.Network.Advance(DefaultRequestTtlMilliseconds);
        scenario.Client.PumpForTests();

        Assert.That(scenario.Scripted.PollCount, Is.GreaterThanOrEqualTo(1));
        Assert.That(scenario.Client.OutstandingPollCountForTests, Is.LessThanOrEqualTo(1));
        Assert.That(scenario.Client.IsValid, Is.True);
    }

    [Test]
    public void Poll_WhenHeldAndDeadlineExpires_ProducesKeepaliveAndReplacement()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.PumpAccepted();

        Assert.That(scenario.Scripted.HeldPollCount, Is.EqualTo(1));
        int hold = RRConverterProtocol.HoldMilliseconds(DefaultRequestTtlMilliseconds,
            DefaultRequestTtlMilliseconds);

        scenario.Network.Advance(hold);
        scenario.Scripted.Tick();

        scenario.Client.PumpForTests();

        Assert.That(scenario.Scripted.KeepaliveCount, Is.GreaterThanOrEqualTo(1));
        Assert.That(scenario.Network.ClientPollCount, Is.GreaterThanOrEqualTo(2));
        Assert.That(scenario.Client.OutstandingPollCountForTests, Is.EqualTo(1));
    }

    [Test]
    public void Poll_WhenIdleActiveAndLost_NeverHasMoreThanOneOutstanding()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.PumpAccepted();

        for (int i = 0; i < 5; i++)
        {
            Assert.That(scenario.Client.OutstandingPollCountForTests,
                Is.LessThanOrEqualTo(1));
            scenario.Client.PumpForTests();
        }

        RecordingRRReliableRequestHandler handler = scenario.NewHandler();
        scenario.SendRequest(handler, 8);
        scenario.Network.DropClientDataSegments = true;
        scenario.Client.PumpForTests();

        Assert.That(scenario.Client.OutstandingPollCountForTests,
            Is.LessThanOrEqualTo(1));

        scenario.Network.Advance(DefaultRequestTtlMilliseconds);
        scenario.Client.PumpForTests();

        Assert.That(scenario.Client.OutstandingPollCountForTests,
            Is.LessThanOrEqualTo(1));
    }

    [Test]
    public void Data_WhenSegmentIsDropped_RecoversByReclamationAndRetransmission()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.PumpAccepted();

        RecordingRRReliableRequestHandler handler = scenario.NewHandler();
        scenario.SendRequest(handler, 16);
        scenario.Network.DropClientDataSegments = true;
        scenario.Client.PumpForTests();

        Assert.That(scenario.Client.InFlightSegmentCountForTests, Is.EqualTo(1));
        Assert.That(scenario.Scripted.RequestIds, Is.Empty);

        scenario.Network.Advance(DefaultRequestTtlMilliseconds);
        scenario.Network.DropClientDataSegments = false;
        scenario.Client.PumpForTests();

        Assert.That(scenario.Scripted.WaitForRequest(1000), Is.True);
        Assert.That(scenario.Client.InFlightSegmentCountForTests,
            Is.LessThanOrEqualTo(RRConverterProtocol.MaxInFlightDataSegments));
    }

    [Test]
    public void Data_WhenSegmentIsRejected_RecoversWithANewSegment()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.PumpAccepted();

        RecordingRRReliableRequestHandler handler = scenario.NewHandler();
        scenario.SendRequest(handler, 16);
        scenario.Network.RejectNextClientToServer();
        scenario.Client.PumpForTests();

        Assert.That(scenario.Scripted.RequestIds, Is.Empty);
        Assert.That(scenario.Client.InFlightSegmentCountForTests, Is.Zero);

        scenario.Network.Advance(RRConverterProtocol.DeliveryRetryBaseIntervalMilliseconds + 50);
        scenario.Client.PumpForTests();

        Assert.That(scenario.Scripted.WaitForRequest(1000), Is.True);
        Assert.That(scenario.Client.InFlightSegmentCountForTests,
            Is.LessThanOrEqualTo(RRConverterProtocol.MaxInFlightDataSegments));
    }

    [Test]
    public void Data_WhenSegmentsAreRepeatedlyLost_RecoversAndHonoursTheInFlightCap()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.PumpAccepted();

        RecordingRRReliableRequestHandler handler = scenario.NewHandler();
        scenario.SendRequest(handler, 16);
        scenario.Network.DropClientDataSegments = true;
        scenario.Client.PumpForTests();

        for (int i = 0; i < 2; i++)
        {
            scenario.Network.Advance(DefaultRequestTtlMilliseconds);
            scenario.Client.PumpForTests();

            Assert.That(scenario.Client.InFlightSegmentCountForTests,
                Is.LessThanOrEqualTo(RRConverterProtocol.MaxInFlightDataSegments));
            Assert.That(scenario.Client.IsValid, Is.True);
        }

        scenario.Network.DropClientDataSegments = false;
        scenario.Network.Advance(DefaultRequestTtlMilliseconds);
        scenario.Client.PumpForTests();

        Assert.That(scenario.Scripted.WaitForRequest(1000), Is.True);
        Assert.That(scenario.Client.InFlightSegmentCountForTests,
            Is.LessThanOrEqualTo(RRConverterProtocol.MaxInFlightDataSegments));
    }

    [Test]
    public void SendFrame_WhenPreHandshakeQueueIsFull_ReturnsBufferOverflowAndReleases()
    {
        using var scenario = new Scenario();
        scenario.Start();

        var handlers = new RecordingRRReliableRequestHandler[RRConverterProtocol.SendQueueCapacity];

        for (int i = 0; i < handlers.Length; i++)
        {
            handlers[i] = scenario.NewHandler();
            scenario.SendRequest(handlers[i], 4);
        }

        Assert.That(scenario.WrapperMemory.Live,
            Is.EqualTo(RRConverterProtocol.SendQueueCapacity));

        RecordingRRReliableRequestHandler extra = scenario.NewHandler();
        UnionDataList frame = scenario.FrameOfSize(4);

        Assert.That(scenario.Client.Request(frame, extra), Is.EqualTo(SendResult.BufferOverflow));
        Assert.That(scenario.WrapperMemory.Live,
            Is.EqualTo(RRConverterProtocol.SendQueueCapacity),
            "a full pre-handshake queue releases the rejected frame immediately");

        scenario.Client.Stop();
        scenario.Client.PumpForTests();

        Assert.That(scenario.WrapperMemory.Live, Is.Zero);
        Assert.That(scenario.WrapperMemory.Errors, Is.Zero);
    }

    [Test]
    public void Inbound_WhenQueueOverflows_ReleasesAndKeepsRunning()
    {
        using var scenario = new Scenario();
        scenario.Scripted.DataResponseMessageCount = RRConverterProtocol.MaxBatchMessageCount;
        scenario.Scripted.AnswerPollImmediately = true;
        scenario.Start();

        for (int i = 0; i < RRConverterProtocol.MaxInFlightDataSegments; i++)
        {
            RecordingRRReliableRequestHandler handler = scenario.NewHandler();
            scenario.SendRequest(handler, 8);
        }

        scenario.Client.PumpForTests();
        scenario.Client.PumpForTests();

        Assert.That(scenario.Scripted.SentResponseMessageCount,
            Is.GreaterThan(RRConverterProtocol.InboundQueueCapacity));
        Assert.That(scenario.Client.IsStarted, Is.True);
        Assert.That(scenario.Client.IsValid, Is.True);

        scenario.Client.PumpForTests();
        Assert.That(scenario.Client.IsValid, Is.True,
            "an inbound-queue overflow drops one payload and keeps the link running");
    }

    [Test]
    public void Data_WhenHandlerPoolHasOneSlot_DefersTheSecondSegment()
    {
        using var scenario = new Scenario(handlerPoolCapacity: 1);
        scenario.Start();
        scenario.PumpAccepted();

        scenario.Network.DropServerToClientPackets = true;

        RecordingRRReliableRequestHandler first = scenario.NewHandler();
        RecordingRRReliableRequestHandler second = scenario.NewHandler();
        scenario.SendRequest(first, 8);
        scenario.SendRequest(second, 8);

        scenario.Client.PumpForTests();

        Assert.That(scenario.Client.InFlightSegmentCountForTests, Is.EqualTo(1));
        Assert.That(scenario.Network.ClientDataSegmentCount, Is.EqualTo(1),
            "with one handler the second segment is deferred, never allocated or thrown");

        scenario.Network.DropServerToClientPackets = false;
        scenario.Network.Advance(DefaultRequestTtlMilliseconds);
        scenario.Client.PumpForTests();

        Assert.That(scenario.Network.ClientDataSegmentCount, Is.GreaterThanOrEqualTo(2));
        Assert.That(scenario.Client.InFlightSegmentCountForTests,
            Is.LessThanOrEqualTo(1));
    }

    [Test]
    public void Inbound_WhenPollKeepaliveArrives_IsIgnoredAndCompletesTheSegment()
    {
        using var scenario = new Scenario();
        scenario.Scripted.DataResponseMessageCount = 1;
        scenario.Start();
        scenario.PumpAccepted();

        RecordingRRReliableRequestHandler handler = scenario.NewHandler();
        scenario.SendRequest(handler, 8);
        scenario.Client.PumpForTests();

        Assert.That(scenario.Scripted.DataSegmentCount, Is.EqualTo(1));

        scenario.Client.PumpForTests();

        Assert.That(scenario.Client.IsValid, Is.True);
        Assert.That(scenario.Client.HandshakeAcceptedForTests, Is.True);
        Assert.That(scenario.Client.InFlightSegmentCountForTests, Is.Zero);
    }

    [Test]
    public void Stop_WhenFramesAreQueued_ReleasesThemAndSchedulesFinishBeforeOnStopped()
    {
        var gateEntered = new ManualResetEventSlim(false);
        var releaseGate = new ManualResetEventSlim(false);

        using var scenario = new Scenario();
        scenario.Start();
        scenario.PumpAccepted();

        scenario.Client.PumpGateForTests = () =>
        {
            gateEntered.Set();

            if (!releaseGate.Wait(2000))
            {
                Assert.Fail("The callback pump gate was not released.");
            }
        };

        var handlers = new RecordingRRReliableRequestHandler[5];

        for (int i = 0; i < handlers.Length; i++)
        {
            handlers[i] = scenario.NewHandler();
            scenario.SendRequest(handlers[i], 8);
        }

        Assert.That(scenario.WrapperMemory.Live, Is.EqualTo(handlers.Length));

        scenario.Client.Stop();

        Assert.That(gateEntered.Wait(2000), Is.True);
        Assert.That(scenario.ScheduledTerminalAtStop, Is.EqualTo(handlers.Length),
            "stop schedules every Finish(Failed) before onStopped runs");
        Assert.That(scenario.InnerStartedAtStop, Is.False,
            "the inner transport is stopped before the outer onStopped callback");

        releaseGate.Set();

        for (int i = 0; i < handlers.Length; i++)
        {
            Assert.That(handlers[i].WaitForFinish(2000), Is.True);
            Assert.That(handlers[i].Finishes[0], Is.EqualTo(RRReliableCompletionType.Failed));
        }

        scenario.Client.PumpForTests();

        Assert.That(scenario.WrapperMemory.Live, Is.Zero,
            "stop releases every queued frame exactly once");
        Assert.That(scenario.WrapperMemory.Errors, Is.Zero);
        Assert.That(scenario.StopCount, Is.EqualTo(1));
    }

    [Test]
    public void Stop_WhenInnerStops_InvalidatesTheOuterTransportAndInvokesOnStopped()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.PumpAccepted();

        scenario.Inner.Stop(new Unknown("test-inner-stop"));

        Assert.That(scenario.Client.IsValid, Is.False);
        Assert.That(scenario.Client.IsStarted, Is.False);
        Assert.That(scenario.StopCount, Is.EqualTo(1));
        Assert.That(scenario.Stopped[0], Is.InstanceOf<ChainFail>());
    }

    [Test]
    public void Terminal_WhenInnerStops_IsDeferredUntilTheRecordedActionRuns()
    {
        var recorded = new List<Action>();
        using var scenario = new Scenario(deferTerminal: recorded.Add);
        scenario.Start();
        scenario.PumpAccepted();

        scenario.Inner.Stop(new Unknown("test-inner-stop"));

        Assert.That(recorded, Has.Count.EqualTo(1));
        Assert.That(scenario.StopCount, Is.Zero,
            "the terminal action must not run synchronously inside the inner stop");
        Assert.That(scenario.Client.IsStarted, Is.True);

        recorded[0]();

        Assert.That(scenario.Client.IsValid, Is.False);
        Assert.That(scenario.StopCount, Is.EqualTo(1));
    }

    [Test]
    public void Pump_WithProductionThread_SendsEveryInnerRequestOnThePumpThread()
    {
        int testThread = Environment.CurrentManagedThreadId;
        using var scenario = new Scenario(startPumpThread: true);
        scenario.Start();

        RecordingRRReliableRequestHandler handler = scenario.NewHandler();
        scenario.SendRequest(handler, 16);

        Assert.That(scenario.Scripted.WaitForRequest(5000), Is.True);
        Assert.That(scenario.Client.PumpThreadIdForTests, Is.Not.Zero);
        Assert.That(scenario.Client.PumpThreadIdForTests, Is.Not.EqualTo(testThread));

        IReadOnlyList<int> requestThreads = scenario.Network.RequestThreadIds;

        Assert.That(requestThreads, Is.Not.Empty);

        foreach (int threadId in requestThreads)
        {
            Assert.That(threadId, Is.EqualTo(scenario.Client.PumpThreadIdForTests),
                "every inner request must run on the converter pump thread");
        }
    }

    [Test]
    public void LinkFailure_WhenTheServerSendsAnOlderDeliveryId_FailsWithTextFail()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.PumpAccepted();

        scenario.Scripted.QueueRawDeliveryIdZero();
        scenario.Scripted.ReleaseHeldPoll();

        scenario.Client.PumpForTests();

        Assert.That(scenario.Client.IsValid, Is.False);
        Assert.That(scenario.StopCount, Is.EqualTo(1));
        Assert.That(scenario.Stopped[0], Is.InstanceOf<ChainFail>());
        Assert.That(((ChainFail)scenario.Stopped[0]).Reason, Is.InstanceOf<TextFail>());
    }

    private sealed class Scenario : IDisposable
    {
        private readonly object _stopLock = new();
        private readonly List<StopReason> _stopped = new();
        private readonly List<Action> _deferred;
        private readonly Logger _logger = new(Array.Empty<ILogConsumer>());
        private int _stopCount;

        public Scenario(bool startPumpThread = false, int handlerPoolCapacity = 32,
            Action<Action>? deferTerminal = null)
        {
            StartPumpThread = startPumpThread;
            HandlerPoolCapacity = handlerPoolCapacity;
            _deferred = new List<Action>();
            Network = new FakeRRUnreliableNetwork();
            WrapperMemory = new TrackingMemoryRental();
            InnerMemory = new MemoryRental();
            ServerMemory = new MemoryRental();
            ScriptedMemory = new MemoryRental();

            ILogger logger = _logger;

            Inner = new FakeRRUnreliableClient(Network, "converter-client",
                TimeSpan.FromMilliseconds(DefaultRequestTtlMilliseconds), logger, InnerMemory,
                Network.Clock);

            ServerTransport = new FakeRRUnreliableServer(Network, TimeSpan.FromSeconds(5), logger,
                ServerMemory, Network.Clock);

            Scripted = new ScriptedConverterServer(Network, ScriptedMemory, logger);
            ServerTransport.Init(Scripted);
            ServerTransport.Start(_ => { });

            Action<Action> defer = deferTerminal ?? (work => work());
            Client = new RRUnreliableToRRReliableClient(Inner, WrapperMemory, logger,
                Network.TimerFactory, Network.Clock, startPumpThread, handlerPoolCapacity,
                work =>
                {
                    _deferred.Add(work);
                    defer(work);
                });
        }

        public FakeRRUnreliableNetwork Network { get; }

        public FakeRRUnreliableClient Inner { get; }

        public FakeRRUnreliableServer ServerTransport { get; }

        public ScriptedConverterServer Scripted { get; }

        public RRUnreliableToRRReliableClient Client { get; }

        public TrackingMemoryRental WrapperMemory { get; }

        public MemoryRental InnerMemory { get; }

        public MemoryRental ServerMemory { get; }

        public MemoryRental ScriptedMemory { get; }

        public bool StartPumpThread { get; }

        public int HandlerPoolCapacity { get; }

        public int ScheduledTerminalAtStop { get; private set; } = -1;

        public bool InnerStartedAtStop { get; private set; }

        public int StopCount => Volatile.Read(ref _stopCount);

        public IReadOnlyList<StopReason> Stopped
        {
            get
            {
                lock (_stopLock)
                {
                    return _stopped.ToArray();
                }
            }
        }

        public void Start()
        {
            Assert.That(Client.Start(reason =>
            {
                lock (_stopLock)
                {
                    _stopped.Add(reason);
                }

                Interlocked.Increment(ref _stopCount);
                ScheduledTerminalAtStop = Client.ScheduledTerminalCount;
                InnerStartedAtStop = Inner.IsStarted;
            }), Is.True);
        }

        public void PumpAccepted()
        {
            Client.PumpForTests();
            Client.PumpForTests();
            Assert.That(Client.HandshakeAcceptedForTests, Is.True);
        }

        public RecordingRRReliableRequestHandler NewHandler()
        {
            return new RecordingRRReliableRequestHandler();
        }

        public void SendRequest(RecordingRRReliableRequestHandler handler, int payloadSize)
        {
            UnionDataList frame = FrameOfSize(payloadSize);
            Assert.That(Client.Request(frame, handler), Is.EqualTo(SendResult.Ok));
        }

        public UnionDataList FrameOfSize(int payloadSize)
        {
            UnionDataList frame = WrapperMemory.CollectablePool.Acquire<UnionDataList>();
            frame.PutLast(new UnionData(new MultiRefByteArray(new byte[payloadSize])));
            return frame;
        }

        public void Dispose()
        {
            try
            {
                Client.Stop();
            }
            catch (Exception)
            {
                // The test already observed the stop result.
            }

            try
            {
                ServerTransport.Stop();
            }
            catch (Exception)
            {
                // The test already observed the stop result.
            }

            Scripted.Clear();
            _logger.Dispose();
        }
    }
}
