using System.Threading.Tasks;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// A configured scenario. Implementations are immutable configuration plus behavior:
    /// the runner uses one instance for the shared server and every worker, so they must
    /// not keep per-run state and must tolerate concurrent
    /// <see cref="RunWorkerAsync"/> calls. Per-run state belongs in the worker context.
    /// </summary>
    public interface IScenario
    {
        Task<IScenarioServer> StartServerAsync(ITransportMaterialization materialization);

        Task RunWorkerAsync(IScenarioServer server, ScenarioWorkerContext context);
    }
}
