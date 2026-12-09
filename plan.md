# Implement RRUnreliable to RRReliable converter

## Goal

Add a built-in transport converter that turns any `IRRUnreliableClientTransport`/`IRRUnreliableServerTransport`
into an `IRRReliableClientTransport`/`IRRReliableServerTransport` by reusing the existing `RRReliable`
transport cores and carrying their frames over a lossless, ordered, duplicate-free link built from the
existing `DeliveryManager`. After the plan is complete, `ConvertersGraph.Default` resolves
`TransportType.RRUnreliable -> TransportType.RRReliable`, the converter is specified and covered by a
dedicated test suite, the converter-owned idle pump allocates nothing, and the measured end-to-end
segment cost stays under an absolute ceiling committed in the allocation probes.

## Context

The repository contains two request/response transport families under `Pontifex/Abstractions/Transports/RR`
and `Pontifex/Implementations/RR`:

- `RRUnreliable` sends a request and accepts zero or more response messages, each carrying a
  client-local request id, a zero-based message id, and a message count. It gives no delivery,
  ordering, or duplicate guarantee. Its abstract core is `RRUnreliableClientTransport` /
  `RRUnreliableServerTransport`.
- `RRReliable` presents exactly-once, ordered responses followed by exactly one completion
  (`Finish`). Its abstract core is `RRReliableClientTransport` / `RRReliableServerTransport`.
  A carrier supplies `SendFrame` and reports inbound frames through `OnFrameReceived`. The core
  already owns request ids, handler binding, ordered acceptance, provisional buffering, duplicate
  request suppression, cancellation, TTLs, and the terminal callback.

The existing `RawUnreliableToRawReliableConverter` under `Pontifex/Converters/RawUnreliable` proves the
wrapper pattern: expose the reliable type over a delivery-managed unreliable carrier. This plan follows
that pattern for the RR family, but the reliable side is the existing `RRReliable` core rather than a new
endpoint implementation.

`Pontifex/Utils/DeliveryManager` provides acking, retransmission, chunking/reassembly, duplicate
suppression, ordered delivery (`DeliverySortingManager`), and retry exhaustion. `DeliverySorter`
starts at `DeliveryId.Zero.Next` but overwrites that expected id with the first *received* id; the
converter's anchored mode keeps the expected id equal to the supplied start id (so the manager
passes `DeliveryId.Zero.Next` and the first DM delivery id `1` is accepted) and a lost first frame
leaves a gap instead of advancing the stream. Its transport side
(`ProcessIncoming` and `ProcessOutgoing`) **MUST** run on one thread per manager. `ScheduleDelivery`
is the user side and releases its frame on every return, including failure. Its internal
`SystemQueue<T>` is a plain `Queue<T>` and is not thread-safe.

`DeliveryManager.ProcessOutgoing` hands the consumer a reference to the packet it retains for
retransmission. `UnionDataList` is mutable, and `RRUnreliableFrame.EncodeRequest`/`EncodeResponse`
prepend and pop elements in place. The converter therefore **MUST** clone every emitted DM packet
before passing it to the inner transport; otherwise a retransmission carries already-prefixed or
already-popped elements. The clone is one converter-owned allocation per emitted packet and is
included in the measured ceiling.

The RR model has no connection and no server push channel: the server can only answer an inner
`RRUnreliable` request. The link therefore uses long polling. The client keeps exactly one empty
`Poll` segment outstanding, and the server holds its response handle until downlink data appears or a
hold deadline fires.

The converter handshake is a **direct physical segment**, not a delivery-managed message. A server
session does not exist before the first request from a client, and a delivery-managed handshake would
require a `DeliveryManager` and a source session before the client is validated.

## Constraints

- Target `netstandard2.1`, `LangVersion` 9, `Nullable` enable, `ImplicitUsings` disable, and
  `TreatWarningsAsErrors` true for `Pontifex/Pontifex.csproj`. Match the existing code style.
- Add no new public type beyond `RRUnreliableToRRReliableConverter`. Internal helpers stay
  `internal`. Do not change any existing transport type's behaviour or public surface.
- The existing production types that change are `Pontifex/Converters/ConvertersGraph.cs` (its
  `Default` initializer gains the new converter) and the additive `anchorToStartId` mode in
  `DeliverySorter`/`DeliverySortingManager` (default `false`). Both changes are explicit and
  tested; no other existing behaviour changes.
- Do not change the raw converter, its handshake name (`converter`), or its wire format.
- The output transport **MUST** derive from `RRReliableClientTransport` /
  `RRReliableServerTransport`; do not reimplement `RRReliable` semantics.
- The link **MUST** reuse `Pontifex.Delivery.DeliveryManager`,
  `Pontifex.Delivery.DeliverySortingManager`, and `Pontifex.Delivery.RetryDeliveryScheduler`.
  `DeliverySorter` currently lets the first *received* delivery id redefine the expected base, so
  a lost first frame is skipped and its retransmission fails the sorter. The plan adds an optional
  `anchorToStartId` mode to `DeliverySorter` and `DeliverySortingManager` (default `false`,
  preserving every existing caller). When anchored, `DeliverySorter._id` is the constructor's
  `startId` itself instead of `startId.Next`; `DeliverySortingManager` passes
  `DeliveryId.Zero.Next` (`1`), matching the `DeliveryManager`'s first published id, so a lost
  first frame is held until retransmitted. The link uses `anchorToStartId: true`. No other
  `DeliveryManager` behaviour changes.
- Inherit the outer `RequestTtl` from `inner.RequestTtl` and the outer `ResponseTtl` from
  `inner.ResponseTtl`. Do not add TTL configuration.
- Require both peers to report the same computed `MessageMaxByteSize`. Reject a mismatch during the
  handshake instead of renegotiating; `MessageMaxByteSize` is immutable.
- **One pump thread per transport owns every `DeliveryManager` call and every held inner response
  handle.** The client transport owns one pump thread. The server transport owns one pump thread
  for all sessions. Application and carrier callbacks may only enqueue into thread-safe send,
  inbound, or session queues and signal the pump; they never touch a `DeliveryManager`, a DM output
  queue, an outbox drain, or a held inner response handle.
- **Allocation discipline.** "Converter-owned" is a design rule: code under
  `Pontifex/Converters/RRUnreliable/` must not allocate in the steady state except the single
  per-emission `UnionDataList` clone required to protect the DM retransmission buffer and the
  control-frame construction/parsing used by polls and handshakes. The measured quantity is the
  converter-owned path: `RRConverterLink`, the converter pump, `DeliveryManager`,
  `DeliverySortingManager`, `UnionDataList` pooling, and the wrapped inner transport. The reused
  `RRReliable` core's callback and dispatch threads are excluded because they run on their own
  threads; the probes drive the converter's manual pump directly and never start those core
  threads. The converter-owned rule means:
  - no lambdas, closures, `params` arrays, LINQ, boxing, or `string` formatting on a success path;
  - no `ConcurrentQueue<T>` or per-item linked nodes; use pre-sized `Queue<T>` instances owned by the
    pump thread, and lock-protected queues only at the producer boundaries;
  - no per-pump `List<T>`/array creation; reuse fields and `Clear()` them;
  - no per-segment `RRRequestHandler` allocation; reuse a fixed handler pool with delayed recycling;
  - no `ITimerFactory` use for the converter's own pumping; use one dedicated pump thread with a
    timed wait. `ITimerFactory` is used only by the reused `RRReliable` core for its TTLs;
  - no logging or `ToString()` on the success path; log only failures.
  The probes assert exactly zero for the idle pump, where the DM does no work, and an absolute
  per-segment ceiling for paths that necessarily enter the DM and the inner transport.
- Follow `Tests/RULES.md`. The main suite is a Test Suit with `README.md`, `Coverage.md`, one fixture
  per `*Tests.cs`, and one suite root category. Allocation probes live in a `Tests/Probes/` group,
  carry both the root category and the facet category, and are excluded from the main filter. The
  server and end-to-end fixtures that depend on the reused dispatch thread live in
  `Tests/Integration/` and carry the `Factory.RRConverter.Integration` facet category.
- **Test execution gate.** Every verification command that uses `--filter` MUST capture its output
  and satisfy all of the following: the output contains a `Total tests: N` (or `Passed: N`) summary
  with `N >= 1`, the output does not contain `No test matches the given testcase filter`, and the
  command exits `0`. For a positive fixture gate, use
  `--filter "FullyQualifiedName~<FixtureName>" --logger "console;verbosity=detailed"` and require the output to name that fixture's test
  methods. For a negative isolation gate, run the main filter with
  `--logger "console;verbosity=detailed"` and require the excluded fixture's method names to be
  absent. `--list-tests` MUST NOT be used: in this repository it ignores filters and prints method
  names only.
- All plan and report text is in English.

## Non-goals

- Changing `RRReliable` or `RRUnreliable` semantics, behaviour, interfaces, or implementations.
- Changing existing `DeliveryManager` or `DeliverySortingManager` behaviour, or the raw converter.
  The additive `anchorToStartId` mode described in Constraints is permitted and is exercised only by
  the new converter.
- Making `DeliveryManager`, the inner `RRUnreliable` transport, the `RRReliable` core, or
  `UnionDataList` pooling allocation-free. Their allocations are included in the measured ceiling.
- A bespoke ack/retry protocol in place of `DeliveryManager`.
- Public configuration for polling, hold time, queue capacity, or TTLs.
- UDP or TCP carrier integration. Direct integration is sufficient for the end-to-end gate.
- Persistence, reconnection inside the converter, security, compression, or authentication.
- Fixing the raw converter's unsynchronized `DeliveryManager.ScheduleDelivery` calls. Note it in the
  executor's final report only.

## Assumptions

- `RRReliableClientTransport` exposes `protected SendResult SendFrame(UnionDataList)` and
  `protected void OnFrameReceived(IEndPoint, UnionDataList)`; `RRReliableServerTransport` exposes
  `protected SendResult SendFrame(IEndPoint, UnionDataList)`, `protected void OnFrameReceived(IEndPoint,
  UnionDataList)`, `protected bool StartDispatch()`, `protected void StopDispatch()`, and
  `protected void OnSessionClosed(IEndPoint)`. Evidence: those members are used by
  `Transports/Pontifex.Transport.Direct/RR/Reliable/RRReliableDirectClient.cs` and
  `RRReliableDirectServer.cs`.
- `RRReliableTransport<THandler>.TryStart` is sealed and sets `_dispatchEnabled` only after
  `StartCarrier` returns. Evidence: `Pontifex/Implementations/RR/Reliable/RRReliableTransport.cs`.
  Pre-dispatch frames are buffered by the outer server core, not dropped.
- `RRUnreliableFrame.MaxMessageCount` is 256 and `RRUnreliableFrame.ResponseOverheadBytes` is 7.
  Evidence: `Pontifex/Implementations/RR/Unreliable/RRUnreliableFrame.cs`.
- `DeliveryManager` computes `singleChunkMax = messageMax - 6 - 4`,
  `multiChunkMax = messageMax - 10 - 4`, and `DeliveryMaxByteSize = multiChunkMax * 255`.
  Evidence: `Pontifex/Utils/DeliveryManager/DeliveryManager.cs` and `MessagePacker.cs`.
- `DeliveryManager.ProcessIncoming` consumes and releases its input packet.
  `DeliveryManager.ScheduleDelivery` releases its frame on every return, including failure.
  `DeliveryManager.ProcessOutgoing` transfers a retained-packet reference to the supplied
  `IConsumer<UnionDataList>`; the consumer must not mutate the packet, must clone it before passing
  it to a carrier that mutates payloads, and must release the retained reference on every path.
  Evidence: `IDeliveryManager.cs`, `DeliveryManager.cs`, `DeliveryDispatcher.cs`.
- `UnionDataList.Clone(ICollectablePool)` performs a shallow element clone whose byte arrays are
  reference-counted, and is the clone used by `DeliveryTask.Init`. Evidence:
  `Pontifex/Utils/DeliveryManager/DeliveryDispatcher.cs` and `UnionDataList.cs`.
- `DeliverySorter(DeliveryId startId)` currently assigns `_id = startId.Next` and overwrites it on
  the first push; `DeliverySorterTests.FirstPush_SetsExpectedId` pins that behaviour. Anchored mode
  assigns `_id = startId` and does not overwrite it. `DeliveryManager._nextId` starts at
  `DeliveryId.Zero.Next` (`1`), and `DeliverySortingManager` passes `DeliveryId.Zero.Next` to the
  sorter, so the anchored base is `1`. Evidence:
  `Pontifex/Utils/DeliveryManager/Sorting/DeliverySorter.cs`,
  `DeliverySortingManager.cs`, `DeliveryManager.cs`, and
  `Tests/Pontifex.Tests/DeliveryManager/Tests/DeliverySorterTests.cs`.
- `IRRUnreliableClientTransport.Request` consumes the payload on every non-throwing return except
  `InvalidMessage`, where the buffer remains with the caller. Evidence: `RR/Specification.md`
  section 11 and `RRUnreliableClientTransport.Request`.
- `RRRequestHandler.IsBound` is `internal` and visible to the converter because both live in
  `Pontifex`. Evidence: `Pontifex/Implementations/RR/RRRequestHandler.cs`.
- `RRUnreliableResponse` is internal to `Pontifex`, exposes a public `Close()`, and the converter
  may cast the `IRRUnreliableResponse` it receives to close a held or abandoned handle. Evidence:
  `Pontifex/Implementations/RR/Unreliable/RRUnreliableResponse.cs`.
- `ITransport.Start` requires an `Action<StopReason>` callback. The raw converters use
  `reason => { if (IsStarted) Stop(reason); }`. Evidence: `ITransport.cs` and
  `RawUnreliableToRawReliableClient.cs`.
- `AnyTransport.Stop(StopReason?)` performs a normal terminal transition and leaves `IsValid` true;
  `AnyTransport.Fail(StopReason, string)` invalidates the transport and wraps the cause in a
  `ChainFail`, whose `Reason` is the original `StopReason`. Evidence:
  `Pontifex/Implementations/AnyTransport.cs` and `Pontifex/Abstractions/StopReason/StopReasons.cs`.
- The link's `onUserFrame` callback takes ownership of the frame and must release it on every path;
  the link does not release it after the callback. The link's `dmPackets.Put` consumes the clone on
  every return. Evidence: the outer reliable core releases every inbound frame on every path;
  `DeliveryManager` transfers the clone to the consumer.
- `RRReliableClientTransport.PumpGateForTests` and `ScheduledTerminalCount` are internal test seams
  available to the suite. Evidence: `Pontifex/Implementations/RR/Reliable/RRReliableClientTransport.cs`.
- `Tests/Pontifex.Factory.Tests` can see `Pontifex` internals. Evidence: the `InternalsVisibleTo`
  entry in `Pontifex/Pontifex.csproj`.
- `Tests/Pontifex.Transport.Direct.Tests` can see both `Pontifex` and `Pontifex.Transport.Direct`
  internals. Evidence: the `InternalsVisibleTo` entries in both project files.
- `dotnet build Pontifex.sln` succeeds on the machine with SDK 10.0.102. The solution has
  pre-existing warnings; the Stage 1 baseline is the sole authority for which projects may warn
  and for the comparison in later stages. Evidence: a baseline build was run before the plan was
  written.

## Prerequisites

- Git branch `pontifex-2.0-features/RRUnreliable2RRReliable` checked out.
- .NET SDK 10.0.102 or later, matching the existing solution.
- No uncommitted changes outside `plan.md` before execution starts.
- The `plan.md` audit loop has completed with `Plan is implementation ready`.

## Stages

### Stage 1 — Freeze the segment protocol, constants, and size math

**Objective.** The physical segment contract, handshake, constants, and size formulas are fixed and
unit-tested before any transport or link code exists.

**Inputs.** Clean branch; baseline build green.

**Actions.**

1. Capture the pre-change baseline **before any file is added or edited**: run
   `dotnet build Pontifex.sln -v minimal` on the clean tree and record the per-project warning
   counts and the full warning list, then run `dotnet test Pontifex.sln` and record the pass/fail
   result. These two records are the baseline against which later stages compare; record them in
   the Stage 1 completion report returned to the orchestrator and reproduce them in the executor's
   final Phase 5 report. Do not change any test.
2. Create `Pontifex/Converters/RRUnreliable/Link/RRConverterProtocol.cs` in namespace
   `Pontifex.Converters` with:
   - `internal enum RRConverterControlKind : byte { HandshakeRequest = 0,
     HandshakeAccepted = 1, HandshakeReject = 2, Poll = 3 }`;
   - `internal static class RRConverterProtocol` with:
     `Version = 1`, `Name = "rr-converter"`,
     `MaxBatchMessageCount = RRUnreliableFrame.MaxMessageCount`,
     `HandshakeRetryMilliseconds = 250`, `HandshakeTimeoutMilliseconds = 10000`,
     `MaxHoldMilliseconds = 5000`, `PumpPeriodMilliseconds = 10`,
     `HoldCheckPeriodMilliseconds = 10`, `SessionIdleTimeoutMilliseconds = 60000`,
     `MaxInFlightDataSegments = 4`, `HandlerPoolCapacity = 32`,
     `SendQueueCapacity = 1024`, `InboundQueueCapacity = 1024`,
     `OutboxCapacity = 1024`, `DmOutputQueueCapacity = 4096`,
     `MaxOutstandingChunks = 512`, `DmDispatcherCapacity = 5000`,
     `DmDeduplicatorCapacity = 1024`,
     `DeliveryRetryTimeoutMilliseconds = 30000`,
     `DeliveryRetryBaseIntervalMilliseconds = 100`;
   - `DmMessageMaxByteSize(int innerMessageMaxByteSize)` returning
     `innerMessageMaxByteSize - 5` and throwing below 64 (the minimum supported inner maximum).
     The DM multi-chunk wire packet is `fixed headers + array-length varint + chunk`; the fixed
     headers plus the list-count varint are 14 bytes, so a chunk of `messageMax - 14` emits
     `messageMax + varint` bytes. The `-5` reservation covers the largest array-length varint and
     the count-prefix growth. DM packets' first element is a `Bool` and they are sent as-is;
   - `OuterMessageMaxByteSize(int innerMessageMaxByteSize)` implementing
     `multiChunkMax = DmMessageMaxByteSize(inner) - 10 - 4`,
     `dmDeliveryMax = multiChunkMax * 255`, and
     `outer = dmDeliveryMax - RRReliableFrame.MaxOverheadBytes - 1`; throw
     `ArgumentOutOfRangeException` when the result is below 1;
   - `HoldMilliseconds(int clientRequestTtlMs, int serverResponseTtlMs)` returning
     `Math.Max(1, Math.Min(MaxHoldMilliseconds, Math.Min(clientRequestTtlMs,
     serverResponseTtlMs) / 2))`; throw only when either TTL is non-positive;
   - `bool IsDmPacket(UnionDataList frame)` returning `true` when the first element exists and is
     `UnionDataType.Bool`;
   - `BuildHandshakeRequest(ICollectablePool pool, int outerMessageMax, int requestTtlMs)`,
     `BuildHandshakeAccepted(ICollectablePool pool, int outerMessageMax)`,
     `BuildHandshakeReject(ICollectablePool pool, string? text)`, and
     `BuildPoll(ICollectablePool pool)` returning collectable `UnionDataList` instances from the
     supplied pool, so the transport's tracking pool sees every control frame;
   - `TryParseControl(UnionDataList frame, out RRConverterControlKind kind, out short version,
     out string name)` parses only the common prefix and does not consume the kind payload;
   - `TryParseHandshakeRequest(frame, out int outerMax, out int requestTtlMs)`,
     `TryParseHandshakeAccepted(frame, out int outerMax)`,
     `TryParseHandshakeReject(frame, out string? text)`, and `TryParsePoll(frame)` each parse their
     own payload after the common prefix. The parsers validate only element count, element types,
     and the text element; they **do not** reject a foreign version or name. The client compares
     the echoed version and name after a successful request, accepted, or reject parse.
   Layout: a physical payload is either a DM packet, whose first element is a `Bool`, or a control
   frame, whose first element is a `Short` version. A control frame is
   `[short version, array name, byte kind, ...]`. Request adds `int outerMax` and `int requestTtlMs`;
   accepted adds `int outerMax`; reject adds `array text?`; poll adds nothing. Encode names as UTF-8
   `MultiRefByteArray`. Do not modify `Pontifex/Converters/RawUnreliable/ConverterHandshake.cs`.
3. Create the main suite `Tests/Pontifex.Factory.Tests/RRConverter/` with `README.md` declaring a
   **Test Suit**, the root subject `RRUnreliableToRRReliableConverter` plus the tightly coupled
   internals (`RRConverterProtocol`, `RRConverterLink`, the client and server wrappers), one root
   layer, the layer table, directory layout, categories `Factory.RRConverter`,
   `Factory.RRConverter.Allocation`, and `Factory.RRConverter.Integration`, run and filter
   commands, how to add tests, out-of-scope list, and a link to `Tests/RULES.md`. The
   `Tests/Probes/` and `Tests/Integration/` groups are recorded under `Coverage.md ## Planned`
   until the stages that create them add them to the README layout. Include the rationale, the current
   contract references, layer naming, and a link to `Coverage.md` required by README-02, README-05,
   README-07, and README-10. Create `Coverage.md` with the covered-tests table, `## Planned`, and
   `## Deferred by design`.
4. Add `Tests/Pontifex.Factory.Tests/RRConverter/Tests/RRConverterProtocolTests.cs` with fixture
   `RRConverterProtocolTests` and `[Category("Factory.RRConverter")]`. Cover:
   - DM/control discrimination by the first element type;
   - each control envelope round-trip, including a null reject text;
   - `BuildHandshakeRequest` and `BuildHandshakeAccepted` throw `ArgumentOutOfRangeException` for
     a non-positive maximum or request TTL; the parsers do not validate the numeric values;
   - malformed element counts, wrong element types, and a foreign version and name parsed
     successfully and compared by the caller;
   - `OuterMessageMaxByteSize` plus `RRReliableFrame.MaxOverheadBytes` plus one is at most the
     `DeliveryManager.DeliveryMaxByteSize` of a DM built with `DmMessageMaxByteSize(innerMax)`;
     construct a frame whose `GetDataSize()` equals `dm.DeliveryMaxByteSize`, assert the DM accepts
     it, and assert `GetDataSize() == DeliveryMaxByteSize + 1` returns `MessageTooBig`;
   - build a DM with `DmMessageMaxByteSize(innerMax)`, schedule a frame that produces a full
     multi-chunk chunk and a frame at the single-chunk limit, run a real `ProcessOutgoing`, and
     assert every emitted packet has `GetDataSize() <= innerMax`;
   - hold values below, at, and above the 5000 ms cap, including a 200 ms TTL where the hold is
     100 ms, no throw for a 1 ms TTL, and `ArgumentOutOfRangeException` for a non-positive TTL;
   - `DmMessageMaxByteSize` throws below 64 and `OuterMessageMaxByteSize` throws when its result is
     below 1;
   - the handshake retry and timeout constants are positive and ordered;
   - `OuterMessageMaxByteSize` below 1 throws.
   Record every test in `Coverage.md`.
**Verification.**

- `dotnet build Pontifex/Pontifex.csproj -v minimal` succeeds with 0 warnings.
- `dotnet build Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj -v minimal` succeeds.
- `dotnet build Pontifex.sln -v minimal` succeeds; its warning counts and warning list are recorded.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter&TestCategory!=Factory.RRConverter.Allocation&TestCategory!=Factory.RRConverter.Integration" --logger "console;verbosity=detailed"` passes.
- The same filter's run output reports `Total tests: N` with `N >= 1`, contains no `No test matches`
  line, and names the `RRConverterProtocolTests` methods.
- `dotnet test Pontifex.sln` runs to completion and its result is recorded.

**Definition of done.** The protocol compiles, its tests pass, every constant used by later stages is
defined, the size boundary is proven at the DM maximum, both baseline records (build warnings and
test result) exist, and the suite `README.md` and `Coverage.md` exist and satisfy `Tests/RULES.md`
CHECK-01 through CHECK-12.

**Risks / notes.** DM and control payloads are distinguished by the first element type; a payload
with any other first element is malformed. `RRReliableFrame.MaxOverheadBytes` is internal; the
converter is in the same assembly. Do not duplicate `RRUnreliableFrame` constants.

### Stage 2 — Implement the delivery link core

**Objective.** A transport-independent, pump-thread-confined link turns queued outer frames into
ordered, deduplicated, retransmitted DM packets and delivers ordered user frames. Its idle pump path
is covered by the allocation probes in Stage 7.

**Inputs.** Stage 1 constants.

**Actions.**

1. Create `Pontifex/Converters/RRUnreliable/Link/RRConverterLink.cs` with
   `internal enum RRConverterLinkStatus { Ok, Failed }` and
   `internal sealed class RRConverterLink`:
   - constructor `(IMemoryRental memory, ILogger logger, int dmMessageMaxByteSize,
     Action<UnionDataList> onUserFrame)`; construct
     `DeliveryManager(dmMessageMaxByteSize, memory.ByteArraysPool, memory.CollectablePool)`,
     `DeliverySortingManager(dm, anchorToStartId: true)`, and
     `RetryDeliveryScheduler(TimeSpan.FromMilliseconds(RRConverterProtocol.DeliveryRetryTimeoutMilliseconds),
     RRConverterProtocol.DeliveryRetryBaseIntervalMilliseconds)`;
   - `int DeliveryMaxByteSize => _dm.DeliveryMaxByteSize`;
   - `SendResult Enqueue(UnionDataList frame)`: a thread-safe, bounded
     `Queue<UnionDataList>` (`RRConverterProtocol.SendQueueCapacity`) guarded by one lock. On
     `Ok` the link owns the frame. On `BufferOverflow` the link takes no ownership: the caller
     retains the frame and either retries it or releases it. Once `Clear()` has run or `Pump` has
     returned `Failed`, `Enqueue` returns `Error` and takes no ownership, so a send racing a stop
     is released by the wrapper. `Clear()` releases only frames the link owns; the wrapper must not
     drain or release the link's send queue separately;
   - `void ProcessIncoming(UnionDataList dmPacket)`: pump-thread only; call `_dm.ProcessIncoming`;
     a malformed packet is logged and dropped, never a link failure; the sorter delivers complete
     user frames through `onUserFrame` on this thread. `onUserFrame` takes ownership and must
     release the frame on every path; the link does not touch it after the callback returns;
   - track outstanding dispatcher chunks. Compute `singleMax = dmMessageMax - 10` and
     `multiMax = dmMessageMax - 14`; estimate a frame's chunks as `1` when its `GetDataSize()` is at
     most `singleMax`, otherwise `min(255, ceil(size / multiMax))`. Keep a pre-sized
     `ushort[]` indexed by `DeliveryId.Id` (65536 entries, allocated once per link) for the chunk
     count and an `_outstandingChunks` counter updated on `ScheduleDelivery`, `Delivered`, and
     `FailedToDeliver`. Before scheduling a frame, if
     `_outstandingChunks + estimate > MaxOutstandingChunks`, stop draining and leave the frame
     queued for the next pump. `MaxOutstandingChunks` is below both `DmDispatcherCapacity` and
     `DmDeduplicatorCapacity` (512 < 1024), so neither the dispatcher nor the receiver's
     deduplicator window overflows. A `FailedToDeliver` is a per-delivery failure: log it, decrement
     the outstanding-chunk count, and let the outer request/response TTL report the outcome; it
     does **not** fail the link. Only a `FailedToSort`, a dispatcher failure, or a non-`Ok`
     `ScheduleDelivery` is a permanent link failure. A rejected `dmPackets.Put` is the caller's
     failure: the clone is already consumed by the consumer and the DM retransmits; it is not a
     link failure;
   - `RRConverterLinkStatus Pump(DateTime nowUtc, IConsumer<UnionDataList> dmPackets)`:
     pump-thread only; drain queued frames into `_dm.ScheduleDelivery` (the DM releases them on
     every return; a non-`Ok` result is a permanent link failure because the frame is already
     released), call `_dm.ProcessOutgoing` with a link-owned reusable consumer. For every emitted
     packet the consumer clones it with `packet.Clone(memory.CollectablePool)`, releases the DM's
     retained reference, and forwards the clone to `dmPackets`. `dmPackets.Put` consumes the clone
     on every return. The clone is the only converter-owned allocation on the emission path.
     Subscribe to `_dm.FailedToDeliver` and `_sorting.FailedToSort`; `FailedToDeliver` only
     increments `DeliveryFailureCountForTests` and decrements the outstanding-chunk count, while
     `FailedToSort` sets the failure flag. Return `Failed` after a permanent sorter, dispatcher, or
     schedule failure;
   - `void Clear()`: release the queued frames, clear the sorter and DM, and mark the link cleared;
   - `internal int QueuedFrameCountForTests`, `internal bool IsFailedForTests`,
     `internal int OutstandingChunksForTests`, and `internal int DeliveryFailureCountForTests`;
     no other test seams.
   `DeliveryManager.ProcessIncoming`, `ProcessOutgoing`, and `ScheduleDelivery` are all called from
   `Pump`/`ProcessIncoming`, i.e. one thread. `onUserFrame` is invoked on that thread and must not
   block or call back into the link.
2. Add the optional anchored mode: `DeliverySorter<TParcel>` gets
   `bool anchorToStartId = false`; when true, the constructor sets `_id = startId` (not
   `startId.Next`) and the first push does not overwrite it. `DeliverySortingManager` gets the same
   optional parameter and passes `DeliveryId.Zero.Next` to the sorter, so the anchored base is `1`.
   The default preserves every existing caller. Update
   `Pontifex/Utils/DeliveryManager/how-it-works.md` to document the anchored mode alongside the
   first-push behaviour. Add one anchored test to
   `Tests/Pontifex.Tests/DeliveryManager/Tests/DeliverySorterTests.cs` (constructor with
   `DeliveryId.Zero.Next`, id `1` accepted first, a later id held until `1` arrives, an older id
   after the base rejected) and one manager-level or link-level test that the DM's first delivery
   id `1` is accepted. Record both in their suites' `Coverage.md`.
3. No `ConcurrentQueue`, no per-pump lists, no lambdas: use a pre-sized `Queue<UnionDataList>` and
   two reusable `IConsumer<UnionDataList>` adapter instances stored as fields.
4. Create `Tests/Pontifex.Factory.Tests/RRConverter/Harness/LinkPairHarness.cs`: two
   `RRConverterLink` instances plus methods to pump one side into the other, drop the next packet,
   duplicate the next packet, deliver out of order, and advance a manual clock. Add a recording
   `IConsumer<UnionDataList>` harness type.
5. Add `Tests/Pontifex.Factory.Tests/RRConverter/Tests/RRConverterLinkTests.cs` with fixture
   `RRConverterLinkTests` and `[Category("Factory.RRConverter")]`. Cover:
   - single-frame delivery and ordered delivery of two frames;
   - the first frame is dropped and the second arrives first: the sorter holds it until the first
     is retransmitted, then delivers both in order without `FailedToSort` (anchored mode);
   - retransmission after a dropped packet when the clock advances past the retry delay. The harness
     delivery consumer prepends one dummy element to every received packet, simulating the carrier's
     in-place framing, and the test asserts that the second emission still contains exactly one DM
     packet with the original contents (the clone protects the DM buffer);
   - duplicate suppression when the same DM packet is delivered twice;
   - out-of-order delivery held until the gap is filled;
   - fragmentation and reassembly of a frame larger than the DM single-chunk limit;
   - a burst larger than `MaxOutstandingChunks` defers scheduling;
     `OutstandingChunksForTests` stays at or below the cap and `DeliveryFailureCountForTests` does
     not grow; a gap larger than `DmDeduplicatorCapacity` is not produced because the cap is 512;
     a `FailedToDeliver` does not fail the link, while a `FailedToSort` does;
   - a dropped packet retried until the retry budget is exhausted increments
     `DeliveryFailureCountForTests` and the link stays `Ok`; an id older than the expected base
     reports `Failed`, while a missing id is held normally;
   - a frame larger than the DM maximum makes `Pump` return `Failed` and sets `IsFailedForTests`;
   - `Clear()` followed by `Enqueue` returns `Error`, takes no ownership, and the caller releases
     the frame exactly once; the same holds after `Pump` returns `Failed`;
   - malformed DM packet dropped, followed by a valid packet that is still delivered;
   - a frame of exactly `OuterMessageMaxByteSize` is enqueued and delivered;
   - `Enqueue` on a full queue returns `BufferOverflow`, leaves the frame owned by the caller, and
     releasing it returns it to a tracking pool exactly once;
   - `Clear` releases every queued frame exactly once, checked with a tracking `IMemoryRental`, and
     prevents delivery.
   Record every test in `Coverage.md`.
6. Update both suites' `Coverage.md` and add the `RRConverterLink` contract link to `README.md`.

**Verification.**

- `dotnet build Pontifex/Pontifex.csproj -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter&TestCategory!=Factory.RRConverter.Allocation&TestCategory!=Factory.RRConverter.Integration" --logger "console;verbosity=detailed"` passes.
- The same filter's run output reports `Total tests: N` with `N >= 1`, contains no `No test matches`
  line, and names the `RRConverterLinkTests` methods.
- `dotnet test Tests/Pontifex.Tests/Pontifex.Tests.csproj --filter "TestCategory=DeliveryManager" --logger "console;verbosity=detailed"` passes and names the anchored sorter test.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.Converters" --logger "console;verbosity=detailed"` passes and names the raw converter tests.

**Definition of done.** The link alone proves ordered, lossless, duplicate-free delivery, drops
malformed packets without failing, reports permanent failure, and preserves the DM retransmission
buffer across emissions.

**Risks / notes.** `DeliverySortingManager` fires `Received` inside `DeliveryManager.ProcessIncoming`;
because that is already the pump thread, `onUserFrame` can be called directly. A permanent sorter
failure makes all later frames undeliverable; it must surface as `Failed` on the next `Pump`.

### Stage 3 — Implement the client converter transport and its long poll

**Objective.** The client wrapper presents `IRRReliableClientTransport` by driving one long poll and
a bounded data pipeline over the inner `RRUnreliable` client from one pump thread.

**Inputs.** Stage 2 link.

**Actions.**

1. Create `Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableClient.cs` with
   `internal sealed class RRUnreliableToRRReliableClient : RRReliableClientTransport`:
   - constructor `(IRRUnreliableClientTransport inner, IMemoryRental? memoryOverride,
     ILogger? loggerOverride, ITimerFactory? timerFactory, IDateTimeProvider? timeProvider,
     bool startPumpThread = true,
     int handlerPoolCapacity = RRConverterProtocol.HandlerPoolCapacity,
     Action<Action>? deferTerminal = null)` passing
     `inner.Name`, `inner.ServerEndPoint`, `inner.RequestTtl`,
     `loggerOverride ?? inner.Log`, `memoryOverride ?? inner.Memory`, and `timerFactory` to the
     base; set `deferTerminal ??= work => ThreadPool.QueueUserWorkItem(_ => work());`; store
     `timeProvider ?? UtcNowDateTimeProvider.Instance`; construct the link with
     `RRConverterProtocol.DmMessageMaxByteSize(inner.MessageMaxByteSize)`;
   - `public override int MessageMaxByteSize => RRConverterProtocol.OuterMessageMaxByteSize(inner.MessageMaxByteSize)`;
   - `protected override bool StartCarrier()`: call
     `inner.Start(reason => deferTerminal(() => { if (IsStarted && !_stopping)
     Fail(reason, "inner transport stopped"); }))`; the deferral avoids running the outer stop
     under the inner lifecycle lock and is inline in tests; if it returns `false`, return `false`;
     then start the pump thread unless `startPumpThread` is false; then enqueue the handshake
     request and signal the pump; return `true`;
   - `protected override void StopCarrier(StopReason reason)`: set a stopping flag; stop the inner
     first so no more carrier callbacks can arrive; signal the pump and wait for its exit with a
     bounded wait (`TimeSpan.FromSeconds(3)`), never an unbounded join, unless the current thread is
     the pump thread. The pump's `finally` block owns the DM-touching teardown: it calls
     `link.Clear()`, releases the pre-handshake, inbound, and **DM output** queues under their
     locks, clears the handler pool, and signals its exit. If the pump did not exit within the
     bound, `StopCarrier` logs and abandons the link and queues without touching them; this bounded
     teardown leak is documented in the specification. In manual-pump mode
     (`startPumpThread: false`) there is no pump exit to run the `finally`, so `StopCarrier`
     performs the same `DisposeLinkAndQueues()` body synchronously on the calling thread after the
     inner stop; the body is idempotent. `PumpForTests()` also runs `DisposeLinkAndQueues()` when
     `_stopping` is set, so a test can drive the teardown explicitly. The stopping thread never
     calls `link.Clear()` or any other `DeliveryManager` method in threaded mode;
   - `protected override SendResult SendFrame(UnionDataList frame)`: if not running, release the
     frame and return the appropriate `NotConnected`/`Error`; before handshake acceptance enqueue to
     the lock-protected pre-handshake queue (`SendQueueCapacity`, `BufferOverflow` on full; a frame
     older than `inner.RequestTtl` is released and never sent); after acceptance call
     `link.Enqueue`; return the link's result; on a non-`Ok` result the wrapper releases the frame;
   - pump thread: `AutoResetEvent` with a timed wait of `PumpPeriodMilliseconds`; each iteration
     swaps and drains the lock-protected inbound queue. For each payload, call
     `link.ProcessIncoming(payload)` when `RRConverterProtocol.IsDmPacket(payload)` is true (the DM
     releases it); otherwise parse and handle it as a control frame and release the frame after
     parsing. If any `inner.Request` returns `InvalidMessage`, the wrapper still owns the payload and
     releases it. Then drain the pre-handshake
     queue into the link after acceptance (if `link.Enqueue` returns `BufferOverflow`, leave the head
     frame queued and retry next iteration), pump the link into a pre-sized DM output queue, send
     `Data` segments for queued DM packets up to
     `MaxInFlightDataSegments`, ensures exactly one `Poll` segment is outstanding, checks the
     handshake retry/deadline and the poll watchdog, reclaims handlers whose `IsBound` is false,
     and records a terminal reason on `RRConverterLinkStatus.Failed`. The pump never calls
     `Stop`; when `_stopping` is set it exits without a terminal action (the base `Stop` drives
     the stop), and on a terminal failure it uses
     `new TextFail(Name, "converter link failed")` as the cause and queues
     `Fail(reason, "converter failure")` through `deferTerminal` (default
     `ThreadPool.QueueUserWorkItem`; tests pass `work => work()` for an inline deterministic
     action); the deferred action re-checks `IsStarted && !_stopping` so a stop that won the race
     stays a normal stop. The pump records the terminal reason, finishes or abandons the current
     iteration, and only then invokes `deferTerminal`; it does not touch the link afterwards.
     `PumpForTests()` returns immediately after invoking `deferTerminal`;
   - handshake: use one dedicated `LinkRequestHandler` (`_handshakeHandler`) and one dedicated poll
     handler (`_pollHandler`), so neither consumes a data-pool slot; keep at most one handshake
     segment in flight; on retry call `Cancel()` on the previous handler, wait a bounded number of
     pump iterations (at most `inner.RequestTtl`) until `IsBound` is false, then send again or defer
     to a later iteration; a non-`Ok` handshake send is retried on the next pump iteration; retry
     every `HandshakeRetryMilliseconds`; the effective timeout is
     `Math.Min(HandshakeTimeoutMilliseconds, inner.RequestTtl.TotalMilliseconds)`; on expiry record
     `new TimeOut(Name)`. After every successful request, accepted, or reject parse, compare the
     echoed `version` and `name`; a mismatch records `new ProtocolMismatch(Name, text)`. On a
     reject with matching version and name record `new HandshakeRejected(Name, text)`; on an
     accepted frame whose `outerMax` differs from this transport's `MessageMaxByteSize` record
     `new HandshakeRejected(Name, "capacity mismatch")`. After acceptance, a duplicate
     `HandshakeAccepted` with matching version, name, and maximum is a no-op, and a
     `HandshakeReject` is ignored; only the pre-acceptance path validates or terminates;
   - segment handlers: a fixed pool of
     `LinkRequestHandler : RRRequestHandler, IRRUnreliableRequestHandler` instances
     (`handlerPoolCapacity`), one per in-flight segment; `Response` checks the stopping flag under
     the inbound-queue lock, releases the payload immediately when stopping, and otherwise appends
     it to the queue (`InboundQueueCapacity`; on overflow release and log) and marks the segment
     complete; it never recycles itself. The pump reclaims any handler whose `IsBound` is false,
     whether or not a response arrived, after calling `Cancel()` on an abandoned segment. When no
     handler is free, the pump defers sending new segments; it never allocates a handler or throws.
     The test seam passes `handlerPoolCapacity: 1` to exercise exhaustion deterministically;
   - the poll watchdog cancels `_pollHandler`, waits a bounded number of pump iterations (at most
     `inner.RequestTtl`) for it to unbind, and sends a new poll after `inner.RequestTtl` without a
     response; if the send is non-`Ok`, the outstanding-poll flag is cleared and the next iteration
     retries;
   - a data segment whose inner request is lost is reclaimed after `inner.RequestTtl`; the DM
     retransmits its packet in a new segment;
   - `internal void PumpForTests()` runs one pump iteration synchronously and sets
     `PumpThreadIdForTests` to the calling thread;
   - `internal int PumpThreadIdForTests { get; }` is set when the pump thread starts or, in manual
     mode, when `PumpForTests` runs;
   - `internal int InFlightSegmentCountForTests`, `internal int OutstandingPollCountForTests`, and
     `internal bool HandshakeAcceptedForTests` expose only what tests must observe.
2. Create `Tests/Pontifex.Factory.Tests/RRConverter/Harness/FakeRRUnreliableNetwork.cs` with:
   - `FakeRRUnreliableClient : RRUnreliableClientTransport` and
     `FakeRRUnreliableServer : RRUnreliableServerTransport` over a synchronous in-process carrier,
     supporting multiple clients against one server, with a fixed `MessageMaxByteSize = 256`;
   - `ManualDateTimeProvider` and the existing `Pontifex.Utils.ManualTimerFactory`, sharing one
     clock so inner TTL expiry, handshake retry, and hold deadlines agree;
   - configurable drop, duplicate, and reorder policies per direction; all sends deliver on the
     caller's thread; every outbound call (`inner.Request`, `IRRUnreliableResponse.Response`,
     `SetMessageCount`) records `Environment.CurrentManagedThreadId`, and the tests assert those
     calls run on the wrapper's pump thread. The inbound `Response` callback only enqueues and may
     run on the carrier thread;
   - `ScriptedConverterServer : IRRUnreliableServerHandler` that parses the link protocol, answers
     `HandshakeRequest`, answers `Data` with a `Poll` keepalive, and holds a `Poll` until the test
     releases it; it owns an `RRConverterLink` so tests can inject downlink frames;
   - `RecordingRRReliableHandlers.cs` with recording `IRRReliableRequestHandler` and
     `IRRReliableServerHandler` doubles (the client handler derives from `RRRequestHandler`) and a
     recording `IRRUnreliableRequestHandler` for the scripted peer;
   - `TrackingMemoryRental.cs` with `Acquired`/`Released` counters and a self-test asserting
     `Acquired - Released == live`; thread it through `memoryOverride` in the ownership tests. Add
     both files to the harness listing in `README.md`.
3. Add `Tests/Pontifex.Factory.Tests/RRConverter/Tests/RRUnreliableToRRReliableClientTests.cs` with
   fixture `RRUnreliableToRRReliableClientTests` and `[Category("Factory.RRConverter")]`. The
   fixture constructs the wrapper with `startPumpThread: false`, `handlerPoolCapacity: 1` where the
   exhaustion case needs it, and `deferTerminal: work => work()` so a terminal failure runs inline
   on the test thread after `PumpForTests()`. Cover:
   - handshake accepted before any outer frame; no outer callback before acceptance;
   - handshake retry after a lost request at exactly one retry interval, and repeated handshake
     loss for several intervals still reaches acceptance before the timeout without throwing;
   - handshake timeout at exactly the deadline stops with a `ChainFail` whose `Reason` is `TimeOut`
     and leaves `IsValid == false`; a link failure stops with a `ChainFail` whose `Reason` is
     `TextFail`;
   - version/name mismatch stops with a `ChainFail` whose `Reason` is `ProtocolMismatch`; maximum
     mismatch stops with a `ChainFail` whose `Reason` is `HandshakeRejected`;
   - a duplicated accepted response after acceptance is ignored and does not stop the transport;
   - a request issued before acceptance is drained from the pre-handshake queue and delivered in
     FIFO order;
   - a pre-handshake request older than `inner.RequestTtl` is released and never reaches the server;
   - one request frame is sent once after `Request` returns `Ok`;
   - a downlink response is delivered to the outer handler in order; use
     `PumpGateForTests` and bounded events to observe callbacks deterministically;
   - a production-pump affinity case (`startPumpThread: true`) asserts every outbound
     `inner.Request` thread id equals `PumpThreadIdForTests` and differs from the test thread; the
     server-side `Response`/`SetMessageCount` affinity is asserted by the Stage 4 server test;
   - a lost poll is replaced after the watchdog deadline by cancelling the old handler;
   - a held poll timeout produces a keepalive and a replacement poll;
   - `OutstandingPollCountForTests` never exceeds one across idle, active, and loss scenarios;
   - a dropped data segment, a rejected data segment, and repeated data loss all recover through
     handler reclamation and DM retransmission; `InFlightSegmentCountForTests` never exceeds
     `MaxInFlightDataSegments`;
   - a full pre-handshake queue returns `BufferOverflow`, releases the frame, and does not throw;
   - an inbound-queue overflow releases the payload and keeps the link running;
   - handler-pool exhaustion (constructed with `handlerPoolCapacity: 1`) defers new segments and
     never throws or allocates a handler;
   - an inbound `Poll` keepalive is ignored and completes its owning segment;
   - stop schedules `Finish(Failed)` before `onStopped`, stops the inner first, and releases every
     queued frame including the DM output queue, checked with a tracking `IMemoryRental`; after
     `Stop`, call `PumpForTests()` once to run the manual-mode teardown before asserting release;
   - an inner stop invalidates the outer transport and invokes `onStopped`;
   - a recording `deferTerminal: work => recorded.Add(work)` proves the inner stop does not run the
     terminal action synchronously; invoking the recorded action then runs `onStopped`, while the
     production default (thread-pool deferral) is exercised in the Direct test.
   Record every test in `Coverage.md`.
4. Update `Coverage.md` and add the client wrapper contract link to `README.md`.

**Verification.**

- `dotnet build Pontifex/Pontifex.csproj -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter&TestCategory!=Factory.RRConverter.Allocation&TestCategory!=Factory.RRConverter.Integration" --logger "console;verbosity=detailed"` passes.
- The same filter's run output reports `Total tests: N` with `N >= 1` and names the
  `RRUnreliableToRRReliableClientTests` methods.

**Definition of done.** The client wrapper accepts reliable requests, performs the handshake,
maintains the long poll, delivers downlink frames, recovers from lost and rejected segments, and
stops or fails according to the reliable contract without leaking queued payloads or throwing from
the pump.

**Risks / notes.** The inner transport may invoke `Response` synchronously inside `Request` before it
returns; the handler only enqueues, so this is safe. Never recycle a handler from `Response`: the
inner transport unbinds it after the callback returns. The pump thread is the only caller of
`link.Pump`/`ProcessIncoming`. A pre-handshake frame is abandoned at the inner request TTL, not
delivered late.

### Stage 4 — Implement the server converter transport

**Objective.** The server wrapper owns per-client sessions and long polls on one pump thread and
answers every incoming segment with a valid downlink batch.

**Inputs.** Stage 3 client wrapper and the fake network.

**Actions.**

1. Create `Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableServer.cs` with
   `internal sealed class RRUnreliableToRRReliableServer : RRReliableServerTransport`:
   - constructor `(IRRUnreliableServerTransport inner, IMemoryRental? memoryOverride,
     ILogger? loggerOverride, ITimerFactory? timerFactory, IDateTimeProvider? timeProvider,
     bool startPumpThread = true, Action<Action>? deferTerminal = null)` passing `inner.Name`,
     `inner.ResponseTtl`, the logger/memory, and `timerFactory` to the base; set
     `deferTerminal ??= work => ThreadPool.QueueUserWorkItem(_ => work());`; store the clock; create
     the session registry. Each session stores the `requestTtlMs` from the accepted handshake and
     uses it for `HoldMilliseconds`;
   - `public override int MessageMaxByteSize => RRConverterProtocol.OuterMessageMaxByteSize(inner.MessageMaxByteSize)`;
   - `protected override bool StartCarrier()`: `StartDispatch()`; `inner.Init(linkHandler)`;
     `inner.Start(reason => deferTerminal(() => { if (IsStarted && !_stopping)
     Fail(reason, "inner transport stopped"); }))`; the deferral avoids running the outer stop
     under the inner lifecycle lock and is inline in tests; if any step fails, stop dispatch and
     return `false`; then start the pump thread unless `startPumpThread` is false;
   - `protected override void StopCarrier(StopReason reason)`: set a stopping flag; stop the inner
     first; signal the pump and wait for its exit with a bounded wait
     (`TimeSpan.FromSeconds(3)`), never an unbounded join, unless the current thread is the pump
     thread. The pump's `finally` block owns the DM-touching teardown: it removes and disposes
     every session (releasing its inbox, uplink, and downlink queues, closing or abandoning its
     held handle, and closing every unprocessed inbox response handle), releases the
     pending-handshake queue, calls `OnSessionClosed` for each session, and signals its exit. In
     manual-pump mode (`startPumpThread: false`) `StopCarrier` performs the same idempotent
     `DisposeSessionsAndQueues()` body synchronously on the calling thread after the inner stop, and
     `PumpForTests()` runs it when `_stopping` is set. If a threaded pump did not exit within the
     bound, `StopCarrier` logs and abandons the state without touching it; this bounded teardown
     leak is documented in the specification. `StopDispatch()` runs after the wait;
   - `protected override SendResult SendFrame(IEndPoint destination, UnionDataList frame)`:
     resolve the session under the registry lock; enqueue the frame into the session's **uplink**
     queue (`OutboxCapacity`), signal the pump, and return `Ok` or `BufferOverflow`. On every
     non-`Ok` path release the frame; on `Ok` the queue owns it. Return `Error` and a released
     frame when the session is gone;
   - `linkHandler.OnRequested(client, request, response)`: if the transport is stopping, release
     the request and return `false`. Otherwise parse the first element. A `Short` control frame is
     handled as follows: a handshake request is enqueued with the response handle into the
     **pending-handshake** queue (`InboundQueueCapacity`); a poll requires an existing session and
     is enqueued with the response handle, otherwise the request is released and `false` is
     returned; a malformed control releases the request and returns `false`. A `Bool` DM packet is
     enqueued with the response handle into an existing session; a missing session releases the
     request and returns `false`. If the target queue is full, release the request and return
     `false`. `OnRequested` never creates a session, never touches the `DeliveryManager`, and never
     builds a control frame;
   - server-side handshake validation, performed on the pump: parse the pending handshake; compare
     `version` then `name` then `outerMax` against this transport's values and validate
     `requestTtlMs > 0`. On failure send `HandshakeReject` with the fixed texts
     `"version mismatch"`, `"name mismatch"`, `"capacity mismatch"`, or `"invalid request ttl"`,
     release the request, close the response handle, and do not create a session. If a session
     already exists for the endpoint, answer `HandshakeAccepted` on the queued handle with the
     stored maximum, release the request, and do not create, replace, or remove the session;
     this handles a retry after a lost accepted response. Otherwise create the session and its link,
     send `HandshakeAccepted`, and store `requestTtlMs` in the session;
   - server pump thread: one `AutoResetEvent`, timed wait `HoldCheckPeriodMilliseconds`; each
     iteration drains the pending-handshake queue first (validate, reject, or create a session),
     copies session references into a reusable pre-sized list under the registry lock, then for
     each session **classifies** the drained inbox: a DM packet calls `link.ProcessIncoming`; a
     Data segment enqueues its response handle into a per-session pending-data-handle queue (one
     entry per Data segment, FIFO); a Poll is moved into the
     session's single held-poll slot, answering and releasing any previously held poll with a
     keepalive. It then drains the **uplink** queue into `link.Enqueue` (if it returns
     `BufferOverflow`, leave the head frame queued and retry next iteration), calls
     `link.Pump(now, downlinkConsumer)` into the **downlink** queue (`DmOutputQueueCapacity`;
     release and let the DM retry when full), and only after `link.Pump` produces the batch or
     keepalive according to the batch-routing rule; finally it checks the hold deadline and reaps
     sessions idle beyond `SessionIdleTimeoutMilliseconds`;
   - batch routing: a **Data** segment is always answered on its own response handle: send the
     available downlink batch, or one `Poll` keepalive when the downlink queue is empty. A **Poll**
     segment is answered immediately when the downlink queue is non-empty; otherwise it is held
     until data appears or the hold deadline fires. A held poll is never preferred over an incoming
     data segment's own handle;
   - downlink batch rule: each inner response message carries exactly one cloned DM packet; before
     the first send call `response.SetMessageCount(n)` where `n` is
     `1..RRConverterProtocol.MaxBatchMessageCount` and at most the current downlink queue count;
     if `SetMessageCount` throws because the handle closed or expired, abandon the handle and keep
     the packets queued; if a send returns non-`Ok`, stop, requeue only the **unsent remainder**
     into a per-session remainder queue (not back into the middle of the downlink `Queue<T>`) so
     order is preserved, and abandon the handle; a batch with no downlink work sends one `Poll`
     keepalive; close every pending-handshake response handle during teardown;
   - hold rule: at most one held poll per session; a new poll while one is held answers the old
     with a keepalive and replaces it; hold expiry sends a keepalive and releases the handle by
     casting to `RRUnreliableResponse` and calling `Close()` when possible, otherwise abandoning
     it to its TTL;
   - failure rule: `RRConverterLinkStatus.Failed` closes the affected converter session, removes it
     from the registry, disposes its inbox/uplink/downlink queues, link, and handle, and calls
     `OnSessionClosed(source)`; the other sessions keep running;
   - reaping calls `OnSessionClosed(source)` after removing and disposing the converter session;
   - `internal void PumpForTests()` runs one pump iteration synchronously and sets
     `PumpThreadIdForTests` to the calling thread;
   - `internal int PumpThreadIdForTests { get; }` is set when the pump thread starts or, in manual
     mode, when `PumpForTests` runs;
   - `internal int SessionCountForTests` exposes the registry count for the no-session assertions;
   - no per-segment timer, no per-session pump thread, no server-global mutable batch array: the
     pump thread owns one reusable batch array and reuses it for every session.
2. Add `Tests/Pontifex.Factory.Tests/RRConverter/Tests/Integration/RRUnreliableToRRReliableServerTests.cs`
   with fixture `RRUnreliableToRRReliableServerTests` and both
   `[Category("Factory.RRConverter")]` and `[Category("Factory.RRConverter.Integration")]`; these
   tests use the reused core's dispatch thread and are a declared integration facet. Cover:
   - server `Init`/`Start`/`Stop` lifecycle and failed start with no callbacks;
   - server handshake validation: wrong version, wrong name, capacity mismatch, invalid TTL, and a
     malformed control frame each produce a reject and no session (`SessionCountForTests == 0`);
   - a poll or DM packet without an existing session is rejected without creating one;
   - a poll after reaping is rejected without creating a session;
   - a repeated handshake for a live endpoint (a lost accepted response) is answered with
     `HandshakeAccepted`, leaves `SessionCountForTests == 1`, and a request on it still works;
   - two clients run interleaved in a production-pump fixture (`startPumpThread: true`); the fake
     network's recorded thread ids prove every server inner `Response`, `SetMessageCount`, and
     held-handle call equals `PumpThreadIdForTests` and differs from the test thread, while
     `OnRequested` runs on the carrier thread, differs from the pump thread, and only enqueues;
   - a full uplink queue returns `BufferOverflow` to the application's `Response`, releases the
     frame, and a later response after the queue drains returns `Ok`;
   - downlink batching uses `SetMessageCount` and delivers two ordered responses;
   - a data segment is answered on its own handle even while a poll is held;
   - several data segments drained in one iteration are each answered in FIFO order from the
     pending-data-handle queue, with none left until TTL;
   - a closed or expired handle is abandoned without losing queued packets;
   - duplicate DM packets produce one outer request;
   - two clients keep independent sessions and handlers;
   - a held poll sends an asynchronous response immediately without waiting for a new client
     segment;
   - hold expiry sends a keepalive and preserves the outbox;
   - a second poll replaces the first without leaking it;
   - idle session reaping closes the converter session and the outer handles through
     `OnSessionClosed`, and a later client from the same endpoint starts a fresh session;
   - a permanent link failure closes only the affected session;
   - a full inbox rejects the segment, releases the request, and the client retries;
   - a full downlink queue releases the overflow and the DM retries; the next segment delivers it;
   - a mid-batch non-`Ok` response requeues only the unsent remainder and releases each payload
     exactly once, checked with a tracking pool;
   - ownership: every inbound/outbound payload is released exactly once on success, drop, and stop
     paths, including an unprocessed inbox entry at stop, checked with a tracking `IMemoryRental`
     passed through `memoryOverride`;
   - an inner stop invalidates the outer transport and invokes `onStopped`.
   Record every test in `Coverage.md`.
3. Update `Coverage.md` and add the server wrapper contract link and the `Tests/Integration/` group
   to `README.md`.

**Verification.**

- `dotnet build Pontifex.sln -v minimal` succeeds without new warnings compared with the Stage 1
  baseline.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter&TestCategory!=Factory.RRConverter.Allocation&TestCategory!=Factory.RRConverter.Integration" --logger "console;verbosity=detailed"` passes.
- The main filter's run output reports `Total tests: N` with `N >= 1` and does not execute
  `RRUnreliableToRRReliableServerTests` methods.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter.Integration&TestCategory!=Factory.RRConverter.Allocation" --logger "console;verbosity=detailed"` passes.
- The integration filter's run output reports `Total tests: N` with `N >= 1` and names the
  `RRUnreliableToRRReliableServerTests` methods.

**Definition of done.** The server wrapper starts and stops, validates handshakes, separates uplink
and downlink, answers every data segment, batches with a valid message count, holds and replaces
polls, reaps sessions through `OnSessionClosed`, isolates per-session failure, releases every
payload, propagates an inner stop as a failure, and keeps every DM/handle call on its pump thread.

**Risks / notes.** `OnRequested` runs on the inner carrier thread and only enqueues; the pump answers.
Lock order: registry lock, then inbox/uplink/downlink queue locks, then link (pump-thread-only);
never call an outer handler while any lock is held. The failed downlink payload is already released
by the inner transport; requeue only the remainder.

### Stage 5 — Add the public converter, register it, and prove end-to-end conversion

**Objective.** The public converter is registered in the default graph, and the client and server
convert end-to-end over the fake inner network.

**Inputs.** Stage 4 server wrapper.

**Actions.**

1. Create `Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableConverter.cs` with
   `public sealed class RRUnreliableToRRReliableConverter : ITransportConverter`,
   `From => TransportType.RRUnreliable`, `To => TransportType.RRReliable`, and `Convert` returning a
   factory that dispatches the produced `IRRUnreliableClientTransport` to the client wrapper and the
   produced `IRRUnreliableServerTransport` to the server wrapper; the factory throws
   `ArgumentException` when the produced transport is the wrong type. Mirror the raw converter's
   memory/logger override handling and pass `null` for the timer and clock, `true` for
   `startPumpThread`.
2. Register the converter in the existing `ConvertersGraph.Default` initializer in
   `Pontifex/Converters/ConvertersGraph.cs`; do not assign the readonly field.
3. Update `Tests/Pontifex.Factory.Tests/ConvertersGraphTests.cs`: add
   `Default_HasSingleConversionFromRRUnreliableToRRReliable` (path true, length 1) and
   `Default_TryConvert_FromRRUnreliableToRRReliable_ReturnsAConverter`; keep every existing test
   unchanged. Do not add a duplicate of the existing
   `Default_HasNoPathFromTheHighestValueToRawReliable` assertion.
4. Add `Tests/Pontifex.Factory.Tests/RRConverter/Tests/Integration/RRUnreliableToRRReliableTests.cs`
   with fixture `RRUnreliableToRRReliableTests` and both `[Category("Factory.RRConverter")]` and
   `[Category("Factory.RRConverter.Integration")]` because the reused server dispatch thread and
   the end-to-end flow are an integration facet. Cover:
   - end-to-end request, two ordered responses, `Finish(Normal)`;
   - `Reject` produces `Finish(Rejected)`;
   - cancel produces one `Finish(Canceled)` and later server handle calls return `Error`;
   - request TTL and response TTL produce `Finish(Failed)`;
   - a request issued immediately after `Start` works (the pre-handshake path);
   - exactly `MessageMaxByteSize` is delivered end-to-end, and one byte more returns
     `MessageTooBig` before any segment is sent;
   - two clients keep independent sessions and handlers;
   - reaping and reconnecting from the same endpoint starts a fresh session;
   - the public converter drives the same fake pair end-to-end with the production pump and
     bounded events, proving role dispatch, the memory/logger overrides, and that the converted
     transports are the expected wrappers;
   - the converter's returned factory rejects a transport of the wrong type with
     `ArgumentException` (`Assert.Throws<ArgumentException>(() => conversion())`);
   - `typeof(RRUnreliableToRRReliableConverter).IsPublic` is true;
   - a handshake failure leaves the transport invalid (`IsValid == false`).
   Record every test in `Coverage.md`.
5. Update `Coverage.md` and add the converter contract link to `README.md`.

**Verification.**

- `dotnet build Pontifex.sln -v minimal` succeeds without new warnings compared with the Stage 1
  baseline.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter&TestCategory!=Factory.RRConverter.Allocation&TestCategory!=Factory.RRConverter.Integration" --logger "console;verbosity=detailed"` passes.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter.Integration&TestCategory!=Factory.RRConverter.Allocation" --logger "console;verbosity=detailed"` passes.
- The integration filter's run output reports `Total tests: N` with `N >= 1` and names the
  `RRUnreliableToRRReliableTests` methods.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "FullyQualifiedName~ConvertersGraphTests" --logger "console;verbosity=detailed"` passes.
- The graph filter's run output reports `Total tests: N` with `N >= 1` and names the
  `ConvertersGraphTests` methods.

**Definition of done.** The default graph exposes `RRUnreliable -> RRReliable`, and the end-to-end
fake network proves request/response/finish, reject, cancel, TTLs, maximum-size delivery, two-client
isolation, reaping and reconnect, wrong-type rejection, and failure invalidation.

**Risks / notes.** The deterministic fake tests use the internal wrappers with
`startPumpThread: false`, `deferTerminal: work => work()`, and `PumpForTests`; after a stop they
call `PumpForTests()` once to run the manual-mode teardown. One additional integration-category
test drives the same fake pair through `new RRUnreliableToRRReliableConverter().Convert(...)` with
the production pump and bounded events, proving the public dispatch, role wiring, and overrides.

### Stage 6 — Prove the converter on Direct

**Objective.** The converter works over a real in-process carrier.

**Inputs.** Stage 5 end-to-end proof.

**Actions.**

1. Create a Direct Test Suit at
   `Tests/Pontifex.Transport.Direct.Tests/RR/RRUnreliableToRRReliable/` with `README.md`
   (rationale, Test Suit type, root subject, contract references, layer table, directory layout,
   `Direct.RRConverter` and `Direct.RRConverter.Integration` categories, run/filter commands, how
   to add tests, out-of-scope list, `Tests/RULES.md` link) and `Coverage.md` (layer identity,
   contract link, covered-tests table, `## Planned`, `## Deferred by design`), and the test
   `Tests/Integration/RRUnreliableToRRReliableDirectTests.cs` with both
   `[Category("Direct.RRConverter")]` and `[Category("Direct.RRConverter.Integration")]`:
   - instantiate the existing internal `RRUnreliableDirectServer` and
     `RRUnreliableDirectClient` (do not create them);
   - create the inner transports, obtain the factories from
     `new RRUnreliableToRRReliableConverter().Convert(...)`, invoke each factory, initialize the
     converted server handler, then start the converted server and the converted client;
   - assert two ordered responses and `Finish(Normal)`, then a client cancel producing
     `Finish(Canceled)`, then a stop producing `Finish(Failed)` for a pending request;
   - deliver a single-chunk few-KiB payload, not the full `MessageMaxByteSize`; multi-chunk
     fragmentation and the exact maximum are covered cheaply on the fake network in Stage 5;
   - assert both converted transports report `TransportType.RRReliable`;
   - assert the production pump starts without `PumpForTests`;
   - use bounded timeouts and explicit events, never arbitrary sleeps.
2. Walk `Tests/RULES.md` CHECK-01 through CHECK-12 for the new Direct suite and record the
   evidence for each item; fix any documentation or structure gap.
3. Run the test and record the result.

**Verification.**

- `dotnet build Pontifex.sln -v minimal` succeeds without new warnings compared with the Stage 1
  baseline.
- `dotnet test Tests/Pontifex.Transport.Direct.Tests/Pontifex.Transport.Direct.Tests.csproj --filter "TestCategory=Direct.RRConverter.Integration" --logger "console;verbosity=detailed"` passes.
- The same filter's run output reports `Total tests: N` with `N >= 1` and names the
  `RRUnreliableToRRReliableDirectTests` methods.

**Definition of done.** The converter works over Direct with the production pump, including
responses, completion, cancellation, stop, and the converted type identity. The Direct suite's
`README.md` and `Coverage.md` exist and satisfy `Tests/RULES.md` CHECK-01 through CHECK-12; the
README documents that the suite's only fixture is Integration, so the default run has zero tests,
and gives both the default and integration commands.

**Risks / notes.** Direct uses real threads; use events and bounded timeouts. The order is create →
convert → `Init` the converted server → start.

### Stage 7 — Add the allocation probes

**Objective.** The converter's allocation behaviour has facet-scoped probes with absolute limits.

**Inputs.** Stage 6 Direct proof.

**Actions.**

1. Add the allocation group `Tests/Pontifex.Factory.Tests/RRConverter/Tests/Probes/` with
   `RRConverterAllocationTests.cs`, fixture `RRConverterAllocationTests`, and both categories
   `[Category("Factory.RRConverter")]` and `[Category("Factory.RRConverter.Allocation")]`.
   Cover:
   - the probes drive `RRConverterLink` and the wrapper's manual pump directly. Allocations on the
     reused core's callback and dispatch threads are not counted; the idle and ack probes feed
     frames that the core drops (unknown request id), so the client core's lazy callback thread is
     not started inside the measured window. A data probe that reaches a live outer request may
     start that thread; the committed ceiling includes that one-time cost;
   - an idle client pump and an idle server pump allocate exactly zero bytes after warm-up, measured
     with `GC.GetAllocatedBytesForCurrentThread()` on the test thread using the manual pump
     (`startPumpThread: false`, `PumpForTests`). Client idle means exactly one poll is already
     outstanding, the send, pre-handshake, inbound, and DM-output queues are empty, and no
     handshake, poll, or hold deadline is due. Server idle means one session with a held poll and
     all four session queues empty; the no-session variant is not accepted for the zero gate;
   - a delivery-report-only inbound segment, a keepalive-only poll/response, and a small
     single-chunk data segment (32 bytes of payload) are each measured on both the client and the
     server side and report bytes per segment; assert each is
     at or below the absolute ceiling committed in the test source. Start at 4096 bytes per
     segment, including the per-emission clone and control-frame construction; after the first
     measured run, replace it with `min(4096, ceil(measured * 1.25))` and record both numbers and
     the reasoning in a test comment. Include the measured value in the assertion message;
   - a 1000-segment warm-up followed by a 10000-segment steady-state small-payload run reports
     bytes per segment and asserts the same absolute ceiling. Drive the two-link pair so delivery
     reports bound the in-flight window, or measure inbound-only segments; a single outbound-only
     link would hit the DM's 5000-delivery dispatcher capacity.
   - a burst probe schedules more than `MaxOutstandingChunks` worth of frames, asserts the link
     defers scheduling instead of overflowing the dispatcher or the receiver's deduplicator window
     (cap 512 < 1024), and asserts `OutstandingChunksForTests` stays at or below the cap and
     `DeliveryFailureCountForTests` does not grow.
   - a large-frame measurement is reported separately and is not part of the ceiling gate; the
     allocation probes disable the fake network's thread recording so harness allocations do not
     enter the ceiling.
   Under `#if DEBUG`, assert only that the measured values are non-negative and attach them, so the
   solution-wide Debug run stays deterministic; under `#else`, assert the zero and ceiling values.
2. Update `Tests/Pontifex.Factory.Tests/RRConverter/README.md` (groups, categories, run commands,
   the `Tests/Probes/` path) and `Coverage.md` with every probe and the measured values.
3. State in the README that the main filter excludes the allocation facet and that the strict run is
   `-c Release --filter "TestCategory=Factory.RRConverter.Allocation" --logger "console;verbosity=detailed"`.

**Verification.**

- `dotnet build Pontifex.sln -v minimal` succeeds without new warnings compared with the Stage 1
  baseline.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj -c Release --filter "TestCategory=Factory.RRConverter.Allocation" --logger "console;verbosity=detailed"` passes.
- The allocation filter's run output reports `Total tests: N` with `N >= 1` and names the
  `RRConverterAllocationTests` methods.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter&TestCategory!=Factory.RRConverter.Allocation&TestCategory!=Factory.RRConverter.Integration" --logger "console;verbosity=detailed"` passes.
- The main filter's detailed output reports `Total tests: N` with `N >= 1` and does not execute
  `RRConverterAllocationTests` methods.

**Definition of done.** The idle pumps allocate zero, every measured segment stays under its
committed ceiling, and the allocation facet is isolated from the main filter.

**Risks / notes.** The ceiling is absolute and lives in the test source, not in `Coverage.md`. The
measurement includes the DM, inner transport, reused reliable core, and the per-emission clone; the
zero probes only cover the idle path where they do no work.

### Stage 8 — Write the implementation specification and finalize coverage

**Objective.** The normative implementation specification matches the finished code, coverage is
complete, and the full affected test set is green.

**Inputs.** Stages 1 to 7 complete.

**Actions.**

1. Create `Pontifex/Converters/RRUnreliable/Specification.md` as a complete implementation
   specification using exactly the nine sections of
   `TransportSpecificationsSpecification.md` section 3:
   - `1 Scope` with `1.1 References` to the relative links
     `../../Abstractions/Transports/RR/Reliable/Specification.md`,
     `../../Abstractions/Transports/RR/Unreliable/Specification.md`, and
     `../../Abstractions/Transports/RR/Specification.md`;
   - `2 Normative language` verbatim;
   - `3 Contract`: the public converter type, construction, graph registration, and role dispatch;
   - `4 Scheme and negotiation`: scheme `none`, negotiation name `rr-converter`, negotiation
     version `1`, the DM/control discriminator, the control envelopes in a `text` block, validation
     order, retry policy, and timeout;
   - `5 Parameters`: every constant from `RRConverterProtocol` with type, unit, required flag,
     default, and meaning, plus the inherited TTLs and the equal-peers maximum;
   - `6 Lifecycle and teardown`: inner start/stop order, pump threads, one outstanding poll, hold
     checks, batch rules, session reaping, handler recycling, pre-handshake abandonment, and stop
     propagation;
   - `7 Failure, deviations, and protection`: every bounded deviation with requirement, cause,
     impact, and handler tolerance, including the handshake/per-client-session deviation from
     `RR/Specification.md` section 6.2 (the converter requires a handshake and a per-client session
     before any request is presented; no handler callback occurs before acceptance), the equal peer
     maximum, per-session server failure, long-poll hold, malformed-packet drop, inbound-queue drop,
     pre-handshake abandonment, endpoint identity as session identity (a new client that reuses a
     live endpoint is treated as a handshake retry and must be reaped first to start a fresh
     session), local capacity exhaustion (`FailedToDeliver` drops one delivery and the outer
     request/response TTL reports the outcome; it does not fail the link), `ChainFail`-wrapped
     terminal reasons, the `DeliveryManager` 16-bit delivery-id wrap, and the reliable session
     65,536-id completed-window limit, the DM wire-chunk-id 16-bit wrap, and the fact that reaping
     a live client is safe only for a new client (a reaped live client must reconnect and
     re-handshake);
   - `8 Implementation-defined choices`: every open area of the reliable type and the shared RR
     specification, with the converter's choice, including allocation strategy, the per-emission
     clone, and the DM/inner/core inclusion in the measured budget;
   - `9 Implementer checklist`: 5 to 20 imperative items covering every normative statement.
   Keep lines at or below 100 characters outside table rows and use the required heading form.
2. Walk the seven implementation-specification conformance criteria of
   `TransportSpecificationsSpecification.md` section 7 explicitly and record the result with
   evidence. Verify: every `RRConverterProtocol` parameter appears in section 5 and section 5
   contains no other parameter rows except the inherited TTLs and the equal-peers maximum; headings
   are exactly `## 1.` through `## 9.`; the implementer checklist has 5 to 20 items; every deviation
   has all four fields; section 4 states the scheme, the negotiation name `rr-converter`, and the
   version `1`; section 1.1 lists all three RR specifications; the first line is
   `# RRUnreliableToRRReliableConverter Specification`; the file is UTF-8 with LF endings and a
   trailing newline; and every fenced block declares `csharp`, `text`, `mermaid`, or `bash`.
3. Update `Tests/Pontifex.Factory.Tests/RRConverter/README.md` and `Coverage.md` to describe the
   current tree, groups, categories, every main-suite test, planned gaps, and deferred-by-design
   entries. Ensure the allocation facet is linked and the main run command excludes it. Walk
   `Tests/RULES.md` CHECK-01 through CHECK-12 explicitly and record the evidence for each item;
   fix any structural or documentation gap in the same stage.
4. Run the full affected test set. If a failure is pre-existing, compare it to the baseline recorded
   in Stage 1; otherwise fix it in this stage and record the change. Record the raw converter's
   unsynchronized `DeliveryManager.ScheduleDelivery` race in the executor's final report as a
   follow-up observation; do not fix it here.

**Verification.**

- `dotnet build Pontifex/Pontifex.csproj -v minimal` succeeds with 0 warnings.
- `dotnet build Pontifex.sln -v minimal` succeeds without new warnings compared with the Stage 1
  baseline.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter&TestCategory!=Factory.RRConverter.Allocation&TestCategory!=Factory.RRConverter.Integration" --logger "console;verbosity=detailed"` passes.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj -c Release --filter "TestCategory=Factory.RRConverter.Allocation" --logger "console;verbosity=detailed"` passes.
- `dotnet test Tests/Pontifex.Transport.Direct.Tests/Pontifex.Transport.Direct.Tests.csproj --filter "TestCategory=Direct.RRConverter.Integration" --logger "console;verbosity=detailed"` passes.
- Each of the three filters above reports `Total tests: N` with `N >= 1` and names its fixture
  methods; the main filter does not execute the allocation or Direct fixtures.
- `dotnet test Pontifex.sln` passes, or every failure matches the Stage 1 baseline and is reported.
- `git diff --check` reports no whitespace errors.
- `grep -n '^## ' Pontifex/Converters/RRUnreliable/Specification.md` shows exactly sections 1 to 9;
  `awk 'length > 100 && !/^\|/' Pontifex/Converters/RRUnreliable/Specification.md` prints nothing.
- Each relative link in `1.1 References` resolves from the specification's directory
  (`test -f` for every linked path).
- `head -1` prints `# RRUnreliableToRRReliableConverter Specification`; `file` reports UTF-8 and
  `tail -c1` reports a newline; every fenced block declares `csharp`, `text`, `mermaid`, or `bash`.

**Definition of done.** The implementation specification is conformant and matches the code, both
the main and allocation runs are green, the Direct integration test is green, the suite
documentation passes the CHECK-01 through CHECK-12 walk, and the full solution result is known.

**Risks / notes.** This stage may fix a behavioural defect revealed by the specification walk; add a
failing test first and record the change. Do not weaken the specification to match a defect.

## Global definition of done

- `RRUnreliableToRRReliableConverter` is public, registered in `ConvertersGraph.Default`, and
  converts both roles.
- The output transports derive from the existing `RRReliable` cores and pass the fake end-to-end
  suite for request/response/finish, reject, cancel, both TTLs, maximum-size delivery, duplicate
  suppression, two-client isolation, held-poll push, hold expiry, second-poll replacement, reaping
  and reconnect, per-session failure, stop, failure invalidation, and ownership.
- The Direct integration test passes.
- `Pontifex/Pontifex.csproj` builds with warnings as errors; `Pontifex.sln` builds without errors
  and without new warnings compared with the Stage 1 baseline.
- The full test suite is green or every failure is proven against the Stage 1 baseline.
- `Pontifex/Converters/RRUnreliable/Specification.md` is conformant to
  `TransportSpecificationsSpecification.md` section 3 and matches the implementation.
- `Tests/Pontifex.Factory.Tests/RRConverter/README.md` and `Coverage.md` describe the current
  structure, every test, the allocation facet, and the deferred entries.
- The converter-owned idle pump allocates zero bytes after warm-up; the measured converter-owned
  data/ack/keepalive segments, including the per-emission clone, stay under the absolute
  per-segment ceiling committed in the allocation tests. The reused core's callback and dispatch
  threads are documented as excluded from the measurement.
