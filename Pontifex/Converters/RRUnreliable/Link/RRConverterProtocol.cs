using System;
using System.Text;
using Actuarius.Collections;
using Actuarius.Memory;
using Pontifex.RR.Reliable;
using Pontifex.RR.Unreliable;
using Pontifex.Utils;

namespace Pontifex.Converters
{
    /// <summary>
    /// Kind of a converter control frame. The value travels as a <see cref="byte"/> element after
    /// the common control prefix.
    /// </summary>
    internal enum RRConverterControlKind : byte
    {
        /// <summary>The client offers its outer maximum and request TTL to the server.</summary>
        HandshakeRequest = 0,

        /// <summary>The server accepted the offered maximum.</summary>
        HandshakeAccepted = 1,

        /// <summary>The server refused the offer.</summary>
        HandshakeReject = 2,

        /// <summary>The client keeps exactly one empty poll outstanding to receive downlink data.</summary>
        Poll = 3
    }

    /// <summary>
    /// The physical segment protocol of the RR unreliable to RR reliable converter.
    /// </summary>
    /// <remarks>
    /// A physical segment is either a delivery-managed packet or a control frame. The two are
    /// distinguished by the type of the first element: a delivery-managed packet starts with a
    /// <see cref="bool"/> discriminator and a control frame starts with a <see cref="short"/>
    /// version. A control frame is <c>[short version, array name, byte kind, ...]</c> where the
    /// kind-specific suffix is:
    /// <list type="bullet">
    /// <item><description>Request: <c>[int outerMax, int requestTtlMs]</c></description></item>
    /// <item><description>Accepted: <c>[int outerMax]</c></description></item>
    /// <item><description>Reject: <c>[array text?]</c>, a <see cref="UnionDataType.NullArray"/> when
    /// there is no text</description></item>
    /// <item><description>Poll: nothing</description></item>
    /// </list>
    /// Names are UTF-8 <see cref="MultiRefByteArray"/> elements. The parsers validate element
    /// counts, element types, and the reject text only; a foreign version or name parses
    /// successfully and is compared by the caller.
    /// </remarks>
    internal static class RRConverterProtocol
    {
        /// <summary>The control frame protocol version.</summary>
        public const short Version = 1;

        /// <summary>The control frame protocol name.</summary>
        public const string Name = "rr-converter";

        /// <summary>The largest number of response messages one inner response may carry.</summary>
        public const int MaxBatchMessageCount = RRUnreliableFrame.MaxMessageCount;

        /// <summary>Delay between two handshake request attempts.</summary>
        public const int HandshakeRetryMilliseconds = 250;

        /// <summary>Deadline after which an unaccepted handshake fails.</summary>
        public const int HandshakeTimeoutMilliseconds = 10000;

        /// <summary>Upper bound of a server-side long-poll hold.</summary>
        public const int MaxHoldMilliseconds = 5000;

        /// <summary>Timed wait of the client and server pump threads.</summary>
        public const int PumpPeriodMilliseconds = 10;

        /// <summary>Timed wait of the server pump thread between hold deadline checks.</summary>
        public const int HoldCheckPeriodMilliseconds = 10;

        /// <summary>Idle time after which the server reaps a converter session.</summary>
        public const int SessionIdleTimeoutMilliseconds = 60000;

        /// <summary>The largest number of data segments the client keeps in flight.</summary>
        public const int MaxInFlightDataSegments = 4;

        /// <summary>The number of reusable segment handlers owned by the client transport.</summary>
        public const int HandlerPoolCapacity = 32;

        /// <summary>Capacity of the client send and pre-handshake queues.</summary>
        public const int SendQueueCapacity = 1024;

        /// <summary>Capacity of an inbound response queue.</summary>
        public const int InboundQueueCapacity = 1024;

        /// <summary>Capacity of a session uplink queue.</summary>
        public const int OutboxCapacity = 1024;

        /// <summary>Capacity of the delivery-manager output queue of a converter link.</summary>
        public const int DmOutputQueueCapacity = 4096;

        /// <summary>
        /// The largest number of dispatcher chunks a converter link schedules before it defers
        /// further frames.
        /// </summary>
        public const int MaxOutstandingChunks = 512;

        /// <summary>
        /// The largest distance between the oldest outstanding delivery id and the next id the link
        /// may schedule.
        /// </summary>
        /// <remarks>
        /// <see cref="DeliveryId"/> comparisons are only valid within half of the 16-bit range
        /// (32,767), and the peer's sorter rejects an id that far from its expected base. Stopping
        /// scheduling at this span keeps the peer's ordering window intact and keeps a live id from
        /// being reused after the full 65,535-id cycle. The value leaves a margin below the
        /// half-range.
        /// </remarks>
        public const int MaxOutstandingIdSpan = 30000;

        /// <summary>Capacity of the delivery-manager retransmission dispatcher.</summary>
        public const int DmDispatcherCapacity = 5000;

        /// <summary>Capacity of the delivery-manager inbound deduplication window.</summary>
        public const int DmDeduplicatorCapacity = 1024;

        /// <summary>Retry budget of one delivery-managed message.</summary>
        public const int DeliveryRetryTimeoutMilliseconds = 30000;

        /// <summary>Base interval of the delivery-manager retry backoff.</summary>
        public const int DeliveryRetryBaseIntervalMilliseconds = 100;

        /// <summary>Number of the control frame elements common to every kind.</summary>
        private const int ControlPrefixCount = 3;

        /// <summary>Number of the request frame elements.</summary>
        private const int HandshakeRequestCount = ControlPrefixCount + 2;

        /// <summary>Number of the accepted and reject frame elements.</summary>
        private const int HandshakeReplyCount = ControlPrefixCount + 1;

        /// <summary>The minimum inner maximum the converter supports.</summary>
        private const int MinInnerMessageMaxByteSize = 64;

        /// <summary>
        /// The delivery-manager wire bytes reserved on top of the delivery-manager maximum: the
        /// <see cref="bool"/> discriminator, the chunk id, the delivery id, the list-count
        /// varint, and the largest array-length varint.
        /// </summary>
        private const int DmWireReservationBytes = 5;

        /// <summary>The delivery-manager multi-chunk overhead claimed by the splitter.</summary>
        private const int DmMultiChunkOverheadBytes = 10;

        /// <summary>The delivery-manager safety margin.</summary>
        private const int DmSafetyMarginBytes = 4;

        /// <summary>The largest number of chunks one delivery-managed message may use.</summary>
        private const int DmMaxChunks = 255;

        /// <summary>
        /// Computes the delivery-manager maximum for an inner transport maximum.
        /// </summary>
        /// <param name="innerMessageMaxByteSize">The inner transport maximum.</param>
        /// <returns>The delivery-manager maximum, five bytes below the supplied maximum.</returns>
        /// <exception cref="ArgumentOutOfRangeException">The supplied maximum is below
        /// <c>64</c>, the minimum supported inner maximum.</exception>
        public static int DmMessageMaxByteSize(int innerMessageMaxByteSize)
        {
            if (innerMessageMaxByteSize < MinInnerMessageMaxByteSize)
            {
                throw new ArgumentOutOfRangeException(nameof(innerMessageMaxByteSize),
                    "The inner maximum must be at least " + MinInnerMessageMaxByteSize + " bytes.");
            }

            return innerMessageMaxByteSize - DmWireReservationBytes;
        }

        /// <summary>
        /// Computes the outer maximum the converted reliable transport reports for an inner
        /// transport maximum.
        /// </summary>
        /// <param name="innerMessageMaxByteSize">The inner transport maximum.</param>
        /// <returns>The outer maximum: the delivery maximum minus the largest reliable header and
        /// the list-count varint.</returns>
        /// <exception cref="ArgumentOutOfRangeException">The inner maximum is below
        /// <c>64</c>, or the computed outer maximum is below one.</exception>
        public static int OuterMessageMaxByteSize(int innerMessageMaxByteSize)
        {
            int multiChunkMax = DmMessageMaxByteSize(innerMessageMaxByteSize)
                                - DmMultiChunkOverheadBytes - DmSafetyMarginBytes;
            int dmDeliveryMax = multiChunkMax * DmMaxChunks;
            int outer = dmDeliveryMax - RRReliableFrame.MaxOverheadBytes - 1;

            if (outer < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(innerMessageMaxByteSize),
                    "The computed outer maximum is below one byte.");
            }

            return outer;
        }

        /// <summary>
        /// Computes how long the server may hold a long poll.
        /// </summary>
        /// <param name="clientRequestTtlMs">The request TTL inherited from the client inner
        /// transport.</param>
        /// <param name="serverResponseTtlMs">The response TTL inherited from the server inner
        /// transport.</param>
        /// <returns>Half of the smaller TTL, clamped to <c>[1, MaxHoldMilliseconds]</c>.</returns>
        /// <exception cref="ArgumentOutOfRangeException">Either TTL is non-positive.</exception>
        public static int HoldMilliseconds(int clientRequestTtlMs, int serverResponseTtlMs)
        {
            if (clientRequestTtlMs < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(clientRequestTtlMs));
            }

            if (serverResponseTtlMs < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(serverResponseTtlMs));
            }

            int half = Math.Min(clientRequestTtlMs, serverResponseTtlMs) / 2;
            return Math.Max(1, Math.Min(MaxHoldMilliseconds, half));
        }

        /// <summary>
        /// Tells a delivery-managed packet from a control frame.
        /// </summary>
        /// <param name="frame">The received physical segment.</param>
        /// <returns><see langword="true"/> when the first element is a <see cref="bool"/> and the
        /// segment is therefore a delivery-managed packet.</returns>
        public static bool IsDmPacket(UnionDataList frame)
        {
            return frame.PeekFirstType() == UnionDataType.Bool;
        }

        /// <summary>
        /// Builds a handshake request frame.
        /// </summary>
        /// <param name="pool">The pool that owns the returned frame.</param>
        /// <param name="outerMessageMax">The outer maximum offered by the client.</param>
        /// <param name="requestTtlMs">The request TTL inherited by the client.</param>
        /// <exception cref="ArgumentOutOfRangeException">The maximum or the TTL is
        /// non-positive.</exception>
        public static UnionDataList BuildHandshakeRequest(ICollectablePool pool, int outerMessageMax,
            int requestTtlMs)
        {
            if (outerMessageMax < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(outerMessageMax));
            }

            if (requestTtlMs < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(requestTtlMs));
            }

            UnionDataList frame = BuildControlPrefix(pool, RRConverterControlKind.HandshakeRequest);
            frame.PutLast(new UnionData(outerMessageMax));
            frame.PutLast(new UnionData(requestTtlMs));
            return frame;
        }

        /// <summary>
        /// Builds an accepted handshake frame.
        /// </summary>
        /// <param name="pool">The pool that owns the returned frame.</param>
        /// <param name="outerMessageMax">The outer maximum the server accepted.</param>
        /// <exception cref="ArgumentOutOfRangeException">The maximum is non-positive.</exception>
        public static UnionDataList BuildHandshakeAccepted(ICollectablePool pool, int outerMessageMax)
        {
            if (outerMessageMax < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(outerMessageMax));
            }

            UnionDataList frame = BuildControlPrefix(pool, RRConverterControlKind.HandshakeAccepted);
            frame.PutLast(new UnionData(outerMessageMax));
            return frame;
        }

        /// <summary>
        /// Builds a rejected handshake frame.
        /// </summary>
        /// <param name="pool">The pool that owns the returned frame.</param>
        /// <param name="text">The diagnostic text, or <see langword="null"/> for none.</param>
        public static UnionDataList BuildHandshakeReject(ICollectablePool pool, string? text)
        {
            UnionDataList frame = BuildControlPrefix(pool, RRConverterControlKind.HandshakeReject);
            frame.PutLast(text is null
                ? new UnionData((IMultiRefReadOnlyByteArray?)null)
                : new UnionData(new MultiRefByteArray(Encoding.UTF8.GetBytes(text))));
            return frame;
        }

        /// <summary>
        /// Builds an empty poll frame.
        /// </summary>
        /// <param name="pool">The pool that owns the returned frame.</param>
        public static UnionDataList BuildPoll(ICollectablePool pool)
        {
            return BuildControlPrefix(pool, RRConverterControlKind.Poll);
        }

        /// <summary>
        /// Parses the common control frame prefix without consuming the kind payload.
        /// </summary>
        /// <param name="frame">The received segment. The caller owns it.</param>
        /// <param name="kind">The control kind.</param>
        /// <param name="version">The echoed protocol version.</param>
        /// <param name="name">The echoed protocol name.</param>
        /// <returns><see langword="true"/> when the frame carries a complete control prefix;
        /// otherwise <see langword="false"/>.</returns>
        public static bool TryParseControl(UnionDataList frame, out RRConverterControlKind kind,
            out short version, out string name)
        {
            kind = default;
            version = 0;
            name = string.Empty;

            IReadOnlyArray<UnionData> elements = frame.Elements;

            if (elements.Count < ControlPrefixCount)
            {
                return false;
            }

            if (elements[0].Type != UnionDataType.Short ||
                elements[1].Type != UnionDataType.Array ||
                elements[2].Type != UnionDataType.Byte)
            {
                return false;
            }

            version = elements[0].Alias.ShortValue;
            name = DecodeText(elements[1]);
            kind = (RRConverterControlKind)elements[2].Alias.ByteValue;
            return true;
        }

        /// <summary>
        /// Parses a handshake request payload.
        /// </summary>
        /// <param name="frame">The received frame. The caller owns it.</param>
        /// <param name="outerMessageMax">The offered outer maximum.</param>
        /// <param name="requestTtlMs">The offered request TTL.</param>
        /// <returns><see langword="true"/> when the frame is a well-formed request. The numeric
        /// values are not validated.</returns>
        public static bool TryParseHandshakeRequest(UnionDataList frame, out int outerMessageMax,
            out int requestTtlMs)
        {
            outerMessageMax = 0;
            requestTtlMs = 0;

            if (!HasControlPrefix(frame, HandshakeRequestCount))
            {
                return false;
            }

            IReadOnlyArray<UnionData> elements = frame.Elements;

            if (elements[3].Type != UnionDataType.Int || elements[4].Type != UnionDataType.Int)
            {
                return false;
            }

            outerMessageMax = elements[3].Alias.IntValue;
            requestTtlMs = elements[4].Alias.IntValue;
            return true;
        }

        /// <summary>
        /// Parses an accepted handshake payload.
        /// </summary>
        /// <param name="frame">The received frame. The caller owns it.</param>
        /// <param name="outerMessageMax">The accepted outer maximum.</param>
        /// <returns><see langword="true"/> when the frame is a well-formed accepted reply. The
        /// numeric value is not validated.</returns>
        public static bool TryParseHandshakeAccepted(UnionDataList frame, out int outerMessageMax)
        {
            outerMessageMax = 0;

            if (!HasControlPrefix(frame, HandshakeReplyCount))
            {
                return false;
            }

            if (frame.Elements[3].Type != UnionDataType.Int)
            {
                return false;
            }

            outerMessageMax = frame.Elements[3].Alias.IntValue;
            return true;
        }

        /// <summary>
        /// Parses a rejected handshake payload.
        /// </summary>
        /// <param name="frame">The received frame. The caller owns it.</param>
        /// <param name="text">The diagnostic text, or <see langword="null"/> when the frame carries
        /// no text.</param>
        /// <returns><see langword="true"/> when the frame is a well-formed reject.</returns>
        public static bool TryParseHandshakeReject(UnionDataList frame, out string? text)
        {
            text = null;

            if (!HasControlPrefix(frame, HandshakeReplyCount))
            {
                return false;
            }

            IReadOnlyArray<UnionData> elements = frame.Elements;

            if (elements[3].Type == UnionDataType.NullArray)
            {
                return true;
            }

            if (elements[3].Type != UnionDataType.Array)
            {
                return false;
            }

            text = DecodeText(elements[3]);
            return true;
        }

        /// <summary>
        /// Parses a poll payload.
        /// </summary>
        /// <param name="frame">The received frame. The caller owns it.</param>
        /// <returns><see langword="true"/> when the frame carries no kind payload.</returns>
        public static bool TryParsePoll(UnionDataList frame)
        {
            return HasControlPrefix(frame, ControlPrefixCount);
        }

        private static UnionDataList BuildControlPrefix(ICollectablePool pool,
            RRConverterControlKind kind)
        {
            UnionDataList frame = pool.Acquire<UnionDataList>();
            frame.PutLast(new UnionData(Version));
            frame.PutLast(new UnionData(new MultiRefByteArray(Encoding.UTF8.GetBytes(Name))));
            frame.PutLast(new UnionData((byte)kind));
            return frame;
        }

        private static bool HasControlPrefix(UnionDataList frame, int elementCount)
        {
            IReadOnlyArray<UnionData> elements = frame.Elements;

            if (elements.Count != elementCount)
            {
                return false;
            }

            return elements[0].Type == UnionDataType.Short &&
                   elements[1].Type == UnionDataType.Array &&
                   elements[2].Type == UnionDataType.Byte;
        }

        private static string DecodeText(UnionData element)
        {
            IMultiRefReadOnlyByteArray? bytes = element.Bytes;

            if (bytes == null || bytes.Count == 0)
            {
                return string.Empty;
            }

            return Encoding.UTF8.GetString(bytes.ReadOnlyArray, bytes.Offset, bytes.Count);
        }
    }
}
