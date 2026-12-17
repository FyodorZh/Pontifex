# Scenario Engine — Coverage

## Layer

- Layer: root
- Subject: `ScenarioRunner` and tightly coupled engine types, including
  `ScenarioServer`, `TransportSource`, and `ErrorRecordingConsumer`
- Directory: `Tests/Pontifex.EndToEndScenarios.Tests/ScenarioEngine/`
- Inheritance parent: not applicable (Test Suit)

## Contract references

- [ScenarioRunner.cs](../../../Pontifex.EndToEndScenarios/Engine/ScenarioRunner.cs)
- [ScenarioServer.cs](../../../Pontifex.EndToEndScenarios/Engine/ScenarioServer.cs)
- [IScenario.cs](../../../Pontifex.EndToEndScenarios/Engine/Abstractions/IScenario.cs)
- [ITransportSource.cs](../../../Pontifex.EndToEndScenarios/Engine/Abstractions/ITransportSource.cs)
- [ScenarioRunException.cs](../../../Pontifex.EndToEndScenarios/Engine/Abstractions/ScenarioRunException.cs)
- [TransportSource.cs](../../../Pontifex.EndToEndScenarios/Engine/TransportSource/TransportSource.cs)
- [ErrorRecordingConsumer.cs](../../../Pontifex.EndToEndScenarios/Engine/Utils/Logger/ErrorRecordingConsumer.cs)
- [IScenarioClock.cs](../../../Pontifex/Utils/ScenarioClock/IScenarioClock.cs)
- [Deadline.cs](../../../Pontifex/Utils/ScenarioClock/Deadline.cs)
- [ManualTimeProvider.cs](../../../Pontifex/Utils/ScenarioClock/ManualTimeProvider.cs)
- [TestClock.cs](../TestSupport/TestClock.cs)
- [ITransport.cs](../../../Pontifex/Abstractions/Transports/ITransport.cs)
- [ITransportFactory.cs](../../../Pontifex.Factory/ITransportFactory.cs)

## Covered tests

All tests are deterministic and use no real sleeps, sockets, or wall-clock
assertions. The engine itself has no timeouts or hang detection.

| Test | Contract | What it proves | Notes |
|---|---|---|---|
| `Concurrent_error_logging_keeps_one_first_error` | `ErrorRecordingConsumer` | Concurrent error publication records one first error without losing it. | — |
| `Error_message_is_recorded` | `ErrorRecordingConsumer` | An error is formatted and kept as the first error. | — |
| `Only_the_first_error_is_kept` | `ErrorRecordingConsumer` | Later errors do not replace the first error. | — |
| `Warnings_are_not_recorded` | `ErrorRecordingConsumer` | Warnings are below the interception threshold. | — |
| `Already_canceled_caller_token_skips_source_builds` | `ScenarioRunner` | A pre-canceled token rejects before any transport build. | — |
| `Barrier_proves_worker_overlap` | `ScenarioRunner` | Workers run concurrently. | — |
| `Caller_cancellation_after_release_cancels_workers` | `ScenarioRunner` | Caller cancellation cancels all workers and surfaces cancellation. | — |
| `Caller_cancellation_with_a_stronger_worker_failure_uses_scenario_exception` | `ScenarioRunner` | A non-cancellation worker fault is preserved over caller cancellation. | — |
| `Concurrency_below_one_is_rejected` | `ScenarioRunner` | Concurrency below one is rejected before any transport build. | Two parameterized cases. |
| `Each_worker_runs_once` | `ScenarioRunner` | Each worker id runs once under the shared server. | — |
| `First_worker_fault_in_id_order_is_primary` | `ScenarioRunner` | When several workers fault, the lowest worker id is primary. | — |
| `Gated_worker_failure_cancels_siblings` | `ScenarioRunner` | A worker fault cancels sibling workers immediately. | — |
| `Logger_error_fails_when_no_other_failure_exists` | `ErrorRecordingConsumer` / `ScenarioRunner` | A logged error fails an otherwise successful run with the first error text. | — |
| `Server_build_failure_prevents_initialization` | `ScenarioServer` / `ScenarioRunner` | A server build failure stops the run before server initialization. | — |
| `One_server_and_every_worker_share_the_same_source` | `ScenarioRunner` | One server is built and every worker receives the same source. | — |
| `Pre_release_cancellation_does_not_start_worker_bodies` | `ScenarioRunner` | Cancellation before worker launch prevents worker entry. | — |
| `Run_hands_the_injected_memory_and_logger_to_the_server_and_every_worker` | `ScenarioRunner` | The run memory and logger are shared by server startup and every worker. | — |
| `Server_disposal_failure_is_primary_when_no_worker_failed` | `ScenarioRunner` | A server cleanup failure is primary when workers succeeded. | — |
| `Startup_failure_prevents_worker_entry` | `ScenarioServer` / `ScenarioRunner` | A server initialization failure stops partial startup and prevents worker entry. | — |
| `Synchronously_blocked_first_worker_does_not_block_release` | `ScenarioRunner` | A blocked worker does not prevent sibling execution. | — |
| `Worker_fault_remains_primary_when_server_cleanup_fails` | `ScenarioRunner` | A worker failure stays primary and carries the cleanup failure as inner exception. | — |
| `Constructor_rejects_null_arguments` | `TransportSource` | Null factory or formula arguments are rejected. | — |
| `Every_build_call_compiles_a_fresh_transport` | `TransportSource` | Every build compiles a fresh transport from the factory. | — |
| `Expected_type_mismatch_throws_factory_exception_on_build` | `TransportSource` | Type mismatch is reported by the factory during build. | — |
| `Shared_logger_identity_reaches_both_compilers` | `TransportSource` | One logger instance reaches both role compilers. | — |
| `Shared_memory_reaches_both_compilers` | `TransportSource` | One memory rental reaches both role compilers. | — |
| `Source_uses_the_fixed_formulas_and_role_compilers` | `TransportSource` | The source supplies the fixed formulas with the correct role per build. | — |

## Planned

- No known missing tests in this layer. Transport-specific Ping scenarios and
  implementation-owned categories are owned by the `EndToEnd.PingScenario` suite.

## Deferred by design

- The runner has no timeouts, phase budgets, or hang watchdog; a broken
  transport can leave a run waiting indefinitely by design.
- Internal timer registration order is verified by code review, not by private
  state inspection.
- `ScenarioServer` waits for the transport stopped callback without a timeout.
