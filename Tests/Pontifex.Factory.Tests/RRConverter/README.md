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

- [RRConverterProtocol.cs](../../../Pontifex/Converters/RRUnreliable/Link/RRConverterProtocol.cs) —
  the physical segment protocol, the control envelopes, the handshake and pump constants, and the
  size formulas.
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

The converter-owned implementation specification is a later deliverable of the conversion work and
will be linked here when it exists.

## Layers

| Layer | Subject | Directory | Inheritance parent | Coverage |
|---|---|---|---|---|
| `RRConverter` | RR unreliable to RR reliable converter group | `Tests/Pontifex.Factory.Tests/RRConverter` | — (root) | [`Coverage.md`](Coverage.md) |

## Naming conventions

- Layer name = subsystem name: `RRConverter`.
- Suite root namespace: `Pontifex.Factory.Tests.RRConverter`.
- Test file = `<Subject>Tests.cs`; fixture class = `<Subject>Tests`.
- Test methods = `Method_Scenario_ExpectedResult`.
- Harness types, when they exist, live in `Pontifex.Factory.Tests.RRConverter.Harness`.
- Every fixture carries `[Category("Factory.RRConverter")]`.

## Directory layout

```
RRConverter/
├── README.md
├── Coverage.md
└── Tests/
    └── RRConverterProtocolTests.cs
```

`Tests/` belongs to the single `RRConverter` layer. `Harness/` does not exist yet; the delivery
link, the fake network, and the recording doubles are added by later stages of the conversion work
and will be listed here when they land.

## Groups

There are no groups yet. All current test files live directly under `Tests/`.

## Harness layout and sharing

There is no harness yet, so there are no harness self-tests and the `Factory.RRConverter.Harness`
category is reserved but unused. Harness doubles, when added, belong to this layer's `Harness/`
directory and are not shared with any sibling suite.

## Coverage

Coverage is recorded per layer in the root layer's [Coverage.md](Coverage.md). The single layer
records every test, the contract clause it proves, non-extractable notes, and known gaps. Tests in
groups are recorded there too.

## Categories

- Suite root category: `Factory.RRConverter`. Every fixture in this suite carries it.
- Additional filtering categories:
  - `Factory.RRConverter.Allocation` — allocation probes. Non-default facet; excluded from the
    main filter.
  - `Factory.RRConverter.Integration` — tests that depend on the reused reliable core's dispatch
    thread or on the end-to-end flow. Non-default facet; excluded from the main filter.
- Harness category: `Factory.RRConverter.Harness` is reserved for future harness self-tests and is
  not used today.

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
- The delivery-manager wire format, acking, retransmission, chunking, and duplicate suppression.
  Those belong to the delivery-manager suites; this suite only proves the limits the converter
  derives from them.
- The raw `RawUnreliable` to `RawReliable` converter and its handshake. That belongs to the
  `Factory.Converters` suite.
- Converter-graph path selection and compilation wiring. Those belong to the loose
  `ConvertersGraphTests` and to the `Factory.Bootstrap` and `Factory.Compilation` suites.
- Allocation ceilings and end-to-end conversion. Those are the `Factory.RRConverter.Allocation`
  and `Factory.RRConverter.Integration` facets delivered by later stages.

## Rules

This suite follows [Tests/RULES.md](../../RULES.md).
