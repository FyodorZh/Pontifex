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
suppression, ordered delivery (`DeliverySortingManager`), and retry exhaustion. Its transport side
(`ProcessIncoming` and `ProcessOutgoing`) **MUST** run on one thread per manager. `ScheduleDelivery`
is the user side and releases its frame on every return, including failure. Its internal
`SystemQueue<T>` is a plain `Queue<T>` and is not thread-safe.

The RR model has no connection and no server push channel: the server can only answer an inner
`RRUnreliable` request. The link therefore uses long polling. The client keeps exactly one empty
`Poll` segment outstanding, and the server holds its response handle until downlink data appears or a
hold deadline fires.

The converter handshake is a **direct physical segment**, not a delivery-managed message. A server
session does not exist before the first request from a client, and a delivery-managed handshake would
require a `DeliveryManager` and a source session before the client is validated. The raw converter
can do that because its server creates a session from the inner source callback; the RR server has
no equivalent pre-handshake hook.

## Constraints

- Target `netstandard2.1`, `LangVersion` 9, `Nullable` enable, `ImplicitUsings` disable, and
  `TreatWarningsAsErrors` true for `Pontifex/Pontifex.csproj`. Match the existing code style.
- Add no new public type beyond `RRUnreliableToRRReliableConverter`. Internal helpers stay
  `internal`. Do not change any existing transport type's behaviour or public surface.
- The one existing production type that changes is `Pontifex/Converters/ConvertersGraph.cs`: its
  `Default` initializer gains the new converter. That graph change is the point of the plan and is
  explicitly permitted.
- Do not change the raw converter, its handshake name (`converter`), or its wire format.
- The output transport **MUST** derive from `RRReliableClientTransport` /
  `RRReliableServerTransport`; do not reimplement `RRReliable` semantics.
- The link **MUST** reuse `Pontifex.Delivery.DeliveryManager`,
  `Pontifex.Delivery.DeliverySortingManager`, and `Pontifex.Delivery.RetryDeliveryScheduler`.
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
  `Pontifex/Converters/RRUnreliable/` must not allocate in the steady state. The measured quantity
  is the whole called path, so probes also include `DeliveryManager`, `DeliverySortingManager`,
  `UnionDataList` pooling, the wrapped inner transport, the reused `RRReliable` core, and
  `ITimerFactory`. The converter-owned rule means:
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
  carry both the root category and the facet category, and are excluded from the main filter.
- All plan and report text is in English.

## Non-goals

- Changing `RRReliable` or `RRUnreliable` semantics, behaviour, interfaces, or implementations.
- Changing `DeliveryManager`, `DeliverySortingManager`, or the raw converter.
- Making `DeliveryManager`, the inner `RRUnreliable` transport, the `RRReliable` core, or
  `UnionDataList` pooling allocation-free. Their allocations are included in the measured ceiling.
- A bespoke ack/retry protocol in place of `DeliveryManager`.
- Public configuration for polling, hold time, queue capacity, or TTLs.
- UDP or TCP carrier integration. Direct integration is sufficient for the end-to-end gate.
- Persistence, reconnection inside the converter, security, compression, or authentication.
- Fixing the raw converter's unsynchronized `DeliveryManager.ScheduleDelivery` calls. Note it in the
  final report only.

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
  Pre-dispatch frames are buffered by the outer server core or dropped and retransmitted by the DM.
- `RRUnreliableFrame.MaxMessageCount` is 256 and `RRUnreliableFrame.ResponseOverheadBytes` is 7.
  Evidence: `Pontifex/Implementations/RR/Unreliable/RRUnreliableFrame.cs`.
- `DeliveryManager` computes `singleChunkMax = messageMax - 6 - 4`,
  `multiChunkMax = messageMax - 10 - 4`, and `DeliveryMaxByteSize = multiChunkMax * 255`.
  Evidence: `Pontifex/Utils/DeliveryManager/DeliveryManager.cs` and `MessagePacker.cs`.
- `DeliveryManager.ProcessIncoming` consumes and releases its input packet.
  `DeliveryManager.ScheduleDelivery` releases its frame on every return, including failure.
  `DeliveryManager.ProcessOutgoing` transfers ownership of every emitted packet to the supplied
  `IConsumer<UnionDataList>`; the consumer must release each packet on every path.
  Evidence: `Pontifex/Utils/DeliveryManager/IDeliveryManager.cs`, `DeliveryManager.cs`, and
  `DeliveryDispatcher.TryToDeliver`.
- `IRRUnreliableClientTransport.Request` consumes the payload on every non-throwing return except
  `InvalidMessage`, where the buffer remains with the caller. Evidence: `RR/Specification.md`
  section 11 and `RRUnreliableClientTransport.Request`.
- `RRRequestHandler.IsBound` is `internal` and visible to the converter because both live in
  `Pontifex`. Evidence: `Pontifex/Implementations/RR/RRRequestHandler.cs`.
- `RRUnreliableResponse` is internal to `Pontifex`, exposes a public `Close()`, and the converter
  may cast the `IRRUnreliableResponse` it receives to close a held or abandoned handle. Evidence:
  `Pontifex/Implementations/RR/Unreliable/RRUnreliableResponse.cs`.
- `ITransport.Start` requires an `Action<StopReason>` callback. The raw converters use
  `reason => { if (IsStarted) Stop(reason); }`. Evidence: `Pontifex/Abstractions/Transports/ITransport.cs`
  and `RawUnreliableToRawReliableClient.cs`.
- `AnyTransport.Stop(StopReason?)` performs the terminal transition and invokes `onStopped`;
  `AnyTransport.Fail` accepts only `AnyFail` or `(StopReason, string)`, not a bare `StopReason`.
  Evidence: `Pontifex/Implementations/AnyTransport.cs`.
- `Tests/Pontifex.Factory.Tests` can see `Pontifex` internals. Evidence: the `InternalsVisibleTo`
  entry in `Pontifex/Pontifex.csproj`.
- `Tests/Pontifex.Transport.Direct.Tests` can see both `Pontifex` and `Pontifex.Transport.Direct`
  internals. Evidence: the `InternalsVisibleTo` entries in both project files.
- `dotnet build Pontifex.sln` succeeds on the machine with SDK 10.0.102. Evidence: a baseline build
  was run before the plan was written.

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

1. Create `Pontifex/Converters/RRUnreliable/Link/RRConverterProtocol.cs` in namespace
   `Pontifex.Converters` with:
   - `internal enum RRConverterFrameType : byte { Data = 0, HandshakeRequest = 1,
     HandshakeAccepted = 2, HandshakeReject = 3, Poll = 4 }`;
   - `internal static class RRConverterProtocol` with:
     `Version = 1`, `Name = "rr-converter"`,
     `MaxBatchMessageCount = RRUnreliableFrame.MaxMessageCount`,
     `HandshakeRetryMilliseconds = 250`, `HandshakeTimeoutMilliseconds = 10000`,
     `MaxHoldMilliseconds = 5000`, `PumpPeriodMilliseconds = 10`,
     `HoldCheckPeriodMilliseconds = 10`, `SessionIdleTimeoutMilliseconds = 60000`,
     `MaxInFlightDataSegments = 4`, `HandlerPoolCapacity = 32`,
     `SendQueueCapacity = 1024`, `InboundQueueCapacity = 1024`,
     `OutboxCapacity = 1024`, `DmOutputQueueCapacity = 4096`,
     `DeliveryRetryTimeoutMilliseconds = 30000`,
     `DeliveryRetryBaseIntervalMilliseconds = 100`;
   - `DmMessageMaxByteSize(int innerMessageMaxByteSize)` returning
     `innerMessageMaxByteSize - 3` (a byte element serializes to two bytes plus at most one byte of
     list-count growth); throw `ArgumentOutOfRangeException` below 64;
   - `OuterMessageMaxByteSize(int innerMessageMaxByteSize)` implementing
     `multiChunkMax = DmMessageMaxByteSize(inner) - 10 - 4`,
     `dmDeliveryMax = multiChunkMax * 255`, and
     `outer = dmDeliveryMax - RRReliableFrame.MaxOverheadBytes - 1`; throw
     `ArgumentOutOfRangeException` when the result is below 1;
   - `HoldMilliseconds(int clientRequestTtlMs, int serverResponseTtlMs)` returning
     `Math.Max(1, Math.Min(MaxHoldMilliseconds, Math.Min(clientRequestTtlMs,
     serverResponseTtlMs) / 2))`; throw `ArgumentOutOfRangeException` when the smaller TTL is below 2;
   - `EncodeData(UnionDataList dmPacket)` that prepends `(byte)RRConverterFrameType.Data` in place;
   - `TryPopFrameType(UnionDataList frame, out RRConverterFrameType type)` that pops the first byte
     and returns `false` for an undefined type value;
   - `BuildHandshakeRequest(int outerMessageMax, int requestTtlMs)`,
     `BuildHandshakeAccepted(int outerMessageMax, int responseTtlMs)`, and
     `BuildHandshakeReject(string? text)` returning `MemoryRental.Shared` collectable
     `UnionDataList` instances;
   - `TryParseHandshakeRequest` and `TryParseHandshakeAccepted` returning `false` on any wrong
     element count, element type, version, name, non-positive maximum, or non-positive TTL;
     `TryParseHandshakeReject` returning `false` on any wrong element count, element type, version,
     name, or invalid text element. The reject envelope has no maximum or TTL.
   Layout: every physical payload starts with the frame-type byte. A handshake payload is
   `[type, short version, array name, int value, int ttlMs]`; a reject payload is
   `[type, short version, array name, array text?]`. Encode names as UTF-8
   `MultiRefByteArray` and decode with the same pattern as `ConverterHandshake.DecodeName`.
   Do not modify `Pontifex/Converters/RawUnreliable/ConverterHandshake.cs`.
2. Create the main suite `Tests/Pontifex.Factory.Tests/RRConverter/` with `README.md` declaring a
   **Test Suit**, the root subject `RRUnreliableToRRReliableConverter` plus the tightly coupled
   internals (`RRConverterProtocol`, `RRConverterLink`, the client and server wrappers), one root
   layer, the layer table, directory layout (including the `Tests/Probes/` group), categories
   `Factory.RRConverter` and `Factory.RRConverter.Allocation`, run and filter commands, how to add
   tests, out-of-scope list, and a link to `Tests/RULES.md`. Include the rationale, contract
   references, layer naming, and a link to `Coverage.md` required by README-02, README-05, README-07,
   and README-10. Create `Coverage.md` with the covered-tests table, `## Planned`, and
   `## Deferred by design`.
3. Add `Tests/Pontifex.Factory.Tests/RRConverter/Tests/RRConverterProtocolTests.cs` with fixture
   `RRConverterProtocolTests` and `[Category("Factory.RRConverter")]`. Cover:
   - data frame type round-trip and in-place prepend;
   - each handshake envelope round-trip, including a null reject text;
   - malformed element counts, wrong element types, wrong version, wrong name, non-positive
     maximum, non-positive TTL, and an unknown frame-type byte;
   - `OuterMessageMaxByteSize` plus `RRReliableFrame.MaxOverheadBytes` plus one is at most the
     `DeliveryManager.DeliveryMaxByteSize` of a DM built with `DmMessageMaxByteSize(innerMax)`;
     a frame of that size is packed and a frame one byte larger returns `MessageTooBig`;
   - a real composed frame of `OuterMessageMaxByteSize` accepts the `Data` type byte and stays within
     the inner `MessageMaxByteSize`;
   - hold values below, at, and above the 5000 ms cap, including a 200 ms TTL where the hold is
     100 ms, and a rejection for a 1 ms TTL;
   - the handshake retry and timeout constants are positive and ordered;
   - `DmMessageMaxByteSize` below 64 and `OuterMessageMaxByteSize` below 1 throw.
   Record every test in `Coverage.md`.
4. Run the existing full test suite once and record the baseline result in the stage completion
   report so later pre-existing-failure claims have evidence. Do not change any test.

**Verification.**

- `dotnet build Pontifex/Pontifex.csproj -v minimal` succeeds with 0 warnings.
- `dotnet build Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj -v minimal` succeeds.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter&TestCategory!=Factory.RRConverter.Allocation"` passes.
- `dotnet test Pontifex.sln` runs to completion and its result is recorded.

**Definition of done.** The protocol compiles, its tests pass, every constant used by later stages is
defined, the size boundary is proven on a real composed frame, and the baseline test result is
recorded.

**Risks / notes.** The byte element costs two serialized bytes plus count growth; `-3` is the
minimum reservation. `RRReliableFrame.MaxOverheadBytes` is internal; the converter is in the same
assembly. Do not duplicate `RRUnreliableFrame` constants.

### Stage 2 — Implement the delivery link core

**Objective.** A transport-independent, pump-thread-confined link turns queued outer frames into
ordered, deduplicated, retransmitted DM packets and delivers ordered user frames without allocating
on its idle path.

**Inputs.** Stage 1 constants.

**Actions.**

1. Create `Pontifex/Converters/RRUnreliable/Link/RRConverterLink.cs` with
   `internal enum RRConverterLinkStatus { Ok, Failed }` and
   `internal sealed class RRConverterLink`:
   - constructor `(IMemoryRental memory, ILogger logger, int dmMessageMaxByteSize,
     Action<UnionDataList> onUserFrame)`; construct
     `DeliveryManager(dmMessageMaxByteSize, memory.ByteArraysPool, memory.CollectablePool)`,
     `DeliverySortingManager(dm)`, and
     `RetryDeliveryScheduler(TimeSpan.FromMilliseconds(RRConverterProtocol.DeliveryRetryTimeoutMilliseconds),
     RRConverterProtocol.DeliveryRetryBaseIntervalMilliseconds)`;
   - `int DeliveryMaxByteSize => _dm.DeliveryMaxByteSize`;
   - `SendResult Enqueue(UnionDataList frame)`: a thread-safe, bounded
     `Queue<UnionDataList>` (`RRConverterProtocol.SendQueueCapacity`) guarded by one lock; on
     success the link owns the frame, on `BufferOverflow` the caller still owns and releases it;
   - `void ProcessIncoming(UnionDataList dmPacket)`: pump-thread only; call `_dm.ProcessIncoming`;
     a malformed packet is logged and dropped, never a link failure; the sorter delivers complete
     user frames through `onUserFrame` on this thread;
   - `RRConverterLinkStatus Pump(DateTime nowUtc, IConsumer<UnionDataList> dmPackets)`:
     pump-thread only; drain queued frames into `_dm.ScheduleDelivery` (the DM releases them on
     every return; a non-`Ok` result is a permanent link failure because the frame is already
     released), call `_dm.ProcessOutgoing` with a link-owned reusable consumer that forwards
     packets to `dmPackets`, and return `Failed` after a permanent sorter, dispatcher, or schedule
     failure;
   - `void Clear()`: release the queued frames, clear the sorter and DM, and mark the link cleared;
   - `internal int QueuedFrameCountForTests` and `internal bool IsFailedForTests`, no other test
     seams.
   `DeliveryManager.ProcessIncoming`, `ProcessOutgoing`, and `ScheduleDelivery` are all called from
   `Pump`/`ProcessIncoming`, i.e. one thread. `onUserFrame` is invoked on that thread and must not
   block or call back into the link.
2. No `ConcurrentQueue`, no per-pump lists, no lambdas: use a pre-sized `Queue<UnionDataList>` and
   two reusable `IConsumer<UnionDataList>` adapter instances stored as fields.
3. Create `Tests/Pontifex.Factory.Tests/RRConverter/Harness/LinkPairHarness.cs`: two
   `RRConverterLink` instances plus methods to pump one side into the other, drop the next packet,
   duplicate the next packet, deliver out of order, and advance a manual clock. Add a recording
   `IConsumer<UnionDataList>` harness type.
4. Add `Tests/Pontifex.Factory.Tests/RRConverter/Tests/RRConverterLinkTests.cs` with fixture
   `RRConverterLinkTests` and `[Category("Factory.RRConverter")]`. Cover:
   - single-frame delivery and ordered delivery of two frames;
   - retransmission after a dropped packet when the clock advances past the retry delay;
   - duplicate suppression when the same DM packet is delivered twice;
   - out-of-order delivery held until the gap is filled;
   - fragmentation and reassembly of a frame larger than the DM single-chunk limit;
   - permanent failure reported after all packets are dropped and the clock passes the retry budget;
   - malformed DM packet dropped, followed by a valid packet that is still delivered;
   - a composed frame of exactly `OuterMessageMaxByteSize` is enqueued and delivered, and a frame one
     byte larger is rejected by the DM with `MessageTooBig`;
   - `Clear` releases queued frames and prevents delivery.
   Record every test in `Coverage.md`.
5. Update `Coverage.md`.

**Verification.**

- `dotnet build Pontifex/Pontifex.csproj -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter&TestCategory!=Factory.RRConverter.Allocation"` passes.

**Definition of done.** The link alone proves ordered, lossless, duplicate-free delivery, drops
malformed packets without failing, reports permanent failure, and handles the exact maximum frame.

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
     bool startPumpThread = true)` passing `inner.Name`, `inner.ServerEndPoint`, `inner.RequestTtl`,
     `loggerOverride ?? inner.Log`, `memoryOverride ?? inner.Memory`, and `timerFactory` to the
     base; store `timeProvider ?? UtcNowDateTimeProvider.Instance`; construct the link with
     `RRConverterProtocol.DmMessageMaxByteSize(inner.MessageMaxByteSize)`;
   - `public override int MessageMaxByteSize => RRConverterProtocol.OuterMessageMaxByteSize(inner.MessageMaxByteSize)`;
   - `protected override bool StartCarrier()`: start the pump thread unless `startPumpThread` is
     false; call `inner.Start(reason => { if (IsStarted) Stop(reason); })`; if it returns `false`,
     stop the pump and return `false`; then enqueue the handshake request and signal the pump;
     return `true`;
   - `protected override void StopCarrier(StopReason reason)`: set a stopping flag; stop the inner
     first so no more carrier callbacks can arrive; signal and join the pump thread unless the
     current thread is the pump thread; then dispose the link, clear the send, pre-handshake, and
     inbound queues, release every queued payload, and clear the handler pool. Stop must not call
     `Fail` or `Stop`;
   - `protected override SendResult SendFrame(UnionDataList frame)`: if not running, release the
     frame and return the appropriate `NotConnected`/`Error`; before handshake acceptance enqueue to
     the lock-protected pre-handshake queue (`SendQueueCapacity`, `BufferOverflow` on full); after
     acceptance call `link.Enqueue`; return the link's result; on a non-`Ok` result the wrapper
     releases the frame;
   - pump thread: `AutoResetEvent` with a timed wait of `PumpPeriodMilliseconds`; each iteration
     swaps and drains the lock-protected inbound queue, handles handshake frames and data frames,
     drains the pre-handshake queue into the link after acceptance (if `link.Enqueue` returns
     `BufferOverflow`, leaves the head frame queued and retries next iteration), pumps the link
     into a pre-sized DM output queue, sends `Data` segments for queued DM packets, ensures exactly
     one `Poll` segment is outstanding, checks the handshake retry/deadline and the poll watchdog,
     reclaims handlers whose `IsBound` is false, and records a terminal reason on
     `RRConverterLinkStatus.Failed`. The pump never calls `Fail` or `Stop`; when it exits with a
     terminal reason it queues `Stop(reason)` on the thread pool so the stop path runs after the
     pump has exited and outside the lifecycle lock;
   - handshake: use one dedicated `LinkRequestHandler` (`_handshakeHandler`) and one dedicated poll
     handler (`_pollHandler`), so neither consumes a data-pool slot; keep at most one handshake
     segment in flight; on retry call `Cancel()` on the previous handler, wait until `IsBound` is
     false, then send again; retry every `HandshakeRetryMilliseconds`; after
     `HandshakeTimeoutMilliseconds` record `new TimeOut(Name)`. Serialize `inner.RequestTtl` and
     the server's response TTL as integer milliseconds clamped to `int.MaxValue`. On a reject with
     a different
     version or name record `new ProtocolMismatch(Name, text)`, otherwise record
     `new HandshakeRejected(Name, text)`; on an accepted frame whose `outerMax` differs from this
     transport's `MessageMaxByteSize` record `new HandshakeRejected(Name, "capacity mismatch")`;
     the server reports a capacity mismatch as a reject with text;
   - segment handlers: a fixed pool of
     `LinkRequestHandler : RRRequestHandler, IRRUnreliableRequestHandler` instances
     (`RRConverterProtocol.HandlerPoolCapacity`), one per in-flight segment; `Response` only appends
     the payload to the lock-protected inbound queue (`InboundQueueCapacity`; on overflow release
     and log) and marks the segment complete; it never recycles itself. The pump reclaims any
     handler whose `IsBound` is false, whether or not a response arrived, after calling `Cancel()`
     on an abandoned segment. When no handler is free, the pump defers sending new segments; it
     never allocates a handler or throws;
   - the poll watchdog cancels `_pollHandler`, waits for it to unbind, and sends a new poll after
     `inner.RequestTtl` without a response;
   - `internal void PumpForTests()` runs one pump iteration synchronously;
   - `internal int InFlightSegmentCountForTests` and `internal bool HandshakeAcceptedForTests` expose
     only what tests must observe.
2. Create `Tests/Pontifex.Factory.Tests/RRConverter/Harness/FakeRRUnreliableNetwork.cs` with:
   - `FakeRRUnreliableClient : RRUnreliableClientTransport` and
     `FakeRRUnreliableServer : RRUnreliableServerTransport` over a synchronous in-process carrier,
     supporting multiple clients against one server;
   - `ManualDateTimeProvider` and `ManualTimerFactory`;
   - configurable drop, duplicate, and reorder policies per direction; all sends deliver on the
     caller's thread;
   - `ScriptedConverterServer : IRRUnreliableServerHandler` that parses the link protocol, answers
     `HandshakeRequest`, answers `Data` with a `Poll` keepalive, and holds a `Poll` until the test
     releases it; it owns an `RRConverterLink` so tests can inject downlink frames.
3. Add `Tests/Pontifex.Factory.Tests/RRConverter/Tests/RRUnreliableToRRReliableClientTests.cs` with
   fixture `RRUnreliableToRRReliableClientTests` and `[Category("Factory.RRConverter")]`. Cover:
   - handshake accepted before any outer frame; no outer callback before acceptance;
   - handshake retry after a lost request at exactly one retry interval;
   - repeated handshake loss for more than the retry interval across the pool size, still reaching
     acceptance or timeout without throwing;
   - handshake timeout at exactly the deadline stops with `TimeOut`;
   - version/name mismatch stops with `ProtocolMismatch`; maximum mismatch stops with
     `HandshakeRejected`;
   - a request issued before acceptance is drained from the pre-handshake queue and delivered in
     FIFO order;
   - one request frame is sent once after `Request` returns `Ok`;
   - a downlink response is delivered to the outer handler in order;
   - a lost poll is replaced after the watchdog deadline by cancelling the old handler;
   - a held poll timeout produces a keepalive and a replacement poll;
   - a dropped data segment, a rejected data segment, and repeated data loss all recover through
     handler reclamation and DM retransmission;
   - stop schedules `Finish(Failed)` before `onStopped`, stops the inner first, and releases every
     queued frame;
   - an inner stop propagates to the outer `onStopped`.
   Record every test in `Coverage.md`.
4. Update `Coverage.md`.

**Verification.**

- `dotnet build Pontifex/Pontifex.csproj -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter&TestCategory!=Factory.RRConverter.Allocation"` passes.

**Definition of done.** The client wrapper accepts reliable requests, performs the handshake,
maintains the long poll, delivers downlink frames, recovers from lost and rejected segments, and
stops according to the reliable contract without leaking queued payloads or throwing from the pump.

**Risks / notes.** The inner transport may invoke `Response` synchronously inside `Request` before it
returns; the handler only enqueues, so this is safe. Never recycle a handler from `Response`: the
inner transport unbinds it after the callback returns. The pump thread is the only caller of
`link.Pump`/`ProcessIncoming`. The inner `Start` callback guards with `IsStarted`; a stop requested
during `StartCarrier` is handled by the base lifecycle.

### Stage 4 — Implement the server converter transport

**Objective.** The server wrapper owns per-client sessions and long polls on one pump thread and
answers inner segments with a valid downlink batch.

**Inputs.** Stage 3 client wrapper and the fake network.

**Actions.**

1. Create `Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableServer.cs` with
   `internal sealed class RRUnreliableToRRReliableServer : RRReliableServerTransport`:
   - constructor `(IRRUnreliableServerTransport inner, IMemoryRental? memoryOverride,
     ILogger? loggerOverride, ITimerFactory? timerFactory, IDateTimeProvider? timeProvider,
     bool startPumpThread = true)` passing `inner.Name`, `inner.ResponseTtl`, the logger/memory, and
     `timerFactory` to the base; store the clock; create the session registry. Each session stores
     the `requestTtlMs` from the accepted handshake and uses it for `HoldMilliseconds`;
   - `public override int MessageMaxByteSize => RRConverterProtocol.OuterMessageMaxByteSize(inner.MessageMaxByteSize)`;
   - `protected override bool StartCarrier()`: `StartDispatch()`; start the pump thread unless
     `startPumpThread` is false; `inner.Init(linkHandler)`;
     `inner.Start(reason => { if (IsStarted) Stop(reason); })`; if any step fails, stop the pump,
     stop dispatch, and return `false`;
   - `protected override void StopCarrier(StopReason reason)`: set a stopping flag; stop the inner
     first; signal and join the pump thread unless the current thread is the pump thread; then
     remove and dispose every session (release its uplink and downlink queues and close or abandon
     its held handle), and `StopDispatch()`;
   - `protected override SendResult SendFrame(IEndPoint destination, UnionDataList frame)`:
     resolve the session under the registry lock; enqueue the frame into the session's **uplink**
     queue (`OutboxCapacity`), signal the pump, and return `Ok` or `BufferOverflow`. On every
     non-`Ok` path release the frame; on `Ok` the queue owns it. Return `Error` and a released
     frame when the session is gone;
   - `linkHandler.OnRequested(client, request, response)`: if the transport is stopping, release
     the request and return `false`. Otherwise parse the frame type. A handshake request creates
     the session when it is missing and is enqueued for the pump; a `Data` or `Poll` segment is
     enqueued with the response handle into an existing session and the pump is signalled; return
     `true`. If the inbox is full, release the request and return `false`. A malformed frame type,
     a throwing parse, or a `Data`/`Poll` segment for a missing session releases the request and
     returns `false`. Never touch the `DeliveryManager` on this thread;
   - server pump thread: one `AutoResetEvent`, timed wait `HoldCheckPeriodMilliseconds`; each
     iteration copies session references into a reusable pre-sized list under the registry lock,
     then for each session: drain the inbox; handle handshake/data/poll frames; drain the **uplink**
     queue into `link.Enqueue` (if it returns `BufferOverflow`, leave the head frame queued and
     retry next iteration); call `link.Pump(now, downlinkConsumer)` into the **downlink** queue
     (`DmOutputQueueCapacity`; release and let the DM retry when full); send a downlink batch on
     the held poll first, otherwise on the current data segment's handle; check the hold deadline;
     and reap sessions idle beyond `SessionIdleTimeoutMilliseconds`;
   - downlink batch rule: each inner response message carries exactly one DM packet prefixed with
     `RRConverterFrameType.Data`; before the first send call `response.SetMessageCount(n)` where
     `n` is `1..RRUnreliableFrame.MaxMessageCount` and at most the current downlink queue count;
     if `SetMessageCount` throws because the handle closed or expired, abandon the handle and keep
     the packets queued; if a send returns non-`Ok`, stop, requeue only the **unsent remainder**
     (the failed payload is already released by the inner transport), and abandon the handle; a
     batch with no downlink work sends one `Poll` keepalive;
   - hold rule: at most one held poll per session; a new poll while one is held answers the old
     with a keepalive and replaces it; hold expiry sends a keepalive and releases the handle by
     casting to `RRUnreliableResponse` and calling `Close()` when possible, otherwise abandoning
     it to its TTL;
   - failure rule: `RRConverterLinkStatus.Failed` closes the affected converter session, removes it
     from the registry, disposes its link/queues/handle, and calls `OnSessionClosed(source)`; the
     other sessions keep running;
   - `internal void PumpForTests()` runs one pump iteration synchronously;
   - no per-segment timer, no per-session pump thread, no server-global mutable batch array: the
     pump thread owns one reusable batch array and reuses it for every session.
2. Add `Tests/Pontifex.Factory.Tests/RRConverter/Tests/RRUnreliableToRRReliableServerTests.cs` with
   fixture `RRUnreliableToRRReliableServerTests` and `[Category("Factory.RRConverter")]`. Cover:
   - server `Init`/`Start`/`Stop` lifecycle and failed start with no callbacks;
   - a response accepted while the uplink queue is full is released and retried, not lost;
   - downlink batching uses `SetMessageCount` and delivers two ordered responses;
   - a closed or expired handle is abandoned without losing queued packets;
   - duplicate `Data` segments produce one outer request;
   - two clients keep independent sessions and handlers;
   - a held poll sends an asynchronous response immediately without waiting for a new client
     segment;
   - hold expiry sends a keepalive and preserves the outbox;
   - a second poll replaces the first without leaking it;
   - idle session reaping closes the converter session and the outer handles, and a later client
     from the same endpoint starts a fresh session;
   - a permanent link failure closes only the affected session;
   - a full inbox rejects the segment, releases the request, and the client retries;
   - ownership: every inbound/outbound payload is released exactly once on success, drop, and stop
     paths, checked with a tracking `IMemoryRental` passed through `memoryOverride`;
   - an inner stop propagates to the outer `onStopped`.
   Record every test in `Coverage.md`.
3. Update `Coverage.md`.

**Verification.**

- `dotnet build Pontifex.sln -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter&TestCategory!=Factory.RRConverter.Allocation"` passes.

**Definition of done.** The server wrapper starts and stops, separates uplink and downlink, batches
with a valid message count, holds and replaces polls, reaps sessions, isolates per-session failure,
releases every payload, and propagates an inner stop.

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
   `From => TransportType.RRUnreliable`, `To => TransportType.RRReliable`, and `Convert` dispatching
   an `IRRUnreliableClientTransport` to the client wrapper and an
   `IRRUnreliableServerTransport` to the server wrapper; throw `ArgumentException` otherwise.
   Mirror the raw converter's memory/logger override handling and pass `null` for the timer and
   clock, `true` for `startPumpThread`, so production uses the defaults.
2. Register the converter in the existing `ConvertersGraph.Default` initializer in
   `Pontifex/Converters/ConvertersGraph.cs`; do not assign the readonly field.
3. Update `Tests/Pontifex.Factory.Tests/ConvertersGraphTests.cs`: add
   `Default_HasSingleConversionFromRRUnreliableToRRReliable` (path true, length 1),
   `Default_TryConvert_FromRRUnreliableToRRReliable_ReturnsAConverter`, and
   `Default_StillHasNoPathFromRRUnreliableToRawReliable`; keep every existing test unchanged.
4. Add `Tests/Pontifex.Factory.Tests/RRConverter/Tests/RRUnreliableToRRReliableTests.cs` with
   fixture `RRUnreliableToRRReliableTests` and `[Category("Factory.RRConverter")]`. Cover:
   - end-to-end request, two ordered responses, `Finish(Normal)`;
   - `Reject` produces `Finish(Rejected)`;
   - cancel produces one `Finish(Canceled)` and later server handle calls return `Error`;
   - request TTL and response TTL produce `Finish(Failed)`;
   - a request issued immediately after `Start` works (the pre-handshake path);
   - exactly `MessageMaxByteSize` is delivered end-to-end, and one byte more returns
     `MessageTooBig` before any segment is sent;
   - two clients keep independent sessions and handlers;
   - reaping and reconnecting from the same endpoint starts a fresh session;
   - the converter's `Convert` rejects a transport of the wrong type with `ArgumentException`;
   - the production wrapper starts its pump after `Convert` and `Start` (no `PumpForTests` needed
     for a request to progress).
   Record every test in `Coverage.md`.
5. Update `Coverage.md`.

**Verification.**

- `dotnet build Pontifex.sln -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter&TestCategory!=Factory.RRConverter.Allocation"` passes.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "FullyQualifiedName~ConvertersGraphTests"` passes.

**Definition of done.** The default graph exposes `RRUnreliable -> RRReliable`, and the end-to-end
fake network proves request/response/finish, reject, cancel, TTLs, maximum-size delivery, two-client
isolation, reaping and reconnect, wrong-type rejection, and production pump startup.

**Risks / notes.** The public converter starts the pump thread; the fake-based tests use the internal
wrappers with `startPumpThread: false` and `PumpForTests`. Do not mix the two modes in one test.

### Stage 6 — Prove the converter on Direct and add the allocation probes

**Objective.** The converter works over a real in-process carrier, and the converter's allocation
behaviour has facet-scoped probes with absolute limits.

**Inputs.** Stage 5 end-to-end proof.

**Actions.**

1. Add `Tests/Pontifex.Transport.Direct.Tests/RRUnreliableToRRReliableDirectTests.cs` (a loose test
   file) with `[Category("Direct.RRConverter.Integration")]`. Create `RRUnreliableDirectServer` and
   `RRUnreliableDirectClient`; initialize the outer server handler **before** starting the server,
   then start the server and the client; wrap both through
   `new RRUnreliableToRRReliableConverter().Convert(...)`; assert two ordered responses and
   `Finish(Normal)`, then a client cancel producing `Finish(Canceled)`, then a stop producing
   `Finish(Failed)` for a pending request; assert both converted transports report
   `TransportType.RRReliable`; use bounded timeouts and explicit events, never arbitrary sleeps.
2. Add the allocation group `Tests/Pontifex.Factory.Tests/RRConverter/Tests/Probes/` with
   `RRConverterAllocationTests.cs`, fixture `RRConverterAllocationTests`, and both categories
   `[Category("Factory.RRConverter")]` and `[Category("Factory.RRConverter.Allocation")]`.
   Cover:
   - an idle client pump and an idle server pump allocate exactly zero bytes after warm-up, measured
     with `GC.GetAllocatedBytesForCurrentThread()` on the test thread using the manual pump
     (`startPumpThread: false`, `PumpForTests`);
   - a delivery-report-only inbound segment, a keepalive-only poll/response, and a data segment each
     report bytes per segment; assert each is at or below the absolute ceiling committed in the test
     source (start at 4096 bytes per segment; lower it only with a measured justification in a
     test comment) and include the measured value in the assertion message;
   - a 1000-segment warm-up followed by a 10000-segment steady-state data run reports bytes per
     segment and asserts the same absolute ceiling.
   Under `#if DEBUG`, assert only that the measured values are non-negative and attach them, so the
   solution-wide Debug run stays deterministic; under `#else`, assert the zero and ceiling values.
3. Update `Tests/Pontifex.Factory.Tests/RRConverter/README.md` (groups, categories, run commands,
   the `Tests/Probes/` path) and `Coverage.md` with every probe and the measured values.
4. State in the README that the main filter excludes the allocation facet and that the strict run is
   `-c Release --filter "TestCategory=Factory.RRConverter.Allocation"`.

**Verification.**

- `dotnet build Pontifex.sln -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Transport.Direct.Tests/Pontifex.Transport.Direct.Tests.csproj --filter "TestCategory=Direct.RRConverter.Integration"` passes.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj -c Release --filter "TestCategory=Factory.RRConverter.Allocation"` passes.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter&TestCategory!=Factory.RRConverter.Allocation"` passes and selects no allocation fixture.

**Definition of done.** The converter works over Direct, the idle pumps allocate zero, every
measured segment stays under its committed ceiling, and the allocation facet is isolated from the
main filter.

**Risks / notes.** Direct uses real threads; use events and bounded timeouts. The ceiling is absolute
and lives in the test source, not in `Coverage.md`. The measurement includes the DM, inner transport,
and reused reliable core; the zero probes only cover the idle path where they do no work.

### Stage 7 — Write the implementation specification and finalize coverage

**Objective.** The normative implementation specification matches the finished code, coverage is
complete, and the full affected test set is green.

**Inputs.** Stages 1 to 6 complete.

**Actions.**

1. Create `Pontifex/Converters/RRUnreliable/Specification.md` as a complete implementation
   specification using exactly the nine sections of
   `TransportSpecificationsSpecification.md` section 3:
   - `1 Scope` with `1.1 References` to `RR/Reliable/Specification.md`,
     `RR/Unreliable/Specification.md`, and the shared `RR/Specification.md`;
   - `2 Normative language` verbatim;
   - `3 Contract`: the public converter type, construction, graph registration, and role dispatch;
   - `4 Scheme and negotiation`: scheme `none`, the three handshake envelopes in a `text` block,
     the frame-type table, validation order, retry policy, and timeout;
   - `5 Parameters`: every constant from `RRConverterProtocol` with type, unit, required flag,
     default, and meaning, plus the inherited TTLs and the equal-peers maximum rule;
   - `6 Lifecycle and teardown`: inner start/stop order, pump threads, one outstanding poll, hold
     checks, batch rules, session reaping, handler recycling, and stop propagation;
   - `7 Failure, deviations, and protection`: every bounded deviation with requirement, cause,
     impact, and handler tolerance, including the handshake/admission requirement of
     `RR/Specification.md` section 6.2 (the converter requires a handshake and a per-client session
     before any request is presented; no handler callback occurs before acceptance), the equal peer
     maximum, per-session server failure, long-poll hold, malformed-packet drop, and inbound-queue
     drop;
   - `8 Implementation-defined choices`: every open area of the reliable type and the shared RR
     specification, with the converter's choice, including allocation strategy and the DM/inner/core
     inclusion in the measured budget;
   - `9 Implementer checklist`: 5 to 20 imperative items covering every normative statement.
   Keep lines at or below 100 characters outside table rows and use the required heading form.
2. Walk the seven implementation-specification conformance criteria of
   `TransportSpecificationsSpecification.md` section 7 explicitly and record the result with
   evidence. Add machine checks: every `RRConverterProtocol` constant appears in section 5 and
   section 5 contains no other constant; headings are exactly `## 1.` through `## 9.`; the implementer
   checklist has 5 to 20 items; every deviation has all four fields; section 4 states the scheme;
   section 1.1 lists all three RR specifications.
3. Update `Tests/Pontifex.Factory.Tests/RRConverter/README.md` and `Coverage.md` to describe the
   current tree, groups, categories, every main-suite test, planned gaps, and deferred-by-design
   entries. Ensure the allocation facet is linked and the main run command excludes it. Update the
   Direct test's category documentation if it has one; a loose test needs no suite document.
4. Run the full affected test set. If a failure is pre-existing, compare it to the baseline recorded
   in Stage 1; otherwise fix it in this stage and record the change.

**Verification.**

- `dotnet build Pontifex.sln -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter&TestCategory!=Factory.RRConverter.Allocation"` passes.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj -c Release --filter "TestCategory=Factory.RRConverter.Allocation"` passes.
- `dotnet test Tests/Pontifex.Transport.Direct.Tests/Pontifex.Transport.Direct.Tests.csproj --filter "TestCategory=Direct.RRConverter.Integration"` passes.
- `dotnet test Pontifex.sln` passes, or every failure matches the Stage 1 baseline and is reported.
- `git diff --check` reports no whitespace errors.
- The specification has exactly one level-1 heading and sections `## 1.` through `## 9.`; every line
  outside a table is at most 100 characters.

**Definition of done.** The implementation specification is conformant and matches the code, both
the main and allocation runs are green, the Direct integration test is green, and the full solution
result is known.

**Risks / notes.** This stage may fix a behavioural defect revealed by the specification walk; add a
failing test first and record the change. Do not weaken the specification to match a defect.

## Global definition of done

- `RRUnreliableToRRReliableConverter` is public, registered in `ConvertersGraph.Default`, and
  converts both roles.
- The output transports derive from the existing `RRReliable` cores and pass the fake end-to-end
  suite for request/response/finish, reject, cancel, both TTLs, maximum-size delivery, duplicate
  suppression, two-client isolation, held-poll push, hold expiry, second-poll replacement, reaping
  and reconnect, per-session failure, stop, and ownership.
- The Direct integration test passes.
- `dotnet build Pontifex.sln -v minimal` is clean with warnings as errors.
- The full test suite is green or every failure is proven against the Stage 1 baseline.
- `Pontifex/Converters/RRUnreliable/Specification.md` is conformant to
  `TransportSpecificationsSpecification.md` section 3 and matches the implementation.
- `Tests/Pontifex.Factory.Tests/RRConverter/README.md` and `Coverage.md` describe the current
  structure, every test, the allocation facet, and the deferred entries.
- The converter-owned idle pump allocates zero bytes after warm-up; the measured data/ack/keepalive
  segments stay under the absolute per-segment ceiling committed in the allocation tests.
