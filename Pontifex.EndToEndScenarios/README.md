# Pontifex EndToEndScenarios

Reusable, transport-independent end-to-end execution engine for Pontifex
transports, plus the scenario implementations for the two reliable transport
contracts.

This is a production library. It references only `Pontifex` and
`Pontifex.Factory`; it never references a concrete transport, a protocol/wrapper
project, or `Pontifex.Api`. Implementation projects own formula registration and
case selection and consume this library.

## Target framework

The library targets `netstandard2.1` with C# 9 like the other production
libraries. Two compatibility measures make that possible:

- `System.TimeProvider` and `System.Threading.ITimer` come from the
  `Microsoft.Bcl.TimeProvider` package; on .NET 8 and later the package resolves
  to the framework types, so consumers see no difference.
- `TimeProvider_Ext.InvokeBoundedAsync`, `WaitBoundedAsync`, and
  `WaitForCompletionAsync` implement the bounded waits on `ITimer` instead of the
  .NET 8 `Task.WaitAsync` provider overloads. Wait completions use
  `TaskCompletionSource<bool>` because the non-generic `TaskCompletionSource` is
  a .NET 5 API.

The project uses no `record` and no `init` accessor, and it deliberately does not
polyfill `System.Runtime.CompilerServices.IsExternalInit`. Adding a positional
record therefore fails fast with `CS0518`; convert it to a class instead of
reintroducing the polyfill.

## Layout

```text
Pontifex.EndToEndScenarios/
  Pontifex.EndToEndScenarios.csproj
  Engine/                               execution engine
    ScenarioRunner.cs                   run orchestration
    TransportMaterialization.cs         per-run materialized transport construction
    TransportSource/                    transport sources
      TransportSource.cs                abstract source base and materialization pipeline
      StaticTransportSource.cs          fixed-formula source
      DynamicTransportSource.cs         per-materialization provider source
    Abstractions/                        public contracts and data-transfer types
      IScenario.cs                       scenario contract
      IScenarioServer.cs                 server lifecycle contract
      ITransportSource.cs                source contract
      ITransportMaterialization.cs       per-run materialization contract
      ScenarioWorkerContext.cs                worker context
      ScenarioRunException.cs            run failure contract
      TransportFormulaContracts.cs       formula pair, result, and provider
      RecordedLogMessage.cs              recorded log entry
    Utils/                               supporting helpers
      TimeProvider_Ext.cs                clock extensions: deadline math and bounded waits
      RecordingLogger.cs                 thread-safe error/fatal recording
      ScenarioCleanup.cs                 cleanup budget and partial-startup stop
      ServerHandlerTracker.cs            handler quiescence counting
      RawReliableTrackingServerHandlerFactory.cs
  Scenarios/                            scenario implementations
    Ping/
      PingPayload.cs                    exact-size payload codec
      PingScenarioSupport.cs            shared worker timing, signals, and run loop
      PingClientExchangeState.cs        shared raw Ping exchange state
      PingEchoResponder.cs              shared raw echo responder
      PingRawScenarioServer.cs          shared raw server disposal wrapper
      CallbackTracker.cs                shared request-callback admission and draining
      RawReliable/
        PingRawReliableScenario.cs
      RRReliable/
        PingRRReliableScenario.cs
```

Everything under `Scenarios/Ping/` lives in the single namespace
`Pontifex.EndToEndScenarios.Scenarios.Ping`. The engine code lives in
`Pontifex.EndToEndScenarios`.

## Shared Ping core

The two Ping scenarios keep only transport-specific lifecycle code. The
following rules are shared and MUST NOT be reimplemented per transport:

- `PingScenarioSupport.cs` owns the single worker loop, cancellation-aware
  callback wait, inter-operation delay, and best-effort shutdown. There is no
  graceful progress or deadline state machine.
- `PingClientExchangeState.cs` owns raw client sequence preparation, Pong
  validation, and received-buffer release.
- `PingEchoResponder.cs` owns raw echo cloning, size checks, sends, and
  buffer release.
- `CallbackTracker.cs` owns request-callback admission, exit, snapshots, and
  bounded draining for the RR transports.
- `PingRawScenarioServer.cs` owns raw server disposal after handler quiescence.
- `ServerHandlerTracker.cs` owns creating/created/stopped handler counting used by
  both tracking server handler factories.

Transport-specific error text is still composed by each scenario so failure
messages name the transport under test.

## Scenario naming convention

- scenario: `{ScenarioName}{TransportTypeName}Scenario`, for example
  `PingRawReliableScenario`. A scenario instance is immutable configuration plus
  behavior; the test project owns the configuration set and constructs the
  instance directly.

## Run model

A run has exactly one shared server and `Concurrency` concurrent workers.

- The runner creates one fresh transport materialization and invokes the single
  provided scenario instance for the shared server and every worker with ids
  `0..Concurrency-1`. Implementations must therefore be stateless across a run
  and tolerate concurrent `RunWorkerAsync` calls.
- `ScenarioRunner.RunAsync` takes the worker concurrency directly; a value below
  one is rejected before any materialization. Run length belongs to
  the scenario: each implementation exposes its own duration option, for example
  `PingRawReliableScenario.Duration`. A null duration executes one minimal
  operation per worker; a positive duration must be between 1 second and 24 hours
  inclusive, and zero, negative, and larger values are rejected by the scenario.
  A scenario's `Delay` is an inter-operation delay, never a run length.
- A positive scenario duration is measured on the worker clock once the
  scenario's operation loop starts. The scenario stops itself at its own
  deadline; the runner does not schedule a stop timer.
- The runner cancels every worker through one cancellation token only on caller
  cancellation or when a worker faults. Cancellation is non-graceful: workers
  stop their own transport as soon as possible and do not have to complete a
  pending exchange.
- Worker scenarios receive one cancellation token and the run's clock. The
  scenario uses a fixed internal cleanup timeout for best-effort transport stop
  waits. The runner owns bounded startup, server disposal, and materialization
  disposal; it has no worker watchdog.
- A server whose quiescence is proven by terminal-handler tracking may complete
  live draining immediately, provided its disposal waits for all tracked
  handlers.

## Public contracts

Consumers implement or use these public types:

- `IScenario` in `Engine/Abstractions/IScenario.cs` and `IScenarioServer` in
  `Engine/Abstractions/IScenarioServer.cs`.
- `ScenarioWorkerContext` and `ScenarioRunException` in `Engine/Abstractions/`.
- `ITransportSource` in `Engine/Abstractions/ITransportSource.cs`;
  `ITransportMaterialization` in `Engine/Abstractions/ITransportMaterialization.cs`;
  `TransportFormulaPair`, `TransportFormulaResult`, and `TransportFormulaProvider`
  in `Engine/Abstractions/TransportFormulaContracts.cs`; the abstract
  `TransportSource` base and its `StaticTransportSource` and
  `DynamicTransportSource` subclasses in `Engine/TransportSource/`.
- `ScenarioRunner`, `RecordingLogger`, `TimeProvider_Ext`, and the tracking
  handler factories.
- The Ping scenario group in `Pontifex.EndToEndScenarios.Scenarios.Ping`:
  `Ping<TransportTypeName>Scenario` per transport, plus `PingPayload`.

`ScenarioRunException` is the single post-validation non-cancellation failure
shape. It exposes `PrimaryException`, an optional `InnerException` carrying a
cleanup or logger failure, and the materialized `Formulas` when available.
Pre-run argument validation throws `ArgumentException`.

`RecordingLogger` is a thread-safe `ILoggerExt` implementation that records
error and fatal messages. Assertion helpers over it belong to test projects, not
to this library.

## Consumer responsibilities

- Build an `ITransportSource` for the transport under test, using
  `StaticTransportSource` for fixed formulas or `DynamicTransportSource` for
  per-materialization formulas. Each `Build` call returns a fresh
  materialization and provider context.
- Construct the scenario instance with its own configuration, including its run
  duration, and pass the case concurrency to `ScenarioRunner.RunAsync`.
- Run `ScenarioRunner.RunAsync`, then perform any same-name cleanup probe through
  the public transport API using the returned or precomputed formula pair.
- Declare the case matrix, execution settings, and NUnit categories in the
  implementation test project. Do not add transport formulas or categories here.

## Build

```bash
dotnet build Pontifex.EndToEndScenarios/Pontifex.EndToEndScenarios.csproj
```

## Out of scope

- Concrete transport implementations, bindings, and formula schemes.
- Protocol and wrapper projects.
- `Pontifex.Api`.
- Test suites and test doubles; they live in
  `Tests/Pontifex.EndToEndScenarios.Tests`.
- Performance benchmarking and throughput thresholds.
