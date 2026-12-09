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
    /// The sorter runs in anchored mode: the expected delivery id starts at the delivery manager's
    /// first id (one) and is never overwritten by the first received id, so a lost first frame is
    /// held until it is retransmitted instead of being skipped.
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

        private readonly ushort[] _chunkCounts = new ushort[ushort.MaxValue + 1];
        private readonly int _singleChunkMaxByteSize;
        private readonly int _multiChunkMaxByteSize;
        private readonly DmOutputConsumer _dmOutputConsumer;

        private IConsumer<UnionDataList>? _dmPackets;
        private int _outstandingChunks;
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
        public RRConverterLink(IMemoryRental memory, ILogger logger, int dmMessageMaxByteSize,
            Action<UnionDataList> onUserFrame)
        {
            if (memory is null)
            {
                throw new ArgumentNullException(nameof(memory));
            }

            if (logger is null)
            {
                throw new ArgumentNullException(nameof(logger));
            }

            if (onUserFrame is null)
            {
                throw new ArgumentNullException(nameof(onUserFrame));
            }

            _memory = memory;
            _logger = logger;
            _onUserFrame = onUserFrame;
            _singleChunkMaxByteSize = dmMessageMaxByteSize - 10;
            _multiChunkMaxByteSize = dmMessageMaxByteSize - 14;
            _dmOutputConsumer = new DmOutputConsumer(this);

            _dm = new DeliveryManager(dmMessageMaxByteSize, memory.ByteArraysPool,
                memory.CollectablePool);
            _sorting = new DeliverySortingManager(_dm, anchorToStartId: true);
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
        internal int OutstandingChunksForTests => _outstandingChunks;

        /// <summary>
        /// Gets the number of deliveries that exhausted the retry budget.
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
            if (frame is null)
            {
                return SendResult.InvalidMessage;
            }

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
            if (dmPacket is null)
            {
                return;
            }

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

            if (dmPackets is null)
            {
                _failed = true;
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
            Array.Clear(_chunkCounts, 0, _chunkCounts.Length);
            _outstandingChunks = 0;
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

                if (_outstandingChunks + estimatedChunks > RRConverterProtocol.MaxOutstandingChunks)
                {
                    // Leave the frame queued and retry on the next pump.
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

                _chunkCounts[deliveryId.Id] = (ushort)estimatedChunks;
                _outstandingChunks += estimatedChunks;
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
            ReleaseChunks(deliveryId);
        }

        private void OnFailedToDeliver(DeliveryId deliveryId)
        {
            ReleaseChunks(deliveryId);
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

        private void ReleaseChunks(DeliveryId deliveryId)
        {
            int chunks = _chunkCounts[deliveryId.Id];

            if (chunks == 0)
            {
                return;
            }

            _chunkCounts[deliveryId.Id] = 0;
            _outstandingChunks -= chunks;

            if (_outstandingChunks < 0)
            {
                _outstandingChunks = 0;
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
