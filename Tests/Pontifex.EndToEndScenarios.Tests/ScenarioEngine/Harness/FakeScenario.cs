using System;
using System.Threading;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.StopReasons;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.EndToEndScenarios.Harness;

/// <summary>
/// Scripted scenario double. Configure it with gates, failures, or a hand-written
/// worker body. One instance serves the shared server and every worker, matching the
/// <see cref="IScenario"/> contract.
/// </summary>
public sealed class FakeScenario : IScenario
{
    private int _initializeServerCalls;
    private int _createStopReasonCalls;
    private int _runWorkerCalls;

    public TransportType TransportType { get; set; } = TransportType.RawReliable;

    public StopReason StopReason { get; set; } = new UserIntention("test", "fake server stop");

    public Func<ITransport, IMemoryRental, ILogger, Task>? OnInitializeServer { get; set; }

    public Func<ITransportSource, IScenarioClock, IMemoryRental, ILogger, CancellationToken, int, Task>? OnRunWorker { get; set; }

    public int InitializeServerCalls => Volatile.Read(ref _initializeServerCalls);

    public int CreateStopReasonCalls => Volatile.Read(ref _createStopReasonCalls);

    public int RunWorkerCalls => Volatile.Read(ref _runWorkerCalls);

    public Task InitializeServerAsync(
        ITransport server,
        IMemoryRental memory,
        ILogger logger)
    {
        Interlocked.Increment(ref _initializeServerCalls);
        if (OnInitializeServer is not null)
        {
            return OnInitializeServer(server, memory, logger);
        }

        return Task.CompletedTask;
    }

    public StopReason CreateServerStopReason()
    {
        Interlocked.Increment(ref _createStopReasonCalls);
        return StopReason;
    }

    public Task RunWorkerAsync(
        ITransportSource source,
        IScenarioClock clock,
        IMemoryRental memory,
        ILogger logger,
        CancellationToken cancellationToken,
        int workerId)
    {
        Interlocked.Increment(ref _runWorkerCalls);
        if (OnRunWorker is not null)
        {
            return OnRunWorker(
                source,
                clock,
                memory,
                logger,
                cancellationToken,
                workerId);
        }

        return Task.CompletedTask;
    }
}
