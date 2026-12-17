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
using Scriba;

namespace Pontifex.EndToEndScenarios.Scenarios;

[TestFixture]
[Category("EndToEnd.PingScenario")]
[Category("EndToEnd.PingScenario.RRReliable")]
public sealed class PingRRReliableScenarioTests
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
            var client = await StartClientAsync(source);

            await worker;

            Assert.Multiple(() =>
            {
                Assert.That(client.RequestCalls, Is.EqualTo(1));
                Assert.That(client.Sessions, Has.Count.EqualTo(1));
                Assert.That(client.Sessions[0].Finished, Is.True);
            });
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Pre_return_response_is_delivered_before_the_request_returns()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            var client = await StartClientAsync(source);

            await worker;

            Assert.That(client.ResponseDeliveredBeforeRequestReturned, Is.True);
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Duplicate_response_fails()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        ConfigureClient(source, client => client.DuplicateResponse = true);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await StartClientAsync(source);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("Pong"));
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
        ConfigureClient(source, client =>
        {
            client.CorruptResponse = true;
            client.CorruptPayloadSize = 10;
            client.CorruptSequence = 999;
        });
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await StartClientAsync(source);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("Pong"));
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Corrupt_request_is_rejected_and_fails()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        ConfigureClient(source, client => client.CorruptRequest = true);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await StartClientAsync(source);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("rejected"));
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Response_after_finish_fails()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario, tracking);
        FakeRRReliableClient? client = null;
        source.ClientFactory = () =>
        {
            var built = new FakeRRReliableClient
            {
                Memory = source.Memory,
                Log = source.Logger,
            };
            built.RequestDelivered = _ =>
            {
                built.Sessions[0].Handler.Response(PingPayload.Create(tracking, 10, 0));
            };
            client = built;
            return built;
        };
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            await client!.Started;

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("protocol"));
        }
        finally
        {
            await DisposeServerAsync(server);
        }

        Assert.That(tracking.Acquired, Is.GreaterThan(0));
        Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
    }

    [Test]
    public async Task Lost_response_times_out_and_fails()
    {
        var timeout = TimeSpan.FromSeconds(5);
        var clock = new TestClock();
        var scenario = NewScenario(10, timeout: timeout);
        var (source, server) = await StartServerAsync(scenario);
        ConfigureClient(source, client => client.HoldRequestDelivery = true);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            var client = await StartClientAsync(source);
            await client.FirstRequest;

            await clock.WaitForTimerRegistrationAsync(1);
            clock.Advance(timeout);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("Pong"));
            Assert.That(clock.PendingTimerCount, Is.Zero);
            client.ReleaseRequestDelivery();
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Misbound_responses_fail_with_default_window()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = new PingRRReliableScenario(10);
        var (source, server) = await StartServerAsync(scenario, tracking);
        var captured = new List<(FakeRRRequestSession Session, UnionDataList Payload)>();
        var bothCaptured = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        source.ClientFactory = () =>
        {
            var built = new FakeRRReliableClient
            {
                Memory = source.Memory,
                Log = source.Logger,
                HoldFinish = true,
            };
            built.DeliverResponseOverride = (session, payload) =>
            {
                lock (captured)
                {
                    captured.Add((session, payload));
                    if (captured.Count == 2)
                    {
                        bothCaptured.TrySetResult(true);
                    }
                }

                return SendResult.Ok;
            };
            return built;
        };
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            await client.Started;
            await bothCaptured.Task;

            FakeRRRequestSession first = client.Sessions[0];
            FakeRRRequestSession second = client.Sessions[1];
            (FakeRRRequestSession Session, UnionDataList Payload) firstCaptured;
            (FakeRRRequestSession Session, UnionDataList Payload) secondCaptured;
            lock (captured)
            {
                firstCaptured = captured.Single(entry => ReferenceEquals(entry.Session, first));
                secondCaptured = captured.Single(entry => ReferenceEquals(entry.Session, second));
            }

            first.Handler.Response(secondCaptured.Payload);
            second.Handler.Response(firstCaptured.Payload);
            client.ReleaseFinish();

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("Pong"));
        }
        finally
        {
            await DisposeServerAsync(server);
        }

        Assert.That(tracking.Acquired, Is.GreaterThan(0));
        Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
    }

    [Test]
    public async Task Out_of_order_responses_with_correct_binding_succeed()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = new PingRRReliableScenario(10);
        var (source, server) = await StartServerAsync(scenario, tracking);
        var captured = new List<(FakeRRRequestSession Session, UnionDataList Payload)>();
        var bothCaptured = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        source.ClientFactory = () =>
        {
            var built = new FakeRRReliableClient
            {
                Memory = source.Memory,
                Log = source.Logger,
                HoldFinish = true,
            };
            built.DeliverResponseOverride = (session, payload) =>
            {
                lock (captured)
                {
                    captured.Add((session, payload));
                    if (captured.Count == 2)
                    {
                        bothCaptured.TrySetResult(true);
                    }
                }

                return SendResult.Ok;
            };
            return built;
        };
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            await client.Started;
            await bothCaptured.Task;

            FakeRRRequestSession first = client.Sessions[0];
            FakeRRRequestSession second = client.Sessions[1];
            (FakeRRRequestSession Session, UnionDataList Payload) firstCaptured;
            (FakeRRRequestSession Session, UnionDataList Payload) secondCaptured;
            lock (captured)
            {
                firstCaptured = captured.Single(entry => ReferenceEquals(entry.Session, first));
                secondCaptured = captured.Single(entry => ReferenceEquals(entry.Session, second));
            }

            second.Handler.Response(secondCaptured.Payload);
            first.Handler.Response(firstCaptured.Payload);
            client.ReleaseFinish();

            await worker;
            Assert.That(client.Sessions.All(session => session.Finished), Is.True);
        }
        finally
        {
            await DisposeServerAsync(server);
        }

        Assert.That(tracking.Acquired, Is.GreaterThan(0));
        Assert.That(tracking.Acquired, Is.EqualTo(tracking.Released));
    }

    [Test]
    public async Task Unexpected_client_stop_after_final_exchange_fails()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        FakeRRReliableClient? client = null;
        source.ClientFactory = () =>
        {
            var built = new FakeRRReliableClient
            {
                Memory = source.Memory,
                Log = source.Logger,
            };
            built.RequestDelivered = _ =>
                built.Stop(new UserIntention("test", "unexpected stop after final exchange"));
            client = built;
            return built;
        };
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            await client!.Started;

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("stopped unexpectedly"));
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Response_after_finish_during_teardown_fails()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario, tracking);
        source.ClientFactory = () =>
        {
            var built = new FakeRRReliableClient
            {
                Memory = source.Memory,
                Log = source.Logger,
                HoldTerminalCallbacks = true,
            };
            return built;
        };
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            await client.Started;
            await client.StopCalled;

            client.Sessions[0].Handler.Response(PingPayload.Create(tracking, 10, 0));
            client.ReleaseTerminalCallbacks();

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("protocol"));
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
        source.ClientFactory = () =>
        {
            var built = new FakeRRReliableClient
            {
                Memory = source.Memory,
                Log = source.Logger,
                HoldTerminalCallbacks = true,
            };
            return built;
        };
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await source.ClientBuilt.Task;
            var client = source.Clients[0];
            await client.Started;
            await client.StopCalled;

            await clock.WaitForTimerRegistrationAsync(1);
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
    public async Task Rejected_completion_always_fails()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        ConfigureClient(source, client => client.ForcedCompletionType = RRReliableCompletionType.Rejected);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await StartClientAsync(source);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("rejected"));
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Normal_completion_without_exactly_one_response_fails()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        ConfigureClient(source, client => client.SuppressServerResponse = true);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await StartClientAsync(source);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("exactly"));
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Failed_completion_always_fails()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        ConfigureClient(source, client => client.ForcedCompletionType = RRReliableCompletionType.Failed);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await StartClientAsync(source);

            Exception failure = await CaptureFailureAsync(worker);
            Assert.That(failure.Message, Does.Contain("failed"));
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }


    [Test]
    public async Task Second_request_is_sent_after_the_first_pong_without_advancing_the_clock()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10, duration: TimeSpan.FromSeconds(2));
        var (source, server) = await StartServerAsync(scenario);
        using var stop = new CancellationTokenSource();
        try
        {
            var worker = RunWorker(scenario, source, clock, stop.Token);
            var client = await StartClientAsync(source);

            // There is no inter-operation delay, so the replacement request follows
            // the confirmed Pong immediately.
            await client.WaitForRequestCountAsync(2);

            stop.Cancel();
            await worker;

            Assert.That(client.RequestCalls, Is.GreaterThanOrEqualTo(2));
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
            () => _ = new PingRRReliableScenario(9),
            Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void Duration_is_preserved()
    {
        var duration = TimeSpan.FromSeconds(2);
        var scenario = NewScenario(10, duration: duration);

        Assert.That(scenario.Duration, Is.EqualTo(duration));
    }

    [Test]
    public void Default_configuration_uses_two_in_flight_pings_and_ten_second_timeout()
    {
        var scenario = new PingRRReliableScenario(10);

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
                () => _ = new PingRRReliableScenario(10, timeout: TimeSpan.Zero),
                Throws.TypeOf<ArgumentOutOfRangeException>()
                    .With.Property("ParamName").EqualTo("timeout"));
            Assert.That(
                () => _ = new PingRRReliableScenario(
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
            () => _ = NewScenario(10,
                duration: TimeSpan.FromSeconds(seconds)),
            Throws.TypeOf<ArgumentOutOfRangeException>()
                .With.Property("ParamName").EqualTo("duration"));
    }


    [Test]
    public async Task Client_stop_before_server_response_is_tolerated_as_abandonment()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario, tracking);
        ConfigureClient(source, client => client.HoldRequestDelivery = true);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            var client = await StartClientAsync(source);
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
            });
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Delayed_client_terminal_callback_is_awaited()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        ConfigureClient(source, client => client.HoldTerminalCallbacks = true);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            var client = await StartClientAsync(source);
            await client.StopCalled;

            Assert.That(worker.IsCompleted, Is.False,
                "the worker must wait for the delayed transport terminal callback");

            client.ReleaseTerminalCallbacks();
            await worker;
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Delayed_finish_keeps_the_worker_incomplete_until_released()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        ConfigureClient(source, client => client.HoldFinish = true);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            var client = await StartClientAsync(source);
            await client.HeldFinishRegistered.Task;

            Assert.That(worker.IsCompleted, Is.False,
                "the worker must wait for the delayed request terminal callback");

            client.ReleaseFinish();
            await worker;
        }
        finally
        {
            await DisposeServerAsync(server);
        }
    }

    [Test]
    public async Task Server_init_failure_stops_the_partial_transport()
    {
        var clock = new TestClock();
        var scenario = NewScenario(10);
        var source = new FakeRRReliableTransportSource();
        var fakeServer = new FakeRRReliableServer { InitResult = false };
        source.ServerOverride = fakeServer;

        Exception failure = await CaptureFailureAsync(
            () => ScenarioServer.StartAsync(scenario, source, source.Memory, source.Logger));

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
        var scenario = NewScenario(10);
        var source = new FakeRRReliableTransportSource();
        var fakeServer = new FakeRRReliableServer { StartResult = false };
        source.ServerOverride = fakeServer;

        Exception failure = await CaptureFailureAsync(
            () => ScenarioServer.StartAsync(scenario, source, source.Memory, source.Logger));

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
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario);
        var fakeClient = new FakeRRReliableClient
        {
            StartResult = false,
            Memory = source.Memory,
            Log = source.Logger,
        };
        source.ClientFactory = () => fakeClient;
        try
        {
            Exception failure = await CaptureFailureAsync(
                RunWorker(scenario, source, clock));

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
            await StartClientAsync(source);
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
        ConfigureClient(source, client =>
        {
            client.CorruptResponse = true;
            client.CorruptPayloadSize = 10;
            client.CorruptSequence = 999;
        });
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await StartClientAsync(source);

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
        var scenario = NewScenario(10,
            duration: TimeSpan.FromSeconds(2));
        var (source, server) = await StartServerAsync(scenario, tracking);
        ConfigureClient(source, client => client.HoldFinishFromRequestNumber = 2);
        using var stop = new CancellationTokenSource();
        try
        {
            var worker = RunWorker(scenario, source, clock, stop.Token);
            var client = await StartClientAsync(source);
            await client.HeldFinishRegistered.Task;

            stop.Cancel();
            client.ReleaseFinish();
            await worker;
        }
        finally
        {
            await DisposeServerAsync(server);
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
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario, tracking);
        ConfigureClient(source, client => client.CorruptRequest = true);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            var client = await StartClientAsync(source);
            await client.ResponseAttemptCompleted.Task;

            client.Stop(new UserIntention("test", "stop after request abandonment"));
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
    public async Task Throwing_response_send_releases_the_payload_exactly_once()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario, tracking);
        ConfigureClient(source, client => client.ResponseThrows = true);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            var client = await StartClientAsync(source);
            await client.ResponseAttemptCompleted.Task;

            client.Stop(new UserIntention("test", "stop after response abandonment"));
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
    public async Task Throwing_finish_releases_the_payload_exactly_once()
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario, tracking);
        ConfigureClient(source, client => client.FinishThrows = true);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            var client = await StartClientAsync(source);
            await client.ResponseAttemptCompleted.Task;

            client.Stop(new UserIntention("test", "stop after finish abandonment"));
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
            var client = await StartClientAsync(source);

            await worker;

            Assert.Multiple(() =>
            {
                Assert.That(client.RequestCalls, Is.EqualTo(4));
                Assert.That(client.Sessions, Has.Count.EqualTo(4));
                Assert.That(client.Sessions.All(session => session.Finished), Is.True);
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
        ConfigureClient(source, client => client.HoldRequestDelivery = true);
        using var stop = new CancellationTokenSource();
        try
        {
            var worker = RunWorker(scenario, source, clock, stop.Token);
            var client = await StartClientAsync(source);

            // maxPingsInProgress = 3 means four unconfirmed requests are allowed.
            await client.WaitForRequestCountAsync(4);
            Assert.That(client.RequestCalls, Is.EqualTo(4));

            client.ReleaseRequestDelivery();
            await client.WaitForRequestCountAsync(5);
            Assert.That(client.RequestCalls, Is.GreaterThanOrEqualTo(5));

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
        var source = new FakeRRReliableTransportSource(logger: logger);
        ScenarioServer server = await ScenarioServer.StartAsync(
            scenario,
            source,
            source.Memory,
            source.Logger);
        try
        {
            UnionDataList invalid = PingPayload.Create(source.Memory, 10, 0);
            var bytes = (MultiRefByteArray)invalid.Elements[0].Bytes!;
            bytes[5] ^= 0xFF;
            var response = new FakeRRResponseHandle();

            source.Server!.Handler!.OnRequested(
                new StringEndPoint("client"),
                invalid,
                response);

            Assert.Multiple(() =>
            {
                Assert.That(consumer.HasError, Is.True);
                Assert.That(consumer.FirstError, Does.Contain("invalid Ping payload"));
                Assert.That(invalid.IsAlive, Is.False);
                Assert.That(response.ResponseCalls, Is.Zero);
                Assert.That(response.FinishCalls, Is.Zero);
                Assert.That(response.RejectCalls, Is.EqualTo(1));
            });
        }
        finally
        {
            await server.DisposeAsync();
        }

        await Task.CompletedTask;
    }

    private static PingRRReliableScenario NewScenario(
        int payloadSize,
        TimeSpan? duration = null,
        int maxPingsInProgress = 0,
        TimeSpan? timeout = null)
    {
        return new PingRRReliableScenario(
            payloadSize,
            duration,
            maxPingsInProgress,
            timeout);
    }

    private static Task RunWorker(
        PingRRReliableScenario scenario,
        FakeRRReliableTransportSource source,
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

    private static async Task<(FakeRRReliableTransportSource Source, ScenarioServer Server)>
        StartServerAsync(
            PingRRReliableScenario scenario,
            IMemoryRental? memory = null)
    {
        var source = new FakeRRReliableTransportSource(memory: memory);
        ScenarioServer server = await ScenarioServer.StartAsync(scenario, source, source.Memory, source.Logger);
        return (source, server);
    }

    private static void ConfigureClient(
        FakeRRReliableTransportSource source,
        Action<FakeRRReliableClient> configure)
    {
        source.ClientFactory = () =>
        {
            var client = new FakeRRReliableClient
            {
                Memory = source.Memory,
                Log = source.Logger,
            };
            configure(client);
            return client;
        };
    }

    private static async Task<FakeRRReliableClient> StartClientAsync(
        FakeRRReliableTransportSource source)
    {
        await source.ClientBuilt.Task;
        var client = source.Clients[0];
        await client.Started;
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

    private static async Task RunFailingRequestAsync(
        Action<FakeRRReliableClient> configure,
        string expectedMessageFragment)
    {
        var clock = new TestClock();
        var tracking = new TrackingMemoryRental();
        var scenario = NewScenario(10);
        var (source, server) = await StartServerAsync(scenario, tracking);
        ConfigureClient(source, configure);
        try
        {
            var worker = RunWorker(scenario, source, clock);
            await StartClientAsync(source);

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
