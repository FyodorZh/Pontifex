# RRUnreliableToRRReliableConverter Specification

## 1. Scope

`RRUnreliableToRRReliableConverter` implements
[`RRReliable`](../../Abstractions/Transports/RR/Reliable/Specification.md) over an
[`RRUnreliable`](../../Abstractions/Transports/RR/Unreliable/Specification.md) transport.

The converter is a wrapper. It adds a direct physical handshake, one server session per client
endpoint, a delivery-managed link with retransmission, deduplication, and ordered delivery, and a
long poll that carries the server-to-client direction. It does not change the reliable request,
response, completion, cancellation, TTL, or ownership rules, and it does not change the unreliable
carrier.

### 1.1 References

- [`RRReliable`](../../Abstractions/Transports/RR/Reliable/Specification.md) — the contract
  produced by the converter.
- [`RRUnreliable`](../../Abstractions/Transports/RR/Unreliable/Specification.md) — the carrier
  contract consumed by the converter.
- [`RR` common specification](../../Abstractions/Transports/RR/Specification.md) — the shared
  interfaces, binding, identifiers, TTLs, message model, ownership, and security rules.

## 2. Normative language

The key words **MUST**, **MUST NOT**, **REQUIRED**, **SHOULD**, **SHOULD NOT**,
and **MAY** in this document are to be interpreted as described in
[RFC 2119](https://datatracker.ietf.org/doc/html/rfc2119).

## 3. Contract

The public type is
`public sealed class RRUnreliableToRRReliableConverter : ITransportConverter`. It exposes
`TransportType From { get; }` and `TransportType To { get; }`, and
`Func<ITransport> Convert(Func<ITransport> innerTransportCtor,
IMemoryRental? memoryOverride = null, ILogger? loggerOverride = null)`.

The converter reports `From = TransportType.RRUnreliable` and `To = TransportType.RRReliable`.
`ConvertersGraph.Default` selects it for that pair.

`Convert` returns a factory. Each invocation of the factory creates exactly one inner transport and
returns one wrapper: `RRUnreliableToRRReliableClient` for an `IRRUnreliableClientTransport` and
`RRUnreliableToRRReliableServer` for an `IRRUnreliableServerTransport`. The memory and logger
overrides are forwarded to the wrapper; the timer factory and the clock are left to the wrapper
defaults; the production pump thread is enabled.

Both wrappers derive from the existing `RRReliableClientTransport` and
`RRReliableServerTransport` cores and supply only carrier operations. The reliable core keeps
request tracking, ordered acceptance, duplicate request suppression, cancellation, TTLs, and the
terminal callback.

The converter **MUST** report `From = TransportType.RRUnreliable` and
`To = TransportType.RRReliable`. The returned factory **MUST** produce exactly one client wrapper
for an unreliable client and exactly one server wrapper for an unreliable server. The factory
**MUST** throw `ArgumentException` when the produced transport is neither role.
`ConvertersGraph.Default` **MUST** contain exactly one conversion for that pair. The memory and
logger overrides **MUST** be forwarded to every produced wrapper. Every produced wrapper **MUST**
derive from its existing reliable core. A produced wrapper **MUST NOT** reimplement request
tracking, completion, or duplicate suppression. The converter **MUST NOT** add a public type beyond
`RRUnreliableToRRReliableConverter`.

The produced wrapper **MUST** report `MessageMaxByteSize` equal to
`RRConverterProtocol.OuterMessageMaxByteSize(inner.MessageMaxByteSize)`.

## 4. Scheme and negotiation

- Scheme: `none`; the converter is selected by transport conversion
- Negotiation name: `rr-converter`
- Negotiation version: `1`

The handshake is a direct physical segment, not a delivery-managed message, so the delivery manager
never retransmits or deduplicates it.

A physical segment is either a delivery-managed packet or a control frame. A delivery-managed
packet starts with a `Bool` discriminator and is forwarded to the delivery manager unchanged. A
control frame starts with a `Short` version and follows this layout:

```text
segment                 := delivery-managed-packet | control-frame
control-frame           := [short version, array name, byte kind, ...]
handshake-request  (0)  := [short 1, array "rr-converter", byte 0, int outerMax, int requestTtlMs]
handshake-accepted (1)  := [short 1, array "rr-converter", byte 1, int outerMax]
handshake-reject   (2)  := [short 1, array "rr-converter", byte 2, array-or-null text]
poll               (3)  := [short 1, array "rr-converter", byte 3]
```

The converter **MUST** classify every segment by the type of its first element. A segment whose
first element is neither `Bool` nor `Short` **MUST** be released and logged as malformed. Names
**MUST** be encoded as UTF-8 `MultiRefByteArray` elements. The codec **MUST** validate only element
counts, element types, and the reject text. The codec **MUST NOT** reject a foreign version or name.

The server validates a handshake request in this order:

1. the common control prefix and the request kind;
2. the echoed version;
3. the echoed name;
4. the request envelope shape;
5. the offered maximum against its own `MessageMaxByteSize`;
6. the offered request TTL against zero.

The server **MUST** reject a failed validation with one `HandshakeReject` carrying the fixed text
`version mismatch`, `name mismatch`, `capacity mismatch`, or `invalid request ttl`. The server
**MUST** release the request and close the response handle after the reject. The server **MUST NOT**
create a session for a rejected handshake.

The client compares the echoed version and name after every successful reply parse. A version or
name mismatch maps to `ProtocolMismatch`. An accepted maximum that differs from the client's
`MessageMaxByteSize` maps to `HandshakeRejected` with the fixed text `capacity mismatch`. A matching
reject maps to `HandshakeRejected` with the received text.

The client **MUST** keep at most one handshake request in flight. The client **MUST** retry every
`HandshakeRetryMilliseconds` until acceptance or the deadline. The handshake deadline **MUST** be
`min(HandshakeTimeoutMilliseconds, inner.RequestTtl)`. Expiry **MUST** fail the transport with
`TimeOut`. A non-`Ok` handshake send **MUST** be retried on the next pump iteration.

The client **MUST** queue every outer frame until acceptance. A queued frame **MUST** be released
to the link only after acceptance. A reply after acceptance **MUST** be ignored. A repeated
handshake request for a live endpoint **MUST** be answered with `HandshakeAccepted` without
creating, replacing, or removing the session.

## 5. Parameters

Every row is implementation configuration, not part of the abstract contract, and none is exposed
by the converter itself.

| Parameter | Type and unit | Required | Default | Meaning |
| --- | --- | --- | --- | --- |
| `Version` | `short`, protocol | yes | `1` | Control-frame protocol version echoed in every control frame. |
| `Name` | `string`, UTF-8 text | yes | `"rr-converter"` | Negotiation name echoed in every control frame. |
| `MaxBatchMessageCount` | `int`, messages | yes | `RRUnreliableFrame.MaxMessageCount` (`256`) | Largest response count one inner response may carry. |
| `HandshakeRetryMilliseconds` | `int`, ms | yes | `250` | Delay between two handshake attempts. |
| `HandshakeTimeoutMilliseconds` | `int`, ms | yes | `10000` | Upper bound of the handshake deadline. |
| `MaxHoldMilliseconds` | `int`, ms | yes | `5000` | Upper bound of a server long-poll hold. |
| `PumpPeriodMilliseconds` | `int`, ms | yes | `10` | Timed wait of the client pump and of the client watchdogs. |
| `HoldCheckPeriodMilliseconds` | `int`, ms | yes | `10` | Timed wait of the server pump between hold and reaping checks. |
| `SessionIdleTimeoutMilliseconds` | `int`, ms | yes | `60000` | Idle time after which the server reaps a session. |
| `MaxInFlightDataSegments` | `int`, segments | yes | `4` | Largest number of data segments held by bound client handlers. |
| `HandlerPoolCapacity` | `int`, handlers | yes | `32` | Number of reusable client data-segment handlers. |
| `SendQueueCapacity` | `int`, frames | yes | `1024` | Bound of the link send queue and of the client pre-handshake queue. |
| `InboundQueueCapacity` | `int`, entries | yes | `1024` | Bound of a client inbound queue, a session inbox, and the pending-handshake queue. |
| `OutboxCapacity` | `int`, frames | yes | `1024` | Bound of a session uplink queue. |
| `DmOutputQueueCapacity` | `int`, packets | yes | `4096` | Bound of a link output queue and of a session downlink queue. |
| `MaxOutstandingChunks` | `int`, chunks | yes | `512` | Dispatcher chunks one link schedules before it defers further frames. |
| `MaxOutstandingIdSpan` | `int`, ids | yes | `30000` | Largest distance between the oldest outstanding delivery id and the next scheduled id; scheduling pauses beyond it. |
| `DmDispatcherCapacity` | `int`, deliveries | yes | `5000` | Capacity of the delivery-manager retransmission dispatcher. |
| `DmDeduplicatorCapacity` | `int`, wire ids | yes | `1024` | Capacity of the delivery-manager inbound deduplication window. |
| `DeliveryRetryTimeoutMilliseconds` | `int`, ms | yes | `30000` | Retry budget of one delivery-managed message. |
| `DeliveryRetryBaseIntervalMilliseconds` | `int`, ms | yes | `100` | Base interval of the delivery-manager retry backoff. |
| `RequestTtl` | `TimeSpan`, ms | yes | inherited from `inner.RequestTtl` | Outer request TTL; caps the handshake deadline and the pre-handshake age, and is offered in the handshake. |
| `ResponseTtl` | `TimeSpan`, ms | yes | inherited from `inner.ResponseTtl` | Outer response TTL; bounds every response handle and the hold computation. |
| Equal-peer maximum | `int`, bytes | yes | `OuterMessageMaxByteSize(inner.MessageMaxByteSize)` | The one `MessageMaxByteSize` both peers report and enforce. |

Both peers **MUST** report the same `MessageMaxByteSize`. A mismatch **MUST** be rejected during
the handshake. `RequestTtl` **MUST** be inherited from `inner.RequestTtl`. `ResponseTtl` **MUST**
be inherited from `inner.ResponseTtl`. `MaxOutstandingChunks` **MUST** stay below both
`DmDispatcherCapacity` and `DmDeduplicatorCapacity`. `MaxOutstandingIdSpan` **MUST** stay below
`32767`, half of the 16-bit delivery-id range.

The delivery-manager maximum is `inner.MessageMaxByteSize - 5`. Its multi-chunk payload limit is
that value minus the multi-chunk overhead of `10` and the safety margin of `4`. The equal-peer
maximum is that payload limit times the largest unreliable message count of `255`, minus the
largest reliable frame header and one list-count byte.

## 6. Lifecycle and teardown

### 6.1 Threads and ownership

The client transport owns one link, one send queue, one pre-handshake queue, one inbound queue, one
delivery-manager output queue, and one fixed handler pool. The server transport owns one registry,
one pending-handshake queue, one reusable session list, one reusable batch array, and one link per
session; each session owns one inbox, one uplink queue, one downlink queue, one remainder queue, one
pending-data-handle queue, and at most one held poll.

The client transport **MUST** own exactly one pump thread. The server transport **MUST** serve every
session from exactly one pump thread. The pump thread **MUST** be the only caller of every
`DeliveryManager` operation and the only holder of every inner response handle. An application or
carrier callback **MUST** only enqueue into a lock-protected queue and signal the pump. No callback
**MUST** touch a `DeliveryManager`, a link output queue, or a held response handle.

### 6.2 Client pipeline

The client sends a handshake request first. After acceptance it drains the pre-handshake queue into
the link in FIFO order. A pre-handshake frame older than `RequestTtl` **MUST** be released. An
expired pre-handshake frame **MUST NOT** be delivered late.

After acceptance the client **MUST** keep exactly one `Poll` segment outstanding. The poll watchdog
**MUST** cancel an unanswered poll after `RequestTtl` and send exactly one replacement. The client
**MUST** keep at most `MaxInFlightDataSegments` data segments in flight. A data segment that stays
bound for `RequestTtl` **MUST** be cancelled and reclaimed, and the delivery manager then
retransmits its packet in a new segment.

The client **MUST** reclaim a handler only after `IsBound` is false. The client **MUST NOT** recycle
a handler inside `Response`. An inbound `Poll` control frame is a keepalive and **MUST NOT** reach
the reliable core.

### 6.3 Server sessions and long poll

A session exists only after a valid handshake. A data packet or a poll from a route without a
session **MUST** be refused without creating one.

The server **MUST** answer every data segment on its own response handle. The server **MUST** hold
at most one poll per session. The server **MUST** answer a held poll with one keepalive before it
accepts a second poll. A held poll is never preferred over a data segment's own handle.

The hold **MUST** be `max(1, min(MaxHoldMilliseconds, min(requestTtlMs, responseTtlMs) / 2))`. The
hold deadline **MUST** answer the held poll with one keepalive.

A downlink batch **MUST** carry exactly one delivery-managed packet per inner response message. The
server **MUST** declare the batch size with `SetMessageCount` between `1` and
`MaxBatchMessageCount`, and at most the available packet count. A batch with no downlink work
**MUST** send one `Poll` keepalive. When a send returns non-`Ok`, the server **MUST** requeue only
the unsent remainder in FIFO order and abandon the handle.

The server **MUST** reap a session whose idle time exceeds `SessionIdleTimeoutMilliseconds`. Reaping
and a link failure **MUST** remove the session, release its queues and handles, and call
`OnSessionClosed` exactly once for the affected source. A link failure **MUST** close only the
affected session.

### 6.4 Start and stop order

The server wrapper **MUST** call `StartDispatch` before `inner.Init`, and `inner.Init` before
`inner.Start`. The client wrapper **MUST** start the inner transport before its pump thread. Both
wrappers **MUST** start the inner transport before the pump accepts work.

`Stop` **MUST** set the stopping flag, stop the inner transport first, and then wait at most three
seconds for the pump to exit. The pump `finally` block **MUST** clear every link and release every
queued frame, session, and response handle. In manual-pump mode `Stop` **MUST** perform the same
idempotent teardown synchronously on the calling thread. A threaded teardown that exceeds the wait
bound **MUST** abandon the link and queues without touching them. The pump **MUST NOT** call `Stop`.

The `IEndPoint` value **MUST** be the only session identity. A handshake for a live endpoint
**MUST** be treated as a retry of the existing session. A reaped endpoint **MUST** start a fresh
session on its next handshake.

An inner stop **MUST** be delivered through the deferred terminal action. The deferred action
**MUST** fail the outer transport only while it is started and not stopping.

## 7. Failure, deviations, and protection

A terminal failure **MUST** pass through `Fail(cause, text)` and reach `onStopped` as a `ChainFail`
whose `Reason` is the cause. The client **MUST** record exactly one terminal reason and ignore every
later cause. A link failure maps to `TextFail` with the text `converter link failed`. A handshake
deadline maps to `TimeOut`. A version or name mismatch maps to `ProtocolMismatch`. A server reject
or a maximum mismatch maps to `HandshakeRejected`. An inner stop maps to the inner reason.

A sorter failure or a non-`Ok` schedule **MUST** fail the link. A malformed delivery-managed packet
**MUST** be released and logged without failing the link. A `FailedToDeliver` **MUST** drop exactly
one delivery and keep the link healthy. A delivery-dispatcher overflow is reported as
`FailedToDeliver`. A rejected link-output enqueue **MUST NOT** fail the link.

| Deviation | Requirement | Cause | Impact | Handler tolerance |
| --- | --- | --- | --- | --- |
| Handshake and per-client session | Shared §6.2 (Server association and routing) presents a request from any route without admission. | The link needs a validated equal-peer maximum and one delivery manager before any frame can be ordered. | No request reaches the application before acceptance, an unhandshaken route is refused, and one session exists per endpoint. | A handler receives its first request only after acceptance and never receives a handshake or poll frame. |
| Equal peer maximum | Reliable §8 (Message model and limits) fixes the maximum as immutable and defines no renegotiation. | The delivery maximum derives from the inner maximum at construction. | A peer with a different maximum is rejected and no request is delivered. | A handler never receives a payload above its transport's `MessageMaxByteSize`. |
| Per-session server failure | Reliable §7 (Lifecycle and failure) invalidates a failed transport. | A link or handle failure belongs to one client's delivery state. | Only the affected session closes; other sessions and the server keep running. | A handler receives `OnSessionClosed` once for that source and no later handle. |
| Long-poll hold | Reliable §6.6 (Responses and completion) lets a handle answer asynchronously and the unreliable model has no push channel. | The server can only answer an inner request. | A poll is held up to the hold deadline and answered with a batch or one keepalive. | A response produced within the hold is delivered without a new client segment. |
| Malformed packet drop | Shared §8 (Message model and limits) requires malformed inbound data to be released, logged, and non-fatal. | A malformed delivery-managed packet cannot be decoded. | One packet is dropped and later packets are still delivered. | A handler observes no callback for the dropped packet. |
| Inbound queue drop | Reliable §10 (Delivery guarantees) requires every accepted response to be attempted until the request completes. | The inbound queue and every session inbox are bounded by `InboundQueueCapacity`. | One response is released and the outer TTL owns the outcome. | A handler may observe one missing response followed by `Finish(Failed)` at the TTL. |
| Pre-handshake abandonment | Reliable §10 (Delivery guarantees) attempts an accepted request until its terminal state. | A request queued before acceptance can age past `RequestTtl`. | The frame is released without reaching the server and the client completes `Finish(Failed)` at its TTL. | A server handler never receives the abandoned request. |
| Endpoint identity as session identity | Shared §6.2 (Server association and routing) treats `IEndPoint` as routing metadata, not as a session. | The unreliable server has no other per-client identity. | A second client that reuses a live endpoint is treated as a handshake retry and shares the session state. | A handler may receive requests from a reused endpoint under the original session. |
| Local capacity exhaustion | Reliable §10 (Delivery guarantees) requires an attempt for every accepted request until it is terminal. | The delivery-manager retry budget can expire. | One delivery is dropped, the outer TTL reports `Finish(Failed)`, and the link stays healthy. | A handler observes one missing frame and one later terminal completion. |
| `ChainFail` terminal reasons | Shared §7.4 (Stop ordering and failure) fixes invalidation and one `onStopped`, not the reason wrapper. | `Fail(cause, text)` wraps every cause in `ChainFail`. | `onStopped` receives one `ChainFail` whose `Reason` is the cause. | A handler inspects `Reason` and not the wrapper type. |
| Delivery-manager id wrap | Reliable §10 (Delivery guarantees) suppresses duplicates within the documented scope. | `DeliveryId` is 16-bit, and its comparisons are only valid within half of that range. | The link pauses scheduling when the oldest outstanding delivery is `MaxOutstandingIdSpan` behind the next id, so the peer's ordering window is never exceeded and a live id is never reused. Uplink resumes when the oldest delivery is released, at most the retry budget. | A handler tolerates a send rejection while the send queue is full and a pause no longer than the retry budget. |
| Deduplication wire-chunk wrap | Reliable §10 (Delivery guarantees) suppresses duplicates within the documented scope. | The wire chunk id is 16-bit and the deduplicator window holds `1024` entries. | A packet older than the window is treated as a duplicate and dropped; the sender retransmits. | A handler observes no duplicate and no reordered frame. |
| Completed-window limit | Reliable §10 (Delivery guarantees) suppresses duplicates for the documented session scope. | The reused core records every terminal client-local id in a 65,536-bit per-session bitmap. | After 65,536 terminal requests the session is full and rejects new requests. | A handler tolerates a rejection at the cap and a fresh session. |
| Live-client reaping | Reliable §6.5 and §10 (Pending window and TTLs, Delivery guarantees) attempt a request until terminal. | The server reaps a session idle beyond `SessionIdleTimeoutMilliseconds`. | A reaped live client loses its pending request and its segments are refused until it re-handshakes. | A handler receives `OnSessionClosed` and no later handle for that source. |
| Bounded manual teardown leak | Shared §7.4 and §11 (Stop ordering and failure, Concurrency and buffer ownership) release owned buffers at stop. | A threaded pump that does not exit within the three-second bound cannot be touched by the stopping thread. | The abandoned link and queues are released only if the pump exits later; nothing is released twice. | A handler tolerates a terminal notification that completes after `onStopped`. |

This implementation adds no authentication, confidentiality, integrity, or replay protection. The
carrier supplies any protection available at its own layer. The bounded queues, the
`MaxOutstandingChunks` cap below both delivery-manager capacities, the fixed handler pool, the
three-second stop bound, and the idle reaper are the protection it adds against unbounded resource
growth.

## 8. Implementation-defined choices

| Area | Choice |
| --- | --- |
| Carrier and wire encoding | One inner `UnionDataList` per segment; a `Bool` first element marks a delivery-managed packet and a `Short` first element marks a control frame. |
| Addressing | The inner unreliable transport's `IEndPoint` value is the only route and the only session key. |
| Correlation transport | The reused reliable core's own identifiers travel inside the delivery-managed payload; the converter adds no correlation header. |
| Callback scheduler | Each pump calls the reliable core's `OnFrameReceived`; the core owns the request-handler callback threads. |
| Capacity | Every queue and window is fixed by a constant of section 5 (Parameters); a full queue returns `BufferOverflow` or drops one item as stated. |
| Persistence | None; sessions, delivery state, and pending work do not survive a stop or a restart. |
| Duplicate-suppression scope | Per link, and per server session; reaping a session discards its scope. |
| Failure detection | Link status, the handshake deadline, the poll watchdog, the delivery retry budget, and the inner stop callback are the only failure signals. |
| Logging | Only failure paths log; the success path logs nothing and formats nothing. |
| Wire correlation of the reliable type | Unchanged; the converter adds no header, so the outer maximum excludes only the reliable header and the list-count byte. |
| Completion transport | Unchanged; finish, reject, and cancel frames are delivery-managed payloads on the same link as responses. |
| Allocation strategy | Pre-sized queues, a fixed handler pool, a pre-sized outstanding-chunk map per link that drops a delivery as soon as it is released, reused fields, and no lambda, LINQ, closure, boxing, or string formatting on the success path. |
| Per-emission clone | The link clones each emitted delivery-managed packet with `UnionDataList.Clone` and releases the delivery manager's retained reference before forwarding it. |
| Control-frame cost | One control `UnionDataList` per handshake segment, poll, and keepalive; the cost is inside the measured ceiling. |
| Measured budget | The budget covers the link, both pumps, the delivery manager, the sorter, `UnionDataList` pooling, the inner transport, and the per-emission clone; the reused core's callback and dispatch threads are excluded. |

## 9. Implementer checklist

- [ ] Report `From = TransportType.RRUnreliable` and `To = TransportType.RRReliable`.
- [ ] Register exactly one conversion in `ConvertersGraph.Default` and add no public type
      beyond the converter.
- [ ] Produce one client wrapper for an unreliable client and one server wrapper for an
      unreliable server.
- [ ] Throw `ArgumentException` for any other produced transport.
- [ ] Derive both wrappers from the reliable cores, reimplement no reliable semantics, and
      forward the memory and logger overrides.
- [ ] Inherit both TTLs, report the equal-peer maximum, and reject a handshake whose maximum
      differs.
- [ ] Classify every segment by its first element, release an unknown first element as
      malformed, and drop a malformed delivery-managed packet without failing the link.
- [ ] Encode and decode every control envelope of section 4 (Scheme and negotiation) with
      UTF-8 names.
- [ ] Validate only counts, element types, and reject text in the codec; compare version and
      name in the caller.
- [ ] Validate a handshake in the order kind, version, name, shape, maximum, TTL, and send one
      fixed-text reject.
- [ ] Release the request and close the handle of every rejected handshake, create no session,
      and refuse a data packet or poll without a session.
- [ ] Answer a repeated handshake on a live endpoint with `HandshakeAccepted`, keep that
      session, and ignore a late reply.
- [ ] Keep one handshake in flight, retry every `HandshakeRetryMilliseconds`, retry a non-`Ok`
      send next iteration, cap the deadline by `RequestTtl`, and fail with `TimeOut`.
- [ ] Run one pump thread per transport and confine every `DeliveryManager` call and every
      held handle to it.
- [ ] Confine every other callback to enqueue-and-signal, reclaim a handler only when it is
      unbound, never recycle it inside `Response`, and treat an inbound poll as a keepalive.
- [ ] Keep one client poll outstanding, cancel and replace an unanswered poll after
      `RequestTtl`, bound data segments by `MaxInFlightDataSegments`, replace a superseded poll
      with a keepalive, answer an expired hold with one keepalive, and keep the hold formula.
- [ ] Answer every data segment on its own handle even while a poll is held, declare every
      downlink batch with `SetMessageCount`, and send one keepalive when there is no work.
- [ ] Requeue only the unsent batch remainder, keep the chunk cap below both delivery-manager
      capacities, drop one delivery on `FailedToDeliver` and on a dispatcher overflow, and fail
      the link only on a sorter or schedule failure.
- [ ] Pause scheduling when the oldest outstanding delivery id is `MaxOutstandingIdSpan` behind
      the next id, so the peer's ordering window and the live-id space are never exhausted.
- [ ] Queue an outer frame until acceptance, release it afterwards or at its age limit, cancel
      and reclaim a bound handler after `RequestTtl`, reap an idle session, keep the endpoint as
      the only session identity, close only the affected session, and call `OnSessionClosed` once.
- [ ] Start and stop in the documented order, start the inner transport before the pump, stop
      it first, wait at most three seconds, tear down on the pump or synchronously in manual
      mode, abandon after the bound, never call `Stop` from the pump, defer an inner stop, record
      one terminal reason, and fail only through `ChainFail`.
