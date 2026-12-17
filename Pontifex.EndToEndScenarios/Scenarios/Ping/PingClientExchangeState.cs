using System;
using System.Collections.Generic;
using Pontifex.Utils;

namespace Pontifex.EndToEndScenarios.Scenarios.Ping
{
    /// <summary>
    /// Shared per-exchange state of a raw Ping client handler. Exchanges are queued
    /// in send order; each received buffer is validated as the Pong for the oldest
    /// pending exchange.
    /// </summary>
    internal sealed class PingClientExchangeState
    {
        private readonly object _gate = new();
        private readonly int _payloadSize;
        private readonly List<PingRawExchangeSlot> _pending = new();
        private readonly List<PingRawExchangeSlot> _free = new();
        private readonly HashSet<int> _canceledSequences = new();
        private Exception? _failure;

        public PingClientExchangeState(int payloadSize)
        {
            _payloadSize = payloadSize;
        }

        public Exception? Failure
        {
            get
            {
                lock (_gate)
                {
                    return _failure;
                }
            }
        }

        public PingRawExchangeSlot PrepareExchange(int sequence)
        {
            lock (_gate)
            {
                PingRawExchangeSlot slot;
                if (_free.Count > 0)
                {
                    int last = _free.Count - 1;
                    slot = _free[last];
                    _free.RemoveAt(last);
                }
                else
                {
                    slot = new PingRawExchangeSlot();
                }

                slot.Reset(sequence);
                _pending.Add(slot);
                return slot;
            }
        }

        public void ReleaseExchange(PingRawExchangeSlot slot, bool reusable)
        {
            lock (_gate)
            {
                if (reusable)
                {
                    _free.Add(slot);
                }
            }
        }

        public void CancelExchange(int sequence)
        {
            lock (_gate)
            {
                int index = _pending.FindIndex(exchange => exchange.Sequence == sequence);
                if (index >= 0)
                {
                    _pending.RemoveAt(index);
                    _canceledSequences.Add(sequence);
                }
            }
        }

        public void Receive(UnionDataList receivedBuffer)
        {
            PingRawExchangeSlot? completedSlot = null;
            Exception? failure = null;
            try
            {
                lock (_gate)
                {
                    if (_pending.Count == 0)
                    {
                        RecordUnexpectedLocked(receivedBuffer);
                        return;
                    }

                    if (_canceledSequences.Count > 0)
                    {
                        try
                        {
                            PingPayload.ValidateContent(receivedBuffer, _payloadSize, out int receivedSequence);
                            if (_canceledSequences.Remove(receivedSequence))
                            {
                                return;
                            }
                        }
                        catch
                        {
                            // Content validation is repeated below against the pending
                            // exchange so the failure carries the expected sequence.
                        }
                    }

                    PingRawExchangeSlot exchange = _pending[0];
                    _pending.RemoveAt(0);
                    completedSlot = exchange;
                    try
                    {
                        PingPayload.Validate(receivedBuffer, _payloadSize, exchange.Sequence);
                    }
                    catch (Exception exception)
                    {
                        failure = exception;
                    }
                }
            }
            finally
            {
                if (receivedBuffer is not null && receivedBuffer.IsAlive)
                {
                    receivedBuffer.Release();
                }
            }

            completedSlot!.Completion.SetResult(failure);
        }

        private void RecordUnexpectedLocked(UnionDataList receivedBuffer)
        {
            try
            {
                PingPayload.ValidateContent(receivedBuffer, _payloadSize, out int sequence);
                if (_canceledSequences.Remove(sequence))
                {
                    return;
                }

                if (_failure is null)
                {
                    _failure = new InvalidOperationException(
                        $"The RawReliable client received an unexpected Pong for sequence {sequence}.");
                }
            }
            catch (Exception exception)
            {
                if (_failure is null)
                {
                    _failure = new InvalidOperationException(
                        "The RawReliable client received an unexpected invalid Pong.",
                        exception);
                }
            }
        }
    }

    internal sealed class PingRawExchangeSlot
    {
        public int Sequence { get; private set; }

        public ReusableCompletionSource<Exception?> Completion { get; } = new();

        public void Reset(int sequence)
        {
            Sequence = sequence;
            Completion.Reset();
        }
    }
}
