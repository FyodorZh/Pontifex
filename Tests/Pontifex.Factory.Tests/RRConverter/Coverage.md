# RRConverter Layer Coverage

- **Layer:** RRConverter (root layer)
- **Subject:** RR unreliable to RR reliable converter group: `RRUnreliableToRRReliableConverter`,
  `RRConverterProtocol`, `RRConverterLink`, `RRUnreliableToRRReliableClient`, and
  `RRUnreliableToRRReliableServer`.
- **Directory:** `Tests/Pontifex.Factory.Tests/RRConverter`
- **Inheritance parent:** — (root, Test Suit)
- **Contract:**
  [RRConverterProtocol.cs](../../../Pontifex/Converters/RRUnreliable/Link/RRConverterProtocol.cs),
  [RRConverterLink.cs](../../../Pontifex/Converters/RRUnreliable/Link/RRConverterLink.cs),
  [RRUnreliableToRRReliableClient.cs](../../../Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableClient.cs),
  [DeliverySorter.cs](../../../Pontifex/Utils/DeliveryManager/Sorting/DeliverySorter.cs),
  [DeliverySortingManager.cs](../../../Pontifex/Utils/DeliveryManager/Sorting/DeliverySortingManager.cs),
  [RRReliableFrame.cs](../../../Pontifex/Implementations/RR/Reliable/RRReliableFrame.cs),
  [RRUnreliableFrame.cs](../../../Pontifex/Implementations/RR/Unreliable/RRUnreliableFrame.cs),
  [DeliveryManager.cs](../../../Pontifex/Utils/DeliveryManager/DeliveryManager.cs),
  [MessagePacker.cs](../../../Pontifex/Utils/DeliveryManager/MessagePacker.cs),
  [RR Specification](../../../Pontifex/Abstractions/Transports/RR/Specification.md)

The physical segment is either a delivery-managed packet or a control frame. A delivery-managed
packet starts with a `Bool` discriminator; a control frame starts with a `Short` version and is
`[short version, array name, byte kind, ...]`. The kind suffix is `[int outerMax, int requestTtlMs]`
for a request, `[int outerMax]` for an accepted reply, `[array text?]` for a reject, and empty for a
poll. Both sides use the same conversion from the inner maximum: the delivery-manager maximum is
five bytes below it, the outer maximum is the delivery maximum minus the largest reliable header and
the list-count varint. The converter-owned implementation specification is a later deliverable.

## Covered tests

| Test | Contract clause / behaviour | What it proves | Non-extractable notes |
|---|---|---|---|
| `IsDmPacket_DeliveryManagedPacketAndControlFrame_AreDistinguishedByTheFirstElementType` | DM/control discrimination by the first element type | A `Bool`-first segment is a delivery-managed packet; a control frame, an empty segment, and any other leading type are not. | The empty and `Byte`-first cases are the malformed branches later stages must drop instead of treating as data. |
| `HandshakeRequest_RoundTrip_RestoresKindVersionNameMaximumAndTtl` | Request envelope `[version, name, kind, outerMax, requestTtlMs]` | The request round-trips through the common prefix parser and its own payload parser with the version, name, maximum, and TTL intact. | The kind is read from the common prefix, so the client does not need a second discriminator. |
| `HandshakeAccepted_RoundTrip_RestoresKindVersionNameAndMaximum` | Accepted envelope `[version, name, kind, outerMax]` | The accepted reply round-trips with the accepted maximum. | — |
| `HandshakeReject_RoundTrip_RestoresTheText` | Reject envelope `[version, name, kind, text]` | The reject round-trips with its diagnostic text. | — |
| `HandshakeReject_WithNullText_RoundTripsAsNull` | Optional reject text | A reject without text encodes as a `NullArray` element and parses back as `null`. | The text element is always present, so the element count never varies; a foreign frame with four elements is rejected by the count check. |
| `Poll_RoundTrip_CarriesNoPayload` | Poll envelope `[version, name, kind]` | The poll round-trips with exactly three elements and no kind payload. | The poll is the only control frame the client sends on the success path; keeping it payload-free keeps its size minimal. |
| `BuildHandshakeRequest_WithNonPositiveMaximum_Throws` | Request builder guard | A non-positive offered maximum is a programming error and throws `ArgumentOutOfRangeException`. | The builder, not the parser, enforces the range. |
| `BuildHandshakeRequest_WithNonPositiveRequestTtl_Throws` | Request builder guard | A non-positive request TTL throws `ArgumentOutOfRangeException`. | — |
| `BuildHandshakeAccepted_WithNonPositiveMaximum_Throws` | Accepted builder guard | A non-positive accepted maximum throws `ArgumentOutOfRangeException`. | — |
| `Parsers_WithNonPositiveNumericValues_ParseSuccessfully` | Parsers validate structure, not numbers | A request or accepted frame carrying zero or negative numbers still parses; the caller decides what to do with the values. | The server compares the values on the pump thread; the codec must not silently reinterpret them. |
| `TryParseControl_WithFewerThanThreeElements_ReturnsFalse` | Common prefix shape | A segment shorter than the common prefix is not a control frame. | — |
| `TryParseControl_WithDeliveryManagedFirstElement_ReturnsFalse` | DM/control discrimination | A `Bool`-first segment is not parsed as a control frame. | Complements `IsDmPacket`; both route on the same element. |
| `TryParseControl_WithWrongPrefixElementTypes_ReturnsFalse` | Common prefix element types | A non-array name or a non-byte kind fails the prefix parse. | — |
| `TryParseControl_WithForeignVersionAndName_ParsesSuccessfullyAndTheCallerCompares` | Foreign version and name are parsed, not rejected | A frame with version `7` and name `foreign` parses successfully and the caller can detect the mismatch. | This is how the client distinguishes a protocol mismatch from a malformed frame; the codec must not reject it. |
| `TryParseHandshakeRequest_WithWrongElementCount_ReturnsFalse` | Request payload shape | A request with four elements fails its own parser while still parsing as a control prefix. | The prefix parser must not require the full request shape. |
| `TryParseHandshakeRequest_WithWrongElementType_ReturnsFalse` | Request payload element types | A byte in place of the integer maximum fails the parse. | — |
| `TryParseHandshakeAccepted_WithWrongElementType_ReturnsFalse` | Accepted payload element types | A non-integer maximum fails the parse. | — |
| `TryParseHandshakeAccepted_WithWrongElementCount_ReturnsFalse` | Accepted payload shape | An accepted reply with an extra element fails the parse. | — |
| `TryParseHandshakeReject_WithNonTextElement_ReturnsFalse` | Reject text element type | A reject whose text element is not an array or a null array fails the parse. | — |
| `TryParsePoll_WithExtraElement_ReturnsFalse` | Poll payload shape | A poll with a trailing element is malformed. | — |
| `DmMessageMaxByteSize_ReturnsFiveBytesBelowTheInnerMaximum` | Delivery-manager maximum formula | The delivery-manager maximum is exactly five bytes below the inner maximum. | The five bytes cover the delivery-manager wire reservation: discriminator, chunk id, delivery id, list-count varint, and the largest array-length varint. |
| `DmMessageMaxByteSize_BelowTheSupportedMinimum_Throws` | Minimum inner maximum | An inner maximum below `64` throws; `64` is accepted. | `64` is the smallest inner maximum the converter supports. |
| `OuterMessageMaxByteSize_LeavesExactlyTheLargestReliableHeaderAndTheCountVarint` | Outer maximum formula | `outer + RRReliableFrame.MaxOverheadBytes + 1` equals the delivery maximum of a delivery manager built from the derived delivery-manager maximum. | Parameterized over inner maxima `64`, `256`, and `4096`; the assertion is an equality, which is stronger than the required "at most". |
| `DeliveryManager_AtTheDeliveryMaximum_AcceptsAndOneByteAboveIsTooBig` | Delivery-maximum boundary | A frame of exactly the delivery maximum is accepted and one byte more returns `MessageTooBig`. | Proves the boundary at the delivery-manager itself, not by inspecting the formula. `ScheduleDelivery` releases the frame on every path, so the test does not release it. |
| `ProcessOutgoing_EveryEmittedPacket_FitsTheInnerMaximum` | Emission size bound | A frame at the single-chunk limit stays in one packet and a frame one byte above splits; every emitted packet fits the inner maximum. | The consumer owns the reference `ProcessOutgoing` hands over and releases each packet. Parameterized over inner maxima `64`, `256`, and `1024`; the multi-chunk case proves the first, full chunk. |
| `HoldMilliseconds_ClampsHalfOfTheSmallerTtl` | Hold deadline formula | The hold is half of the smaller TTL clamped to `[1, 5000]`, including below the cap, at the cap, above the cap, and a `200` ms TTL that yields `100` ms. | A `1` ms TTL yields `1` ms instead of throwing or returning zero. |
| `HoldMilliseconds_WithNonPositiveTtl_Throws` | Hold deadline guard | A non-positive TTL on either side throws `ArgumentOutOfRangeException`, while a `1` ms TTL does not throw and yields a `1` ms hold. | The converter inherits both TTLs from the inner transports, so a non-positive value can only come from a broken inner transport. |
| `HandshakeRetryAndTimeout_ArePositiveAndOrdered` | Handshake timing constants | The retry delay and the timeout are positive and the retry is shorter than the timeout. | The client relies on the ordering to attempt at least one retry before the deadline. |
| `OuterMessageMaxByteSize_BelowTheSupportedInnerMinimum_Throws` | Minimum inner maximum | An inner maximum below the supported minimum throws, and `64` produces an outer maximum of at least one. | The outer maximum is always far above one for a supported inner maximum. |
| `OuterMessageMaxByteSize_WhenTheResultWouldBeBelowOne_Throws` | Result-below-one guard | No input yields an outer maximum below one: every input that would produces `ArgumentOutOfRangeException`, including `int.MinValue`, `-1`, `0`, `1`, and `63`. | The guard is defensive: the delivery-manager minimum throws first, so the test proves the observable contract (no non-positive result, always a throw) rather than reaching the guard itself. |

### RRConverterLink

| Test | Contract clause / behaviour | What it proves | Non-extractable notes |
|---|---|---|---|
| `Pump_WhenOneFrameIsEnqueued_DeliversItAndReleasesTheChunkAfterAck` | A queued frame becomes an ordered user frame; acknowledgement releases its outstanding-chunk estimate. | One frame is delivered unchanged, and after the delivery report returns to the sender the outstanding count drops to zero. | The delivery manager's first delivery id (`1`) is accepted, proving the anchored base at the link level. The acknowledgement is a second delivery-managed packet emitted by the receiver's pump. |
| `Pump_WhenTwoFramesAreEnqueued_DeliversBothInOrder` | Ordered delivery of more than one frame. | Two frames arrive in delivery order even though the dispatcher's priority queue is not stable for equal schedule times. | The test asserts only the delivered order, not the emission order. |
| `Deliver_WhenTheFirstFrameIsLost_HoldsTheSecondUntilTheFirstIsRetransmitted` | Anchored mode: a lost first frame leaves a gap. | The second delivery is held, no sort failure is reported, and a retransmission of id `1` unblocks both frames in order. | This is the failure the default first-push sorter cannot handle; it is the reason for `anchorToStartId: true`. The receiver's pump is not driven, so the sender must retransmit. |
| `Pump_AfterADroppedAck_RetransmitsTheUncorruptedPacket` | The emission clone protects the retransmission buffer. | The peer consumes and mutates the emitted clone in place, and a retransmission after the retry delay still has exactly the original delivery-managed contents. | The harness carrier prepends a byte to every emitted packet and the delivery strips it; a missing clone would let the peer pop the discriminator and wire id from the retained buffer. |
| `ProcessIncoming_WhenTheSamePacketIsDeliveredTwice_DeliversItOnce` | Deduplication of retransmitted wire packets. | Delivering the same delivery-managed packet twice fires the user callback once. | The duplicate is a clone with the same `wireChunkId`, which is the identity the deduplicator uses. |
| `Deliver_WhenPacketsArriveOutOfOrder_HoldsUntilTheGapIsFilled` | Out-of-order arrivals are reordered. | The later id is buffered until the earlier id arrives, then both are delivered in order. | The test selects packets by their delivery id because dispatcher emission order for equal keys is not guaranteed. |
| `Pump_WhenAFrameExceedsTheSingleChunkLimit_FragmentsAndReassembles` | Multi-chunk fragmentation and reassembly. | A 300-byte frame at a 256-byte delivery-manager maximum splits into two chunks and is delivered once with the original size. | The chunk estimate (`2`) matches the delivery manager's actual chunk count. |
| `Pump_WhenTheSendQueueHoldsABurstAboveTheChunkCap_DefersTheRest` | `MaxOutstandingChunks` bounds a pump iteration. | A 600-frame burst schedules exactly `MaxOutstandingChunks` chunks and leaves the rest queued; failures stay at zero and the link stays `Ok`. | The cap (512) is below the dispatcher (5000) and deduplicator (1024) capacities, so a pump cannot overflow either. |
| `Pump_WhenARetryBudgetIsExhausted_ReportsADeliveryFailureButStaysOk` | Retry exhaustion is a per-delivery failure, not a link failure. | After the retry timeout the failure counter increments, the outstanding count drops to zero, and the pump still returns `Ok`. | The outer request/response TTL owns the outcome; the link does not terminate. |
| `ProcessIncoming_WhenAnIdOlderThanTheAnchoredBaseArrives_FailsTheLink` | An id older than the expected base is a sort failure. | A delivery id below the anchored base is rejected and the next pump returns `Failed`. | A missing (higher) id is held normally; only an older id is permanent. The wire chunk id must be near the window start, otherwise the deduplicator rejects the packet as an overflow before the sorter sees it. |
| `Pump_WhenAFrameExceedsTheDeliveryMaximum_FailsTheLinkAndRejectsFurtherFrames` | A non-`Ok` schedule result is a permanent link failure. | An oversized frame makes the pump return `Failed`, the delivery manager releases the frame, and a later `Enqueue` returns `Error` without taking ownership. | Ownership is checked with `TrackingMemoryRental`; the caller releases the rejected frame exactly once. |
| `Enqueue_WhenTheSendQueueIsFull_ReturnsBufferOverflowAndLeavesOwnershipWithTheCaller` | The bounded send queue. | Filling `SendQueueCapacity` frames makes the next `Enqueue` return `BufferOverflow` while the caller still owns the frame; releasing it returns it to the pool once. `Clear` then releases the queued frames once. | This is the only thread-safe link entry point. Clearing releases only link-owned frames; the delivery manager releases its own. |
| `Clear_WhenFramesAreQueued_ReleasesThemAndPreventsDelivery` | `Clear` ownership and the `Enqueue`-after-clear guard. | Clearing releases every queued frame, the pump returns `Failed`, nothing is delivered, and a later `Enqueue` returns `Error` without taking ownership. | The pump after `Clear` is a guard, not a supported recovery path. |
| `ProcessIncoming_WhenAPacketIsMalformed_DropsItAndKeepsDelivering` | A malformed delivery-managed packet is dropped, never a link failure. | A `Bool`-first packet with a non-`ushort` wire chunk id is dropped and a valid packet is still delivered afterwards. | The delivery manager releases the malformed packet. The deduplicator is not reached, so its window is unaffected. |
| `Pump_WhenAFrameEqualsTheOuterMaximum_DeliversIt` | The outer maximum fits the delivery manager. | A frame of exactly `OuterMessageMaxByteSize` for a 256-byte inner maximum is accepted, fragmented into the full 255 chunks, and delivered unchanged. | This is the end-to-end size boundary; the protocol suite pins the arithmetic, this test pins the link. |

### RRUnreliableToRRReliableClient

| Test | Contract clause / behaviour | What it proves | Non-extractable notes |
|---|---|---|---|
| `Handshake_WhenAccepted_NoOuterRequestIsReleasedBeforeAcceptance` | The handshake gates the first outer frame. | A request queued before acceptance stays in the pre-handshake queue; sending the handshake does not release it, and acceptance releases it exactly once. | The fake peer records only delivered outer requests, so the assertion observes the physical release point, not the queue state. |
| `Handshake_WhenRequestIsLost_RetriesAtExactlyOneRetryInterval` | Handshake retry at `HandshakeRetryMilliseconds`. | A lost request is not retried at 249 ms and is retried at 250 ms by cancelling the previous handler first. | The manual clock drives both the converter and the inner transport; no real wait is used. |
| `Handshake_WhenRepeatedlyLost_ReachesAcceptanceBeforeTimeout` | Repeated loss before the deadline. | Two consecutive lost handshakes still reach acceptance before the handshake timeout. | The final retry succeeds at 750 ms, before the 1000 ms effective timeout inherited from the inner request TTL. |
| `Handshake_WhenTimeoutExpires_FailsWithChainFailTimeOut` | Effective timeout is `min(10000, RequestTtl)`. | The transport stays valid before the deadline and fails with a `ChainFail` whose reason is `TimeOut` at the deadline. | A stop that races the timeout is handled by the deferred terminal action. |
| `Handshake_WhenVersionMismatch_FailsWithProtocolMismatch` | Version comparison after a successful parse. | A foreign echoed version fails with `ProtocolMismatch`. | The codec parses the foreign value; the client owns the comparison. |
| `Handshake_WhenNameMismatch_FailsWithProtocolMismatch` | Name comparison after a successful parse. | A foreign echoed name fails with `ProtocolMismatch`. | — |
| `Handshake_WhenMaximumMismatch_FailsWithHandshakeRejected` | Equal peer maxima are mandatory. | An accepted reply with a different outer maximum fails with `HandshakeRejected` and the fixed text `capacity mismatch`. | The maximum is immutable; the converter never renegotiates. |
| `Handshake_WhenDuplicateAcceptedArrives_IsIgnored` | Duplicate accepted after acceptance is a no-op. | A second accepted reply delivered on a data segment does not stop the transport. | Only the pre-acceptance path validates or terminates. |
| `Request_WhenQueuedBeforeAcceptance_DrainsInFifoOrder` | Pre-handshake FIFO. | Two requests queued before acceptance reach the peer in request order. | The link preserves order; the peer records the outer request ids. |
| `Request_WhenOlderThanInnerRequestTtl_IsReleasedAndNeverSent` | Pre-handshake age abandonment. | A pre-handshake frame that ages past the inner request TTL is released and never reaches the peer. | With a TTL at or below the handshake timeout the two deadlines coincide; the test asserts the observable release and absence of delivery, not which deadline fired first. |
| `Request_WhenSent_ProducesOneOuterRequestFrame` | One request frame per successful `Request`. | A successful request reaches the peer exactly once and is not duplicated before its retry deadline. | The delivery manager may retransmit only after its retry interval. |
| `Downlink_WhenTwoResponsesArrive_DeliversThemInOrder` | Ordered downlink delivery. | Two reliable responses sent for one request reach the outer handler in ordinal order. | The expected sizes include the serialized array descriptor; the outer core delivers the payload body. |
| `Poll_WhenLost_IsReplacedAfterTheWatchdogDeadline` | Poll watchdog and handler cancellation. | A poll with no response is cancelled after the request TTL and a replacement poll is sent; `OutstandingPollCountForTests` stays at one. | Cancelling the old handler is the only way to free the dedicated poll handler; the inner pending table does not sweep by itself. |
| `Poll_WhenHeldAndDeadlineExpires_ProducesKeepaliveAndReplacement` | Hold deadline keepalive and replacement. | A held poll answered with a keepalive completes the segment and causes a replacement poll. | The hold is computed from the request TTL inherited in the handshake. |
| `Poll_WhenIdleActiveAndLost_NeverHasMoreThanOneOutstanding` | Exactly one outstanding poll. | Idle, active, and loss scenarios never report more than one outstanding poll. | The single dedicated poll handler is the invariant. |
| `Data_WhenSegmentIsDropped_RecoversByReclamationAndRetransmission` | Lost data segment recovery. | A dropped data segment is reclaimed after the request TTL and the delivery manager retransmits it in a new segment. | Advancing the shared clock also expires the outer request; the test asserts link recovery and the in-flight cap, not a normal completion. |
| `Data_WhenSegmentIsRejected_RecoversWithANewSegment` | A non-`Ok` data send is recoverable. | A rejected inner request releases the handler immediately and the next retry interval emits a new segment. | The delivery manager keeps the packet; only the segment attempt failed. |
| `Data_WhenSegmentsAreRepeatedlyLost_RecoversAndHonoursTheInFlightCap` | Repeated data loss and the in-flight bound. | Two consecutive losses keep the transport valid, never exceed `MaxInFlightDataSegments`, and the next delivery succeeds. | Handler reclamation and delivery-manager retransmission are independent of the outer request's TTL outcome. |
| `SendFrame_WhenPreHandshakeQueueIsFull_ReturnsBufferOverflowAndReleases` | Bounded pre-handshake queue. | A full queue returns `BufferOverflow`, releases the rejected frame immediately, and leaves every queued frame releasable at stop. | Ownership is checked with `TrackingMemoryRental`; the outer core aborts the rejected request and unbinds its handler. |
| `Inbound_WhenQueueOverflows_ReleasesAndKeepsRunning` | Bounded inbound queue. | More than `InboundQueueCapacity` responses in one iteration overflow the queue; the transport releases the excess and keeps the link healthy. | Four data segments are answered with 256 messages each plus the poll response; the assertion observes the peer's send count and the surviving transport. |
| `Data_WhenHandlerPoolHasOneSlot_DefersTheSecondSegment` | Fixed handler pool and delayed recycling. | With capacity one the second segment is deferred without allocation or a throw, and is sent after the first handler is reclaimed. | The pool is never recycled inside `Response`; reclamation happens on the pump after `IsBound` is false. |
| `Inbound_WhenPollKeepaliveArrives_IsIgnoredAndCompletesTheSegment` | An inbound poll is a keepalive, not user data. | A poll response completes its owning data segment without being delivered to the reliable core. | The data handler enqueues every response; the pump classifies by the first element type. |
| `Stop_WhenFramesAreQueued_ReleasesThemAndSchedulesFinishBeforeOnStopped` | Stop ordering and ownership. | Stop schedules every `Finish(Failed)` before `onStopped`, stops the inner first, and releases every queued frame exactly once. | Manual-mode `StopCarrier` performs the idempotent teardown; the callback pump gate holds the terminal notifications until the assertion is made. |
| `Stop_WhenInnerStops_InvalidatesTheOuterTransportAndInvokesOnStopped` | Inner stop propagation. | An inner stop reaches the outer transport through the deferred callback and invalidates it. | The inline test deferral keeps the assertion deterministic. |
| `Terminal_WhenInnerStops_IsDeferredUntilTheRecordedActionRuns` | The terminal action is not run under the inner lifecycle lock. | A recording deferral receives one action, the outer transport stays started until the action runs, and running it performs the failure. | The production default is thread-pool deferral; the Direct test exercises it. |
| `Pump_WithProductionThread_SendsEveryInnerRequestOnThePumpThread` | One pump thread owns every inner call. | Every inner request, including the handshake, poll, and data segments, runs on `PumpThreadIdForTests`, never on the test thread. | The test waits on a bounded event from the scripted peer; it does not sleep. |
| `LinkFailure_WhenTheServerSendsAnOlderDeliveryId_FailsWithTextFail` | A permanent link failure surfaces as a terminal failure. | An out-of-window delivery id makes the next pump fail the transport with a `ChainFail` whose reason is `TextFail`. | The raw payload is injected outside the scripted link so the sorter receives it directly. |

### Harness self-tests

| Test | Contract clause / behaviour | What it proves | Non-extractable notes |
|---|---|---|---|
| `AcquireAndRelease_AcquiredMinusReleasedEqualsLive` | `TrackingMemoryRental` counters. | Acquiring one collectable resource makes exactly one live resource; releasing it makes none; `Acquired - Released` always equals `Live` and no reference-counter error is recorded. | The harness self-test carries `Factory.RRConverter.Harness`, not the suite root category. |
| `AcquireAfterRelease_CountsTheLiveResourceOnce` | The rental counts live resources by reference-count transitions. | A resource released and re-acquired by the pool is counted as one live resource, not two, and both releases are counted. | The pool may reuse the same instance; the rental subscribes to its reference counter only once. |

## Planned

| Missing test or gap | Owner | Reason |
|---|---|---|
| `Tests/Integration/` group: server wrapper and end-to-end conversion tests | This layer | The server wrapper and the public converter are delivered by later stages of the conversion work; the group is created together with them and added to the README layout then. |
| `Tests/Probes/` group: idle-pump and per-segment allocation probes | This layer | The probes need both wrappers and the direct manual-pump path; the group is created together with them and added to the README layout then. |
| Converter registration in `ConvertersGraph.Default` and role dispatch | This layer | The public converter does not exist yet. |

## Deferred by design

- **Real carriers, real time, and real loss.** The protocol suite is pure codec and size math; it
  uses no clock, no timer, and no carrier. Retry timing and hold deadlines are exercised with a
  manual clock in the integration facet, never with real waits.
- **Allocation measurement.** The protocol methods allocate by design on the control path; the
  converter-owned allocation ceilings measure the pump, the link, and the wrappers, so they belong
  to the allocation facet rather than to this layer's default tests.
- **The reusable reliable core and the inner unreliable transport.** Their behaviour is owned by
  their own suites. This suite asserts only the frame headers and delivery-manager limits that the
  converter's size math depends on.
- **The converter-owned implementation specification.** It is written after the implementation
  exists, so this layer's contract reference points at the type files only.
