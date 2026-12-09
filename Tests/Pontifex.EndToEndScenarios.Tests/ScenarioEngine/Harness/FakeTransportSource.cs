using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Actuarius.Memory;

namespace Pontifex.EndToEndScenarios.Harness;

/// <summary>
/// Scripted transport source double for runner tests. Every materialization can be
/// gated, failed, or completed with a fresh materialization.
/// </summary>
public sealed class FakeTransportSource : ITransportSource
{
    private int _buildCalls;

    public FakeTransportSource(TransportType type = TransportType.RawReliable)
    {
        Type = type;
    }

    public TransportType Type { get; }

    public Func<Task<ITransportMaterialization>>? OnBuild { get; set; }

    public int BuildCalls => Volatile.Read(ref _buildCalls);

    public Task<ITransportMaterialization> Build()
    {
        Interlocked.Increment(ref _buildCalls);
        return OnBuild is not null
            ? OnBuild()
            : Task.FromResult<ITransportMaterialization>(new FakeTransportMaterialization(Type));
    }
}

public sealed class FakeTransportMaterialization : ITransportMaterialization
{
    private readonly List<FakeTransport> _built = new();
    private readonly TaskCompletionSource<bool> _disposed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposeState;

    public FakeTransportMaterialization(
        TransportType type = TransportType.RawReliable,
        string id = "fake-instance",
        RecordingLogger? logger = null,
        IMemoryRental? memory = null,
        TransportFormulaPair? formulas = null,
        Func<ValueTask>? onDispose = null)
    {
        Type = type;
        Id = id;
        Logger = logger ?? new RecordingLogger();
        Memory = memory ?? MemoryRental.Shared;
        Formulas = formulas ?? new TransportFormulaPair($"{id}-server", $"{id}-client");
        OnDispose = onDispose;
    }

    public TransportType Type { get; }

    public string Id { get; }

    public TransportFormulaPair Formulas { get; }

    public RecordingLogger Logger { get; }

    public IMemoryRental Memory { get; }

    public Func<ValueTask>? OnDispose { get; set; }

    public int BuildServerCalls { get; private set; }

    public int BuildClientCalls { get; private set; }

    public int DisposeCalls { get; private set; }

    public bool IsDisposed => Volatile.Read(ref _disposeState) != 0;

    public Task Disposed => _disposed.Task;

    public IReadOnlyList<FakeTransport> Built
    {
        get
        {
            lock (_built)
            {
                return _built.ToArray();
            }
        }
    }

    public ITransport BuildServer()
    {
        ThrowIfDisposed();
        BuildServerCalls++;
        return Add(new FakeTransport(Type, Formulas.ServerFormula, Logger, Memory));
    }

    public ITransport BuildClient()
    {
        ThrowIfDisposed();
        BuildClientCalls++;
        return Add(new FakeTransport(Type, Formulas.ClientFormula, Logger, Memory));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        DisposeCalls++;
        try
        {
            if (OnDispose is not null)
            {
                await OnDispose().ConfigureAwait(false);
            }
        }
        finally
        {
            _disposed.TrySetResult(true);
        }
    }

    private FakeTransport Add(FakeTransport transport)
    {
        lock (_built)
        {
            _built.Add(transport);
        }

        return transport;
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposeState) != 0)
        {
            throw new ObjectDisposedException(nameof(FakeTransportMaterialization));
        }
    }
}
