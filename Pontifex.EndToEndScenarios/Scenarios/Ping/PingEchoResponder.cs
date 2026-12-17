using System;
using Pontifex.Raw;
using Pontifex.Utils;
using Scriba;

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
        private readonly ILogger _logger;
        private readonly Func<TEndpoint, bool> _isUsable;

        public PingEchoResponder(
            string transport,
            ILogger logger,
            Func<TEndpoint, bool> isUsable)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _isUsable = isUsable ?? throw new ArgumentNullException(nameof(isUsable));
        }

        public void Echo(TEndpoint? endpoint, UnionDataList receivedBuffer)
        {
            bool transferred = false;
            try
            {
                if (endpoint is null || !_isUsable(endpoint))
                {
                    return;
                }

                SendResult result;
                try
                {
                    result = endpoint.Send(receivedBuffer);
                    transferred = result != SendResult.InvalidMessage;
                }
                catch
                {
                    // A throwing call keeps ownership with the caller. The echo
                    // abandons silently because a teardown race is permitted.
                    return;
                }

                if (result != SendResult.Ok)
                {
                    // Contract-permitted abandonment after a client stop is normal.
                    _logger.w("{0} echo send returned {1}.", _transport, result);
                }
            }
            finally
            {
                if (!transferred && receivedBuffer is not null && receivedBuffer.IsAlive)
                {
                    receivedBuffer.Release();
                }
            }
        }
    }
}
