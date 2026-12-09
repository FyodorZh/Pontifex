using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.Factory;
using Pontifex.Factory.Compilation;
using Pontifex.Factory.Registration;
using Pontifex.TransportFormula;
using Pontifex.TransportFormula.Compilation;
using Pontifex.TransportFormula.Registry;
using Pontifex.TransportFormula.Semantics;
using Scriba;
using TransportTypeSet = Pontifex.TransportFormula.Registry.TransportTypeSet;

namespace Pontifex.EndToEndScenarios.Harness;

/// <summary>
/// Hand-written transport factory double. It resolves a formula to a declared
/// type and returns recording compilers and transports for the source tests.
/// </summary>
public sealed class FakeTransportFactory : ITransportFactory
{
    private readonly Dictionary<string, TransportType> _formulaTypes = new(StringComparer.Ordinal);

    public FakeTransportFactory(TransportType defaultType = TransportType.RawReliable)
    {
        DefaultType = defaultType;
    }

    public TransportType DefaultType { get; set; }

    public List<FakeCompiler> Compilers { get; } = new();

    public List<FakeTransport> Transports { get; } = new();

    public FakeTransportFactory Add(string formula, TransportType type)
    {
        _formulaTypes[formula] = type;
        return this;
    }

    public FormulaResolveResult Resolve(string formula, TransportTypeSet? expected = null)
    {
        if (!_formulaTypes.TryGetValue(formula, out TransportType type))
        {
            type = DefaultType;
        }

        if (expected is not null && !expected.IsAny && !expected.Contains(type))
        {
            return new FormulaResolveResult(
                null,
                new FactoryError(
                    "E_TEST_TYPE_MISMATCH",
                    $"Formula '{formula}' is {type}, not the expected type.",
                    FactoryPhase.Resolution,
                    null));
        }

        return new FormulaResolveResult(null, null);
    }

    public string Canonicalize(string formula) => formula;

    public ITransportCompiler CreateCompiler(TransportRole role, ILogger logger, IMemoryRental memory)
    {
        var compiler = new FakeCompiler(this, role, logger, memory);
        Compilers.Add(compiler);
        return compiler;
    }

    public TOutput Compile<TOutput>(
        string formula,
        ICompiler<TOutput> compiler,
        TransportTypeSet? expected = null)
    {
        if (expected is not null && !expected.IsAny)
        {
            if (!_formulaTypes.TryGetValue(formula, out TransportType type))
            {
                type = DefaultType;
            }

            if (!expected.Contains(type))
            {
                throw new FactoryException(new FactoryError(
                    "E_TEST_TYPE_MISMATCH",
                    $"Formula '{formula}' is {type}, not the expected type.",
                    FactoryPhase.Resolution,
                    null));
            }
        }

        if (compiler is FakeCompiler fake)
        {
            fake.LastFormula = formula;
        }

        return compiler.Compile(null!);
    }

    internal FakeTransport CreateTransport(FakeCompiler compiler)
    {
        var transport = new FakeTransport(
            DefaultType,
            compiler.LastFormula ?? "formula",
            compiler.Logger,
            compiler.Memory);
        Transports.Add(transport);
        return transport;
    }
}

public sealed class FakeCompiler : ITransportCompiler
{
    private readonly FakeTransportFactory _factory;

    public FakeCompiler(
        FakeTransportFactory factory,
        TransportRole role,
        ILogger logger,
        IMemoryRental memory)
    {
        _factory = factory;
        Role = role;
        Logger = logger;
        Memory = memory;
    }

    public TransportRole Role { get; }

    public ILogger Logger { get; }

    public IMemoryRental Memory { get; }

    public string? LastFormula { get; set; }

    public int CompileCount { get; private set; }

    public ITransport Compile(ResolvedFormula formula)
    {
        CompileCount++;
        return _factory.CreateTransport(this);
    }
}

public sealed class FakeTransport : ITransport
{
    private Action<StopReason>? _onStopped;

    public FakeTransport(
        TransportType type,
        string name,
        ILogger logger,
        IMemoryRental memory)
    {
        Type = type;
        Name = name;
        Log = logger;
        Memory = memory;
        IsValid = true;
    }

    public TransportType Type { get; }

    public string Name { get; }

    public bool IsValid { get; private set; }

    public bool IsStarted { get; private set; }

    public bool StartResult { get; set; } = true;

    public int StartCount { get; private set; }

    public int StopCount { get; private set; }

    public ILogger Log { get; }

    public IMemoryRental Memory { get; }

    public bool Start(Action<StopReason> onStopped)
    {
        StartCount++;
        if (!StartResult)
        {
            IsValid = false;
            return false;
        }

        _onStopped = onStopped ?? throw new ArgumentNullException(nameof(onStopped));
        IsStarted = true;
        return true;
    }

    public bool Stop(StopReason? reason = null)
    {
        StopCount++;
        if (!IsStarted)
        {
            return false;
        }

        IsStarted = false;
        Action<StopReason>? callback = _onStopped;
        _onStopped = null;
        callback?.Invoke(reason ?? StopReason.Void);
        return true;
    }

    public void GetControls(List<IControl> dst, Predicate<IControl>? predicate = null)
    {
    }
}

/// <summary>
/// Provider context double with an optional hanging disposal used to prove
/// bounded failure cleanup.
/// </summary>
public sealed class FakeAsyncContext : IAsyncDisposable
{
    private readonly TaskCompletionSource<bool> _completed =
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    public Func<ValueTask>? OnDispose { get; set; }

    public int DisposeCalls { get; private set; }

    public Task Completed => _completed.Task;

    public ValueTask DisposeAsync()
    {
        DisposeCalls++;
        try
        {
            return OnDispose?.Invoke() ?? ValueTask.CompletedTask;
        }
        finally
        {
            _completed.TrySetResult(true);
        }
    }
}
