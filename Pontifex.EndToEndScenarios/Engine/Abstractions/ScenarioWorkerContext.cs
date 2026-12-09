using System;
using System.Threading;

namespace Pontifex.EndToEndScenarios
{
    public readonly struct ScenarioWorkerContext
    {
        public ScenarioWorkerContext(
            ITransportMaterialization materialization,
            TimeProvider clock,
            CancellationToken cancellationToken,
            int workerId)
        {
            Materialization = materialization;
            Clock = clock;
            CancellationToken = cancellationToken;
            WorkerId = workerId;
        }

        public ITransportMaterialization Materialization { get; }

        public TimeProvider Clock { get; }

        public CancellationToken CancellationToken { get; }

        public int WorkerId { get; }
    }
}
