using Actuarius.Memory;
using Pontifex.Converters;
using Pontifex.Endpoints;
using Pontifex.RR.Reliable;
using Pontifex.RR.Unreliable.Direct;
using Pontifex.Tests.RR.RRUnreliableToRRReliable.Harness;
using Scriba;

namespace Pontifex.Tests.RR.RRUnreliableToRRReliable;

/// <summary>
/// End-to-end conversion of the internal in-process RR unreliable Direct pair into the RR reliable
/// contract with the production pump of the public converter.
/// </summary>
[TestFixture]
[Category("Direct.RRConverter")]
[Category("Direct.RRConverter.Integration")]
public sealed class RRUnreliableToRRReliableDirectTests
{
    /// <summary>A few KiB stay well below the delivery-manager single-chunk limit.</summary>
    private const int FewKiBPayloadSize = 4096;

    private static readonly ILogger Logger = new Logger([]);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly List<ITransport> _transports = new();
    private readonly List<IDisposable> _disposables = new();

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        Logger.Dispose();
    }

    [TearDown]
    public void TearDown()
    {
        for (int i = _transports.Count - 1; i >= 0; i--)
        {
            _transports[i].Stop();
        }

        _transports.Clear();

        for (int i = _disposables.Count - 1; i >= 0; i--)
        {
            _disposables[i].Dispose();
        }

        _disposables.Clear();
    }

    [Test]
    public void Request_WhenAnsweredWithTwoResponsesAndFinish_DeliversOrderedResponsesAndNormalFinish()
    {
        ConverterPair pair = StartConvertedPair();
        RecordingConverterClientHandler handler = pair.NewClientHandler();

        Assert.That(pair.Client.Request(
                ConverterTestMessages.PayloadOfSize(
                    MemoryRental.Shared.CollectablePool, FewKiBPayloadSize), handler),
            Is.EqualTo(SendResult.Ok));

        Assert.That(pair.ServerHandler.Requested.Wait(Timeout), Is.True,
            "the converted server did not receive the few-KiB request");
        Assert.That(pair.ServerHandler.LastRequestSize, Is.EqualTo(FewKiBPayloadSize),
            "the single-chunk payload must reach the server unchanged");

        Assert.That(pair.ServerHandler.Respond(101), Is.EqualTo(SendResult.Ok));
        Assert.That(pair.ServerHandler.Respond(102), Is.EqualTo(SendResult.Ok));
        Assert.That(pair.ServerHandler.Complete(), Is.EqualTo(SendResult.Ok));

        Assert.That(handler.WaitForFinish(Timeout), Is.True,
            "the client did not observe the completion");

        Assert.Multiple(() =>
        {
            Assert.That(handler.ResponseValues, Is.EqualTo(new[] { 101, 102 }),
                "responses must arrive in the order the server sent them");
            Assert.That(handler.Finishes,
                Is.EqualTo(new[] { RRReliableCompletionType.Normal }));
        });
    }

    [Test]
    public void ConvertedTransports_ReportTheReliableTypeAndStartTheProductionPump()
    {
        int testThread = Environment.CurrentManagedThreadId;
        ConverterPair pair = StartConvertedPair();
        RecordingConverterClientHandler handler = pair.NewClientHandler();

        Assert.That(pair.Client.Request(
                ConverterTestMessages.PayloadOfSize(
                    MemoryRental.Shared.CollectablePool, FewKiBPayloadSize), handler),
            Is.EqualTo(SendResult.Ok));
        Assert.That(pair.ServerHandler.Requested.Wait(Timeout), Is.True,
            "the converted server did not receive the request");

        Assert.That(pair.ServerHandler.Complete(), Is.EqualTo(SendResult.Ok));
        Assert.That(handler.WaitForFinish(Timeout), Is.True,
            "the converted pair did not complete the request");

        Assert.Multiple(() =>
        {
            Assert.That(pair.Client.Type, Is.EqualTo(TransportType.RRReliable));
            Assert.That(pair.Server.Type, Is.EqualTo(TransportType.RRReliable));
            Assert.That(pair.Client.PumpThreadIdForTests, Is.Not.Zero,
                "the client production pump must start without PumpForTests");
            Assert.That(pair.Client.PumpThreadIdForTests, Is.Not.EqualTo(testThread),
                "the client pump must not run on the test thread");
            Assert.That(pair.Server.PumpThreadIdForTests, Is.Not.Zero,
                "the server production pump must start without PumpForTests");
            Assert.That(pair.Server.PumpThreadIdForTests, Is.Not.EqualTo(testThread),
                "the server pump must not run on the test thread");
        });
    }

    [Test]
    public void Request_WhenCanceled_CompletesOnceAsCanceled()
    {
        ConverterPair pair = StartConvertedPair();
        RecordingConverterClientHandler handler = pair.NewClientHandler();

        Assert.That(pair.Client.Request(
                ConverterTestMessages.PayloadOfSize(
                    MemoryRental.Shared.CollectablePool, 64), handler),
            Is.EqualTo(SendResult.Ok));
        Assert.That(pair.ServerHandler.Requested.Wait(Timeout), Is.True,
            "the converted server did not receive the request");

        handler.Cancel();

        Assert.That(handler.WaitForFinish(Timeout), Is.True,
            "the client did not observe the cancellation");
        Assert.That(handler.Finishes,
            Is.EqualTo(new[] { RRReliableCompletionType.Canceled }),
            "cancellation completes the request exactly once");
    }

    [Test]
    public void Request_WhenTheClientStops_CompletesAsFailed()
    {
        ConverterPair pair = StartConvertedPair();
        RecordingConverterClientHandler handler = pair.NewClientHandler();

        Assert.That(pair.Client.Request(
                ConverterTestMessages.PayloadOfSize(
                    MemoryRental.Shared.CollectablePool, 64), handler),
            Is.EqualTo(SendResult.Ok));
        Assert.That(pair.ServerHandler.Requested.Wait(Timeout), Is.True,
            "the converted server did not receive the request");

        Assert.That(pair.Client.Stop(), Is.True);
        Assert.That(handler.WaitForFinish(Timeout), Is.True,
            "the stop did not complete the pending request");
        Assert.That(handler.Finishes,
            Is.EqualTo(new[] { RRReliableCompletionType.Failed }),
            "a stop completes every pending request as Failed");
    }

    /// <summary>
    /// Creates the inner Direct pair, converts both roles with the public converter, binds the
    /// converted server handler, and starts the converted server and client.
    /// </summary>
    private ConverterPair StartConvertedPair()
    {
        string name = "rr-converter-direct-" + Guid.NewGuid().ToString("N");
        var innerServer = new RRUnreliableDirectServer(
            name, TimeSpan.FromSeconds(30), Logger, MemoryRental.Shared);
        var innerClient = new RRUnreliableDirectClient(
            new StringEndPoint(name), TimeSpan.FromSeconds(30), Logger, MemoryRental.Shared);
        var converter = new RRUnreliableToRRReliableConverter();
        var server = (RRUnreliableToRRReliableServer)converter.Convert(() => innerServer)();
        var client = (RRUnreliableToRRReliableClient)converter.Convert(() => innerClient)();
        var serverHandler = new RecordingConverterServerHandler(MemoryRental.Shared);

        Assert.That(server.Init(serverHandler), Is.True);
        Assert.That(server.Start(_ => { }), Is.True);
        Assert.That(client.Start(_ => { }), Is.True);

        _transports.Add(client);
        _transports.Add(server);
        _disposables.Add(serverHandler);

        return new ConverterPair(client, server, serverHandler, _disposables);
    }

    private sealed class ConverterPair
    {
        private readonly List<IDisposable> _disposables;

        public ConverterPair(
            RRUnreliableToRRReliableClient client,
            RRUnreliableToRRReliableServer server,
            RecordingConverterServerHandler serverHandler,
            List<IDisposable> disposables)
        {
            Client = client;
            Server = server;
            ServerHandler = serverHandler;
            _disposables = disposables;
        }

        public RRUnreliableToRRReliableClient Client { get; }

        public RRUnreliableToRRReliableServer Server { get; }

        public RecordingConverterServerHandler ServerHandler { get; }

        public RecordingConverterClientHandler NewClientHandler()
        {
            var handler = new RecordingConverterClientHandler();
            _disposables.Add(handler);
            return handler;
        }
    }
}
