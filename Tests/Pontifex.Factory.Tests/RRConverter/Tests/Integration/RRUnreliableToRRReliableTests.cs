using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Actuarius.Memory;
using NUnit.Framework;
using Pontifex.Converters;
using Pontifex.Factory.Tests.RRConverter.Harness;
using Pontifex.RR.Reliable;
using Pontifex.RR.Unreliable;
using Pontifex.StopReasons;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.Factory.Tests.RRConverter.Integration;

/// <summary>
/// End-to-end conversion of a real RR unreliable client/server pair into the RR reliable contract,
/// plus the public converter's role dispatch and overrides.
/// </summary>
[TestFixture]
[Category("Factory.RRConverter")]
[Category("Factory.RRConverter.Integration")]
public sealed class RRUnreliableToRRReliableTests
{
    private const int DefaultRequestTtlMilliseconds = 1000;
    private const int DefaultResponseTtlMilliseconds = 5000;
    private const int PumpRoundLimit = 400;

    [Test]
    public void Request_WhenAnsweredWithTwoResponsesAndFinish_DeliversOrderedResponsesAndNormalFinish()
    {
        using var scenario = new Scenario();
        scenario.ServerHandler.HoldResponses = true;
        scenario.Start();
        ClientLink client = scenario.StartClient();
        RecordingRRReliableRequestHandler handler = client.NewHandler();

        Assert.That(client.Client.Request(client.FrameOfSize(16), handler),
            Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.PumpUntil(
                () => scenario.ServerHandler.RequestCount == 1, PumpRoundLimit),
            Is.True, "the server did not receive the request");

        Assert.That(scenario.ServerHandler.Respond(0, 10), Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.ServerHandler.Respond(0, 20), Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.ServerHandler.Finish(0), Is.EqualTo(SendResult.Ok));

        Assert.That(scenario.PumpUntil(() => handler.Finishes.Count == 1, PumpRoundLimit),
            Is.True, "the client did not observe the completion");

        Assert.That(handler.ResponseSizes, Is.EqualTo(new[] { 13, 23 }));
        Assert.That(handler.Finishes,
            Is.EqualTo(new[] { RRReliableCompletionType.Normal }));
    }

    [Test]
    public void Request_WhenRejected_CompletesAsRejected()
    {
        using var scenario = new Scenario();
        scenario.ServerHandler.AutoReject = true;
        scenario.Start();
        ClientLink client = scenario.StartClient();
        RecordingRRReliableRequestHandler handler = client.NewHandler();

        Assert.That(client.Client.Request(client.FrameOfSize(8), handler),
            Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.PumpUntil(() => handler.Finishes.Count == 1, PumpRoundLimit),
            Is.True, "the client did not observe the rejection");

        Assert.That(handler.Finishes,
            Is.EqualTo(new[] { RRReliableCompletionType.Rejected }));
    }

    [Test]
    public void Request_WhenCanceled_CompletesOnceAsCanceledAndTheServerHandleIsClosed()
    {
        using var scenario = new Scenario(requestTtlMs: 5000, responseTtlMs: 5000);
        scenario.ServerHandler.HoldResponses = true;
        scenario.Start();
        ClientLink client = scenario.StartClient();
        RecordingRRReliableRequestHandler handler = client.NewHandler();

        Assert.That(client.Client.Request(client.FrameOfSize(8), handler),
            Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.PumpUntil(
                () => scenario.ServerHandler.RequestCount == 1, PumpRoundLimit),
            Is.True, "the server did not receive the request");

        handler.Cancel();

        Assert.That(handler.WaitForFinish(2000), Is.True);
        Assert.That(handler.Finishes,
            Is.EqualTo(new[] { RRReliableCompletionType.Canceled }),
            "cancellation completes the request exactly once");

        scenario.PumpRounds(5);

        Assert.That(scenario.ServerHandler.Respond(0, 4), Is.EqualTo(SendResult.Error),
            "the cancel frame closed the server handle");
    }

    [Test]
    public void Request_WhenTheClientRequestTtlExpires_CompletesAsFailed()
    {
        using var scenario = new Scenario(requestTtlMs: 1000, responseTtlMs: 5000);
        scenario.ServerHandler.HoldResponses = true;
        scenario.Start();
        ClientLink client = scenario.StartClient();
        RecordingRRReliableRequestHandler handler = client.NewHandler();

        Assert.That(client.Client.Request(client.FrameOfSize(8), handler),
            Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.PumpUntil(
                () => scenario.ServerHandler.RequestCount == 1, PumpRoundLimit),
            Is.True, "the server did not receive the request");

        scenario.Network.Advance(DefaultRequestTtlMilliseconds);

        Assert.That(handler.WaitForFinish(2000), Is.True);
        Assert.That(handler.Finishes,
            Is.EqualTo(new[] { RRReliableCompletionType.Failed }));
    }

    [Test]
    public void Request_WhenTheServerResponseTtlExpires_CompletesAsFailed()
    {
        using var scenario = new Scenario(requestTtlMs: 5000, responseTtlMs: 1000);
        scenario.ServerHandler.HoldResponses = true;
        scenario.Start();
        ClientLink client = scenario.StartClient();
        RecordingRRReliableRequestHandler handler = client.NewHandler();

        Assert.That(client.Client.Request(client.FrameOfSize(8), handler),
            Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.PumpUntil(
                () => scenario.ServerHandler.RequestCount == 1, PumpRoundLimit),
            Is.True, "the server did not receive the request");

        scenario.Network.Advance(DefaultRequestTtlMilliseconds);
        scenario.PumpUntil(() => handler.Finishes.Count == 1, PumpRoundLimit);

        Assert.That(handler.Finishes,
            Is.EqualTo(new[] { RRReliableCompletionType.Failed }));
    }

    [Test]
    public void Request_WhenIssuedRightAfterStart_IsDeliveredAfterTheHandshake()
    {
        using var scenario = new Scenario();
        scenario.ServerHandler.AutoRespond = true;
        scenario.ServerHandler.FinishAfterResponse = true;
        scenario.ServerHandler.EchoRequestSize = false;
        scenario.ServerHandler.ResponsePayloadSize = 8;
        scenario.Start();
        ClientLink client = scenario.StartClient();
        RecordingRRReliableRequestHandler handler = client.NewHandler();

        Assert.That(client.Client.HandshakeAcceptedForTests, Is.False);
        Assert.That(client.Client.Request(client.FrameOfSize(12), handler),
            Is.EqualTo(SendResult.Ok));

        Assert.That(scenario.PumpUntil(() => handler.Finishes.Count == 1, PumpRoundLimit),
            Is.True, "the request queued before acceptance was not delivered");

        Assert.That(handler.ResponseSizes, Has.Count.EqualTo(1));
        Assert.That(handler.Finishes,
            Is.EqualTo(new[] { RRReliableCompletionType.Normal }));
    }

    [Test]
    public void Request_WhenThePayloadIsExactlyTheMaximum_IsDeliveredEndToEnd()
    {
        using var scenario = new Scenario(requestTtlMs: 30000, responseTtlMs: 30000);
        scenario.ServerHandler.AutoRespond = true;
        scenario.ServerHandler.FinishAfterResponse = true;
        scenario.ServerHandler.EchoRequestSize = false;
        scenario.ServerHandler.ResponsePayloadSize = 8;
        scenario.Start();
        ClientLink client = scenario.StartClient();
        RecordingRRReliableRequestHandler handler = client.NewHandler();
        int outerMax = client.Client.MessageMaxByteSize;

        Assert.That(client.Client.Request(client.FrameOfSize(outerMax), handler),
            Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.PumpUntil(
                () => scenario.ServerHandler.RequestCount == 1, PumpRoundLimit),
            Is.True, "the maximum-size request was not delivered");

        Assert.That(scenario.ServerHandler.RequestSizes,
            Is.EqualTo(new[] { outerMax }));
        Assert.That(scenario.PumpUntil(() => handler.Finishes.Count == 1, PumpRoundLimit),
            Is.True, "the maximum-size request did not complete");

        Assert.That(handler.Finishes,
            Is.EqualTo(new[] { RRReliableCompletionType.Normal }));
    }

    [Test]
    public void Request_WhenThePayloadIsOneByteAboveTheMaximum_ReturnsMessageTooBig()
    {
        using var scenario = new Scenario(requestTtlMs: 30000, responseTtlMs: 30000);
        scenario.ServerHandler.AutoRespond = true;
        scenario.ServerHandler.FinishAfterResponse = true;
        scenario.ServerHandler.EchoRequestSize = false;
        scenario.ServerHandler.ResponsePayloadSize = 8;
        scenario.Start();
        ClientLink client = scenario.StartClient();
        RecordingRRReliableRequestHandler handler = client.NewHandler();
        int outerMax = client.Client.MessageMaxByteSize;

        Assert.That(client.Client.Request(client.FrameOfSize(8), handler),
            Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.PumpUntil(() => handler.Finishes.Count == 1, PumpRoundLimit),
            Is.True);

        int segmentsBefore = scenario.Network.ClientDataSegmentCount;
        int requestsBefore = scenario.ServerHandler.RequestCount;
        RecordingRRReliableRequestHandler oversizedHandler = client.NewHandler();

        Assert.That(client.Client.Request(
                client.FrameOfSize(outerMax + 1), oversizedHandler),
            Is.EqualTo(SendResult.MessageTooBig));

        scenario.PumpRounds(5);

        Assert.That(scenario.Network.ClientDataSegmentCount, Is.EqualTo(segmentsBefore),
            "an oversized request is rejected before any data segment is sent");
        Assert.That(scenario.ServerHandler.RequestCount, Is.EqualTo(requestsBefore));
    }

    [Test]
    public void Sessions_WhenTwoClientsAreActive_KeepIndependentHandlersAndSessions()
    {
        using var scenario = new Scenario();
        scenario.ServerHandler.AutoRespond = true;
        scenario.ServerHandler.FinishAfterResponse = true;
        scenario.ServerHandler.EchoRequestSize = false;
        scenario.ServerHandler.ResponsePayloadSize = 8;
        scenario.Start();
        ClientLink first = scenario.StartClient("converter-e2e-client-a");
        ClientLink second = scenario.StartClient("converter-e2e-client-b");
        RecordingRRReliableRequestHandler firstHandler = first.NewHandler();
        RecordingRRReliableRequestHandler secondHandler = second.NewHandler();

        Assert.That(first.Client.Request(first.FrameOfSize(8), firstHandler),
            Is.EqualTo(SendResult.Ok));
        Assert.That(second.Client.Request(second.FrameOfSize(8), secondHandler),
            Is.EqualTo(SendResult.Ok));

        Assert.That(scenario.PumpUntil(
                () => firstHandler.Finishes.Count == 1 &&
                      secondHandler.Finishes.Count == 1, PumpRoundLimit),
            Is.True, "both clients did not complete");

        Assert.That(firstHandler.Finishes,
            Is.EqualTo(new[] { RRReliableCompletionType.Normal }));
        Assert.That(secondHandler.Finishes,
            Is.EqualTo(new[] { RRReliableCompletionType.Normal }));
        Assert.That(scenario.Server.SessionCountForTests, Is.EqualTo(2));

        IReadOnlyList<IEndPoint> sources = scenario.ServerHandler.RequestSources;

        Assert.That(sources, Has.Count.EqualTo(2));
        Assert.That(sources[0], Is.Not.EqualTo(sources[1]),
            "each client keeps its own session and handler");
    }

    [Test]
    public void Session_WhenReaped_AllowsAFreshClientFromTheSameEndpoint()
    {
        using var scenario = new Scenario(requestTtlMs: 5000, responseTtlMs: 5000);
        scenario.ServerHandler.AutoRespond = true;
        scenario.ServerHandler.FinishAfterResponse = true;
        scenario.ServerHandler.EchoRequestSize = false;
        scenario.ServerHandler.ResponsePayloadSize = 8;
        scenario.Start();
        ClientLink client = scenario.StartClient("converter-reaped-client");
        RecordingRRReliableRequestHandler handler = client.NewHandler();

        Assert.That(client.Client.Request(client.FrameOfSize(8), handler),
            Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.PumpUntil(() => handler.Finishes.Count == 1, PumpRoundLimit),
            Is.True);
        Assert.That(scenario.Server.SessionCountForTests, Is.EqualTo(1));

        // Let the client settle so the server drains every already-sent poll before the idle
        // advance; otherwise that poll would refresh the session activity in the reaping pump.
        scenario.PumpRounds(3);

        scenario.Network.Advance(RRConverterProtocol.SessionIdleTimeoutMilliseconds);
        scenario.Server.PumpForTests();

        Assert.That(scenario.Server.SessionCountForTests, Is.Zero,
            "the idle session is reaped");

        client.Stop();
        client.PumpAfterStop();

        ClientLink fresh = scenario.StartClient("converter-reaped-client");
        Assert.That(scenario.PumpUntil(
                () => fresh.Client.HandshakeAcceptedForTests, PumpRoundLimit),
            Is.True, "the fresh client did not complete the handshake");
        Assert.That(scenario.Server.SessionCountForTests, Is.EqualTo(1),
            "a fresh client from the same endpoint starts a fresh session");

        RecordingRRReliableRequestHandler freshHandler = fresh.NewHandler();
        Assert.That(fresh.Client.Request(fresh.FrameOfSize(8), freshHandler),
            Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.PumpUntil(
                () => freshHandler.Finishes.Count == 1, PumpRoundLimit),
            Is.True);

        Assert.That(freshHandler.Finishes,
            Is.EqualTo(new[] { RRReliableCompletionType.Normal }));
    }

    [Test]
    public void Handshake_WhenThePeerNeverAnswers_LeavesTheTransportInvalid()
    {
        using var scenario = new Scenario();
        scenario.Network.DropHandshakeRequests = true;
        scenario.Start();
        ClientLink client = scenario.StartClient();

        client.Client.PumpForTests();
        scenario.Network.Advance(DefaultRequestTtlMilliseconds);
        client.Client.PumpForTests();

        Assert.That(client.Client.IsValid, Is.False);
        Assert.That(client.StopCount, Is.EqualTo(1));
        Assert.That(client.Stopped[0], Is.InstanceOf<ChainFail>());
        Assert.That(((ChainFail)client.Stopped[0]).Reason, Is.InstanceOf<TimeOut>());
        Assert.That(scenario.Server.SessionCountForTests, Is.Zero);
    }

    [Test]
    public void Converter_WhenTheInnerTransportHasTheWrongType_ThrowsArgumentException()
    {
        var converter = new RRUnreliableToRRReliableConverter();
        Func<ITransport> conversion = converter.Convert(() => new WrongTransport());

        Assert.Throws<ArgumentException>(() => conversion());
    }

    [Test]
    public void Converter_WhenUsedWithTheProductionPump_RunsBothRolesAndAppliesTheOverrides()
    {
        int testThread = Environment.CurrentManagedThreadId;
        var network = new FakeRRUnreliableNetwork();
        var innerClientMemory = new MemoryRental();
        var innerServerMemory = new MemoryRental();
        var clientMemory = new TrackingMemoryRental();
        var serverMemory = new TrackingMemoryRental();
        var consumer = new RecordingLogConsumer();
        var logger = new Logger(new ILogConsumer[] { consumer });
        var innerLogger = new Logger(Array.Empty<ILogConsumer>());
        var converter = new RRUnreliableToRRReliableConverter();

        Func<ITransport> clientFactory = converter.Convert(
            () => new FakeRRUnreliableClient(network, "public-converter-client",
                TimeSpan.FromMilliseconds(30000), innerLogger, innerClientMemory,
                network.Clock),
            clientMemory, logger);
        Func<ITransport> serverFactory = converter.Convert(
            () => new FakeRRUnreliableServer(network, TimeSpan.FromMilliseconds(30000),
                innerLogger, innerServerMemory, network.Clock),
            serverMemory, logger);

        var server = (RRUnreliableToRRReliableServer)serverFactory();
        var client = (RRUnreliableToRRReliableClient)clientFactory();

        try
        {
            Assert.That(server, Is.Not.Null);
            Assert.That(client, Is.Not.Null);
            Assert.That(client.Type, Is.EqualTo(TransportType.RRReliable));
            Assert.That(server.Type, Is.EqualTo(TransportType.RRReliable));
            Assert.That(client.Memory, Is.SameAs(clientMemory),
                "the converter applies the client memory override");
            Assert.That(server.Memory, Is.SameAs(serverMemory),
                "the converter applies the server memory override");

            client.Log.w("rr-converter-client-log-override");
            server.Log.w("rr-converter-server-log-override");

            Assert.That(consumer.Messages,
                Has.Some.Contains("rr-converter-client-log-override"));
            Assert.That(consumer.Messages,
                Has.Some.Contains("rr-converter-server-log-override"));

            var handler = new ScriptedRRReliableServerHandler(serverMemory)
            {
                AutoRespond = true,
                FinishAfterResponse = true,
                EchoRequestSize = false,
                ResponsePayloadSize = 8
            };

            Assert.That(server.Init(handler), Is.True);
            Assert.That(server.Start(_ => { }), Is.True);
            Assert.That(client.Start(_ => { }), Is.True);

            var requestHandler = new RecordingRRReliableRequestHandler();
            UnionDataList frame = clientMemory.CollectablePool.Acquire<UnionDataList>();
            frame.PutLast(new UnionData(new MultiRefByteArray(new byte[16])));
            Assert.That(client.Request(frame, requestHandler),
                Is.EqualTo(SendResult.Ok));

            Assert.That(requestHandler.WaitForFinish(5000), Is.True);
            Assert.That(requestHandler.Finishes,
                Is.EqualTo(new[] { RRReliableCompletionType.Normal }));
            Assert.That(client.PumpThreadIdForTests, Is.Not.Zero);
            Assert.That(client.PumpThreadIdForTests, Is.Not.EqualTo(testThread));
            Assert.That(server.PumpThreadIdForTests, Is.Not.Zero);
            Assert.That(server.PumpThreadIdForTests, Is.Not.EqualTo(testThread));
        }
        finally
        {
            client.Stop();
            server.Stop();
            logger.Dispose();
        }
    }

    /// <summary>
    /// Builds a frame with an array payload plus trailing booleans whose serialized size is exactly
    /// <paramref name="totalSize"/>.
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

    private sealed class Scenario : IDisposable
    {
        private readonly object _stopLock = new();
        private readonly List<StopReason> _stopped = new();
        private readonly List<ClientLink> _clients = new();
        private readonly Logger _logger = new(Array.Empty<ILogConsumer>());
        private readonly MemoryRental _innerServerMemory = new();
        private readonly TrackingMemoryRental _serverMemory = new();
        private int _stopCount;

        public Scenario(int requestTtlMs = DefaultRequestTtlMilliseconds,
            int responseTtlMs = DefaultResponseTtlMilliseconds)
        {
            RequestTtlMs = requestTtlMs;
            ResponseTtlMs = responseTtlMs;
            Network = new FakeRRUnreliableNetwork();
            InnerServer = new FakeRRUnreliableServer(Network,
                TimeSpan.FromMilliseconds(responseTtlMs), _logger, _innerServerMemory,
                Network.Clock);
            Server = new RRUnreliableToRRReliableServer(InnerServer, _serverMemory, _logger,
                Network.TimerFactory, Network.Clock, false, work => work());
            ServerHandler = new ScriptedRRReliableServerHandler(_serverMemory);
            Assert.That(Server.Init(ServerHandler), Is.True);
        }

        public FakeRRUnreliableNetwork Network { get; }

        public FakeRRUnreliableServer InnerServer { get; }

        public RRUnreliableToRRReliableServer Server { get; }

        public ScriptedRRReliableServerHandler ServerHandler { get; }

        public ILogger Logger => _logger;

        public int RequestTtlMs { get; }

        public int ResponseTtlMs { get; }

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
            Assert.That(Server.Start(reason =>
            {
                lock (_stopLock)
                {
                    _stopped.Add(reason);
                }

                Interlocked.Increment(ref _stopCount);
            }), Is.True);
        }

        public ClientLink StartClient(string clientId = "converter-e2e-client")
        {
            var client = new ClientLink(this, clientId);
            client.Start();
            _clients.Add(client);
            return client;
        }

        public void PumpAll()
        {
            Server.PumpForTests();

            for (int i = 0; i < _clients.Count; i++)
            {
                _clients[i].Client.PumpForTests();
            }
        }

        public void PumpRounds(int rounds)
        {
            for (int i = 0; i < rounds; i++)
            {
                PumpAll();
            }
        }

        public bool PumpUntil(Func<bool> condition, int maxRounds)
        {
            if (condition())
            {
                return true;
            }

            for (int i = 0; i < maxRounds; i++)
            {
                PumpAll();

                // Give the reusable core's dispatch and callback threads a chance to run before
                // the next synchronous pump round.
                Thread.Yield();

                if (condition())
                {
                    return true;
                }
            }

            return condition();
        }

        public void Dispose()
        {
            for (int i = 0; i < _clients.Count; i++)
            {
                _clients[i].Stop();
            }

            try
            {
                Server.Stop();
            }
            catch (Exception)
            {
                // The test already observed the stop result.
            }

            for (int i = 0; i < _clients.Count; i++)
            {
                _clients[i].PumpAfterStop();
            }

            Server.PumpForTests();
            _logger.Dispose();
        }
    }

    private sealed class ClientLink
    {
        private readonly Scenario _scenario;
        private readonly object _stopLock = new();
        private readonly List<StopReason> _stopped = new();
        private readonly MemoryRental _innerMemory = new();
        private int _stopCount;

        public ClientLink(Scenario scenario, string clientId)
        {
            _scenario = scenario;
            Inner = new FakeRRUnreliableClient(scenario.Network, clientId,
                TimeSpan.FromMilliseconds(scenario.RequestTtlMs), ScenarioLogger,
                _innerMemory, scenario.Network.Clock);
            Client = new RRUnreliableToRRReliableClient(Inner, Memory, ScenarioLogger,
                scenario.Network.TimerFactory, scenario.Network.Clock, false,
                RRConverterProtocol.HandlerPoolCapacity, work => work());
        }

        public FakeRRUnreliableClient Inner { get; }

        public RRUnreliableToRRReliableClient Client { get; }

        public TrackingMemoryRental Memory { get; } = new();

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

        private ILogger ScenarioLogger => _scenario.Logger;

        public void Start()
        {
            Assert.That(Client.Start(reason =>
            {
                lock (_stopLock)
                {
                    _stopped.Add(reason);
                }

                Interlocked.Increment(ref _stopCount);
            }), Is.True);
        }

        public RecordingRRReliableRequestHandler NewHandler()
        {
            return new RecordingRRReliableRequestHandler();
        }

        public UnionDataList FrameOfSize(int totalSize)
        {
            return RRUnreliableToRRReliableTests.FrameOfSize(Memory.CollectablePool, totalSize);
        }

        public void Stop()
        {
            try
            {
                Client.Stop();
            }
            catch (Exception)
            {
                // The test already observed the stop result.
            }
        }

        public void PumpAfterStop()
        {
            try
            {
                Client.PumpForTests();
            }
            catch (Exception)
            {
                // The test already observed the stop result.
            }
        }
    }

    /// <summary>
    /// A minimal transport that is neither an unreliable RR client nor an unreliable RR server.
    /// </summary>
    private sealed class WrongTransport : ITransport
    {
        public TransportType Type => TransportType.RawReliable;

        public string Name => "wrong-transport";

        public bool IsValid => true;

        public bool IsStarted => false;

        public ILogger Log => VoidLogger.Instance;

        public IMemoryRental Memory => MemoryRental.Shared;

        public bool Start(Action<StopReason> onStopped)
        {
            return false;
        }

        public bool Stop(StopReason? reason = null)
        {
            return false;
        }

        public void GetControls(List<IControl> dst, Predicate<IControl>? predicate = null)
        {
        }
    }

    private sealed class RecordingLogConsumer : ILogConsumer
    {
        private readonly List<string> _messages = new();

        public IReadOnlyList<string> Messages => _messages;

        public void Message(MessageData logMessage)
        {
            var writer = new StringWriter();
            logMessage.WriteMessageTo(writer);
            _messages.Add(writer.ToString());
        }

        public void AddRef()
        {
        }

        public void Release()
        {
        }
    }
}
