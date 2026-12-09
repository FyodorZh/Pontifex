# Implement RRUnreliable to RRReliable converter

## Goal

Add a built-in transport converter that turns any `IRRUnreliableClientTransport`/`IRRUnreliableServerTransport`
into an `IRRReliableClientTransport`/`IRRReliableServerTransport` by reusing the existing `RRReliable`
transport cores and carrying their frames over a lossless, ordered, duplicate-free link built from the
existing `DeliveryManager`. After the plan is complete, `ConvertersGraph.Default` resolves
`TransportType.RRUnreliable -> TransportType.RRReliable`, the converter is specified and covered by a
dedicated test suite, and the converter's own steady-state segment path makes no allocations.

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
pattern: wrap an unreliable transport in a `DeliveryManager`, run a converter handshake as the first
managed message, and expose the reliable type. This plan follows the same pattern for the RR family,
but the reliable side is the existing `RRReliable` core rather than a new endpoint implementation.

`Pontifex/Utils/DeliveryManager` provides acking, retransmission, chunking/reassembly, duplicate
suppression, ordered delivery (`DeliverySortingManager`), and retry exhaustion. Its
`ProcessIncoming` and `ProcessOutgoing` methods **MUST** be called from one thread per manager. Its
internal `SystemQueue<T>` is a plain `Queue<T>` and is not thread-safe, so every `DeliveryManager`
call in this converter is guarded by one lock.

The RR model has no connection and no server push channel: the server can only answer an inner
`RRUnreliable` request. The link therefore uses long polling: the client keeps exactly one empty
`Poll` segment outstanding, and the server holds its response handle until downlink data appears or a
hold deadline fires.

## Constraints

- Target `netstandard2.1`, `LangVersion` 9, `Nullable` enable, `ImplicitUsings` disable, and
  `TreatWarningsAsErrors` true for `Pontifex/Pontifex.csproj`. Match the existing code style.
- Add no public API beyond `RRUnreliableToRRReliableConverter`. Internal helpers stay `internal`.
- The only permitted change to an existing production type is the additive protected member
  `RRReliableClientTransport.PendingRequestCount` (see Stage 3). Do not change existing behaviour.
- Do not change the raw converter, its handshake name (`converter`), or its wire format.
- The output transport **MUST** derive from `RRReliableClientTransport` /
  `RRReliableServerTransport`; do not reimplement `RRReliable` semantics.
- The link **MUST** reuse `Pontifex.Delivery.DeliveryManager`,
  `Pontifex.Delivery.DeliverySortingManager`, and `Pontifex.Delivery.RetryDeliveryScheduler`.
- Inherit the outer `RequestTtl` from `inner.RequestTtl` and the outer `ResponseTtl` from
  `inner.ResponseTtl`. Do not add TTL configuration.
- Require both peers to report the same computed `MessageMaxByteSize`. Reject a mismatch during the
  handshake instead of renegotiating; `MessageMaxByteSize` is immutable.
- Serialize every `DeliveryManager` call with one `lock` per link, and never invoke an outer
  handler while that lock is held.
- **Allocation discipline on hot paths.** The hot path is one steady-state segment: client pump,
  client inbound dispatch, server segment servicing, held-poll send, and keepalive send. In that
  path the converter **MUST NOT** allocate after warm-up, except allocations performed inside
  `DeliveryManager`, `UnionDataList` pooling, or the wrapped inner transport. Concretely:
  - no lambdas, closures, `params` arrays, LINQ, boxing, or `string` formatting on a success path;
  - no `ConcurrentQueue<T>` or per-item linked nodes; use a pre-sized `Queue<T>` under the link lock;
  - no per-pump `List<T>`/array creation; reuse fields and `Clear()` them;
  - no per-segment `RRRequestHandler` allocation; reuse a small handler pool;
  - no per-segment `ITimerFactory.Schedule`; use one periodic pump timer per client transport and one
    periodic hold-check timer per server transport, rescheduled by their callbacks;
  - no logging or `ToString()` on the success path; log only failures.
  Allocations in the handshake, session creation, and failure paths are allowed.
- Follow `Tests/RULES.md`. Create a dedicated Test Suit with `README.md`, `Coverage.md`, one fixture
  per `*Tests.cs`, one suite root category, and no mocking library.
- The implementation specification follows the nine-section structure of
  `Pontifex/Abstractions/Transports/TransportSpecificationsSpecification.md` section 3.
- All plan and report text is in English.

## Non-goals

- Changing `RRReliable`, `RRUnreliable`, `DeliveryManager`, or the raw converter.
- Making `DeliveryManager` or the inner `RRUnreliable` transport allocation-free. Their allocations
  are measured and documented as outside the converter's budget.
- A bespoke ack/retry protocol in place of `DeliveryManager`.
- Public configuration for polling, hold time, outbox capacity, or TTLs.
- UDP or TCP carrier integration. Direct integration is sufficient for the end-to-end gate.
- Persistence, reconnection inside the converter, security, compression, or authentication.
- Fixing the raw converter's unsynchronized `DeliveryManager.ScheduleDelivery` calls. Record it as a
  follow-up observation, do not change it in this plan.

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
  Therefore the converter starts the inner transport inside `StartCarrier` and accepts that frames
  delivered before dispatch is enabled are dropped and retransmitted by `DeliveryManager`.
- `RRUnreliableFrame.MaxMessageCount` is 256 and `RRUnreliableFrame.ResponseOverheadBytes` is 7.
  Evidence: `Pontifex/Implementations/RR/Unreliable/RRUnreliableFrame.cs`.
- `DeliveryManager` computes `singleChunkMax = messageMax - 6 - 4`,
  `multiChunkMax = messageMax - 10 - 4`, and `DeliveryMaxByteSize = multiChunkMax * 255`.
  Evidence: `Pontifex/Utils/DeliveryManager/DeliveryManager.cs` and `MessagePacker.cs`.
- `DeliveryManager.ProcessIncoming` and `ProcessOutgoing` release the `UnionDataList` they are given.
  Evidence: `Pontifex/Utils/DeliveryManager/IDeliveryManager.cs` and `DeliveryManager.cs`.
- `IRRUnreliableClientTransport.Request` consumes the payload on every non-throwing return, including
  non-`Ok` results. Evidence: `Pontifex/Abstractions/Transports/RR/Specification.md` section 11 and
  `RRUnreliableClientTransport.Request`.
- `Tests/Pontifex.Factory.Tests` can see `Pontifex` internals. Evidence: the `InternalsVisibleTo`
  entry in `Pontifex/Pontifex.csproj`.
- `Tests/Pontifex.Transport.Direct.Tests` can see both `Pontifex` and `Pontifex.Transport.Direct`
  internals. Evidence: the `InternalsVisibleTo` entries in both project files.
- `dotnet build Pontifex.sln` succeeds on the machine with SDK 10.0.102. Evidence: baseline build run
  before the plan was written.

## Prerequisites

- Git branch `pontifex-2.0-features/RRUnreliable2RRReliable` checked out.
- .NET SDK 10.0.102 or later, matching the existing solution.
- No uncommitted changes outside `plan.md` before execution starts.
- The `plan.md` audit loop has completed with `Plan is implementation ready`.

## Stages

### Stage 1 — Freeze the segment protocol, handshake, size math, and implementation specification

**Objective.** The physical segment contract, handshake, size formulas, and the implementation
specification are fixed and unit-tested before any transport or link code exists.

**Inputs.** Clean branch; baseline build green.

**Actions.**

1. Create `Pontifex/Converters/RRUnreliable/Link/RRConverterProtocol.cs` in namespace
   `Pontifex.Converters` with:
   - `internal enum RRConverterFrameType : byte { Data = 0, HandshakeRequest = 1,
     HandshakeAccepted = 2, HandshakeReject = 3, Poll = 4 }`;
   - `internal static class RRConverterProtocol` with `Version = 1`, `Name = "rr-converter"`,
     `MaxBatchMessageCount = 256`;
   - `DmMessageMaxByteSize(int innerMessageMaxByteSize)` returning `innerMessageMaxByteSize - 1`;
   - `OuterMessageMaxByteSize(int innerMessageMaxByteSize)` implementing
     `multiChunkMax = (innerMessageMaxByteSize - 1) - 10 - 4`,
     `dmDeliveryMax = multiChunkMax * 255`, and
     `outer = dmDeliveryMax - RRReliableFrame.MaxOverheadBytes - 1`; throw
     `ArgumentOutOfRangeException` when the result is below 1;
   - `HoldMilliseconds(int clientRequestTtlMs, int serverResponseTtlMs)` returning
     `Math.Clamp(Math.Min(clientRequestTtlMs, serverResponseTtlMs) / 2, 250, 5000)`;
   - `EncodeData(UnionDataList dmPacket)` that prepends `(byte)RRConverterFrameType.Data` in place;
   - `TryPopFrameType(UnionDataList frame, out RRConverterFrameType type)` that pops the first byte;
   - `BuildHandshakeRequest(int outerMessageMax, int requestTtlMs)`,
     `BuildHandshakeAccepted(int outerMessageMax, int responseTtlMs)`, and
     `BuildHandshakeReject(string? text)` returning `MemoryRental.Shared.CollectablePool`
     `UnionDataList` instances;
   - `TryParseHandshakeRequest`, `TryParseHandshakeAccepted`, and `TryParseHandshakeReject` returning
     `false` on any wrong element count, element type, version, name, non-positive maximum, or
     non-positive TTL.
   Layout: every physical payload starts with the frame-type byte. A handshake payload is
   `[type, short version, array name, int value, int ttlMs]`; a reject payload is
   `[type, short version, array name, array text?]`. Encode names as UTF-8
   `MultiRefByteArray` and decode with the same pattern as `ConverterHandshake.DecodeName`.
   Do not modify `Pontifex/Converters/RawUnreliable/ConverterHandshake.cs`.
2. Create `Pontifex/Converters/RRUnreliable/Specification.md` as a complete implementation
   specification, not a draft. Use exactly the nine sections of
   `TransportSpecificationsSpecification.md` section 3: `1 Scope` with `1.1 References` to the
   `RRReliable` type specification and the `RRUnreliable` type specification; `2 Normative language`
   verbatim; `3 Contract`; `4 Scheme and negotiation` with the three envelopes in a `text` block and
   the validation order; `5 Parameters` with one row per internal constant and the inherited TTLs;
   `6 Lifecycle and teardown` covering the inner start/stop, the one outstanding poll, the hold
   timer, and the server session reaping; `7 Failure, deviations, and protection` naming every
   bounded deviation (equal peer maximum requirement, per-session server failure, long-poll hold);
   `8 Implementation-defined choices` covering every open area of the reliable type, including the
   wire correlation, retry schedule, hold duration, outbox capacity, and allocation strategy; and
   `9 Implementer checklist` with 5 to 20 imperative items. State that allocations inside
   `DeliveryManager` and the inner transport are outside the converter's allocation budget.
   Keep lines at or below 100 characters outside table rows.
3. Create the suite directory `Tests/Pontifex.Factory.Tests/RRConverter/` with:
   - `README.md` declaring a **Test Suit**, root subject
     `RRUnreliableToRRReliableConverter` and its tightly coupled internals (`RRConverterProtocol`,
     `RRConverterLink`, `RRUnreliableToRRReliableClient`, `RRUnreliableToRRReliableServer`), one root
     layer, the layer table, directory layout, category `Factory.RRConverter`, run/filter commands,
     how to add tests, out-of-scope list, and a link to `Tests/RULES.md`;
   - `Coverage.md` with the layer identity, contract links, the covered-tests table, a
     `## Planned` section, and a `## Deferred by design` section. Record every test added in this
     stage.
4. Add `Tests/Pontifex.Factory.Tests/RRConverter/Tests/RRConverterProtocolTests.cs` with fixture
   `RRConverterProtocolTests` and `[Category("Factory.RRConverter")]`. Cover:
   - data frame type round-trip and in-place prepend;
   - each handshake envelope round-trip, including a null reject text;
   - malformed element counts, wrong element types, wrong version, wrong name, non-positive
     maximum, and non-positive TTL;
   - `OuterMessageMaxByteSize` equals `DeliveryManager.DeliveryMaxByteSize -
     RRReliableFrame.MaxOverheadBytes - 1` when a real `DeliveryManager` is built with
     `DmMessageMaxByteSize(innerMax)`;
   - hold clamping at the 250 ms and 5000 ms bounds and the half-TTL case;
   - `TryPopFrameType` on a prebuilt frame does not allocate, measured with
     `GC.GetAllocatedBytesForCurrentThread()` after one warm-up call.
5. Update `Tests/Pontifex.Factory.Tests/ConvertersGraphTests.cs` only if a later stage needs it; do
   not add the converter to the graph in this stage.

**Verification.**

- `dotnet build Pontifex/Pontifex.csproj -v minimal` succeeds with 0 warnings.
- `dotnet build Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj -v minimal` succeeds.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter"` passes.
- `wc -L Pontifex/Converters/RRUnreliable/Specification.md` reports at most 100 except for table
  rows; inspect any long line and wrap non-table text.
- The specification has exactly one level-1 heading and sections `## 1.` through `## 9.`.

**Definition of done.** The protocol compiles, its tests pass, the allocation probe for
`TryPopFrameType` reports zero bytes, and the implementation specification is complete enough for a
reviewer to implement Stages 2 to 5 from it.

**Risks / notes.** `RRReliableFrame.MaxOverheadBytes` is internal; the converter is in the same
assembly. Do not duplicate `RRUnreliableFrame` constants; reference them. The hold formula must never
exceed either inner TTL after the safety division.

### Stage 2 — Implement the delivery link core

**Objective.** A transport-independent link turns scheduled outer frames into ordered, deduplicated,
retransmitted DM packets and delivers ordered user frames, with a reusable allocation-free pump path.

**Inputs.** Stage 1 protocol and specification.

**Actions.**

1. Create `Pontifex/Converters/RRUnreliable/Link/RRConverterLink.cs` in namespace
   `Pontifex.Converters` with `internal sealed class RRConverterLink`:
   - constructor `(IMemoryRental memory, ILogger logger, int dmMessageMaxByteSize)`; construct
     `DeliveryManager(dmMessageMaxByteSize, memory.ByteArraysPool, memory.CollectablePool)`,
     `DeliverySortingManager(dm)`, and `RetryDeliveryScheduler(TimeSpan.FromSeconds(30))`;
   - `int DeliveryMaxByteSize => _dm.DeliveryMaxByteSize`;
   - `SendResult Schedule(UnionDataList frame)` calling `_dm.ScheduleDelivery` under one `_gate`
     lock; ownership transfers to the DM on every return;
   - `RRConverterLinkStatus ProcessIncoming(UnionDataList dmPacket, IConsumer<UnionDataList> userFrames)`
     calling `_dm.ProcessIncoming` under `_gate`, then draining any queued user frames after
     releasing the lock; return `Failed` when the sorter or dispatcher reports a permanent failure;
   - `RRConverterLinkStatus Pump(DateTime nowUtc, IConsumer<UnionDataList> dmPackets,
     IConsumer<UnionDataList> userFrames)` calling `_dm.ProcessOutgoing` under `_gate`, draining user
     frames after the lock, and emitting outgoing DM packets through `dmPackets`;
   - `void Clear()` clearing the sorter and DM under `_gate` and releasing queued user frames;
   - subscribe to `DeliverySortingManager.FailedToSort` and `DeliveryManager.FailedToDeliver`; record
     a failure reason and surface it from `ProcessIncoming`/`Pump`. Never invoke a caller callback
     under `_gate`.
2. Do not create a `ConcurrentQueue`. Use a pre-sized `Queue<UnionDataList>` for pending user frames
   (capacity 256) and clear it between drains. Use reusable `IConsumer<UnionDataList>` adapter
   instances, not lambdas, for the DM output and user-frame delivery.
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
   - `Clear` releases queued frames and prevents delivery;
   - allocation probe: an idle `Pump` and an ack-only `ProcessIncoming` allocate zero bytes after
     warm-up.
5. Update `Tests/Pontifex.Factory.Tests/RRConverter/Coverage.md` with every test added in this stage.

**Verification.**

- `dotnet build Pontifex/Pontifex.csproj -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter"` passes.
- The two allocation probes assert `GC.GetAllocatedBytesForCurrentThread()` deltas of 0.

**Definition of done.** The link alone proves ordered, lossless, duplicate-free delivery and reports
permanent failure, and its idle and ack-only paths allocate nothing.

**Risks / notes.** `DeliverySortingManager.Received` fires inside `DeliveryManager.ProcessIncoming`;
queue the frame and deliver it after releasing `_gate`. The sorter stalls permanently if a delivery is
lost after retry exhaustion; that is why a sorter failure must surface as a link failure.

### Stage 3 — Implement the client converter transport and its long poll

**Objective.** The client wrapper presents `IRRReliableClientTransport` by driving one long poll and
a bounded data pipeline over the inner `RRUnreliable` client.

**Inputs.** Stage 2 link.

**Actions.**

1. Add `protected int PendingRequestCount => _requests.Count;` to
   `Pontifex/Implementations/RR/Reliable/RRReliableClientTransport.cs`. Keep the existing internal
   `PendingCountForTests` unchanged.
2. Create `Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableClient.cs` with
   `internal sealed class RRUnreliableToRRReliableClient : RRReliableClientTransport`:
   - constructor `(IRRUnreliableClientTransport inner, IMemoryRental? memoryOverride,
     ILogger? loggerOverride, ITimerFactory? timerFactory, IDateTimeProvider? timeProvider)`
     passing `inner.Name`, `inner.ServerEndPoint`, `inner.RequestTtl`, `loggerOverride ?? inner.Log`,
     `memoryOverride ?? inner.Memory` to the base; construct the link with
     `RRConverterProtocol.DmMessageMaxByteSize(inner.MessageMaxByteSize)`;
   - `public override int MessageMaxByteSize => RRConverterProtocol.OuterMessageMaxByteSize(inner.MessageMaxByteSize)`;
   - `protected override bool StartCarrier()`: start the inner with a callback that fails the outer
     transport unless the converter is stopping; send the handshake request; arm the periodic pump
     timer through `TimerFactory`; return `true`;
   - `protected override void StopCarrier(StopReason reason)`: set a stopping flag, dispose the pump
     timer, clear the link, clear the handler pool, and stop the inner;
   - `protected override SendResult SendFrame(UnionDataList frame)`: before handshake acceptance,
     queue the frame; after acceptance, `Schedule` it on the link; return `SendResult.NotConnected`
     when the transport is not running;
   - keep exactly one `Poll` segment outstanding, up to 4 `Data` segments in flight, and resend a
     lost poll when the watchdog deadline (`inner.RequestTtl`) passes;
   - pooled `LinkRequestHandler : RRRequestHandler, IRRUnreliableRequestHandler` instances sized
     `MaxInFlightDataSegments + 2`; each handler appends inbound response payloads to a
     pre-sized inbound queue and returns itself to the pool after the last message of its segment;
   - the pump: drain inbound payloads through the link, schedule queued outer frames, send queued DM
     packets as `Data` segments, ensure the poll, send held downlink batches, and surface link
     failure through `Fail(...)`; one periodic one-shot timer reschedules itself, no per-segment
     timer;
   - `internal void PumpForTests()` runs one pump synchronously for deterministic tests;
   - `internal int InFlightSegmentCountForTests` and `internal bool HandshakeAcceptedForTests`
     expose only the state the tests must observe.
3. Create `Tests/Pontifex.Factory.Tests/RRConverter/Harness/FakeRRUnreliableNetwork.cs` with:
   - `FakeRRUnreliableClient : RRUnreliableClientTransport` and
     `FakeRRUnreliableServer : RRUnreliableServerTransport` over a synchronous in-process carrier;
   - a `ManualDateTimeProvider` and a `ManualTimerFactory`;
   - configurable `DropNextClientToServer`, `DropNextServerToClient`, `DuplicateNext`,
     `DeliverOutOfOrder`, and per-direction queues; all sends deliver on the caller's thread;
   - a `ScriptedConverterServer : IRRUnreliableServerHandler` that parses the link protocol, answers
     `HandshakeRequest`, answers `Data` with a `Poll` keepalive, and holds a `Poll` until the test
     releases it; it owns an `RRConverterLink` so tests can inject downlink frames.
4. Add `Tests/Pontifex.Factory.Tests/RRConverter/Tests/RRUnreliableToRRReliableClientTests.cs` with
   fixture `RRUnreliableToRRReliableClientTests` and `[Category("Factory.RRConverter")]`. Cover:
   - handshake accepted before any outer frame; no outer callback before acceptance;
   - handshake retry after a lost request; handshake timeout fails with `TimeOut`;
   - version, name, and maximum mismatch fail with `ProtocolMismatch`;
   - one request frame is sent once after `Request` returns `Ok`;
   - a downlink response is delivered to the outer handler in order;
   - a lost poll is replaced after the watchdog deadline;
   - a held poll timeout produces a keepalive and a replacement poll;
   - stop schedules `Finish(Failed)` before `onStopped`;
   - allocation probe: an idle pump and a keepalive-only inbound batch allocate zero converter-owned
     bytes after warm-up.
5. Update `Tests/Pontifex.Factory.Tests/RRConverter/Coverage.md` with every test added in this stage.

**Verification.**

- `dotnet build Pontifex/Pontifex.csproj -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter"` passes.
- The allocation probes assert zero-byte deltas after warm-up.

**Definition of done.** The client wrapper accepts reliable requests, performs the handshake,
maintains the long poll, delivers downlink frames, handles loss and watchdog expiry, and stops
according to the reliable contract.

**Risks / notes.** The inner transport may invoke `Response` synchronously inside `Request` before it
returns; the handler must tolerate completion before the send call returns. Never call
`DeliveryManager` from the handler; only enqueue and pump on the pump path.

### Stage 4 — Implement the server converter, register the converter, and prove end-to-end conversion

**Objective.** The server wrapper holds per-client sessions and polls, the converter is registered in
the default graph, and a client and server convert end-to-end over the fake inner network.

**Inputs.** Stage 3 client wrapper.

**Actions.**

1. Create `Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableServer.cs` with
   `internal sealed class RRUnreliableToRRReliableServer : RRReliableServerTransport`:
   - constructor `(IRRUnreliableServerTransport inner, IMemoryRental? memoryOverride,
     ILogger? loggerOverride, ITimerFactory? timerFactory, IDateTimeProvider? timeProvider)`
     passing `inner.Name`, `inner.ResponseTtl`, and the logger/memory to the base;
   - `public override int MessageMaxByteSize => RRConverterProtocol.OuterMessageMaxByteSize(inner.MessageMaxByteSize)`;
   - `protected override bool StartCarrier()`: `StartDispatch()`, `inner.Init(linkHandler)`,
     `inner.Start(...)`, arm one periodic hold-check timer through `TimerFactory`; return `false`
     and stop dispatch if any step fails;
   - `protected override void StopCarrier(StopReason reason)`: stop the hold timer, stop the inner,
     `StopDispatch()`, and dispose every session;
   - `protected override SendResult SendFrame(IEndPoint destination, UnionDataList frame)`:
     resolve the session by destination, schedule the frame on its link, pump the link, and send the
     resulting batch on the held poll or leave it in the outbox; return `SendResult.Error` and
     release the frame when the session is gone;
   - `linkHandler.OnRequested(client, request, response)`: parse the frame type; validate and answer
     the handshake; feed `Data` payloads to the session link; answer immediately with any downlink
     batch or a single `Poll` keepalive; for a `Poll`, hold the handle, set the hold deadline from
     `RRConverterProtocol.HoldMilliseconds(clientRequestTtlMs, inner.ResponseTtl...)`, and return;
     return `true` for every well-formed frame and `false` for a malformed one;
   - per-session reusable outbox (`Queue<UnionDataList>`, capacity 1024), one reusable batch array
     of 256 slots shared by the server transport, last-activity timestamp, and handshake state;
   - the hold-check timer scans sessions, sends a `Poll` keepalive for an expired hold, and reaps a
     session idle beyond 60 seconds with `OnSessionClosed(source)`;
   - no per-segment timer; no list allocation in the batch path.
2. Create `Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableConverter.cs` with
   `public sealed class RRUnreliableToRRReliableConverter : ITransportConverter`,
   `From => TransportType.RRUnreliable`, `To => TransportType.RRReliable`, and `Convert` dispatching
   an `IRRUnreliableClientTransport` to the client wrapper and an
   `IRRUnreliableServerTransport` to the server wrapper; throw `ArgumentException` otherwise. Mirror
   the raw converter's memory/logger override handling exactly.
3. Register the converter in `Pontifex/Converters/ConvertersGraph.cs`:
   `ConvertersGraph.Default = new ConvertersGraph(new RawUnreliableToRawReliableConverter(),
   new RRUnreliableToRRReliableConverter())`.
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
   - idle session reaping closes the session and its handles;
   - buffer ownership: every inbound/outbound payload is released exactly once on success, drop,
     and stop paths;
   - converter graph registration and `TryConvert` output type;
   - allocation probe: a keepalive-only client pump and a keepalive-only server segment allocate zero
     converter-owned bytes after warm-up.
6. Update `Tests/Pontifex.Factory.Tests/RRConverter/Coverage.md` with every test added in this stage.

**Verification.**

- `dotnet build Pontifex.sln -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter"` passes.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "FullyQualifiedName~ConvertersGraphTests"` passes.
- The allocation probes assert zero-byte deltas after warm-up.

**Definition of done.** The default graph exposes `RRUnreliable -> RRReliable`, and the end-to-end
fake network proves request/response/finish, rejection, cancellation, TTLs, duplicate suppression,
client isolation, held-poll push, reaping, and ownership.

**Risks / notes.** The outer server dispatch queue runs `OnRequested` asynchronously; the link must
answer the inner segment (ack/keepalive) before the application handler responds, and a later
application response must use the held poll or wait for the next segment. Lock order is session lock
then link lock; never call an outer handler under either.

### Stage 5 — Prove the converter on the Direct carrier, finalize the specification, and gate allocations

**Objective.** The converter works over a real in-process carrier, the specification matches the
implementation, coverage is complete, and the hot path has a measured allocation budget.

**Inputs.** Stage 4 end-to-end fake proof.

**Actions.**

1. Add `Tests/Pontifex.Transport.Direct.Tests/RRUnreliableToRRReliableDirectTests.cs` (a loose test
   file, `[Category("Direct.RRConverter")]`) that:
   - creates `RRUnreliableDirectServer` and `RRUnreliableDirectClient`;
   - wraps the client and server through `new RRUnreliableToRRReliableConverter().Convert(...)`;
   - starts the server, initializes the outer handler, starts the client, and waits on explicit
     events;
   - asserts two ordered responses and `Finish(Normal)`, then one client cancel producing
     `Finish(Canceled)`, then a stop producing `Finish(Failed)` for a pending request;
   - asserts the converted transports report `TransportType.RRReliable`;
   - uses a bounded timeout and no arbitrary sleeps.
2. Add `Tests/Pontifex.Factory.Tests/RRConverter/Tests/Allocation/RRConverterAllocationTests.cs`
   with fixture `RRConverterAllocationTests` and `[Category("Factory.RRConverter.Allocation")]`:
   - warm up 1000 segments, then measure `GC.GetAllocatedBytesForCurrentThread()` across 10000
     steady-state segments;
   - report bytes per segment in the assertion message and assert it does not exceed the baseline
     recorded in `Coverage.md` plus 10 percent;
   - separately assert zero converter-owned allocation for an idle pump and a keepalive-only
     segment.
   Add the allocation category to the suite README and the test rows to `Coverage.md`.
3. Update `Pontifex/Converters/RRUnreliable/Specification.md` section 6, 7, and 8 to match the
   implemented hold timer, session reaping, failure mapping, and allocation strategy. Record every
   deviation with requirement, cause, impact, and handler tolerance. Do not add history or design
   discussion.
4. Update `Tests/Pontifex.Factory.Tests/RRConverter/Coverage.md` with every test from every stage,
   the measured allocation baseline, the `## Planned` gaps, and the `## Deferred by design` entries
   (real carrier loss, multi-client concurrency under real threads, handshake timeout under the
   default suite, and allocations owned by `DeliveryManager`/the inner transport).
5. Run the full affected test set and record the results in the final report, not in the plan or
   specification.

**Verification.**

- `dotnet build Pontifex.sln -v minimal` succeeds with 0 warnings.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter"` passes.
- `dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter.Allocation"` passes.
- `dotnet test Tests/Pontifex.Transport.Direct.Tests/Pontifex.Transport.Direct.Tests.csproj --filter "TestCategory=Direct.RRConverter"` passes.
- `dotnet test Pontifex.sln` passes, or every failure is demonstrated to be pre-existing on the
  branch point and is reported.
- `git diff --check` reports no whitespace errors.

**Definition of done.** The converter works over Direct, the specification matches the code, every
suite test is recorded in `Coverage.md`, and the allocation probe reports a stable measured budget.

**Risks / notes.** Direct integration uses real threads; use events and bounded timeouts, never
sleeps. The allocation test must stay in the allocation category so the default suite remains
deterministic per `Tests/RULES.md` TEST-10.

## Global definition of done

- `RRUnreliableToRRReliableConverter` is public, registered in `ConvertersGraph.Default`, and
  converts both roles.
- The output transports derive from the existing `RRReliable` cores and pass the fake end-to-end
  suite for request/response/finish, reject, cancel, both TTLs, duplicate suppression, two-client
  isolation, held-poll push, hold expiry, reaping, stop, and ownership.
- The Direct integration test passes.
- `dotnet build Pontifex.sln -v minimal` is clean with warnings as errors.
- The full test suite is green or every failure is proven pre-existing.
- `Pontifex/Converters/RRUnreliable/Specification.md` is conformant to
  `TransportSpecificationsSpecification.md` section 3 and matches the implementation.
- `Tests/Pontifex.Factory.Tests/RRConverter/README.md` and `Coverage.md` describe the current suite
  and record every test and the allocation baseline.
- The converter-owned steady-state segment path makes zero allocations after warm-up; the measured
  end-to-end budget and the allocations owned by `DeliveryManager`/the inner transport are documented.
- `plan.md` is deleted and the working tree is clean.
