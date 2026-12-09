using System;
using System.Threading.Tasks;
using Actuarius.Memory;
using Pontifex.Factory;
using Pontifex.TransportFormula;
using Pontifex.TransportFormula.Semantics;
using TransportTypeSet = Pontifex.TransportFormula.Registry.TransportTypeSet;
using TransportTypeSetKind = Pontifex.TransportFormula.Registry.TransportTypeSetKind;

namespace Pontifex.EndToEndScenarios
{
    /// <summary>
    /// Base for transport sources. Every <see cref="Build"/> call invokes
    /// <see cref="ProvideFormulas"/> on the calling thread, validates both formulas
    /// against <see cref="Type"/>, and transfers the provider context to the
    /// returned <see cref="TransportMaterialization"/>. A context produced for a
    /// failed materialization is disposed before the failure is rethrown.
    /// </summary>
    public abstract class TransportSource : ITransportSource
    {
        private readonly ITransportFactory _factory;
        private readonly IMemoryRental _memory;

        protected TransportSource(
            TransportType type,
            ITransportFactory factory,
            IMemoryRental memory)
        {
            Type = type;
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            _memory = memory;
        }

        public TransportType Type { get; }

        public async Task<ITransportMaterialization> Build()
        {
            TransportFormulaResult result = ProvideFormulas();
            try
            {
                Validate(_factory, result.Formulas.ServerFormula, Type);
                Validate(_factory, result.Formulas.ClientFormula, Type);
            }
            catch
            {
                await DisposeContextAsync(result.Context).ConfigureAwait(false);
                throw;
            }

            return new TransportMaterialization(
                Type,
                result.Formulas,
                _factory,
                result.Context,
                _memory);
        }

        /// <summary>
        /// Produces the formula pair and the optional provider context for one
        /// materialization. The context, when present, transfers to the returned
        /// materialization.
        /// </summary>
        protected abstract TransportFormulaResult ProvideFormulas();

        private static void Validate(ITransportFactory factory, string formula, TransportType type)
        {
            var expected = new TransportTypeSet(TransportTypeSetKind.Exactly, new[] { type });
            FormulaResolveResult result = factory.Resolve(formula, expected);
            if (result.Error is not null)
            {
                throw new FactoryException(result.Error);
            }
        }

        private static async Task DisposeContextAsync(IAsyncDisposable? context)
        {
            if (context is null)
            {
                return;
            }

            try
            {
                await context.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // The original materialization failure stays primary.
            }
        }
    }
}
