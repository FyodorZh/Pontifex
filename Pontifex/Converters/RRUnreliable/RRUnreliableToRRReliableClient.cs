using System;
using System.Collections.Generic;
using System.Threading;
using Actuarius.Collections;
using Actuarius.Memory;
using Operarius;
using Pontifex.RR;
using Pontifex.RR.Reliable;
using Pontifex.RR.Unreliable;
using Pontifex.StopReasons;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.Converters
{
    /// <summary>
    /// Converts an RR unreliable client into an RR reliable client by carrying the reliable frames
    /// inside delivery-managed messages over one long poll and a bounded data pipeline.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One pump thread owns the delivery link and every held inner response handle. Application and
    /// carrier callbacks only enqueue into the lock-protected send, inbound, and delivery-manager
    /// output queues and signal the pump.
    /// </para>
    /// <para>
    /// The client performs a direct physical handshake before any queued request is released to the
    /// link. After acceptance it keeps exactly one empty poll outstanding so the server can send
    /// downlink data.
    /// </para>
    /// </remarks>
    internal sealed class RRUnreliableToRRReliableClient : RRReliableClientTransport
    {
        private struct PreHandshakeFrame
        {
            public PreHandshakeFrame(UnionDataList frame, DateTime receivedAt)
            {
                Frame = frame;
                ReceivedAt = receivedAt;
            }

            public UnionDataList Frame { get; }

            public DateTime ReceivedAt { get; }
        }

        private readonly IRRUnreliableClientTransport _inner;
        private readonly IDateTimeProvider _timeProvider;
        private readonly Action<Action> _deferTerminal;
        private readonly RRConverterLink _link;
        private readonly bool _startPumpThread;
        private readonly double _handshakeTimeoutMilliseconds;
        private readonly int _cancelWaitIterations;

        private readonly object _preHandshakeLock = new object();
        private readonly Queue<PreHandshakeFrame> _preHandshakeQueue =
            new Queue<PreHandshakeFrame>(RRConverterProtocol.SendQueueCapacity);

        private readonly object _inboundLock = new object();
        private Queue<UnionDataList> _inboundQueue = new Queue<UnionDataList>(
            RRConverterProtocol.InboundQueueCapacity);
        private Queue<UnionDataList> _inboundDrainQueue = new Queue<UnionDataList>(
            RRConverterProtocol.InboundQueueCapacity);

        private readonly object _dmOutputLock = new object();
        private readonly Queue<UnionDataList> _dmOutputQueue =
            new Queue<UnionDataList>(RRConverterProtocol.DmOutputQueueCapacity);
        private readonly DmOutputConsumer _dmOutputConsumer;

        private readonly LinkRequestHandler _handshakeHandler;
        private readonly LinkRequestHandler _pollHandler;
        private readonly LinkRequestHandler[] _dataHandlers;

        private readonly AutoResetEvent _workEvent = new AutoResetEvent(false);
        private readonly ManualResetEventSlim _pumpExited = new ManualResetEventSlim(false);

        private Thread? _pumpThread;
        private volatile bool _stopping;
        private int _disposed;
        private int _terminalReasonRecorded;

        private bool _handshakeAccepted;
        private DateTime _handshakeStartedAt;
        private DateTime _handshakeNextAttemptAt;
        private DateTime _handshakeSentAt;
        private bool _handshakeCancelPending;
        private int _handshakeCancelIterations;

        private bool _pollOutstanding;
        private DateTime _pollSentAt;
        private bool _pollCancelPending;
        private int _pollCancelIterations;

        private int _inFlightSegmentCount;

        private StopReason? _terminalReason;
        private StopReason? _deferredTerminalReason;

        /// <summary>
        /// Initializes the client converter.
        /// </summary>
        public RRUnreliableToRRReliableClient(
            IRRUnreliableClientTransport inner,
            IMemoryRental? memoryOverride,
            ILogger? loggerOverride,
            ITimerFactory? timerFactory,
            IDateTimeProvider? timeProvider,
            bool startPumpThread = true,
            int handlerPoolCapacity = RRConverterProtocol.HandlerPoolCapacity,
            Action<Action>? deferTerminal = null)
            : base(inner.Name, inner.ServerEndPoint, inner.RequestTtl, loggerOverride ?? inner.Log,
                memoryOverride ?? inner.Memory, timerFactory)
        {
            if (inner is null)
            {
                throw new ArgumentNullException(nameof(inner));
            }

            if (handlerPoolCapacity < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(handlerPoolCapacity));
            }

            _inner = inner;
            _timeProvider = timeProvider ?? UtcNowDateTimeProvider.Instance;
            _deferTerminal = deferTerminal ?? (work => ThreadPool.QueueUserWorkItem(_ => work()));
            _startPumpThread = startPumpThread;
            _handshakeTimeoutMilliseconds = Math.Max(1,
                Math.Min(RRConverterProtocol.HandshakeTimeoutMilliseconds,
                    (int)inner.RequestTtl.TotalMilliseconds));
            _cancelWaitIterations = Math.Max(1,
                (int)Math.Ceiling(inner.RequestTtl.TotalMilliseconds /
                                  RRConverterProtocol.PumpPeriodMilliseconds));

            _link = new RRConverterLink(Memory, Log,
                RRConverterProtocol.DmMessageMaxByteSize(inner.MessageMaxByteSize), OnUserFrame);
            _dmOutputConsumer = new DmOutputConsumer(this);

            _handshakeHandler = new LinkRequestHandler(this);
            _pollHandler = new LinkRequestHandler(this);
            _dataHandlers = new LinkRequestHandler[handlerPoolCapacity];

            for (int i = 0; i < _dataHandlers.Length; i++)
            {
                _dataHandlers[i] = new LinkRequestHandler(this);
            }
        }

        /// <inheritdoc/>
        public override int MessageMaxByteSize =>
            RRConverterProtocol.OuterMessageMaxByteSize(_inner.MessageMaxByteSize);

        /// <summary>
        /// Gets the thread that runs the converter pump, or zero before it starts.
        /// </summary>
        internal int PumpThreadIdForTests { get; private set; }

        /// <summary>
        /// Gets the number of data segments currently held by a bound handler.
        /// </summary>
        internal int InFlightSegmentCountForTests => _inFlightSegmentCount;

        /// <summary>
        /// Gets the number of poll segments currently outstanding.
        /// </summary>
        internal int OutstandingPollCountForTests => _pollOutstanding ? 1 : 0;

        /// <summary>
        /// Gets whether the handshake was accepted.
        /// </summary>
        internal bool HandshakeAcceptedForTests => _handshakeAccepted;

        /// <summary>
        /// Runs one pump iteration synchronously and records the calling thread as the pump thread.
        /// </summary>
        internal void PumpForTests()
        {
            PumpThreadIdForTests = Environment.CurrentManagedThreadId;

            if (_stopping)
            {
                DisposeLinkAndQueues();
                return;
            }

            StopReason? terminal = RunIteration();

            if (_stopping)
            {
                DisposeLinkAndQueues();
                return;
            }

            if (terminal is null)
            {
                return;
            }

            DisposeLinkAndQueues();
            _deferredTerminalReason = terminal;
            _deferTerminal(RunDeferredTerminalForTests);
        }

        private void RunDeferredTerminalForTests()
        {
            StopReason? terminal = _deferredTerminalReason;
            _deferredTerminalReason = null;

            if (terminal != null && IsStarted && !_stopping)
            {
                Fail(terminal, "converter failure");
            }
        }

        /// <inheritdoc/>
        protected override bool StartCarrier()
        {
            if (!_inner.Start(reason => _deferTerminal(() =>
                {
                    if (IsStarted && !_stopping)
                    {
                        Fail(reason, "inner transport stopped");
                    }
                })))
            {
                return false;
            }

            DateTime now = _timeProvider.Now;
            _handshakeStartedAt = now;
            _handshakeNextAttemptAt = now;

            if (_startPumpThread)
            {
                _pumpThread = new Thread(PumpLoop)
                {
                    IsBackground = true,
                    Name = Name + "-converter-pump"
                };
                _pumpThread.Start();
            }

            _workEvent.Set();
            return true;
        }

        /// <inheritdoc/>
        protected override void StopCarrier(StopReason reason)
        {
            _stopping = true;
            _workEvent.Set();

            try
            {
                _inner.Stop(reason);
            }
            catch (Exception ex)
            {
                Log.wtf(ex);
            }

            if (_startPumpThread)
            {
                if (_pumpThread != null && _pumpThread != Thread.CurrentThread)
                {
                    if (!_pumpExited.Wait(TimeSpan.FromSeconds(3)))
                    {
                        Log.e("The converter pump did not exit within the stop bound; the link and queues are abandoned");
                    }
                }

                return;
            }

            DisposeLinkAndQueues();
        }

        /// <inheritdoc/>
        protected override SendResult SendFrame(UnionDataList frame)
        {
            if (!IsRunningUnsafe)
            {
                frame?.Release();
                return _stopping || !IsValid ? SendResult.Error : SendResult.NotConnected;
            }

            if (frame is null)
            {
                return SendResult.InvalidMessage;
            }

            if (_handshakeAccepted)
            {
                SendResult result = _link.Enqueue(frame);

                if (result != SendResult.Ok)
                {
                    frame.Release();
                }

                return result;
            }

            lock (_preHandshakeLock)
            {
                if (_stopping || Volatile.Read(ref _disposed) != 0)
                {
                    frame.Release();
                    return SendResult.Error;
                }

                if (_preHandshakeQueue.Count >= RRConverterProtocol.SendQueueCapacity)
                {
                    frame.Release();
                    return SendResult.BufferOverflow;
                }

                _preHandshakeQueue.Enqueue(new PreHandshakeFrame(frame, _timeProvider.Now));
            }

            _workEvent.Set();
            return SendResult.Ok;
        }

        private void PumpLoop()
        {
            PumpThreadIdForTests = Environment.CurrentManagedThreadId;
            StopReason? terminal = null;

            try
            {
                while (!_stopping)
                {
                    terminal = RunIteration();

                    if (terminal != null || _stopping)
                    {
                        break;
                    }

                    _workEvent.WaitOne(RRConverterProtocol.PumpPeriodMilliseconds);
                }
            }
            catch (Exception ex)
            {
                Log.wtf(ex);
            }
            finally
            {
                DisposeLinkAndQueues();
                _pumpExited.Set();
            }

            if (terminal != null && !_stopping)
            {
                _deferTerminal(() =>
                {
                    if (IsStarted && !_stopping)
                    {
                        Fail(terminal, "converter failure");
                    }
                });
            }
        }

        private StopReason? RunIteration()
        {
            DateTime now = _timeProvider.Now;

            DrainInbound();

            if (_terminalReason != null)
            {
                return _terminalReason;
            }

            UpdateHandshake(now);

            if (_terminalReason != null)
            {
                return _terminalReason;
            }

            ReclaimDataHandlers(now);
            DrainPreHandshake(now);

            if (_terminalReason != null)
            {
                return _terminalReason;
            }

            if (_link.Pump(now, _dmOutputConsumer) == RRConverterLinkStatus.Failed)
            {
                RecordTerminal(new TextFail(Name, "converter link failed"));
                return _terminalReason;
            }

            SendDataSegments(now);
            ServicePoll(now);

            return _terminalReason;
        }

        private void DrainInbound()
        {
            lock (_inboundLock)
            {
                Queue<UnionDataList> swap = _inboundDrainQueue;
                _inboundDrainQueue = _inboundQueue;
                _inboundQueue = swap;
            }

            while (_inboundDrainQueue.Count > 0)
            {
                UnionDataList payload = _inboundDrainQueue.Dequeue();

                if (_terminalReason != null || _stopping)
                {
                    payload.Release();
                    continue;
                }

                if (RRConverterProtocol.IsDmPacket(payload))
                {
                    _link.ProcessIncoming(payload);
                    continue;
                }

                HandleControl(payload);
                payload.Release();
            }
        }

        private void HandleControl(UnionDataList frame)
        {
            if (!RRConverterProtocol.TryParseControl(frame, out RRConverterControlKind kind,
                    out short version, out string name))
            {
                Log.w("Dropped a malformed converter control frame");
                return;
            }

            switch (kind)
            {
                case RRConverterControlKind.HandshakeAccepted:
                    HandleHandshakeAccepted(frame, version, name);
                    break;

                case RRConverterControlKind.HandshakeReject:
                    HandleHandshakeReject(frame, version, name);
                    break;

                case RRConverterControlKind.Poll:
                    // An inbound poll is a keepalive. Its owning segment completes through the
                    // handler being unbound; there is nothing else to do.
                    break;
            }
        }

        private void HandleHandshakeAccepted(UnionDataList frame, short version, string name)
        {
            if (_handshakeAccepted)
            {
                // A duplicate accepted reply after acceptance is a no-op.
                return;
            }

            if (!RRConverterProtocol.TryParseHandshakeAccepted(frame, out int outerMax))
            {
                Log.w("Dropped a malformed converter handshake accepted reply");
                return;
            }

            if (version != RRConverterProtocol.Version || !string.Equals(name,
                    RRConverterProtocol.Name, StringComparison.Ordinal))
            {
                RecordTerminal(new ProtocolMismatch(Name, "unexpected handshake response"));
                return;
            }

            if (outerMax != MessageMaxByteSize)
            {
                RecordTerminal(new HandshakeRejected(Name, "capacity mismatch"));
                return;
            }

            _handshakeAccepted = true;
            _handshakeCancelPending = false;
            _workEvent.Set();
        }

        private void HandleHandshakeReject(UnionDataList frame, short version, string name)
        {
            if (_handshakeAccepted)
            {
                // A late reject after acceptance is ignored.
                return;
            }

            if (!RRConverterProtocol.TryParseHandshakeReject(frame, out string? text))
            {
                Log.w("Dropped a malformed converter handshake reject");
                return;
            }

            if (version != RRConverterProtocol.Version || !string.Equals(name,
                    RRConverterProtocol.Name, StringComparison.Ordinal))
            {
                RecordTerminal(new ProtocolMismatch(Name, text ?? string.Empty));
                return;
            }

            RecordTerminal(new HandshakeRejected(Name, text ?? string.Empty));
        }

        private void UpdateHandshake(DateTime now)
        {
            if (_handshakeAccepted)
            {
                return;
            }

            if ((now - _handshakeStartedAt).TotalMilliseconds >= _handshakeTimeoutMilliseconds)
            {
                RecordTerminal(new TimeOut(Name));
                return;
            }

            if (_handshakeHandler.IsBound)
            {
                if (!_handshakeCancelPending &&
                    (now - _handshakeSentAt).TotalMilliseconds >=
                    RRConverterProtocol.HandshakeRetryMilliseconds)
                {
                    _handshakeCancelPending = true;
                    _handshakeCancelIterations = 0;
                    _handshakeHandler.Cancel();
                }

                if (_handshakeCancelPending)
                {
                    if (_handshakeHandler.IsBound)
                    {
                        _handshakeCancelIterations++;

                        if (_handshakeCancelIterations > _cancelWaitIterations)
                        {
                            RecordTerminal(new TimeOut(Name));
                        }

                        return;
                    }

                    _handshakeCancelPending = false;
                    _handshakeNextAttemptAt = now;
                }
                else
                {
                    return;
                }
            }

            if (now < _handshakeNextAttemptAt)
            {
                return;
            }

            UnionDataList request = RRConverterProtocol.BuildHandshakeRequest(
                Memory.CollectablePool, MessageMaxByteSize,
                (int)RequestTtl.TotalMilliseconds);

            SendResult result;

            try
            {
                result = _inner.Request(request, _handshakeHandler);
            }
            catch (Exception ex)
            {
                Log.wtf(ex);
                request.Release();
                RecordTerminal(new TextFail(Name, "handshake send failed"));
                return;
            }

            if (result == SendResult.InvalidMessage)
            {
                request.Release();
            }

            if (result != SendResult.Ok)
            {
                // Retry on the next pump iteration.
                _handshakeNextAttemptAt = now;
                return;
            }

            _handshakeSentAt = now;
            _handshakeNextAttemptAt = now.AddMilliseconds(
                RRConverterProtocol.HandshakeRetryMilliseconds);
        }

        private void ReclaimDataHandlers(DateTime now)
        {
            double requestTtl = RequestTtl.TotalMilliseconds;

            for (int i = 0; i < _dataHandlers.Length; i++)
            {
                LinkRequestHandler handler = _dataHandlers[i];

                if (!handler.InUse)
                {
                    continue;
                }

                if (!handler.IsBound)
                {
                    handler.Reset();
                    _inFlightSegmentCount--;
                    continue;
                }

                if (!handler.CancelRequested &&
                    (now - handler.SentAt).TotalMilliseconds >= requestTtl)
                {
                    handler.CancelRequested = true;
                    handler.CancelIterations = 0;
                    handler.Cancel();
                }

                if (handler.CancelRequested)
                {
                    handler.CancelIterations++;

                    if (!handler.IsBound)
                    {
                        handler.Reset();
                        _inFlightSegmentCount--;
                    }
                }
            }

            if (_inFlightSegmentCount < 0)
            {
                _inFlightSegmentCount = 0;
            }
        }

        private void DrainPreHandshake(DateTime now)
        {
            while (true)
            {
                UnionDataList frame;
                bool expired;

                lock (_preHandshakeLock)
                {
                    if (_preHandshakeQueue.Count == 0)
                    {
                        return;
                    }

                    PreHandshakeFrame head = _preHandshakeQueue.Peek();
                    expired = (now - head.ReceivedAt) >= RequestTtl;

                    if (!expired && !_handshakeAccepted)
                    {
                        return;
                    }

                    frame = head.Frame;
                }

                if (expired)
                {
                    lock (_preHandshakeLock)
                    {
                        if (_preHandshakeQueue.Count > 0 &&
                            ReferenceEquals(_preHandshakeQueue.Peek().Frame, frame))
                        {
                            _preHandshakeQueue.Dequeue();
                        }
                    }

                    // A pre-handshake request older than the inner request TTL is abandoned, never
                    // delivered late.
                    frame.Release();
                    continue;
                }

                SendResult result = _link.Enqueue(frame);

                if (result == SendResult.BufferOverflow)
                {
                    // Leave the head queued and retry on the next pump iteration.
                    return;
                }

                lock (_preHandshakeLock)
                {
                    if (_preHandshakeQueue.Count > 0 &&
                        ReferenceEquals(_preHandshakeQueue.Peek().Frame, frame))
                    {
                        _preHandshakeQueue.Dequeue();
                    }
                }

                if (result != SendResult.Ok)
                {
                    frame.Release();
                }
            }
        }

        private void SendDataSegments(DateTime now)
        {
            while (_inFlightSegmentCount < RRConverterProtocol.MaxInFlightDataSegments)
            {
                LinkRequestHandler? handler = TakeFreeDataHandler();

                if (handler is null)
                {
                    return;
                }

                UnionDataList? packet = TakeDmOutput();

                if (packet is null)
                {
                    return;
                }

                handler.BeginSend(now);
                _inFlightSegmentCount++;

                SendResult result;

                try
                {
                    result = _inner.Request(packet, handler);
                }
                catch (Exception ex)
                {
                    Log.wtf(ex);
                    packet.Release();
                    result = SendResult.Error;
                }

                if (result == SendResult.InvalidMessage)
                {
                    packet.Release();
                }

                if (result != SendResult.Ok || !handler.IsBound)
                {
                    handler.Reset();
                    _inFlightSegmentCount--;
                }
            }
        }

        private LinkRequestHandler? TakeFreeDataHandler()
        {
            for (int i = 0; i < _dataHandlers.Length; i++)
            {
                LinkRequestHandler handler = _dataHandlers[i];

                if (!handler.InUse && !handler.IsBound)
                {
                    return handler;
                }
            }

            return null;
        }

        private UnionDataList? TakeDmOutput()
        {
            lock (_dmOutputLock)
            {
                if (_dmOutputQueue.Count == 0)
                {
                    return null;
                }

                return _dmOutputQueue.Dequeue();
            }
        }

        private void ServicePoll(DateTime now)
        {
            if (!_handshakeAccepted)
            {
                return;
            }

            if (_pollHandler.IsBound)
            {
                if (!_pollOutstanding)
                {
                    return;
                }

                if (!_pollCancelPending &&
                    (now - _pollSentAt).TotalMilliseconds >= RequestTtl.TotalMilliseconds)
                {
                    _pollCancelPending = true;
                    _pollCancelIterations = 0;
                    _pollHandler.Cancel();
                }

                if (_pollCancelPending)
                {
                    if (_pollHandler.IsBound)
                    {
                        _pollCancelIterations++;

                        if (_pollCancelIterations > _cancelWaitIterations)
                        {
                            _pollOutstanding = false;
                            _pollCancelPending = false;
                        }

                        return;
                    }

                    _pollOutstanding = false;
                    _pollCancelPending = false;
                }
                else
                {
                    return;
                }
            }
            else if (_pollOutstanding)
            {
                _pollOutstanding = false;
                _pollCancelPending = false;
            }

            if (_pollOutstanding || _pollHandler.IsBound)
            {
                return;
            }

            UnionDataList poll = RRConverterProtocol.BuildPoll(Memory.CollectablePool);
            SendResult result;

            try
            {
                result = _inner.Request(poll, _pollHandler);
            }
            catch (Exception ex)
            {
                Log.wtf(ex);
                poll.Release();
                result = SendResult.Error;
            }

            if (result == SendResult.InvalidMessage)
            {
                poll.Release();
            }

            if (result == SendResult.Ok)
            {
                _pollOutstanding = true;
                _pollSentAt = now;
                _pollCancelPending = false;
            }
        }

        private void OnUserFrame(UnionDataList frame)
        {
            OnFrameReceived(_inner.ServerEndPoint, frame);
        }

        private void OnSegmentResponse(UnionDataList frame)
        {
            bool overflow = false;

            lock (_inboundLock)
            {
                if (_stopping || Volatile.Read(ref _disposed) != 0)
                {
                    frame.Release();
                    return;
                }

                if (_inboundQueue.Count >= RRConverterProtocol.InboundQueueCapacity)
                {
                    frame.Release();
                    overflow = true;
                }
                else
                {
                    _inboundQueue.Enqueue(frame);
                }
            }

            if (overflow)
            {
                Log.e("The converter inbound queue is full; the response was released");
            }
        }

        private void RecordTerminal(StopReason reason)
        {
            if (Interlocked.CompareExchange(ref _terminalReasonRecorded, 1, 0) != 0)
            {
                return;
            }

            _terminalReason = reason;
        }

        private void DisposeLinkAndQueues()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (_preHandshakeLock)
            {
                while (_preHandshakeQueue.Count > 0)
                {
                    _preHandshakeQueue.Dequeue().Frame.Release();
                }
            }

            lock (_inboundLock)
            {
                while (_inboundQueue.Count > 0)
                {
                    _inboundQueue.Dequeue().Release();
                }

                while (_inboundDrainQueue.Count > 0)
                {
                    _inboundDrainQueue.Dequeue().Release();
                }
            }

            lock (_dmOutputLock)
            {
                while (_dmOutputQueue.Count > 0)
                {
                    _dmOutputQueue.Dequeue().Release();
                }
            }

            ClearHandlers();
            _link.Clear();
            _inFlightSegmentCount = 0;
            _pollOutstanding = false;
            _pollCancelPending = false;
            _handshakeCancelPending = false;
            _pumpExited.Set();
        }

        private void ClearHandlers()
        {
            ClearDedicatedHandler(_handshakeHandler);
            ClearDedicatedHandler(_pollHandler);

            for (int i = 0; i < _dataHandlers.Length; i++)
            {
                ClearDedicatedHandler(_dataHandlers[i]);
                _dataHandlers[i].Reset();
            }
        }

        private static void ClearDedicatedHandler(LinkRequestHandler handler)
        {
            if (handler.IsBound)
            {
                handler.Cancel();
            }
        }

        private sealed class LinkRequestHandler : RRRequestHandler, IRRUnreliableRequestHandler
        {
            private readonly RRUnreliableToRRReliableClient _owner;

            public LinkRequestHandler(RRUnreliableToRRReliableClient owner)
            {
                _owner = owner;
            }

            public bool InUse { get; private set; }

            public DateTime SentAt { get; private set; }

            public bool CancelRequested { get; set; }

            public int CancelIterations { get; set; }

            public void BeginSend(DateTime now)
            {
                InUse = true;
                SentAt = now;
                CancelRequested = false;
                CancelIterations = 0;
            }

            public void Reset()
            {
                InUse = false;
                CancelRequested = false;
                CancelIterations = 0;
            }

            public void Response(UnionDataList response, int messageId, int messageCount)
            {
                _owner.OnSegmentResponse(response);
            }
        }

        private sealed class DmOutputConsumer : IConsumer<UnionDataList>
        {
            private readonly RRUnreliableToRRReliableClient _owner;

            public DmOutputConsumer(RRUnreliableToRRReliableClient owner)
            {
                _owner = owner;
            }

            public bool Put(UnionDataList value)
            {
                lock (_owner._dmOutputLock)
                {
                    if (_owner._stopping || Volatile.Read(ref _owner._disposed) != 0)
                    {
                        value.Release();
                        return false;
                    }

                    if (_owner._dmOutputQueue.Count >= RRConverterProtocol.DmOutputQueueCapacity)
                    {
                        value.Release();
                        _owner.Log.e("The converter delivery-manager output queue is full");
                        return false;
                    }

                    _owner._dmOutputQueue.Enqueue(value);
                    return true;
                }
            }
        }
    }
}
