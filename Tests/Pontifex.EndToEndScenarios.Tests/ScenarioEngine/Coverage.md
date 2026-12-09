# Scenario Engine — Coverage

## Layer

- Layer: root
- Subject: `ScenarioRunner` and tightly coupled engine types, including the raw reliable
  tracking server handler factory
- Directory: `Tests/Pontifex.EndToEndScenarios.Tests/ScenarioEngine/`
- Inheritance parent: not applicable (Test Suit)

## Contract references

- [ScenarioRunner.cs](../../../Pontifex.EndToEndScenarios/Engine/ScenarioRunner.cs)
- [IScenario.cs](../../../Pontifex.EndToEndScenarios/Engine/Abstractions/IScenario.cs)
- [IScenarioServer.cs](../../../Pontifex.EndToEndScenarios/Engine/Abstractions/IScenarioServer.cs)
- [ITransportSource.cs](../../../Pontifex.EndToEndScenarios/Engine/Abstractions/ITransportSource.cs)
- [ITransportMaterialization.cs](../../../Pontifex.EndToEndScenarios/Engine/Abstractions/ITransportMaterialization.cs)
- [ScenarioWorkerContext.cs](../../../Pontifex.EndToEndScenarios/Engine/Abstractions/ScenarioWorkerContext.cs)
- [ScenarioRunException.cs](../../../Pontifex.EndToEndScenarios/Engine/Abstractions/ScenarioRunException.cs)
- [TransportFormulaContracts.cs](../../../Pontifex.EndToEndScenarios/Engine/Abstractions/TransportFormulaContracts.cs)
- [RecordedLogMessage.cs](../../../Pontifex.EndToEndScenarios/Engine/Abstractions/RecordedLogMessage.cs)
- [TransportSource.cs](../../../Pontifex.EndToEndScenarios/Engine/TransportSource/TransportSource.cs)
- [StaticTransportSource.cs](../../../Pontifex.EndToEndScenarios/Engine/TransportSource/StaticTransportSource.cs)
- [DynamicTransportSource.cs](../../../Pontifex.EndToEndScenarios/Engine/TransportSource/DynamicTransportSource.cs)
- [TransportMaterialization.cs](../../../Pontifex.EndToEndScenarios/Engine/TransportMaterialization.cs)
- [TimeProvider_Ext.cs](../../../Pontifex.EndToEndScenarios/Engine/Utils/TimeProvider_Ext.cs)
- [RecordingLogger.cs](../../../Pontifex.EndToEndScenarios/Engine/Utils/RecordingLogger.cs)
- [RawReliableTrackingServerHandlerFactory.cs](../../../Pontifex.EndToEndScenarios/Engine/Utils/RawReliableTrackingServerHandlerFactory.cs)
- [ManualTimeProvider.cs](../TestSupport/ManualTimeProvider.cs)
- [TestClock.cs](../TestSupport/TestClock.cs)
- [ITransport.cs](../../../Pontifex/Abstractions/Transports/ITransport.cs)
- [ITransportFactory.cs](../../../Pontifex.Factory/ITransportFactory.cs)

## Covered tests

All tests run on `ManualTimeProvider`; real time, sleeps, sockets, and wall-clock
duration assertions are absent. Timeout notes below only repeat this where the
test depends on deadline conversion.

| Test | Contract | What it proves | Notes |
|---|---|---|---|
| `Add_errors_to_converts_each_record_into_a_contextual_exception` | RecordingLogger | Proves add errors to converts each record into a contextual exception. | — |
| `Add_errors_to_rejects_a_null_destination` | RecordingLogger | Proves add errors to rejects a null destination. | — |
| `Already_canceled_caller_token_skips_materialization` | ScenarioRunner | Proves already canceled caller token skips materialization. | — |
| `Assert_no_errors_throws_when_an_error_was_recorded` | RecordingLogger | Proves assert no errors throws when an error was recorded. | — |
| `Barrier_proves_worker_overlap` | ScenarioRunner | Proves barrier proves worker overlap. | — |
| `Builds_after_disposal_throw_object_disposed` | TransportSource | Proves builds after disposal throw object disposed. | — |
| `Callbacks_are_forwarded_to_the_inner_handler` | `RawReliableTrackingServerHandlerFactory` | Every inner handler callback is forwarded unchanged. | — |
| `Caller_cancellation_after_release_cancels_workers` | ScenarioRunner | Proves caller cancellation after release cancels workers. | — |
| `Caller_cancellation_with_a_stronger_worker_failure_uses_scenario_exception` | ScenarioRunner | Proves caller cancellation with a stronger worker failure uses scenario exception. | — |
| `Concurrency_below_one_is_rejected` | ScenarioRunner | Proves concurrency below one is rejected before materialization. | Two parameterized cases; settings-free API. |
| `Concurrent_logging_and_snapshot_enumeration_lose_no_records` | RecordingLogger | Proves concurrent logging and snapshot enumeration lose no records. | — |
| `Dynamic_constructor_rejects_null_arguments` | TransportSource | Proves dynamic constructor rejects null arguments. | — |
| `Dynamic_source_calls_the_provider_for_every_instance` | TransportSource | Proves dynamic source calls the provider for every instance. | — |
| `Each_worker_runs_once` | ScenarioRunner | Proves each worker runs its scenario body once. | — |
| `Error_messages_are_recorded` | RecordingLogger | Proves error messages are recorded. | — |
| `Every_build_call_compiles_a_fresh_transport` | TransportSource | Proves every build call compiles a fresh transport. | — |
| `Expected_type_mismatch_throws_factory_exception` | TransportSource | Proves expected type mismatch throws factory exception. | — |
| `Fatal_messages_are_recorded` | RecordingLogger | Proves fatal messages are recorded. | — |
| `First_worker_fault_in_id_order_is_primary` | ScenarioRunner | Proves first worker fault in id order is primary. | — |
| `Formula_resolution_failure_disposes_the_provider_context` | TransportSource | Proves formula resolution failure disposes the provider context. | — |
| `Formula_result_is_returned_on_success` | ScenarioRunner | Proves formula result is returned on success. | — |
| `Gated_worker_failure_cancels_siblings_before_clock_advance` | ScenarioRunner | Proves gated worker failure cancels siblings before clock advance. | — |
| `Hanging_materialization_creates_no_server_scenario` | TransportSource | Proves hanging materialization creates no server scenario. | Manual clock drives every deadline; no real sleeps. |
| `Hanging_server_disposal_is_bounded_by_the_cleanup_deadline` | ScenarioRunner | Proves hanging server disposal is bounded by the cleanup deadline. | Manual clock drives every deadline; no real sleeps. |
| `Hanging_materialization_disposal_is_bounded_by_the_cleanup_deadline` | ScenarioRunner | Proves hanging materialization disposal is bounded by the cleanup deadline. | Manual clock drives every deadline; no real sleeps. |
| `Logger_error_is_primary_when_no_other_failure_exists` | ScenarioRunner | Proves logger error is primary when no other failure exists. | — |
| `Materialization_failure_prevents_server_creation` | ScenarioRunner | Proves materialization failure prevents server creation. | — |
| `One_server_and_every_worker_share_the_same_instance` | ScenarioRunner | Proves one server and every worker share the same shared server and instance. | — |
| `Pre_release_cancellation_does_not_start_worker_bodies` | ScenarioRunner | Proves pre release cancellation does not start worker bodies. | — |
| `Repeated_instance_disposal_disposes_the_context_once` | TransportSource | Proves repeated instance disposal disposes the context once. | — |
| `Repeated_on_stopped_counts_once` | Terminal tracking | Repeated `OnStopped` calls forward to the inner handler but count as one terminal stop. | — |
| `Server_cleanup_receives_a_ten_second_absolute_deadline` | ScenarioRunner | Proves server cleanup receives a ten second absolute deadline. | Manual clock drives every deadline; no real sleeps. |
| `Server_disposal_failure_is_primary_when_no_worker_failed` | ScenarioRunner | Proves server disposal failure is primary when no worker failed. | — |
| `Shared_logger_identity_is_visible_to_both_compilers_and_results` | TransportSource | Proves shared logger identity is visible to both compilers and results. | — |
| `Shared_memory_is_visible_to_the_instance_and_both_compilers` | TransportSource | Proves the supplied shared memory reaches the instance and both compilers. | — |
| `Materialization_disposal_failure_is_primary_when_no_other_failure_exists` | TransportSource | Proves materialization disposal failure is primary when no other failure exists. | — |
| `Materialization_disposal_never_stops_built_transports` | TransportSource | Proves materialization disposal never stops built transports. | — |
| `Startup_failure_prevents_worker_entry` | ScenarioRunner | Proves startup failure prevents worker entry. | — |
| `Startup_timeout_prevents_worker_entry` | ScenarioRunner | Proves a startup timeout prevents worker entry. | Manual clock drives every deadline; no real sleeps. |
| `Static_constructor_rejects_null_arguments` | TransportSource | Proves static constructor rejects null arguments. | — |
| `Static_source_uses_the_fixed_formulas_and_role_compilers` | TransportSource | Proves static source uses the fixed formulas and role compilers. | — |
| `Successful_instance_disposal_disposes_the_provider_context_once` | TransportSource | Proves successful instance disposal disposes the provider context once. | — |
| `Synchronously_blocked_first_worker_does_not_block_release` | ScenarioRunner | Proves synchronously blocked first worker does not block release. | — |
| `Throwing_inner_on_stopped_still_records_terminal_completion` | Terminal tracking | A throwing inner `OnStopped` still records terminal completion exactly once. | The exception reaches the caller. |
| `Two_sessions_get_distinct_wrappers_with_independent_stop_tracking` | Terminal tracking | Two handlers receive distinct wrappers and the wait completes only after both stop. | — |
| `Wait_times_out_at_the_injected_deadline` | Terminal tracking timeout | The stop wait times out at the injected absolute deadline. | Manual clock drives the timeout. |
| `Warnings_are_not_reported_as_errors` | RecordingLogger | Proves warnings are not reported as errors. | — |
| `Worker_fault_remains_primary_when_server_cleanup_fails` | ScenarioRunner | Proves a worker fault remains primary and the cleanup failure is carried as the inner exception. | — |

## Planned

- No known missing tests in this layer. Transport-specific Ping scenarios and
  implementation-owned categories are owned by the
  `EndToEnd.PingScenario` suite; the raw reliable tracking server handler factory
  is covered here.

## Deferred by design

- Scenario-level progress checks do not exist; the runner supplies one
  cancellation token, and scenarios use a fixed cleanup timeout to stop
  best-effort.
- Internal timer registration order and the absence of awaits between the release
  timestamp read and `TrySetResult` are verified by code review, not by private
  state inspection.
- `IScenarioServer.DrainActiveCallbacksAsync` terminal-handler-tracking behavior
  is a scenario contract. The engine self-tests use fakes; the scenario suite
  records its own deferred-by-design note.
