using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Pontifex.EndToEndScenarios.Harness;

namespace Pontifex.EndToEndScenarios;

[TestFixture]
[Category("EndToEnd.ScenarioEngine")]
public sealed class ScenarioRunnerTests
{
    [TestCase(0)]
    [TestCase(-1)]
    public void Concurrency_below_one_is_rejected(int concurrency)
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var runner = new ScenarioRunner(clock);

        Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => Run(runner, source, scenario, concurrency));

        Assert.Multiple(() =>
        {
            Assert.That(source.BuildCalls, Is.Zero);
            Assert.That(scenario.StartServerCalls, Is.Zero);
        });
    }

    [Test]
    public async Task Each_worker_runs_once()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        int[] runs = new int[3];
        ForWorkers(scenario, context =>
        {
            runs[context.WorkerId]++;
            return Task.CompletedTask;
        });
        var runner = new ScenarioRunner(clock);

        TransportFormulaPair result = await Run(runner, source, scenario, 3);

        Assert.Multiple(() =>
        {
            Assert.That(runs, Is.EqualTo(new[] { 1, 1, 1 }));
            Assert.That(scenario.StartServerCalls, Is.EqualTo(1));
            Assert.That(scenario.RunWorkerCalls, Is.EqualTo(3));
            Assert.That(result.ServerFormula, Is.Not.Null);
        });
    }

    [Test]
    public async Task Barrier_proves_worker_overlap()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        const int concurrency = 3;
        int entered = 0;
        var allEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ForWorkers(scenario, async _ =>
        {
            if (Interlocked.Increment(ref entered) == concurrency)
            {
                allEntered.TrySetResult(true);
            }

            await allEntered.Task;
        });
        var runner = new ScenarioRunner(clock);

        await Run(runner, source, scenario, concurrency);

        Assert.That(entered, Is.EqualTo(concurrency));
    }

    [Test]
    public async Task One_server_and_every_worker_share_the_same_instance()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var servers = new List<IScenarioServer>();
        var ids = new HashSet<int>();
        var contexts = new List<ScenarioWorkerContext>();
        scenario.OnRunWorker = (server, context) =>
        {
            lock (servers)
            {
                servers.Add(server);
                ids.Add(context.WorkerId);
                contexts.Add(context);
            }

            return Task.CompletedTask;
        };
        var runner = new ScenarioRunner(clock);

        await Run(runner, source, scenario, 3);

        Assert.Multiple(() =>
        {
            Assert.That(scenario.StartServerCalls, Is.EqualTo(1));
            Assert.That(scenario.RunWorkerCalls, Is.EqualTo(3));
            Assert.That(servers.Distinct().Count(), Is.EqualTo(1));
            Assert.That(ids, Is.EquivalentTo(new[] { 0, 1, 2 }));
            Assert.That(contexts.All(context => ReferenceEquals(context.Materialization, contexts[0].Materialization)),
                Is.True);
        });
    }

    [Test]
    public async Task Synchronously_blocked_first_worker_does_not_block_release()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var secondEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new ManualResetEventSlim(false);
        ForWorkers(scenario, context =>
        {
            if (context.WorkerId == 0)
            {
                gate.Wait();
            }
            else
            {
                secondEntered.TrySetResult(true);
            }

            return Task.CompletedTask;
        });
        var runner = new ScenarioRunner(clock);

        try
        {
            Task<TransportFormulaPair> run = Run(runner, source, scenario, 2);
            await secondEntered.Task;
            gate.Set();
            await run;
        }
        finally
        {
            gate.Set();
        }
    }

    [Test]
    public async Task Gated_worker_failure_cancels_siblings_before_clock_advance()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var allEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int entered = 0;
        var fail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ForWorkers(scenario, async context =>
        {
            if (Interlocked.Increment(ref entered) == 2)
            {
                allEntered.TrySetResult(true);
            }

            if (context.WorkerId == 0)
            {
                await fail.Task;
                throw new InvalidOperationException("worker boom");
            }

            await WaitForAnyCancellationAsync(context.CancellationToken);
            siblingCanceled.TrySetResult(true);
        });
        var runner = new ScenarioRunner(clock);
        long start = clock.GetTimestamp();
        Task<TransportFormulaPair> run = Run(runner, source, scenario, 2);

        await allEntered.Task;
        Assert.That(clock.GetTimestamp(), Is.EqualTo(start));

        fail.TrySetResult(true);

        var exception = Assert.ThrowsAsync<ScenarioRunException>(async () => { await run; });
        await siblingCanceled.Task;

        Assert.Multiple(() =>
        {
            Assert.That(exception!.PrimaryException.Message, Is.EqualTo("worker boom"));
            Assert.That(clock.GetTimestamp(), Is.EqualTo(start));
        });
    }

    [Test]
    public async Task Already_canceled_caller_token_skips_materialization()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var runner = new ScenarioRunner(clock);

        Assert.That(
            async () => { await Run(runner, source, scenario, 1, cancellationToken: caller.Token); },
            Throws.TypeOf<OperationCanceledException>());
        await Task.CompletedTask;

        Assert.Multiple(() =>
        {
            Assert.That(source.BuildCalls, Is.Zero);
            Assert.That(scenario.StartServerCalls, Is.Zero);
        });
    }

    [Test]
    public async Task Caller_cancellation_after_release_cancels_workers()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ForWorkers(scenario, async context =>
        {
            entered.TrySetResult(true);
            await WaitForAnyCancellationAsync(context.CancellationToken);
            workerCanceled.TrySetResult(true);
        });
        using var caller = new CancellationTokenSource();
        var runner = new ScenarioRunner(clock);
        Task<TransportFormulaPair> run = Run(runner, source, scenario, 1, cancellationToken: caller.Token);

        await entered.Task;
        caller.Cancel();

        Assert.That(async () => { await run; }, Throws.TypeOf<OperationCanceledException>());
        await workerCanceled.Task;
    }

    [Test]
    public async Task Worker_fault_remains_primary_when_server_cleanup_fails()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var cleanupFailure = new InvalidOperationException("server cleanup");
        scenario.OnStartServer = _ =>
        {
            var server = new FakeScenarioServer
            {
                OnDispose = (_, _) => throw cleanupFailure,
            };
            return Task.FromResult<IScenarioServer>(server);
        };
        scenario.OnRunWorker = (_, _) => throw new InvalidOperationException("worker fault");
        var runner = new ScenarioRunner(clock);

        var exception = Assert.ThrowsAsync<ScenarioRunException>(
            () => Run(runner, source, scenario, 1));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.PrimaryException.Message, Is.EqualTo("worker fault"));
            Assert.That(exception.InnerException, Is.SameAs(cleanupFailure));
        });
        await Task.CompletedTask;
    }

    [Test]
    public async Task First_worker_fault_in_id_order_is_primary()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        ForWorkers(scenario, context => throw new InvalidOperationException($"fault {context.WorkerId}"));
        var runner = new ScenarioRunner(clock);

        var exception = Assert.ThrowsAsync<ScenarioRunException>(
            () => Run(runner, source, scenario, 2));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.PrimaryException.Message, Is.EqualTo("fault 0"));
        });
        await Task.CompletedTask;
    }

    [Test]
    public async Task Startup_failure_prevents_worker_entry()
    {
        var clock = new ManualTimeProvider();
        var instance = new FakeTransportMaterialization();
        var source = new FakeTransportSource { OnBuild = () => Task.FromResult<ITransportMaterialization>(instance) };
        var scenario = new FakeScenario();
        scenario.OnStartServer = _ => throw new InvalidOperationException("startup boom");
        var runner = new ScenarioRunner(clock);

        var exception = Assert.ThrowsAsync<ScenarioRunException>(
            () => Run(runner, source, scenario, 1));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.PrimaryException.Message, Is.EqualTo("startup boom"));
            Assert.That(scenario.StartServerCalls, Is.EqualTo(1));
            Assert.That(scenario.RunWorkerCalls, Is.Zero);
            Assert.That(instance.DisposeCalls, Is.EqualTo(1));
        });
        await Task.CompletedTask;
    }

    [Test]
    public async Task Materialization_failure_prevents_server_creation()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource
        {
            OnBuild = () => throw new InvalidOperationException("materialization boom"),
        };
        var scenario = new FakeScenario();
        var runner = new ScenarioRunner(clock);

        var exception = Assert.ThrowsAsync<ScenarioRunException>(
            () => Run(runner, source, scenario, 1));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.PrimaryException.Message, Is.EqualTo("materialization boom"));
            Assert.That(exception.Formulas, Is.Null);
            Assert.That(scenario.StartServerCalls, Is.Zero);
        });
        await Task.CompletedTask;
    }

    [Test]
    public async Task Hanging_materialization_creates_no_server_scenario()
    {
        var clock = new ManualTimeProvider();
        var instance = new FakeTransportMaterialization();
        var gate = new TaskCompletionSource<ITransportMaterialization>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new FakeTransportSource
        {
            OnBuild = () =>
            {
                entered.TrySetResult(true);
                return gate.Task;
            },
        };
        var scenario = new FakeScenario();
        var runner = new ScenarioRunner(clock);
        Task<TransportFormulaPair> run = Run(runner, source, scenario, 1);

        await entered.Task;
        clock.Advance(TimeSpan.FromSeconds(21));

        var exception = Assert.ThrowsAsync<ScenarioRunException>(async () => { await run; });
        Assert.Multiple(() =>
        {
            Assert.That(exception!.PrimaryException, Is.TypeOf<TimeoutException>());
            Assert.That(scenario.StartServerCalls, Is.Zero);
        });

        gate.TrySetResult(instance);
    }

    [Test]
    public async Task Server_disposal_failure_is_primary_when_no_worker_failed()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var cleanupFailure = new InvalidOperationException("server disposal");
        scenario.OnStartServer = _ => Task.FromResult<IScenarioServer>(
            new FakeScenarioServer
            {
                OnDispose = (_, _) => throw cleanupFailure,
            });
        var runner = new ScenarioRunner(clock);

        var exception = Assert.ThrowsAsync<ScenarioRunException>(
            () => Run(runner, source, scenario, 1));

        Assert.That(exception!.PrimaryException, Is.SameAs(cleanupFailure));
        await Task.CompletedTask;
    }

    [Test]
    public async Task Materialization_disposal_failure_is_primary_when_no_other_failure_exists()
    {
        var clock = new ManualTimeProvider();
        var cleanupFailure = new InvalidOperationException("source disposal");
        var instance = new FakeTransportMaterialization
        {
            OnDispose = () => throw cleanupFailure,
        };
        var source = new FakeTransportSource { OnBuild = () => Task.FromResult<ITransportMaterialization>(instance) };
        var scenario = new FakeScenario();
        var runner = new ScenarioRunner(clock);

        var exception = Assert.ThrowsAsync<ScenarioRunException>(
            () => Run(runner, source, scenario, 1));

        Assert.That(exception!.PrimaryException, Is.SameAs(cleanupFailure));
        await Task.CompletedTask;
    }

    [Test]
    public async Task Logger_error_is_primary_when_no_other_failure_exists()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        ForWorkers(scenario, context =>
        {
            context.Materialization.Logger.e("worker-log");
            return Task.CompletedTask;
        });
        var runner = new ScenarioRunner(clock);

        var exception = Assert.ThrowsAsync<ScenarioRunException>(
            () => Run(runner, source, scenario, 1));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.PrimaryException, Is.TypeOf<InvalidOperationException>());
            Assert.That(exception.PrimaryException.Message, Does.Contain("logger: ERROR:"));
            Assert.That(exception.PrimaryException.Message, Does.Contain("worker-log"));
        });
        await Task.CompletedTask;
    }

    [Test]
    public async Task Formula_result_is_returned_on_success()
    {
        var clock = new ManualTimeProvider();
        var instance = new FakeTransportMaterialization(formulas: new TransportFormulaPair("s", "c"));
        var source = new FakeTransportSource { OnBuild = () => Task.FromResult<ITransportMaterialization>(instance) };
        var scenario = new FakeScenario();
        var runner = new ScenarioRunner(clock);

        TransportFormulaPair result = await Run(runner, source, scenario, 1);

        Assert.That(result, Is.EqualTo(instance.Formulas));
    }

    [Test]
    public async Task Pre_release_cancellation_does_not_start_worker_bodies()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        using var caller = new CancellationTokenSource();
        int bodies = 0;
        scenario.OnStartServer = _ =>
        {
            caller.Cancel();
            return Task.FromResult<IScenarioServer>(new FakeScenarioServer());
        };
        scenario.OnRunWorker = (_, _) =>
        {
            bodies++;
            return Task.CompletedTask;
        };
        var runner = new ScenarioRunner(clock);

        Assert.That(
            async () => { await Run(runner, source, scenario, 2, cancellationToken: caller.Token); },
            Throws.TypeOf<OperationCanceledException>());
        await Task.CompletedTask;

        Assert.That(bodies, Is.Zero);
    }

    [Test]
    public async Task Caller_cancellation_with_a_stronger_worker_failure_uses_scenario_exception()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ForWorkers(scenario, async context =>
        {
            entered.TrySetResult(true);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw new InvalidOperationException("stronger worker fault");
            }
        });
        using var caller = new CancellationTokenSource();
        var runner = new ScenarioRunner(clock);
        Task<TransportFormulaPair> run = Run(runner, source, scenario, 1, cancellationToken: caller.Token);

        await entered.Task;
        caller.Cancel();

        var exception = Assert.ThrowsAsync<ScenarioRunException>(async () => { await run; });
        Assert.That(exception!.PrimaryException.Message, Is.EqualTo("stronger worker fault"));
    }

    [Test]
    public async Task Startup_timeout_prevents_worker_entry()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var server = new FakeScenarioServer();
        var gate = new TaskCompletionSource<IScenarioServer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.OnStartServer = _ =>
        {
            entered.TrySetResult(true);
            return gate.Task;
        };
        var runner = new ScenarioRunner(clock);
        Task<TransportFormulaPair> run = Run(runner, source, scenario, 1);

        await entered.Task;
        clock.Advance(TimeSpan.FromSeconds(11));

        var exception = Assert.ThrowsAsync<ScenarioRunException>(async () => { await run; });
        Assert.Multiple(() =>
        {
            Assert.That(exception!.PrimaryException, Is.TypeOf<TimeoutException>());
            Assert.That(scenario.StartServerCalls, Is.EqualTo(1));
            Assert.That(scenario.RunWorkerCalls, Is.Zero);
        });

        gate.TrySetResult(server);
    }

    [Test]
    public async Task Server_cleanup_receives_a_ten_second_absolute_deadline()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var server = new FakeScenarioServer();
        scenario.OnStartServer = _ => Task.FromResult<IScenarioServer>(server);
        var runner = new ScenarioRunner(clock);
        long start = clock.GetTimestamp();

        await Run(runner, source, scenario, 1);

        Assert.That(
            clock.Elapsed(start, server.LastDisposeDeadline!.Value),
            Is.EqualTo(TimeSpan.FromSeconds(10)));
    }

    [Test]
    public async Task Hanging_server_disposal_is_bounded_by_the_cleanup_deadline()
    {
        var clock = new ManualTimeProvider();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var hanging = new TaskCompletionSource<bool>();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.OnStartServer = _ => Task.FromResult<IScenarioServer>(
            new FakeScenarioServer
            {
                OnDispose = (_, _) =>
                {
                    entered.TrySetResult(true);
                    return hanging.Task;
                },
            });
        var runner = new ScenarioRunner(clock);
        Task<TransportFormulaPair> run = Run(runner, source, scenario, 1);

        await entered.Task;
        clock.Advance(TimeSpan.FromSeconds(11));

        var exception = Assert.ThrowsAsync<ScenarioRunException>(async () => { await run; });
        Assert.That(exception!.PrimaryException, Is.TypeOf<TimeoutException>());
        hanging.TrySetResult(true);
    }

    [Test]
    public async Task Hanging_materialization_disposal_is_bounded_by_the_cleanup_deadline()
    {
        var clock = new ManualTimeProvider();
        var hanging = new TaskCompletionSource<bool>();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var instance = new FakeTransportMaterialization
        {
            OnDispose = () =>
            {
                entered.TrySetResult(true);
                return new ValueTask(hanging.Task);
            },
        };
        var source = new FakeTransportSource { OnBuild = () => Task.FromResult<ITransportMaterialization>(instance) };
        var scenario = new FakeScenario();
        var runner = new ScenarioRunner(clock);
        Task<TransportFormulaPair> run = Run(runner, source, scenario, 1);

        await entered.Task;
        clock.Advance(TimeSpan.FromSeconds(11));

        var exception = Assert.ThrowsAsync<ScenarioRunException>(async () => { await run; });
        Assert.That(exception!.PrimaryException, Is.TypeOf<TimeoutException>());
        hanging.TrySetResult(true);
    }

    private static Task<TransportFormulaPair> Run(
        ScenarioRunner runner,
        ITransportSource source,
        IScenario scenario,
        int concurrency,
        CancellationToken cancellationToken = default)
    {
        return runner.RunAsync(source, scenario, concurrency, cancellationToken);
    }

    private static void ForWorkers(
        FakeScenario scenario,
        Func<ScenarioWorkerContext, Task> body)
    {
        scenario.OnRunWorker = (_, context) => body(context);
    }

    private static async Task WaitForAnyCancellationAsync(params CancellationToken[] tokens)
    {
        var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registrations = new List<CancellationTokenRegistration>(tokens.Length);
        try
        {
            foreach (CancellationToken token in tokens)
            {
                registrations.Add(token.Register(() => signal.TrySetResult(true)));
            }

            await signal.Task;
        }
        finally
        {
            foreach (CancellationTokenRegistration registration in registrations)
            {
                registration.Dispose();
            }
        }
    }
}
