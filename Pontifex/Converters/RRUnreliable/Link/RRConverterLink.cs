using System;
using System.Collections.Generic;
using Actuarius.Collections;
using Actuarius.Memory;
using Pontifex.Delivery;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.Converters
{
    /// <summary>
    /// Status of a converter link after a pump iteration.
    /// </summary>
    internal enum RRConverterLinkStatus
    {
        /// <summary>The link is healthy and can continue.</summary>
        Ok,

        /// <summary>The link hit a permanent failure and must not be used anymore.</summary>
        Failed
    }

    /// <summary>
    /// The transport-independent delivery link of the RR unreliable to RR reliable converter.
    /// </summary>
    /// <remarks>
    /// The link turns queued outer frames into ordered, deduplicated, retransmitted
    /// delivery-managed packets and delivers ordered user frames. Every delivery manager call is
    /// confined to one pump thread: <see cref="Pump"/> and <see cref="ProcessIncoming"/> must be
    /// called from the same thread. <see cref="Enqueue"/> is the only thread-safe entry point and
    /// only touches a lock-protected queue.
    /// <para>
    /// The delivery manager retains every emitted packet for retransmission. The link clones each
    /// emitted packet and releases the retained reference before forwarding the clone, so a carrier
    /// or the peer may mutate the clone in place without corrupting the retransmission buffer. The
    /// clone is the only converter-owned allocation on the emission path.
    /// </para>
    /// <para>
    /// The sorter's expected first id is the delivery manager's first id (one) and is never
    /// overwritten by the first received id, so a lost first frame is held until it is
    /// retransmitted instead of being skipped.
    /// </para>
    /// </remarks>
    internal sealed class RRConverterLink
    {
        private readonly IMemoryRental _memory;
        private readonly ILogger _logger;
        private readonly DeliveryManager _dm;
        private readonly DeliverySortingManager _sorting;
        private readonly RetryDeliveryScheduler _scheduler;
        private readonly Action<UnionDataList> _onUserFrame;

        private readonly Queue<UnionDataList> _sendQueue =
            new Queue<UnionDataList>(RRConverterProtocol.SendQueueCapacity);
        private readonly object _sendLock = new object();

        private readonly ChunkCounts _chunkCounts = new ChunkCounts();
        private readonly int _maxOutstandingIdSpan;
        private readonly int _singleChunkMaxByteSize;
        private readonly int _multiChunkMaxByteSize;
        private readonly DmOutputConsumer _dmOutputConsumer;

        private IConsumer<UnionDataList>? _dmPackets;
        private DeliveryId _nextDeliveryId = DeliveryId.Zero;
        private int _deliveryFailureCount;
        private bool _cleared;
        private volatile bool _failed;

        /// <summary>
        /// Initializes the link.
        /// </summary>
        /// <param name="memory">The memory rental that owns every link resource.</param>
        /// <param name="logger">The logger used for failure and malformed-packet reports.</param>
        /// <param name="dmMessageMaxByteSize">The delivery-manager packet maximum.</param>
        /// <param name="onUserFrame">The ordered user-frame callback. It takes ownership of the
        /// frame and must release it on every path.</param>
        /// <param name="maxOutstandingIdSpan">The largest distance between the oldest outstanding
        /// delivery id and the next scheduled id. Scheduling pauses beyond it.</param>
        /// <exception cref="ArgumentOutOfRangeException">The span is below one.</exception>
        public RRConverterLink(IMemoryRental memory, ILogger logger, int dmMessageMaxByteSize,
            Action<UnionDataList> onUserFrame,
            int maxOutstandingIdSpan = RRConverterProtocol.MaxOutstandingIdSpan)
        {
            if (maxOutstandingIdSpan < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxOutstandingIdSpan));
            }

            _memory = memory;
            _logger = logger;
            _onUserFrame = onUserFrame;
            _maxOutstandingIdSpan = maxOutstandingIdSpan;
            _singleChunkMaxByteSize = dmMessageMaxByteSize - 10;
            _multiChunkMaxByteSize = dmMessageMaxByteSize - 14;
            _dmOutputConsumer = new DmOutputConsumer(this);

            _dm = new DeliveryManager(dmMessageMaxByteSize, memory.ByteArraysPool,
                memory.CollectablePool);
            _sorting = new DeliverySortingManager(_dm);
            _scheduler = new RetryDeliveryScheduler(
                TimeSpan.FromMilliseconds(RRConverterProtocol.DeliveryRetryTimeoutMilliseconds),
                RRConverterProtocol.DeliveryRetryBaseIntervalMilliseconds);

            _dm.Delivered += OnDelivered;
            _dm.FailedToDeliver += OnFailedToDeliver;
            _sorting.Received += OnReceived;
            _sorting.FailedToSort += OnFailedToSort;
        }

        /// <summary>
        /// Gets the largest outer frame the link can carry.
        /// </summary>
        public int DeliveryMaxByteSize => _dm.DeliveryMaxByteSize;

        /// <summary>
        /// Gets the number of frames the link currently owns in its send queue.
        /// </summary>
        internal int QueuedFrameCountForTests
        {
            get
            {
                lock (_sendLock)
                {
                    return _sendQueue.Count;
                }
            }
        }

        /// <summary>
        /// Gets a value indicating whether the link hit a permanent failure.
        /// </summary>
        internal bool IsFailedForTests => _failed;

        /// <summary>
        /// Gets the number of dispatcher chunks the link currently considers outstanding.
        /// </summary>
        internal int OutstandingChunksForTests => _chunkCounts.Total;

        /// <summary>
        /// Gets the number of deliveries the link dropped: one whose retry budget was exhausted, or
        /// one whose id was still outstanding across the 16-bit id space.
        /// </summary>
        internal int DeliveryFailureCountForTests => _deliveryFailureCount;

        /// <summary>
        /// Queues an outer frame for delivery.
        /// </summary>
        /// <param name="frame">The frame to send.</param>
        /// <returns><see cref="SendResult.Ok"/> when the link owns the frame;
        /// <see cref="SendResult.BufferOverflow"/> when the send queue is full and the caller keeps
        /// ownership; <see cref="SendResult.Error"/> after <see cref="Clear"/> or a permanent
        /// failure, also with the caller keeping ownership.</returns>
        public SendResult Enqueue(UnionDataList frame)
        {
            lock (_sendLock)
            {
                if (_cleared || _failed)
                {
                    return SendResult.Error;
                }

                if (_sendQueue.Count >= RRConverterProtocol.SendQueueCapacity)
                {
                    return SendResult.BufferOverflow;
                }

                _sendQueue.Enqueue(frame);
                return SendResult.Ok;
            }
        }

        /// <summary>
        /// Feeds one received delivery-managed packet into the link.
        /// </summary>
        /// <param name="dmPacket">The received packet. The delivery manager consumes and releases it
        /// on every path.</param>
        public void ProcessIncoming(UnionDataList dmPacket)
        {
            if (_cleared)
            {
                dmPacket.Release();
                return;
            }

            if (!_dm.ProcessIncoming(dmPacket))
            {
                _logger.e("Malformed delivery-managed packet was dropped");
            }
        }

        /// <summary>
        /// Runs one pump iteration: drains queued frames into the delivery manager and emits every
        /// delivery-managed packet that is due.
        /// </summary>
        /// <param name="nowUtc">The current UTC time used for retransmission decisions.</param>
        /// <param name="dmPackets">The consumer that receives the emitted packets. It consumes each
        /// clone on every return.</param>
        /// <returns><see cref="RRConverterLinkStatus.Failed"/> after a permanent sorter, schedule,
        /// or dispatcher failure.</returns>
        public RRConverterLinkStatus Pump(DateTime nowUtc, IConsumer<UnionDataList> dmPackets)
        {
            if (_failed || _cleared)
            {
                return RRConverterLinkStatus.Failed;
            }

            DrainSendQueue();

            if (_failed)
            {
                return RRConverterLinkStatus.Failed;
            }

            _dmPackets = dmPackets;
            try
            {
                _dm.ProcessOutgoing(_scheduler, nowUtc, _dmOutputConsumer);
            }
            finally
            {
                _dmPackets = null;
            }

            return _failed ? RRConverterLinkStatus.Failed : RRConverterLinkStatus.Ok;
        }

        /// <summary>
        /// Releases every frame the link owns, clears the delivery manager and the sorter, and
        /// permanently stops accepting frames.
        /// </summary>
        public void Clear()
        {
            lock (_sendLock)
            {
                if (_cleared)
                {
                    return;
                }

                _cleared = true;

                while (_sendQueue.Count > 0)
                {
                    _sendQueue.Dequeue().Release();
                }
            }

            _sorting.Clear();
            _dm.Clear();
            _chunkCounts.Clear();
        }

        private void DrainSendQueue()
        {
            while (true)
            {
                UnionDataList frame;

                lock (_sendLock)
                {
                    if (_cleared || _failed || _sendQueue.Count == 0)
                    {
                        return;
                    }

                    frame = _sendQueue.Peek();
                }

                int estimatedChunks = EstimateChunks(frame.GetDataSize());

                if (_chunkCounts.Total + estimatedChunks > RRConverterProtocol.MaxOutstandingChunks)
                {
                    // Leave the frame queued and retry on the next pump.
                    return;
                }

                if (_chunkCounts.SpanTo(_nextDeliveryId) >= _maxOutstandingIdSpan)
                {
                    // The oldest outstanding delivery is too far behind the next id. Scheduling
                    // another frame would exhaust the peer's ordering window and could reuse a live
                    // id, so the frame stays queued until the oldest delivery is released.
                    return;
                }

                lock (_sendLock)
                {
                    if (_cleared || _sendQueue.Count == 0 || !ReferenceEquals(_sendQueue.Peek(), frame))
                    {
                        return;
                    }

                    _sendQueue.Dequeue();
                }

                SendResult result = _dm.ScheduleDelivery(frame, out DeliveryId deliveryId);

                if (result != SendResult.Ok)
                {
                    // The delivery manager releases the frame on every return. The message cannot
                    // be recovered, so the link is permanently failed.
                    _failed = true;
                    _logger.e("Delivery-manager schedule failed: {0}", result);
                    return;
                }

                _nextDeliveryId = deliveryId.Next;

                if (!_chunkCounts.Add(deliveryId, estimatedChunks))
                {
                    // A stalled delivery has outlived the 16-bit id space, so this frame reuses its
                    // id. The delivery manager drops it as a duplicate id and reports nothing for
                    // it, so it must not be counted; the stale entry keeps its own release.
                    _deliveryFailureCount += 1;
                    _logger.e("Delivery id {0} is still outstanding; the frame is dropped", deliveryId);
                }
            }
        }

        private int EstimateChunks(int frameSize)
        {
            if (frameSize <= _singleChunkMaxByteSize)
            {
                return 1;
            }

            int chunks = (frameSize + _multiChunkMaxByteSize - 1) / _multiChunkMaxByteSize;

            if (chunks < 1)
            {
                chunks = 1;
            }

            if (chunks > 255)
            {
                chunks = 255;
            }

            return chunks;
        }

        private void OnReceived(DeliveryId deliveryId, UnionDataList frame)
        {
            _onUserFrame(frame);
        }

        private void OnDelivered(DeliveryId deliveryId)
        {
            _chunkCounts.Release(deliveryId);
        }

        private void OnFailedToDeliver(DeliveryId deliveryId)
        {
            _chunkCounts.Release(deliveryId);
            _deliveryFailureCount += 1;
            _logger.e("Delivery failed: {0}", deliveryId);
        }

        private void OnFailedToSort()
        {
            if (_failed)
            {
                return;
            }

            _failed = true;
            _logger.e("Delivery sorter failed");
        }

        /// <summary>
        /// Tracks how many delivery-manager chunks every outstanding delivery occupies.
        /// </summary>
        /// <remarks>
        /// A delivery enters the table when its frame is scheduled and leaves it as soon as its
        /// chunks are released, so a released delivery is never retained as a zero entry and the
        /// table is pre-sized to the chunk cap, which makes adding and removing an entry
        /// allocation-free. The table also tracks the oldest live id: the link stops scheduling when
        /// the next id is too far behind it, which keeps the peer's ordering window and the live-id
        /// space intact.
        /// </remarks>
        private sealed class ChunkCounts
        {
            private readonly Dictionary<ushort, ushort> _counts =
                new Dictionary<ushort, ushort>(RRConverterProtocol.MaxOutstandingChunks);

            private DeliveryId _oldest;
            private int _total;

            /// <summary>
            /// Gets the total number of chunks the table currently holds.
            /// </summary>
            public int Total => _total;

            /// <summary>
            /// Gets the distance from the oldest live id to <paramref name="nextDeliveryId"/>; zero
            /// when the table is empty.
            /// </summary>
            /// <param name="nextDeliveryId">The id the next scheduled frame would receive.</param>
            public int SpanTo(DeliveryId nextDeliveryId)
            {
                return _counts.Count == 0 ? 0 : nextDeliveryId - _oldest;
            }

            /// <summary>
            /// Records the chunk count of a newly scheduled delivery.
            /// </summary>
            /// <param name="deliveryId">The delivery-manager id of the scheduled frame.</param>
            /// <param name="chunks">The estimated chunk count, clamped to the 255-chunk maximum.</param>
            /// <returns><see langword="true"/> when the delivery was recorded; <see langword="false"/>
            /// when the id is already present. The span guard makes that unreachable through the
            /// link; the result exists so a future scheduling path cannot corrupt the ledger.</returns>
            public bool Add(DeliveryId deliveryId, int chunks)
            {
                if (_counts.Count == 0)
                {
                    _oldest = deliveryId;
                }

                if (!_counts.TryAdd(deliveryId.Id, (ushort)chunks))
                {
                    return false;
                }

                _total += chunks;
                return true;
            }

            /// <summary>
            /// Removes a delivery; a released delivery is not retained as a zero entry.
            /// </summary>
            /// <param name="deliveryId">The delivery-manager id to remove.</param>
            public void Release(DeliveryId deliveryId)
            {
                if (!_counts.Remove(deliveryId.Id, out ushort chunks))
                {
                    return;
                }

                _total -= chunks;

                if (_counts.Count == 0)
                {
                    return;
                }

                if (deliveryId == _oldest)
                {
                    AdvanceOldest();
                }
            }

            /// <summary>
            /// Removes every delivery without releasing any buffer.
            /// </summary>
            public void Clear()
            {
                _counts.Clear();
                _oldest = DeliveryId.Zero;
                _total = 0;
            }

            /// <summary>
            /// Moves the oldest marker to the next live id. The delivery manager allocates ids in
            /// sequence, so every id between two live ids was scheduled and either released or is
            /// still present; each step is therefore amortised across the releases that caused it.
            /// </summary>
            private void AdvanceOldest()
            {
                DeliveryId candidate = _oldest;

                do
                {
                    candidate = candidate.Next;
                }
                while (!_counts.ContainsKey(candidate.Id));

                _oldest = candidate;
            }
        }

        private sealed class DmOutputConsumer : IConsumer<UnionDataList>
        {
            private readonly RRConverterLink _owner;

            public DmOutputConsumer(RRConverterLink owner)
            {
                _owner = owner;
            }

            public bool Put(UnionDataList value)
            {
                UnionDataList clone = value.Clone(_owner._memory.CollectablePool);
                value.Release();

                IConsumer<UnionDataList>? dst = _owner._dmPackets;

                if (dst is null)
                {
                    clone.Release();
                    return false;
                }

                // The destination consumes the clone on every return. A rejected clone is the
                // caller's failure: the delivery manager retransmits on a later pump.
                return dst.Put(clone);
            }
        }
    }
}
