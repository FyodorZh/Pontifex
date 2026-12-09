# PingScenario — Test Suit

## Rationale

The two reliable transport contracts need the same vertical slice proof: one shared echo
server, one client per worker, an exact-size validated Ping/Pong exchange,
inter-operation delay handling, a single non-graceful cancellation path, terminal
callback draining, and exact buffer ownership. Keeping the scenarios and their tests in
one suite makes the shared expectations visible, so a transport can only differ
where its contract differs.

## Suite type

Test Suit.

## Root subject

The tightly coupled Ping group, all in one namespace
`Pontifex.EndToEndScenarios.Scenarios.Ping`: the scenario types
`PingRawReliableScenario` and `PingRRReliableScenario`, and `PingPayload`.

## Contract references

- `Pontifex.EndToEndScenarios/Scenarios/Ping/RawReliable/PingRawReliableScenario.cs`
- `Pontifex.EndToEndScenarios/Scenarios/Ping/RRReliable/PingRRReliableScenario.cs`
- `Pontifex.EndToEndScenarios/Scenarios/Ping/PingPayload.cs`
- `Pontifex.EndToEndScenarios/Scenarios/Ping/PingScenarioSupport.cs`
- `Pontifex.EndToEndScenarios/Engine/Abstractions/IScenario.cs`
- `Pontifex.EndToEndScenarios/Engine/Abstractions/ScenarioWorkerContext.cs`
- `Pontifex.EndToEndScenarios/Engine/ScenarioRunner.cs`
- `Pontifex.EndToEndScenarios/Engine/Utils/TimeProvider_Ext.cs`
- `Tests/Pontifex.EndToEndScenarios.Tests/TestSupport/TestClock.cs`
- `Pontifex/Abstractions/Transports/Raw/Reliable/IRawReliableTransport.cs`
- `Pontifex/Abstractions/Transports/RR/Reliable/Client/IRRReliableClientTransport.cs`
- `Pontifex/Utils/UnionData/UnionDataList/UnionDataList.cs`

## Layers

| Layer | Subject | Directory | Inheritance parent | Coverage |
|---|---|---|---|---|
| root | Ping group for the two reliable transport contracts | `Tests/Pontifex.EndToEndScenarios.Tests/Scenarios/` | n/a | `Tests/Pontifex.EndToEndScenarios.Tests/Scenarios/Coverage.md` |

Layer naming convention: one root layer only, named after its directory.

## Directory layout

```text
Pontifex.EndToEndScenarios/                production library under test
  Pontifex.EndToEndScenarios.csproj
  Engine/                                  engine code
    ScenarioRunner.cs
    TransportMaterialization.cs
    TransportSource/
      TransportSource.cs
      StaticTransportSource.cs
      DynamicTransportSource.cs
    Abstractions/                          public contracts and DTOs
      IScenario.cs
      IScenarioServer.cs
      ITransportSource.cs
      ITransportMaterialization.cs
      ScenarioWorkerContext.cs
      ScenarioRunException.cs
      TransportFormulaContracts.cs
      RecordedLogMessage.cs
    Utils/                                 supporting helpers
      ScenarioCleanup.cs
      ServerHandlerTracker.cs
      TimeProvider_Ext.cs
      RecordingLogger.cs
      RawReliableTrackingServerHandlerFactory.cs
  Scenarios/                               scenario implementations
    Ping/
      PingPayload.cs
      PingScenarioSupport.cs
      PingClientExchangeState.cs
      PingEchoResponder.cs
      PingRawScenarioServer.cs
      CallbackTracker.cs
      RawReliable/
        PingRawReliableScenario.cs
      RRReliable/
        PingRRReliableScenario.cs
Tests/Pontifex.EndToEndScenarios.Tests/    this test project
  Pontifex.EndToEndScenarios.Tests.csproj
  TestSupport/
    ManualTimeProvider.cs                  shared manual clock
    TestClock.cs                           shared timer-aware clock
    RecordingLoggerAssertions.cs           NUnit assertions over RecordingLogger
  Scenarios/                               this suite
    README.md
    Coverage.md
    required-tests.txt
    Harness/
      FakeRawReliableTransport.cs
      FakeRRReliableTransport.cs
      TrackingMemoryRental.cs
    Tests/
      PingRawReliableScenarioTests.cs
      PingRRReliableScenarioTests.cs
      PingPayloadTests.cs
```

There are no groups and no nested `Tests/` subfolders.

## Naming convention

Every scenario follows one shape so a new transport is a mechanical addition:

- scenario: `{ScenarioName}{TransportTypeName}Scenario`, for example
  `PingRawReliableScenario`.

All scenario types share the single namespace
`Pontifex.EndToEndScenarios.Scenarios.Ping`; the transport folder only organises files.

## Harness layout

`Harness/` contains the hand-written transport doubles used by the scenario
fixtures: one client, server, session, endpoint, and materialization per transport
contract, plus the tracking `IMemoryRental` used by the ownership tests. The
shared clocks (`ManualTimeProvider`, `TestClock`) live at the test-project root in
`TestSupport/` and are reused by every suite; sibling suites do not copy or
reference this suite's harness.

There are no harness self-tests, so the `EndToEnd.PingScenario.Harness` category
is declared but not used.

## Coverage

Coverage is recorded per layer in [Coverage.md](Coverage.md), grouped by fixture
because the two transports share test names. `required-tests.txt` therefore lists
`<Fixture>.<TestMethod>` entries, which makes every entry unique.

## Categories

- Suite root category: `EndToEnd.PingScenario`
- Additional filtering categories: `EndToEnd.PingScenario.RawReliable`,
  `EndToEnd.PingScenario.RRReliable`
- Harness category: `EndToEnd.PingScenario.Harness` (declared for future harness
  self-tests, currently unused)

## Commands

```bash
dotnet test Tests/Pontifex.EndToEndScenarios.Tests/Pontifex.EndToEndScenarios.Tests.csproj \
  --filter "TestCategory=EndToEnd.PingScenario"
dotnet test Tests/Pontifex.EndToEndScenarios.Tests/Pontifex.EndToEndScenarios.Tests.csproj \
  --filter "TestCategory=EndToEnd.PingScenario.RRReliable"
dotnet test Tests/Pontifex.EndToEndScenarios.Tests/Pontifex.EndToEndScenarios.Tests.csproj \
  --list-tests
```

## Adding tests

Add suite test files under `Scenarios/Tests/`. Keep every fixture marked
with `[Category("EndToEnd.PingScenario")]` and the transport category when the
fixture belongs to one transport. Use the shared `TestClock` and
`ManualTimeProvider` from `TestSupport/` and the local harness; do not use real
sleeps, wall-clock assertions, or concrete transports. New scenario logic belongs
under `Scenarios/Ping/`, not in this suite. Update `Coverage.md` and `required-tests.txt` in
the same change.

One fixture per transport contract keeps duplicate test names legal and keeps a
transport's delta obvious. A test that is identical for several transports stays
in each transport fixture so the per-transport contract statement remains
independent.

## Out of scope

- Concrete transport formulas, Direct/Net bindings, and protocol wrappers.
- `Pontifex.Api`.
- Runner-owned lifecycle, abandonment, and cleanup precedence proofs (owned by
  the `ScenarioEngine` suite).
- Raw tracking server handler factory tests (owned by the `ScenarioEngine` suite).
- Performance benchmarking and throughput thresholds.

## Rules

See [Tests/RULES.md](../../RULES.md).
