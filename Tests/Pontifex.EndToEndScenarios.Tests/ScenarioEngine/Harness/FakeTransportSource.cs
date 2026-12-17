using System;
using System.Collections.Generic;
using System.Threading;
using Actuarius.Memory;
using Scriba;

namespace Pontifex.EndToEndScenarios.Harness;

/// <summary>
/// Scripted transport source double for runner tests. Every build can be recorded
/// or failed for tests that need a controlled startup failure.
/// </summary>
public sealed class FakeTransportSource : ITransportSource
{
    private readonly List<FakeTransport> _built = new();
    private int _buildServerCalls;
    private int _buildClientCalls;

    public FakeTransportSource(
        TransportType type = TransportType.RawReliable,
        string? serverFormula = null,
        string? clientFormula = null)
    {
        Type = type;
        ServerFormula = serverFormula ?? $"{type}-server";
        ClientFormula = clientFormula ?? $"{type}-client";
    }

    public TransportType Type { get; }

    public string ServerFormula { get; }

    public string ClientFormula { get; }

    public Exception? BuildServerException { get; set; }

    public Exception? BuildClientException { get; set; }

    public int BuildServerCalls => Volatile.Read(ref _buildServerCalls);

    public int BuildClientCalls => Volatile.Read(ref _buildClientCalls);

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

    public ITransport BuildServer(IMemoryRental memory, ILogger logger)
    {
        Interlocked.Increment(ref _buildServerCalls);
        if (BuildServerException is not null)
        {
            throw BuildServerException;
        }

        return Add(new FakeTransport(Type, ServerFormula, logger, memory));
    }

    public ITransport BuildClient(IMemoryRental memory, ILogger logger)
    {
        Interlocked.Increment(ref _buildClientCalls);
        if (BuildClientException is not null)
        {
            throw BuildClientException;
        }

        return Add(new FakeTransport(Type, ClientFormula, logger, memory));
    }

    private FakeTransport Add(FakeTransport transport)
    {
        lock (_built)
        {
            _built.Add(transport);
        }

        return transport;
    }
}
