# ManualTimeProvider Test Suite

## Rationale

`Pontifex.Utils.ManualTimeProvider` is a production `TimeProvider` used as the deterministic
clock seam in tests, harnesses, and simulations. Unlike a thin test fake, it must honour the
`System.TimeProvider` timer contract exactly: argument validation, one-shot versus periodic
semantics, `Change`, disposal, ordering, and reentrancy. A regression here silently changes
every deadline and bounded wait built on `ScenarioClock` and the EndToEnd scenarios, so the
contract is pinned in one dedicated suite.

## Suite type

**Test Suit.** The subject is the single non-abstract type `Pontifex.Utils.ManualTimeProvider`.

## Root subject

- `Pontifex.Utils.ManualTimeProvider` and its `TimeProvider` contract.

## Contract references

- [ManualTimeProvider.cs](../../../Pontifex/Utils/ScenarioClock/ManualTimeProvider.cs)
- [IScenarioClock.cs](../../../Pontifex/Utils/ScenarioClock/IScenarioClock.cs) (the consumer seam)
- [ScenarioClock.cs](../../../Pontifex/Utils/ScenarioClock/ScenarioClock.cs) (composition target)
- `System.TimeProvider` / `System.Threading.ITimer` from `Microsoft.Bcl.TimeProvider`.

## Layer

| Layer | Subject | Directory | Coverage |
| --- | --- | --- | --- |
| Root | `Pontifex.Utils.ManualTimeProvider` | `Tests/Pontifex.Tests/ManualTimeProvider/` | [`Coverage.md`](Coverage.md) |

## Naming convention

- Test file = `<Subject>Tests.cs`; fixture = `public sealed class <Subject>Tests`.
- Test methods = `Scenario_ExpectedResult`, for example `Timer_WithZeroPeriod_FiresOnlyOnce`.
- Namespace = `Pontifex.Tests.Clocks`. This is a documented exception to the
  suite-root-namespace SHOULD in `Tests/RULES.md`: a namespace named
  `Pontifex.Tests.ManualTimeProvider` would collide with the subject type name in
  simple-name lookup.
- Every fixture carries `[TestFixture]` and `[Category("ManualTimeProvider")]`.

## Directory layout

```text
ManualTimeProvider/
  README.md
  Coverage.md
  Tests/
    ManualTimeProviderTests.cs
```

There are no groups under `Tests/` and no `Harness/` directory: the manual clock is
production code and the tests need no doubles.

## Coverage

Coverage is recorded per layer in [`Coverage.md`](Coverage.md). It lists the covered tests,
planned gaps, and gaps deferred by design.

## Categories and commands

- Suite root category: `ManualTimeProvider`.
- No additional filtering categories; every test is deterministic and synchronous.

```bash
dotnet test Tests/Pontifex.Tests/Pontifex.Tests.csproj --filter "TestCategory=ManualTimeProvider"
```

## Adding a layer

This suite has exactly one root layer; adding a layer is not applicable. A different subject
needs a separate suite.

## Adding tests

Add or extend a test in `Tests/ManualTimeProviderTests.cs`. Keep the default run
deterministic: no real timers, sleeps, or wall-clock waits. Record the test in
[`Coverage.md`](Coverage.md) in the same change.

## Out of scope

- Deadline arithmetic and bounded waits: those belong to `ScenarioClock` and are covered by
  `Tests/Pontifex.Tests/ScenarioClockTests.cs`.
- `ManualTimerFactory`: covered by its own `TimerFactory` suite.
- Real-time accuracy, drift, concurrency stress, and scheduling fairness.

## Rules

This suite follows [Tests/RULES.md](../../RULES.md).
