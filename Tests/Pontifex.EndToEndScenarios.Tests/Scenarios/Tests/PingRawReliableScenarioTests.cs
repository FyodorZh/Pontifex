using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.EndToEndScenarios.Scenarios.Ping;
using Pontifex.EndToEndScenarios.Scenarios.Harness;
using Pontifex.StopReasons;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.EndToEndScenarios.Scenarios;

[TestFixture]
[Category("EndToEnd.PingScenario")]
[Category("EndToEnd.PingScenario.RawReliable")]
public sealed class PingRawReliableScenarioTests
{

    [Test]
    public async Task Null_duration_performs_exactly_one_validated_exchange()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            var client = await StartAndConnectAsync(source);

            await worker;

            Assert.Multiple(() =>
            {
                Assert.That(client.Endpoint!.SendCount, Is.EqualTo(1));
                Assert.That(source.Server!.Sessions.Single().Endpoint.SendCount, Is.EqualTo(1));
            });
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }


    [Test]
    public async Task Second_ping_is_sent_after_the_first_pong_without_advancing_the_clock()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10, TimeSpan.FromSeconds(2));
        var (source, server) = await StartServerAsync(scenario);
        using var stop = new CancellationTokenSource();
        try
        {
            var worker = RunWorker(scenario, source, clock, stop.Token);
            await StartAndConnectAsync(source);
            var session = source.Server!.Sessions.Single();

            // There is no inter-operation delay, so the replacement Ping follows
            // the confirmed Pong immediately.
            await session.Endpoint.WaitForSendCountAsync(2);

            stop.Cancel();
            await worker;

            Assert.That(session.Endpoint.SendCount, Is.GreaterThanOrEqualTo(2));
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }


    [Test]
    public void Payload_below_ten_is_rejected()
    {
        Assert.That(
            () => _ = new PingRawReliableScenario(9),
            Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void Duration_is_preserved()
    {
        var duration = TimeSpan.FromSeconds(2);
        var scenario = NewScenario(10, duration);

        Assert.That(scenario.Duration, Is.EqualTo(duration));
    }

    [Test]
    public void Default_configuration_uses_two_in_flight_pings_and_ten_second_timeout()
    {
        var scenario = new PingRawReliableScenario(10);

        Assert.Multiple(() =>
        {
            Assert.That(scenario.MaxPingsInProgress, Is.EqualTo(1));
            Assert.That(scenario.Timeout, Is.EqualTo(TimeSpan.FromSeconds(10)));
        });
    }

    [Test]
    public void Timeout_outside_allowed_range_is_rejected()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                () => _ = new PingRawReliableScenario(10, timeout: TimeSpan.Zero),
                Throws.TypeOf<ArgumentOutOfRangeException>()
                    .With.Property("ParamName").EqualTo("timeout"));
            Assert.That(
                () => _ = new PingRawReliableScenario(
                    10,
                    timeout: TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1)),
                Throws.TypeOf<ArgumentOutOfRangeException>()
                    .With.Property("ParamName").EqualTo("timeout"));
        });
    }

    [TestCase(0)]
    [TestCase(0.5)]
    [TestCase(24 * 60 * 60 + 1)]
    public void Duration_outside_one_second_and_twenty_four_hours_is_rejected(double seconds)
    {
        Assert.That(
            () => _ = NewScenario(10, TimeSpan.FromSeconds(seconds)),
            Throws.TypeOf<ArgumentOutOfRangeException>()
                .With.Property("ParamName").EqualTo("duration"));
    }

    [Test]
    public async Task Delayed_client_terminal_callbacks_are_awaited()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            client.HoldTerminalCallbacks = true;
            await client.Started.Task;
            client.Connect(source.Server!.ConnectSession());

            await client.StopCalled;
            Assert.That(worker.IsCompleted, Is.False,
                "the worker must wait for the delayed terminal handler callback");

            client.ReleaseTerminalCallbacks();
            await worker;
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Corrupt_pong_fails()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            var session = source.Server!.ConnectSession();
            session.Endpoint.Deliver = payload =>
            {
                payload.Release();
                client.DeliverToClient(PingPayload.Create(source.Memory, 10, 999));
            };
            await client.Started.Task;
            client.Connect(session);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure, Is.TypeOf<InvalidOperationException>());
            Assert.That(failure.Message, Does.Contain("Pong"));
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Connection_timeout_fails_when_the_client_never_connects()
    {
        var timeout = TimeSpan.FromSeconds(5);
        var clock = new TestClock();
        var scenario = NewScenario(10, timeout: timeout);
        var (source, server) = await StartServerAsync(scenario);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            await client.Started.Task;

            await clock.WaitForTimerRegistrationAsync(1);
            clock.Advance(timeout);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("did not connect"));
            Assert.That(clock.PendingTimerCount, Is.Zero);
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Lost_pong_times_out_and_fails()
    {
        var timeout = TimeSpan.FromSeconds(5);
        var clock = new TestClock();
        var scenario = NewScenario(10, timeout: timeout);
        var (source, server) = await StartServerAsync(scenario);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            var session = source.Server!.ConnectSession();
            session.Endpoint.Deliver = payload => payload.Release();
            await client.Started.Task;
            client.Connect(session);
            await session.Received;

            await clock.WaitForTimerRegistrationAsync(2);
            clock.Advance(timeout);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("Pong"));
            Assert.That(clock.PendingTimerCount, Is.Zero);
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Corrupt_request_disconnects_server_and_fails()
    {
        var timeout = TimeSpan.FromSeconds(5);
        var clock = new TestClock();
        var scenario = NewScenario(10, timeout: timeout);
        var (source, server) = await StartServerAsync(scenario);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            var session = source.Server!.ConnectSession();
            client.ConfigureEndpoint = endpoint =>
            {
                Action<UnionDataList> next = endpoint.Deliver!;
                endpoint.Deliver = payload =>
                {
                    var bytes = (MultiRefByteArray)payload.Elements[0].Bytes!;
                    bytes[5] ^= 0xFF;
                    next(payload);
                };
            };
            await client.Started.Task;
            client.Connect(session);
            await session.Received;

            Assert.That(session.Endpoint.Connected, Is.False);

            await clock.WaitForTimerRegistrationAsync(2);
            clock.Advance(timeout);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("Pong"));
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Unexpected_client_stop_after_final_exchange_fails()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            var session = source.Server!.ConnectSession();
            session.Endpoint.Deliver = payload =>
            {
                payload.Release();
                client.DeliverToClient(PingPayload.Create(source.Memory, 10, 0));
                client.Stop(new UserIntention("test", "unexpected stop after final exchange"));
            };
            await client.Started.Task;
            client.Connect(session);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("stopped unexpectedly"));
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Duplicate_pong_during_teardown_fails()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario, tracking);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            client.HoldTerminalCallbacks = true;
            await client.Started.Task;
            client.Connect(source.Server!.ConnectSession());
            await client.StopCalled;

            client.DeliverToClient(PingPayload.Create(tracking, 10, 0));
            client.ReleaseTerminalCallbacks();

            Exception failure = await CaptureFailureAsync(worker);
            Assert.Multiple(() =>
            {
                Assert.That(failure.Message, Does.Contain("Pong"));
                Assert.That(failure.InnerException!.Message, Does.Contain("unexpected"));
            });
        }
        finally
        {
            await DisposeServerAsync(server);
        }

        Assert.That(tracking.Acquired, Is.GreaterThan(0));
        Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
    }

    [Test]
    public async Task Cleanup_wait_times_out_when_terminal_callbacks_are_missing()
    {
        var timeout = TimeSpan.FromSeconds(5);
        var clock = new TestClock();
        var scenario = NewScenario(10, timeout: timeout);
        var (source, server) = await StartServerAsync(scenario);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            client.HoldTerminalCallbacks = true;
            await client.Started.Task;
            client.Connect(source.Server!.ConnectSession());
            await client.StopCalled;

            await clock.WaitForTimerRegistrationAsync(2);
            clock.Advance(timeout);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("terminal callbacks"));

            client.ReleaseTerminalCallbacks();
            Assert.That(clock.PendingTimerCount, Is.Zero);
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Duplicate_pong_after_exchange_completion_fails()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario, tracking);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            var session = source.Server!.ConnectSession();
            session.Endpoint.Deliver = payload =>
            {
                payload.Release();
                client.DeliverToClient(PingPayload.Create(tracking, 10, 0));
                client.DeliverToClient(PingPayload.Create(tracking, 10, 0));
            };
            await client.Started.Task;
            client.Connect(session);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.Multiple(() =>
            {
                Assert.That(failure.Message, Does.Contain("Pong"));
                Assert.That(failure.InnerException!.Message, Does.Contain("unexpected"));
            });
        }
        finally
        {
            await DisposeServerAsync(server);
        }

        Assert.That(tracking.Acquired, Is.GreaterThan(0));
        Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
    }

    [Test]
    public async Task Default_window_detects_reordered_pongs()
    {
        var clock = new TestClock();
        var scenario = new PingRawReliableScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            var session = source.Server!.ConnectSession();
            var heldPongs = new List<UnionDataList>();
            session.Endpoint.Deliver = payload =>
            {
                lock (heldPongs)
                {
                    heldPongs.Add(payload);
                }
            };
            await client.Started.Task;
            client.Connect(session);
            await session.Endpoint.WaitForSendCountAsync(2);

            UnionDataList first;
            UnionDataList second;
            lock (heldPongs)
            {
                first = heldPongs[0];
                second = heldPongs[1];
            }

            client.DeliverToClient(second);
            client.DeliverToClient(first);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("Pong"));
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Server_echo_abandonment_releases_the_payload_without_throwing()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario, tracking);
        try
        {
            var session = source.Server!.ConnectSession();
            session.Endpoint.Connected = false;
            UnionDataList payload = PingPayload.Create(tracking, 10, 0);

            Assert.DoesNotThrow(() => session.Handler.OnReceived(payload));

            Assert.Multiple(() =>
            {
                Assert.That(payload.IsAlive, Is.False);
                Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
            });
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }



    [Test]
    public async Task Successful_exchange_owns_every_rented_message()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario, tracking);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await StartAndConnectAsync(source);
            await worker;
        }
        finally
        {
            await DisposeServerAsync(server);
        }

        Assert.That(tracking.Acquired, Is.GreaterThan(0));
        Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
    }

    [Test]
    public async Task Corrupt_pong_owns_every_rented_message()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario, tracking);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            var session = source.Server!.ConnectSession();
            session.Endpoint.Deliver = payload =>
            {
                payload.Release();
                client.DeliverToClient(PingPayload.Create(tracking, 10, 999));
            };
            await client.Started.Task;
            client.Connect(session);

            await CaptureFailureAsync(worker);
        }
        finally
        {
            await DisposeServerAsync(server);
        }

        Assert.That(tracking.Acquired, Is.GreaterThan(0));
        Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
    }

    [Test]
    public async Task Cancellation_owns_every_rented_message()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(10, TimeSpan.FromSeconds(2));
        var (source, server) = await StartServerAsync(scenario, tracking);
        using var stop = new CancellationTokenSource();
        try
        {
            var worker = RunWorker(scenario, source, clock, stop.Token);
            await StartAndConnectAsync(source);
            var session = source.Server!.Sessions.Single();
            await session.Endpoint.WaitForSendCountAsync(1);

            stop.Cancel();
            await worker;
        }
        finally
        {
            await DisposeServerAsync(server);
        }

        Assert.That(tracking.Acquired, Is.GreaterThan(0));
        Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
    }

    [Test]
    public async Task Invalid_message_releases_the_payload_exactly_once()
    {
        await RunFailingSendAsync(
            endpoint => endpoint.SendResult = SendResult.InvalidMessage,
            "InvalidMessage");
    }

    [Test]
    public async Task Other_non_ok_send_results_release_the_payload_exactly_once()
    {
        await RunFailingSendAsync(
            endpoint => endpoint.SendResult = SendResult.NotConnected,
            "NotConnected");
    }

    [Test]
    public async Task Throwing_client_send_releases_the_payload_exactly_once()
    {
        await RunFailingSendAsync(
            endpoint => endpoint.SendThrows = true,
            "refused");
    }

    [Test]
    public async Task Throwing_server_echo_releases_the_payload_exactly_once()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario, tracking);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            var session = source.Server!.ConnectSession();
            session.Endpoint.SendThrows = true;
            await client.Started.Task;
            client.Connect(session);
            await session.Received;

            client.Stop(new UserIntention("test", "stop after echo abandonment"));
            await CaptureFailureAsync(worker);
        }
        finally
        {
            await DisposeServerAsync(server);
        }

        Assert.That(tracking.Acquired, Is.GreaterThan(0));
        Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
    }

    [Test]
    public async Task Server_init_failure_stops_the_partial_transport()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var source = new FakeRawReliableTransportSource();
        var fakeServer = new FakeRawReliableServer { InitResult = false };
        source.ServerOverride = fakeServer;

        Exception failure = await CaptureFailureAsync(
            () => ScenarioServer.StartAsync(scenario, source, source.Memory, source.Logger));

        Assert.Multiple(() =>
        {
            Assert.That(failure, Is.TypeOf<InvalidOperationException>());
            Assert.That(fakeServer.InitCalls, Is.EqualTo(1));
            Assert.That(fakeServer.StartCalls, Is.Zero);
            Assert.That(fakeServer.StopCalls, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Server_start_failure_stops_the_partial_transport()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var source = new FakeRawReliableTransportSource();
        var fakeServer = new FakeRawReliableServer { StartResult = false };
        source.ServerOverride = fakeServer;

        Exception failure = await CaptureFailureAsync(
            () => ScenarioServer.StartAsync(scenario, source, source.Memory, source.Logger));

        Assert.Multiple(() =>
        {
            Assert.That(failure, Is.TypeOf<InvalidOperationException>());
            Assert.That(fakeServer.InitCalls, Is.EqualTo(1));
            Assert.That(fakeServer.StartCalls, Is.EqualTo(1));
            Assert.That(fakeServer.StopCalls, Is.EqualTo(1));
            Assert.That(fakeServer.Started.Task.IsCompleted, Is.False);
        });
    }

    [Test]
    public async Task Client_init_failure_stops_the_partial_transport()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        var fakeClient = new FakeRawReliableClient { InitResult = false };
        source.ClientFactory = () => fakeClient;
        try
        {
            Exception failure = await CaptureFailureAsync(
                RunWorker(scenario, source, clock));

            Assert.Multiple(() =>
            {
                Assert.That(failure, Is.TypeOf<InvalidOperationException>());
                Assert.That(fakeClient.InitCalls, Is.EqualTo(1));
                Assert.That(fakeClient.StartCalls, Is.Zero);
                Assert.That(fakeClient.StopCalls, Is.EqualTo(1));
            });
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Client_start_failure_stops_the_partial_transport()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        var fakeClient = new FakeRawReliableClient { StartResult = false };
        source.ClientFactory = () => fakeClient;
        try
        {
            Exception failure = await CaptureFailureAsync(
                RunWorker(scenario, source, clock));

            Assert.Multiple(() =>
            {
                Assert.That(failure, Is.TypeOf<InvalidOperationException>());
                Assert.That(fakeClient.InitCalls, Is.EqualTo(1));
                Assert.That(fakeClient.StartCalls, Is.EqualTo(1));
                Assert.That(fakeClient.StopCalls, Is.EqualTo(1));
                Assert.That(fakeClient.Started.Task.IsCompleted, Is.False);
            });
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public void Negative_max_pings_in_progress_is_rejected()
    {
        Assert.That(
            () => _ = NewScenario(10, maxPingsInProgress: -1),
            Throws.TypeOf<ArgumentOutOfRangeException>()
                .With.Property("ParamName").EqualTo("maxPingsInProgress"));
    }

    [Test]
    public async Task Null_duration_sends_the_full_window_and_waits_for_pongs()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10, maxPingsInProgress: 3);
        var (source, server) = await StartServerAsync(scenario);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            var client = await StartAndConnectAsync(source);

            await worker;

            Assert.Multiple(() =>
            {
                Assert.That(client.Endpoint!.SendCount, Is.EqualTo(4));
                Assert.That(source.Server!.Sessions.Single().Endpoint.SendCount, Is.EqualTo(4));
            });
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Max_pings_in_progress_starts_the_full_window_before_any_pong()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10, TimeSpan.FromSeconds(10), maxPingsInProgress: 3);
        var (source, server) = await StartServerAsync(scenario);
        using var stop = new CancellationTokenSource();
        try
        {
            var worker = RunWorker(scenario, source, clock, stop.Token);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            await client.Started.Task;
            var session = source.Server!.ConnectSession();
            var heldPongs = new List<UnionDataList>();
            session.Endpoint.Deliver = payload =>
            {
                lock (heldPongs)
                {
                    heldPongs.Add(payload);
                }
            };
            client.Connect(session);

            // maxPingsInProgress = 3 means four unconfirmed Pings are allowed.
            await client.Endpoint!.WaitForSendCountAsync(4);
            Assert.Multiple(() =>
            {
                Assert.That(client.Endpoint.SendCount, Is.EqualTo(4));
                Assert.That(session.Endpoint.SendCount, Is.EqualTo(4));
            });

            UnionDataList firstPong;
            lock (heldPongs)
            {
                firstPong = heldPongs[0];
                heldPongs.RemoveAt(0);
            }

            client.DeliverToClient(firstPong);
            await client.Endpoint.WaitForSendCountAsync(5);
            Assert.That(client.Endpoint.SendCount, Is.EqualTo(5));

            stop.Cancel();
            await worker;
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Server_rejects_invalid_ping_payload_and_logs_error()
    {
        var clock = new TestClock();
        var consumer = new ErrorRecordingConsumer();
        var logger = new Logger(new ILogConsumer[] { consumer });
        var scenario = NewScenario(10);
        var source = new FakeRawReliableTransportSource(logger: logger);
        ScenarioServer server = await ScenarioServer.StartAsync(
            scenario,
            source,
            source.Memory,
            source.Logger);
        try
        {
            var session = source.Server!.ConnectSession();
            UnionDataList invalid = PingPayload.Create(source.Memory, 10, 5);

            session.Handler.OnReceived(invalid);

            Assert.Multiple(() =>
            {
                Assert.That(consumer.HasError, Is.True);
                Assert.That(consumer.FirstError, Does.Contain("invalid Ping payload"));
                Assert.That(invalid.IsAlive, Is.False);
                Assert.That(session.Endpoint.SendCount, Is.Zero);
                Assert.That(session.Endpoint.Connected, Is.False);
            });
        }
        finally
        {
            await server.DisposeAsync();
        }

        await Task.CompletedTask;
    }

    private static PingRawReliableScenario NewScenario(
        int payloadSize,
        TimeSpan? duration = null,
        int maxPingsInProgress = 0,
        TimeSpan? timeout = null)
    {
        return new PingRawReliableScenario(
            payloadSize,
            duration,
            maxPingsInProgress,
            timeout);
    }

    private static Task RunWorker(
        PingRawReliableScenario scenario,
        FakeRawReliableTransportSource source,
        TestClock clock,
        CancellationToken cancellationToken = default)
    {
        return scenario.RunWorkerAsync(
            source,
            clock,
            source.Memory,
            source.Logger,
            cancellationToken,
            0);
    }

    private static async Task<(FakeRawReliableTransportSource Source, ScenarioServer Server)>
        StartServerAsync(
            PingRawReliableScenario scenario,
            IMemoryRental? memory = null)
    {
        var source = new FakeRawReliableTransportSource(memory: memory);
        ScenarioServer server = await ScenarioServer.StartAsync(scenario, source, source.Memory, source.Logger);
        return (source, server);
    }

    private static async Task<FakeRawReliableClient> StartAndConnectAsync(
        FakeRawReliableTransportSource source)
    {
        await source.ClientBuilt.Task;
        var client = source.Clients[0];
        await client.Started.Task;
        client.Connect(source.Server!.ConnectSession());
        return client;
    }

    private static Task DisposeServerAsync(ScenarioServer server)
    {
        return server.DisposeAsync();
    }

    private static async Task<Exception> CaptureFailureAsync(Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (Exception exception)
        {
            return exception;
        }

        Assert.Fail("Expected the operation to fail.");
        return null!;
    }

    private static async Task<Exception> CaptureFailureAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception exception)
        {
            return exception;
        }

        Assert.Fail("Expected the operation to fail.");
        return null!;
    }

    private static async Task<Exception> CaptureFailureAsync<T>(Task<T> task)
    {
        try
        {
            await task;
        }
        catch (Exception exception)
        {
            return exception;
        }

        Assert.Fail("Expected the operation to fail.");
        return null!;
    }

    private static async Task RunFailingSendAsync(
        Action<FakeRawReliableEndpoint> configure,
        string expectedMessageFragment)
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario, tracking);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            client.ConfigureEndpoint = configure;
            await client.Started.Task;
            client.Connect(source.Server!.ConnectSession());

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain(expectedMessageFragment));
        }
        finally
        {
            await DisposeServerAsync(server);
        }

        Assert.That(tracking.Acquired, Is.GreaterThan(0));
        Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
    }
}
