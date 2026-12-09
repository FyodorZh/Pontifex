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

### Harness self-tests

| Test | Contract clause / behaviour | What it proves | Non-extractable notes |
|---|---|---|---|
| `AcquireAndRelease_AcquiredMinusReleasedEqualsLive` | `TrackingMemoryRental` counters. | Acquiring one collectable resource makes exactly one live resource; releasing it makes none; `Acquired - Released` always equals `Live` and no reference-counter error is recorded. | The harness self-test carries `Factory.RRConverter.Harness`, not the suite root category. |
| `AcquireAfterRelease_CountsTheLiveResourceOnce` | The rental counts live resources by reference-count transitions. | A resource released and re-acquired by the pool is counted as one live resource, not two, and both releases are counted. | The pool may reuse the same instance; the rental subscribes to its reference counter only once. |

## Planned

| Missing test or gap | Owner | Reason |
|---|---|---|
| `Tests/Integration/` group: client wrapper, server wrapper, and end-to-end conversion tests | This layer | The wrappers, the fake network, and the recording handlers are delivered by later stages of the conversion work; the group is created together with them and added to the README layout then. |
| `Tests/Probes/` group: idle-pump and per-segment allocation probes | This layer | The probes need both wrappers, which do not exist yet; the group is created together with them and added to the README layout then. |
| Converter registration in `ConvertersGraph.Default` and role dispatch | This layer | The public converter and both wrappers do not exist yet. |
| Handshake retry, timeout, and mismatch branches | `Tests/Integration/` group of this layer | They need the client wrapper and a fake carrier that can drop and reorder segments. |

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
