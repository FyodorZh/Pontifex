using System;
using Actuarius.Memory;
using Pontifex.Factory;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// Source whose formula pair and provider context are produced for every
    /// materialization. The provider context transfers to the returned instance.
    /// </summary>
    public sealed class DynamicTransportSource : TransportSource
    {
        private readonly TransportFormulaProvider _provider;

        public DynamicTransportSource(
            TransportType type,
            ITransportFactory factory,
            TransportFormulaProvider provider,
            IMemoryRental memory)
            : base(type, factory, memory)
        {
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        }

        protected override TransportFormulaResult ProvideFormulas()
        {
            return _provider();
        }
    }
}
