using Actuarius.Memory;
using Pontifex.Factory;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// Source over one fixed formula pair. Every materialization returns a fresh
    /// instance; every build compiles a fresh transport from the owned factory.
    /// </summary>
    public sealed class StaticTransportSource : TransportSource
    {
        private readonly string _serverFormula;
        private readonly string _clientFormula;

        public StaticTransportSource(
            TransportType type,
            ITransportFactory factory,
            string serverFormula,
            string clientFormula,
            IMemoryRental memory)
            : base(type, factory, memory)
        {
            _serverFormula = serverFormula;
            _clientFormula = clientFormula;
        }

        protected override TransportFormulaResult ProvideFormulas()
        {
            return new TransportFormulaResult(
                new TransportFormulaPair(_serverFormula, _clientFormula),
                null);
        }
    }
}
