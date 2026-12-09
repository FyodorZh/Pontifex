using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.EndToEndScenarios.Scenarios.Ping;
using Pontifex.EndToEndScenarios.Scenarios.Harness;
using Pontifex.StopReasons;
using Pontifex.Utils;

namespace Pontifex.EndToEndScenarios.Scenarios;

[TestFixture]
[Category("EndToEnd.PingScenario")]
[Category("EndToEnd.PingScenario.RawReliable")]
public sealed class PingRawReliableScenarioTests
{
    private static readonly TimeSpan PhaseBudget = TimeSpan.FromSeconds(10);

    [Test]
    public async Task Null_duration_performs_exactly_one_validated_exchange()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.FromSeconds(1), 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            var client = await StartAndConnectAsync(materialization);

            await worker;

            Assert.Multiple(() =>
            {
                Assert.That(client.Endpoint!.SendCount, Is.EqualTo(1));
                Assert.That(materialization.Server!.Sessions.Single().Endpoint.SendCount, Is.EqualTo(1));
            });
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task First_exchange_precedes_the_inter_operation_delay()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.FromSeconds(1), 10, TimeSpan.FromSeconds(2));
        var (materialization, server) = await StartServerAsync(scenario, clock);
        using var stop = new CancellationTokenSource();
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock, stop.Token));
            await StartAndConnectAsync(materialization);
            var session = materialization.Server!.Sessions.Single();

            // The clock is not advanced, so a correct scenario sends the first Ping
            // before it ever consults the inter-operation delay.
            await session.Endpoint.WaitForSendCountAsync(1);

            stop.Cancel();
            await worker;

            Assert.That(session.Endpoint.SendCount, Is.EqualTo(1));
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Advancing_the_clock_by_the_delay_produces_a_second_validated_exchange()
    {
        var delay = TimeSpan.FromSeconds(0.1);
        var clock = new TestClock();
        var scenario = NewScenario(delay, 10, TimeSpan.FromSeconds(2));
        var (materialization, server) = await StartServerAsync(scenario, clock);
        using var stop = new CancellationTokenSource();
        try
        {
            Task delayRegistered = clock.WaitForTimerAsync(delay);
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock, stop.Token));
            await StartAndConnectAsync(materialization);
            var session = materialization.Server!.Sessions.Single();

            await session.Endpoint.WaitForSendCountAsync(1);
            await delayRegistered;
            clock.Advance(delay);
            await session.Endpoint.WaitForSendCountAsync(2);

            stop.Cancel();
            await worker;

            Assert.That(session.Endpoint.SendCount, Is.EqualTo(2));
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public void Negative_delay_is_rejected()
    {
        Assert.That(
            () => _ = new PingRawReliableScenario(TimeSpan.FromTicks(-1), 10),
            Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void Payload_below_ten_is_rejected()
    {
        Assert.That(
            () => _ = new PingRawReliableScenario(TimeSpan.Zero, 9),
            Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void Duration_is_preserved()
    {
        var duration = TimeSpan.FromSeconds(2);
        var scenario = NewScenario(TimeSpan.Zero, 10, duration);

        Assert.That(scenario.Duration, Is.EqualTo(duration));
    }

    [TestCase(0)]
    [TestCase(0.5)]
    [TestCase(24 * 60 * 60 + 1)]
    public void Duration_outside_one_second_and_twenty_four_hours_is_rejected(double seconds)
    {
        Assert.That(
            () => _ = NewScenario(TimeSpan.Zero, 10, TimeSpan.FromSeconds(seconds)),
            Throws.TypeOf<ArgumentOutOfRangeException>()
                .With.Property("ParamName").EqualTo("duration"));
    }

    [Test]
    public async Task Delayed_client_terminal_callbacks_are_awaited()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            await materialization.ClientBuilt.Task;
            var client = materialization.Clients[0];
            client.HoldTerminalCallbacks = true;
            await client.Started.Task;
            client.Connect(materialization.Server!.ConnectSession());

            await client.StopCalled;
            Assert.That(worker.IsCompleted, Is.False,
                "the worker must wait for the delayed terminal handler callback");

            client.ReleaseTerminalCallbacks();
            await worker;
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Corrupt_pong_fails()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            await materialization.ClientBuilt.Task;
            var client = materialization.Clients[0];
            var session = materialization.Server!.ConnectSession();
            session.Endpoint.Deliver = payload =>
            {
                payload.Release();
                client.DeliverToClient(PingPayload.Create(materialization.Memory, 10, 999));
            };
            await client.Started.Task;
            client.Connect(session);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure, Is.TypeOf<InvalidOperationException>());
            Assert.That(failure.Message, Does.Contain("Pong"));
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Server_echo_abandonment_releases_the_payload_without_throwing()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock, tracking);
        try
        {
            var session = materialization.Server!.ConnectSession();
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
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Server_disposal_waits_for_session_callbacks()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        var fakeServer = materialization.Server!;
        var session = fakeServer.ConnectSession();
        fakeServer.HoldSessionStops = true;

        long deadline = clock.AddDuration(
            clock.GetTimestamp(),
            PhaseBudget);
        Task disposal = server.DisposeAsync(clock, deadline);
        await fakeServer.StopCalled;

        Assert.That(disposal.IsCompleted, Is.False,
            "disposal must wait for the tracked session callback");

        fakeServer.CompleteSessionStops();
        await disposal;
        Assert.That(session.Endpoint.IsConnected, Is.False);
    }

    [Test]
    public async Task Server_disposal_times_out_at_the_injected_deadline()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        var fakeServer = materialization.Server!;
        var session = fakeServer.ConnectSession();
        fakeServer.HoldSessionStops = true;

        long deadline = clock.AddDuration(
            clock.GetTimestamp(),
            TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(1));

        Exception failure = await CaptureFailureAsync(server.DisposeAsync(clock, deadline));
        Assert.That(failure, Is.TypeOf<TimeoutException>());

        fakeServer.CompleteSessionStops();
        Assert.That(session.Handler, Is.Not.Null);
    }

    [Test]
    public async Task Successful_exchange_owns_every_rented_message()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock, tracking);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            await StartAndConnectAsync(materialization);
            await worker;
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }

        Assert.That(tracking.Acquired, Is.GreaterThan(0));
        Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
    }

    [Test]
    public async Task Corrupt_pong_owns_every_rented_message()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock, tracking);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            await materialization.ClientBuilt.Task;
            var client = materialization.Clients[0];
            var session = materialization.Server!.ConnectSession();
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
            await DisposeServerAsync(server, clock);
        }

        Assert.That(tracking.Acquired, Is.GreaterThan(0));
        Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
    }

    [Test]
    public async Task Cancellation_owns_every_rented_message()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(TimeSpan.FromSeconds(0.1), 10, TimeSpan.FromSeconds(2));
        var (materialization, server) = await StartServerAsync(scenario, clock, tracking);
        using var stop = new CancellationTokenSource();
        try
        {
            Task delayRegistered = clock.WaitForTimerAsync(TimeSpan.FromSeconds(0.1));
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock, stop.Token));
            await StartAndConnectAsync(materialization);
            var session = materialization.Server!.Sessions.Single();
            await session.Endpoint.WaitForSendCountAsync(1);
            await delayRegistered;
            clock.Advance(TimeSpan.FromSeconds(0.1));
            await session.Endpoint.WaitForSendCountAsync(2);
            stop.Cancel();
            await worker;
        }
        finally
        {
            await DisposeServerAsync(server, clock);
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
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock, tracking);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            await materialization.ClientBuilt.Task;
            var client = materialization.Clients[0];
            var session = materialization.Server!.ConnectSession();
            session.Endpoint.SendThrows = true;
            await client.Started.Task;
            client.Connect(session);
            await session.Received;

            client.Stop(new UserIntention("test", "stop after echo abandonment"));
            await CaptureFailureAsync(worker);
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }

        Assert.That(tracking.Acquired, Is.GreaterThan(0));
        Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
    }

    [Test]
    public async Task Server_init_failure_stops_the_partial_transport()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var materialization = new FakeRawReliableTransportMaterialization();
        var fakeServer = new FakeRawReliableServer { InitResult = false };
        materialization.ServerOverride = fakeServer;

        Exception failure = await CaptureFailureAsync(
            () => scenario.StartServerAsync(materialization));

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
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var materialization = new FakeRawReliableTransportMaterialization();
        var fakeServer = new FakeRawReliableServer { StartResult = false };
        materialization.ServerOverride = fakeServer;

        Exception failure = await CaptureFailureAsync(
            () => scenario.StartServerAsync(materialization));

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
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        var fakeClient = new FakeRawReliableClient { InitResult = false };
        materialization.ClientFactory = () => fakeClient;
        try
        {
            Exception failure = await CaptureFailureAsync(
                scenario.RunWorkerAsync(
                    server,
                    WorkerContext(materialization, clock)));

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
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Client_start_failure_stops_the_partial_transport()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        var fakeClient = new FakeRawReliableClient { StartResult = false };
        materialization.ClientFactory = () => fakeClient;
        try
        {
            Exception failure = await CaptureFailureAsync(
                scenario.RunWorkerAsync(
                    server,
                    WorkerContext(materialization, clock)));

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
            await DisposeServerAsync(server, clock);
        }
    }

    private static PingRawReliableScenario NewScenario(
        TimeSpan delay,
        int payloadSize,
        TimeSpan? duration = null)
    {
        return new PingRawReliableScenario(delay, payloadSize, duration);
    }

    private static ScenarioWorkerContext WorkerContext(
        FakeRawReliableTransportMaterialization materialization,
        TestClock clock,
        CancellationToken cancellationToken = default)
    {
        return new ScenarioWorkerContext(
            materialization,
            clock,
            cancellationToken,
            0);
    }

    private static async Task<(FakeRawReliableTransportMaterialization Materialization, IScenarioServer Server)>
        StartServerAsync(
            PingRawReliableScenario scenario,
            TestClock clock,
            IMemoryRental? memory = null)
    {
        var materialization = new FakeRawReliableTransportMaterialization(memory: memory);
        IScenarioServer server = await scenario.StartServerAsync(materialization);
        return (materialization, server);
    }

    private static async Task<FakeRawReliableClient> StartAndConnectAsync(
        FakeRawReliableTransportMaterialization materialization)
    {
        await materialization.ClientBuilt.Task;
        var client = materialization.Clients[0];
        await client.Started.Task;
        client.Connect(materialization.Server!.ConnectSession());
        return client;
    }

    private static async Task DisposeServerAsync(
        IScenarioServer server,
        TestClock clock)
    {
        long deadline = clock.AddDuration(
            clock.GetTimestamp(),
            PhaseBudget);
        await server.DisposeAsync(clock, deadline);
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
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock, tracking);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            await materialization.ClientBuilt.Task;
            var client = materialization.Clients[0];
            client.ConfigureEndpoint = configure;
            await client.Started.Task;
            client.Connect(materialization.Server!.ConnectSession());

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain(expectedMessageFragment));
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }

        Assert.That(tracking.Acquired, Is.GreaterThan(0));
        Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
    }
}
