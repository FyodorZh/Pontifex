using System;
using System.Threading.Tasks;
using Pontifex.Utils;

namespace Pontifex.EndToEndScenarios.Scenarios.Ping
{
    /// <summary>
    /// Shared per-exchange state of a raw Ping client handler. One exchange is
    /// prepared before the Ping is sent; the first received buffer after that
    /// preparation is validated as the Pong for the prepared sequence.
    /// </summary>
    internal sealed class PingClientExchangeState
    {
        private readonly object _gate = new();
        private readonly int _payloadSize;
        private TaskCompletionSource<Exception?> _exchange =
            new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _expectedSequence;
        private bool _prepared;

        public PingClientExchangeState(int payloadSize)
        {
            _payloadSize = payloadSize;
        }

        public Task<Exception?> Exchange => _exchange.Task;

        public void PrepareExchange(int sequence)
        {
            lock (_gate)
            {
                _expectedSequence = sequence;
                _prepared = true;
                _exchange = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void Receive(UnionDataList receivedBuffer)
        {
            TaskCompletionSource<Exception?> exchange;
            Exception? failure = null;
            try
            {
                lock (_gate)
                {
                    if (!_prepared)
                    {
                        return;
                    }

                    _prepared = false;
                    try
                    {
                        PingPayload.Validate(receivedBuffer, _payloadSize, _expectedSequence);
                    }
                    catch (Exception exception)
                    {
                        failure = exception;
                    }

                    exchange = _exchange;
                }
            }
            finally
            {
                if (receivedBuffer.IsAlive)
                {
                    receivedBuffer.Release();
                }
            }

            exchange.TrySetResult(failure);
        }
    }
}
