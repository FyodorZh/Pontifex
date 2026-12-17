# ManualTimeProvider Coverage

| Field | Value |
| --- | --- |
| Layer | Root |
| Subject | `Pontifex.Utils.ManualTimeProvider` |
| Directory | `Tests/Pontifex.Tests/ManualTimeProvider/` |
| Inheritance parent | none |
| Dependency | `ManualTimeProvider` is a public production type in the Pontifex assembly; it is composed with the production `ScenarioClock` adapter and does not depend on test code. |
| Contract | [ManualTimeProvider.cs](../../../Pontifex/Utils/ScenarioClock/ManualTimeProvider.cs), [IScenarioClock.cs](../../../Pontifex/Utils/ScenarioClock/IScenarioClock.cs), `System.TimeProvider` / `System.Threading.ITimer` |

## Covered

| Test | Contract clause or behaviour | What the test proves | Non-extractable notes |
| --- | --- | --- | --- |
| `GetTimestamp_StartsAtZero` | Initial timestamp | A fresh clock reads timestamp zero | The clock starts at a fixed virtual origin, never the wall clock. |
| `TimestampFrequency_IsTicksPerSecond` | Unit contract | The frequency is exactly `TimeSpan.TicksPerSecond` | A tick delta equals a timestamp delta; no conversion rounding exists in this clock. |
| `GetUtcNow_StartsAtUnixEpochByDefault` | Default UTC origin | The default UTC value is the Unix epoch | Paired with the zero timestamp, so `GetUtcNow == start + GetTimestamp()`. |
| `GetUtcNow_StartsAtTheInjectedStart` | Configurable UTC origin | The constructor start value becomes the initial UTC value | Lets tests anchor log timestamps deterministically. |
| `Advance_MovesTheTimestampAndUtcNow` | Advance | Time moves forward by the requested delta and the timestamp and UTC value stay in sync | — |
| `Advance_WithNoDueTimers_MovesTheTimestampToTheTarget` | Advance, no due timers | The clock still reaches the requested target when nothing fires | Important for deadline checks that only read the clock. |
| `Advance_WithNegativeDelta_Throws` | Advance guard | Time never moves backwards | — |
| `CreateTimer_WithNullCallback_Throws` | Argument guard | A null callback is rejected | — |
| `CreateTimer_WithNegativeDueTime_Throws` | Timer contract | A negative due time other than `Timeout.InfiniteTimeSpan` is rejected | Matches `TimeProvider.CreateTimer`; the clock never silently clamps. |
| `CreateTimer_WithNegativePeriod_Throws` | Timer contract | A negative period other than `Timeout.InfiniteTimeSpan` is rejected | Catches the value that would otherwise spin the advance loop. |
| `CreateTimer_WithDueTimeAtMaxMilliseconds_IsAccepted` | Timer contract boundary | A due time at `UInt32.MaxValue - 1` milliseconds is accepted and scheduled | Pins the inclusive upper bound of the `TimeProvider.CreateTimer` range guard. |
| `CreateTimer_WithDueTimeAboveMaxMilliseconds_Throws` | Timer contract | Due times above `UInt32.MaxValue - 1` milliseconds are rejected | Matches the BCL range guard. |
| `CreateTimer_WithPeriodAboveMaxMilliseconds_Throws` | Timer contract | Periods above `UInt32.MaxValue - 1` milliseconds are rejected | Matches the BCL range guard. |
| `CreateTimer_WithInfiniteDueTime_NeverFiresAndIsNotPending` | Infinite due time | An infinite timer never becomes due, even after a large advance, and is not tracked as pending | Pending tracking covers scheduled timers only, so a quiescence assertion is not fooled by a disabled timer. |
| `CreateTimer_WithZeroDueTime_FiresOnTheNextAdvance` | Zero due time | A zero due time fires during the next advance, not at creation | Timer creation never invokes the callback synchronously. |
| `Advance_FiresDueTimersInDueTimeOrder` | Ordering | Due timers fire in due-time order regardless of registration order | Ordering is by due time first. |
| `Advance_FiresSameDueTimersInRegistrationOrder` | Tie-break ordering | Timers with the same due time fire in registration order | Sequence number is the stable tie-break. |
| `Advance_DoesNotFireAFutureTimer` | Boundary | A timer whose due time is beyond the target stays pending | — |
| `Advance_MovesTheClockToEachTimerDueTime` | Virtual now during callbacks | A callback observes the timer's due time as `GetTimestamp()`, and the clock later reaches the requested target | The clock steps through due times rather than jumping to the target. |
| `Advance_FiresATimerScheduledByACallbackInTheSameAdvance` | Reentrant scheduling | A timer scheduled by a callback with a due time inside the advanced range fires in the same advance | Chained scheduling is deterministic. |
| `Advance_WhenACallbackThrows_PropagatesAndConsumesTheTimer` | Callback failure | The exception reaches the caller, the firing timer is consumed, and time stands at its due time | The clock remains usable after a callback failure. |
| `Advance_FromWithinACallback_RunsTheNestedAdvance` | Nested advance | A callback may call `Advance`; the nested advance moves the clock and the outer advance does not rewind it | `Advance` is reentrant by design; callbacks must not block on another thread advancing. |
| `Advance_FromTwoThreads_AppliesBothDeltas` | Concurrent advance | Two simultaneous advances are serialized and both deltas are applied | Deterministic: the final timestamp is the sum regardless of interleaving; the advance gate also prevents two threads firing the same timer. |
| `Timer_WithZeroPeriod_FiresOnlyOnce` | Zero period | A zero period is one-shot: the timer fires once and is no longer pending | Matches the BCL contract that period `0` or infinite disables periodic signalling; guards against a spin loop. |
| `Timer_WithPeriodicPeriod_FiresOnEachElapsedPeriod` | Periodic timer | The timer stays pending and fires once per elapsed period | — |
| `Timer_WithPeriodicPeriod_FiresOncePerPeriodWithinALargeAdvance` | Periodic timer, large step | One advance spanning several periods fires once per elapsed period | The manual clock does not coalesce missed periods. |
| `Change_ReArmsADisabledTimer` | Change | An infinite timer becomes scheduled and fires at the new due time | — |
| `Change_DisablesAPeriodicTimer` | Change | Setting an infinite due time removes the timer from pending and stops periodic firing | — |
| `Change_WithNegativeDueTime_Throws` | Change validation | `Change` applies the same due-time range guard as `CreateTimer` | — |
| `Change_WithNegativePeriod_Throws` | Change validation | `Change` applies the same period range guard as `CreateTimer` | — |
| `Change_FromWithinTheCallback_ReplacesThePeriodicSchedule` | Change from callback | A callback that calls `Change` replaces the automatic periodic reschedule instead of being overwritten by it | Pins the interaction between callback reentrancy and periodic rescheduling. |
| `Change_FromWithinTheCallback_ToInfiniteDueTime_DisablesThePeriodicTimer` | Change from callback | A callback that disables its own periodic timer with an infinite due time leaves it stopped even when a non-zero period was supplied | Guards against the post-callback periodic reschedule overriding an explicit disable. |
| `Dispose_AfterChange_ReturnsFalse` | Change on disposed timer | Changing a disposed timer returns `false` | Matches `ITimer.Change`. |
| `Dispose_RemovesTheTimerWithoutFiringIt` | Dispose | A disposed timer is removed from pending and never fires | — |
| `Dispose_IsIdempotent` | Dispose | Disposing twice is safe | Transports dispose timers more than once on racing closes. |
| `DisposeAsync_RemovesTheTimerWithoutFiringIt` | Async dispose | `DisposeAsync` has the same effect as `Dispose` | `IAsyncDisposable` path of `ITimer`. |
| `Dispose_FromWithinTheCallback_StopsAPeriodicTimer` | Dispose from callback | A periodic timer disposed by its own callback is not rescheduled | — |
| `PendingTimerCount_CountsScheduledTimersOnly` | Pending tracking | Infinite timers are not counted; a one-shot timer leaves the count when it fires and a periodic timer stays counted | Supports leak/quiescence assertions in harnesses. |

## Planned

| Missing test | Owner layer |
| --- | --- |
| Advancing with a delta that overflows the timestamp range throws `OverflowException` | Root — boundary test; the checked arithmetic is in place. |

## Deferred By Design

| Requirement | Reason |
| --- | --- |
| Real-time accuracy, drift, and periodic fairness | The clock is virtual; only ordering and boundary behaviour are contractual. |
| Configurable `TimestampFrequency` | Deliberately fixed at `TimeSpan.TicksPerSecond`; a different frequency belongs to a custom `TimeProvider`, and converting inside the manual clock would duplicate `ScenarioClock`'s rounding logic. |
| Relationship to `Microsoft.Extensions.TimeProvider.Testing.FakeTimeProvider` | Out of scope: this type is a production seam of `Pontifex`, not a replacement for the Microsoft testing package. |
