using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.EndToEndScenarios.Harness;
using Scriba;

namespace Pontifex.EndToEndScenarios;

[TestFixture]
[Category("EndToEnd.ScenarioEngine")]
public sealed class ScenarioRunnerTests
{
    [TestCase(0)]
    [TestCase(-1)]
    public void Concurrency_below_one_is_rejected(int concurrency)
    {
        var clock = new TestClock();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var runner = new ScenarioRunner(clock);

        Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => Run(runner, source, scenario, concurrency));

        Assert.Multiple(() =>
        {
            Assert.That(source.BuildServerCalls, Is.Zero);
            Assert.That(scenario.InitializeServerCalls, Is.Zero);
        });
    }

    [Test]
    public async Task Each_worker_runs_once()
    {
        var clock = new TestClock();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        int[] runs = new int[3];
        ForWorkers(scenario, (workerId, _, _, _, _) =>
        {
            runs[workerId]++;
            return Task.CompletedTask;
        });
        var runner = new ScenarioRunner(clock);

        await Run(runner, source, scenario, 3);

        Assert.Multiple(() =>
        {
            Assert.That(runs, Is.EqualTo(new[] { 1, 1, 1 }));
            Assert.That(scenario.InitializeServerCalls, Is.EqualTo(1));
            Assert.That(scenario.RunWorkerCalls, Is.EqualTo(3));
        });
    }

    [Test]
    public async Task Barrier_proves_worker_overlap()
    {
        var clock = new TestClock();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        const int concurrency = 3;
        int entered = 0;
        var allEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ForWorkers(scenario, async (_, _, _, _, _) =>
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
    public async Task One_server_and_every_worker_share_the_same_source()
    {
        var clock = new TestClock();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var serverTransports = new List<ITransport>();
        var ids = new HashSet<int>();
        var workerSources = new List<ITransportSource>();
        scenario.OnInitializeServer = (transport, _, _) =>
        {
            lock (serverTransports)
            {
                serverTransports.Add(transport);
            }

            return Task.CompletedTask;
        };
        scenario.OnRunWorker = (source, _, _, _, _, workerId) =>
        {
            lock (workerSources)
            {
                ids.Add(workerId);
                workerSources.Add(source);
            }

            return Task.CompletedTask;
        };
        var runner = new ScenarioRunner(clock);

        await Run(runner, source, scenario, 3);

        Assert.Multiple(() =>
        {
            Assert.That(scenario.InitializeServerCalls, Is.EqualTo(1));
            Assert.That(scenario.RunWorkerCalls, Is.EqualTo(3));
            Assert.That(serverTransports, Has.Count.EqualTo(1));
            Assert.That(ids, Is.EquivalentTo(new[] { 0, 1, 2 }));
            Assert.That(
                workerSources.All(candidate => ReferenceEquals(
                    candidate,
                    workerSources[0])),
                Is.True);
        });
    }

    [Test]
    public async Task Synchronously_blocked_first_worker_does_not_block_release()
    {
        var clock = new TestClock();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var secondEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new ManualResetEventSlim(false);
        ForWorkers(scenario, (workerId, _, _, _, _) =>
        {
            if (workerId == 0)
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
            Task run = Run(runner, source, scenario, 2);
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
    public async Task Gated_worker_failure_cancels_siblings()
    {
        var clock = new TestClock();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var allEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int entered = 0;
        var fail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ForWorkers(scenario, async (workerId, cancellationToken, _, _, _) =>
        {
            if (Interlocked.Increment(ref entered) == 2)
            {
                allEntered.TrySetResult(true);
            }

            if (workerId == 0)
            {
                await fail.Task;
                throw new InvalidOperationException("worker boom");
            }

            await WaitForAnyCancellationAsync(cancellationToken);
            siblingCanceled.TrySetResult(true);
        });
        var runner = new ScenarioRunner(clock);
        Task run = Run(runner, source, scenario, 2);

        await allEntered.Task;
        fail.TrySetResult(true);

        var exception = Assert.ThrowsAsync<ScenarioRunException>(async () => { await run; });
        await siblingCanceled.Task;

        Assert.That(exception!.PrimaryException.Message, Is.EqualTo("worker boom"));
    }

    [Test]
    public async Task Already_canceled_caller_token_skips_source_builds()
    {
        var clock = new TestClock();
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
            Assert.That(source.BuildServerCalls, Is.Zero);
            Assert.That(scenario.InitializeServerCalls, Is.Zero);
        });
    }

    [Test]
    public async Task Caller_cancellation_after_release_cancels_workers()
    {
        var clock = new TestClock();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ForWorkers(scenario, async (_, cancellationToken, _, _, _) =>
        {
            entered.TrySetResult(true);
            await WaitForAnyCancellationAsync(cancellationToken);
            workerCanceled.TrySetResult(true);
        });
        using var caller = new CancellationTokenSource();
        var runner = new ScenarioRunner(clock);
        Task run = Run(runner, source, scenario, 1, cancellationToken: caller.Token);

        await entered.Task;
        caller.Cancel();

        Assert.That(async () => { await run; }, Throws.TypeOf<OperationCanceledException>());
        await workerCanceled.Task;
    }

    [Test]
    public async Task Worker_fault_remains_primary_when_server_cleanup_fails()
    {
        var clock = new TestClock();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var cleanupFailure = new InvalidOperationException("server cleanup");
        scenario.OnInitializeServer = (transport, _, _) =>
        {
            ((FakeTransport)transport).StopException = cleanupFailure;
            return Task.CompletedTask;
        };
        scenario.OnRunWorker = (_, _, _, _, _, _) => throw new InvalidOperationException("worker fault");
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
        var clock = new TestClock();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        ForWorkers(scenario, (workerId, _, _, _, _) =>
            throw new InvalidOperationException($"fault {workerId}"));
        var runner = new ScenarioRunner(clock);

        var exception = Assert.ThrowsAsync<ScenarioRunException>(
            () => Run(runner, source, scenario, 2));

        Assert.That(exception!.PrimaryException.Message, Is.EqualTo("fault 0"));
        await Task.CompletedTask;
    }

    [Test]
    public async Task Startup_failure_prevents_worker_entry()
    {
        var clock = new TestClock();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        scenario.OnInitializeServer = (_, _, _) => throw new InvalidOperationException("startup boom");
        var runner = new ScenarioRunner(clock);

        var exception = Assert.ThrowsAsync<ScenarioRunException>(
            () => Run(runner, source, scenario, 1));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.PrimaryException.Message, Is.EqualTo("startup boom"));
            Assert.That(scenario.InitializeServerCalls, Is.EqualTo(1));
            Assert.That(scenario.RunWorkerCalls, Is.Zero);
        });
        await Task.CompletedTask;
    }

    [Test]
    public async Task Server_build_failure_prevents_initialization()
    {
        var clock = new TestClock();
        var source = new FakeTransportSource
        {
            BuildServerException = new InvalidOperationException("build boom"),
        };
        var scenario = new FakeScenario();
        var runner = new ScenarioRunner(clock);

        var exception = Assert.ThrowsAsync<ScenarioRunException>(
            () => Run(runner, source, scenario, 1));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.PrimaryException.Message, Is.EqualTo("build boom"));
            Assert.That(scenario.InitializeServerCalls, Is.Zero);
        });
        await Task.CompletedTask;
    }

    [Test]
    public async Task Server_disposal_failure_is_primary_when_no_worker_failed()
    {
        var clock = new TestClock();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var cleanupFailure = new InvalidOperationException("server disposal");
        scenario.OnInitializeServer = (transport, _, _) =>
        {
            ((FakeTransport)transport).StopException = cleanupFailure;
            return Task.CompletedTask;
        };
        var runner = new ScenarioRunner(clock);

        var exception = Assert.ThrowsAsync<ScenarioRunException>(
            () => Run(runner, source, scenario, 1));

        Assert.That(exception!.PrimaryException, Is.SameAs(cleanupFailure));
        await Task.CompletedTask;
    }

    [Test]
    public async Task Logger_error_fails_when_no_other_failure_exists()
    {
        var clock = new TestClock();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        ForWorkers(scenario, (_, _, _, logger, _) =>
        {
            logger.e("worker-log");
            return Task.CompletedTask;
        });
        var runner = new ScenarioRunner(clock);

        var exception = Assert.ThrowsAsync<ScenarioRunException>(
            () => Run(runner, source, scenario, 1));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.PrimaryException, Is.TypeOf<InvalidOperationException>());
            Assert.That(exception.PrimaryException.Message, Does.StartWith("logger: ERROR: "));
            Assert.That(exception.PrimaryException.Message, Does.Contain("worker-log"));
        });
        await Task.CompletedTask;
    }

    [Test]
    public async Task Pre_release_cancellation_does_not_start_worker_bodies()
    {
        var clock = new TestClock();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        using var caller = new CancellationTokenSource();
        int bodies = 0;
        scenario.OnInitializeServer = (_, _, _) =>
        {
            caller.Cancel();
            return Task.CompletedTask;
        };
        scenario.OnRunWorker = (_, _, _, _, _, _) =>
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
        var clock = new TestClock();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ForWorkers(scenario, async (_, cancellationToken, _, _, _) =>
        {
            entered.TrySetResult(true);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw new InvalidOperationException("stronger worker fault");
            }
        });
        using var caller = new CancellationTokenSource();
        var runner = new ScenarioRunner(clock);
        Task run = Run(runner, source, scenario, 1, cancellationToken: caller.Token);

        await entered.Task;
        caller.Cancel();

        var exception = Assert.ThrowsAsync<ScenarioRunException>(async () => { await run; });
        Assert.That(exception!.PrimaryException.Message, Is.EqualTo("stronger worker fault"));
    }

    [Test]
    public async Task Run_hands_the_injected_memory_and_logger_to_the_server_and_every_worker()
    {
        var clock = new TestClock();
        var source = new FakeTransportSource();
        var scenario = new FakeScenario();
        IMemoryRental memory = MemoryRental.Shared;
        var serverMemory = new List<IMemoryRental>();
        var serverLoggers = new List<ILogger>();
        scenario.OnInitializeServer = (_, runMemory, runLogger) =>
        {
            lock (serverMemory)
            {
                serverMemory.Add(runMemory);
                serverLoggers.Add(runLogger);
            }

            return Task.CompletedTask;
        };
        var workerMemory = new List<IMemoryRental>();
        var workerLoggers = new List<ILogger>();
        ForWorkers(scenario, (_, _, memoryValue, loggerValue, _) =>
        {
            lock (workerMemory)
            {
                workerMemory.Add(memoryValue);
                workerLoggers.Add(loggerValue);
            }

            return Task.CompletedTask;
        });
        var runner = new ScenarioRunner(clock);

        await Run(runner, source, scenario, 3, memory: memory);

        Assert.Multiple(() =>
        {
            Assert.That(serverMemory, Has.Count.EqualTo(1));
            Assert.That(serverLoggers, Has.Count.EqualTo(1));
            Assert.That(ReferenceEquals(serverMemory[0], memory), Is.True);
            Assert.That(workerMemory, Has.Count.EqualTo(3));
            Assert.That(workerLoggers, Has.Count.EqualTo(3));
            Assert.That(workerMemory.All(candidate => ReferenceEquals(candidate, memory)), Is.True);
            Assert.That(
                serverLoggers.All(serverLogger => workerLoggers.All(
                    workerLogger => ReferenceEquals(serverLogger, workerLogger))),
                Is.True);
        });
    }

    private static Task Run(
        ScenarioRunner runner,
        ITransportSource source,
        IScenario scenario,
        int concurrency,
        CancellationToken cancellationToken = default,
        IMemoryRental? memory = null)
    {
        return runner.RunAsync(
            source,
            scenario,
            concurrency,
            memory,
            cancellationToken);
    }

    private static void ForWorkers(
        FakeScenario scenario,
        Func<int, CancellationToken, IMemoryRental, ILogger, ITransportSource, Task> body)
    {
        scenario.OnRunWorker = (source, _, memory, logger, cancellationToken, workerId) =>
            body(workerId, cancellationToken, memory, logger, source);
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
