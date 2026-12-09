using System;
using System.Collections.Generic;
using System.Threading;
using Actuarius.Collections;
using Actuarius.Memory;
using Operarius;
using Pontifex.RR.Reliable;
using Pontifex.RR.Unreliable;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.Converters
{
    /// <summary>
    /// Converts an RR unreliable server into an RR reliable server by carrying the reliable frames
    /// inside delivery-managed messages and answering every client segment with a downlink batch or
    /// a long-poll keepalive.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One pump thread owns every converter session, every <see cref="RRConverterLink"/>, and every
    /// held inner response handle. The inner carrier callback only classifies the segment and
    /// enqueues it; the pump validates handshakes, feeds the delivery managers, and answers the
    /// handles.
    /// </para>
    /// <para>
    /// A session exists only after a valid direct handshake. Uplink reliable frames are queued by
    /// the application thread and drained into the link on the pump. Downlink delivery-managed
    /// packets are queued by the link and sent on the response handle of the segment that asked for
    /// them: a data segment always answers its own handle, while a poll is held until downlink work
    /// appears or its hold deadline fires.
    /// </para>
    /// </remarks>
    internal sealed class RRUnreliableToRRReliableServer : RRReliableServerTransport
    {
        private enum InboxKind : byte
        {
            Data = 0,
            Poll = 1
        }

        private readonly struct InboxEntry
        {
            public InboxEntry(UnionDataList? request, IRRUnreliableResponse response, InboxKind kind)
            {
                Request = request;
                Response = response;
                Kind = kind;
            }

            public UnionDataList? Request { get; }

            public IRRUnreliableResponse Response { get; }

            public InboxKind Kind { get; }
        }

        private readonly struct PendingHandshake
        {
            public PendingHandshake(IEndPoint client, UnionDataList request,
                IRRUnreliableResponse response)
            {
                Client = client;
                Request = request;
                Response = response;
            }

            public IEndPoint Client { get; }

            public UnionDataList Request { get; }

            public IRRUnreliableResponse Response { get; }
        }

        private sealed class Session
        {
            public Session(RRUnreliableToRRReliableServer owner, IEndPoint source, int requestTtlMs)
            {
                Owner = owner;
                Source = source;
                RequestTtlMs = requestTtlMs;
                Link = new RRConverterLink(owner.Memory, owner.Log,
                    RRConverterProtocol.DmMessageMaxByteSize(owner._inner.MessageMaxByteSize),
                    OnUserFrame);
                DownlinkConsumer = new DmOutputConsumer(this);
            }

            public RRUnreliableToRRReliableServer Owner { get; }

            public IEndPoint Source { get; }

            public RRConverterLink Link { get; }

            public int RequestTtlMs { get; }

            public DmOutputConsumer DownlinkConsumer { get; }

            public object InboxLock { get; } = new object();

            public Queue<InboxEntry> Inbox { get; set; } =
                new Queue<InboxEntry>(RRConverterProtocol.InboundQueueCapacity);

            public Queue<InboxEntry> InboxDrain { get; set; } =
                new Queue<InboxEntry>(RRConverterProtocol.InboundQueueCapacity);

            public object UplinkLock { get; } = new object();

            public Queue<UnionDataList> Uplink { get; } =
                new Queue<UnionDataList>(RRConverterProtocol.OutboxCapacity);

            public object DownlinkLock { get; } = new object();

            public Queue<UnionDataList> Downlink { get; } =
                new Queue<UnionDataList>(RRConverterProtocol.DmOutputQueueCapacity);

            public Queue<UnionDataList> Remainder { get; } =
                new Queue<UnionDataList>(RRConverterProtocol.MaxBatchMessageCount);

            public Queue<IRRUnreliableResponse> PendingDataHandles { get; } =
                new Queue<IRRUnreliableResponse>(RRConverterProtocol.InboundQueueCapacity);

            public IRRUnreliableResponse? HeldPoll { get; set; }

            public DateTime HeldPollAt { get; set; }

            public long LastActivityTicks;

            public int DisposedFlag;

            public bool IsDisposed => Volatile.Read(ref DisposedFlag) != 0;

            public void OnUserFrame(UnionDataList frame)
            {
                Owner.OnSessionUserFrame(Source, frame);
            }
        }

        private sealed class DmOutputConsumer : IConsumer<UnionDataList>
        {
            private readonly Session _session;

            public DmOutputConsumer(Session session)
            {
                _session = session;
            }

            public bool Put(UnionDataList value)
            {
                lock (_session.DownlinkLock)
                {
                    if (_session.IsDisposed)
                    {
                        value.Release();
                        return false;
                    }

                    if (_session.Downlink.Count >= RRConverterProtocol.DmOutputQueueCapacity)
                    {
                        value.Release();
                        return false;
                    }

                    _session.Downlink.Enqueue(value);
                    return true;
                }
            }
        }

        private sealed class LinkHandler : IRRUnreliableServerHandler
        {
            private readonly RRUnreliableToRRReliableServer _owner;

            public LinkHandler(RRUnreliableToRRReliableServer owner)
            {
                _owner = owner;
            }

            public bool OnRequested(IEndPoint client, UnionDataList request,
                IRRUnreliableResponse response)
            {
                return _owner.OnRequested(client, request, response);
            }
        }

        private readonly IRRUnreliableServerTransport _inner;
        private readonly IDateTimeProvider _timeProvider;
        private readonly Action<Action> _deferTerminal;
        private readonly bool _startPumpThread;
        private readonly LinkHandler _linkHandler;

        private readonly object _registryLock = new object();
        private readonly Dictionary<IEndPoint, Session> _sessions =
            new Dictionary<IEndPoint, Session>();
        private readonly List<Session> _sessionScratch = new List<Session>();

        private readonly object _pendingHandshakeLock = new object();
        private readonly Queue<PendingHandshake> _pendingHandshakes =
            new Queue<PendingHandshake>(RRConverterProtocol.InboundQueueCapacity);

        private readonly AutoResetEvent _workEvent = new AutoResetEvent(false);
        private readonly ManualResetEventSlim _pumpExited = new ManualResetEventSlim(false);
        private readonly UnionDataList?[] _batch =
            new UnionDataList?[RRConverterProtocol.MaxBatchMessageCount];

        private Thread? _pumpThread;
        private volatile bool _stopping;
        private int _disposed;

        /// <summary>
        /// Initializes the server converter.
        /// </summary>
        public RRUnreliableToRRReliableServer(
            IRRUnreliableServerTransport inner,
            IMemoryRental? memoryOverride,
            ILogger? loggerOverride,
            ITimerFactory? timerFactory,
            IDateTimeProvider? timeProvider,
            bool startPumpThread = true,
            Action<Action>? deferTerminal = null)
            : base(inner.Name, inner.ResponseTtl, loggerOverride ?? inner.Log,
                memoryOverride ?? inner.Memory, timerFactory)
        {
            if (inner is null)
            {
                throw new ArgumentNullException(nameof(inner));
            }

            _inner = inner;
            _timeProvider = timeProvider ?? UtcNowDateTimeProvider.Instance;
            _deferTerminal = deferTerminal ?? (work => ThreadPool.QueueUserWorkItem(_ => work()));
            _startPumpThread = startPumpThread;
            _linkHandler = new LinkHandler(this);
        }

        /// <inheritdoc/>
        public override int MessageMaxByteSize =>
            RRConverterProtocol.OuterMessageMaxByteSize(_inner.MessageMaxByteSize);

        /// <summary>
        /// Gets the thread that runs the converter pump, or zero before it starts.
        /// </summary>
        internal int PumpThreadIdForTests { get; private set; }

        /// <summary>
        /// Gets the number of live converter sessions.
        /// </summary>
        internal int SessionCountForTests
        {
            get
            {
                lock (_registryLock)
                {
                    return _sessions.Count;
                }
            }
        }

        /// <summary>
        /// Runs one pump iteration synchronously and records the calling thread as the pump thread.
        /// </summary>
        internal void PumpForTests()
        {
            PumpThreadIdForTests = Environment.CurrentManagedThreadId;

            if (_stopping)
            {
                DisposeSessionsAndQueues();
                return;
            }

            RunIteration();

            if (_stopping)
            {
                DisposeSessionsAndQueues();
            }
        }

        /// <inheritdoc/>
        protected override bool StartCarrier()
        {
            if (!StartDispatch())
            {
                return false;
            }

            if (!_inner.Init(_linkHandler))
            {
                StopDispatch();
                return false;
            }

            if (!_inner.Start(reason => _deferTerminal(() =>
                {
                    if (IsStarted && !_stopping)
                    {
                        Fail(reason, "inner transport stopped");
                    }
                })))
            {
                StopDispatch();
                return false;
            }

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
                        Log.e("The converter pump did not exit within the stop bound; the sessions and queues are abandoned");
                    }
                }

                StopDispatch();
                return;
            }

            DisposeSessionsAndQueues();
            StopDispatch();
        }

        /// <inheritdoc/>
        protected override SendResult SendFrame(IEndPoint destination, UnionDataList frame)
        {
            if (frame is null)
            {
                return SendResult.InvalidMessage;
            }

            if (_stopping || Volatile.Read(ref _disposed) != 0)
            {
                frame.Release();
                return SendResult.Error;
            }

            lock (_registryLock)
            {
                if (!_sessions.TryGetValue(destination, out Session? session) || session.IsDisposed)
                {
                    frame.Release();
                    return SendResult.Error;
                }

                lock (session.UplinkLock)
                {
                    if (session.IsDisposed || _stopping)
                    {
                        frame.Release();
                        return SendResult.Error;
                    }

                    if (session.Uplink.Count >= RRConverterProtocol.OutboxCapacity)
                    {
                        frame.Release();
                        return SendResult.BufferOverflow;
                    }

                    session.Uplink.Enqueue(frame);
                    Volatile.Write(ref session.LastActivityTicks, _timeProvider.Now.Ticks);
                }
            }

            _workEvent.Set();
            return SendResult.Ok;
        }

        private void PumpLoop()
        {
            PumpThreadIdForTests = Environment.CurrentManagedThreadId;

            try
            {
                while (!_stopping)
                {
                    try
                    {
                        RunIteration();
                    }
                    catch (Exception ex)
                    {
                        Log.wtf(ex);
                    }

                    if (_stopping)
                    {
                        break;
                    }

                    _workEvent.WaitOne(RRConverterProtocol.HoldCheckPeriodMilliseconds);
                }
            }
            finally
            {
                DisposeSessionsAndQueues();
                StopDispatch();
            }
        }

        private void RunIteration()
        {
            DateTime now = _timeProvider.Now;

            ProcessPendingHandshakes();

            if (_stopping)
            {
                return;
            }

            _sessionScratch.Clear();

            lock (_registryLock)
            {
                foreach (Session session in _sessions.Values)
                {
                    _sessionScratch.Add(session);
                }
            }

            for (int i = 0; i < _sessionScratch.Count; i++)
            {
                Session session = _sessionScratch[i];

                if (!session.IsDisposed)
                {
                    ProcessSession(session, now);
                }
            }

            _sessionScratch.Clear();
        }

        private void ProcessSession(Session session, DateTime now)
        {
            DrainInbox(session, now);
            DrainUplink(session);

            if (session.Link.Pump(now, session.DownlinkConsumer) == RRConverterLinkStatus.Failed)
            {
                Log.e("The converter link of {0} failed; the session is closed", session.Source);
                RemoveAndDisposeSession(session);
                return;
            }

            while (session.PendingDataHandles.Count > 0)
            {
                IRRUnreliableResponse handle = session.PendingDataHandles.Dequeue();
                SendBatchOrKeepalive(session, handle);
            }

            if (session.HeldPoll != null)
            {
                if (HasDownlinkWork(session))
                {
                    IRRUnreliableResponse poll = session.HeldPoll;
                    session.HeldPoll = null;
                    SendBatchOrKeepalive(session, poll);
                }
                else if ((now - session.HeldPollAt).TotalMilliseconds >= HoldMilliseconds(session))
                {
                    IRRUnreliableResponse poll = session.HeldPoll;
                    session.HeldPoll = null;
                    SendKeepalive(poll);
                }
            }

            if (!session.IsDisposed &&
                (now - new DateTime(Volatile.Read(ref session.LastActivityTicks), DateTimeKind.Utc))
                .TotalMilliseconds >= RRConverterProtocol.SessionIdleTimeoutMilliseconds)
            {
                RemoveAndDisposeSession(session);
            }
        }

        private void DrainInbox(Session session, DateTime now)
        {
            lock (session.InboxLock)
            {
                Queue<InboxEntry> swap = session.InboxDrain;
                session.InboxDrain = session.Inbox;
                session.Inbox = swap;
            }

            while (session.InboxDrain.Count > 0)
            {
                InboxEntry entry = session.InboxDrain.Dequeue();
                Volatile.Write(ref session.LastActivityTicks, now.Ticks);

                if (entry.Kind == InboxKind.Data)
                {
                    session.Link.ProcessIncoming(entry.Request!);
                    session.PendingDataHandles.Enqueue(entry.Response);
                    continue;
                }

                if (session.HeldPoll != null)
                {
                    IRRUnreliableResponse previous = session.HeldPoll;
                    session.HeldPoll = null;
                    SendKeepalive(previous);
                }

                session.HeldPoll = entry.Response;
                session.HeldPollAt = now;
            }
        }

        private void DrainUplink(Session session)
        {
            lock (session.UplinkLock)
            {
                while (session.Uplink.Count > 0)
                {
                    UnionDataList frame = session.Uplink.Peek();
                    SendResult result = session.Link.Enqueue(frame);

                    if (result == SendResult.BufferOverflow)
                    {
                        // Leave the head queued and retry on the next pump iteration.
                        return;
                    }

                    session.Uplink.Dequeue();

                    if (result != SendResult.Ok)
                    {
                        frame.Release();
                    }
                }
            }
        }

        private bool HasDownlinkWork(Session session)
        {
            lock (session.DownlinkLock)
            {
                return session.Remainder.Count > 0 || session.Downlink.Count > 0;
            }
        }

        private void SendBatchOrKeepalive(Session session, IRRUnreliableResponse response)
        {
            int count;

            lock (session.DownlinkLock)
            {
                int available = session.Remainder.Count + session.Downlink.Count;

                if (available == 0)
                {
                    count = 0;
                }
                else
                {
                    // The remainder queue never exceeds MaxBatchMessageCount, so a batch always
                    // consumes it completely. A failed batch can therefore be requeued in order.
                    count = Math.Min(available, RRConverterProtocol.MaxBatchMessageCount);

                    for (int i = 0; i < count; i++)
                    {
                        _batch[i] = TakePacket(session);
                    }
                }
            }

            if (count == 0)
            {
                SendKeepalive(response);
                return;
            }

            try
            {
                response.SetMessageCount(count);
            }
            catch (InvalidOperationException)
            {
                // The handle closed or expired. Keep every packet queued for a later segment.
                lock (session.DownlinkLock)
                {
                    for (int i = 0; i < count; i++)
                    {
                        session.Remainder.Enqueue(_batch[i]!);
                        _batch[i] = null;
                    }
                }

                CloseHandle(response);
                return;
            }

            int sent = 0;

            for (; sent < count; sent++)
            {
                UnionDataList packet = _batch[sent]!;
                _batch[sent] = null;

                SendResult result;

                try
                {
                    result = response.Response(packet);
                }
                catch (Exception ex)
                {
                    Log.wtf(ex);
                    result = SendResult.Error;
                }

                if (result != SendResult.Ok)
                {
                    // The failed packet is already released by the inner transport. Requeue only the
                    // unsent remainder so the delivery manager retransmits the failed one in order.
                    lock (session.DownlinkLock)
                    {
                        for (int i = sent + 1; i < count; i++)
                        {
                            session.Remainder.Enqueue(_batch[i]!);
                            _batch[i] = null;
                        }
                    }

                    CloseHandle(response);
                    return;
                }
            }

            CloseHandle(response);
        }

        private UnionDataList TakePacket(Session session)
        {
            if (session.Remainder.Count > 0)
            {
                return session.Remainder.Dequeue();
            }

            return session.Downlink.Dequeue();
        }

        private void SendKeepalive(IRRUnreliableResponse response)
        {
            UnionDataList poll = RRConverterProtocol.BuildPoll(Memory.CollectablePool);

            try
            {
                response.SetMessageCount(1);
            }
            catch (InvalidOperationException)
            {
                poll.Release();
                CloseHandle(response);
                return;
            }

            try
            {
                response.Response(poll);
            }
            catch (Exception ex)
            {
                Log.wtf(ex);
            }

            CloseHandle(response);
        }

        private int HoldMilliseconds(Session session)
        {
            return RRConverterProtocol.HoldMilliseconds(session.RequestTtlMs,
                (int)ResponseTtl.TotalMilliseconds);
        }

        private static void CloseHandle(IRRUnreliableResponse handle)
        {
            if (handle is RRUnreliableResponse concrete)
            {
                concrete.Close();
            }
        }

        private bool OnRequested(IEndPoint client, UnionDataList request,
            IRRUnreliableResponse response)
        {
            if (_stopping || Volatile.Read(ref _disposed) != 0)
            {
                request.Release();
                return false;
            }

            if (RRConverterProtocol.IsDmPacket(request))
            {
                lock (_registryLock)
                {
                    if (!_sessions.TryGetValue(client, out Session? session) ||
                        session.IsDisposed)
                    {
                        request.Release();
                        return false;
                    }

                    lock (session.InboxLock)
                    {
                        if (session.IsDisposed ||
                            session.Inbox.Count >= RRConverterProtocol.InboundQueueCapacity)
                        {
                            request.Release();
                            return false;
                        }

                        session.Inbox.Enqueue(new InboxEntry(request, response, InboxKind.Data));
                    }
                }

                _workEvent.Set();
                return true;
            }

            if (!RRConverterProtocol.TryParseControl(request, out RRConverterControlKind kind,
                    out _, out _))
            {
                request.Release();
                return false;
            }

            switch (kind)
            {
                case RRConverterControlKind.HandshakeRequest:
                    lock (_pendingHandshakeLock)
                    {
                        if (_pendingHandshakes.Count >= RRConverterProtocol.InboundQueueCapacity)
                        {
                            request.Release();
                            return false;
                        }

                        _pendingHandshakes.Enqueue(new PendingHandshake(client, request, response));
                    }

                    _workEvent.Set();
                    return true;

                case RRConverterControlKind.Poll:
                    if (!RRConverterProtocol.TryParsePoll(request))
                    {
                        request.Release();
                        return false;
                    }

                    request.Release();

                    lock (_registryLock)
                    {
                        if (!_sessions.TryGetValue(client, out Session? session) ||
                            session.IsDisposed)
                        {
                            return false;
                        }

                        lock (session.InboxLock)
                        {
                            if (session.IsDisposed ||
                                session.Inbox.Count >= RRConverterProtocol.InboundQueueCapacity)
                            {
                                return false;
                            }

                            session.Inbox.Enqueue(new InboxEntry(null, response, InboxKind.Poll));
                        }
                    }

                    _workEvent.Set();
                    return true;

                default:
                    request.Release();
                    return false;
            }
        }

        private void ProcessPendingHandshakes()
        {
            while (true)
            {
                PendingHandshake item;

                lock (_pendingHandshakeLock)
                {
                    if (_pendingHandshakes.Count == 0)
                    {
                        return;
                    }

                    item = _pendingHandshakes.Dequeue();
                }

                HandleHandshake(item);

                if (_stopping)
                {
                    return;
                }
            }
        }

        private void HandleHandshake(PendingHandshake item)
        {
            UnionDataList request = item.Request;

            if (!RRConverterProtocol.TryParseControl(request, out RRConverterControlKind kind,
                    out short version, out string name) ||
                kind != RRConverterControlKind.HandshakeRequest)
            {
                Reject(item, "invalid request ttl");
                return;
            }

            if (version != RRConverterProtocol.Version)
            {
                Reject(item, "version mismatch");
                return;
            }

            if (!string.Equals(name, RRConverterProtocol.Name, StringComparison.Ordinal))
            {
                Reject(item, "name mismatch");
                return;
            }

            if (!RRConverterProtocol.TryParseHandshakeRequest(request, out int outerMax,
                    out int requestTtlMs))
            {
                Reject(item, "invalid request ttl");
                return;
            }

            if (outerMax != MessageMaxByteSize)
            {
                Reject(item, "capacity mismatch");
                return;
            }

            if (requestTtlMs <= 0)
            {
                Reject(item, "invalid request ttl");
                return;
            }

            request.Release();

            Session? existing;

            lock (_registryLock)
            {
                _sessions.TryGetValue(item.Client, out existing);
            }

            if (existing != null)
            {
                // A retry after a lost accepted reply: answer on the queued handle and keep the
                // existing session untouched.
                SendSingle(item.Response,
                    RRConverterProtocol.BuildHandshakeAccepted(Memory.CollectablePool,
                        MessageMaxByteSize));
                return;
            }

            Session session = new Session(this, item.Client, requestTtlMs);
            Volatile.Write(ref session.LastActivityTicks, _timeProvider.Now.Ticks);

            lock (_registryLock)
            {
                if (_sessions.TryGetValue(item.Client, out Session? concurrent))
                {
                    existing = concurrent;
                }
                else
                {
                    _sessions.Add(item.Client, session);
                }
            }

            if (existing != null)
            {
                session.Link.Clear();
                SendSingle(item.Response,
                    RRConverterProtocol.BuildHandshakeAccepted(Memory.CollectablePool,
                        MessageMaxByteSize));
                return;
            }

            SendSingle(item.Response,
                RRConverterProtocol.BuildHandshakeAccepted(Memory.CollectablePool,
                    MessageMaxByteSize));
        }

        private void Reject(PendingHandshake item, string text)
        {
            item.Request.Release();
            SendSingle(item.Response,
                RRConverterProtocol.BuildHandshakeReject(Memory.CollectablePool, text));
        }

        private void SendSingle(IRRUnreliableResponse response, UnionDataList frame)
        {
            try
            {
                response.SetMessageCount(1);
            }
            catch (InvalidOperationException)
            {
                frame.Release();
                CloseHandle(response);
                return;
            }

            try
            {
                response.Response(frame);
            }
            catch (Exception ex)
            {
                Log.wtf(ex);
            }

            CloseHandle(response);
        }

        private void OnSessionUserFrame(IEndPoint source, UnionDataList frame)
        {
            OnFrameReceived(source, frame);
        }

        private void RemoveAndDisposeSession(Session session)
        {
            lock (_registryLock)
            {
                if (_sessions.TryGetValue(session.Source, out Session? current) &&
                    ReferenceEquals(current, session))
                {
                    _sessions.Remove(session.Source);
                }
            }

            DisposeSession(session);

            try
            {
                OnSessionClosed(session.Source);
            }
            catch (Exception ex)
            {
                Log.wtf(ex);
            }
        }

        private void DisposeSession(Session session)
        {
            if (Interlocked.Exchange(ref session.DisposedFlag, 1) != 0)
            {
                return;
            }

            lock (session.InboxLock)
            {
                ReleaseInbox(session.Inbox);
                ReleaseInbox(session.InboxDrain);
            }

            lock (session.UplinkLock)
            {
                while (session.Uplink.Count > 0)
                {
                    session.Uplink.Dequeue().Release();
                }
            }

            lock (session.DownlinkLock)
            {
                while (session.Downlink.Count > 0)
                {
                    session.Downlink.Dequeue().Release();
                }

                while (session.Remainder.Count > 0)
                {
                    session.Remainder.Dequeue().Release();
                }
            }

            while (session.PendingDataHandles.Count > 0)
            {
                CloseHandle(session.PendingDataHandles.Dequeue());
            }

            if (session.HeldPoll != null)
            {
                CloseHandle(session.HeldPoll);
                session.HeldPoll = null;
            }

            session.Link.Clear();
        }

        private void ReleaseInbox(Queue<InboxEntry> inbox)
        {
            while (inbox.Count > 0)
            {
                InboxEntry entry = inbox.Dequeue();
                entry.Request?.Release();
                CloseHandle(entry.Response);
            }
        }

        private void DisposeSessionsAndQueues()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var sessions = new List<Session>();

            lock (_registryLock)
            {
                sessions.AddRange(_sessions.Values);
                _sessions.Clear();
            }

            for (int i = 0; i < sessions.Count; i++)
            {
                DisposeSession(sessions[i]);
            }

            lock (_pendingHandshakeLock)
            {
                while (_pendingHandshakes.Count > 0)
                {
                    PendingHandshake item = _pendingHandshakes.Dequeue();
                    item.Request.Release();
                    CloseHandle(item.Response);
                }
            }

            for (int i = 0; i < sessions.Count; i++)
            {
                try
                {
                    OnSessionClosed(sessions[i].Source);
                }
                catch (Exception ex)
                {
                    Log.wtf(ex);
                }
            }

            _pumpExited.Set();
        }
    }
}
