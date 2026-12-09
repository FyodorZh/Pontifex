# Pontifex EndToEndScenarios Tests

Test project for the `Pontifex.EndToEndScenarios` production library. Every test
suite for the engine and for the Ping scenarios lives here.

This project references only the production library; it declares case matrices,
NUnit categories, harness doubles, and manual clocks. Transport implementation
projects such as `Pontifex.Transport.Direct.Tests` own formula registration and
consume this project for the shared test support.

## Layout

```text
Tests/Pontifex.EndToEndScenarios.Tests/
  Pontifex.EndToEndScenarios.Tests.csproj
  TestSupport/                          shared test doubles
    ManualTimeProvider.cs               manual clock
    TestClock.cs                        timer-registration-aware manual clock
    RecordingLoggerAssertions.cs        NUnit assertions over RecordingLogger
  ScenarioEngine/                       engine self-tests (Test Suit)
  Scenarios/                            Ping scenarios and codec (Test Suit)
```

Each Test Suit is a top-level directory of this project and owns its `README.md`,
`Coverage.md`, `required-tests.txt`, optional `Harness/`, and `Tests/`. The suite
Rules are in [`Tests/RULES.md`](../RULES.md).

## Suites

| Suite | Root category | Directory | Subject |
|---|---|---|---|
| Scenario Engine | `EndToEnd.ScenarioEngine` | `ScenarioEngine/` | Runner, contracts, sources, support helpers, tracking factories |
| PingScenario | `EndToEnd.PingScenario` | `Scenarios/` | Two reliable transport `PingScenario` types and `PingPayload` |

The production code under test lives in `Pontifex.EndToEndScenarios/Engine/` and
`Pontifex.EndToEndScenarios/Scenarios/Ping/`; no suite contains the code it
proves.

## Shared test support

`TestSupport/` holds the project-wide doubles:

- `ManualTimeProvider` — deterministic clock with synchronous one-shot timers.
- `TestClock` — the same clock plus a `WaitForTimerAsync` seam so a test can
  advance time only after the subject has registered its delay timer.
- `RecordingLoggerAssertions.AssertNoErrors` — the NUnit assertion that the
  production `RecordingLogger` deliberately does not carry.

Sibling suites share these types; they never share a suite's `Harness/`.

## Categories

- `EndToEnd.ScenarioEngine` — engine suite.
- `EndToEnd.PingScenario` — Ping suite root.
- `EndToEnd.PingScenario.RawReliable`, `.RRReliable` — per-transport filters
  inside the Ping suite.
- `EndToEnd.ScenarioEngine.Harness` and `EndToEnd.PingScenario.Harness` —
  declared for future harness self-tests; currently unused.

## Commands

```bash
dotnet build Tests/Pontifex.EndToEndScenarios.Tests/Pontifex.EndToEndScenarios.Tests.csproj
dotnet test Tests/Pontifex.EndToEndScenarios.Tests/Pontifex.EndToEndScenarios.Tests.csproj --no-build
dotnet test Tests/Pontifex.EndToEndScenarios.Tests/Pontifex.EndToEndScenarios.Tests.csproj --no-build --list-tests
```

Per-suite filters:

```bash
dotnet test Tests/Pontifex.EndToEndScenarios.Tests/Pontifex.EndToEndScenarios.Tests.csproj \
  --filter "TestCategory=EndToEnd.ScenarioEngine"
dotnet test Tests/Pontifex.EndToEndScenarios.Tests/Pontifex.EndToEndScenarios.Tests.csproj \
  --filter "TestCategory=EndToEnd.PingScenario"
```

## Adding a suite or a test

A new suite is a new top-level directory with `README.md`, `Coverage.md`,
`required-tests.txt`, and `Tests/`, following `Tests/RULES.md`. Add its root
category to the list above and to the suite README.

Tests go under the owning suite's `Tests/` directory. Use `ManualTimeProvider` or
`TestClock` and the suite's own harness; do not use real sleeps, wall-clock
assertions, or concrete transports. Update `Coverage.md` and
`required-tests.txt` in the same change.

## Out of scope

- Concrete transport formulas, bindings, and formula schemes.
- Protocol and wrapper projects.
- `Pontifex.Api`.
- Production behaviour changes; they belong to
  `Pontifex.EndToEndScenarios`.
