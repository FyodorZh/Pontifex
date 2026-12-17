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
libraries. The time seam is `Pontifex.Utils.IScenarioClock` from the `Pontifex`
library, which wraps `System.TimeProvider`.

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
    ScenarioServer.cs                   runner-owned shared server lifecycle
    TransportSource/
      TransportSource.cs                fixed-formula transport source and builder
    Abstractions/                        public contracts and data-transfer types
      IScenario.cs                       scenario contract
      ITransportSource.cs                source and transport builder contract
      ScenarioRunException.cs            run failure contract
    Utils/                               supporting helpers
      Logger/
        ErrorRecordingConsumer.cs        first-error Scriba log consumer
  Scenarios/                            scenario implementations
    Ping/
      PingPayload.cs                    exact-size payload codec
      PingScenarioSupport.cs            shared worker timing, signals, and run loop
      PingClientExchangeState.cs        shared raw Ping exchange state
      PingEchoResponder.cs              shared raw echo responder
      RawReliable/
        PingRawReliableScenario.cs
      RRReliable/
        PingRRReliableScenario.cs
```

Everything under `Scenarios/Ping/` lives in the single namespace
`Pontifex.EndToEndScenarios.Scenarios.Ping`. The engine code lives in
`Pontifex.EndToEndScenarios`.

## Run model

A run has exactly one shared server and `Concurrency` concurrent workers.

- The runner uses the supplied transport source for the shared server and every
  worker and invokes the single provided scenario instance with worker ids
  `0..Concurrency-1`. Implementations must therefore be stateless across a run
  and tolerate concurrent `RunWorkerAsync` calls.
- `ScenarioRunner.RunAsync` takes the worker concurrency directly; a value below
  one is rejected before any transport build. Run length belongs to the scenario:
  each implementation exposes its own duration option, for example
  `PingRawReliableScenario.Duration`. A null duration executes one minimal
  operation per worker; a positive duration must be between 1 second and 24 hours
  inclusive, and zero, negative, and larger values are rejected by the scenario.
- A positive scenario duration is measured on the worker clock once the
  scenario's operation loop starts. The scenario stops itself at its own
  deadline; the runner does not schedule a stop timer.
- The runner cancels every worker through one cancellation token only on caller
  cancellation or when a worker faults. Cancellation is non-graceful: workers
  stop their own transport as soon as possible and do not have to complete a
  pending exchange.
- Worker scenarios receive one cancellation token and the run's
  `IScenarioClock`. The clock is only a scenario timing seam; the runner has no
  timeout or hang detection.
- The run owns the memory rental and the logger.
  `ScenarioRunner.RunAsync` accepts the memory optionally, falls back to
  `MemoryRental.Shared`, and creates a Scriba `Logger` backed by an
  `ErrorRecordingConsumer` for the run. The resolved memory and logger are
  supplied to `IScenario.InitializeServerAsync`, to every worker's
  `RunWorkerAsync` call, and therefore to every `BuildServer`/`BuildClient` call.
  The source owns neither, so all transports of one run compile against the
  same memory and the same log sink.
- Scenario server methods are low-level producers. A scenario validates the
  server transport type, creates the handler or handler factory, and calls the
  transport's `Init` method. The runner builds the transport, starts it, stops
  partial startup on failure, and owns stop and stopped-callback tracking.
- After the workers finish, the runner stops the shared server and waits for its
  stopped callback. A failure from cleanup is attached as the inner exception
  when the run already failed for another reason.
- `ErrorRecordingConsumer` keeps only the first `ERROR` or `FATAL` log message.
  If the run has no other failure and any error was logged, the run fails with
  that first error.

## Ping scenarios

Both Ping scenarios validate `PayloadSize`, `Duration`,
`MaxPingsInProgress`, and `Timeout`:

- the in-flight window is `MaxPingsInProgress + 1` (default `1`, two in flight);
- a null `Duration` sends the whole window once and waits for the Pongs;
- a positive `Duration` sends the window and sends a replacement Ping for every
  confirmed Pong until the deadline, with no inter-operation delay;
- `Timeout` bounds connection establishment, each Ping exchange, and the
  terminal callback wait after stop (default 10 seconds);
- payload buffers are rented from the shared recyclable byte-array pool, and the
  server echoes a received payload by transferring that buffer back without
  cloning it;
- the shared server validates every received Ping payload before echoing; an
  invalid payload is logged and rejected (Raw disconnects the endpoint, RR
  rejects the request).

## Public contracts

Consumers implement or use these public types:

- `IScenario` and `ScenarioRunException` in `Engine/Abstractions/`;
  `ScenarioServer` in `Engine/`.
- `ITransportSource` in `Engine/Abstractions/ITransportSource.cs`;
  `TransportSource` in `Engine/TransportSource/`.
- `ScenarioRunner` and `ErrorRecordingConsumer`.
- `Pontifex.Utils.IScenarioClock`, `Pontifex.Utils.Deadline`, and
  `Pontifex.Utils.ScenarioClock` from the `Pontifex` library as the run's time
  seam.
- The Ping scenario group in `Pontifex.EndToEndScenarios.Scenarios.Ping`:
  `Ping<TransportTypeName>Scenario` per transport, plus `PingPayload`.

`ITransportSource` exposes the transport type, the server and client formulas,
and the two build operations. `BuildServer` and `BuildClient` take the run's `IMemoryRental`
and `ILogger`; the source owns neither.

## Consumer responsibilities

- Build an `ITransportSource` for the transport under test, using
  `TransportSource` for a fixed formula pair. Every build compiles a fresh
  transport from the factory.
- Construct the scenario instance with its own configuration, including its run
  duration, and pass the case concurrency to `ScenarioRunner.RunAsync`. Pass a
  shared `IMemoryRental` when the case needs to inspect memory accounting; omit
  it to use `MemoryRental.Shared`.
- Run `ScenarioRunner.RunAsync`, then perform any same-name cleanup probe through
  the public transport API using the formulas exposed by the source.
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
