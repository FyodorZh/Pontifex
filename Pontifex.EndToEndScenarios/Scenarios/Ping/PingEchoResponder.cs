using System;
using Actuarius.Memory;
using Pontifex.Raw;
using Pontifex.Utils;

namespace Pontifex.EndToEndScenarios.Scenarios.Ping
{
    /// <summary>
    /// Shared echo responder for raw server handlers. The transport supplies the
    /// usability predicate used before echoing.
    /// </summary>
    internal sealed class PingEchoResponder<TEndpoint>
        where TEndpoint : class, IRawEndpoint
    {
        private readonly string _transport;
        private readonly IMemoryRental _memory;
        private readonly RecordingLogger _logger;
        private readonly Func<TEndpoint, bool> _isUsable;

        public PingEchoResponder(
            string transport,
            IMemoryRental memory,
            RecordingLogger logger,
            Func<TEndpoint, bool> isUsable)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _memory = memory ?? throw new ArgumentNullException(nameof(memory));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _isUsable = isUsable ?? throw new ArgumentNullException(nameof(isUsable));
        }

        public void Echo(TEndpoint? endpoint, UnionDataList receivedBuffer)
        {
            try
            {
                if (endpoint is null || !_isUsable(endpoint))
                {
                    return;
                }

                PingPayload.CloneForEcho(receivedBuffer, _memory, out UnionDataList clone);
                if (clone.GetDataSize() > endpoint.MessageMaxByteSize)
                {
                    clone.Release();
                    _logger.Inner.w("{0} echo payload exceeds the endpoint limit.", _transport);
                    return;
                }

                SendResult result;
                try
                {
                    result = endpoint.Send(clone);
                }
                catch
                {
                    // A throwing call keeps ownership with the caller. The echo
                    // abandons silently because a teardown race is permitted.
                    if (clone.IsAlive)
                    {
                        clone.Release();
                    }

                    return;
                }

                if (result == SendResult.InvalidMessage && clone.IsAlive)
                {
                    // InvalidMessage keeps ownership with the caller.
                    clone.Release();
                }

                if (result != SendResult.Ok)
                {
                    // Contract-permitted abandonment after a client stop is normal.
                    _logger.Inner.w("{0} echo send returned {1}.", _transport, result);
                }
            }
            finally
            {
                if (receivedBuffer.IsAlive)
                {
                    receivedBuffer.Release();
                }
            }
        }
    }
}
