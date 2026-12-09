# PingScenario — Coverage

## Layer

- Layer: root
- Subject: the RawReliable and RRReliable `Ping<TransportType>Scenario` types
  together with `PingPayload`
- Directory: `Tests/Pontifex.EndToEndScenarios.Tests/Scenarios/`
- Inheritance parent: not applicable (Test Suit)

## Contract references

- [PingRawReliableScenario.cs](../../../Pontifex.EndToEndScenarios/Scenarios/Ping/RawReliable/PingRawReliableScenario.cs)
- [PingRRReliableScenario.cs](../../../Pontifex.EndToEndScenarios/Scenarios/Ping/RRReliable/PingRRReliableScenario.cs)
- [PingPayload.cs](../../../Pontifex.EndToEndScenarios/Scenarios/Ping/PingPayload.cs)
- [PingScenarioSupport.cs](../../../Pontifex.EndToEndScenarios/Scenarios/Ping/PingScenarioSupport.cs)
- [IScenario.cs](../../../Pontifex.EndToEndScenarios/Engine/Abstractions/IScenario.cs)
- [ScenarioWorkerContext.cs](../../../Pontifex.EndToEndScenarios/Engine/Abstractions/ScenarioWorkerContext.cs)
- [ScenarioRunner.cs](../../../Pontifex.EndToEndScenarios/Engine/ScenarioRunner.cs)
- [TimeProvider_Ext.cs](../../../Pontifex.EndToEndScenarios/Engine/Utils/TimeProvider_Ext.cs)
- [TestClock.cs](../TestSupport/TestClock.cs)
- [IRawReliableTransport.cs](../../../Pontifex/Abstractions/Transports/Raw/Reliable/IRawReliableTransport.cs)
- [IRRReliableClientTransport.cs](../../../Pontifex/Abstractions/Transports/RR/Reliable/Client/IRRReliableClientTransport.cs)
- [UnionDataList.cs](../../../Pontifex/Utils/UnionData/UnionDataList/UnionDataList.cs)

## Covered tests

All tests use the shared manual clock and hand-written transport doubles.
No real sleeps or wall-clock duration assertions are used.
Each scenario's `Delay` is an inter-operation delay; run length comes from the
scenario's own `Duration` option. All scenario types live in
`Pontifex.EndToEndScenarios.Scenarios.Ping`.

### PingRawReliableScenarioTests

| Test | Contract | What it proves | Notes |
|---|---|---|---|
| `Advancing_the_clock_by_the_delay_produces_a_second_validated_exchange` | `PingRawReliableScenario` positive lifecycle | Advancing by the configured delay produces a second send/echo/validated response before cancellation. | The test waits for the delay timer registration, so it does not race the manual clock. |
| `Client_init_failure_stops_the_partial_transport` | Client startup failure | A failed client `Init` stops the partial transport and preserves the original failure. | No callback wait is attempted. |
| `Client_start_failure_stops_the_partial_transport` | Client startup failure | A failed client `Start` stops the partial transport, never invokes the stop callback, and preserves the original failure. | — |
| `Corrupt_pong_fails` | `PingPayload.Validate` through `PingRawReliableScenario` | A Pong with the wrong sequence fails the worker. | — |
| `Corrupt_pong_owns_every_rented_message` | Buffer ownership | Every list rented for a corrupt exchange is released exactly once. | Uses a tracking `IMemoryRental`; byte arrays are allocated directly by the codec. |
| `Delayed_client_terminal_callbacks_are_awaited` | Terminal handler callback | The worker remains incomplete until the client handler `OnStopped` and transport stop callback arrive. | — |
| `First_exchange_precedes_the_inter_operation_delay` | Positive lifecycle ordering | The first exchange completes without advancing the clock, before any delay is applied. | — |
| `Cancellation_owns_every_rented_message` | Buffer ownership | A positively timed worker that stops after cancellation releases every rented list. | — |
| `Invalid_message_releases_the_payload_exactly_once` | Send ownership | `InvalidMessage` leaves ownership with the caller and the caller releases the payload. | — |
| `Negative_delay_is_rejected` | `PingRawReliableScenario` validation | A negative inter-operation delay is rejected. | — |
| `Null_duration_performs_exactly_one_validated_exchange` | Minimal lifecycle | A null duration performs exactly one client send, server echo, and validated response. | — |
| `Other_non_ok_send_results_release_the_payload_exactly_once` | Send ownership | Non-`Ok` results other than `InvalidMessage` transfer ownership to the transport and are released. | — |
| `Payload_below_ten_is_rejected` | `PingRawReliableScenario` validation | A payload below the codec minimum is rejected. | — |
| `Duration_is_preserved` | `PingRawReliableScenario` configuration | The configured run duration is exposed unchanged. | — |
| `Duration_outside_one_second_and_twenty_four_hours_is_rejected` | `PingRawReliableScenario` validation | Zero, sub-second, and longer-than-a-day durations are rejected. | Three parameterized cases. |
| `Server_disposal_times_out_at_the_injected_deadline` | `IScenarioServer.DisposeAsync` | Disposal past its absolute deadline fails boundedly instead of hanging. | — |
| `Server_disposal_waits_for_session_callbacks` | `IScenarioServer.DisposeAsync` | Disposal stops the server and remains incomplete until tracked session handlers stop. | — |
| `Server_echo_abandonment_releases_the_payload_without_throwing` | Server echo ownership | A disconnected client session makes the echo handler release the payload without throwing or logging at error severity. | Warning or below only. |
| `Server_init_failure_stops_the_partial_transport` | Server startup failure | A failed server `Init` stops the partial transport and preserves the original failure. | No callback wait is attempted. |
| `Server_start_failure_stops_the_partial_transport` | Server startup failure | A failed server `Start` stops the partial transport, never invokes the stop callback, and preserves the original failure. | — |
| `Successful_exchange_owns_every_rented_message` | Buffer ownership | Every list rented for a successful exchange is released exactly once. | — |
| `Throwing_client_send_releases_the_payload_exactly_once` | Send ownership | A throwing client send keeps ownership with the caller and the caller releases the payload. | — |
| `Throwing_server_echo_releases_the_payload_exactly_once` | Server echo ownership | A throwing echo send is abandoned normally and releases both the received and cloned payloads. | — |

### PingRRReliableScenarioTests

| Test | Contract | What it proves | Notes |
|---|---|---|---|
| `Null_duration_performs_exactly_one_validated_exchange` | Minimal lifecycle | A null duration performs exactly one request, one validated response, and one normal completion. | — |
| `Pre_return_response_is_delivered_before_the_request_returns` | Request binding | The response callback can arrive before `Request` returns because the handler and its completion source are created first. | — |
| `Duplicate_response_fails` | Exactly one response | A second response before the completion fails the request. | — |
| `Corrupt_pong_fails` | `PingPayload.Validate` through `PingRRReliableScenario` | A Pong with the wrong sequence fails the worker. | — |
| `Rejected_completion_always_fails` | Completion types | `Rejected` is never a successful exchange. | — |
| `Normal_completion_without_exactly_one_response_fails` | Completion types | `Normal` without exactly one validated response fails. | — |
| `Failed_completion_always_fails` | Completion types | `Failed` is never a successful exchange. | — |
| `First_exchange_precedes_the_inter_operation_delay` | Positive lifecycle ordering | The first exchange completes without advancing the clock, before any delay is applied. | — |
| `Advancing_the_clock_by_the_delay_produces_a_second_validated_exchange` | Positive lifecycle | Advancing by the configured delay produces a second request/response/completion before cancellation. | The test waits for the delay timer registration. |
| `Negative_delay_is_rejected` | `PingRRReliableScenario` validation | A negative inter-operation delay is rejected. | — |
| `Payload_below_ten_is_rejected` | `PingRRReliableScenario` validation | A payload below the codec minimum is rejected. | — |
| `Duration_is_preserved` | `PingRRReliableScenario` configuration | The configured run duration is exposed unchanged. | — |
| `Duration_outside_one_second_and_twenty_four_hours_is_rejected` | `PingRRReliableScenario` validation | Zero, sub-second, and longer-than-a-day durations are rejected. | Three parameterized cases. |
| `Zero_or_negative_max_requests_per_session_is_rejected` | `PingRRReliableScenario` validation | A zero or negative completed-request limit is rejected. | Two parameterized cases. |
| `Max_requests_per_session_recycles_before_the_third_request` | Session recycling | With `MaxRequestsPerSession = 2`, the worker stops and awaits the old client, builds and starts a fresh client, and sends the third request through it. | Deterministic boundary test. |
| `Client_stop_before_server_response_is_tolerated_as_abandonment` | Server response ownership | A client stop before the held request reaches the server makes the late response handle report `Error`; the echo handler releases the payload without throwing or logging at error severity. | Warning or below only. |
| `Delayed_client_terminal_callback_is_awaited` | Terminal transport callback | The worker remains incomplete until the client `onStopped` callback arrives. | — |
| `Delayed_finish_keeps_the_worker_incomplete_until_released` | Request terminal callback | The worker remains incomplete until the delayed `Finish` arrives. | — |
| `Server_init_failure_stops_the_partial_transport` | Server startup failure | A failed server `Init` stops the partial transport, skips callback waits, and preserves the original failure. | — |
| `Server_start_failure_stops_the_partial_transport` | Server startup failure | A failed server `Start` stops the partial transport, never invokes the stop callback, and preserves the original failure. | — |
| `Client_start_failure_stops_the_partial_transport` | Client startup failure | A failed client `Start` stops the partial transport, never invokes the stop callback, and preserves the original failure. | RR clients have no `Init`. |
| `Three_concurrent_live_drains_use_independent_snapshots` | `IScenarioServer.DrainActiveCallbacksAsync` | Three concurrent drains each snapshot the callbacks entered at invocation; an earlier drain completes without waiting for a later sibling callback. | — |
| `Disposal_overlapping_a_worker_drain_waits_only_for_its_final_snapshot` | `IScenarioServer.DisposeAsync` | Disposal stops admission, waits for its final entered-callback snapshot, and does not wait for a late callback. | — |
| `Server_disposal_waits_for_active_callbacks` | `IScenarioServer.DisposeAsync` | Disposal remains incomplete until the active server callback returns. | — |
| `Server_disposal_times_out_at_the_injected_deadline` | `IScenarioServer.DisposeAsync` | Disposal past its absolute deadline fails boundedly instead of hanging. | Manual clock. |
| `Successful_exchange_owns_every_rented_message` | Buffer ownership | Every list rented for a successful exchange is released exactly once. | Tracking `IMemoryRental`. |
| `Corrupt_pong_owns_every_rented_message` | Buffer ownership | Every list rented for a corrupt exchange is released exactly once. | Tracking `IMemoryRental`. |
| `Cancellation_owns_every_rented_message` | Buffer ownership | A positively timed worker that stops after cancellation releases every rented list. | Tracking `IMemoryRental`. |
| `Invalid_message_releases_the_payload_exactly_once` | Request ownership | `InvalidMessage` leaves ownership with the caller and the caller releases the payload. | — |
| `Other_non_ok_request_results_release_the_payload_exactly_once` | Request ownership | A non-`Ok` result other than `InvalidMessage` transfers ownership to the transport and is released. | — |
| `Throwing_request_send_releases_the_payload_exactly_once` | Request ownership | A throwing request keeps ownership with the caller and the caller releases the payload. | — |
| `Throwing_server_receive_releases_the_payload_exactly_once` | Server receive ownership | A malformed request that fails the echo clone is released exactly once and logs only a warning. | — |
| `Throwing_response_send_releases_the_payload_exactly_once` | Response ownership | A throwing response send leaves ownership with the caller; the echo path releases the clone. | — |
| `Throwing_finish_releases_the_payload_exactly_once` | Response ownership | A throwing `Finish` does not disturb the already released response payload. | — |

### PingPayloadTests

| Test | Contract | What it proves | Notes |
|---|---|---|---|
| `Create_produces_exactly_ten_serialized_bytes` | `Create`, `PayloadSize` | The minimum accepted payload serializes to exactly 10 bytes. | Fixed-point array length resolves to 7 bytes. |
| `Create_produces_exactly_one_mebibyte_serialized` | `Create`, `PayloadSize` | The Heavy payload serializes to exactly 1 MiB. | Size includes the list prefix, type byte, and varint. |
| `Known_answer_vector_places_the_sequence_in_little_endian_bytes` | `Create`, `Validate` | Sequence `0x01020304` occupies bytes `04 03 02 01` at array offset zero. | The test independently parses the list prefix, type, and varint. |
| `Validate_accepts_a_matching_sequence_and_pattern` | `Validate` | A matching size, sequence, and every pattern byte are accepted. | — |
| `Validate_rejects_a_corrupt_length` | `Validate` | A correct sequence on a different serialized length fails. | — |
| `Validate_rejects_a_corrupt_sequence` | `Validate` | A different sequence fails even when the size matches. | — |
| `Validate_rejects_a_corrupt_pattern_byte` | `Validate` | A single mutated pattern byte fails. | — |
| `Clone_for_echo_is_an_independent_exact_size_copy` | `CloneForEcho` | The clone keeps the exact size but owns independent bytes. | Mutating the clone does not change the source. |
| `Sizes_below_ten_are_rejected` | `Create` | Sizes without room for the sequence prefix are rejected. | Parameterized over 0, 1, 9, and -1. |
| `Non_convergent_sizes_are_rejected_without_acquiring_memory` | `Create` | 67 and 8196 byte sizes terminate with a rejection. | Cycle detection prevents an infinite fixed-point loop. |
| `Successful_creation_balances_acquisition_and_release` | `Create` | A successful create acquires once and the caller releases once. | Hand-written tracking pool. |
| `Exact_size_verification_failure_releases_the_acquired_message` | `Create` | A message that fails the exact-size check is released. | Tracking pool returns a pre-populated message. |
| `Clone_for_echo_rejects_a_source_without_exactly_one_array` | `CloneForEcho` | A source with the wrong element shape is rejected. | — |
## Payload ownership proof

Every fixture owns the same ownership contract with tracking `IMemoryRental`
doubles, and the table above records the per-fixture proofs:

- a non-throwing send, request, or response call transfers ownership except
  `InvalidMessage`;
- a throwing call leaves ownership with the caller;
- received payloads are released exactly once by the handler;
- the server echo handler releases the request even when the response path
  abandons it;
- a trigger released by the transport is released exactly once;
- accepted-but-not-entered server callbacks release their request without
  throwing and without logging at error or fatal severity.

## Transport-startup-failure proof

`Server_init_failure_stops_the_partial_transport`,
`Server_start_failure_stops_the_partial_transport`,
`Client_init_failure_stops_the_partial_transport` (where the contract has an
`Init` step), and `Client_start_failure_stops_the_partial_transport` prove that
`Init`/`Start` failures stop the partial transport, do not wait for callbacks
that the contract never promises, and preserve the original failure.

## Draining and abandonment proof

RawReliable proves the terminal-handler-tracking exception:
quiescence is established by the tracking factory, so
`DrainActiveCallbacksAsync` completes immediately and `DisposeAsync` waits for
every tracked handler.

RRReliable proves the snapshot drain contract: a live
`DrainActiveCallbacksAsync` snapshot contains only callbacks already entered at
invocation and admits future sibling callbacks. The scenario-owned server
`DisposeAsync` stops admission, stops the transport, and drains only its final
entered-callback snapshot with a timeout derived once from its absolute cleanup
deadline. Accepted-but-not-entered callbacks are self-contained, release their
payload, and are observed rather than awaited. Workers never initiate
shared-server draining; they await only their own client callbacks and the
client transport `onStopped` callback before the fixed cleanup timeout.

## Planned

- No known missing tests in this layer.

## Deferred by design

- `ScenarioRunException` is the single post-validation non-cancellation failure
  shape. Pre-run argument validation throws directly.
- Runner-owned abandonment, materialization disposal, sibling cancellation, and worker
  precedence proofs live in the `ScenarioEngine` Test Suit; this suite covers
  only scenario-observable behavior.
- Each scenario's `Delay` remains an inter-operation delay. Run length is the
  scenario's own `Duration` option; no scenario derives run length from the
  delay.
- `MaxRequestsPerSession = 60_000` is RRReliable scenario policy below the
  current shared-core/Direct 65,536-completed-ID per-session window. The public
  RR contract itself bounds only the pending window and permits id wrapping.
- A throwing client receive callback is not separately injectable because each
  scenario owns its request handler; the handler's validation failure path and
  payload release are covered by `Corrupt_pong_fails` and
  `Corrupt_pong_owns_every_rented_message`.
- Internal timer registration order inside a scenario is verified by code
  review; the tests observe only the public lifecycle and the
  timer-registration helper.
- The `PingPayload` pattern formula (`sequence + index * 31`) is a test-defined
  layout, not a transport contract. A future codec change must update this suite
  and the known answer vector together.
- No transport-level exact-size admission limit is asserted by the codec
  fixture; endpoint-limit compliance belongs to each transport scenario fixture.
