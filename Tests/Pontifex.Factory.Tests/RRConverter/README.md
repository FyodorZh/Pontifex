# RRConverter Test Suite

Contract tests for the built-in `RRUnreliable` to `RRReliable` transport converter.

## Rationale

The converter presents an `IRRReliableClientTransport`/`IRRReliableServerTransport` over an
`IRRUnreliableClientTransport`/`IRRUnreliableServerTransport` by carrying the existing `RRReliable`
cores' frames inside `DeliveryManager` messages and using long polling for the server-to-client
direction. Nothing about that scheme is proven until the physical segment protocol, the control
envelopes, the size formulas, and the handshake timing are fixed and tested, because every later
component — the delivery link, the client wrapper, the server wrapper, and the allocation probes —
derives its buffers and limits from them. This suite owns that frozen foundation.

## Suite type

**Test Suit.** The subject is a small tightly coupled group of non-abstract converter types:

- `RRUnreliableToRRReliableConverter` — the public converter.
- `RRConverterProtocol` — the physical segment protocol, control envelopes, and size math.
- `RRConverterLink` — the delivery-managed link shared by both roles.
- `RRUnreliableToRRReliableClient` and `RRUnreliableToRRReliableServer` — the role wrappers.

All members of the group live in the `Pontifex` assembly and none of them is usable without the
others. The suite file names abbreviate the group by its first component.

## Contract references

- [RRUnreliableToRRReliableConverter.cs](../../../Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableConverter.cs)
  — the public converter: the `From`/`To` types, the role dispatch, and the memory/logger
  overrides that are passed to the wrappers.
- [RRConverterProtocol.cs](../../../Pontifex/Converters/RRUnreliable/Link/RRConverterProtocol.cs) —
  the physical segment protocol, the control envelopes, the handshake and pump constants, and the
  size formulas.
- [RRConverterLink.cs](../../../Pontifex/Converters/RRUnreliable/Link/RRConverterLink.cs) — the
  transport-independent delivery link: the bounded send queue, the ordered base the link uses,
  outstanding chunk accounting, and the clone that protects the delivery-manager retransmission
  buffer.
- [RRUnreliableToRRReliableClient.cs](../../../Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableClient.cs)
  — the client wrapper: the handshake, the pre-handshake queue, the long poll, the bounded data
  pipeline, handler reclamation, and the pump-thread teardown.
- [RRUnreliableToRRReliableServer.cs](../../../Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableServer.cs)
  — the server wrapper: per-client sessions, handshake validation, the bounded session inbox,
  uplink and downlink queues, data-handle and held-poll routing, batching, reaping, and the
  pump-thread teardown.
- [DeliverySorter.cs](../../../Pontifex/Utils/DeliveryManager/Sorting/DeliverySorter.cs) and
  [DeliverySortingManager.cs](../../../Pontifex/Utils/DeliveryManager/Sorting/DeliverySortingManager.cs)
  — the ordering layer the link uses, with its expected first id set to the delivery manager's
  first delivery id.
- [RRReliableFrame.cs](../../../Pontifex/Implementations/RR/Reliable/RRReliableFrame.cs) — the
  largest reliable frame header that the outer maximum must leave room for.
- [RRUnreliableFrame.cs](../../../Pontifex/Implementations/RR/Unreliable/RRUnreliableFrame.cs) —
  the inner maximum message count reused as the downlink batch limit.
- [DeliveryManager.cs](../../../Pontifex/Utils/DeliveryManager/DeliveryManager.cs) and
  [MessagePacker.cs](../../../Pontifex/Utils/DeliveryManager/MessagePacker.cs) — the single-chunk
  and multi-chunk limits the delivery-manager maximum is derived from.
- [RR Specification](../../../Pontifex/Abstractions/Transports/RR/Specification.md),
  [RR Unreliable Specification](../../../Pontifex/Abstractions/Transports/RR/Unreliable/Specification.md),
  [RR Reliable Specification](../../../Pontifex/Abstractions/Transports/RR/Reliable/Specification.md)
  — the transport contracts the converter preserves and the request/response TTLs it inherits.
- [Converter implementation specification](../../../Pontifex/Converters/RRUnreliable/Specification.md)
  — the normative contract of this implementation: the segment protocol, the parameters, the
  lifecycle, the bounded deviations, and the implementation-defined choices.

## Layers

| Layer | Subject | Directory | Inheritance parent | Coverage |
|---|---|---|---|---|
| `RRConverter` | RR unreliable to RR reliable converter group | `Tests/Pontifex.Factory.Tests/RRConverter` | — (root) | [`Coverage.md`](Coverage.md) |

## Naming conventions

- Layer name = subsystem name: `RRConverter`.
- Suite root namespace: `Pontifex.Factory.Tests.RRConverter`.
- Test file = `<Subject>Tests.cs`; fixture class = `<Subject>Tests`.
- Harness types live in `Pontifex.Factory.Tests.RRConverter.Harness`; harness self-tests live in
  `Pontifex.Factory.Tests.RRConverter.Harness.Tests`.
- Every suite fixture carries `[Category("Factory.RRConverter")]`; a harness self-test fixture
  carries `[Category("Factory.RRConverter.Harness")]` instead.
- Test methods = `Method_Scenario_ExpectedResult`.

## Directory layout

```
RRConverter/
├── README.md
├── Coverage.md
├── Harness/
│   ├── FakeRRUnreliableNetwork.cs
│   ├── LinkPairHarness.cs
│   ├── RecordingRRReliableHandlers.cs
│   ├── ScriptedConverterClient.cs
│   ├── ScriptedConverterServer.cs
│   ├── ScriptedRRReliableServerHandler.cs
│   ├── TrackingMemoryRental.cs
│   └── Tests/
│       └── TrackingMemoryRentalTests.cs
└── Tests/
    ├── RRConverterLinkTests.cs
    ├── RRConverterProtocolTests.cs
    ├── RRUnreliableToRRReliableClientTests.cs
    ├── Integration/
    │   ├── RRUnreliableToRRReliableServerTests.cs
    │   └── RRUnreliableToRRReliableTests.cs
    └── Probes/
        └── RRConverterAllocationTests.cs
```

`Tests/` belongs to the single `RRConverter` layer. `Harness/` holds the link pair, the fake
network and the scripted client and server peers, the scripted reliable server application, the
recording handlers, the recording carrier consumer, and the tracking memory rental;
`Harness/Tests/` holds the rental self-test.

## Groups

`Tests/Integration/` is the declared integration group. It holds the fixtures that depend on the
reused reliable core's dispatch thread, on a production pump, or on the full end-to-end flow. Its
members are `RRUnreliableToRRReliableServerTests` (server wrapper over the scripted peers) and
`RRUnreliableToRRReliableTests` (end-to-end client/server conversion and the public converter).

`Tests/Probes/` is the declared allocation group. Its only fixture is
`RRConverterAllocationTests`. The probes drive `RRConverterLink` and the client and server
wrappers' manual pumps directly on the test thread, so the reused core's callback and dispatch
threads are never measured. The fake network's thread recording is disabled for the probes so
harness bookkeeping does not enter the ceiling.

## Harness layout and sharing

Harness doubles are hand-written; no mocking library is used.

- `Harness/LinkPairHarness.cs` — one `LinkPairHarness` per test. It owns two
  `RRConverterLink` instances, a manual clock, and two `RecordingPacketConsumer` carriers. It
  exposes pump, deliver, drop, duplicate, deliver-by-delivery-id, and manual-clock operations, so
  retransmission, duplication, and reordering are driven explicitly without sleeps. Each carrier
  prepends one byte to every emitted packet and the delivery operation strips it, modelling a
  carrier that frames payloads in place.
- `Harness/TrackingMemoryRental.cs` — wraps a fresh `MemoryRental` and counts collectable
  acquisitions and reference-count transitions to zero. `Live` is `Acquired - Released`; `Errors`
  records reference-counter errors such as a double release. The ownership tests assert that a
  cleared link or a caller-owned rejected frame leaves nothing live and no error.
- `Harness/FakeRRUnreliableNetwork.cs` — two real `RRUnreliable` abstract cores over a synchronous
  in-process carrier, a shared manual clock and timer factory, per-direction drop, reject,
  duplicate, and reorder controls, and thread-id recording that can be switched off for allocation
  probes.
- `Harness/ScriptedConverterServer.cs` — the scripted unreliable peer. It answers the handshake,
  owns a real `RRConverterLink` for the downlink, acknowledges delivery-managed packets, holds or
  releases a poll, and can inject a raw downlink payload for permanent-link-failure tests.
- `Harness/ScriptedConverterClient.cs` — the scripted converter client peer. It sends direct
  handshake, poll, and data segments through a real RR unreliable client, owns a real
  `RRConverterLink` for both directions, records every control reply and outer reliable frame, and
  keeps the link on the thread that pumps it.
- `Harness/ScriptedRRReliableServerHandler.cs` — the scripted reliable server application. It
  records every request, can answer or hold the handles, and records every send result so the
  bounded uplink tests observe `BufferOverflow`.
- `Harness/RecordingRRReliableHandlers.cs` — recording reliable and unreliable handler doubles
  used by the client wrapper tests and the production-pump server test.
- `Harness/Tests/TrackingMemoryRentalTests.cs` — the only harness self-test. It carries
  `Factory.RRConverter.Harness` instead of the suite root category.
- Harness is local to this suite and is not shared with any sibling suite.

## Coverage

Coverage is recorded per layer in the root layer's [Coverage.md](Coverage.md). The single layer
records every test, the contract clause it proves, non-extractable notes, and known gaps. Tests in
groups are recorded there too.

## Categories

- Suite root category: `Factory.RRConverter`. Every fixture in this suite carries it.
- Additional filtering categories:
  - `Factory.RRConverter.Allocation` — allocation probes. Non-default facet; excluded from the
    main filter. The strict run is Release; the probes carry both the root category and this facet
    category.
  - `Factory.RRConverter.Integration` — tests that depend on the reused reliable core's dispatch
    thread or on the end-to-end flow. Non-default facet; excluded from the main filter.
- Harness category: `Factory.RRConverter.Harness`. It is carried by harness self-tests only; the
  current self-test is `TrackingMemoryRentalTests`.

## Running

Run the whole test project:

```
dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj
```

Filter to this suite, including its facets:

```
dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter" --logger "console;verbosity=detailed"
```

Run the default suite: everything except the allocation and integration facets:

```
dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter&TestCategory!=Factory.RRConverter.Allocation&TestCategory!=Factory.RRConverter.Integration" --logger "console;verbosity=detailed"
```

Filter to the protocol fixture:

```
dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "FullyQualifiedName~RRConverterProtocolTests" --logger "console;verbosity=detailed"
```

Filter to the link fixture:

```
dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "FullyQualifiedName~RRConverterLinkTests" --logger "console;verbosity=detailed"
```

Filter to the client wrapper fixture:

```
dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "FullyQualifiedName~RRUnreliableToRRReliableClientTests" --logger "console;verbosity=detailed"
```

Run the integration facet:

```
dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter.Integration&TestCategory!=Factory.RRConverter.Allocation" --logger "console;verbosity=detailed"
```

Filter to the server wrapper fixture:

```
dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "FullyQualifiedName~RRUnreliableToRRReliableServerTests" --logger "console;verbosity=detailed"
```

Filter to the end-to-end conversion fixture:

```
dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "FullyQualifiedName~RRUnreliableToRRReliableTests" --logger "console;verbosity=detailed"
```

Run the allocation facet. This is the strict run: it must use Release because the Debug build only
asserts that measured values are non-negative, while Release asserts the zero idle gate and the
absolute per-segment ceiling:

```
dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj -c Release --filter "TestCategory=Factory.RRConverter.Allocation" --logger "console;verbosity=detailed"
```

The default suite run (the main filter) excludes the allocation facet
(`TestCategory!=Factory.RRConverter.Allocation`) and the integration facet, so a default run never
executes allocation probes.

Run the harness self-tests:

```
dotnet test Tests/Pontifex.Factory.Tests/Pontifex.Factory.Tests.csproj --filter "TestCategory=Factory.RRConverter.Harness" --logger "console;verbosity=detailed"
```

## Adding tests

1. Put the test under `Tests/`, or under a group folder inside `Tests/` when the suite grows a
   cohesive subgroup.
2. Exercise the subject through its internal contract. This suite can see `Pontifex` internals
   through `InternalsVisibleTo`.
3. Keep new doubles local to this suite under `Harness/`; sibling suites must not share harness.
4. Keep the default run deterministic: replace the clock, the timer factory, and the carrier with
   harness doubles and complete callbacks explicitly, never with sleeps.
5. Record the test in [Coverage.md](Coverage.md) in the same change.

## Adding a layer

This suite has exactly one layer; adding a layer is not applicable. If the subject turns into an
inheritance tree, convert the suite to an Abstract Test Suit as described in
[Tests/RULES.md](../../RULES.md).

## Out of scope

- `RRReliable` and `RRUnreliable` semantics, codecs, and contracts. Those belong to their own
  suites; this suite only consumes the constants and frame headers it must place.
- The delivery-manager wire format, acking, retransmission, chunking, and duplicate suppression as
  delivery-manager contracts. Those belong to the delivery-manager suites; this suite proves only
  the limits the converter derives from them and the link's use of them.
- The raw `RawUnreliable` to `RawReliable` converter and its handshake. That belongs to the
  `Factory.Converters` suite.
- Converter-graph path selection and compilation wiring. Those belong to the loose
  `ConvertersGraphTests` and to the `Factory.Bootstrap` and `Factory.Compilation` suites.
- Allocation behaviour of the reused reliable core's callback and dispatch threads, the inner
  unreliable transport as a standalone subject, and the delivery-manager internals as separate
  subjects. The allocation facet measures only the converter-owned path that reaches those
  components, and reports a single large-frame emission separately outside the ceiling.

## Rules

This suite follows [Tests/RULES.md](../../RULES.md).
