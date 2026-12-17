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
- [ScenarioRunner.cs](../../../Pontifex.EndToEndScenarios/Engine/ScenarioRunner.cs)
- [ScenarioServer.cs](../../../Pontifex.EndToEndScenarios/Engine/ScenarioServer.cs)
- [IScenarioClock.cs](../../../Pontifex/Utils/ScenarioClock/IScenarioClock.cs)
- [Deadline.cs](../../../Pontifex/Utils/ScenarioClock/Deadline.cs)
- [ManualTimeProvider.cs](../../../Pontifex/Utils/ScenarioClock/ManualTimeProvider.cs)
- [TestClock.cs](../TestSupport/TestClock.cs)
- [IRawReliableTransport.cs](../../../Pontifex/Abstractions/Transports/Raw/Reliable/IRawReliableTransport.cs)
- [IRRReliableClientTransport.cs](../../../Pontifex/Abstractions/Transports/RR/Reliable/Client/IRRReliableClientTransport.cs)
- [UnionDataList.cs](../../../Pontifex/Utils/UnionData/UnionDataList/UnionDataList.cs)

## Covered tests

All tests use the shared manual clock and hand-written transport doubles.
No real sleeps or wall-clock duration assertions are used. Run length comes from
the scenario's own `Duration` option. All scenario types live in
`Pontifex.EndToEndScenarios.Scenarios.Ping`.

### PingRawReliableScenarioTests

| Test | Contract | What it proves | Notes |
|---|---|---|---|

| `Cancellation_owns_every_rented_message` | Buffer ownership | A positively timed worker that stops after cancellation releases every rented list. | — |
| `Cleanup_wait_times_out_when_terminal_callbacks_are_missing` | Bounded cleanup wait | A transport that never invokes terminal callbacks fails the worker after the timeout instead of hanging. | Advances the manual clock; timer count is asserted zero after release. |
| `Client_init_failure_stops_the_partial_transport` | Client startup failure | A failed client `Init` stops the partial transport and preserves the original failure. | — |
| `Client_start_failure_stops_the_partial_transport` | Client startup failure | A failed client `Start` stops the partial transport, never invokes the stop callback, and preserves the original failure. | — |
| `Connection_timeout_fails_when_the_client_never_connects` | Bounded connection wait | A client that never reports `OnConnected` fails after the configured timeout. | Advances the manual clock; no wall-clock wait. |
| `Corrupt_pong_fails` | `PingPayload.Validate` through `PingRawReliableScenario` | A Pong with the wrong sequence fails the worker. | — |
| `Corrupt_pong_owns_every_rented_message` | Buffer ownership | Every list rented for a corrupt exchange is released exactly once. | Uses a tracking `IMemoryRental`; byte arrays come from the shared recyclable pool and are not counted by the rental. |
| `Corrupt_request_disconnects_server_and_fails` | Server-side request validation | A corrupted client Ping disconnects the server endpoint and fails the worker by timeout when the disconnect is not propagated. | Advances the manual clock; no wall-clock wait. |
| `Default_configuration_uses_two_in_flight_pings_and_ten_second_timeout` | `PingRawReliableScenario` defaults | The default window allows two in-flight Pings and the default timeout is ten seconds. | — |
| `Default_window_detects_reordered_pongs` | Ordering and default in-flight window | Two default-window Pings whose Pongs are delivered in reverse order fail the worker. | Uses held Pongs from the server double. |
| `Delayed_client_terminal_callbacks_are_awaited` | Terminal handler callback | The worker remains incomplete until the client handler `OnStopped` and transport stop callback arrive. | — |
| `Duplicate_pong_after_exchange_completion_fails` | Exactly-once Pong delivery | A duplicate Pong delivered after the exchange completed fails the worker and releases every rented message. | — |
| `Duplicate_pong_during_teardown_fails` | Protocol failure during teardown | A duplicate Pong delivered after the final exchange check but during stop fails the worker and releases every rented message. | — |
| `Duration_is_preserved` | `PingRawReliableScenario` configuration | The configured run duration is exposed unchanged. | — |
| `Duration_outside_one_second_and_twenty_four_hours_is_rejected` | `PingRawReliableScenario` validation | Zero, sub-second, and longer-than-a-day durations are rejected. | Three parameterized cases. |

| `Invalid_message_releases_the_payload_exactly_once` | Send ownership | `InvalidMessage` leaves ownership with the caller and the caller releases the payload. | — |
| `Lost_pong_times_out_and_fails` | Bounded exchange wait | A Pong that never arrives fails the worker after the configured timeout. | Advances the manual clock; no wall-clock wait. |
| `Null_duration_performs_exactly_one_validated_exchange` | Minimal lifecycle | A null duration performs exactly one client send, server echo, and validated response. | — |
| `Other_non_ok_send_results_release_the_payload_exactly_once` | Send ownership | Non-`Ok` results other than `InvalidMessage` transfer ownership to the transport and are released. | — |
| `Payload_below_ten_is_rejected` | `PingRawReliableScenario` validation | A payload below the codec minimum is rejected. | — |
| `Server_echo_abandonment_releases_the_payload_without_throwing` | Server echo ownership | A disconnected client session makes the echo handler release the payload without throwing. | — |
| `Server_init_failure_stops_the_partial_transport` | `ScenarioServer.StartAsync` startup failure | A failed server `Init` stops the partial transport and preserves the original failure. | — |
| `Server_start_failure_stops_the_partial_transport` | `ScenarioServer.StartAsync` startup failure | A failed server `Start` stops the partial transport, never invokes the stop callback, and preserves the original failure. | — |
| `Successful_exchange_owns_every_rented_message` | Buffer ownership | Every list rented for a successful exchange is released exactly once. | — |
| `Throwing_client_send_releases_the_payload_exactly_once` | Send ownership | A throwing client send keeps ownership with the caller and the caller releases the payload. | — |
| `Throwing_server_echo_releases_the_payload_exactly_once` | Server echo ownership | A throwing echo send is abandoned normally and releases both the received and cloned payloads. | — |

| `Max_pings_in_progress_starts_the_full_window_before_any_pong` | `PingRawReliableScenario` in-flight window | With `MaxPingsInProgress = 3`, four Pings are sent before any Pong, and each confirmed Pong releases one new Ping. | Server echo is held to make the window observable. |
| `Negative_max_pings_in_progress_is_rejected` | `PingRawReliableScenario` validation | A negative in-flight Ping limit is rejected. | — |
| `Null_duration_sends_the_full_window_and_waits_for_pongs` | `PingRawReliableScenario` one-shot mode | A null duration sends the whole in-flight window and waits for every Pong. | — |
| `Server_rejects_invalid_ping_payload_and_logs_error` | `PingRawReliableScenario` server validation | An invalid received Ping payload is not echoed, is released, disconnects the endpoint, and is logged at error severity. | Direct handler invocation. |
| `Timeout_outside_allowed_range_is_rejected` | `PingRawReliableScenario` validation | Zero timeout and a timeout above twenty-four hours are rejected. | — |
| `Unexpected_client_stop_after_final_exchange_fails` | Unexpected client stop | A client stop racing the final successful Pong fails the worker instead of being misread as normal teardown. | — |

### PingRRReliableScenarioTests

| Test | Contract | What it proves | Notes |
|---|---|---|---|

| `Cancellation_owns_every_rented_message` | Buffer ownership | A positively timed worker that stops after cancellation releases every rented list. | Tracking `IMemoryRental`. |
| `Cleanup_wait_times_out_when_terminal_callbacks_are_missing` | Bounded cleanup wait | A transport that never invokes terminal callbacks fails the worker after the timeout instead of hanging. | Advances the manual clock; timer count is asserted zero after release. |
| `Second_request_is_sent_after_the_first_pong_without_advancing_the_clock` | `PingRRReliableScenario` lifecycle | The replacement request follows the confirmed Pong with no clock advance. | — |
| `Client_start_failure_stops_the_partial_transport` | Client startup failure | A failed client `Start` stops the partial transport, never invokes the stop callback, and preserves the original failure. | RR clients have no `Init`. |
| `Client_stop_before_server_response_is_tolerated_as_abandonment` | Server response ownership | A client stop before the held request reaches the server makes the late response handle report `Error`; the echo handler releases the payload without throwing. | — |
| `Corrupt_pong_fails` | `PingPayload.Validate` through `PingRRReliableScenario` | A Pong with the wrong sequence fails the worker. | — |
| `Corrupt_pong_owns_every_rented_message` | Buffer ownership | Every list rented for a corrupt exchange is released exactly once. | Tracking `IMemoryRental`. |
| `Corrupt_request_is_rejected_and_fails` | Server-side request validation | A corrupted request is rejected by the server handler and fails the worker. | — |
| `Default_configuration_uses_two_in_flight_pings_and_ten_second_timeout` | `PingRRReliableScenario` defaults | The default window allows two in-flight Pings and the default timeout is ten seconds. | — |
| `Delayed_client_terminal_callback_is_awaited` | Terminal transport callback | The worker remains incomplete until the client `onStopped` callback arrives. | — |
| `Delayed_finish_keeps_the_worker_incomplete_until_released` | Request terminal callback | The worker remains incomplete until the delayed `Finish` arrives. | — |
| `Duplicate_response_fails` | Exactly one response | A second response before the completion fails the request. | — |
| `Duration_is_preserved` | `PingRRReliableScenario` configuration | The configured run duration is exposed unchanged. | — |
| `Duration_outside_one_second_and_twenty_four_hours_is_rejected` | `PingRRReliableScenario` validation | Zero, sub-second, and longer-than-a-day durations are rejected. | Three parameterized cases. |
| `Failed_completion_always_fails` | Completion types | `Failed` is never a successful exchange. | — |

| `Invalid_message_releases_the_payload_exactly_once` | Request ownership | `InvalidMessage` leaves ownership with the caller and the caller releases the payload. | — |
| `Lost_response_times_out_and_fails` | Bounded exchange wait | A response that never arrives fails the worker after the configured timeout. | Advances the manual clock; no wall-clock wait. |
| `Normal_completion_without_exactly_one_response_fails` | Completion types | `Normal` without exactly one validated response fails. | — |
| `Null_duration_performs_exactly_one_validated_exchange` | Minimal lifecycle | A null duration performs exactly one request, one validated response, and one normal completion. | — |
| `Other_non_ok_request_results_release_the_payload_exactly_once` | Request ownership | A non-`Ok` result other than `InvalidMessage` transfers ownership to the transport and is released. | — |
| `Payload_below_ten_is_rejected` | `PingRRReliableScenario` validation | A payload below the codec minimum is rejected. | — |
| `Pre_return_response_is_delivered_before_the_request_returns` | Request binding | The response callback can arrive before `Request` returns because the handler and its completion source are created first. | — |
| `Rejected_completion_always_fails` | Completion types | `Rejected` is never a successful exchange. | — |
| `Server_init_failure_stops_the_partial_transport` | `ScenarioServer.StartAsync` startup failure | A failed server `Init` stops the partial transport, skips callback waits, and preserves the original failure. | — |
| `Server_start_failure_stops_the_partial_transport` | `ScenarioServer.StartAsync` startup failure | A failed server `Start` stops the partial transport, never invokes the stop callback, and preserves the original failure. | — |
| `Successful_exchange_owns_every_rented_message` | Buffer ownership | Every list rented for a successful exchange is released exactly once. | Tracking `IMemoryRental`. |
| `Throwing_finish_releases_the_payload_exactly_once` | Response ownership | A throwing `Finish` does not disturb the already released response payload. | — |
| `Throwing_request_send_releases_the_payload_exactly_once` | Request ownership | A throwing request keeps ownership with the caller and the caller releases the payload. | — |
| `Throwing_response_send_releases_the_payload_exactly_once` | Response ownership | A throwing response send leaves ownership with the caller; the echo path releases the clone. | — |
| `Throwing_server_receive_releases_the_payload_exactly_once` | Server receive ownership | A malformed request that fails the echo clone is released exactly once. | — |

| `Max_pings_in_progress_starts_the_full_window_before_any_pong` | `PingRRReliableScenario` in-flight window | With `MaxPingsInProgress = 3`, four requests are sent before any Pong, and each confirmed Pong releases one new request. | Request delivery is held to make the window observable. |
| `Misbound_responses_fail_with_default_window` | Wrong correlation and default window | Two default-window requests whose responses are delivered to the opposite handlers fail the worker and release every rented message. | Uses held responses and held finishes. |
| `Negative_max_pings_in_progress_is_rejected` | `PingRRReliableScenario` validation | A negative in-flight Ping limit is rejected. | — |
| `Null_duration_sends_the_full_window_and_waits_for_pongs` | `PingRRReliableScenario` one-shot mode | A null duration sends the whole in-flight window and waits for every Pong. | — |
| `Out_of_order_responses_with_correct_binding_succeed` | Legal cross-request reordering | Responses delivered in reverse request order with correct handler binding succeed and release every rented message. | Uses held responses and held finishes. |
| `Response_after_finish_during_teardown_fails` | Protocol failure during teardown | A response delivered after `Finish` during stop fails the worker and releases every rented message. | — |
| `Response_after_finish_fails` | Exactly one completion and ordered responses | A response delivered after `Finish` fails the worker and releases every rented message. | — |
| `Server_rejects_invalid_ping_payload_and_logs_error` | `PingRRReliableScenario` server validation | An invalid received Ping payload is not echoed, is released, is rejected, and is logged at error severity. | Direct handler invocation. |
| `Timeout_outside_allowed_range_is_rejected` | `PingRRReliableScenario` validation | Zero timeout and a timeout above twenty-four hours are rejected. | — |
| `Unexpected_client_stop_after_final_exchange_fails` | Unexpected client stop | A client stop racing the final successful completion fails the worker instead of being misread as normal teardown. | — |

### PingPayloadTests

| Test | Contract | What it proves | Notes |
|---|---|---|---|
| `Create_produces_exactly_ten_serialized_bytes` | `Create`, `Validate` | The minimum accepted payload serializes to exactly 10 bytes. | Fixed-point array length resolves to 7 bytes. |
| `Create_produces_exactly_one_mebibyte_serialized` | `Create`, `Validate` | The Heavy payload serializes to exactly 1 MiB. | Size includes the list prefix, type byte, and varint. |
| `Known_answer_vector_places_the_sequence_in_little_endian_bytes` | `Create`, `Validate` | Sequence `0x01020304` occupies bytes `04 03 02 01` at array offset zero. | The test independently parses the list prefix, type, and varint. |
| `Validate_accepts_a_matching_sequence_and_pattern` | `Validate` | A matching size, sequence, and every pattern byte are accepted. | — |
| `Validate_rejects_a_corrupt_length` | `Validate` | A correct sequence on a different serialized length fails. | — |
| `Validate_rejects_a_corrupt_sequence` | `Validate` | A different sequence fails even when the size matches. | — |
| `Validate_rejects_a_corrupt_pattern_byte` | `Validate` | A single mutated pattern byte fails. | — |
| `Sizes_below_ten_are_rejected` | `Create` | Sizes without room for the sequence prefix are rejected. | Parameterized over 0, 1, 9, and -1. |
| `Non_convergent_sizes_are_rejected_without_acquiring_memory` | `Create` | 67 and 8196 byte sizes terminate with a rejection. | Fixed-point loop terminates without acquiring memory. |
| `Successful_creation_balances_acquisition_and_release` | `Create` | A successful create acquires once and the caller releases once. | Hand-written tracking pool. |
| `Exact_size_verification_failure_releases_the_acquired_message` | `Create` | A message that fails the exact-size check is released. | Tracking pool returns a pre-populated message. |

## Payload ownership proof

Every fixture owns the same ownership contract with tracking `IMemoryRental`
doubles, and the table above records the per-fixture proofs:

- a non-throwing send, request, or response call transfers ownership except
  `InvalidMessage`;
- a throwing call leaves ownership with the caller;
- received payloads are released exactly once by the handler;
- the server echo handler releases the request even when the response path
  abandons it.

## Transport-startup-failure proof

`Server_init_failure_stops_the_partial_transport`,
`Server_start_failure_stops_the_partial_transport`,
`Client_init_failure_stops_the_partial_transport` (where the contract has an
`Init` step), and `Client_start_failure_stops_the_partial_transport` prove that
`Init`/`Start` failures stop the partial transport and preserve the original
failure.

## Planned

- No known missing tests in this layer.

## Deferred by design

- `ScenarioRunException` is the single post-validation non-cancellation failure
  shape. Pre-run validation throws directly.
- Runner-owned cancellation, cleanup, and worker precedence proofs live in the
  `ScenarioEngine` Test Suit; this suite covers only scenario-observable behavior.
- Run length is the scenario's own `Duration` option; there is no
  inter-operation delay.
- The engine has no timeouts or cleanup deadlines; the scenario bounds connection
  establishment, each exchange, and terminal callback waits after stop, while
  tests await scripted callbacks without a time bound unless they exercise that
  timeout.
- Cross-request response reordering is legal for `RRReliable` and is not treated
  as a fault; correlation/misbinding is covered by sequence validation and the
  in-flight window.
- `RRReliable` duplicate suppression belongs to the transport: a duplicate
  response or completion suppressed before delivery to the request handler is not
  observable by the scenario, and a duplicate client request presented as a new
  independent request is not tracked per client by the shared server handler.
  Handler-visible duplicate responses and completions are covered.
- A throwing client receive callback is not separately injectable because each
  scenario owns its request handler; the handler's validation failure path and
  payload release are covered by `Corrupt_pong_fails` and
  `Corrupt_pong_owns_every_rented_message`.
- Internal timer registration order inside a scenario is verified by code
  review; the tests observe only the public lifecycle and the timer-registration
  helper.
- The `PingPayload` pattern formula (`sequence + index * 31`) is a test-defined
  layout, not a transport contract. A future codec change must update this suite
  and the known answer vector together.
- No transport-level exact-size admission limit is asserted by the codec
  fixture; endpoint-limit compliance belongs to each transport scenario fixture.
