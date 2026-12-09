using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.Endpoints;
using Pontifex.EndToEndScenarios.Scenarios.Ping;
using Pontifex.EndToEndScenarios.Scenarios.Harness;
using Pontifex.RR;
using Pontifex.RR.Reliable;
using Pontifex.StopReasons;
using Pontifex.Utils;

namespace Pontifex.EndToEndScenarios.Scenarios;

[TestFixture]
[Category("EndToEnd.PingScenario")]
[Category("EndToEnd.PingScenario.RRReliable")]
public sealed class PingRRReliableScenarioTests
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
            var client = await StartClientAsync(materialization);

            await worker;

            Assert.Multiple(() =>
            {
                Assert.That(client.RequestCalls, Is.EqualTo(1));
                Assert.That(client.Sessions, Has.Count.EqualTo(1));
                Assert.That(client.Sessions[0].Finished, Is.True);
                Assert.That(materialization.Logger.Errors, Is.Empty);
            });
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Pre_return_response_is_delivered_before_the_request_returns()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            var client = await StartClientAsync(materialization);

            await worker;

            Assert.That(client.ResponseDeliveredBeforeRequestReturned, Is.True);
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Duplicate_response_fails()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        ConfigureClient(materialization, client => client.DuplicateResponse = true);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            await StartClientAsync(materialization);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("Pong"));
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
        ConfigureClient(materialization, client =>
        {
            client.CorruptResponse = true;
            client.CorruptPayloadSize = 10;
            client.CorruptSequence = 999;
        });
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            await StartClientAsync(materialization);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("Pong"));
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Rejected_completion_always_fails()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        ConfigureClient(materialization, client => client.ForcedCompletionType = RRReliableCompletionType.Rejected);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            await StartClientAsync(materialization);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("rejected"));
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Normal_completion_without_exactly_one_response_fails()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        ConfigureClient(materialization, client => client.SuppressServerResponse = true);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            await StartClientAsync(materialization);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("exactly"));
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Failed_completion_always_fails()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        ConfigureClient(materialization, client => client.ForcedCompletionType = RRReliableCompletionType.Failed);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            await StartClientAsync(materialization);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("failed"));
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
        var scenario = NewScenario(
            TimeSpan.FromSeconds(1),
            10,
            duration: TimeSpan.FromSeconds(2));
        var (materialization, server) = await StartServerAsync(scenario, clock);
        using var stop = new CancellationTokenSource();
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock, stop.Token));
            var client = await StartClientAsync(materialization);

            // The clock is not advanced, so a correct scenario sends the first Ping
            // before it ever consults the inter-operation delay.
            await client.WaitForRequestCountAsync(1);
            Assert.That(worker.IsCompleted, Is.False);

            stop.Cancel();
            await worker;

            Assert.That(client.RequestCalls, Is.EqualTo(1));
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
        var scenario = NewScenario(delay, 10, duration: TimeSpan.FromSeconds(2));
        var (materialization, server) = await StartServerAsync(scenario, clock);
        using var stop = new CancellationTokenSource();
        try
        {
            Task delayRegistered = clock.WaitForTimerAsync(delay);
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock, stop.Token));
            var client = await StartClientAsync(materialization);

            await client.WaitForRequestCountAsync(1);
            await delayRegistered;
            clock.Advance(delay);
            await client.WaitForRequestCountAsync(2);

            stop.Cancel();
            await worker;

            Assert.That(client.RequestCalls, Is.EqualTo(2));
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
            () => _ = new PingRRReliableScenario(TimeSpan.FromTicks(-1), 10, 1),
            Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void Payload_below_ten_is_rejected()
    {
        Assert.That(
            () => _ = new PingRRReliableScenario(TimeSpan.Zero, 9, 1),
            Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void Duration_is_preserved()
    {
        var duration = TimeSpan.FromSeconds(2);
        var scenario = NewScenario(TimeSpan.Zero, 10, duration: duration);

        Assert.That(scenario.Duration, Is.EqualTo(duration));
    }

    [TestCase(0)]
    [TestCase(0.5)]
    [TestCase(24 * 60 * 60 + 1)]
    public void Duration_outside_one_second_and_twenty_four_hours_is_rejected(double seconds)
    {
        Assert.That(
            () => _ = NewScenario(
                TimeSpan.Zero,
                10,
                duration: TimeSpan.FromSeconds(seconds)),
            Throws.TypeOf<ArgumentOutOfRangeException>()
                .With.Property("ParamName").EqualTo("duration"));
    }

    [TestCase(0)]
    [TestCase(-1)]
    public void Zero_or_negative_max_requests_per_session_is_rejected(int limit)
    {
        Assert.That(
            () => _ = new PingRRReliableScenario(TimeSpan.Zero, 10, limit),
            Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public async Task Max_requests_per_session_recycles_before_the_third_request()
    {
        var clock = new TestClock();
        var scenario = NewScenario(
            TimeSpan.Zero,
            10,
            maxRequestsPerSession: 2,
            duration: TimeSpan.FromSeconds(2));
        var (materialization, server) = await StartServerAsync(scenario, clock);
        using var stop = new CancellationTokenSource();
        int delivered = 0;
        ConfigureClient(materialization, client => client.RequestDelivered = _ =>
        {
            if (Interlocked.Increment(ref delivered) == 3)
            {
                stop.Cancel();
            }
        });
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock, stop.Token));

            await worker;

            Assert.Multiple(() =>
            {
                Assert.That(materialization.Clients, Has.Count.EqualTo(2));
                Assert.That(materialization.Clients[0].RequestCalls, Is.EqualTo(2));
                Assert.That(materialization.Clients[0].StopCalls, Is.GreaterThanOrEqualTo(1));
                Assert.That(materialization.Clients[1].RequestCalls, Is.EqualTo(1));
                Assert.That(delivered, Is.EqualTo(3));
            });
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Client_stop_before_server_response_is_tolerated_as_abandonment()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock, tracking);
        ConfigureClient(materialization, client => client.HoldRequestDelivery = true);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            var client = await StartClientAsync(materialization);
            await client.FirstRequest;

            client.Stop(new UserIntention("test", "client stopped before server response"));
            client.ReleaseRequestDelivery();

            Exception failure = await CaptureFailureAsync(worker);
            Assert.Multiple(() =>
            {
                // The client transport reports the pending request as Failed when it
                // stops; the echo handler then observes a closed response handle.
                Assert.That(failure.Message, Does.Contain("failed"));
                Assert.That(tracking.Acquired, Is.GreaterThan(0));
                Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
                Assert.That(materialization.Logger.Errors, Is.Empty);
            });
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Delayed_client_terminal_callback_is_awaited()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        ConfigureClient(materialization, client => client.HoldTerminalCallbacks = true);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            var client = await StartClientAsync(materialization);
            await client.StopCalled;

            Assert.That(worker.IsCompleted, Is.False,
                "the worker must wait for the delayed transport terminal callback");

            client.ReleaseTerminalCallbacks();
            await worker;
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Delayed_finish_keeps_the_worker_incomplete_until_released()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        ConfigureClient(materialization, client => client.HoldFinish = true);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            var client = await StartClientAsync(materialization);
            await client.HeldFinishRegistered.Task;

            Assert.That(worker.IsCompleted, Is.False,
                "the worker must wait for the delayed request terminal callback");

            client.ReleaseFinish();
            await worker;
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Server_init_failure_stops_the_partial_transport()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var materialization = new FakeRRReliableTransportMaterialization();
        var fakeServer = new FakeRRReliableServer { InitResult = false };
        materialization.ServerOverride = fakeServer;

        Exception failure = await CaptureFailureAsync(
            () => scenario.StartServerAsync(materialization));

        Assert.Multiple(() =>
        {
            Assert.That(failure, Is.TypeOf<InvalidOperationException>());
            Assert.That(failure.Message, Does.Contain("handler"));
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
        var materialization = new FakeRRReliableTransportMaterialization();
        var fakeServer = new FakeRRReliableServer { StartResult = false };
        materialization.ServerOverride = fakeServer;

        Exception failure = await CaptureFailureAsync(
            () => scenario.StartServerAsync(materialization));

        Assert.Multiple(() =>
        {
            Assert.That(failure, Is.TypeOf<InvalidOperationException>());
            Assert.That(failure.Message, Does.Contain("did not start"));
            Assert.That(fakeServer.InitCalls, Is.EqualTo(1));
            Assert.That(fakeServer.StartCalls, Is.EqualTo(1));
            Assert.That(fakeServer.StopCalls, Is.EqualTo(1));
            Assert.That(fakeServer.Started.IsCompleted, Is.False);
        });
    }

    [Test]
    public async Task Client_start_failure_stops_the_partial_transport()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        var fakeClient = new FakeRRReliableClient
        {
            StartResult = false,
            Memory = materialization.Memory,
            Log = materialization.Logger,
        };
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
                Assert.That(failure.Message, Does.Contain("did not start"));
                Assert.That(fakeClient.StartCalls, Is.EqualTo(1));
                Assert.That(fakeClient.StopCalls, Is.EqualTo(1));
                Assert.That(fakeClient.Started.IsCompleted, Is.False);
            });
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Three_concurrent_live_drains_use_independent_snapshots()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        var callbacks = new List<Task>();
        var responses = new List<FakeRRResponseHandle>();
        try
        {
            (Task a, FakeRRResponseHandle ra) = await EnterHeldCallbackAsync(materialization, 0);
            (Task b, FakeRRResponseHandle rb) = await EnterHeldCallbackAsync(materialization, 1);
            (Task c, FakeRRResponseHandle rc) = await EnterHeldCallbackAsync(materialization, 2);
            callbacks.AddRange(new[] { a, b, c });
            responses.AddRange(new[] { ra, rb, rc });

            Task drain1 = server.DrainActiveCallbacksAsync(clock, PhaseBudget);
            Assert.That(drain1.IsCompleted, Is.False);

            (Task d, FakeRRResponseHandle rd) = await EnterHeldCallbackAsync(materialization, 3);
            callbacks.Add(d);
            responses.Add(rd);
            Task drain2 = server.DrainActiveCallbacksAsync(clock, PhaseBudget);

            ra.ResponseRelease.TrySetResult(true);
            rb.ResponseRelease.TrySetResult(true);
            rc.ResponseRelease.TrySetResult(true);
            await drain1;

            Assert.That(drain2.IsCompleted, Is.False,
                "the second drain owns a later snapshot than the first");

            rd.ResponseRelease.TrySetResult(true);
            await drain2;
            await Task.WhenAll(callbacks);
        }
        finally
        {
            foreach (var response in responses)
            {
                response.ResponseRelease.TrySetResult(true);
            }

            await Task.WhenAll(callbacks);
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Disposal_overlapping_a_worker_drain_waits_only_for_its_final_snapshot()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        FakeRRResponseHandle? ra = null;
        Task a = Task.CompletedTask;
        try
        {
            (Task entered, FakeRRResponseHandle handle) = await EnterHeldCallbackAsync(materialization, 0);
            a = entered;
            ra = handle;
            Task drain = server.DrainActiveCallbacksAsync(clock, PhaseBudget);
            long deadline = clock.AddDuration(
                clock.GetTimestamp(),
                PhaseBudget);
            Task disposal = server.DisposeAsync(clock, deadline);

            // Admission is already stopped: a late callback is self-contained and
            // is not part of the final entered-callback snapshot.
            IRRReliableServerHandler handler = materialization.Server!.Handler!;
            var rb = new FakeRRResponseHandle { HoldResponse = true };
            UnionDataList lateRequest = PingPayload.Create(materialization.Memory, 10, 1);
            await Task.Run(() => handler.OnRequested(
                new StringEndPoint("callback-client"),
                lateRequest,
                rb));
            Assert.That(rb.ResponseCalls, Is.Zero);

            Assert.That(disposal.IsCompleted, Is.False);
            ra.ResponseRelease.TrySetResult(true);
            await drain;
            await disposal;
            await a;
        }
        finally
        {
            ra?.ResponseRelease.TrySetResult(true);
            await a;
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Server_disposal_waits_for_active_callbacks()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        FakeRRResponseHandle? response = null;
        Task callback = Task.CompletedTask;
        try
        {
            (Task entered, FakeRRResponseHandle handle) = await EnterHeldCallbackAsync(materialization, 0);
            callback = entered;
            response = handle;
            long deadline = clock.AddDuration(
                clock.GetTimestamp(),
                PhaseBudget);
            Task disposal = server.DisposeAsync(clock, deadline);

            Assert.That(disposal.IsCompleted, Is.False,
                "disposal must wait for the active server callback");

            response.ResponseRelease.TrySetResult(true);
            await disposal;
            await callback;
        }
        finally
        {
            response?.ResponseRelease.TrySetResult(true);
            await callback;
            await DisposeServerAsync(server, clock);
        }
    }

    [Test]
    public async Task Server_disposal_times_out_at_the_injected_deadline()
    {
        var clock = new TestClock();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock);
        FakeRRResponseHandle? response = null;
        Task callback = Task.CompletedTask;
        try
        {
            (Task entered, FakeRRResponseHandle handle) = await EnterHeldCallbackAsync(materialization, 0);
            callback = entered;
            response = handle;
            long deadline = clock.AddDuration(
                clock.GetTimestamp(),
                TimeSpan.FromSeconds(1));
            Task disposal = server.DisposeAsync(clock, deadline);

            clock.Advance(TimeSpan.FromSeconds(1));

            Exception failure = await CaptureFailureAsync(disposal);
            Assert.That(failure, Is.TypeOf<TimeoutException>());

            response.ResponseRelease.TrySetResult(true);
            await callback;
        }
        finally
        {
            response?.ResponseRelease.TrySetResult(true);
            await callback;
            await DisposeServerAsync(server, clock);
        }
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
            await StartClientAsync(materialization);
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
        ConfigureClient(materialization, client =>
        {
            client.CorruptResponse = true;
            client.CorruptPayloadSize = 10;
            client.CorruptSequence = 999;
        });
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            await StartClientAsync(materialization);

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
        var scenario = NewScenario(
            TimeSpan.Zero,
            10,
            duration: TimeSpan.FromSeconds(2));
        var (materialization, server) = await StartServerAsync(scenario, clock, tracking);
        ConfigureClient(materialization, client => client.HoldFinishFromRequestNumber = 2);
        using var stop = new CancellationTokenSource();
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock, stop.Token));
            var client = await StartClientAsync(materialization);
            await client.HeldFinishRegistered.Task;

            stop.Cancel();
            client.ReleaseFinish();
            await worker;
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }

        Assert.Multiple(() =>
        {
            Assert.That(tracking.Acquired, Is.GreaterThan(0));
            Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
        });
    }

    [Test]
    public async Task Invalid_message_releases_the_payload_exactly_once()
    {
        await RunFailingRequestAsync(
            client => client.RequestResult = SendResult.InvalidMessage,
            "InvalidMessage");
    }

    [Test]
    public async Task Other_non_ok_request_results_release_the_payload_exactly_once()
    {
        await RunFailingRequestAsync(
            client => client.RequestResult = SendResult.Error,
            "Error");
    }

    [Test]
    public async Task Throwing_request_send_releases_the_payload_exactly_once()
    {
        await RunFailingRequestAsync(
            client => client.RequestThrows = true,
            "refused");
    }

    [Test]
    public async Task Throwing_server_receive_releases_the_payload_exactly_once()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock, tracking);
        ConfigureClient(materialization, client => client.CorruptRequest = true);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            var client = await StartClientAsync(materialization);
            await client.ResponseAttemptCompleted.Task;

            client.Stop(new UserIntention("test", "stop after request abandonment"));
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
    public async Task Throwing_response_send_releases_the_payload_exactly_once()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock, tracking);
        ConfigureClient(materialization, client => client.ResponseThrows = true);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            var client = await StartClientAsync(materialization);
            await client.ResponseAttemptCompleted.Task;

            client.Stop(new UserIntention("test", "stop after response abandonment"));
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
    public async Task Throwing_finish_releases_the_payload_exactly_once()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock, tracking);
        ConfigureClient(materialization, client => client.FinishThrows = true);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            var client = await StartClientAsync(materialization);
            await client.ResponseAttemptCompleted.Task;

            client.Stop(new UserIntention("test", "stop after finish abandonment"));
            await CaptureFailureAsync(worker);
        }
        finally
        {
            await DisposeServerAsync(server, clock);
        }

        Assert.That(tracking.Acquired, Is.GreaterThan(0));
        Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
    }

    private static PingRRReliableScenario NewScenario(
        TimeSpan delay,
        int payloadSize,
        int maxRequestsPerSession = 60_000,
        TimeSpan? duration = null)
    {
        return new PingRRReliableScenario(
            delay,
            payloadSize,
            maxRequestsPerSession,
            duration);
    }

    private static ScenarioWorkerContext WorkerContext(
        FakeRRReliableTransportMaterialization materialization,
        TestClock clock,
        CancellationToken cancellationToken = default)
    {
        return new ScenarioWorkerContext(
            materialization,
            clock,
            cancellationToken,
            0);
    }

    private static async Task<(FakeRRReliableTransportMaterialization Materialization, IScenarioServer Server)>
        StartServerAsync(
            PingRRReliableScenario scenario,
            TestClock clock,
            IMemoryRental? memory = null)
    {
        var materialization = new FakeRRReliableTransportMaterialization(memory: memory);
        IScenarioServer server = await scenario.StartServerAsync(materialization);
        return (materialization, server);
    }

    private static void ConfigureClient(
        FakeRRReliableTransportMaterialization materialization,
        Action<FakeRRReliableClient> configure)
    {
        materialization.ClientFactory = () =>
        {
            var client = new FakeRRReliableClient
            {
                Memory = materialization.Memory,
                Log = materialization.Logger,
            };
            configure(client);
            return client;
        };
    }

    private static async Task<FakeRRReliableClient> StartClientAsync(
        FakeRRReliableTransportMaterialization materialization)
    {
        await materialization.ClientBuilt.Task;
        var client = materialization.Clients[0];
        await client.Started;
        return client;
    }

    private static async Task<(Task Callback, FakeRRResponseHandle Response)>
        EnterHeldCallbackAsync(
            FakeRRReliableTransportMaterialization materialization,
            int sequence)
    {
        IRRReliableServerHandler handler = materialization.Server!.Handler
            ?? throw new InvalidOperationException("The fake server has no handler.");
        var response = new FakeRRResponseHandle { HoldResponse = true };
        UnionDataList request = PingPayload.Create(materialization.Memory, 10, sequence);
        Task callback = Task.Run(
            () => handler.OnRequested(new StringEndPoint("callback-client"), request, response));
        await response.ResponseEntered.Task;
        return (callback, response);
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

    private static async Task RunFailingRequestAsync(
        Action<FakeRRReliableClient> configure,
        string expectedMessageFragment)
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(TimeSpan.Zero, 10);
        var (materialization, server) = await StartServerAsync(scenario, clock, tracking);
        ConfigureClient(materialization, configure);
        try
        {
            var worker = scenario.RunWorkerAsync(
                server,
                WorkerContext(materialization, clock));
            await StartClientAsync(materialization);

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
