using System;
using System.Threading;
using System.Threading.Tasks;

namespace Pontifex.EndToEndScenarios.Harness;

/// <summary>
/// Scripted scenario double. Configure it with gates, failures, or a hand-written
/// worker body. One instance serves the shared server and every worker, matching the
/// <see cref="IScenario"/> contract.
/// </summary>
public sealed class FakeScenario : IScenario
{
    private int _startServerCalls;
    private int _runWorkerCalls;

    public Func<ITransportMaterialization, Task<IScenarioServer>>? OnStartServer { get; set; }

    public Func<IScenarioServer, ScenarioWorkerContext, Task>? OnRunWorker { get; set; }

    public int StartServerCalls => Volatile.Read(ref _startServerCalls);

    public int RunWorkerCalls => Volatile.Read(ref _runWorkerCalls);

    public Task<IScenarioServer> StartServerAsync(ITransportMaterialization materialization)
    {
        Interlocked.Increment(ref _startServerCalls);
        if (OnStartServer is not null)
        {
            return OnStartServer(materialization);
        }

        return Task.FromResult<IScenarioServer>(new FakeScenarioServer());
    }

    public Task RunWorkerAsync(IScenarioServer server, ScenarioWorkerContext context)
    {
        Interlocked.Increment(ref _runWorkerCalls);
        if (OnRunWorker is not null)
        {
            return OnRunWorker(server, context);
        }

        return DefaultRunWorkerAsync(context);
    }

    private static Task DefaultRunWorkerAsync(ScenarioWorkerContext context)
    {
        return Task.CompletedTask;
    }
}

public sealed class FakeScenarioServer : IScenarioServer
{
    private readonly TaskCompletionSource<bool> _disposed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Func<TimeProvider, TimeSpan, CancellationToken, Task>? OnDrain { get; set; }

    public Func<TimeProvider, long, Task>? OnDispose { get; set; }

    public int DrainCalls { get; private set; }

    public int DisposeCalls { get; private set; }

    public TimeSpan? LastDrainTimeout { get; private set; }

    public long? LastDisposeDeadline { get; private set; }

    public Task Disposed => _disposed.Task;

    public Task DrainActiveCallbacksAsync(
        TimeProvider clock,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        DrainCalls++;
        LastDrainTimeout = timeout;
        if (OnDrain is not null)
        {
            return OnDrain(clock, timeout, cancellationToken);
        }

        return Task.CompletedTask;
    }

    public Task DisposeAsync(
        TimeProvider clock,
        long deadlineTimestamp)
    {
        DisposeCalls++;
        LastDisposeDeadline = deadlineTimestamp;
        try
        {
            return OnDispose is not null
                ? OnDispose(clock, deadlineTimestamp)
                : Task.CompletedTask;
        }
        finally
        {
            _disposed.TrySetResult(true);
        }
    }
}
