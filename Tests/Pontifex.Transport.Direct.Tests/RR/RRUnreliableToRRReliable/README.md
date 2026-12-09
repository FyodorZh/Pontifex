# RRUnreliableToRRReliableConverter Direct Test Suit

## Rationale

The converter is proven end-to-end on the fake inner network in the Factory suite, but that proof
runs on hand-driven pumps and a scripted carrier. This suite runs the same conversion over the real
in-process Direct carrier with the production pump threads of both converted transports. It pins
the carrier-level result: ordered responses, the terminal completion, cancellation, a stop, the
converted type identity, and the live pump without any test-side pumping.

## Suite type

**Test Suit.** The subject is one small, tightly coupled group: the public
`RRUnreliableToRRReliableConverter` plus the pair it produces from the existing internal
`RRUnreliableDirectClient` and `RRUnreliableDirectServer` carrier types.

## Root subject

- `RRUnreliableToRRReliableConverter` driving `RRUnreliableDirectClient` and
  `RRUnreliableDirectServer` as the inner RR unreliable carrier pair.

## Contract references

- [`RRReliable` specification](../../../../Pontifex/Abstractions/Transports/RR/Reliable/Specification.md)
  — the outer contract the converted pair must satisfy.
- [`RRUnreliable` specification](../../../../Pontifex/Abstractions/Transports/RR/Unreliable/Specification.md)
  — the inner contract of the Direct carrier pair.
- [Direct RRUnreliable specification](../../../../Transports/Pontifex.Transport.Direct/RR/Unreliable/Specification.md)
  — the carrier choices of the inner pair.
- Production sources:
  [`RRUnreliableToRRReliableConverter.cs`](../../../../Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableConverter.cs),
  [`RRUnreliableToRRReliableClient.cs`](../../../../Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableClient.cs),
  [`RRUnreliableToRRReliableServer.cs`](../../../../Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableServer.cs),
  and the Direct carrier under
  [`Transports/Pontifex.Transport.Direct/RR/Unreliable/`](../../../../Transports/Pontifex.Transport.Direct/RR/Unreliable/).

## Layer

| Layer | Subject | Directory | Inheritance parent | Coverage |
| --- | --- | --- | --- | --- |
| Root | RR unreliable to RR reliable conversion over the Direct carrier | `Tests/Pontifex.Transport.Direct.Tests/RR/RRUnreliableToRRReliable/` | none | [`Coverage.md`](Coverage.md) |

## Naming convention

Fixtures are `<Subject>Tests`. Test names use `Scenario_expected_result`, for example
`Request_WhenCanceled_CompletesOnceAsCanceled`.

## Directory layout

```text
RR/RRUnreliableToRRReliable/
  README.md
  Coverage.md
  Harness/
    ConverterTestMessages.cs
    RecordingConverterHandlers.cs
  Tests/
    Integration/
      RRUnreliableToRRReliableDirectTests.cs
```

`Tests/Integration/` is a group, not a layer.

## Harness

- `RecordingConverterHandlers.cs` supplies a client request handler that records every ordered
  response and the terminal completion, and a server handler that records every presented request
  and answers it later through the recorded reliable handle.
- `ConverterTestMessages.cs` builds a one-element payload of an exact serialized size, so the test
  can prove that a single-chunk few-KiB payload crosses both conversion layers unchanged.

The harness is test-only. There are no harness self-tests, so the `Direct.RRConverter.Harness`
category is not used.

## Coverage

Coverage is recorded per layer in [`Coverage.md`](Coverage.md). The root layer covers every test in
the suite, including the `Tests/Integration/` group.

## Categories and commands

- Suite root category: `Direct.RRConverter`.
- Additional category: `Direct.RRConverter.Integration`.

Every fixture in this suite is an integration fixture: it drives the production pump threads of the
converted transports over the real in-process carrier. The suite therefore has no non-integration
fixture, and the suite default run below selects zero tests by design. Run the integration command
to execute the suite.

```bash
dotnet test Tests/Pontifex.Transport.Direct.Tests/Pontifex.Transport.Direct.Tests.csproj \
  --filter "TestCategory=Direct.RRConverter&TestCategory!=Direct.RRConverter.Integration"
dotnet test Tests/Pontifex.Transport.Direct.Tests/Pontifex.Transport.Direct.Tests.csproj \
  --filter "TestCategory=Direct.RRConverter.Integration"
```

The project-wide default run excludes every fixture that carries an `*.Integration` category, so it
does not execute this suite either:

```bash
dotnet test Tests/Pontifex.Transport.Direct.Tests/Pontifex.Transport.Direct.Tests.csproj \
  --filter "TestCategory!~Integration"
```

## Adding tests

Add a new test file under `Tests/` or `Tests/Integration/`. A new `*Tests.cs` file contains exactly
one fixture named `<Subject>Tests`, carries `[Category("Direct.RRConverter")]`, and uses the
`Pontifex.Tests.RR.RRUnreliableToRRReliable` namespace. A fixture that depends on real threads or
the production pump also carries `[Category("Direct.RRConverter.Integration")]`. Record the test in
`Coverage.md` in the same change.

A Test Suit has exactly one root layer. Do not add a nested layer; if a test needs a different
subject, create a separate suite. Place test files in `Tests/` or in a group below it. New harness
types belong in `Harness/`; groups must not contain harness.

## Groups

| Group | Directory |
| --- | --- |
| Integration | `Tests/Integration/` |

## Out of scope

- The converter protocol, constants, link core, and wrapper internals: the Factory
  `RRConverter` suite owns them, including multi-chunk fragmentation, the exact maximum payload,
  TTLs, reaping, and the allocation probes.
- The fake inner network and its scripted peers: the Factory suite owns them.
- The Direct RR unreliable carrier internals and lifecycle: the `RRUnreliableDirect` suite owns
  them.
- The reusable RR reliable core and the RR reliable Direct carrier: their own suites cover them.
- Exact-once buffer ownership accounting for queued, dropped, and teardown paths: the Factory
  `RRConverter` suite asserts it with a tracking memory rental. This suite follows the release
  rules in its handlers but does not re-count them.
- Cross-process or socket behaviour: the Direct carrier is in-process only.

## Rules

This suite follows [`Tests/RULES.md`](../../../RULES.md).
