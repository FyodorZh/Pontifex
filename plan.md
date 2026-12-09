# Implement RRUnreliable to RRReliable converter

## Goal

Add a built-in transport converter that turns any `IRRUnreliableClientTransport`/`IRRUnreliableServerTransport`
into an `IRRReliableClientTransport`/`IRRReliableServerTransport` by reusing the existing `RRReliable`
transport cores and carrying their frames over a lossless, ordered, duplicate-free link built from the
existing `DeliveryManager`. After the plan is complete, `ConvertersGraph.Default` resolves
`TransportType.RRUnreliable -> TransportType.RRReliable`, the converter is specified and covered by a
dedicated test suite. The converter-owned idle and control paths make no allocations after warm-up,
and the unavoidable end-to-end segment cost is measured against a committed absolute ceiling.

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
is the user side and may be called from another thread, but this design calls it on the same pump
thread as well. Its internal `SystemQueue<T>` is a plain `Queue<T>` and is not thread-safe.

The RR model has no connection and no server push channel: the server can only answer an inner
`RRUnreliable` request. The link therefore uses long polling. The client keeps exactly one empty
`Poll` segment outstanding, and the server holds its response handle until downlink data appears or a
hold deadline fires.

The converter handshake is a **direct physical segment**, not a delivery-managed message. The raw
converter puts its handshake inside the `DeliveryManager`; the RR converter cannot, because the
receiver must distinguish the handshake from delivery-managed packets before a DM exists on the
server session.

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
- **One pump thread per transport owns every `DeliveryManager` call.** The client transport owns one
  pump thread. The server transport owns one pump thread for all sessions. Carrier callbacks,
  application callbacks, and timers only enqueue work and signal the pump; they never touch a
  `DeliveryManager`, a link outbox, or a held inner response handle.
- **Allocation discipline on hot paths.** "Converter-owned" means allocations made by code under
  `Pontifex/Converters/RRUnreliable/`, excluding calls into `DeliveryManager`,
  `DeliverySortingManager`, `UnionDataList` pooling, the wrapped inner transport, the reused
  `RRReliable` core, and `ITimerFactory`. In the converter-owned steady state the pump **MUST NOT**
  allocate after warm-up. Concretely:
  - no lambdas, closures, `params` arrays, LINQ, boxing, or `string` formatting on a success path;
  - no `ConcurrentQueue<T>` or per-item linked nodes; use pre-sized `Queue<T>` instances owned by the
    pump thread, and lock-protected queues only at the producer boundaries;
  - no per-pump `List<T>`/array creation; reuse fields and `Clear()` them;
  - no per-segment `RRRequestHandler` allocation; reuse a fixed handler pool with delayed recycling;
  - no `ITimerFactory` use for the converter's own pumping; use one dedicated pump thread with a
    timed wait. `ITimerFactory` is used only by the reused `RRReliable` core for its TTLs;
  - no logging or `ToString()` on the success path; log only failures.
  Allocations in the handshake, session creation, and failure paths are allowed.
- Follow `Tests/RULES.md`. The main suite is a Test Suit with `README.md`, `Coverage.md`, one fixture
  per `*Tests.cs`, and one suite root category. Allocation tests form a separate Test Suit with their
  own root category so the main suite's default filter never selects them.
- All plan and report text is in English.

## Non-goals

- Changing `RRReliable` or `RRUnreliable` semantics, behaviour, interfaces, or implementations.
- Changing `DeliveryManager`, `DeliverySortingManager`, or the raw converter.
- Making `DeliveryManager`, the inner `RRUnreliable` transport, the `RRReliable` core, or
  `UnionDataList` pooling allocation-free. Their allocations are measured and documented as outside
  the converter-owned budget.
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
  Frames delivered before dispatch is enabled are buffered by the core's dispatch queue or dropped;
  `DeliveryManager` retransmits either way.
- `RRUnreliableFrame.MaxMessageCount` is 256 and `RRUnreliableFrame.ResponseOverheadBytes` is 7.
  Evidence: `Pontifex/Implementations/RR/Unreliable/RRUnreliableFrame.cs`.
- `DeliveryManager` computes `singleChunkMax = messageMax - 6 - 4`,
  `multiChunkMax = messageMax - 10 - 4`, and `DeliveryMaxByteSize = multiChunkMax * 255`.
  Evidence: `Pontifex/Utils/DeliveryManager/DeliveryManager.cs` and `MessagePacker.cs`.
- `DeliveryManager.ProcessIncoming` consumes and releases its input packet.
  `DeliveryManager.ProcessOutgoing` transfers ownership of every emitted packet to the supplied
  `IConsumer<UnionDataList>`; the consumer must release each packet on every path.
  Evidence: `Pontifex/Utils/DeliveryManager/IDeliveryManager.cs`, `DeliveryManager.cs`, and
  `DeliveryDispatcher.TryToDeliver`.
- `IRRUnreliableClientTransport.Request` consumes the payload on every non-throwing return, including
  non-`Ok` results. Evidence: `Pontifex/Abstractions/Transports/RR/Specification.md` section 11 and
  `RRUnreliableClientTransport.Request`.
- `RRRequestHandler.IsBound` is `internal` and visible to the converter because both live in
  `Pontifex`. Evidence: `Pontifex/Implementations/RR/RRRequestHandler.cs`.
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
     `HoldCheckPeriodMilliseconds = 100`, `SessionIdleTimeoutMilliseconds = 60000`,
     `MaxInFlightDataSegments = 4`, `SendQueueCapacity = 1024`,
     `InboundQueueCapacity = 1024`, `OutboxCapacity = 1024`,
     `DmOutputQueueCapacity = 4096`, `MaxDrainFrames = 2048`;
   - `DmMessageMaxByteSize(int innerMessageMaxByteSize)` returning
     `innerMessageMaxByteSize - 1`; throw `ArgumentOutOfRangeException` below 64;
   - `OuterMessageMaxByteSize(int innerMessageMaxByteSize)` implementing
     `multiChunkMax = (innerMessageMaxByteSize - 1) - 10 - 4`,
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
   - `TryParseHandshakeRequest`, `TryParseHandshakeAccepted`, and `TryParseHandshakeReject` returning
     `false` on any wrong element count, element type, version, name, non-positive maximum, or
     non-positive TTL.
   Layout: every physical payload starts with the frame-type byte. A handshake payload is
   `[type, short version, array name, int value, int ttlMs]`; a reject payload is
   `[type, short version, array name, array text?]`. Encode names as UTF-8
   `MultiRefByteArray` and decode with the same pattern as `ConverterHandshake.DecodeName`.
   Do not modify `Pontifex/Converters/RawUnreliable/ConverterHandshake.cs`.
2. Create the main suite `Tests/Pontifex.Factory.Tests/RRConverter/` with `README.md` declaring a
   **Test Suit**, the root subject `RRUnreliableToRRReliableConverter` plus the tightly coupled
   internals (`RRConverterProtocol`, `RRConverterLink`, the client and server wrappers), one root
   layer, the layer table, directory layout, category `Factory.RRConverter`, run and filter commands,
   how to add tests, out-of-scope list, and a link to `Tests/RULES.md`; and `Coverage.md` with the
   covered-tests table, a `## Planned` section, and a `## Deferred by design` section.
3. Add `Tests/Pontifex.Factory.Tests/RRConverter/Tests/RRConverterProtocolTests.cs` with fixture
   `RRConverterProtocolTests` and `[Category("Factory.RRConverter")]`. Cover:
   - data frame type round-trip and in-place prepend;
   - each handshake envelope round-trip, including a null reject text;
   - malformed element counts, wrong element types, wrong version, wrong name, non-positive
     maximum, non-positive TTL, and an unknown frame-type byte;
   - `OuterMessageMaxByteSize` against a real `DeliveryManager` built with
     `DmMessageMaxByteSize(innerMax)`, plus a boundary frame of exactly `MessageMaxByteSize` that
     the DM accepts and one byte more that it rejects with `MessageTooBig`;
   - hold values below, at, and above the 5000 ms cap, including a 200 ms TTL where the hold is
     100 ms, and a rejection for a 1 ms TTL;
   - the handshake retry and timeout constants are positive and ordered.
   Record every test in `Coverage.md`.
4. Run the existing full test suite once and record the baseline result in the stage completion
   report so later "pre-existing failure" claims have evidence. Do not change any test.

**Verification.**

- `dotnet build Pontifex/Pontifex.csproj -v minimal` succeeds with 0 warnings.
- `dotnet build Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj -v minimal` succeeds.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter"` passes.
- `dotnet test Pontifex.sln` runs to completion and its result is recorded.

**Definition of done.** The protocol compiles, its tests pass, every constant used by later stages is
defined, and the baseline test result is recorded.

**Risks / notes.** `RRReliableFrame.MaxOverheadBytes` is internal; the converter is in the same
assembly. Do not duplicate `RRUnreliableFrame` constants. The size formula is conservative only
because of `DeliveryManager`'s safety margin; the boundary test is the proof.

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
     `DeliverySortingManager(dm)`, and `RetryDeliveryScheduler(TimeSpan.FromSeconds(30))`;
   - `int DeliveryMaxByteSize => _dm.DeliveryMaxByteSize`;
   - `SendResult Enqueue(UnionDataList frame)`: a thread-safe, bounded
     `Queue<UnionDataList>` (`RRConverterProtocol.SendQueueCapacity`) guarded by one lock; on
     success the link owns the frame, on `BufferOverflow` the caller still owns and releases it;
   - `void ProcessIncoming(UnionDataList dmPacket)`: pump-thread only; call `_dm.ProcessIncoming`;
     a malformed packet is logged and dropped, never a link failure; the sorter delivers complete
     user frames through `onUserFrame` on this thread;
   - `RRConverterLinkStatus Pump(DateTime nowUtc, IConsumer<UnionDataList> dmPackets)`:
     pump-thread only; drain queued frames into `_dm.ScheduleDelivery`, call
     `_dm.ProcessOutgoing` with a link-owned reusable consumer that forwards packets to
     `dmPackets`, and return `Failed` after a permanent sorter or dispatcher failure;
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
   - `Clear` releases queued frames and prevents delivery;
   - allocation probe: an idle `Pump` with an empty queue allocates zero bytes after warm-up,
     measured with `GC.GetAllocatedBytesForCurrentThread()`.
   Record every test in `Coverage.md`.
5. Update `Tests/Pontifex.Factory.Tests/RRConverter/Coverage.md`.

**Verification.**

- `dotnet build Pontifex/Pontifex.csproj -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter"` passes.
- The allocation probes assert zero-byte deltas.

**Definition of done.** The link alone proves ordered, lossless, duplicate-free delivery, drops
malformed packets without failing, reports permanent failure, and its idle pump path allocates
nothing.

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
     bool startPumpThread)` passing `inner.Name`, `inner.ServerEndPoint`, `inner.RequestTtl`,
     `loggerOverride ?? inner.Log`, `memoryOverride ?? inner.Memory`, and `timerFactory` to the
     base; store `timeProvider ?? UtcNowDateTimeProvider.Instance`; construct the link with
     `RRConverterProtocol.DmMessageMaxByteSize(inner.MessageMaxByteSize)`;
   - `public override int MessageMaxByteSize => RRConverterProtocol.OuterMessageMaxByteSize(inner.MessageMaxByteSize)`;
   - `protected override bool StartCarrier()`: start the pump thread unless `startPumpThread` is
     false; call `inner.Start`; if it returns `false`, stop the pump and return `false`; then
     enqueue the handshake request and signal the pump; return `true`;
   - `protected override void StopCarrier(StopReason reason)`: set a stopping flag; stop the inner
     first so no more carrier callbacks can arrive; signal and join the pump thread unless the
     current thread is the pump thread; then dispose the link, clear the send and inbound queues,
     release every queued payload, and clear the handler pool;
   - `protected override SendResult SendFrame(UnionDataList frame)`: if not running, release the
     frame and return the appropriate `NotConnected`/`Error`; before handshake acceptance enqueue to
     the lock-protected pre-handshake queue; after acceptance call `link.Enqueue`; return the
     link's result; on a non-`Ok` result the wrapper retains and releases the frame;
   - pump thread: `AutoResetEvent` with a timed wait of `PumpPeriodMilliseconds`; each iteration
     swaps and drains the lock-protected inbound queue (producers are carrier callbacks; the pump
     swaps the queue under its lock and drains outside), handles handshake frames and data frames, pumps the link
     into a pre-sized DM output queue, sends `Data` segments for queued DM packets, ensures exactly
     one `Poll` segment is outstanding, checks the handshake retry/deadline and the poll watchdog,
     recycles completed handlers whose `IsBound` is false, and maps `RRConverterLinkStatus.Failed`
     to `Fail(new TextFail(Name, "converter link failed"))`;
   - handshake: send the request every `HandshakeRetryMilliseconds`; after
     `HandshakeTimeoutMilliseconds` fail with `new TimeOut(Name)`; on a reject map
     `ProtocolMismatch`/`HandshakeRejected` as the raw converter does;
   - segment handlers: a fixed pool of
     `LinkRequestHandler : RRRequestHandler, IRRUnreliableRequestHandler` instances, one per
     in-flight segment, sized `MaxInFlightDataSegments + 2`; `Response` only appends the payload to
     the thread-safe inbound queue and marks the segment complete; it never recycles itself. The
     pump recycles a completed handler only when `IsBound` is false;
   - the poll watchdog replaces a poll after `inner.RequestTtl` without a response;
   - `internal void PumpForTests()` runs one pump iteration synchronously;
   - `internal int InFlightSegmentCountForTests` and `internal bool HandshakeAcceptedForTests` expose
     only what tests must observe.
2. Create `Tests/Pontifex.Factory.Tests/RRConverter/Harness/FakeRRUnreliableNetwork.cs` with:
   - `FakeRRUnreliableClient : RRUnreliableClientTransport` and
     `FakeRRUnreliableServer : RRUnreliableServerTransport` over a synchronous in-process carrier;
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
   - handshake timeout at exactly the deadline fails with `TimeOut`;
   - version, name, and maximum mismatch fail with `ProtocolMismatch`;
   - one request frame is sent once after `Request` returns `Ok`;
   - a downlink response is delivered to the outer handler in order;
   - a lost poll is replaced after the watchdog deadline;
   - a held poll timeout produces a keepalive and a replacement poll;
   - stop schedules `Finish(Failed)` before `onStopped`, stops the inner first, and releases every
     queued frame;
   - allocation probe: an idle pump with an empty queue allocates zero converter-owned bytes after
     warm-up; a keepalive-only pump stays under the allocation suite's per-segment ceiling.
   Record every test in `Coverage.md`.
4. Update `Coverage.md`.

**Verification.**

- `dotnet build Pontifex/Pontifex.csproj -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter"` passes.
- The allocation probes assert zero-byte deltas.

**Definition of done.** The client wrapper accepts reliable requests, performs the handshake,
maintains the long poll, delivers downlink frames, handles loss and watchdog expiry, and stops
according to the reliable contract without leaking queued payloads.

**Risks / notes.** The inner transport may invoke `Response` synchronously inside `Request` before it
returns; the handler only enqueues, so this is safe. Never recycle a handler from `Response`: the
inner transport unbinds it after the callback returns. The pump thread is the only caller of
`link.Pump`/`ProcessIncoming`.

### Stage 4 — Implement the server converter, register it, and prove end-to-end conversion

**Objective.** The server wrapper owns per-client sessions and polls on one pump thread, the
converter is registered in the default graph, and a client and server convert end-to-end over the
fake inner network.

**Inputs.** Stage 3 client wrapper and the fake network.

**Actions.**

1. Create `Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableServer.cs` with
   `internal sealed class RRUnreliableToRRReliableServer : RRReliableServerTransport`:
   - constructor `(IRRUnreliableServerTransport inner, IMemoryRental? memoryOverride,
     ILogger? loggerOverride, ITimerFactory? timerFactory, IDateTimeProvider? timeProvider,
     bool startPumpThread)` passing `inner.Name`, `inner.ResponseTtl`, the logger/memory, and
     `timerFactory` to the base; store the clock; create the session registry;
   - `public override int MessageMaxByteSize => RRConverterProtocol.OuterMessageMaxByteSize(inner.MessageMaxByteSize)`;
   - `protected override bool StartCarrier()`: `StartDispatch()`; start the pump thread unless
     `startPumpThread` is false; `inner.Init(linkHandler)`; `inner.Start(...)`; if any step fails,
     stop the pump, stop dispatch, and return `false`;
   - `protected override void StopCarrier(StopReason reason)`: set a stopping flag; stop the inner
     first; signal and join the pump thread unless the current thread is the pump thread; then
     remove and dispose every session, release its outbox and held handle, and `StopDispatch()`;
   - `protected override SendResult SendFrame(IEndPoint destination, UnionDataList frame)`:
     resolve the session under the registry lock; enqueue the frame into the session outbox
     (`RRConverterProtocol.OutboxCapacity`), signal the pump, and return `Ok` or `BufferOverflow`;
     on failure the caller retains and releases the frame; return `Error` and a released frame when
     the session is gone;
   - `linkHandler.OnRequested(client, request, response)`: parse the frame type. A handshake
     request is answered by the pump. A `Data` or `Poll` segment is enqueued with the response
     handle into the session inbox and the pump is signalled; return `true`. If the inbox is full,
     return `false` so the inner transport silently rejects and the client retries. Never touch the
     `DeliveryManager` on this thread;
   - server pump thread: one `AutoResetEvent`, timed wait `HoldCheckPeriodMilliseconds`; each
     iteration copies session references into a reusable pre-sized list under the registry lock,
     then for each session drains its inbox, processes handshake/data/poll frames, pumps the link
     into the outbox, sends a downlink batch on the oldest available response handle (the held poll
     first, then the current data segment), checks the hold deadline
     (`RRConverterProtocol.HoldMilliseconds`), and reaps sessions idle beyond
     `SessionIdleTimeoutMilliseconds`;
   - downlink batch rule: each inner response message carries exactly one DM packet prefixed with
     `RRConverterFrameType.Data`; before the first send call
     `response.SetMessageCount(n)` where `n` is `1..RRUnreliableFrame.MaxMessageCount`; if a send
     returns non-`Ok`, stop, requeue the unsent packets in order, and clear the handle; a batch
     with no downlink work sends one `Poll` keepalive;
   - hold rule: at most one held poll per session; a new poll while one is held answers the old
     with a keepalive and replaces it; hold expiry sends a keepalive and releases the handle;
   - failure rule: `RRConverterLinkStatus.Failed` closes the affected converter session, removes it
     from the registry, disposes its link/outbox/handle, and calls `OnSessionClosed(source)`; the
     other sessions keep running;
   - `internal void PumpForTests()` runs one pump iteration synchronously;
   - no per-segment timer, no per-session pump thread, no server-global mutable batch array: the
     pump thread owns one reusable batch array and reuses it for every session.
2. Create `Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableConverter.cs` with
   `public sealed class RRUnreliableToRRReliableConverter : ITransportConverter`,
   `From => TransportType.RRUnreliable`, `To => TransportType.RRReliable`, and `Convert` dispatching
   an `IRRUnreliableClientTransport` to the client wrapper and an
   `IRRUnreliableServerTransport` to the server wrapper; throw `ArgumentException` otherwise.
   Mirror the raw converter's memory/logger override handling and pass `null` for the timer, clock,
   and `startPumpThread` arguments so production uses the defaults.
3. Register the converter in the existing `ConvertersGraph.Default` initializer in
   `Pontifex/Converters/ConvertersGraph.cs`; do not assign the readonly field.
4. Update `Tests/Pontifex.Factory.Tests/ConvertersGraphTests.cs`: add
   `Default_HasSingleConversionFromRRUnreliableToRRReliable` (path true, length 1),
   `Default_TryConvert_FromRRUnreliableToRRReliable_ReturnsAConverter`, and
   `Default_StillHasNoPathFromRRUnreliableToRawReliable`; keep every existing test unchanged.
5. Add `Tests/Pontifex.Factory.Tests/RRConverter/Tests/RRUnreliableToRRReliableServerTests.cs` with
   fixture `RRUnreliableToRRReliableServerTests` and
   `Tests/Pontifex.Factory.Tests/RRConverter/Tests/RRUnreliableToRRReliableTests.cs` with fixture
   `RRUnreliableToRRReliableTests`, both `[Category("Factory.RRConverter")]`. Cover:
   - server `Init`/`Start`/`Stop` lifecycle and failed start with no callbacks;
   - end-to-end request, two ordered responses, `Finish(Normal)`;
   - `Reject` produces `Finish(Rejected)`;
   - cancel produces one `Finish(Canceled)` and later server handle calls return `Error`;
   - request TTL and response TTL produce `Finish(Failed)`;
   - duplicate `Data` segments produce one `OnRequested`;
   - two clients keep independent sessions and handlers;
   - a held poll sends an asynchronous response immediately without waiting for a new client segment;
   - hold expiry sends a keepalive and preserves the outbox;
   - a second poll replaces the first without leaking it;
   - idle session reaping closes the converter session and the outer handles, and a later client
     from the same endpoint starts a fresh session;
   - a permanent link failure closes only the affected session;
   - buffer ownership: every inbound/outbound payload is released exactly once on success, drop,
     and stop paths;
   - converter graph registration and `TryConvert` output type;
   - allocation probe: an idle server pump with no sessions allocates zero converter-owned bytes
     after warm-up; a keepalive-only server segment stays under the allocation suite's per-segment
     ceiling.
   Record every test in `Coverage.md`.
6. Update `Coverage.md`.

**Verification.**

- `dotnet build Pontifex.sln -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter"` passes.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "FullyQualifiedName~ConvertersGraphTests"` passes.
- The allocation probe asserts a zero-byte delta.

**Definition of done.** The default graph exposes `RRUnreliable -> RRReliable`, and the end-to-end
fake network proves request/response/finish, rejection, cancellation, TTLs, duplicate suppression,
client isolation, held-poll push, hold expiry, second-poll replacement, reaping and reconnect,
per-session failure, ownership, and graph registration.

**Risks / notes.** `OnRequested` runs on the inner carrier thread and only enqueues; the pump answers.
A response handle used by `OnRequested` may be answered asynchronously from the pump thread, which
the inner contract allows. Lock order: registry lock, then session inbox/outbox locks, then link
(pump-thread-only); never call an outer handler while any lock is held.

### Stage 5 — Prove the converter on Direct and add the allocation suite

**Objective.** The converter works over a real in-process carrier, and the converter-owned
allocation behaviour has an independent test suite with absolute limits.

**Inputs.** Stage 4 end-to-end proof.

**Actions.**

1. Add `Tests/Pontifex.Transport.Direct.Tests/RRUnreliableToRRReliableDirectTests.cs` (a loose test
   file, `[Category("Direct.RRConverter")]`) that:
   - creates `RRUnreliableDirectServer` and `RRUnreliableDirectClient`;
   - initializes the outer server handler **before** starting the server, then starts the client;
   - wraps both through `new RRUnreliableToRRReliableConverter().Convert(...)`;
   - asserts two ordered responses and `Finish(Normal)`, then a client cancel producing
     `Finish(Canceled)`, then a stop producing `Finish(Failed)` for a pending request;
   - asserts both converted transports report `TransportType.RRReliable`;
   - uses bounded timeouts and explicit events, never arbitrary sleeps.
2. Create the allocation suite `Tests/Pontifex.Factory.Tests/RRConverterAllocation/` with its own
   `README.md` (Test Suit, root category `Factory.RRConverterAllocation`) and `Coverage.md`.
   Add `Tests/RRConverterAllocationTests.cs` with fixture `RRConverterAllocationTests` and
   `[Category("Factory.RRConverterAllocation")]`. Cover:
   - an idle client pump and an idle server pump allocate zero bytes after warm-up, measured with
     `GC.GetAllocatedBytesForCurrentThread()`;
   - a delivery-report-only inbound segment and a keepalive-only poll/response stay under the
     per-segment ceiling;
   - a 1000-segment warm-up followed by a 10000-segment steady-state run reports bytes per segment;
     assert the result does not exceed the absolute ceiling committed in the test source (start at
     4096 bytes per segment; lower it only with a measured justification in the test comment) and
     include the measured value in the assertion message.
   State in the README that the suite is excluded from the main category and is run with
   `-c Release`, matching the repository's existing allocation-test convention.
3. Add the allocation suite and the Direct test to the final coverage reports; do not edit the
   plan during execution.

**Verification.**

- `dotnet build Pontifex.sln -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Transport.Direct.Tests/Pontifex.Transport.Direct.Tests.csproj --filter "TestCategory=Direct.RRConverter"` passes.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj -c Release --filter "TestCategory=Factory.RRConverterAllocation"` passes.
- The main suite filter still passes and does not select the allocation suite:
  `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter"` passes.

**Definition of done.** The converter works over Direct, every allocation probe passes, the
steady-state segment budget is under its committed absolute ceiling, and the allocation suite has its
own root category and is excluded from the main filter.

**Risks / notes.** Direct uses real threads; use events and bounded timeouts. The allocation ceiling
is absolute and lives in the test source, not in `Coverage.md`, so it cannot become self-referential.
The measured budget includes `DeliveryManager`, the inner transport, and the reused reliable core;
the zero probes isolate the converter-owned paths.

### Stage 6 — Write the implementation specification and finalize coverage

**Objective.** The normative implementation specification matches the finished code, coverage is
complete for both suites, and the full affected test set is green.

**Inputs.** Stages 1 to 5 complete.

**Actions.**

1. Create `Pontifex/Converters/RRUnreliable/Specification.md` as a complete implementation
   specification using exactly the nine sections of
   `TransportSpecificationsSpecification.md` section 3:
   - `1 Scope` and `1.1 References` to the `RRReliable` and `RRUnreliable` type specifications;
   - `2 Normative language` verbatim;
   - `3 Contract`: the public converter type, construction, graph registration, and the role
     dispatch;
   - `4 Scheme and negotiation`: the three handshake envelopes in a `text` block, the frame-type
     table, validation order, retry policy, and timeout;
   - `5 Parameters`: every constant from `RRConverterProtocol` with type, unit, required flag,
     default, and meaning, plus the inherited TTLs and the equal-peers maximum rule;
   - `6 Lifecycle and teardown`: inner start/stop order, pump threads, the one outstanding poll,
     hold checks, batch rules, session reaping, and handler recycling;
   - `7 Failure, deviations, and protection`: every bounded deviation (equal peer maximum, per-session
     server failure, long-poll hold, malformed-packet drop) with requirement, cause, impact, and
     handler tolerance;
   - `8 Implementation-defined choices`: every open area of the reliable type and the shared RR
     specification, with the converter's choice, including allocation strategy and the DM/inner/outer
     core exemption;
   - `9 Implementer checklist`: 5 to 20 imperative items covering every normative statement.
   Keep lines at or below 100 characters outside table rows and use the required heading form.
2. Walk the seven implementation-specification conformance criteria of
   `TransportSpecificationsSpecification.md` section 7 explicitly and record the result in the stage
   completion report. Fix any section that fails.
3. Update `Tests/Pontifex.Factory.Tests/RRConverter/README.md` and `Coverage.md` to describe the
   current tree, groups, categories, every main-suite test, planned gaps, and deferred-by-design
   entries. Ensure the allocation suite is linked as a separate suite and the main run command
   excludes it. Update the Direct test's category documentation if it has one; a loose test needs no
   suite document.
4. Run the full affected test set. If a failure is pre-existing, compare it to the Stage 1 baseline
   before claiming it; otherwise fix it in this stage and record the change.

**Verification.**

- `dotnet build Pontifex.sln -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter"` passes.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj -c Release --filter "TestCategory=Factory.RRConverterAllocation"` passes.
- `dotnet test Tests/Pontifex.Transport.Direct.Tests/Pontifex.Transport.Direct.Tests.csproj --filter "TestCategory=Direct.RRConverter"` passes.
- `dotnet test Pontifex.sln` passes, or every failure matches the Stage 1 baseline and is reported.
- `git diff --check` reports no whitespace errors.
- The specification has exactly one level-1 heading and sections `## 1.` through `## 9.`; every line
  outside a table is at most 100 characters.

**Definition of done.** The implementation specification is conformant and matches the code, both
suites and the Direct test are recorded and green, and the full solution result is known.

**Risks / notes.** This stage changes documentation and verification only. If the specification walk
reveals a behavioural defect, fix it with a failing test first and record it; do not silently weaken
the specification.

## Global definition of done

- `RRUnreliableToRRReliableConverter` is public, registered in `ConvertersGraph.Default`, and
  converts both roles.
- The output transports derive from the existing `RRReliable` cores and pass the fake end-to-end
  suite for request/response/finish, reject, cancel, both TTLs, duplicate suppression, two-client
  isolation, held-poll push, hold expiry, second-poll replacement, reaping and reconnect,
  per-session failure, stop, and ownership.
- The Direct integration test passes.
- `dotnet build Pontifex.sln -v minimal` is clean with warnings as errors.
- The full test suite is green or every failure is proven against the Stage 1 baseline.
- `Pontifex/Converters/RRUnreliable/Specification.md` is conformant to
  `TransportSpecificationsSpecification.md` section 3 and matches the implementation.
- `Tests/Pontifex.Factory.Tests/RRConverter/README.md` and `Coverage.md`, and the separate
  allocation suite's README and coverage, describe the current structure and record every test.
- The converter-owned idle pump path allocates zero bytes after warm-up; ack-only, keepalive-only,
  and data segments stay under the absolute per-segment ceiling committed in the allocation test.
