# EndToEnd Scenario Engine — Test Suit

## Rationale

The engine executes one shared server and one or more concurrent workers with a
caller-supplied clock, cancellation, shared memory and logger, first-error log
interception, and fresh transport source builds. Keeping it independent from
concrete transports lets implementations register formulas without duplicating
execution machinery.

## Suite type

Test Suit.

## Root subject

`ScenarioRunner` together with the tightly coupled execution group:
`IScenario`, `ScenarioServer`, `ITransportSource`, `TransportSource`,
`ScenarioRunException`, `Pontifex.Utils.IScenarioClock`, and
`ErrorRecordingConsumer`.

## Contract references

- `Pontifex.EndToEndScenarios/Engine/ScenarioRunner.cs`
- `Pontifex.EndToEndScenarios/Engine/ScenarioServer.cs`
- `Pontifex.EndToEndScenarios/Engine/Abstractions/` (public contracts and DTOs)
- `Pontifex.EndToEndScenarios/Engine/TransportSource/TransportSource.cs`
- `Pontifex.EndToEndScenarios/Engine/Utils/Logger/ErrorRecordingConsumer.cs`
- `Pontifex/Utils/ScenarioClock/` (`IScenarioClock`, `Deadline`). The production
  `ScenarioClock` adapter is test infrastructure: its contract is covered only by
  `Tests/Pontifex.Tests/ScenarioClockTests.cs`, and this suite must not restate it.
- `Pontifex/Utils/ScenarioClock/ManualTimeProvider.cs`
- `Tests/Pontifex.EndToEndScenarios.Tests/TestSupport/TestClock.cs`
- `Pontifex/Abstractions/Transports/ITransport.cs`
- `Pontifex.Factory/ITransportFactory.cs`

## Layers

| Layer | Subject | Directory | Inheritance parent | Coverage |
|---|---|---|---|---|
| root | `ScenarioRunner` and tightly coupled engine types | `Tests/Pontifex.EndToEndScenarios.Tests/ScenarioEngine/` | n/a | `Tests/Pontifex.EndToEndScenarios.Tests/ScenarioEngine/Coverage.md` |

Layer naming convention: one root layer only, named after its directory.

## Directory layout

```text
Pontifex.EndToEndScenarios/                production library under test
  Pontifex.EndToEndScenarios.csproj
  Engine/
    ScenarioRunner.cs
    ScenarioServer.cs                      runner-owned server lifecycle
    TransportSource/
      TransportSource.cs
    Abstractions/
      IScenario.cs
      ITransportSource.cs
      ScenarioRunException.cs
    Utils/
      Logger/
        ErrorRecordingConsumer.cs
  Scenarios/
    Ping/                                  scenario implementations
Tests/Pontifex.EndToEndScenarios.Tests/    this test project
  Pontifex.EndToEndScenarios.Tests.csproj
  TestSupport/
    TestClock.cs                           shared timer-aware clock
  ScenarioEngine/                          this suite
    README.md
    Coverage.md
    required-tests.txt
    Harness/
      FakeScenario.cs
      FakeTransportSource.cs
      FakeTransportFactory.cs
    Tests/
      ErrorRecordingConsumerTests.cs
      ScenarioRunnerTests.cs
      TransportSourceTests.cs
```

There are no groups in this suite.

## Namespaces

Suite test files and the engine code they cover share the root namespace
`Pontifex.EndToEndScenarios`. Harness types use
`Pontifex.EndToEndScenarios.Harness`, per the suite-root-namespace rule in the
Tests rules.

## Harness layout

`Harness/` contains hand-written fakes for scenarios, sources,
transports, compilers, and factories. The shared
`TestSupport/TestClock.cs` lives at the test-project root and is reused by every
suite; it derives from the production
`Pontifex/Utils/ScenarioClock/ManualTimeProvider.cs`. Sibling suites do not copy
or reference this suite's harness.

There are no harness self-tests, so the `EndToEnd.ScenarioEngine.Harness`
category is not used.

## Coverage

Coverage is recorded per layer in [Coverage.md](Coverage.md).
`required-tests.txt` lists `<Fixture>.<TestMethod>` entries so every entry is
unique even when two fixtures share a method name.

## Categories

- Suite root category: `EndToEnd.ScenarioEngine`
- Additional filtering categories: none
- Harness category: `EndToEnd.ScenarioEngine.Harness` (declared for future
  harness self-tests, currently unused)

## Commands

```bash
dotnet test Tests/Pontifex.EndToEndScenarios.Tests/Pontifex.EndToEndScenarios.Tests.csproj \
  --filter "TestCategory=EndToEnd.ScenarioEngine"
dotnet test Tests/Pontifex.EndToEndScenarios.Tests/Pontifex.EndToEndScenarios.Tests.csproj \
  --list-tests
```

## Adding tests

Add suite test files under `ScenarioEngine/Tests/`. Keep every fixture marked
with `[Category("EndToEnd.ScenarioEngine")]`. Use the shared `TestClock` from
`TestSupport/` when a test needs a clock, and the local harness; do not use real
sleeps, wall-clock assertions, or concrete transports. Update `Coverage.md` and
`required-tests.txt` in the same change.

## Out of scope

- Concrete transport formulas, Direct/Net bindings, and protocol wrappers.
- `Pontifex.Api`.
- Transport-specific Ping scenarios and codec proofs (owned by the
  `EndToEnd.PingScenario` suite).
- Performance benchmarking and throughput thresholds.
- Timeouts, phase budgets, and hang detection; the engine has none.

## Rules

See [Tests/RULES.md](../../RULES.md).
