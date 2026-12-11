# RRUnreliableToRRReliableConverter Direct Coverage

| Field | Value |
| --- | --- |
| Layer | Root |
| Subject | RR unreliable to RR reliable conversion over the Direct carrier |
| Directory | `Tests/Pontifex.Transport.Direct.Tests/RR/RRUnreliableToRRReliable/` |
| Inheritance parent | none (root, Test Suit) |
| Contract | [RRReliable](../../../../Pontifex/Abstractions/Transports/RR/Reliable/Specification.md), [RRUnreliable](../../../../Pontifex/Abstractions/Transports/RR/Unreliable/Specification.md), [Direct RRUnreliable](../../../../Transports/Pontifex.Transport.Direct/RR/Unreliable/Specification.md), [RRUnreliableToRRReliableConverter.cs](../../../../Pontifex/Converters/RRUnreliable/RRUnreliableToRRReliableConverter.cs) |

The suite creates the internal `RRUnreliableDirectClient` and `RRUnreliableDirectServer` directly,
converts both roles with the public `RRUnreliableToRRReliableConverter`, binds the converted server
handler, and starts the converted server before the converted client. Every fixture carries both
`Direct.RRConverter` and `Direct.RRConverter.Integration`, so the suite's default filter selects no
tests by design.

## Covered

| Test | Contract clause or behaviour | What the test proves | Non-extractable notes |
| --- | --- | --- | --- |
| `Request_WhenAnsweredWithTwoResponsesAndFinish_DeliversOrderedResponsesAndNormalFinish` | Ordered responses followed by exactly one completion | A request with a single-chunk `4096`-byte payload reaches the converted server unchanged and two responses arrive in send order before `Finish(Normal)` | The server handler leaves the handle undecided and answers from the test thread, so the proof spans the long-poll downlink batch. The inner pair uses a `30` s TTL and the production pump; the test waits on bounded events. |
| `ConvertedTransports_ReportTheReliableTypeAndStartTheProductionPump` | Converted type identity and carrier startup | Both converted transports report `TransportType.RRReliable`, and both production pump threads start and run off the test thread without `PumpForTests` | The converter is invoked with no memory or logger override, so the wrappers use the inner transports' own memory and logger. The pump thread ids are observed after a request completes, which implies the handshake and both pumps ran. |
| `Request_WhenCanceled_CompletesOnceAsCanceled` | Cancellation | A live pending request completes exactly once as `Finish(Canceled)` after the client handler cancels it | The test waits until the server presented the request, so the cancel reaches an accepted request rather than a provisional one. The inner pair uses the production pump with a bounded wait. |
| `Request_WhenTheClientStops_CompletesAsFailed` | Stop completes pending work | Stopping the converted client completes its pending request as `Finish(Failed)` | The test waits until the server presented the request before stopping. The stop also stops the inner Direct client first; the server side is torn down by the fixture. |

## Planned

| Missing test | Owner layer |
| --- | --- |
| None for this layer. The suite has one integration fixture and no non-integration fixture by design. | — |

## Deferred by design

| Requirement | Reason |
| --- | --- |
| Multi-chunk fragmentation and the exact `MessageMaxByteSize` boundary | Covered cheaply on the fake inner network by the Factory `RRConverter` suite; this suite only proves that a single-chunk few-KiB payload crosses the Direct carrier and both conversion layers. |
| TTL expiry, reaping and reconnect, two-client isolation, duplicate suppression, and the reject path over Direct | These conversion facets are covered on the fake network by the Factory `RRConverter` suite. This suite pins the Direct carrier result for ordered responses, completion, cancellation, stop, type identity, and the production pump. |
| Converter allocation probes | The allocation facet measures the link and wrappers on a manual pump in the Factory `RRConverter` suite; the Direct carrier's thread and channel allocations are outside the converter-owned budget. |
| A non-integration fixture and a non-zero default run | The Direct carrier and the converted transports use real threads, so every fixture is an integration facet. A scripted single-threaded Direct variant does not exist. |
| Direct carrier internals and lifecycle | The `RRUnreliableDirect` suite owns the carrier behaviour; this suite uses the carrier only as the inner pair. |
| Exact-once buffer ownership accounting | The Factory `RRConverter` suite asserts it with a tracking memory rental across the success, drop, and teardown paths. This suite follows the release rules in its recording handlers but does not re-count live resources. |
