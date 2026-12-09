using System;
using System.Threading;
using System.Threading.Tasks;

namespace Pontifex.EndToEndScenarios
{
    public interface IScenarioServer
    {
        Task DrainActiveCallbacksAsync(
            TimeProvider clock,
            TimeSpan timeout,
            CancellationToken cancellationToken = default);

        Task DisposeAsync(
            TimeProvider clock,
            long deadlineTimestamp);
    }
}
