using System.Threading;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.StopReasons;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// A configured scenario. Implementations are immutable configuration plus behavior:
    /// the runner uses one instance for the shared server and every worker, so they must
    /// not keep per-run state and must tolerate concurrent
    /// <see cref="RunWorkerAsync"/> calls.
    /// </summary>
    public interface IScenario
    {
        /// <summary>
        /// The transport contract exercised by this scenario. Used by the runner in
        /// transport-independent lifecycle messages.
        /// </summary>
        TransportType TransportType { get; }

        /// <summary>
        /// Produces and initializes the shared server's handler or handler factory.
        /// </summary>
        Task InitializeServerAsync(
            ITransport server,
            IMemoryRental memory,
            ILogger logger);

        /// <summary>
        /// Creates the stop reason used when the runner disposes the shared server.
        /// </summary>
        StopReason CreateServerStopReason();

        Task RunWorkerAsync(
            ITransportSource source,
            IScenarioClock clock,
            IMemoryRental memory,
            ILogger logger,
            CancellationToken cancellationToken,
            int workerId);
    }
}
