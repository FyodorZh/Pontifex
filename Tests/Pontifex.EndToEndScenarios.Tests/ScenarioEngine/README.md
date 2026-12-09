# EndToEnd Scenario Engine — Test Suit

## Rationale

The engine executes one shared server and one or more concurrent workers with
deterministic manual time, bounded startup and cleanup, caller/peer
cancellation, and exact payload codecs. Keeping it independent from concrete
transports lets implementations register formulas without duplicating execution
machinery.

## Suite type

Test Suit.

## Root subject

`ScenarioRunner` together with the tightly coupled execution group:
`ScenarioRunException`, `ScenarioWorkerContext`,
`IScenario`/`IScenarioServer`, `ITransportSource`/`ITransportMaterialization`,
`StaticTransportSource`, `DynamicTransportSource`, `TimeProvider_Ext`,
`RecordingLogger`, and `RawReliableTrackingServerHandlerFactory`.

## Contract references

- `Pontifex.EndToEndScenarios/Engine/ScenarioRunner.cs`
- `Pontifex.EndToEndScenarios/Engine/Abstractions/` (public contracts and DTOs)
- `Pontifex.EndToEndScenarios/Engine/TransportSource/`
- `Pontifex.EndToEndScenarios/Engine/Utils/TimeProvider_Ext.cs`
- `Pontifex.EndToEndScenarios/Engine/Utils/RecordingLogger.cs`
- `Pontifex.EndToEndScenarios/Engine/Utils/RawReliableTrackingServerHandlerFactory.cs`
- `Tests/Pontifex.EndToEndScenarios.Tests/TestSupport/ManualTimeProvider.cs`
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
    TransportMaterialization.cs
    TransportSource/
      TransportSource.cs
      StaticTransportSource.cs
      DynamicTransportSource.cs
    Abstractions/                            public contracts and DTOs
      IScenario.cs
      IScenarioServer.cs
      ITransportSource.cs
      ITransportMaterialization.cs
      ScenarioWorkerContext.cs
      ScenarioRunException.cs
      TransportFormulaContracts.cs
      RecordedLogMessage.cs
    Utils/                                   supporting helpers
      ScenarioCleanup.cs
      ServerHandlerTracker.cs
      TimeProvider_Ext.cs
      RecordingLogger.cs
      RawReliableTrackingServerHandlerFactory.cs
  Scenarios/
    Ping/                                  scenario implementations
Tests/Pontifex.EndToEndScenarios.Tests/    this test project
  Pontifex.EndToEndScenarios.Tests.csproj
  TestSupport/
    ManualTimeProvider.cs                  shared manual clock
    TestClock.cs                           shared timer-aware clock
    RecordingLoggerAssertions.cs           NUnit assertions over RecordingLogger
  ScenarioEngine/                          this suite
    README.md
    Coverage.md
    required-tests.txt
    Harness/
      FakeScenario.cs
      FakeTransportSource.cs
      FakeTransportFactory.cs
    Tests/
      ScenarioRunnerTests.cs
      RecordingLoggerTests.cs
      TransportSourceTests.cs
      RawReliableTrackingServerHandlerFactoryTests.cs
```

There are no groups in this suite.

## Namespaces

Suite test files and the engine code they cover share the root namespace
`Pontifex.EndToEndScenarios`. Harness types use
`Pontifex.EndToEndScenarios.Harness`, per the suite-root-namespace rule in the
Tests rules.

## Harness layout

`Harness/` contains hand-written fakes for scenarios, servers, sources,
materializations, transports, compilers, factories, and provider contexts. The
shared `TestSupport/ManualTimeProvider.cs` and `TestSupport/TestClock.cs` live at
the test-project root and are reused by every suite; sibling suites do not copy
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
- Harness category: `EndToEnd.ScenarioEngine.Harness` (declared for future harness
  self-tests, currently unused)

## Commands

```bash
dotnet test Tests/Pontifex.EndToEndScenarios.Tests/Pontifex.EndToEndScenarios.Tests.csproj \
  --filter "TestCategory=EndToEnd.ScenarioEngine"
dotnet test Tests/Pontifex.EndToEndScenarios.Tests/Pontifex.EndToEndScenarios.Tests.csproj \
  --list-tests
```

## Adding tests

Add suite test files under `ScenarioEngine/Tests/`. Keep every fixture
marked with `[Category("EndToEnd.ScenarioEngine")]`. Use the shared
`ManualTimeProvider` and `TestClock` from `TestSupport/` and the local harness; do
not use real sleeps, wall-clock assertions, or concrete transports. Update
`Coverage.md` and `required-tests.txt` in the same change.

## Out of scope

- Concrete transport formulas, Direct/Net bindings, and protocol wrappers.
- `Pontifex.Api`.
- Transport-specific Ping scenarios and codec proofs (owned by the
  `EndToEnd.PingScenario` suite).
- Performance benchmarking and throughput thresholds.

## Rules

See [Tests/RULES.md](../../RULES.md).
