using System;
using Actuarius.Memory;
using Pontifex.RR.Unreliable;
using Scriba;

namespace Pontifex.Converters
{
    /// <summary>
    /// Converts an RR unreliable client or server into its RR reliable counterpart.
    /// </summary>
    /// <remarks>
    /// The produced factory dispatches on the type of the transport returned by the inner factory:
    /// an <see cref="IRRUnreliableClientTransport"/> becomes an
    /// <see cref="RRUnreliableToRRReliableClient"/> and an
    /// <see cref="IRRUnreliableServerTransport"/> becomes an
    /// <see cref="RRUnreliableToRRReliableServer"/>. Any other transport is rejected with an
    /// <see cref="ArgumentException"/>.
    /// </remarks>
    public sealed class RRUnreliableToRRReliableConverter : ITransportConverter
    {
        /// <inheritdoc/>
        public TransportType From => TransportType.RRUnreliable;

        /// <inheritdoc/>
        public TransportType To => TransportType.RRReliable;

        /// <inheritdoc/>
        public Func<ITransport> Convert(Func<ITransport> innerTransportCtor,
            IMemoryRental? memoryOverride = null, ILogger? loggerOverride = null)
        {
            return () =>
            {
                ITransport transport = innerTransportCtor();

                if (transport is IRRUnreliableClientTransport client)
                {
                    return new RRUnreliableToRRReliableClient(client, memoryOverride,
                        loggerOverride, null, null, true);
                }

                if (transport is IRRUnreliableServerTransport server)
                {
                    return new RRUnreliableToRRReliableServer(server, memoryOverride,
                        loggerOverride, null, null, true);
                }

                throw new ArgumentException(
                    $"Transport must implement {nameof(IRRUnreliableClientTransport)} or " +
                    $"{nameof(IRRUnreliableServerTransport)}",
                    nameof(transport));
            };
        }
    }
}
